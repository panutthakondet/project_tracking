using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;
using ProjectTracking.Data;
using ProjectTracking.Middleware;
using ProjectTracking.Models;
using ProjectTracking.Services.Security;

namespace ProjectTracking.Controllers;

[RequireMenu("SecurityMonitor.Index")]
public sealed class SecurityMonitorController(AppDbContext db) : BaseController
{
    private bool CanEdit => string.Equals(HttpContext.Session.GetString("Role")?.Trim(), "ADMIN", StringComparison.OrdinalIgnoreCase)
        || (HttpContext.Session.GetString("Menus") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains("SecurityMonitor.Edit", StringComparer.OrdinalIgnoreCase);

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        ViewData["CanEditMonitor"] = CanEdit;
        try
        {
            return View(await LoadMonitorAsync(ct));
        }
        catch (MySqlException ex) when (ex.Number == 1146)
        {
            ViewData["SchemaMissing"] = true;
            return View(Array.Empty<SecurityMonitorCoop>());
        }
    }

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult ActiveChecks([FromServices] SecurityUptimeWorker worker) => Json(worker.GetActiveChecks());

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        ViewData["CanEditMonitor"] = CanEdit;
        return PartialView("_Status", await LoadMonitorAsync(ct));
    }

    private async Task<List<SecurityMonitorCoop>> LoadMonitorAsync(CancellationToken ct)
    {
        ViewData["MonitorEnabled"] = await SecurityUptimeWorker.IsMonitoringEnabledAsync(db, ct);
        var (fullRound, retry) = await SecurityUptimeWorker.LoadIntervalsAsync(db, ct);
        ViewData["MonitorFullRoundInterval"] = fullRound;
        ViewData["MonitorRetryInterval"] = retry;
        var coops = await db.SecurityMonitorCoops.AsNoTracking().Include(coop => coop.Sites)
            .OrderBy(coop => coop.Name).ToListAsync(ct);
        var siteIds = coops.SelectMany(coop => coop.Sites)
            .Where(site => site.Kind == SecurityMonitorSite.WebInfoKind).Select(site => site.Id).ToArray();
        if (siteIds.Length == 0) return coops;

        var outages = db.SecurityMonitorOutages.AsNoTracking();
        ViewData["LatestOutages"] = await outages
            .Where(outage => siteIds.Contains(outage.SiteId) &&
                outage.Id == outages.Where(candidate => candidate.SiteId == outage.SiteId)
                    .OrderByDescending(candidate => candidate.StartedAtUtc).ThenByDescending(candidate => candidate.Id)
                    .Select(candidate => candidate.Id).FirstOrDefault())
            .ToDictionaryAsync(outage => outage.SiteId, ct);
        return coops;
    }

    [HttpPost, ValidateAntiForgeryToken, RequireMenu("SecurityMonitor.Edit")]
    public async Task<IActionResult> SetMonitoring(bool enabled, CancellationToken ct)
    {
        var config = await db.SystemConfigs.SingleOrDefaultAsync(row => row.ConfigKey == SecurityUptimeWorker.EnabledKey, ct);
        if (config == null)
        {
            config = new SystemConfig { ConfigKey = SecurityUptimeWorker.EnabledKey, Description = "เปิดการตรวจเว็บไซต์อัตโนมัติใน Website Monitor" };
            db.SystemConfigs.Add(config);
        }
        config.ConfigValue = enabled ? "true" : "false";
        config.UpdatedAt = DateTime.Now;
        await db.SaveChangesAsync(ct);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken, RequireMenu("SecurityMonitor.Edit")]
    public async Task<IActionResult> SetSiteMonitoring(int id, bool enabled, CancellationToken ct)
    {
        var changed = await db.SecurityMonitorSites
            .Where(site => site.Id == id && site.Kind == SecurityMonitorSite.WebInfoKind && site.Url != null)
            .ExecuteUpdateAsync(update => update.SetProperty(site => site.MonitoringEnabled, enabled), ct);
        if (changed == 0) return NotFound();
        return RedirectToAction(nameof(Index));
    }

    [HttpGet]
    public async Task<IActionResult> History(int id, DateOnly? fromDate, DateOnly? toDate, CancellationToken ct)
    {
        var site = await db.SecurityMonitorSites.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id && item.Kind == SecurityMonitorSite.WebInfoKind, ct);
        if (site == null) return NotFound();
        ViewData["CoopName"] = await db.SecurityMonitorCoops.Where(coop => coop.Id == site.SecurityMonitorCoopId)
            .Select(coop => coop.Name).SingleOrDefaultAsync(ct);
        ViewData["SiteId"] = id;
        ViewData["FromDate"] = fromDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        ViewData["ToDate"] = toDate?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (fromDate > toDate)
            ModelState.AddModelError(nameof(toDate), "วันที่สิ้นสุดต้องตรงกับหรืออยู่หลังวันที่เริ่มต้น");
        if (!ModelState.IsValid) return View(Array.Empty<SecurityMonitorOutage>());

        var outages = db.SecurityMonitorOutages.AsNoTracking().Where(outage => outage.SiteId == id);
        if (fromDate is DateOnly start && start != DateOnly.MinValue)
        {
            var startUtc = start.ToDateTime(TimeOnly.MinValue).AddHours(-7);
            outages = outages.Where(outage => outage.StartedAtUtc >= startUtc);
        }
        if (toDate is DateOnly end)
        {
            var endUtc = end.ToDateTime(new TimeOnly(17, 0));
            outages = outages.Where(outage => outage.StartedAtUtc < endUtc);
        }
        outages = outages.OrderByDescending(outage => outage.StartedAtUtc).ThenByDescending(outage => outage.Id);
        if (!fromDate.HasValue && !toDate.HasValue) outages = outages.Take(100);
        return View(await outages.ToListAsync(ct));
    }

    [HttpGet, RequireMenu("SecurityMonitor.Edit")]
    public async Task<IActionResult> Edit(int? id, CancellationToken ct)
    {
        if (!id.HasValue) return View(new SecurityMonitorForm());
        var coop = await db.SecurityMonitorCoops.AsNoTracking().Include(item => item.Sites)
            .SingleOrDefaultAsync(item => item.Id == id, ct);
        if (coop == null) return NotFound();
        ViewData["CoopId"] = coop.Id;
        var site = coop.Sites.FirstOrDefault(item => item.Kind == SecurityMonitorSite.WebInfoKind);
        return View(new SecurityMonitorForm
        {
            Name = coop.Name,
            WebInfo = site?.Url,
            Host = site?.Host
        });
    }

    [HttpPost, ValidateAntiForgeryToken, RequireMenu("SecurityMonitor.Edit")]
    public async Task<IActionResult> Edit(int? id, SecurityMonitorForm form, CancellationToken ct)
    {
        ViewData["CoopId"] = id;
        var url = string.IsNullOrWhiteSpace(form.WebInfo) ? null : form.WebInfo.Trim();
        if (url != null && !SecurityUptimeProbe.TryGetUrl(url, out _))
            ModelState.AddModelError(nameof(form.WebInfo), "กรุณาใช้ URL HTTP หรือ HTTPS ของโดเมนสาธารณะ โดยเว้น query string และใช้พอร์ตมาตรฐาน");
        if (!ModelState.IsValid) return View(form);

        var coop = id.HasValue
            ? await db.SecurityMonitorCoops.Include(item => item.Sites).SingleOrDefaultAsync(item => item.Id == id, ct)
            : new SecurityMonitorCoop();
        if (coop == null) return NotFound();
        coop.Name = form.Name.Trim();
        var site = coop.Sites.FirstOrDefault(item => item.Kind == SecurityMonitorSite.WebInfoKind);
        if (site == null)
        {
            site = new SecurityMonitorSite { Kind = SecurityMonitorSite.WebInfoKind };
            coop.Sites.Add(site);
        }

        site.Host = string.IsNullOrWhiteSpace(form.Host) ? null : form.Host.Trim();
        if (site.Url != url)
        {
            if (site.DownSinceUtc is DateTime outageStart)
            {
                var outage = await db.SecurityMonitorOutages.FirstOrDefaultAsync(item => item.SiteId == site.Id
                    && item.StartedAtUtc == outageStart && item.EndedAtUtc == null, ct);
                if (outage != null) outage.EndedAtUtc = DateTime.UtcNow;
            }
            site.Url = url;
            site.Status = "Unknown";
            site.Detail = null;
            site.CheckedAtUtc = null;
            site.LastHttpErrorCode = null;
            site.LastHttpErrorAtUtc = null;
            site.ResponseMilliseconds = null;
            site.ConsecutiveFailures = 0;
            site.DownSinceUtc = null;
            site.RecoveryAlertPending = false;
        }

        if (!id.HasValue) db.SecurityMonitorCoops.Add(coop);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            ModelState.AddModelError("", "ข้อมูลเว็บไซต์เพิ่งมีการแก้ไข กรุณาเปิดหน้าแก้ไขใหม่");
            return View(form);
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken, RequireMenu("SecurityMonitor.Edit")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var deleted = await db.SecurityMonitorCoops.Where(coop => coop.Id == id).ExecuteDeleteAsync(ct);
        if (deleted == 0) return RedirectToAction(nameof(Index));

        var sites = db.SecurityMonitorSites.Where(site => site.SecurityMonitorCoopId == id);
        var siteIds = await sites.Select(site => site.Id).ToListAsync(ct);
        // Remove the sites first so an in-flight probe cannot record another outage.
        await sites.ExecuteDeleteAsync(ct);
        if (siteIds.Count > 0)
        {
            await db.SecurityMonitorOutages.Where(outage => siteIds.Contains(outage.SiteId))
                .ExecuteDeleteAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return RedirectToAction(nameof(Index));
    }

    [HttpPost, ValidateAntiForgeryToken, RequireMenu("SecurityMonitor.Edit")]
    public async Task<IActionResult> TestUrl(string url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 1000 || !SecurityUptimeProbe.TryGetUrl(url, out _))
            return BadRequest(new { detail = "กรุณาระบุ URL HTTP หรือ HTTPS ของโดเมนสาธารณะ" });
        return Json(await SecurityUptimeProbe.CheckAsync(url, ct));
    }
}
