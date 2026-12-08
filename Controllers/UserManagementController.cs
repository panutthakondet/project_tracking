using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectTracking.Data;
using ProjectTracking.Models;
using ProjectTracking.Helpers;
using Microsoft.AspNetCore.Http;
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using System.Threading.Tasks;
using ProjectTracking.Middleware;

namespace ProjectTracking.Controllers
{
    public class UserManagementController : Controller
    {
        private readonly AppDbContext _context;
        private readonly Services.EmailService _emailService;
        private readonly ILogger<UserManagementController> _logger;

        public UserManagementController(
            AppDbContext context,
            Services.EmailService emailService,
            ILogger<UserManagementController> logger)
        {
            _context = context;
            _emailService = emailService;
            _logger = logger;
        }

        private bool IsLoggedIn() => HttpContext.Session.GetInt32("UserId") != null;

        private bool IsAdmin()
        {
            var role = HttpContext.Session.GetString("Role") ?? "";
            return role.Equals("ADMIN", StringComparison.OrdinalIgnoreCase);
        }

        private IActionResult? GuardAdmin()
        {
            if (!IsLoggedIn())
            {
                var returnUrl = HttpContext.Request.Path.Value ?? "/";
                return RedirectToAction("Login", "Auth", new { returnUrl });
            }

            if (!IsAdmin())
                return RedirectToAction("Index", "Home");

            return null;
        }

        private static void SetUserEmpId(LoginUser user, int? empId)
        {
            if (user == null) return;

            var t = user.GetType();
            var p = t.GetProperty("EmpId")
                ?? t.GetProperty("Emp_id")
                ?? t.GetProperty("EmpID")
                ?? t.GetProperty("emp_id");

            if (p == null || !p.CanWrite) return;

            // Support both int and nullable int properties
            var targetType = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
            object? value = empId;
            if (empId == null)
            {
                value = null;
            }
            else if (targetType == typeof(int))
            {
                value = empId.Value;
            }

            p.SetValue(user, value);
        }

        private static int? GetUserEmpId(LoginUser user)
        {
            if (user == null) return null;

            var t = user.GetType();
            var p = t.GetProperty("EmpId")
                ?? t.GetProperty("Emp_id")
                ?? t.GetProperty("EmpID")
                ?? t.GetProperty("emp_id");

            if (p == null || !p.CanRead) return null;

            var val = p.GetValue(user);
            if (val == null) return null;

            if (val is int i) return i;

            // Handle numeric values and nullable ints safely
            if (int.TryParse(val.ToString(), out var parsed)) return parsed;
            return null;
        }

