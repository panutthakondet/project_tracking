using Microsoft.AspNetCore.Mvc;
using ProjectTracking.Middleware;
using ProjectTracking.Services;
using ProjectTracking.ViewModels;

namespace ProjectTracking.Controllers
{
    public class SettingsController : BaseController
    {
        private readonly UserThemeService _themeService;

        public SettingsController(UserThemeService themeService)
        {
            _themeService = themeService;
        }

        [HttpGet]
        [RequireMenu("Settings.Appearance")]
        public async Task<IActionResult> Appearance(CancellationToken cancellationToken)
        {
            var userId = HttpContext.Session.GetInt32("UserId");
            if (userId == null)
                return RedirectToAction("Login", "Auth", new { returnUrl = "/Settings/Appearance" });

            var model = await _themeService.GetAppearanceAsync(userId.Value, cancellationToken);
            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("Settings.Appearance")]
        public IActionResult MeetingReminder(bool enabled, int? leadDays)
        {
            if (HttpContext.Session.GetInt32("UserId") is not int userId)
                return RedirectToAction("Login", "Auth", new { returnUrl = "/Settings/Appearance" });

            if (!ModelState.IsValid || leadDays is not (>= 0 and <= UpcomingMeetingReminder.MaxLeadDays))
            {
                TempData["Error"] = $"กรุณาระบุจำนวนวันล่วงหน้าตั้งแต่ 0 ถึง {UpcomingMeetingReminder.MaxLeadDays} วัน";
                return RedirectToAction(nameof(Appearance));
            }

            var options = new CookieOptions
            {
                HttpOnly = true,
                Secure = Request.IsHttps,
                SameSite = SameSiteMode.Lax,
                MaxAge = TimeSpan.FromDays(365),
                Path = "/"
            };
            Response.Cookies.Append(UpcomingMeetingReminder.PreferenceCookie(userId), enabled ? "on" : "off", options);
            Response.Cookies.Append(UpcomingMeetingReminder.LeadDaysCookie(userId),
                leadDays.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), options);
            TempData["Success"] = "บันทึกการตั้งค่าแจ้งเตือนการประชุมแล้ว";
            return RedirectToAction(nameof(Appearance));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("Settings.Appearance")]
        public async Task<IActionResult> Appearance(AppearancePostViewModel model, CancellationToken cancellationToken)
        {
            var userId = HttpContext.Session.GetInt32("UserId");
            if (userId == null)
                return RedirectToAction("Login", "Auth", new { returnUrl = "/Settings/Appearance" });

            var result = await _themeService.SaveAppearanceAsync(userId.Value, model, cancellationToken);
            if (!result.Success)
            {
                TempData["Error"] = result.Message;
                return RedirectToAction(nameof(Appearance));
            }

            TempData["Success"] = result.Message;
            return RedirectToAction(nameof(Appearance));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("Settings.Appearance")]
        public async Task<IActionResult> ResetAppearance(CancellationToken cancellationToken)
        {
            var userId = HttpContext.Session.GetInt32("UserId");
            if (userId == null)
                return RedirectToAction("Login", "Auth", new { returnUrl = "/Settings/Appearance" });

            await _themeService.ResetAppearanceAsync(userId.Value, cancellationToken);
            TempData["Success"] = "กลับไปใช้ธีมเริ่มต้นเรียบร้อยแล้ว";
            return RedirectToAction(nameof(Appearance));
        }
    }
}
