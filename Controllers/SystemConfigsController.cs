using Microsoft.AspNetCore.Mvc;
using ProjectTracking.Services.Security;
using Microsoft.EntityFrameworkCore;
using ProjectTracking.Data;
using ProjectTracking.Middleware;
using ProjectTracking.Models;
using ProjectTracking.Services;
using ProjectTracking.ViewModels;

namespace ProjectTracking.Controllers
{
    public class SystemConfigsController : BaseController
    {
        private readonly AppDbContext _context;

        private readonly IWebHostEnvironment _environment;

        public SystemConfigsController(AppDbContext context, IWebHostEnvironment environment)
        {
            _context = context;
            _environment = environment;
        }

        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> Index(CancellationToken cancellationToken)
        {
            var configs = await _context.SystemConfigs
                .AsNoTracking()
                .OrderBy(x => x.ConfigKey)
                .ToListAsync(cancellationToken);

            var model = new SystemConfigPageViewModel
            {
                Items = configs
                    .Where(x => !string.IsNullOrWhiteSpace(x.ConfigKey)
                        && !x.ConfigKey.Trim().StartsWith("LINE_NOTIFICATION_", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(x.ConfigKey.Trim(), "WEBSITE_MONITOR_FULL_ROUND_MINUTES", StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(x.ConfigKey.Trim(), "WEBSITE_MONITOR_RETRY_MINUTES", StringComparison.OrdinalIgnoreCase))
                    .Select(x => new SystemConfigItemViewModel
                    {
                        ConfigKey = x.ConfigKey!.Trim(),
                        ConfigValue = x.ConfigValue ?? "",
                        Description = x.Description ?? "",
                        Group = GetGroup(x.ConfigKey),
                        UpdatedAt = x.UpdatedAt
                    })
                    .OrderBy(x => GetGroupOrder(x.Group))
                    .ThenBy(x => x.ConfigKey)
                    .ToList()
            };

            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> Save(SystemConfigPostViewModel model, CancellationToken cancellationToken)
        {
            var postedItems = (model.Items ?? new List<SystemConfigInputViewModel>())
                .Where(x => !string.IsNullOrWhiteSpace(x.ConfigKey))
                .Select(x => new SystemConfigInputViewModel
                {
                    ConfigKey = x.ConfigKey.Trim(),
                    ConfigValue = x.ConfigValue?.Trim() ?? "",
                    Description = x.Description?.Trim() ?? ""
                })
                .Where(item => !string.Equals(item.ConfigKey, MeetingReminderBackgroundService.LastAutoRunDateConfigKey,
                    StringComparison.OrdinalIgnoreCase))
                .GroupBy(x => x.ConfigKey, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Last())
                .ToList();

            if (postedItems.Count == 0)
            {
                TempData["Error"] = "ไม่พบรายการค่าระบบสำหรับบันทึก";
                return RedirectToAction(nameof(Index));
            }

            var meetingLeadDays = postedItems.FirstOrDefault(item =>
                string.Equals(item.ConfigKey, MeetingNotificationService.LeadDaysConfigKey, StringComparison.OrdinalIgnoreCase));
            if (meetingLeadDays != null && !MeetingNotificationService.TryParseLeadDays(meetingLeadDays.ConfigValue, out _))
            {
                TempData["Error"] = $"กรุณาระบุจำนวนวันแจ้งเตือนประชุมล่วงหน้าเป็นเลขจำนวนเต็มตั้งแต่ 0 ถึง {MeetingNotificationService.MaxLeadDays}";
                return RedirectToAction(nameof(Index));
            }

            if (postedItems.Any(item => SecurityUptimeWorker.IsIntervalKey(item.ConfigKey) &&
                !SecurityUptimeWorker.TryParseInterval(item.ConfigValue, out _)))
            {
                TempData["Error"] = $"กรุณาระบุรอบตรวจ Website Monitor เป็นเลขจำนวนเต็มตั้งแต่ 1 ถึง {SecurityUptimeWorker.MaxIntervalSeconds} วินาที";
                return RedirectToAction(nameof(Index));
            }

            var keys = postedItems.Select(x => x.ConfigKey).ToList();
            var configs = await _context.SystemConfigs
                .Where(x => x.ConfigKey != null && keys.Contains(x.ConfigKey))
                .ToListAsync(cancellationToken);

            var configByKey = configs
                .Where(x => !string.IsNullOrWhiteSpace(x.ConfigKey))
                .ToDictionary(x => x.ConfigKey!.Trim(), StringComparer.OrdinalIgnoreCase);

            var updatedCount = 0;
            foreach (var item in postedItems)
            {
                if (!configByKey.TryGetValue(item.ConfigKey, out var config))
                    continue;

                config.ConfigValue = item.ConfigValue;
                config.Description = item.Description;
                config.UpdatedAt = DateTime.Now;
                updatedCount++;
            }

            if (updatedCount > 0)
                await _context.SaveChangesAsync(cancellationToken);

            TempData["Success"] = $"บันทึกค่าระบบแล้ว {updatedCount} รายการ";
            return RedirectToAction(nameof(Index));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> ToggleStatus(string? configKey, CancellationToken cancellationToken)
        {
            configKey = (configKey ?? "").Trim();
            if (string.Equals(configKey, MeetingReminderBackgroundService.LastAutoRunDateConfigKey, StringComparison.OrdinalIgnoreCase))
            {
                TempData["Error"] = "รายการนี้อัปเดตโดยระบบ";
                return RedirectToAction(nameof(Index));
            }

            var config = await _context.SystemConfigs
                .FirstOrDefaultAsync(x => x.ConfigKey == configKey, cancellationToken);
            if (config == null)
            {
                TempData["Error"] = "ไม่พบค่าระบบที่ต้องการปรับสถานะ";
                return RedirectToAction(nameof(Index));
            }

            if (!bool.TryParse(config.ConfigValue, out var currentStatus))
            {
                TempData["Error"] = "รายการนี้ไม่ใช่ค่าประเภทเปิดหรือปิดใช้งาน";
                return RedirectToAction(nameof(Index));
            }

            var nextStatus = !currentStatus;
            config.ConfigValue = nextStatus.ToString().ToLowerInvariant();
            config.UpdatedAt = DateTime.Now;
            await _context.SaveChangesAsync(cancellationToken);

            TempData["Success"] = nextStatus ? "ปรับสถานะเป็นเปิดใช้งานแล้ว" : "ปรับสถานะเป็นปิดใช้งานแล้ว";
            return RedirectToAction(nameof(Index));
        }

        [HttpGet]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> MasterData(string? type, CancellationToken cancellationToken)
        {
            var activeSection = (type ?? "").Trim().ToLowerInvariant() switch
            {
                "cooperatives" => "cooperatives",
                "departments" => "departments",
                "employee-document-types" => "employee-document-types",
                "project-document-types" => "project-document-types",
                "announcements" => "announcements",
                _ => "positions"
            };

            var announcementEntities = await _context.SystemUpdateAnnouncements
                .AsNoTracking()
                .Include(x => x.Departments)
                    .ThenInclude(x => x.Department)
                .OrderByDescending(x => x.IsActive)
                .ThenByDescending(x => x.StartDate)
                .ThenByDescending(x => x.UpdateId)
                .ToListAsync(cancellationToken);

            var model = new SystemConfigMasterDataViewModel
            {
                ActiveSection = activeSection,
                Cooperatives = activeSection == "cooperatives"
                    ? await _context.CntMCoops.AsNoTracking().OrderBy(x => x.CoopName)
                        .ThenBy(x => x.CoopId).ToListAsync(cancellationToken)
                    : new(),
                Positions = await _context.EmployeePositions
                    .AsNoTracking()
                    .OrderBy(x => x.SortOrder)
                    .ThenBy(x => x.PositionName)
                    .Select(x => new EmployeePositionConfigViewModel
                    {
                        PositionId = x.PositionId,
                        PositionName = x.PositionName,
                        SortOrder = x.SortOrder,
                        IsActive = x.IsActive,
                        EmployeeCount = x.Employees.Count
                    })
                    .ToListAsync(cancellationToken),
                Departments = await _context.ProjectDepartments
                    .AsNoTracking()
                    .OrderBy(x => x.SortOrder)
                    .ThenBy(x => x.DepartmentName)
                    .Select(x => new ProjectDepartmentConfigViewModel
                    {
                        DepartmentId = x.DepartmentId,
                        DepartmentCode = x.DepartmentCode,
                        DepartmentName = x.DepartmentName,
                        SortOrder = x.SortOrder,
                        IsActive = x.IsActive,
                        EmployeeCount = x.Employees.Count,
                        ProjectCount = x.ProjectLinks.Count
                    })
                    .ToListAsync(cancellationToken),
                EmployeeDocumentTypes = await _context.EmployeeDocumentTypes
                    .AsNoTracking()
                    .OrderBy(x => x.SortOrder)
                    .ThenBy(x => x.DocumentTypeName)
                    .Select(x => new DocumentTypeConfigViewModel
                    {
                        DocumentTypeId = x.DocumentTypeId,
                        DocumentTypeCode = x.DocumentTypeCode,
                        DocumentTypeName = x.DocumentTypeName,
                        SortOrder = x.SortOrder,
                        IsActive = x.IsActive,
                        DocumentCount = _context.EmployeeDocuments.Count(d => d.DocumentType == x.DocumentTypeCode)
                    })
                    .ToListAsync(cancellationToken),
                ProjectDocumentTypes = await _context.ProjectDocumentTypes
                    .AsNoTracking()
                    .OrderBy(x => x.SortOrder)
                    .ThenBy(x => x.DocumentTypeName)
                    .Select(x => new DocumentTypeConfigViewModel
                    {
                        DocumentTypeId = x.DocumentTypeId,
                        DocumentTypeCode = x.DocumentTypeCode,
                        DocumentTypeName = x.DocumentTypeName,
                        SortOrder = x.SortOrder,
                        IsActive = x.IsActive,
                        DocumentCount = _context.ProjectDocuments.Count(d => d.DocumentType == x.DocumentTypeCode)
                    })
                    .ToListAsync(cancellationToken),
                Announcements = announcementEntities
                    .Select(x => new SystemUpdateAnnouncementConfigViewModel
                    {
                        UpdateId = x.UpdateId,
                        Version = x.Version ?? "",
                        Title = x.Title,
                        Summary = x.Summary ?? "",
                        ImagePath = x.ImagePath,
                        Details = x.Details ?? "",
                        StartDate = x.StartDate,
                        EndDate = x.EndDate,
                        MaxDisplaysPerDay = x.MaxDisplaysPerDay,
                        IsActive = x.IsActive,
                        DepartmentIds = x.Departments.Select(d => d.DepartmentId).ToList(),
                        DepartmentNames = x.Departments.Any()
                            ? string.Join(", ", x.Departments
                                .OrderBy(d => d.Department!.SortOrder)
                                .Select(d => d.Department!.DepartmentName))
                            : "ทุกฝ่าย"
                    })
                    .ToList()
            };

            return View(model);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> SaveCooperative(
            int coopId, string? coopName, CancellationToken cancellationToken)
        {
            coopName = (coopName ?? "").Trim();
            if (!ModelState.IsValid || coopId < 0 || coopName.Length is 0 or > 255)
            {
                TempData["Error"] = "กรุณาระบุชื่อสหกรณ์ไม่เกิน 255 ตัวอักษร";
                return RedirectToMasterData("cooperatives");
            }

            if (await _context.CntMCoops.AnyAsync(
                x => x.CoopId != coopId && x.CoopName == coopName, cancellationToken))
            {
                TempData["Error"] = "มีชื่อสหกรณ์นี้อยู่แล้ว";
                return RedirectToMasterData("cooperatives");
            }

            if (coopId == 0)
            {
                _context.CntMCoops.Add(new CntMCoop { CoopName = coopName });
            }
            else
            {
                var cooperative = await _context.CntMCoops.FindAsync([coopId], cancellationToken);
                if (cooperative == null)
                    return NotFound();

                cooperative.CoopName = coopName;
            }

            await _context.SaveChangesAsync(cancellationToken);
            TempData["Success"] = coopId == 0 ? "เพิ่มสหกรณ์แล้ว" : "บันทึกชื่อสหกรณ์แล้ว";
            return RedirectToMasterData("cooperatives");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> SavePosition(
            int positionId,
            string? positionName,
            int sortOrder,
            bool? isActive,
            CancellationToken cancellationToken)
        {
            positionName = (positionName ?? "").Trim();
            if (positionName.Length == 0 || positionName.Length > 150)
            {
                TempData["Error"] = "กรุณาระบุชื่อตำแหน่งไม่เกิน 150 ตัวอักษร";
                return RedirectToMasterData("positions");
            }

            var duplicate = await _context.EmployeePositions
                .AsNoTracking()
                .AnyAsync(x => x.PositionId != positionId && x.PositionName == positionName, cancellationToken);
            if (duplicate)
            {
                TempData["Error"] = $"มีตำแหน่ง “{positionName}” อยู่แล้ว";
                return RedirectToMasterData("positions");
            }

            EmployeePosition position;
            var isNewPosition = positionId <= 0;
            if (positionId > 0)
            {
                var existingPosition = await _context.EmployeePositions
                    .FirstOrDefaultAsync(x => x.PositionId == positionId, cancellationToken);
                if (existingPosition == null)
                {
                    TempData["Error"] = "ไม่พบตำแหน่งที่ต้องการแก้ไข";
                    return RedirectToMasterData("positions");
                }

                position = existingPosition;
            }
            else
            {
                position = new EmployeePosition();
                _context.EmployeePositions.Add(position);
            }

            position.PositionName = positionName;
            position.SortOrder = sortOrder;
            if (isNewPosition)
                position.IsActive = isActive ?? true;
            else if (isActive.HasValue)
                position.IsActive = isActive.Value;
            await _context.SaveChangesAsync(cancellationToken);

            TempData["Success"] = positionId > 0 ? "บันทึกตำแหน่งแล้ว" : "เพิ่มตำแหน่งแล้ว";
            return RedirectToMasterData("positions");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> TogglePosition(int positionId, CancellationToken cancellationToken)
        {
            var position = await _context.EmployeePositions
                .FirstOrDefaultAsync(x => x.PositionId == positionId, cancellationToken);
            if (position == null)
            {
                TempData["Error"] = "ไม่พบตำแหน่งที่ต้องการปรับสถานะ";
                return RedirectToMasterData("positions");
            }

            position.IsActive = !position.IsActive;
            await _context.SaveChangesAsync(cancellationToken);
            TempData["Success"] = position.IsActive ? "เปิดใช้งานตำแหน่งแล้ว" : "ปิดใช้งานตำแหน่งแล้ว";
            return RedirectToMasterData("positions");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> SaveDepartment(
            int departmentId,
            string? departmentCode,
            string? departmentName,
            int sortOrder,
            bool? isActive,
            CancellationToken cancellationToken)
        {
            departmentCode = (departmentCode ?? "").Trim().ToUpperInvariant();
            departmentName = (departmentName ?? "").Trim();
            if (departmentCode.Length == 0 || departmentCode.Length > 50
                || departmentName.Length == 0 || departmentName.Length > 150)
            {
                TempData["Error"] = "กรุณาระบุรหัสฝ่ายและชื่อฝ่ายให้ถูกต้อง";
                return RedirectToMasterData("departments");
            }

            var duplicate = await _context.ProjectDepartments
                .AsNoTracking()
                .AnyAsync(x => x.DepartmentId != departmentId
                    && (x.DepartmentCode == departmentCode || x.DepartmentName == departmentName), cancellationToken);
            if (duplicate)
            {
                TempData["Error"] = "รหัสฝ่ายหรือชื่อฝ่ายนี้มีอยู่แล้ว";
                return RedirectToMasterData("departments");
            }

            ProjectDepartment department;
            var isNewDepartment = departmentId <= 0;
            if (departmentId > 0)
            {
                var existingDepartment = await _context.ProjectDepartments
                    .FirstOrDefaultAsync(x => x.DepartmentId == departmentId, cancellationToken);
                if (existingDepartment == null)
                {
                    TempData["Error"] = "ไม่พบฝ่ายที่ต้องการแก้ไข";
                    return RedirectToMasterData("departments");
                }

                department = existingDepartment;
            }
            else
            {
                department = new ProjectDepartment();
                _context.ProjectDepartments.Add(department);
            }

            department.DepartmentCode = departmentCode;
            department.DepartmentName = departmentName;
            department.SortOrder = sortOrder;
            if (isNewDepartment)
                department.IsActive = isActive ?? true;
            else if (isActive.HasValue)
                department.IsActive = isActive.Value;
            await _context.SaveChangesAsync(cancellationToken);

            TempData["Success"] = departmentId > 0 ? "บันทึกฝ่ายแล้ว" : "เพิ่มฝ่ายแล้ว";
            return RedirectToMasterData("departments");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> ToggleDepartment(int departmentId, CancellationToken cancellationToken)
        {
            var department = await _context.ProjectDepartments
                .FirstOrDefaultAsync(x => x.DepartmentId == departmentId, cancellationToken);
            if (department == null)
            {
                TempData["Error"] = "ไม่พบฝ่ายที่ต้องการปรับสถานะ";
                return RedirectToMasterData("departments");
            }

            department.IsActive = !department.IsActive;
            await _context.SaveChangesAsync(cancellationToken);
            TempData["Success"] = department.IsActive ? "เปิดใช้งานฝ่ายแล้ว" : "ปิดใช้งานฝ่ายแล้ว";
            return RedirectToMasterData("departments");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> SaveEmployeeDocumentType(
            int documentTypeId,
            string? documentTypeCode,
            string? documentTypeName,
            int sortOrder,
            bool? isActive,
            CancellationToken cancellationToken)
        {
            documentTypeCode = (documentTypeCode ?? "").Trim().ToUpperInvariant();
            documentTypeName = (documentTypeName ?? "").Trim();
            if (documentTypeCode.Length == 0 || documentTypeCode.Length > 20
                || documentTypeName.Length == 0 || documentTypeName.Length > 100)
            {
                TempData["Error"] = "กรุณาระบุรหัสและชื่อประเภทเอกสารให้ถูกต้อง";
                return RedirectToMasterData("employee-document-types");
            }

            var duplicate = await _context.EmployeeDocumentTypes
                .AsNoTracking()
                .AnyAsync(x => x.DocumentTypeId != documentTypeId
                    && (x.DocumentTypeCode == documentTypeCode || x.DocumentTypeName == documentTypeName), cancellationToken);
            if (duplicate)
            {
                TempData["Error"] = "รหัสหรือชื่อประเภทเอกสารพนักงานนี้มีอยู่แล้ว";
                return RedirectToMasterData("employee-document-types");
            }

            var isNew = documentTypeId <= 0;
            EmployeeDocumentType documentType;
            if (isNew)
            {
                documentType = new EmployeeDocumentType { CreatedAt = DateTime.Now };
                _context.EmployeeDocumentTypes.Add(documentType);
            }
            else
            {
                var existing = await _context.EmployeeDocumentTypes
                    .FirstOrDefaultAsync(x => x.DocumentTypeId == documentTypeId, cancellationToken);
                if (existing == null)
                {
                    TempData["Error"] = "ไม่พบประเภทเอกสารพนักงานที่ต้องการแก้ไข";
                    return RedirectToMasterData("employee-document-types");
                }

                documentType = existing;
            }

            documentType.DocumentTypeCode = documentTypeCode;
            documentType.DocumentTypeName = documentTypeName;
            documentType.SortOrder = sortOrder;
            documentType.UpdatedAt = DateTime.Now;
            if (isNew)
                documentType.IsActive = isActive ?? true;
            else if (isActive.HasValue)
                documentType.IsActive = isActive.Value;

            await _context.SaveChangesAsync(cancellationToken);
            TempData["Success"] = isNew ? "เพิ่มประเภทเอกสารพนักงานแล้ว" : "บันทึกประเภทเอกสารพนักงานแล้ว";
            return RedirectToMasterData("employee-document-types");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> ToggleEmployeeDocumentType(int documentTypeId, CancellationToken cancellationToken)
        {
            var documentType = await _context.EmployeeDocumentTypes
                .FirstOrDefaultAsync(x => x.DocumentTypeId == documentTypeId, cancellationToken);
            if (documentType == null)
            {
                TempData["Error"] = "ไม่พบประเภทเอกสารพนักงานที่ต้องการปรับสถานะ";
                return RedirectToMasterData("employee-document-types");
            }

            documentType.IsActive = !documentType.IsActive;
            documentType.UpdatedAt = DateTime.Now;
            await _context.SaveChangesAsync(cancellationToken);
            TempData["Success"] = documentType.IsActive ? "เปิดใช้งานประเภทเอกสารพนักงานแล้ว" : "ปิดใช้งานประเภทเอกสารพนักงานแล้ว";
            return RedirectToMasterData("employee-document-types");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> SaveProjectDocumentType(
            int documentTypeId,
            string? documentTypeCode,
            string? documentTypeName,
            int sortOrder,
            bool? isActive,
            CancellationToken cancellationToken)
        {
            documentTypeCode = (documentTypeCode ?? "").Trim().ToUpperInvariant();
            documentTypeName = (documentTypeName ?? "").Trim();
            if (documentTypeCode.Length == 0 || documentTypeCode.Length > 20
                || documentTypeName.Length == 0 || documentTypeName.Length > 100)
            {
                TempData["Error"] = "กรุณาระบุรหัสและชื่อประเภทเอกสารให้ถูกต้อง";
                return RedirectToMasterData("project-document-types");
            }

            var duplicate = await _context.ProjectDocumentTypes
                .AsNoTracking()
                .AnyAsync(x => x.DocumentTypeId != documentTypeId
                    && (x.DocumentTypeCode == documentTypeCode || x.DocumentTypeName == documentTypeName), cancellationToken);
            if (duplicate)
            {
                TempData["Error"] = "รหัสหรือชื่อประเภทเอกสารโครงการนี้มีอยู่แล้ว";
                return RedirectToMasterData("project-document-types");
            }

            var isNew = documentTypeId <= 0;
            ProjectDocumentType documentType;
            if (isNew)
            {
                documentType = new ProjectDocumentType { CreatedAt = DateTime.Now };
                _context.ProjectDocumentTypes.Add(documentType);
            }
            else
            {
                var existing = await _context.ProjectDocumentTypes
                    .FirstOrDefaultAsync(x => x.DocumentTypeId == documentTypeId, cancellationToken);
                if (existing == null)
                {
                    TempData["Error"] = "ไม่พบประเภทเอกสารโครงการที่ต้องการแก้ไข";
                    return RedirectToMasterData("project-document-types");
                }

                documentType = existing;
            }

            documentType.DocumentTypeCode = documentTypeCode;
            documentType.DocumentTypeName = documentTypeName;
            documentType.SortOrder = sortOrder;
            documentType.UpdatedAt = DateTime.Now;
            if (isNew)
                documentType.IsActive = isActive ?? true;
            else if (isActive.HasValue)
                documentType.IsActive = isActive.Value;

            await _context.SaveChangesAsync(cancellationToken);
            TempData["Success"] = isNew ? "เพิ่มประเภทเอกสารโครงการแล้ว" : "บันทึกประเภทเอกสารโครงการแล้ว";
            return RedirectToMasterData("project-document-types");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> ToggleProjectDocumentType(int documentTypeId, CancellationToken cancellationToken)
        {
            var documentType = await _context.ProjectDocumentTypes
                .FirstOrDefaultAsync(x => x.DocumentTypeId == documentTypeId, cancellationToken);
            if (documentType == null)
            {
                TempData["Error"] = "ไม่พบประเภทเอกสารโครงการที่ต้องการปรับสถานะ";
                return RedirectToMasterData("project-document-types");
            }

            documentType.IsActive = !documentType.IsActive;
            documentType.UpdatedAt = DateTime.Now;
            await _context.SaveChangesAsync(cancellationToken);
            TempData["Success"] = documentType.IsActive ? "เปิดใช้งานประเภทเอกสารโครงการแล้ว" : "ปิดใช้งานประเภทเอกสารโครงการแล้ว";
            return RedirectToMasterData("project-document-types");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> SaveAnnouncement(
            int updateId,
            string? version,
            string? title,
            string? summary,
            string? details,
            IFormFile? announcementImage,
            bool removeImage,
            DateTime startDate,
            DateTime? endDate,
            int maxDisplaysPerDay,
            List<int>? departmentIds,
            CancellationToken cancellationToken)
        {
            title = (title ?? "").Trim();
            version = (version ?? "").Trim();
            summary = (summary ?? "").Trim();
            details = (details ?? "").Trim();
            departmentIds = (departmentIds ?? new List<int>()).Where(id => id > 0).Distinct().ToList();

            if (title.Length == 0 || title.Length > 255)
            {
                TempData["Error"] = "กรุณาระบุหัวข้อประกาศไม่เกิน 255 ตัวอักษร";
                return RedirectToMasterData("announcements");
            }

            if (version.Length > 50)
            {
                TempData["Error"] = "รหัส/เวอร์ชันประกาศต้องไม่เกิน 50 ตัวอักษร";
                return RedirectToMasterData("announcements");
            }

            if (summary.Length > 500)
            {
                TempData["Error"] = "ข้อความสรุปต้องไม่เกิน 500 ตัวอักษร";
                return RedirectToMasterData("announcements");
            }

            if (details.Length > 10000)
            {
                TempData["Error"] = "รายละเอียดประกาศต้องไม่เกิน 10,000 ตัวอักษร";
                return RedirectToMasterData("announcements");
            }

            if (startDate == default || (endDate.HasValue && endDate.Value.Date < startDate.Date))
            {
                TempData["Error"] = "ช่วงวันที่ประกาศไม่ถูกต้อง";
                return RedirectToMasterData("announcements");
            }

            byte[]? imageBytes = null;
            string? imageExtension = null;
            if (announcementImage is { Length: > 0 })
            {
                if (announcementImage.Length <= 5 * 1024 * 1024)
                {
                    using var imageBuffer = new MemoryStream();
                    await announcementImage.CopyToAsync(imageBuffer, cancellationToken);
                    imageBytes = imageBuffer.ToArray();
                    imageExtension = GetAnnouncementImageExtension(imageBytes);
                }

                if (imageExtension == null)
                {
                    TempData["Error"] = "กรุณาเลือกรูป PNG, JPG หรือ WebP ขนาดไม่เกิน 5 MB";
                    return RedirectToMasterData("announcements");
                }
            }

            maxDisplaysPerDay = Math.Clamp(maxDisplaysPerDay, 1, 99);

            var validDepartmentIds = await _context.ProjectDepartments
                .AsNoTracking()
                .Where(x => departmentIds.Contains(x.DepartmentId))
                .Select(x => x.DepartmentId)
                .ToListAsync(cancellationToken);

            SystemUpdateAnnouncement announcement;
            var isNew = updateId <= 0;
            if (isNew)
            {
                announcement = new SystemUpdateAnnouncement
                {
                    PublishedAt = DateTime.Now,
                    IsActive = true
                };
                _context.SystemUpdateAnnouncements.Add(announcement);
            }
            else
            {
                var existing = await _context.SystemUpdateAnnouncements
                    .Include(x => x.Departments)
                    .FirstOrDefaultAsync(x => x.UpdateId == updateId, cancellationToken);
                if (existing == null)
                {
                    TempData["Error"] = "ไม่พบประกาศที่ต้องการแก้ไข";
                    return RedirectToMasterData("announcements");
                }

                announcement = existing;
                _context.SystemUpdateAnnouncementDepartments.RemoveRange(announcement.Departments);
            }

            announcement.Version = version.Length == 0 ? null : version;
            announcement.Title = title;
            announcement.Summary = summary.Length == 0 ? null : summary;
            announcement.Details = details.Length == 0 ? null : details;
            announcement.StartDate = startDate.Date;
            announcement.EndDate = endDate?.Date;
            announcement.MaxDisplaysPerDay = maxDisplaysPerDay;

            foreach (var departmentId in validDepartmentIds)
            {
                announcement.Departments.Add(new SystemUpdateAnnouncementDepartment
                {
                    DepartmentId = departmentId
                });
            }

            var oldImagePath = announcement.ImagePath;
            string? newImagePath = null;
            try
            {
                if (imageBytes != null && imageExtension != null)
                {
                    var folder = Path.Combine(_environment.ContentRootPath, "App_Data", "announcement-images");
                    Directory.CreateDirectory(folder);
                    newImagePath = $"{Guid.NewGuid():N}{imageExtension}";
                    await System.IO.File.WriteAllBytesAsync(AnnouncementImageFilePath(newImagePath), imageBytes, cancellationToken);
                    announcement.ImagePath = newImagePath;
                }
                else if (removeImage)
                {
                    announcement.ImagePath = null;
                }

                await _context.SaveChangesAsync(cancellationToken);
            }
            catch
            {
                DeleteAnnouncementImage(newImagePath);
                throw;
            }

            if (oldImagePath != announcement.ImagePath)
                DeleteAnnouncementImage(oldImagePath);

            TempData["Success"] = isNew ? "เพิ่มประกาศแล้ว" : "บันทึกประกาศแล้ว";
            return RedirectToMasterData("announcements");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> ToggleAnnouncement(int updateId, CancellationToken cancellationToken)
        {
            var announcement = await _context.SystemUpdateAnnouncements
                .FirstOrDefaultAsync(x => x.UpdateId == updateId, cancellationToken);
            if (announcement == null)
            {
                TempData["Error"] = "ไม่พบประกาศที่ต้องการปรับสถานะ";
                return RedirectToMasterData("announcements");
            }

            announcement.IsActive = !announcement.IsActive;
            await _context.SaveChangesAsync(cancellationToken);
            TempData["Success"] = announcement.IsActive ? "เปิดใช้งานประกาศแล้ว" : "ปิดใช้งานประกาศแล้ว";
            return RedirectToMasterData("announcements");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("SystemConfigs.Index")]
        public async Task<IActionResult> DeleteAnnouncement(int updateId, CancellationToken cancellationToken)
        {
            var announcement = await _context.SystemUpdateAnnouncements
                .FirstOrDefaultAsync(x => x.UpdateId == updateId, cancellationToken);
            if (announcement == null)
            {
                TempData["Error"] = "ไม่พบประกาศที่ต้องการลบ";
                return RedirectToMasterData("announcements");
            }

            _context.SystemUpdateAnnouncements.Remove(announcement);
            await _context.SaveChangesAsync(cancellationToken);
            DeleteAnnouncementImage(announcement.ImagePath);
            TempData["Success"] = "ลบประกาศแล้ว";
            return RedirectToMasterData("announcements");
        }

        private static string? GetAnnouncementImageExtension(ReadOnlySpan<byte> image)
        {
            if (image.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return ".png";
            if (image.StartsWith(new byte[] { 255, 216, 255 })) return ".jpg";
            if (image.Length >= 12 && image.StartsWith("RIFF"u8) && image[8..12].SequenceEqual("WEBP"u8))
                return ".webp";

            return null;
        }

        private string AnnouncementImageFilePath(string path)
            => Path.Combine(_environment.ContentRootPath, "App_Data", "announcement-images", Path.GetFileName(path));

        private void DeleteAnnouncementImage(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                System.IO.File.Delete(AnnouncementImageFilePath(path));
            }
            catch (IOException)
            {
                // A stale file should not prevent saving or deleting the announcement.
            }
            catch (UnauthorizedAccessException)
            {
                // A stale file should not prevent saving or deleting the announcement.
            }
        }

        private RedirectToActionResult RedirectToMasterData(string type)
        {
            return RedirectToAction(nameof(MasterData), new { type });
        }

        private static string GetGroup(string? key)
        {
            key = (key ?? "").Trim().ToUpperInvariant();

            if (key == ProjectTracking.Services.EmailService.EnabledConfigKey)
                return "การแจ้งเตือนอีเมล";
            if (key == ProjectTracking.Services.WebNotificationService.EnabledConfigKey)
                return "การแจ้งเตือนบนเว็บ";
            if (key.StartsWith("TELEGRAM_NOTIFICATION_", StringComparison.Ordinal))
                return "การแจ้งเตือน Telegram";
            if (key.StartsWith("MEETING_NOTIFICATION_", StringComparison.Ordinal))
                return "แจ้งเตือนประชุมอัตโนมัติ";
            if (SecurityUptimeWorker.IsIntervalKey(key) || key == SecurityUptimeWorker.EnabledKey)
                return "Website Monitor";
            if (key.StartsWith("OVERDUE_NOTIFICATION_", StringComparison.Ordinal))
                return "แจ้งเตือนงานล่าช้าอัตโนมัติ";
            if (key.StartsWith("WFH_", StringComparison.Ordinal)
                || key.StartsWith("ATTENDANCE_", StringComparison.Ordinal))
                return "การลงเวลา";

            return "ค่าระบบทั่วไป";
        }

        private static int GetGroupOrder(string group)
        {
            return group switch
            {
                "แจ้งเตือนประชุมอัตโนมัติ" => 10,
                "แจ้งเตือนงานล่าช้าอัตโนมัติ" => 20,
                "การแจ้งเตือนบนเว็บ" => 30,
                "การแจ้งเตือนอีเมล" => 35,
                "การแจ้งเตือน Telegram" => 40,
                "การลงเวลา" => 50,
                "Website Monitor" => 60,
                "ค่าระบบทั่วไป" => 90,
                _ => 999
            };
        }
    }
}