        [HttpGet]
        [RequireMenu("UserManagement.Index")]
        public async Task<IActionResult> Index(string? department, int? employeeId)
        {
            var guard = GuardAdmin();
            if (guard != null) return guard;

            var departments = await _context.ProjectDepartments
                .AsNoTracking()
                .Where(row => row.IsActive)
                .OrderBy(row => row.SortOrder)
                .ThenBy(row => row.DepartmentName)
                .ToListAsync();
            var employees = await _context.Employees
                .AsNoTracking()
                .Include(employee => employee.Department)
                .OrderBy(employee => employee.EmpName)
                .ThenBy(employee => employee.EmpId)
                .ToListAsync();
            var users = await _context.LoginUsers
                .AsNoTracking()
                .OrderByDescending(u => u.UserId)
                .ToListAsync();

            var employeeById = employees.ToDictionary(employee => employee.EmpId);
            var employeeByLoginUserId = employees
                .Where(employee => employee.LoginUserId.HasValue)
                .GroupBy(employee => employee.LoginUserId!.Value)
                .ToDictionary(group => group.Key, group => group.First());

            Employee? ResolveEmployee(LoginUser user)
            {
                if (user.EmpId.HasValue
                    && employeeById.TryGetValue(user.EmpId.Value, out var employeeByEmpId))
                {
                    return employeeByEmpId;
                }

                return employeeByLoginUserId.TryGetValue(user.UserId, out var employeeByUserId)
                    ? employeeByUserId
                    : null;
            }

            var selectedDepartment = (department ?? "all").Trim();
            int? selectedDepartmentId = null;
            if (string.Equals(selectedDepartment, "unassigned", StringComparison.OrdinalIgnoreCase))
            {
                selectedDepartment = "unassigned";
            }
            else if (int.TryParse(selectedDepartment, out var parsedDepartmentId)
                && departments.Any(row => row.DepartmentId == parsedDepartmentId))
            {
                selectedDepartmentId = parsedDepartmentId;
                selectedDepartment = parsedDepartmentId.ToString();
            }
            else
            {
                selectedDepartment = "all";
            }

            var employeeOptions = employees.AsEnumerable();
            if (selectedDepartment == "unassigned")
            {
                employeeOptions = employeeOptions.Where(employee => !employee.DepartmentId.HasValue);
                users = users
                    .Where(user => ResolveEmployee(user)?.DepartmentId.HasValue != true)
                    .ToList();
            }
            else if (selectedDepartmentId.HasValue)
            {
                employeeOptions = employeeOptions
                    .Where(employee => employee.DepartmentId == selectedDepartmentId.Value);
                users = users
                    .Where(user => ResolveEmployee(user)?.DepartmentId == selectedDepartmentId.Value)
                    .ToList();
            }

            var employeeOptionList = employeeOptions
                .OrderBy(employee => employee.EmpName)
                .ThenBy(employee => employee.EmpId)
                .ToList();
            var selectedEmployeeId = employeeId.HasValue
                && employeeOptionList.Any(employee => employee.EmpId == employeeId.Value)
                    ? employeeId
                    : null;
            if (selectedEmployeeId.HasValue)
            {
                users = users
                    .Where(user => ResolveEmployee(user)?.EmpId == selectedEmployeeId.Value)
                    .ToList();
            }

            ViewBag.ProjectDepartments = departments;
            ViewBag.SelectedDepartment = selectedDepartment;
            ViewBag.EmployeeOptions = employeeOptionList;
            ViewBag.SelectedEmployeeId = selectedEmployeeId;
            ViewBag.UserEmployees = users.ToDictionary(
                user => user.UserId,
                user => ResolveEmployee(user));

            return View(users);
        }

