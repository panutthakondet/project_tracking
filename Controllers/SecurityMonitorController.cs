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
            return View(await db.SecurityMonitorCoops.AsNoTracking().Include(coop => coop.Sites)
                .OrderBy(coop => coop.Name).ToListAsync(ct));
        }
        catch (MySqlException ex) when (ex.Number == 1146)
        {
            ViewData["SchemaMissing"] = true;
            return View(Array.Empty<SecurityMonitorCoop>());
        }
    }

    [HttpGet]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Status(CancellationToken ct)
    {
        ViewData["CanEditMonitor"] = CanEdit;
        return PartialView("_Status", await db.SecurityMonitorCoops.AsNoTracking().Include(coop => coop.Sites)
            .OrderBy(coop => coop.Name).ToListAsync(ct));
    }

    [HttpGet]
    public async Task<IActionResult> History(int id, CancellationToken ct)
    {
        var site = await db.SecurityMonitorSites.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct);
        if (site == null) return NotFound();
        ViewData["Website"] = site.Kind;
        ViewData["CoopName"] = await db.SecurityMonitorCoops.Where(coop => coop.Id == site.SecurityMonitorCoopId)
            .Select(coop => coop.Name).SingleOrDefaultAsync(ct);
        return View(await db.SecurityMonitorOutages.AsNoTracking().Where(outage => outage.SiteId == id)
            .OrderByDescending(outage => outage.StartedAtUtc).Take(100).ToListAsync(ct));
    }

    [HttpGet, RequireMenu("SecurityMonitor.Edit")]
    public async Task<IActionResult> Edit(int? id, CancellationToken ct)
    {
        if (!id.HasValue) return View(new SecurityMonitorForm());
        var coop = await db.SecurityMonitorCoops.AsNoTracking().Include(item => item.Sites)
            .SingleOrDefaultAsync(item => item.Id == id, ct);
        if (coop == null) return NotFound();
        ViewData["CoopId"] = coop.Id;
        return View(new SecurityMonitorForm
        {
            Name = coop.Name,
            WebInfo = coop.Sites.FirstOrDefault(site => site.Kind == nameof(SecurityMonitorForm.WebInfo))?.Url,
            WebMember = coop.Sites.FirstOrDefault(site => site.Kind == nameof(SecurityMonitorForm.WebMember))?.Url,
            WebAdmin = coop.Sites.FirstOrDefault(site => site.Kind == nameof(SecurityMonitorForm.WebAdmin))?.Url
        });
    }

    [HttpPost, ValidateAntiForgeryToken, RequireMenu("SecurityMonitor.Edit")]
    public async Task<IActionResult> Edit(int? id, SecurityMonitorForm form, CancellationToken ct)
    {
        ViewData["CoopId"] = id;
        var urls = new Dictionary<string, string?>
        {
            [nameof(form.WebInfo)] = form.WebInfo?.Trim(),
            [nameof(form.WebMember)] = form.WebMember?.Trim(),
            [nameof(form.WebAdmin)] = form.WebAdmin?.Trim()
        };
        foreach (var (kind, value) in urls)
            if (!string.IsNullOrEmpty(value) && !SecurityUptimeProbe.TryGetUrl(value, out _))
                ModelState.AddModelError(kind, "กรุณาใช้ URL HTTP หรือ HTTPS ของโดเมนสาธารณะ โดยเว้น query string และใช้พอร์ตมาตรฐาน");
        if (!ModelState.IsValid) return View(form);

        var coop = id.HasValue
            ? await db.SecurityMonitorCoops.Include(item => item.Sites).SingleOrDefaultAsync(item => item.Id == id, ct)
            : new SecurityMonitorCoop();
        if (coop == null) return NotFound();
        coop.Name = form.Name.Trim();
        foreach (var (kind, value) in urls)
        {
            var site = coop.Sites.FirstOrDefault(item => item.Kind == kind);
            if (site == null)
            {
                site = new SecurityMonitorSite { Kind = kind };
                coop.Sites.Add(site);
            }

            var url = string.IsNullOrEmpty(value) ? null : value;
            if (site.Url == url) continue;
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
            site.ResponseMilliseconds = null;
            site.ConsecutiveFailures = 0;
            site.DownSinceUtc = null;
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
    public async Task<IActionResult> TestUrl(string url, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 1000 || !SecurityUptimeProbe.TryGetUrl(url, out _))
            return BadRequest(new { detail = "กรุณาระบุ URL HTTP หรือ HTTPS ของโดเมนสาธารณะ" });
        return Json(await SecurityUptimeProbe.CheckAsync(url, ct));
    }
}
