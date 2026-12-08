using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using ProjectTracking.Data;
using ProjectTracking.Models;

namespace ProjectTracking.Services.Security;

public sealed class SecurityUptimeWorker(IServiceScopeFactory scopes, ILogger<SecurityUptimeWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var sites = await db.SecurityMonitorSites.AsNoTracking().Where(site => site.Kind == SecurityMonitorSite.WebInfoKind && site.Url != null).ToListAsync(stoppingToken);
                await Parallel.ForEachAsync(sites, new ParallelOptions
                {
                    MaxDegreeOfParallelism = 6,
                    CancellationToken = stoppingToken
                }, async (site, ct) =>
                {
                    using var probeScope = scopes.CreateScope();
                    var probeDb = probeScope.ServiceProvider.GetRequiredService<AppDbContext>();
                    var result = await SecurityUptimeProbe.CheckAsync(site.Url!, ct);
                    var now = DateTime.UtcNow;
                    var failures = result.Status == "Down" ? Math.Min(site.ConsecutiveFailures + 1, 3) : 0;
                    var status = result.Status == "Down" && failures < 3 ? "Unknown" : result.Status;
                    var recovered = result.Status is "Up" or "Slow";
                    var newOutage = status == "Down" && !site.DownSinceUtc.HasValue;
                    DateTime? downSince = recovered ? null : site.DownSinceUtc ?? (newOutage ? now : null);
                    await using var transaction = await probeDb.Database.BeginTransactionAsync(ct);
                    var changed = await probeDb.SecurityMonitorSites.Where(row => row.Id == site.Id
                            && row.Url == site.Url && row.CheckedAtUtc == site.CheckedAtUtc)
                        .ExecuteUpdateAsync(update => update
                            .SetProperty(row => row.CheckedAtUtc, now)
                            .SetProperty(row => row.Status, status)
                            .SetProperty(row => row.Detail, result.Detail)
                            .SetProperty(row => row.ResponseMilliseconds, result.ResponseMilliseconds)
                            .SetProperty(row => row.ConsecutiveFailures, failures)
                            .SetProperty(row => row.DownSinceUtc, downSince), ct);
                    if (changed == 0) return;
                    if (newOutage)
                    {
                        probeDb.SecurityMonitorOutages.Add(new SecurityMonitorOutage
                        {
                            SiteId = site.Id, Url = site.Url!, StartedAtUtc = now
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
                });
            }
            catch (MySqlException ex) when (ex.Number == 1146)
            {
                // Monitoring is optional until its tables are installed.
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Website uptime check failed");
            }
        }
    }
}
