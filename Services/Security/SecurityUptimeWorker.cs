using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using ProjectTracking.Data;
using ProjectTracking.Models;

namespace ProjectTracking.Services.Security;

public sealed class SecurityUptimeWorker(IServiceScopeFactory scopes, ILogger<SecurityUptimeWorker> logger) : BackgroundService
{
    public sealed record ActiveCheck(string Host, string Url, string CoopName);
    private sealed record ScheduledSite(SecurityMonitorSite Site, string CoopName);
    private sealed record HostSchedule(DateTime FullRoundDue, DateTime AvailableAt);

    private readonly ConcurrentDictionary<int, ActiveCheck> activeChecks = new();

    public ActiveCheck[] GetActiveChecks() =>
        activeChecks.Values.OrderBy(check => check.Host, StringComparer.OrdinalIgnoreCase).ToArray();

    private const int AlertThreshold = 3;
    private const int MaxConcurrentHosts = 6;
    private const int HostBackoffThreshold = 2;
    private static readonly TimeSpan FullRoundInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DelayBetweenHostChecks = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HostBackoffDelay = TimeSpan.FromSeconds(8);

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
                    var availableSlots = MaxConcurrentHosts - hostRounds.Values.Count(round => !round.IsCompleted);
                    if (availableSlots <= 0) continue;

                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var sites = await db.SecurityMonitorSites.AsNoTracking()
                        .Where(site => site.Kind == SecurityMonitorSite.WebInfoKind && site.Url != null)
                        .Join(db.SecurityMonitorCoops, site => site.SecurityMonitorCoopId, coop => coop.Id,
                            (site, coop) => new ScheduledSite(site, coop.Name))
                        .ToListAsync(stoppingToken);
                    var hostGroups = sites.GroupBy(item => GetHostKey(item.Site), StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);
                    foreach (var key in hostRounds.Keys.Where(key => !hostGroups.ContainsKey(key) && hostRounds[key].IsCompleted).ToArray())
                        hostRounds.Remove(key);

                    var now = DateTime.UtcNow;
                    var ready = hostGroups
                        .Select(host => (host.Key, Sites: host.Value, Round: hostRounds.GetValueOrDefault(host.Key)))
                        .Where(host => host.Round == null ||
                            (host.Round.IsCompletedSuccessfully && host.Round.Result.AvailableAt <= now))
                        .Select(host =>
                        {
                            var fullRoundDue = host.Round?.Result.FullRoundDue ?? DateTime.MinValue;
                            var fullRound = fullRoundDue <= now;
                            var candidates = fullRound ? host.Sites : host.Sites
                                .Where(item => NeedsRetry(item.Site) &&
                                    (item.Site.CheckedAtUtc == null || item.Site.CheckedAtUtc <= now - RetryInterval))
                                .ToArray();
                            return (host.Key, Sites: candidates, FullRound: fullRound, FullRoundDue: fullRoundDue);
                        })
                        .Where(host => host.Sites.Length > 0)
                        .OrderBy(host => host.Sites.Min(item => item.Site.CheckedAtUtc))
                        .ThenBy(host => host.Sites.Min(item => CheckPriority(item.Site)))
                        .Take(availableSlots)
                        .ToArray();

                    foreach (var host in ready)
                        hostRounds[host.Key] = CheckHostAsync(host.Sites, host.FullRound, host.FullRoundDue, stoppingToken);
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
        ScheduledSite[] sites, bool fullRound, DateTime fullRoundDue, CancellationToken ct)
    {
        var connectionFailures = 0;
        try
        {
            foreach (var item in sites.OrderBy(item => CheckPriority(item.Site))
                         .ThenBy(item => item.Site.CheckedAtUtc).ThenBy(item => item.Site.Id))
            {
                if (NeedsRetry(item.Site) && item.Site.CheckedAtUtc is DateTime lastCheck)
                {
                    var remaining = lastCheck + RetryInterval - DateTime.UtcNow;
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining, ct);
                }
                if (await CheckSiteAsync(item.Site, item.CoopName, ct))
                    connectionFailures++;

                await Task.Delay(connectionFailures >= HostBackoffThreshold
                    ? HostBackoffDelay : DelayBetweenHostChecks, ct);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Website uptime host round failed");
            return new HostSchedule(fullRoundDue, DateTime.UtcNow + RetryInterval);
        }

        var completedAt = DateTime.UtcNow;
        return new HostSchedule(fullRound ? completedAt + FullRoundInterval : fullRoundDue, completedAt);
    }

    private static bool NeedsRetry(SecurityMonitorSite site) => site.Status is "Unknown" or "Down" or "Slow";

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

    private async Task<bool> CheckSiteAsync(SecurityMonitorSite site, string coopName, CancellationToken ct)
    {
        using var probeScope = scopes.CreateScope();
        var probeDb = probeScope.ServiceProvider.GetRequiredService<AppDbContext>();
        SecurityUptimeResult result;
        activeChecks[site.Id] = new ActiveCheck(GetHostKey(site), site.Url!, coopName);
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
        if (changed == 0) return shouldBackOff;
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

        if (newOutage || newSlowAlert || newRecoveryAlert)
            await NotifyAsync(probeScope.ServiceProvider, probeDb, site, result, ct);
        return shouldBackOff;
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
