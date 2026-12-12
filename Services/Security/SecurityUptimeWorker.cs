using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using ProjectTracking.Data;
using ProjectTracking.Models;

namespace ProjectTracking.Services.Security;

public sealed class SecurityUptimeWorker(IServiceScopeFactory scopes, ILogger<SecurityUptimeWorker> logger) : BackgroundService
{
    public sealed record ActiveCheck(string Host, string Url, string CoopName, string? RetryStatus);
    public sealed record ActiveCheckStatus(int Total, int Checked, ActiveCheck[] Checks, int? WaitSeconds, int? RemainingSeconds);
    private sealed record ScheduledSite(SecurityMonitorSite Site, string CoopName);
    private sealed record HostSchedule(DateTime? LastFullRoundCompletedAt, DateTime AvailableAt);
    private sealed record CheckDeadline(DateTime At, TimeSpan Interval);

    private readonly ConcurrentDictionary<int, ActiveCheck> activeChecks = new();
    private readonly ConcurrentDictionary<string, CheckDeadline> hostWaits = new(StringComparer.OrdinalIgnoreCase);
    private CheckDeadline? nextScheduledCheck;
    private readonly object progressLock = new();
    private HashSet<int> monitoredSiteIds = [];
    private readonly HashSet<int> checkedSiteIds = [];

    public ActiveCheckStatus GetActiveChecks()
    {
        int total, checkedCount;
        lock (progressLock)
        {
            total = monitoredSiteIds.Count;
            checkedCount = checkedSiteIds.Count;
        }
        var next = hostWaits.Values.Append(Volatile.Read(ref nextScheduledCheck))
            .OfType<CheckDeadline>().MinBy(deadline => deadline.At);
        return new ActiveCheckStatus(
            total,
            checkedCount,
            activeChecks.Values.OrderBy(check => check.Host, StringComparer.OrdinalIgnoreCase).ToArray(),
            next is null ? null : (int)Math.Ceiling(next.Interval.TotalSeconds),
            next is null ? null : (int)Math.Ceiling(Math.Max(0, (next.At - DateTime.UtcNow).TotalSeconds)));
    }

    private void UpdateMonitoredSites(HashSet<int> siteIds)
    {
        lock (progressLock)
        {
            monitoredSiteIds = siteIds;
            checkedSiteIds.IntersectWith(siteIds);
        }
    }

    private void StartFullRoundCheck(int siteId)
    {
        lock (progressLock)
        {
            // A host starting another round must not reset shared progress mid-cycle.
            if (monitoredSiteIds.Contains(siteId) && checkedSiteIds.Count == monitoredSiteIds.Count)
                checkedSiteIds.Clear();
        }
    }

    private void CompleteFullRoundCheck(int siteId)
    {
        lock (progressLock)
        {
            if (monitoredSiteIds.Contains(siteId)) checkedSiteIds.Add(siteId);
        }
    }

    private const int AlertThreshold = 3;
    private const int MaxConcurrentHosts = 6;
    private const int HostBackoffThreshold = 2;
    public const string FullRoundSecondsKey = "WEBSITE_MONITOR_FULL_ROUND_SECONDS";
    public const string EnabledKey = "WEBSITE_MONITOR_ENABLED";
    public const string RetrySecondsKey = "WEBSITE_MONITOR_RETRY_SECONDS";
    public const int MaxIntervalSeconds = 86400;
    private static readonly TimeSpan DelayBetweenHostChecks = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HostBackoffDelay = TimeSpan.FromSeconds(8);

    public static bool IsIntervalKey(string? key) =>
        string.Equals(key, FullRoundSecondsKey, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, RetrySecondsKey, StringComparison.OrdinalIgnoreCase);

    public static bool TryParseInterval(string? value, out int seconds) =>
        int.TryParse(value, out seconds) && seconds is >= 1 and <= MaxIntervalSeconds;

    public static async Task<bool> IsMonitoringEnabledAsync(AppDbContext db, CancellationToken ct) =>
        !await db.SystemConfigs.AnyAsync(config => config.ConfigKey == EnabledKey && config.ConfigValue == "false", ct);