        [HttpGet]
        [RequireMenu("UserManagement.Index")]
        public async Task<IActionResult> Create()
        {
            var guard = GuardAdmin();
            if (guard != null) return guard;

            ViewBag.Employees = await _context.Employees
                .AsNoTracking()
                .Where(e => e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                .OrderBy(e => e.EmpName)
                .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                .ToListAsync();

            return View();
        }

        // ✅ CREATE POST (hash password + create verify token)
        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("UserManagement.Index")]
        public async Task<IActionResult> Create(
            string username,
            string email,
            string password,
            string confirmPassword,
            string role,
            string status,
            int? emp_id)
        {
            var guard = GuardAdmin();
            if (guard != null) return guard;

            username = (username ?? "").Trim();
            email = (email ?? "").Trim();
            password = (password ?? "").Trim();
            confirmPassword = (confirmPassword ?? "").Trim();
            role = (role ?? "USER").Trim().ToUpperInvariant();
            status = (status ?? "ACTIVE").Trim().ToUpperInvariant();

            if (string.IsNullOrWhiteSpace(username))
            {
                ViewBag.Error = "❌ กรุณากรอก Username";
                ViewBag.Employees = await _context.Employees
                    .AsNoTracking()
                    .Where(e => e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                    .OrderBy(e => e.EmpName)
                    .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                    .ToListAsync();
                return View();
            }

            if (string.IsNullOrWhiteSpace(email))
            {
                ViewBag.Error = "❌ กรุณากรอก Email";
                ViewBag.Employees = await _context.Employees
                    .AsNoTracking()
                    .Where(e => e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                    .OrderBy(e => e.EmpName)
                    .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                    .ToListAsync();
                return View();
            }

            if (!email.Contains("@"))
            {
                ViewBag.Error = "❌ รูปแบบ Email ไม่ถูกต้อง";
                ViewBag.Employees = await _context.Employees
                    .AsNoTracking()
                    .Where(e => e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                    .OrderBy(e => e.EmpName)
                    .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                    .ToListAsync();
                return View();
            }

            if (string.IsNullOrWhiteSpace(password))
            {
                ViewBag.Error = "❌ กรุณากรอก Password";
                ViewBag.Employees = await _context.Employees
                    .AsNoTracking()
                    .Where(e => e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                    .OrderBy(e => e.EmpName)
                    .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                    .ToListAsync();
                return View();
            }

            if (password != confirmPassword)
            {
                ViewBag.Error = "❌ Password และ Confirm Password ไม่ตรงกัน";
                ViewBag.Employees = await _context.Employees
                    .AsNoTracking()
                    .Where(e => e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                    .OrderBy(e => e.EmpName)
                    .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                    .ToListAsync();
                return View();
            }

            if (role != "USER" && role != "ADMIN") role = "USER";
            if (status != "ACTIVE" && status != "INACTIVE") status = "ACTIVE";

            var usernameExists = await _context.LoginUsers
                .AsNoTracking()
                .AnyAsync(u => u.Username == username);

            if (usernameExists)
            {
                ViewBag.Error = "❌ Username นี้มีอยู่แล้ว";
                ViewBag.Employees = await _context.Employees
                    .AsNoTracking()
                    .Where(e => e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                    .OrderBy(e => e.EmpName)
                    .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                    .ToListAsync();
                return View();
            }

            var emailExists = await _context.LoginUsers
                .AsNoTracking()
                .AnyAsync(u => u.Email == email);

            if (emailExists)
            {
                ViewBag.Error = "❌ Email นี้มีอยู่แล้ว";
                ViewBag.Employees = await _context.Employees
                    .AsNoTracking()
                    .Where(e => e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                    .OrderBy(e => e.EmpName)
                    .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                    .ToListAsync();
                return View();
            }

            if (emp_id == null)
            {
                ViewBag.Error = "❌ กรุณาเลือก Employee";
                ViewBag.Employees = await _context.Employees
                    .AsNoTracking()
                    .Where(e => e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                    .OrderBy(e => e.EmpName)
                    .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                    .ToListAsync();
                return View();
            }

            var passwordHash = SecurityHelper.HashPassword(password);

            // ✅ สร้าง token ส่งเมล แล้วเก็บ hash ลง DB
            var token = SecurityHelper.GenerateToken(32);
            var tokenHash = SecurityHelper.Sha256(token);
            var expire = DateTime.Now.AddHours(24);

            var user = new LoginUser
            {
                Username = username,
                Email = email,

                Password = passwordHash,
                Role = role,
                Status = status,
                CreatedAt = DateTime.Now,
                // EmpId assignment removed

                EmailVerified = false,
                VerifyTokenHash = tokenHash,
                VerifyTokenExpire = expire
            };
            SetUserEmpId(user, emp_id);

            _context.LoginUsers.Add(user);
            await _context.SaveChangesAsync();   // must save first to get user.UserId

            // --- Sync employee.login_user_id ---
            if (emp_id != null)
            {
                // Clear any employee previously linked to this user (safety)
                await _context.Database.ExecuteSqlRawAsync(
                    "UPDATE employee SET login_user_id = NULL WHERE login_user_id = {0}",
                    user.UserId);

                // Link selected employee to this user
                await _context.Database.ExecuteSqlRawAsync(
                    "UPDATE employee SET login_user_id = {0} WHERE emp_id = {1}",
                    user.UserId, emp_id);
            }
            // ------------------------------------

            await SendVerifyEmailSafeAsync(username, email, token, isReverify: false);

            return RedirectToAction("Index");
        }

        private async Task SendVerifyEmailSafeAsync(string username, string email, string token, bool isReverify)
        {
            var verifyUrl = $"{Request.Scheme}://{Request.Host}/Auth/VerifyEmail?token={Uri.EscapeDataString(token)}&username={Uri.EscapeDataString(username)}";
            var subject = "Verify your email - ProjectTracking";

            var body = isReverify
                ? $@"
สวัสดี {username}

มีการแก้ไขข้อมูลผู้ใช้ กรุณายืนยันอีเมลอีกครั้ง (ภายใน 24 ชั่วโมง):
{verifyUrl}

หากคุณไม่ได้เป็นผู้ขอแก้ไข สามารถละเว้นอีเมลนี้ได้
"
                : $@"
สวัสดี {username}

กรุณายืนยันอีเมล โดยคลิกลิงก์ด้านล่าง (ภายใน 24 ชั่วโมง):
{verifyUrl}

หากคุณไม่ได้เป็นผู้ขอสร้างบัญชีนี้ สามารถละเว้นอีเมลนี้ได้
";

            try
            {
                if (!await _emailService.SendAsync(email, subject, body))
                {
                    TempData["Error"] = "บันทึกผู้ใช้แล้ว แต่ระบบปิดการส่งอีเมลยืนยันไว้";
                    return;
                }
                TempData["Success"] = isReverify
                    ? "✅ แก้ไขผู้ใช้แล้ว และส่งอีเมลยืนยันใหม่เรียบร้อย"
                    : "✅ สร้างผู้ใช้แล้ว และส่งอีเมลยืนยันเรียบร้อย";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Verify email send failed. Username={Username}, Email={Email}", username, email);
                TempData["Error"] = isReverify
                    ? "⚠️ แก้ไขผู้ใช้แล้ว แต่ส่งอีเมลยืนยันใหม่ไม่สำเร็จ (โปรดตรวจสอบการตั้งค่า SMTP/Email Service)"
                    : "⚠️ สร้างผู้ใช้แล้ว แต่ส่งอีเมลยืนยันไม่สำเร็จ (โปรดตรวจสอบการตั้งค่า SMTP/Email Service)";
            }
        }

        // =====================================================
        // EDIT (GET)
        // =====================================================
        [HttpGet]
        [RequireMenu("UserManagement.Index")]
        public async Task<IActionResult> Edit(string username)
        {
            var guard = GuardAdmin();
            if (guard != null) return guard;

            username = (username ?? "").Trim();
            if (string.IsNullOrWhiteSpace(username))
                return RedirectToAction(nameof(Index));

            var user = await _context.LoginUsers
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Username == username);

            if (user == null) return NotFound();

            // Resolve current employee id for this user.
            // 1) Prefer login_user.emp_id (if the model has it)
            var currentEmpId = GetUserEmpId(user);

            // 2) Fallback: resolve via Employees table using login_user_id
            if (currentEmpId == null)
            {
                currentEmpId = await _context.Employees
                    .FromSqlRaw("SELECT * FROM employee WHERE login_user_id = {0}", user.UserId)
                    .AsNoTracking()
                    .Select(e => (int?)e.EmpId)
                    .FirstOrDefaultAsync();
            }

            var employees = await _context.Employees
                .AsNoTracking()
                .Where(e => e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                .OrderBy(e => e.EmpName)
                .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                .ToListAsync();

            ViewBag.Employees = employees;
            ViewBag.EmployeesCount = employees.Count;
            ViewBag.CurrentEmpId = currentEmpId;

            _logger.LogInformation("[UserManagement/Edit GET] username={Username} currentEmpId={CurrentEmpId} employeesCount={EmployeesCount}", username, currentEmpId, employees.Count);

            // ✅ Use dedicated view: Views/UserManagement/Edit.cshtml
            return View(user);
        }

        // =====================================================
        // EDIT (POST) - Force re-verify after edit
        // =====================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("UserManagement.Index")]
        public async Task<IActionResult> Edit(
            string originalUsername,
            string email,
            string password,
            string confirmPassword,
            string role,
            string status,
            int? emp_id)
        {
            var guard = GuardAdmin();
            if (guard != null) return guard;

            originalUsername = (originalUsername ?? "").Trim();
            email = (email ?? "").Trim();
            password = (password ?? "").Trim();
            confirmPassword = (confirmPassword ?? "").Trim();
            role = (role ?? "USER").Trim().ToUpperInvariant();
            status = (status ?? "ACTIVE").Trim().ToUpperInvariant();

            if (string.IsNullOrWhiteSpace(originalUsername))
            {
                TempData["Error"] = "❌ ไม่พบ Username สำหรับแก้ไข";
                return RedirectToAction(nameof(Index));
            }

            var user = await _context.LoginUsers.FirstOrDefaultAsync(x => x.Username == originalUsername);
            if (user == null) return NotFound();
            if (string.IsNullOrWhiteSpace(email) || !email.Contains("@"))
            {
                ViewBag.Error = "❌ รูปแบบ Email ไม่ถูกต้อง";
                user.Email = email;
                user.Role = role;
                user.Status = status;
                ViewBag.Employees = await _context.Employees
                    .AsNoTracking()
                    .Where(e => (e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                                || (emp_id != null && e.EmpId == emp_id.Value))
                    .OrderBy(e => e.EmpName)
                    .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                    .ToListAsync();
                return View("Edit", user);
            }

            if (role != "USER" && role != "ADMIN") role = "USER";
            if (status != "ACTIVE" && status != "INACTIVE") status = "ACTIVE";

            // Prevent duplicate email with other users
            var emailExists = await _context.LoginUsers.AsNoTracking()
                .AnyAsync(u => u.Email == email && u.Username != originalUsername);
            if (emailExists)
            {
                ViewBag.Error = "❌ Email นี้มีอยู่แล้ว";
                user.Email = email;
                user.Role = role;
                user.Status = status;
                ViewBag.Employees = await _context.Employees
                    .AsNoTracking()
                    .Where(e => (e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                                || (emp_id != null && e.EmpId == emp_id.Value))
                    .OrderBy(e => e.EmpName)
                    .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                    .ToListAsync();
                return View("Edit", user);
            }

            // Update fields
            user.Email = email;
            user.Role = role;
            user.Status = status;

            if (emp_id == null)
            {
                ViewBag.Error = "❌ กรุณาเลือก Employee";
                ViewBag.Employees = await _context.Employees
                    .AsNoTracking()
                    .Where(e => (e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                                || (emp_id != null && e.EmpId == emp_id.Value))
                    .OrderBy(e => e.EmpName)
                    .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                    .ToListAsync();
                user.Email = email;
                user.Role = role;
                user.Status = status;
                return View("Edit", user);
            }
            SetUserEmpId(user, emp_id);

            // Optional password change
            if (!string.IsNullOrWhiteSpace(password) || !string.IsNullOrWhiteSpace(confirmPassword))
            {
                if (password != confirmPassword)
                {
                    ViewBag.Error = "❌ Password และ Confirm Password ไม่ตรงกัน";
                    user.Email = email;
                    user.Role = role;
                    user.Status = status;
                    ViewBag.Employees = await _context.Employees
                        .AsNoTracking()
                        .Where(e => (e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                                    || (emp_id != null && e.EmpId == emp_id.Value))
                        .OrderBy(e => e.EmpName)
                        .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                        .ToListAsync();
                    return View("Edit", user);
                }

                if (string.IsNullOrWhiteSpace(password))
                {
                    ViewBag.Error = "❌ กรุณากรอก Password";
                    user.Email = email;
                    user.Role = role;
                    user.Status = status;
                    ViewBag.Employees = await _context.Employees
                        .AsNoTracking()
                        .Where(e => (e.Status != null && e.Status.Trim().ToUpper() == "ACTIVE")
                                    || (emp_id != null && e.EmpId == emp_id.Value))
                        .OrderBy(e => e.EmpName)
                        .Select(e => new { emp_id = e.EmpId, emp_name = e.EmpName })
                        .ToListAsync();
                    return View("Edit", user);
                }

                user.Password = SecurityHelper.HashPassword(password);
            }

            // ✅ Force re-verify
            user.EmailVerified = false;
            var token = SecurityHelper.GenerateToken(32);
            user.VerifyTokenHash = SecurityHelper.Sha256(token);
            user.VerifyTokenExpire = DateTime.Now.AddHours(24);

            await _context.SaveChangesAsync();
            await SendVerifyEmailSafeAsync(user.Username, email, token, isReverify: true);

            return RedirectToAction(nameof(Index));
        }

        // =====================================================
        // PERMISSIONS (GET)
        // =====================================================
        [HttpGet]
        [RequireMenu("UserManagement.Permissions")]
        public async Task<IActionResult> Permissions(string username)
        {
            var guard = GuardAdmin();
            if (guard != null) return guard;

            username = (username ?? "").Trim();
            if (string.IsNullOrWhiteSpace(username))
                return RedirectToAction(nameof(Index));

            var user = await _context.LoginUsers
                .AsNoTracking()
                .FirstOrDefaultAsync(x => x.Username == username);

            if (user == null) return NotFound();

            var allMenusRaw = MenuScanner.ScanMenus() ?? new List<(string Key, string Label)>();

            if (!allMenusRaw.Any())
            {
                _logger.LogWarning("MenuScanner returned no permission keys.");
            }

            var groupedMenus = allMenusRaw
                .GroupBy(x => x.Key.Split('.')[0])
                .Select(g => new
                {
                    Controller = g.Key,
                    ControllerLabel = TranslateMenuKey(g.Key + ".Index").Split(" - ")[0],
                    Items = g.Select(x => new
                    {
                        Key = x.Key,
                        Label = TranslateMenuKey(x.Key),
                        Action = x.Key.Contains(".") ? x.Key.Split('.')[1] : x.Key
                    })
                    .OrderBy(x => GetMenuActionOrder(x.Action))
                    .ThenBy(x => x.Action)
                    .ToList()
                })
                .OrderBy(x => GetMenuControllerOrder(x.Controller))
                .ThenBy(x => x.Controller)
                .ToList();

            var selected = await _context.UserMenus
                .AsNoTracking()
                .Where(x => x.Username != null
                         && x.Username.Trim().ToLower() == username.ToLower()
                         && x.MenuKey != null
                         && x.MenuKey.Trim() != "")
                .Select(x => x.MenuKey)
                .ToListAsync();

            var selectedSet = new HashSet<string>(
                selected.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()),
                StringComparer.OrdinalIgnoreCase
            );

            ViewBag.Username = username;
            ViewBag.GroupedMenus = groupedMenus;
            ViewBag.SelectedMenus = selectedSet;

            return View();
        }

        // =====================================================
        // PERMISSIONS (POST)
        // =====================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("UserManagement.Permissions")]
        public async Task<IActionResult> Permissions(string username, List<string>? menus)
        {
            var guard = GuardAdmin();
            if (guard != null) return guard;

            username = (username ?? "").Trim();
            if (string.IsNullOrWhiteSpace(username))
                return RedirectToAction(nameof(Index));

            var userExists = await _context.LoginUsers.AsNoTracking().AnyAsync(x => x.Username == username);
            if (!userExists) return NotFound();

            var oldRows = await _context.UserMenus
                .Where(x => x.Username != null && x.Username.Trim().ToLower() == username.ToLower())
                .ToListAsync();

            if (oldRows.Any())
                _context.UserMenus.RemoveRange(oldRows);

            var cleaned = (menus ?? new List<string>())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            foreach (var key in cleaned)
            {
                _context.UserMenus.Add(new UserMenu
                {
                    Username = username,
                    MenuKey = key
                });
            }

            await _context.SaveChangesAsync();

            TempData["Success"] = "✅ บันทึกสิทธิเมนูเรียบร้อย";
            return RedirectToAction(nameof(Index));
        }

        // =====================================================
        // DELETE (POST)
        // =====================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("UserManagement.Index")]
        public async Task<IActionResult> Delete(string username)
        {
            var guard = GuardAdmin();
            if (guard != null) return guard;

            username = (username ?? "").Trim();
            if (string.IsNullOrWhiteSpace(username))
                return RedirectToAction(nameof(Index));

            // Optional: prevent deleting yourself (comment out if you want to allow)
            var currentUsername = (HttpContext.Session.GetString("Username") ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(currentUsername) &&
                currentUsername.Equals(username, StringComparison.OrdinalIgnoreCase))
            {
                TempData["Error"] = "❌ ไม่สามารถลบผู้ใช้ที่กำลังล็อกอินอยู่ได้";
                return RedirectToAction(nameof(Index));
            }

            var user = await _context.LoginUsers.FirstOrDefaultAsync(x => x.Username == username);
            if (user == null)
            {
                TempData["Error"] = "❌ ไม่พบผู้ใช้งาน";
                return RedirectToAction(nameof(Index));
            }

            // Remove permissions first
            var menus = await _context.UserMenus
                .Where(x => x.Username != null && x.Username.Trim().ToLower() == username.ToLower())
                .ToListAsync();
            if (menus.Any())
                _context.UserMenus.RemoveRange(menus);

            _context.LoginUsers.Remove(user);

            try
            {
                await _context.SaveChangesAsync();
                TempData["Success"] = $"✅ ลบผู้ใช้งาน {username} เรียบร้อย";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Delete user failed. Username={Username}", username);
                TempData["Error"] = "⚠️ ลบผู้ใช้งานไม่สำเร็จ (โปรดตรวจสอบฐานข้อมูล/ความสัมพันธ์ข้อมูล)";
            }

            return RedirectToAction(nameof(Index));
        }

        private static int GetMenuControllerOrder(string controller)
        {
            return controller switch
            {
                "Home" => 10,
                "Projects" => 20,
                "SecurityScans" => 22,
                "ProjectStatus" => 25,
                "RequirementBoard" => 15,
                "ProjectDocuments" => 30,
                "ProjectPhases" => 40,
                "PhaseAssigns" => 50,
                "PhaseWorkload" => 55,
                "PhaseStatusReport" => 60,
                "PhaseCalendar" => 70,
                "ProjectIssues" => 90,
                "SupportOrders" => 100,
                "SupportOrdersDev" => 110,
                "Meetings" => 120,
                "FieldService" => 125,
                "Attendance" => 130,
                "Followups" => 140,
                "Employees" => 150,
                "EmployeeDocuments" => 155,
                "IssueDashboard" => 160,
                "Dashboard" => 170,
                "Reports" => 190,
                "TestScenarios" => 200,
                "TestScenarioTemplates" => 210,
                "TestTemplateGroups" => 220,
                "TestTemplateGroupControls" => 215,
                "Settings" => 225,
                "AttendanceHolidays" => 226,
                "UserManagement" => 230,
                "TelegramNotificationSettings" => 236,
                "NotificationSendLogs" => 237,
                "SystemConfigs" => 238,
                "StatusApprovals" => 239,
                _ => 999
            };
        }

        private static int GetMenuActionOrder(string action)
        {
            return action switch
            {
                "Index" => 10,
                "Appearance" => 15,
                "ViewOnly" => 20,
                "LineOverdue" => 25,
                "View" => 30,
                "Details" => 40,
                "Show" => 45,
                "Create" => 50,
                "Result" => 55,
                "GroupCreate" => 51,
                "CalendarCreate" => 52,
                "Edit" => 60,
                "GroupEdit" => 61,
                "CalendarEdit" => 62,
                "Toggle" => 65,
                "Delete" => 70,
                "GroupDelete" => 71,
                "CalendarDelete" => 72,
                "DeleteAll" => 75,
                "Upload" => 80,
                "Preview" => 90,
                "Download" => 100,
                "Import" => 110,
                "Export" => 120,
                "Print" => 130,
                "SendMail" => 140,
                "Map" => 150,
                "Dashboard" => 160,
                "Calendar" => 165,
                "Report" => 170,
                "Log" => 190,
                "Done" => 200,
                "History" => 210,
                "Sort" => 220,
                "Permissions" => 230,
                "Executive" => 240,
                _ => 999
            };
        }

        private string TranslateMenuKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return key;

            if (key == "SecurityScans.Delete") return "ตรวจความปลอดภัยโครงการ - ลบระบบ เวอร์ชัน ประวัติรอบสแกนและรายงาน (ไม่ลบ Issue)";
            if (key == "SecurityScans.ApproveHosts") return "ตรวจความปลอดภัยโครงการ - อนุมัติและถอนโดเมนเว็บไซต์สำหรับสแกน";
            if (key == "SecurityMonitor.Index") return "Security Monitor - ดูสถานะเว็บไซต์และประวัติการล่ม";
            if (key == "SecurityMonitor.Edit") return "Security Monitor - จัดการสหกรณ์และทดสอบ URL";
            if (key == "SecurityScans.Index") return "ตรวจความปลอดภัยโครงการ - เข้าใช้งานและดูรายงาน";
            if (key == "SecurityScans.Edit") return "ตรวจความปลอดภัยโครงการ - จัดการระบบ เวอร์ชัน สั่งสแกน และติดตามผล";
            if (key == "SecurityScans.CreateIssues") return "ตรวจความปลอดภัยโครงการ - สร้างและเชื่อม Issues (ต้องมีสิทธิ์สร้างปัญหาโครงการด้วย)";
            if (key == "SecurityScans.ViewAllProjects") return "ตรวจความปลอดภัยโครงการ - เข้าถึงทุกโครงการ รวมโครงการที่ไม่ได้อยู่ในทีม";

            var parts = key.Split('.');
            if (parts.Length < 2) return key;

            var controller = parts[0];
            var action = parts[1];

            var controllerTh = controller switch
            {
                "Home" => "Dashboard",
                "Employees" => "พนักงาน",
                "EmployeeDocuments" => "เอกสารพนักงาน",
                "Projects" => "โครงการ",
                "SecurityScans" => "ตรวจความปลอดภัยโครงการ",
                "ProjectStatus" => "สถานะโครงการ",
                "ProjectDocuments" => "เอกสารโครงการ",
                "ProjectPhases" => "งวดงาน",
                "PhaseAssigns" => "มอบหมายงวดงาน",
                "PhaseStatusReport" => "รายงานสถานะงาน",
                "PhaseCalendar" => "ปฏิทินกำหนดส่งงาน",
                "PhaseWorkload" => "แผนงานทีม",
                "ProjectIssues" => "ปัญหาโครงการ",
                "IssueDashboard" => "ภาพรวมปัญหา",
                "SupportOrders" => "งานรับประกัน",
                "SupportOrdersDev" => "งานรับประกัน Dev",
                "Meetings" => "การประชุม",
                "MeetingRoom" => "ห้องประชุม",
                "FieldService" => "งานออกไซต์ MA",
                "RequirementBoard" => "Project Board",
                "Attendance" => "ลงเวลา",
                "Followups" => "งานติดตาม",
                "Dashboard" => "แดชบอร์ด",
                "Reports" => "รายงาน",
                "TestScenarios" => "สถานการณ์ทดสอบ",
                "TestScenarioTemplates" => "แม่แบบทดสอบ",
                "TestTemplateGroups" => "กลุ่มแม่แบบ",
                "TestTemplateGroupControls" => "ชุดแม่แบบ",
                "Settings" => "Settings",
                "AttendanceHolidays" => "จัดการวันหยุด",
                "UserManagement" => "ผู้ใช้งาน",
                "TelegramNotificationSettings" => "Telegram Notification",
                "NotificationSendLogs" => "Notification Send Logs",
                "SystemConfigs" => "System Config",
                "StatusApprovals" => "อนุมัติสถานะ",
                _ => controller
            };

            var actionTh = action switch
            {
                "Index" => "เข้าใช้งาน",
                "Appearance" => "ธีมและหน้าตา",
                "ViewOnly" => "ดูรายงาน",
                "LineOverdue" => "แจ้งเตือนงานล่าช้า",
                "View" => "ดูรายละเอียด",
                "Show" => "ดูรายละเอียด",
                "Create" => "เพิ่ม",
                "Result" => "ส่งผลการเข้าปฏิบัติงาน",
                "Calendar" => "ปฏิทินงานบริการ",
                "Report" => "รายงานงานบริการ",
                "GroupCreate" => "สร้าง Group ปฏิทิน",
                "CalendarCreate" => "สร้าง Calendar",
                "Edit" => "แก้ไข",
                "GroupEdit" => "แก้ไข Group ปฏิทิน",
                "CalendarEdit" => "แก้ไข Calendar",
                "Toggle" => "เปิด/ปิดสถานะ",
                "Delete" => "ลบ",
                "GroupDelete" => "ลบ Group ปฏิทิน",
                "CalendarDelete" => "ลบ Calendar",
                "DeleteAll" => "ลบทั้งหมด",
                "Details" => "รายละเอียด",
                "Upload" => "อัปโหลด",
                "Preview" => "ดูไฟล์",
                "Download" => "ดาวน์โหลด",
                "Import" => "นำเข้า",
                "Export" => "ส่งออก",
                "Print" => "พิมพ์รายงาน",
                "SendMail" => "ส่งอีเมล",
                "Map" => "แผนที่/รายงานเวลา",
                "Dashboard" => "Dashboard",
                "DevIndex" => "หน้า Dev",
                "DevDetails" => "รายละเอียด Dev",
                "Log" => "บันทึกประวัติ",
                "Done" => "ปิดงาน",
                "History" => "ประวัติ",
                "Sort" => "จัดลำดับ",
                "Permissions" => "กำหนดสิทธิ์",
                "Workload" => "ภาระงาน",
                "Executive" => "รายงานผู้บริหาร",
                _ => action
            };

            return $"{controllerTh} - {actionTh}";
        }
    }
}
