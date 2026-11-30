using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectTracking.Data;

namespace ProjectTracking.Controllers
{
    public class SystemUpdatesController : BaseController
    {
        private readonly AppDbContext _context;

        private readonly IWebHostEnvironment _environment;

        public SystemUpdatesController(AppDbContext context, IWebHostEnvironment environment)
        {
            _context = context;
            _environment = environment;
        }

        [HttpGet]
        public async Task<IActionResult> Board(CancellationToken cancellationToken)
        {
            var userId = HttpContext.Session.GetInt32("UserId");
            if (userId == null) return RedirectToAction("Login", "Auth");

            var today = DateTime.UtcNow.AddHours(7).Date;
            var announcements = await _context.ActiveAnnouncementsForUser(userId.Value, today)
                .OrderByDescending(x => x.StartDate)
                .ThenByDescending(x => x.UpdateId)
                .ToListAsync(cancellationToken);

            return View(announcements);
        }

        [HttpGet]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
        public async Task<IActionResult> AnnouncementImage(int id, CancellationToken cancellationToken)
        {
            var userId = HttpContext.Session.GetInt32("UserId");
            if (userId == null) return NotFound();

            var canManage = string.Equals(HttpContext.Session.GetString("Role")?.Trim(), "ADMIN", StringComparison.OrdinalIgnoreCase)
                || (HttpContext.Session.GetString("Menus") ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Contains("SystemConfigs.Index", StringComparer.OrdinalIgnoreCase);
            var today = DateTime.UtcNow.AddHours(7).Date;
            var announcements = _context.SystemUpdateAnnouncements.AsNoTracking().Where(x => x.UpdateId == id);
            if (!canManage)
            {
                var departmentId = await _context.Employees.AsNoTracking()
                    .Where(x => x.LoginUserId == userId.Value)
                    .Select(x => x.DepartmentId)
                    .FirstOrDefaultAsync(cancellationToken);

                announcements = announcements.Where(x => x.IsActive && x.StartDate <= today
                    && (x.EndDate == null || x.EndDate >= today)
                    && (!x.Departments.Any()
                        || (departmentId.HasValue && x.Departments.Any(d => d.DepartmentId == departmentId.Value))));
            }

            var imagePath = await announcements.Select(x => x.ImagePath).FirstOrDefaultAsync(cancellationToken);
            if (string.IsNullOrEmpty(imagePath)) return NotFound();

            var fileName = Path.GetFileName(imagePath);
            var path = Path.Combine(_environment.ContentRootPath, "App_Data", "announcement-images", fileName);
            var contentType = Path.GetExtension(fileName) switch
            {
                ".jpg" => "image/jpeg",
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => null
            };
            if (contentType == null || !System.IO.File.Exists(path)) return NotFound();

            Response.Headers["X-Content-Type-Options"] = "nosniff";
            return PhysicalFile(path, contentType);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Acknowledge(List<int> updateIds, string? returnUrl = null)
        {
            var userId = HttpContext.Session.GetInt32("UserId");
            if (userId == null)
                return RedirectToAction("Login", "Auth");

            var ids = (updateIds ?? new List<int>())
                .Where(id => id > 0)
                .Distinct()
                .ToList();

            if (ids.Count == 0)
                return RedirectSafely(returnUrl);

            var now = DateTime.UtcNow.AddHours(7);
            var today = now.Date;
            var activeIds = await _context.SystemUpdateAnnouncements
                .AsNoTracking()
                .Where(x => ids.Contains(x.UpdateId)
                    && x.IsActive
                    && x.StartDate <= today
                    && (x.EndDate == null || x.EndDate >= today))
                .Select(x => x.UpdateId)
                .ToListAsync();

            foreach (var updateId in activeIds)
            {
                // Keep the latest acknowledgment for each user and announcement.
                await _context.Database.ExecuteSqlInterpolatedAsync($@"
                    INSERT INTO system_update_reads (update_id, user_id, read_at)
                    VALUES ({updateId}, {userId.Value}, {now})
                    ON DUPLICATE KEY UPDATE read_at = GREATEST(read_at, VALUES(read_at))");
            }

            return RedirectSafely(returnUrl);
        }

        private IActionResult RedirectSafely(string? returnUrl)
        {
            if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
                return LocalRedirect(returnUrl);

            return RedirectToAction("Index", "Home");
        }
    }
}