    public static async Task<(TimeSpan FullRound, TimeSpan Retry)> LoadIntervalsAsync(AppDbContext db, CancellationToken ct)
    {
        var settings = await db.SystemConfigs.AsNoTracking()
            .Where(config => config.ConfigKey == FullRoundSecondsKey || config.ConfigKey == RetrySecondsKey)
            .ToDictionaryAsync(config => config.ConfigKey!, config => config.ConfigValue, StringComparer.OrdinalIgnoreCase, ct);
        int SecondsFor(string key, int fallback) =>
            TryParseInterval(settings.GetValueOrDefault(key), out var seconds) ? seconds : fallback;
        return (TimeSpan.FromSeconds(SecondsFor(FullRoundSecondsKey, 300)),
            TimeSpan.FromSeconds(SecondsFor(RetrySecondsKey, 60)));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var hostRounds = new Dictionary<string, Task<HostSchedule>>(StringComparer.OrdinalIgnoreCase);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var activeHosts = hostRounds.Where(host => !host.Value.IsCompleted)
                        .Select(host => host.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var availableSlots = MaxConcurrentHosts - activeHosts.Count;
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    if (!await IsMonitoringEnabledAsync(db, stoppingToken))
                    {
                        UpdateMonitoredSites([]);
                        Volatile.Write(ref nextScheduledCheck, null);
                        continue;
                    }
                    var sites = await db.SecurityMonitorSites.AsNoTracking()
                        .Where(site => site.Kind == SecurityMonitorSite.WebInfoKind && site.Url != null && site.MonitoringEnabled)
                        .Join(db.SecurityMonitorCoops, site => site.SecurityMonitorCoopId, coop => coop.Id,
                            (site, coop) => new ScheduledSite(site, coop.Name))
                        .ToListAsync(stoppingToken);
                    UpdateMonitoredSites(sites.Select(item => item.Site.Id).ToHashSet());
                    if (availableSlots <= 0)
                    {
                        Volatile.Write(ref nextScheduledCheck, null);
                        continue;
                    }
                    var hostGroups = sites.GroupBy(item => GetHostKey(item.Site), StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
                    foreach (var key in hostRounds.Keys.Where(key => !hostGroups.ContainsKey(key) && hostRounds[key].IsCompleted).ToArray())
                        hostRounds.Remove(key);

                    var (fullRoundInterval, retryInterval) = await LoadIntervalsAsync(db, stoppingToken);
                    var now = DateTime.UtcNow;
                    var idleHosts = hostGroups
                        .Where(host => !activeHosts.Contains(host.Key))
                        .Select(host => (host.Key, Sites: host.Value, Round: hostRounds.GetValueOrDefault(host.Key)))
                        .Where(host => host.Round == null || host.Round.IsCompletedSuccessfully)
                        .ToArray();
                    var ready = idleHosts
                        .Where(host => host.Round == null || host.Round.Result.AvailableAt <= now)
                        .Select(host =>
                        {
                            var lastFullRound = host.Round?.Result.LastFullRoundCompletedAt;
                            var fullRound = lastFullRound == null || lastFullRound <= now - fullRoundInterval;
                            var candidates = fullRound ? host.Sites : host.Sites
                                .Where(item => NeedsRetry(item.Site) &&
                                    (item.Site.CheckedAtUtc == null || item.Site.CheckedAtUtc <= now - retryInterval))
                                .ToArray();
                            return (host.Key, Sites: candidates, FullRound: fullRound, LastFullRound: lastFullRound);
                        })
                        .Where(host => host.Sites.Length > 0)
                        .OrderBy(host => host.Sites.Min(item => item.Site.CheckedAtUtc))
                        .ThenBy(host => host.Sites.Min(item => CheckPriority(item.Site)))
                        .Take(availableSlots)
                        .ToArray();

                    foreach (var host in ready)
                        hostRounds[host.Key] = CheckHostAsync(host.Key, host.Sites, host.FullRound, host.LastFullRound, retryInterval, stoppingToken);

                    var startedHosts = ready.Select(host => host.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var next = idleHosts.Where(host => !startedHosts.Contains(host.Key))
                        .Select(host =>
                        {
                            var schedule = host.Round?.Result;
                            var fullDue = schedule?.LastFullRoundCompletedAt + fullRoundInterval ?? now;
                            var retryDue = host.Sites.Where(item => NeedsRetry(item.Site))
                                .Select(item => (DateTime?)NextAllowedCheck(item.Site, retryInterval)).Min();
                            var due = retryDue is DateTime retryAt && retryAt < fullDue
                                ? new CheckDeadline(retryAt, retryInterval)
                                : new CheckDeadline(fullDue, fullRoundInterval);
                            return schedule != null && schedule.AvailableAt > due.At
                                ? new CheckDeadline(schedule.AvailableAt, retryInterval)
                                : due;
                        }).MinBy(deadline => deadline.At);
                    Volatile.Write(ref nextScheduledCheck, next);
                }
                catch (MySqlException ex) when (ex.Number == 1146)
                {
                    // Monitoring is optional until its tables are installed.
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Website uptime scheduling failed");
                }
            }
        }
        finally
        {
            await Task.WhenAll(hostRounds.Values);
        }
    }

    private async Task<HostSchedule> CheckHostAsync(
        string hostKey, ScheduledSite[] sites, bool fullRound, DateTime? lastFullRound, TimeSpan retryInterval, CancellationToken ct)
    {
        var connectionFailures = 0;
        try
        {
            var queue = sites.ToList();
            var pending = sites.Select(item => item.Site.Id).ToHashSet();
            var allowInterleavedRetry = true;
            while (pending.Count > 0)
            {
                var now = DateTime.UtcNow;
                var ready = queue.Where(item => NextAllowedCheck(item.Site, retryInterval) <= now).ToArray();
                var nextInRound = ready.Where(item => pending.Contains(item.Site.Id))
                    .OrderBy(item => CheckPriority(item.Site))
                    .ThenBy(item => item.Site.CheckedAtUtc).ThenBy(item => item.Site.Id).FirstOrDefault();
                var retry = ready.Where(item => NeedsRetry(item.Site) && item.Site.CheckedAtUtc.HasValue)
                    .OrderBy(item => item.Site.CheckedAtUtc).ThenBy(item => CheckPriority(item.Site))
                    .ThenBy(item => item.Site.Id).FirstOrDefault();
                var item = allowInterleavedRetry ? retry ?? nextInRound : nextInRound ?? retry;
                if (item == null)
                {
                    var nextCheck = queue.Where(candidate => pending.Contains(candidate.Site.Id) || NeedsRetry(candidate.Site))
                        .Min(candidate => NextAllowedCheck(candidate.Site, retryInterval));
                    var wait = nextCheck - now;
                    if (wait > TimeSpan.Zero) await WaitForHostAsync(hostKey, wait, retryInterval, ct);
                    continue;
                }

                var countsTowardsRound = pending.Remove(item.Site.Id);
                allowInterleavedRetry = countsTowardsRound;
                var retryStatus = !fullRound || item == retry ? item.Site.Status : null;
                var (backOff, saved) = await CheckSiteAsync(item.Site, item.CoopName, retryStatus, fullRound && countsTowardsRound, ct);
                if (backOff)
                    connectionFailures++;
                if (!fullRound || !saved) queue.Remove(item);

                var spacing = connectionFailures >= HostBackoffThreshold ? HostBackoffDelay : DelayBetweenHostChecks;
                if (pending.Count > 0)
                    await WaitForHostAsync(hostKey, spacing, spacing, ct);
                else
                    await Task.Delay(spacing, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Website uptime host round failed");
            return new HostSchedule(lastFullRound, DateTime.UtcNow + retryInterval);
        }

        var completedAt = DateTime.UtcNow;
        return new HostSchedule(fullRound ? completedAt : lastFullRound, completedAt);
    }

    private async Task WaitForHostAsync(string hostKey, TimeSpan delay, TimeSpan interval, CancellationToken ct)
    {
        hostWaits[hostKey] = new CheckDeadline(DateTime.UtcNow + delay, interval);
        try { await Task.Delay(delay, ct); }
        finally { hostWaits.TryRemove(hostKey, out _); }
    }

    private static bool NeedsRetry(SecurityMonitorSite site) => site.Status is "Unknown" or "Down" or "Slow";

    private static DateTime NextAllowedCheck(SecurityMonitorSite site, TimeSpan retryInterval) =>
        NeedsRetry(site) && site.CheckedAtUtc is DateTime lastCheck ? lastCheck + retryInterval : DateTime.MinValue;

    private static int CheckPriority(SecurityMonitorSite site) => site.Status switch
    {
        "Down" => 1,
        "Slow" => 2,
        "Up" => 3,
        _ => 0
    };

    private static string GetHostKey(SecurityMonitorSite site)
    {
        if (!string.IsNullOrWhiteSpace(site.Host)) return site.Host.Trim();

        return SecurityUptimeProbe.TryGetUrl(site.Url, out var url) ? url!.IdnHost : site.Url!;
    }

    private async Task<(bool BackOff, bool Saved)> CheckSiteAsync(
        SecurityMonitorSite site, string coopName, string? retryStatus, bool countTowardsFullRound, CancellationToken ct)
    {
        using var probeScope = scopes.CreateScope();
        var probeDb = probeScope.ServiceProvider.GetRequiredService<AppDbContext>();
        var canCheck = await probeDb.SecurityMonitorSites.AnyAsync(row =>
            row.Id == site.Id && row.Url == site.Url && row.Host == site.Host &&
            row.MonitoringEnabled && row.CheckedAtUtc == site.CheckedAtUtc &&
            !probeDb.SystemConfigs.Any(config => config.ConfigKey == EnabledKey && config.ConfigValue == "false"), ct);
        if (!canCheck) return (false, false);
        if (countTowardsFullRound) StartFullRoundCheck(site.Id);

        SecurityUptimeResult result;
        activeChecks[site.Id] = new ActiveCheck(GetHostKey(site), site.Url!, coopName, retryStatus);
        try
        {
            result = await SecurityUptimeProbe.CheckAsync(site.Url!, ct);
        }
        finally
        {
            activeChecks.TryRemove(site.Id, out _);
        }
        var shouldBackOff = (result.Status == "Down" && result.HttpStatusCode == null)
            || result.HttpStatusCode is 429 or 503;
        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        var isHttpError = result.HttpStatusCode is >= 400 and <= 599;
        var lastHttpErrorCode = isHttpError ? result.HttpStatusCode : site.LastHttpErrorCode;
        var lastHttpErrorAt = isHttpError ? now : site.LastHttpErrorAtUtc;
        // The persisted counter tracks the current streak of failed or slow probes.
        var previousStreak = (result.Status == "Slow") == (site.Status == "Slow")
            ? site.ConsecutiveFailures : 0;
        var streak = result.Status is "Down" or "Slow"
            ? Math.Min(previousStreak + 1, AlertThreshold) : 0;
        var status = result.Status == "Down" && streak < AlertThreshold ? "Unknown" : result.Status;
        var newSlowAlert = status == "Slow" && streak == AlertThreshold && previousStreak < AlertThreshold;
        var recovered = result.Status is "Up" or "Slow";
        var newOutage = status == "Down" && !site.DownSinceUtc.HasValue;
        var awaitingRecovery = site.RecoveryAlertPending || site.DownSinceUtc.HasValue || newOutage;
        var newRecoveryAlert = status == "Up" && awaitingRecovery;
        DateTime? downSince = recovered ? null : site.DownSinceUtc ?? (newOutage ? now : null);
        await using var transaction = await probeDb.Database.BeginTransactionAsync(ct);
        var changed = await probeDb.SecurityMonitorSites.Where(row => row.Id == site.Id
                && row.Url == site.Url && row.CheckedAtUtc == site.CheckedAtUtc)
            .ExecuteUpdateAsync(update => update
                .SetProperty(row => row.CheckedAtUtc, now)
                .SetProperty(row => row.LastHttpErrorCode, lastHttpErrorCode)
                .SetProperty(row => row.LastHttpErrorAtUtc, lastHttpErrorAt)
                .SetProperty(row => row.Status, status)
                .SetProperty(row => row.Detail, result.Detail)
                .SetProperty(row => row.ResponseMilliseconds, result.ResponseMilliseconds)
                .SetProperty(row => row.ConsecutiveFailures, streak)
                .SetProperty(row => row.DownSinceUtc, downSince)
                .SetProperty(row => row.RecoveryAlertPending, awaitingRecovery && !newRecoveryAlert), ct);
        if (changed == 0) return (shouldBackOff, false);
        if (newOutage)
        {
            probeDb.SecurityMonitorOutages.Add(new SecurityMonitorOutage
            {
                SiteId = site.Id,
                Url = site.Url!,
                StartedAtUtc = now,
                ResponseMilliseconds = result.ResponseMilliseconds,
                HttpStatusCode = result.HttpStatusCode,
                FailedCheckMilliseconds = result.FailedCheckMilliseconds,
                FailureDetail = result.Detail
            });
            await probeDb.SaveChangesAsync(ct);
        }
        else if (recovered && site.DownSinceUtc is DateTime startedAt)
        {
            await probeDb.SecurityMonitorOutages.Where(outage => outage.SiteId == site.Id
                    && outage.StartedAtUtc == startedAt && outage.EndedAtUtc == null)
                .ExecuteUpdateAsync(update => update.SetProperty(outage => outage.EndedAtUtc, now), ct);
        }

        await transaction.CommitAsync(ct);
        if (countTowardsFullRound) CompleteFullRoundCheck(site.Id);
        site.CheckedAtUtc = now;
        site.Status = status;
        site.ConsecutiveFailures = streak;
        site.LastHttpErrorCode = lastHttpErrorCode;
        site.LastHttpErrorAtUtc = lastHttpErrorAt;
        site.DownSinceUtc = downSince;
        site.RecoveryAlertPending = awaitingRecovery && !newRecoveryAlert;

        if (newOutage || newSlowAlert || newRecoveryAlert)
            await NotifyAsync(probeScope.ServiceProvider, probeDb, site, result, ct);
        return (shouldBackOff, true);
    }

    private async Task NotifyAsync(IServiceProvider services, AppDbContext db, SecurityMonitorSite site,
        SecurityUptimeResult result, CancellationToken ct)
    {
        var coopName = await db.SecurityMonitorCoops.AsNoTracking()
            .Where(coop => coop.Id == site.SecurityMonitorCoopId)
            .Select(coop => coop.Name).SingleOrDefaultAsync(ct);
        var recipients = await db.Employees.AsNoTracking()
            .Where(employee => db.LoginUsers.Any(user => user.Status == "ACTIVE"
                && (user.EmpId == employee.EmpId || (user.EmpId == null && employee.LoginUserId == user.UserId))
                && user.Role.Trim().ToUpper() == "ADMIN"))
            .Select(employee => employee.EmpId).ToListAsync(ct);
        if (recipients.Count == 0) return;

        var web = services.GetRequiredService<WebNotificationService>();
        var telegram = services.GetRequiredService<TelegramMessagingService>();
        var allowance = services.GetRequiredService<TelegramNotificationSettingsService>();
        var statusLabel = result.Status switch
        {
            "Down" => "ใช้งานไม่ได้",
            "Up" => "กลับมาใช้งานได้ปกติ",
            _ => "ตอบช้า"
        };
        var title = $"Web Info {statusLabel}";
        var detail = result.ResponseMilliseconds is int ms ? $"{result.Detail} · {ms:N0} ms" : result.Detail;
        var message = $"{coopName ?? "Website Monitor"}\n{site.Url}\n{detail}";
        const string target = "/SecurityMonitor";

        foreach (var employeeId in recipients)
        {
            ct.ThrowIfCancellationRequested();
            await web.NotifyEmployeeSafelyAsync(employeeId, title, message, target, ct);
        }

        try
        {
            if (!telegram.IsConfigured || !await allowance.IsEnabledAsync(TelegramNotificationFeatures.WebsiteMonitor, ct))
                return;

            foreach (var employeeId in recipients)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await telegram.SendNotificationToEmployeeAsync(employeeId, title, message, target, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Website uptime Telegram notification failed for site {SiteId}, employee {EmployeeId}",
                        site.Id, employeeId);
                }
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Website uptime Telegram notifications failed for site {SiteId}", site.Id);
        }
    }

}
