using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectTracking.Data;
using ProjectTracking.Models;
using ProjectTracking.Middleware;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using System.IO;
using System.Text;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using ProjectTracking.Reports;
using Microsoft.AspNetCore.Hosting;
using ProjectTracking.Helpers;

namespace ProjectTracking.Controllers
{
    public class TestScenariosController : BaseController
    {
        private const string IndexStatusFilterKey = "TestScenarios.Filter.Status";
        private const string IndexScenarioTypeFilterKey = "TestScenarios.Filter.ScenarioType";
        private const string IndexDepartmentFilterKey = "TestScenarios.Filter.DepartmentId";
        private static readonly (string Value, string Text)[] ScenarioStatusFilters =
        {
            ("READY", "พร้อมทดสอบ"),
            ("PASSED", "ผ่าน"),
            ("FAILED", "ไม่ผ่าน")
        };

        private readonly AppDbContext _context;
        private readonly IWebHostEnvironment _env;

        public TestScenariosController(AppDbContext context, IWebHostEnvironment env)
        {
            _context = context;
            _env = env;
        }

        [RequireMenu("TestScenarios.Create")]
        public async Task<IActionResult> Create(int? projectId, int? groupId)
        {
            await LoadScenarioFormListsAsync(projectId, groupId);

            return View(new TestScenario
            {
                project_id = projectId ?? 0,
                group_id = groupId,
                priority = "MEDIUM",
                scenario_type = "BA",
                status = "READY"
            });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("TestScenarios.Create")]
        public async Task<IActionResult> Create(TestScenario model, List<IFormFile> files)
        {
            ModelState.Remove(nameof(TestScenario.scenario_code));

            if (model.project_id <= 0)
                ModelState.AddModelError(nameof(TestScenario.project_id), "กรุณาเลือกโครงการ");

            if (!model.group_id.HasValue || model.group_id.Value <= 0)
                ModelState.AddModelError(nameof(TestScenario.group_id), "กรุณาเลือกกลุ่ม Test Scenario");

            if (model.project_id > 0)
            {
                var projectExists = await _context.Projects.AnyAsync(x => x.ProjectId == model.project_id);
                if (!projectExists)
                    ModelState.AddModelError(nameof(TestScenario.project_id), "ไม่พบโครงการที่เลือก");
            }

            if (model.group_id.HasValue && model.group_id.Value > 0)
            {
                var groupExists = await _context.TestTemplateGroups
                    .AnyAsync(x => x.group_id == model.group_id.Value && x.is_active);
                if (!groupExists)
                    ModelState.AddModelError(nameof(TestScenario.group_id), "ไม่พบกลุ่ม Test Scenario ที่เลือก");
            }

            if (!ModelState.IsValid)
            {
                await LoadScenarioFormListsAsync(
                    model.project_id > 0 ? model.project_id : null,
                    model.group_id);
                return View(model);
            }

            var nextNumber = await GetNextScenarioNumberAsync(model.project_id);
            var nextSort = await _context.TestScenarios
                .Where(x => x.project_id == model.project_id && x.group_id == model.group_id)
                .Select(x => (int?)x.sort_order)
                .MaxAsync() ?? 0;

            model.scenario_code = $"TC-{nextNumber:D4}";
            model.sort_order = nextSort + 1;
            model.priority = string.IsNullOrWhiteSpace(model.priority) ? "MEDIUM" : model.priority.Trim().ToUpperInvariant();
            model.scenario_type = NormalizeScenarioType(model.scenario_type);
            model.status = TestScenarioDisplay.NormalizeStatus(model.status);
            model.created_at = DateTime.Now;
            model.updated_at = DateTime.Now;

            _context.TestScenarios.Add(model);
            await _context.SaveChangesAsync();

            await SaveScenarioAttachmentsAsync(model, files);
            await RenumberScenarioCodesAsync(model.project_id);

            return RedirectToAction("Index", new { projectId = model.project_id, groupId = model.group_id });
        }

        private async Task LoadScenarioFormListsAsync(int? selectedProject, int? selectedGroup)
        {
            ViewBag.Projects = await _context.Projects
                .Include(p => p.Coop)
                .OrderBy(p => p.Coop != null ? p.Coop.CoopName : "")
                .ThenBy(p => p.ProjectName)
                .ToListAsync();
            ViewBag.Groups = await _context.TestTemplateGroups
                .Include(g => g.Control)
                .Where(g => g.is_active)
                .OrderBy(g => g.Control != null ? g.Control.sort_order : int.MaxValue)
                .ThenBy(g => g.sort_order)
                .ThenBy(g => g.group_name)
                .ToListAsync();

            ViewBag.SelectedProject = selectedProject;
            ViewBag.SelectedGroup = selectedGroup;
        }

        private async Task SaveScenarioAttachmentsAsync(TestScenario model, List<IFormFile>? files)
        {
            if (files == null || files.Count == 0)
                return;

            var projectFolder = Path.Combine(
                _env.WebRootPath,
                "uploads",
                "testcase",
                model.project_id.ToString()
            );

            if (!Directory.Exists(projectFolder))
                Directory.CreateDirectory(projectFolder);

            foreach (var file in files)
            {
                if (file.Length <= 0)
                    continue;

                var fileName = Guid.NewGuid().ToString() + Path.GetExtension(file.FileName);
                var filePath = Path.Combine(projectFolder, fileName);

                using (var stream = new FileStream(filePath, FileMode.Create))
                {
                    await file.CopyToAsync(stream);
                }

                var attachment = new TestScenarioAttachment
                {
                    ScenarioId = model.scenario_id,
                    FileName = file.FileName,
                    FilePath = $"/uploads/testcase/{model.project_id}/{fileName}",
                    FileType = file.ContentType,
                    FileSize = (int)file.Length,
                    UploadedBy = "system",
                    UploadedAt = DateTime.Now
                };

                _context.TestScenarioAttachments.Add(attachment);
            }

            await _context.SaveChangesAsync();
        }

        [RequireMenu("TestScenarios.Index")]
        public async Task<IActionResult> Index(int? projectId, int? controlId, int? groupId, List<int>? groupIds, string? status, string? scenarioType, string? coopName, int? departmentId)
        {
            var selectedStatus = ResolveIndexStatusFilter(status);
            var selectedScenarioType = ResolveIndexScenarioTypeFilter(scenarioType);
            var departments = await _context.ProjectDepartments
                .AsNoTracking()
                .Where(x => x.IsActive)
                .OrderBy(x => x.SortOrder)
                .ThenBy(x => x.DepartmentName)
                .ToListAsync();
            var selectedDepartmentId = ResolveIndexDepartmentFilter(
                departmentId,
                departments.Select(x => x.DepartmentId).ToHashSet());
            var selectedCoopName = (coopName ?? "").Trim();
            var projects = await _context.Projects
                .Include(p => p.Coop)
                .OrderBy(p => p.Coop != null ? p.Coop.CoopName : "")
                .ThenBy(p => p.ProjectName)
                .ToListAsync();
            var coopOptions = projects
                .Select(p => p.Coop?.CoopName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name)
                .ToList();
            if (!string.IsNullOrWhiteSpace(selectedCoopName) &&
                !coopOptions.Any(name => string.Equals(name, selectedCoopName, StringComparison.OrdinalIgnoreCase)))
            {
                selectedCoopName = "";
            }
            var selectedCoopProjectIds = string.IsNullOrWhiteSpace(selectedCoopName)
                ? new List<int>()
                : projects
                    .Where(p => string.Equals(p.Coop?.CoopName, selectedCoopName, StringComparison.OrdinalIgnoreCase))
                    .Select(p => p.ProjectId)
                    .ToList();
            var selectedGroupIds = (groupIds ?? new List<int>())
                .Where(id => id > 0)
                .Distinct()
                .ToList();

            if (selectedGroupIds.Count == 0 && groupId.HasValue && groupId.Value > 0)
                selectedGroupIds.Add(groupId.Value);

            var allGroups = await _context.TestTemplateGroups
                .AsNoTracking()
                .Include(g => g.Control)
                    .ThenInclude(c => c!.Department)
                .Where(g => g.is_active && g.control_id.HasValue && g.Control != null && g.Control.is_active)
                .OrderBy(g => g.Control!.Department != null ? g.Control.Department.SortOrder : int.MaxValue)
                .ThenBy(g => g.Control!.Department != null ? g.Control.Department.DepartmentName : "")
                .ThenBy(g => g.Control!.sort_order)
                .ThenBy(g => g.sort_order)
                .ThenBy(g => g.group_name)
                .ToListAsync();

            if (!Request.Query.ContainsKey("departmentId"))
            {
                var linkedDepartmentIds = allGroups
                    .Where(g => selectedGroupIds.Contains(g.group_id)
                        || (controlId.HasValue && g.control_id == controlId.Value))
                    .Select(g => g.Control?.department_id)
                    .Where(id => id.HasValue)
                    .Select(id => id!.Value)
                    .Distinct()
                    .ToList();
                if (linkedDepartmentIds.Count == 1)
                {
                    selectedDepartmentId = linkedDepartmentIds[0];
                    HttpContext.Session.SetString(IndexDepartmentFilterKey, selectedDepartmentId.Value.ToString());
                }
            }

            var groups = selectedDepartmentId.HasValue
                ? allGroups.Where(g => g.Control?.department_id == selectedDepartmentId.Value).ToList()
                : new List<TestTemplateGroup>();

            var controls = groups
                .Where(g => g.Control != null)
                .Select(g => g.Control!)
                .DistinctBy(c => c.control_id)
                .ToList();

            var allowedGroupIds = groups.Select(g => g.group_id).ToHashSet();
            selectedGroupIds = selectedGroupIds
                .Where(allowedGroupIds.Contains)
                .ToList();

            if (controlId.HasValue && controls.All(c => c.control_id != controlId.Value))
                controlId = null;

            var selectedControlId = controlId;
            var selectedControlGroupIds = selectedControlId.HasValue
                ? selectedGroupIds
                    .Where(id => groups.Any(g => g.group_id == id && g.control_id == selectedControlId.Value))
                    .ToList()
                : selectedGroupIds;

            var scenarios = await _context.TestScenarios
                .Include(x => x.Group)
                    .ThenInclude(x => x!.Control)
                .Where(x =>
                    (!projectId.HasValue || x.project_id == projectId) &&
                    (string.IsNullOrWhiteSpace(selectedCoopName) || selectedCoopProjectIds.Contains(x.project_id)) &&
                    (!selectedDepartmentId.HasValue ||
                        (x.Group != null && x.Group.Control != null &&
                            x.Group.Control.department_id == selectedDepartmentId.Value)) &&
                    (!selectedControlId.HasValue ||
                        (x.Group != null && x.Group.control_id == selectedControlId.Value)) &&
                    (selectedControlGroupIds.Count == 0 ||
                        (x.group_id.HasValue && selectedControlGroupIds.Contains(x.group_id.Value))) &&
                    (string.IsNullOrWhiteSpace(selectedStatus) || x.status == selectedStatus) &&
                    (string.IsNullOrWhiteSpace(selectedScenarioType) || x.scenario_type == selectedScenarioType)
                )
                .OrderBy(x => x.Group != null && x.Group.Control != null ? x.Group.Control.sort_order : int.MaxValue)
                .ThenBy(x => x.Group != null ? x.Group.sort_order : int.MaxValue)
                .ThenBy(x => x.sort_order)
                .ThenBy(x => x.scenario_id)
                .ToListAsync();

            ViewBag.Groups = groups;
            ViewBag.Controls = controls;
            ViewBag.Departments = departments;
            ViewBag.Projects = projects;
            ViewBag.CoopOptions = coopOptions;

            ViewBag.SelectedProject = projectId;
            ViewBag.SelectedCoopName = selectedCoopName;
            ViewBag.SelectedControlId = selectedControlId;
            ViewBag.SelectedGroup = selectedControlGroupIds.Count == 1
                ? (int?)selectedControlGroupIds[0]
                : null;
            ViewBag.SelectedGroupIds = selectedGroupIds;
            ViewBag.StatusList = ScenarioStatusFilters;
            ViewBag.SelectedStatus = selectedStatus;
            ViewBag.SelectedScenarioType = selectedScenarioType;
            ViewBag.SelectedDepartmentId = selectedDepartmentId;

            return View(scenarios);
        }

        [RequireMenu("TestScenarios.Index")]
        public async Task<IActionResult> Details(int id, string? returnUrl)
        {
            var scenario = await _context.TestScenarios
                .AsNoTracking()
                .Include(x => x.Group)
                    .ThenInclude(x => x!.Control)
                .FirstOrDefaultAsync(x => x.scenario_id == id);

            if (scenario == null) return NotFound();

            ViewBag.Project = await _context.Projects
                .AsNoTracking()
                .Include(p => p.Coop)
                .FirstOrDefaultAsync(p => p.ProjectId == scenario.project_id);
            ViewBag.Attachments = await _context.TestScenarioAttachments
                .AsNoTracking()
                .Where(x => x.ScenarioId == id)
                .OrderBy(x => x.UploadedAt)
                .ToListAsync();
            ViewBag.ReturnUrl = Url.IsLocalUrl(returnUrl)
                ? returnUrl
                : Url.Action(nameof(Index), new { projectId = scenario.project_id, groupId = scenario.group_id });

            return View(scenario);
        }

        [RequireMenu("TestScenarios.Edit")]
        public async Task<IActionResult> Edit(int id)
        {
            var scenario = await _context.TestScenarios.FindAsync(id);
            if (scenario == null) return NotFound();

            ViewBag.Projects = await _context.Projects
                .Include(p => p.Coop)
                .OrderBy(p => p.Coop != null ? p.Coop.CoopName : "")
                .ThenBy(p => p.ProjectName)
                .ToListAsync();

            ViewBag.Groups = _context.TestTemplateGroups
                .Include(g => g.Control)
                .Where(g => g.is_active)
                .OrderBy(g => g.Control != null ? g.Control.sort_order : int.MaxValue)
                .ThenBy(g => g.sort_order)
                .ThenBy(g => g.group_name)
                .ToList();

            ViewBag.Attachments = await _context.TestScenarioAttachments
                .Where(x => x.ScenarioId == id)
                .ToListAsync();

            return View(scenario);
        }

        [HttpGet]
        [RequireMenu("TestScenarios.Edit")]
        public async Task<IActionResult> UpdateStatus(int id, string? returnUrl)
        {
            var scenario = await _context.TestScenarios
                .AsNoTracking()
                .Include(x => x.Group)
                    .ThenInclude(x => x!.Control)
                .FirstOrDefaultAsync(x => x.scenario_id == id);

            if (scenario == null) return NotFound();

            scenario.log_response = TestScenarioLogFormatter.Format(scenario.log_response);
            await LoadUpdateStatusViewDataAsync(scenario, returnUrl);
            return View(scenario);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("TestScenarios.Edit")]
        public async Task<IActionResult> UpdateStatus(
            int scenario_id,
            string? status,
            string? remark,
            string? log_response,
            List<IFormFile>? files,
            List<int>? deleteAttachmentIds,
            string? returnUrl)
        {
            var scenario = await _context.TestScenarios
                .Include(x => x.Group)
                    .ThenInclude(x => x!.Control)
                .FirstOrDefaultAsync(x => x.scenario_id == scenario_id);

            if (scenario == null) return NotFound();

            var normalizedStatus = TestScenarioDisplay.NormalizeStatus(status);
            if (!ScenarioStatusFilters.Any(x => x.Value == normalizedStatus))
            {
                ModelState.AddModelError(nameof(status), "กรุณาเลือกสถานะที่ถูกต้อง");
            }

            if (!ModelState.IsValid)
            {
                scenario.status = normalizedStatus;
                scenario.remark = remark;
                await LoadUpdateStatusViewDataAsync(scenario, returnUrl);
                return View(scenario);
            }

            scenario.status = normalizedStatus;
            scenario.remark = string.IsNullOrWhiteSpace(remark) ? null : remark.Trim();
            if ((await Request.ReadFormAsync()).ContainsKey(nameof(log_response)))
                scenario.log_response = log_response;
            scenario.updated_at = DateTime.Now;

            if (deleteAttachmentIds?.Count > 0)
            {
                var attachmentsToDelete = await _context.TestScenarioAttachments
                    .Where(x => x.ScenarioId == scenario.scenario_id
                        && deleteAttachmentIds.Contains(x.AttachmentId))
                    .ToListAsync();

                foreach (var attachment in attachmentsToDelete)
                {
                    DeleteScenarioAttachmentFile(attachment);
                }

                _context.TestScenarioAttachments.RemoveRange(attachmentsToDelete);
            }

            await _context.SaveChangesAsync();
            await SaveScenarioAttachmentsAsync(scenario, files);

            TempData["SuccessMessage"] = "ปรับสถานะและ Evidence เรียบร้อยแล้ว";

            if (Url.IsLocalUrl(returnUrl))
            {
                return LocalRedirect(returnUrl!);
            }

            return RedirectToAction(nameof(Index), new
            {
                projectId = scenario.project_id,
                groupId = scenario.group_id
            });
        }

        private async Task LoadUpdateStatusViewDataAsync(TestScenario scenario, string? returnUrl)
        {
            ViewBag.Project = await _context.Projects
                .AsNoTracking()
                .Include(p => p.Coop)
                .FirstOrDefaultAsync(p => p.ProjectId == scenario.project_id);
            ViewBag.Attachments = await _context.TestScenarioAttachments
                .AsNoTracking()
                .Where(x => x.ScenarioId == scenario.scenario_id)
                .OrderBy(x => x.UploadedAt)
                .ToListAsync();
            ViewBag.ReturnUrl = Url.IsLocalUrl(returnUrl)
                ? returnUrl
                : Url.Action(nameof(Index), new
                {
                    projectId = scenario.project_id,
                    groupId = scenario.group_id
                });
        }

        private void DeleteScenarioAttachmentFile(TestScenarioAttachment attachment)
        {
            var relativePath = attachment.FilePath ?? "";
            var fullPath = Path.Combine(_env.WebRootPath, relativePath.TrimStart('/'));

            if (System.IO.File.Exists(fullPath))
            {
                System.IO.File.Delete(fullPath);
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("TestScenarios.Edit")]
        public async Task<IActionResult> Edit(TestScenario model, List<IFormFile> files, List<int> deleteAttachmentIds)
        {
            model.updated_at = DateTime.Now;
            model.scenario_type = NormalizeScenarioType(model.scenario_type);

            _context.TestScenarios.Update(model);
            _context.Entry(model).Property(x => x.log_response).IsModified = false;
            await _context.SaveChangesAsync();

            // ================= SAVE FILE =================
            var projectFolder = Path.Combine(
                _env.WebRootPath,
                "uploads",
                "testcase",
                model.project_id.ToString()
            );

            if (!Directory.Exists(projectFolder))
                Directory.CreateDirectory(projectFolder);

            foreach (var file in files)
            {
                if (file.Length > 0)
                {
                    var fileName = Guid.NewGuid().ToString() + Path.GetExtension(file.FileName);
                    var filePath = Path.Combine(projectFolder, fileName);

                    using (var stream = new FileStream(filePath, FileMode.Create))
                    {
                        await file.CopyToAsync(stream);
                    }

                    var attachment = new TestScenarioAttachment
                    {
                        ScenarioId = model.scenario_id,
                        FileName = file.FileName,
                        FilePath = $"/uploads/testcase/{model.project_id}/{fileName}",
                        FileType = file.ContentType,
                        FileSize = (int)file.Length,
                        UploadedBy = "system",
                        UploadedAt = DateTime.Now
                    };

                    _context.TestScenarioAttachments.Add(attachment);
                }
            }

            await _context.SaveChangesAsync();

            if (deleteAttachmentIds != null && deleteAttachmentIds.Any())
            {
                var items = _context.TestScenarioAttachments
                    .Where(x => deleteAttachmentIds.Contains(x.AttachmentId))
                    .ToList();

                foreach (var item in items)
                {
                    var relativePath = item.FilePath ?? "";
                    var fullPath = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot", relativePath.TrimStart('/'));

                    if (System.IO.File.Exists(fullPath))
                        System.IO.File.Delete(fullPath);

                    _context.TestScenarioAttachments.Remove(item);
                }

                await _context.SaveChangesAsync();
            }

            return RedirectToAction("Index", new { projectId = model.project_id });
        }

        [HttpGet]
        [RequireMenu("TestScenarios.Import")]
        public async Task<IActionResult> ImportTemplates(int? projectId, int? groupId, string? scenarioType, int? departmentId)
        {
            var selectedScenarioType = NormalizeScenarioTypeFilter(scenarioType);
            if (string.IsNullOrWhiteSpace(selectedScenarioType) || !departmentId.HasValue)
            {
                TempData["Error"] = "กรุณาเลือกผู้ทดสอบและฝ่ายก่อน Import";
                return RedirectToAction(nameof(Index), new { projectId, groupId, scenarioType = selectedScenarioType, departmentId });
            }

            if (!projectId.HasValue || !groupId.HasValue)
                return RedirectToAction(nameof(Index), new { projectId, groupId, scenarioType = selectedScenarioType, departmentId });

            var result = await ImportTemplatesForGroupsAsync(
                projectId.Value,
                new[] { groupId.Value },
                selectedScenarioType,
                departmentId.Value);
            SetImportTemplatesMessage(result);

            return RedirectToAction(nameof(Index), new { projectId, groupId, scenarioType = selectedScenarioType, departmentId });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("TestScenarios.Import")]
        public async Task<IActionResult> ImportTemplates(
            int? projectId,
            int? controlId,
            List<int> groupIds,
            string? scenarioType,
            string? status,
            string? coopName,
            int? departmentId)
        {
            var selectedScenarioType = NormalizeScenarioTypeFilter(scenarioType);
            var selectedStatus = NormalizeIndexStatus(status);
            var selectedCoopName = (coopName ?? "").Trim();
            var departmentExists = departmentId.HasValue && await _context.ProjectDepartments
                .AsNoTracking()
                .AnyAsync(x => x.DepartmentId == departmentId.Value && x.IsActive);
            if (string.IsNullOrWhiteSpace(selectedScenarioType) || !departmentExists)
            {
                TempData["Error"] = "กรุณาเลือกผู้ทดสอบและฝ่ายก่อน Import";
                return RedirectToAction(nameof(Index), new
                {
                    projectId,
                    coopName = selectedCoopName,
                    status = selectedStatus,
                    scenarioType = selectedScenarioType,
                    departmentId
                });
            }
            var selectedDepartmentId = departmentId!.Value;

            if (!projectId.HasValue)
            {
                TempData["Error"] = "กรุณาเลือกโครงการก่อน Import";
                return RedirectToAction(nameof(Index), new
                {
                    coopName = selectedCoopName,
                    status = selectedStatus,
                    scenarioType = selectedScenarioType,
                    departmentId
                });
            }

            var selectedGroupIds = (groupIds ?? new List<int>())
                .Where(id => id > 0)
                .Distinct()
                .ToList();
            var importEntireControl = selectedGroupIds.Count == 0 && controlId.HasValue;

            if (selectedGroupIds.Count == 0 && controlId.HasValue)
            {
                selectedGroupIds = await _context.TestTemplateGroups
                    .AsNoTracking()
                    .Where(g => g.is_active
                        && g.control_id == controlId.Value
                        && g.Control != null
                        && g.Control.is_active
                        && g.Control.department_id == selectedDepartmentId)
                    .Select(g => g.group_id)
                    .ToListAsync();
            }

            var allowedGroupIds = await _context.TestTemplateGroups
                .AsNoTracking()
                .Where(g => g.is_active
                    && g.Control != null
                    && g.Control.is_active
                    && g.Control.department_id == selectedDepartmentId
                    && selectedGroupIds.Contains(g.group_id))
                .Select(g => g.group_id)
                .ToListAsync();

            if (allowedGroupIds.Count != selectedGroupIds.Count)
            {
                TempData["Error"] = "Template Group ที่เลือกไม่อยู่ในฝ่ายที่ระบุ กรุณาเลือกใหม่";
                return RedirectToAction(nameof(Index), new
                {
                    projectId,
                    controlId,
                    coopName = selectedCoopName,
                    status = selectedStatus,
                    scenarioType = selectedScenarioType,
                    departmentId
                });
            }

            if (selectedGroupIds.Count == 0)
            {
                TempData["Error"] = "ไม่พบ Template Group สำหรับ Import";
                return RedirectToAction(nameof(Index), new
                {
                    projectId,
                    controlId,
                    coopName = selectedCoopName,
                    status = selectedStatus,
                    scenarioType = selectedScenarioType,
                    departmentId
                });
            }

            var result = await ImportTemplatesForGroupsAsync(
                projectId.Value,
                selectedGroupIds,
                selectedScenarioType,
                selectedDepartmentId);
            SetImportTemplatesMessage(result);

            var redirectQuery = new List<string>
            {
                $"projectId={projectId.Value}"
            };
            if (controlId.HasValue)
                redirectQuery.Add($"controlId={controlId.Value}");
            if (!importEntireControl)
                redirectQuery.AddRange(selectedGroupIds.Select(id => $"groupIds={id}"));
            if (!string.IsNullOrWhiteSpace(selectedScenarioType))
                redirectQuery.Add($"scenarioType={selectedScenarioType}");
            if (!string.IsNullOrWhiteSpace(selectedStatus))
                redirectQuery.Add($"status={selectedStatus}");
            if (!string.IsNullOrWhiteSpace(selectedCoopName))
                redirectQuery.Add($"coopName={Uri.EscapeDataString(selectedCoopName)}");
            redirectQuery.Add($"departmentId={selectedDepartmentId}");

            return Redirect($"{Url.Action(nameof(Index))}?{string.Join("&", redirectQuery)}");
        }

        private async Task<ImportTemplatesResult> ImportTemplatesForGroupsAsync(
            int projectId,
            IEnumerable<int> groupIds,
            string scenarioType,
            int departmentId)
        {
            var selectedGroupIds = groupIds
                .Distinct()
                .ToList();

            if (selectedGroupIds.Count == 0)
                return new ImportTemplatesResult(0, 0);

            var orderedGroupIds = await _context.TestTemplateGroups
                .AsNoTracking()
                .Include(g => g.Control)
                .Where(g => g.is_active
                    && g.Control != null
                    && g.Control.is_active
                    && g.Control.department_id == departmentId
                    && selectedGroupIds.Contains(g.group_id))
                .OrderBy(g => g.Control != null ? g.Control.sort_order : int.MaxValue)
                .ThenBy(g => g.sort_order)
                .ThenBy(g => g.group_name)
                .Select(g => g.group_id)
                .ToListAsync();

            if (orderedGroupIds.Count == 0)
                return new ImportTemplatesResult(0, 0);

            var templates = await _context.TestScenarioTemplates
                .AsNoTracking()
                .Where(t => t.is_active && t.group_id.HasValue && orderedGroupIds.Contains(t.group_id.Value))
                .OrderBy(t => t.template_id)
                .ToListAsync();

            var existingScenarioRows = await _context.TestScenarios
                .AsNoTracking()
                .Where(s => s.project_id == projectId
                    && s.group_id.HasValue
                    && orderedGroupIds.Contains(s.group_id.Value))
                .Select(s => new { s.group_id, s.title, s.scenario_type })
                .ToListAsync();
            var existingScenarioKeys = existingScenarioRows
                .Select(row => BuildScenarioDuplicateKey(row.group_id, row.title, row.scenario_type))
                .ToHashSet(StringComparer.Ordinal);

            var nextNumber = await GetNextScenarioNumberAsync(projectId);
            var importedCount = 0;
            var skippedCount = 0;

            foreach (var selectedGroupId in orderedGroupIds)
            {
                foreach (var t in templates.Where(t => t.group_id == selectedGroupId))
                {
                    var duplicateKey = BuildScenarioDuplicateKey(t.group_id, t.title, scenarioType);
                    if (!existingScenarioKeys.Add(duplicateKey))
                    {
                        skippedCount++;
                        continue;
                    }

                    var scenario = new TestScenario
                    {
                        project_id = projectId,
                        group_id = t.group_id,
                        scenario_code = $"TC-{nextNumber++:D4}",
                        title = t.title,
                        precondition = t.precondition,
                        steps = t.steps,
                        expected_result = t.expected_result,
                        remark = t.remark,
                        priority = t.priority_default,
                        scenario_type = NormalizeScenarioType(scenarioType),
                        status = TestScenarioDisplay.NormalizeStatus(t.status_default),
                        created_at = DateTime.Now,
                        updated_at = DateTime.Now
                    };

                    _context.TestScenarios.Add(scenario);
                    importedCount++;
                }
            }

            if (importedCount > 0)
            {
                await _context.SaveChangesAsync();
                await RenumberScenarioCodesAsync(projectId);
            }

            return new ImportTemplatesResult(importedCount, skippedCount);
        }

        private static string BuildScenarioDuplicateKey(int? groupId, string? title, string? scenarioType = "BA")
        {
            var normalizedTitle = string.Join(" ", (title ?? string.Empty)
                    .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Trim()
                .ToUpperInvariant();
            return $"{groupId?.ToString() ?? "-"}|{NormalizeScenarioType(scenarioType)}|{normalizedTitle}";
        }

        private void SetImportTemplatesMessage(ImportTemplatesResult result)
        {
            if (result.ImportedCount > 0)
            {
                TempData["Success"] = result.SkippedCount > 0
                    ? $"Import สำเร็จ {result.ImportedCount} รายการ และข้ามรายการซ้ำ {result.SkippedCount} รายการ"
                    : $"Import สำเร็จ {result.ImportedCount} รายการ";
                return;
            }

            TempData["Warning"] = result.SkippedCount > 0
                ? $"ไม่มีรายการใหม่ ข้ามรายการซ้ำทั้งหมด {result.SkippedCount} รายการ"
                : "ไม่พบ Template ที่พร้อม Import ใน Group ที่เลือก";
        }

        private sealed record ImportTemplatesResult(int ImportedCount, int SkippedCount);

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("TestScenarios.Import")]
        public async Task<IActionResult> ImportFromDev(
            int? projectId,
            string? status,
            string? coopName,
            string? scenarioType,
            int? departmentId)
        {
            var selectedStatus = NormalizeIndexStatus(status);
            var selectedCoopName = (coopName ?? "").Trim();
            var selectedScenarioType = NormalizeScenarioTypeFilter(scenarioType);
            var departmentExists = departmentId.HasValue && await _context.ProjectDepartments
                .AsNoTracking()
                .AnyAsync(x => x.DepartmentId == departmentId.Value && x.IsActive);
            if (selectedScenarioType != "BA" || !departmentExists)
            {
                TempData["Error"] = "กรุณาเลือกผู้ทดสอบเป็น BA และเลือกฝ่ายก่อน Import จาก DEV";
                return RedirectToAction(nameof(Index), new
                {
                    projectId,
                    coopName = selectedCoopName,
                    status = selectedStatus,
                    scenarioType = selectedScenarioType,
                    departmentId
                });
            }
            var selectedDepartmentId = departmentId!.Value;

            if (!projectId.HasValue || projectId.Value <= 0)
            {
                TempData["Error"] = "กรุณาเลือกโครงการก่อน Import จาก DEV";
                return RedirectToAction(nameof(Index), new
                {
                    coopName = selectedCoopName,
                    status = selectedStatus,
                    scenarioType = "BA",
                    departmentId
                });
            }

            var devScenarios = await _context.TestScenarios
                .AsNoTracking()
                .Include(x => x.Group)
                    .ThenInclude(x => x!.Control)
                .Where(x => x.project_id == projectId.Value
                    && x.scenario_type == "DEV"
                    && x.Group != null
                    && x.Group.Control != null
                    && x.Group.Control.department_id == selectedDepartmentId)
                .OrderBy(x => x.Group != null && x.Group.Control != null ? x.Group.Control.sort_order : int.MaxValue)
                .ThenBy(x => x.Group != null ? x.Group.sort_order : int.MaxValue)
                .ThenBy(x => x.sort_order)
                .ThenBy(x => x.scenario_id)
                .ToListAsync();

            var existingBaRows = await _context.TestScenarios
                .AsNoTracking()
                .Where(x => x.project_id == projectId.Value
                    && x.scenario_type == "BA"
                    && x.Group != null
                    && x.Group.Control != null
                    && x.Group.Control.department_id == selectedDepartmentId)
                .Select(x => new { x.group_id, x.title })
                .ToListAsync();
            var existingBaKeys = existingBaRows
                .Select(x => BuildScenarioDuplicateKey(x.group_id, x.title, "BA"))
                .ToHashSet(StringComparer.Ordinal);

            var nextNumber = await GetNextScenarioNumberAsync(projectId.Value);
            var importedCount = 0;
            var skippedCount = 0;

            foreach (var source in devScenarios)
            {
                var duplicateKey = BuildScenarioDuplicateKey(source.group_id, source.title, "BA");
                if (!existingBaKeys.Add(duplicateKey))
                {
                    skippedCount++;
                    continue;
                }

                _context.TestScenarios.Add(new TestScenario
                {
                    project_id = projectId.Value,
                    group_id = source.group_id,
                    scenario_code = $"TC-{nextNumber++:D4}",
                    title = source.title,
                    precondition = source.precondition,
                    steps = source.steps,
                    expected_result = source.expected_result,
                    priority = source.priority,
                    scenario_type = "BA",
                    status = "READY",
                    sort_order = source.sort_order,
                    created_at = DateTime.Now,
                    updated_at = DateTime.Now
                });
                importedCount++;
            }

            if (importedCount > 0)
            {
                await _context.SaveChangesAsync();
                await RenumberScenarioCodesAsync(projectId.Value);
                TempData["Success"] = skippedCount > 0
                    ? $"Import จาก DEV สำเร็จ {importedCount} รายการ และข้ามรายการซ้ำ {skippedCount} รายการ"
                    : $"Import จาก DEV สำเร็จ {importedCount} รายการ";
            }
            else
            {
                TempData["Warning"] = devScenarios.Count == 0
                    ? "ไม่พบ Test Scenario Type DEV ในโครงการนี้"
                    : $"ไม่มีรายการใหม่ ข้ามรายการซ้ำทั้งหมด {skippedCount} รายการ";
            }

            return RedirectToAction(nameof(Index), new
            {
                projectId,
                coopName = selectedCoopName,
                status = selectedStatus,
                scenarioType = "BA",
                departmentId
            });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("TestScenarios.Delete")]
        public async Task<IActionResult> Delete(int id, string? returnUrl)
        {
            var scenario = await _context.TestScenarios.FindAsync(id);
            if (scenario == null) return NotFound();

            _context.TestScenarios.Remove(scenario);
            await _context.SaveChangesAsync();
            await RenumberScenarioCodesAsync(scenario.project_id);

            if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
                return LocalRedirect(returnUrl);

            return RedirectToAction("Index", new { projectId = scenario.project_id });
        }

        [HttpGet("TestScenarios/PrintReport")]
        [RequireMenu("TestScenarios.Export")]
        public async Task<IActionResult> PrintReport(int? projectId, int? groupId, string? status, string? priority, string? scenarioType, int? departmentId)
        {
            departmentId = await ReportDepartmentSupport.LoadAsync(this, _context, departmentId);
            var selectedStatus = ResolveIndexStatusFilter(status);
            var selectedScenarioType = NormalizeScenarioTypeFilter(scenarioType);
            var projects = await _context.Projects
                .AsNoTracking()
                .Include(p => p.Coop)
                .Where(p => !departmentId.HasValue
                    || p.DepartmentLinks.Any(link => link.DepartmentId == departmentId.Value)
                    || (!p.DepartmentLinks.Any() && p.DepartmentId == departmentId.Value))
                .OrderBy(x => x.Coop != null ? x.Coop.CoopName : "")
                .ThenBy(x => x.ProjectName)
                .ToListAsync();
            var departmentProjectIds = projects.Select(x => x.ProjectId).ToList();

            var allScenarios = await _context.TestScenarios
                .AsNoTracking()
                .Include(x => x.Group)
                    .ThenInclude(x => x!.Control)
                .Where(x => !departmentId.HasValue || departmentProjectIds.Contains(x.project_id))
                .ToListAsync();

            var groupQuery = _context.TestTemplateGroups
                .AsNoTracking()
                .Include(x => x.Control)
                .AsQueryable();

            if (projectId.HasValue)
            {
                var projectGroupIds = allScenarios
                    .Where(x => x.project_id == projectId.Value && x.group_id.HasValue)
                    .Select(x => x.group_id!.Value)
                    .Distinct()
                    .ToList();

                groupQuery = groupQuery.Where(x => projectGroupIds.Contains(x.group_id));
            }

            var groups = await groupQuery
                .OrderBy(x => x.Control != null ? x.Control.sort_order : int.MaxValue)
                .ThenBy(x => x.sort_order)
                .ThenBy(x => x.group_name)
                .ToListAsync();

            if (groupId.HasValue && !groups.Any(x => x.group_id == groupId.Value))
                groupId = null;

            var statusList = ScenarioStatusFilters
                .Select(x => x.Value)
                .ToList();

            var priorityList = allScenarios
                .Select(x => x.priority)
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x)
                .ToList();

            var result = allScenarios.AsEnumerable();

            if (projectId.HasValue)
                result = result.Where(x => x.project_id == projectId.Value);

            if (groupId.HasValue)
                result = result.Where(x => x.group_id == groupId.Value);

            if (!string.IsNullOrWhiteSpace(selectedStatus))
            {
                result = result.Where(x => string.Equals(TestScenarioDisplay.NormalizeStatus(x.status), selectedStatus, StringComparison.OrdinalIgnoreCase));
            }

            if (!string.IsNullOrWhiteSpace(priority))
                result = result.Where(x => string.Equals(x.priority, priority, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(selectedScenarioType))
                result = result.Where(x => string.Equals(x.scenario_type, selectedScenarioType, StringComparison.OrdinalIgnoreCase));

            ViewBag.Projects = projects;
            ViewBag.Groups = groups;
            ViewBag.StatusList = statusList;
            ViewBag.PriorityList = priorityList;
            ViewBag.SelectedProject = projectId;
            ViewBag.SelectedGroup = groupId;
            ViewBag.SelectedStatus = selectedStatus;
            ViewBag.SelectedPriority = priority;
            ViewBag.SelectedScenarioType = selectedScenarioType;
            ViewBag.ProjectNames = projects.ToDictionary(x => x.ProjectId, x => x.ProjectDisplayName);

            var scenarios = result
                .OrderBy(x => projects.FindIndex(p => p.ProjectId == x.project_id) < 0 ? int.MaxValue : projects.FindIndex(p => p.ProjectId == x.project_id))
                .ThenBy(x => x.Group?.Control?.sort_order ?? int.MaxValue)
                .ThenBy(x => x.Group?.sort_order ?? int.MaxValue)
                .ThenBy(x => x.sort_order)
                .ThenBy(x => x.scenario_id)
                .ToList();

            return View("Print", scenarios);
        }
        [HttpGet]
        [RequireMenu("TestScenarios.Export")]
        public IActionResult ExportPdf(int projectId, int? controlId, List<int> groupIds, string? status, string? scenarioType, int? departmentId)
        {
            var selectedStatus = NormalizeIndexStatus(status);
            var selectedScenarioType = NormalizeScenarioTypeFilter(scenarioType);
            var selectedGroupIds = (groupIds ?? new List<int>())
                .Where(id => id > 0)
                .Distinct()
                .ToList();
            var data = _context.TestScenarios
                .Include(x => x.Group)
                    .ThenInclude(x => x!.Control)
                .Where(x =>
                    x.project_id == projectId &&
                    (!departmentId.HasValue ||
                        (x.Group != null && x.Group.Control != null &&
                            x.Group.Control.department_id == departmentId.Value)) &&
                    (
                        (selectedGroupIds.Count == 0 && !controlId.HasValue) ||
                        (selectedGroupIds.Count > 0 && x.group_id.HasValue && selectedGroupIds.Contains(x.group_id.Value)) ||
                        (selectedGroupIds.Count == 0
                            && controlId.HasValue
                            && x.Group != null
                            && x.Group.is_active
                            && x.Group.Control != null
                            && x.Group.Control.is_active
                            && x.Group.control_id == controlId.Value)
                    ) &&
                    (string.IsNullOrWhiteSpace(selectedStatus) || x.status == selectedStatus) &&
                    (string.IsNullOrWhiteSpace(selectedScenarioType) || x.scenario_type == selectedScenarioType)
                )
                .OrderBy(x => x.Group != null && x.Group.Control != null ? x.Group.Control.sort_order : int.MaxValue)
                .ThenBy(x => x.Group != null ? x.Group.sort_order : int.MaxValue)
                .ThenBy(x => x.sort_order)
                .ThenBy(x => x.scenario_id)
                .Select(x => new TestScenario
                {
                    scenario_id = x.scenario_id,
                    project_id = x.project_id,
                    group_id = x.group_id,
                    scenario_code = x.scenario_code,
                    title = x.title,
                    precondition = x.precondition,
                    steps = x.steps,
                    expected_result = x.expected_result,
                    remark = x.remark,
                    log_response = x.log_response,
                    priority = x.priority,
                    scenario_type = x.scenario_type,
                    status = x.status,
                    created_at = x.created_at,
                    updated_at = x.updated_at,

                    ControlName = x.Group == null || x.Group.Control == null
                        ? "ยังไม่กำหนด Control"
                        : x.Group.Control.control_name,
                    GroupName = x.Group == null
                        ? "ไม่ระบุ Group"
                        : x.Group.group_name
                })
                .ToList();

            var project = _context.Projects
                .Include(p => p.Coop)
                .FirstOrDefault(p => p.ProjectId == projectId);

            var attachments = _context.TestScenarioAttachments
                .Where(a => data.Select(d => d.scenario_id).Contains(a.ScenarioId))
                .ToList();

            var report = new TestScenarioReport();
            var pdf = report.Generate(
                data,
                attachments,
                project?.ProjectDisplayName ?? "Project",
                _env.WebRootPath
            );

            Response.Headers["Content-Disposition"] = "inline; filename=TestScenarioReport.pdf";
            Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
            Response.Headers["Content-Security-Policy"] = "frame-ancestors 'self'";
            return File(pdf, "application/pdf");
        }

        [HttpGet]
        [RequireMenu("TestScenarios.Export")]
        public async Task<IActionResult> ExportFile(
            int projectId,
            int? controlId,
            List<int>? groupIds,
            string? status,
            string? scenarioType,
            int? departmentId,
            string? format)
        {
            var selectedStatus = NormalizeIndexStatus(status);
            var selectedScenarioType = NormalizeScenarioTypeFilter(scenarioType);
            var selectedGroupIds = (groupIds ?? new List<int>())
                .Where(id => id > 0)
                .Distinct()
                .ToList();

            var project = await _context.Projects
                .AsNoTracking()
                .Include(p => p.Coop)
                .Include(p => p.Department)
                .Include(p => p.DepartmentLinks)
                    .ThenInclude(link => link.Department)
                .FirstOrDefaultAsync(p => p.ProjectId == projectId);

            if (project == null)
                return NotFound();

            var scenarios = await _context.TestScenarios
                .AsNoTracking()
                .Include(x => x.Group)
                    .ThenInclude(x => x!.Control)
                .Where(x =>
                    x.project_id == projectId &&
                    (!departmentId.HasValue ||
                        (x.Group != null && x.Group.Control != null &&
                            x.Group.Control.department_id == departmentId.Value)) &&
                    (
                        (selectedGroupIds.Count == 0 && !controlId.HasValue) ||
                        (selectedGroupIds.Count > 0 && x.group_id.HasValue && selectedGroupIds.Contains(x.group_id.Value)) ||
                        (selectedGroupIds.Count == 0
                            && controlId.HasValue
                            && x.Group != null
                            && x.Group.is_active
                            && x.Group.Control != null
                            && x.Group.Control.is_active
                            && x.Group.control_id == controlId.Value)
                    ) &&
                    (string.IsNullOrWhiteSpace(selectedStatus) || x.status == selectedStatus) &&
                    (string.IsNullOrWhiteSpace(selectedScenarioType) || x.scenario_type == selectedScenarioType)
                )
                .OrderBy(x => x.Group != null && x.Group.Control != null ? x.Group.Control.sort_order : int.MaxValue)
                .ThenBy(x => x.Group != null ? x.Group.sort_order : int.MaxValue)
                .ThenBy(x => x.sort_order)
                .ThenBy(x => x.scenario_id)
                .ToListAsync();

            static string TextOrDash(string? value) =>
                string.IsNullOrWhiteSpace(value) ? "-" : value.Trim();

            var isMarkdown = string.Equals(format?.Trim(), "md", StringComparison.OrdinalIgnoreCase);
            var text = new StringBuilder();

            if (isMarkdown)
            {
                text.AppendLine("# Test Scenarios");
                text.AppendLine();
                text.AppendLine($"- **สหกรณ์:** {TextOrDash(project.Coop?.CoopName)}");
                text.AppendLine($"- **โครงการ:** {TextOrDash(project.ProjectName)}");
                text.AppendLine($"- **ฝ่าย:** {TextOrDash(project.DepartmentNames)}");
                text.AppendLine($"- **ผู้ทดสอบ:** {(string.IsNullOrWhiteSpace(selectedScenarioType) ? "ทั้งหมด" : selectedScenarioType)}");
                text.AppendLine($"- **สถานะ:** {(string.IsNullOrWhiteSpace(selectedStatus) ? "ทั้งหมด" : TestScenarioDisplay.StatusText(selectedStatus))}");
                text.AppendLine($"- **จำนวน:** {scenarios.Count} รายการ");
                text.AppendLine($"- **วันที่ Export:** {DateTime.Now:dd/MM/yyyy HH:mm}");
                text.AppendLine();
                text.AppendLine("---");

                for (var index = 0; index < scenarios.Count; index++)
                {
                    var scenario = scenarios[index];
                    text.AppendLine();
                    text.AppendLine($"## {index + 1:D3}. {TextOrDash(scenario.scenario_code)} - {TextOrDash(scenario.title)}");
                    text.AppendLine();
                    text.AppendLine($"- **Template Groups Control:** {TextOrDash(scenario.Group?.Control?.control_name)}");
                    text.AppendLine($"- **Template Group:** {TextOrDash(scenario.Group?.group_name)}");
                    text.AppendLine($"- **ผู้ทดสอบ:** {TextOrDash(scenario.scenario_type)}");
                    text.AppendLine($"- **Priority:** {TextOrDash(scenario.priority)}");
                    text.AppendLine($"- **สถานะ:** {TestScenarioDisplay.StatusText(scenario.status)}");
                    text.AppendLine();
                    text.AppendLine("### Precondition");
                    text.AppendLine();
                    text.AppendLine(TextOrDash(scenario.precondition));
                    text.AppendLine();
                    text.AppendLine("### Test Steps");
                    text.AppendLine();
                    text.AppendLine(TextOrDash(scenario.steps));
                    text.AppendLine();
                    text.AppendLine("### Expected Result");
                    text.AppendLine();
                    text.AppendLine(TextOrDash(scenario.expected_result));
                    text.AppendLine();
                    text.AppendLine("### Remark");
                    text.AppendLine();
                    text.AppendLine(TextOrDash(scenario.remark));
                    text.AppendLine();
                    text.AppendLine("---");
                }

                if (scenarios.Count == 0)
                {
                    text.AppendLine();
                    text.AppendLine("> ไม่พบ Test Scenario ตามตัวกรองที่เลือก");
                }
            }
            else
            {
                text.AppendLine("TEST SCENARIOS");
                text.AppendLine(new string('=', 80));
                text.AppendLine($"สหกรณ์: {TextOrDash(project.Coop?.CoopName)}");
                text.AppendLine($"โครงการ: {TextOrDash(project.ProjectName)}");
                text.AppendLine($"ฝ่าย: {TextOrDash(project.DepartmentNames)}");
                text.AppendLine($"ผู้ทดสอบ: {(string.IsNullOrWhiteSpace(selectedScenarioType) ? "ทั้งหมด" : selectedScenarioType)}");
                text.AppendLine($"สถานะ: {(string.IsNullOrWhiteSpace(selectedStatus) ? "ทั้งหมด" : TestScenarioDisplay.StatusText(selectedStatus))}");
                text.AppendLine($"จำนวน: {scenarios.Count} รายการ");
                text.AppendLine($"วันที่ Export: {DateTime.Now:dd/MM/yyyy HH:mm}");
                text.AppendLine(new string('=', 80));

                for (var index = 0; index < scenarios.Count; index++)
                {
                    var scenario = scenarios[index];
                    text.AppendLine();
                    text.AppendLine($"[{index + 1:D3}] {TextOrDash(scenario.scenario_code)} - {TextOrDash(scenario.title)}");
                    text.AppendLine(new string('-', 80));
                    text.AppendLine($"Template Groups Control: {TextOrDash(scenario.Group?.Control?.control_name)}");
                    text.AppendLine($"Template Group: {TextOrDash(scenario.Group?.group_name)}");
                    text.AppendLine($"ผู้ทดสอบ: {TextOrDash(scenario.scenario_type)}");
                    text.AppendLine($"Priority: {TextOrDash(scenario.priority)}");
                    text.AppendLine($"สถานะ: {TestScenarioDisplay.StatusText(scenario.status)}");
                    text.AppendLine();
                    text.AppendLine("PRECONDITION");
                    text.AppendLine(TextOrDash(scenario.precondition));
                    text.AppendLine();
                    text.AppendLine("TEST STEPS");
                    text.AppendLine(TextOrDash(scenario.steps));
                    text.AppendLine();
                    text.AppendLine("EXPECTED RESULT");
                    text.AppendLine(TextOrDash(scenario.expected_result));
                    text.AppendLine();
                    text.AppendLine("REMARK");
                    text.AppendLine(TextOrDash(scenario.remark));
                    text.AppendLine(new string('=', 80));
                }

                if (scenarios.Count == 0)
                {
                    text.AppendLine();
                    text.AppendLine("ไม่พบ Test Scenario ตามตัวกรองที่เลือก");
                }
            }

            var content = text.ToString().ReplaceLineEndings("\r\n");
            var bytes = Encoding.UTF8.GetPreamble()
                .Concat(Encoding.UTF8.GetBytes(content))
                .ToArray();
            var extension = isMarkdown ? "md" : "txt";
            var contentType = isMarkdown
                ? "text/markdown; charset=utf-8"
                : "text/plain; charset=utf-8";
            var fileName = $"TestScenarios_Project-{projectId}_{DateTime.Now:yyyyMMdd-HHmm}.{extension}";

            return File(bytes, contentType, fileName);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequireMenu("TestScenarios.DeleteAll")]
        public async Task<IActionResult> DeleteAll(int projectId, string? scenarioType, int? departmentId, string? returnUrl)
        {
            var selectedScenarioType = NormalizeScenarioTypeFilter(scenarioType);
            var scenarios = await _context.TestScenarios
                .Include(x => x.Group)
                    .ThenInclude(x => x!.Control)
                .Where(x =>
                    x.project_id == projectId &&
                    (!departmentId.HasValue ||
                        (x.Group != null && x.Group.Control != null &&
                            x.Group.Control.department_id == departmentId.Value)) &&
                    (string.IsNullOrWhiteSpace(selectedScenarioType) || x.scenario_type == selectedScenarioType))
                .ToListAsync();

            if (!scenarios.Any())
            {
                if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
                    return LocalRedirect(returnUrl);

                return RedirectToAction("Index", new { projectId, scenarioType = selectedScenarioType, departmentId });
            }

            var scenarioIds = scenarios.Select(s => s.scenario_id).ToList();

            var attachments = _context.TestScenarioAttachments
                .Where(a => scenarioIds.Contains(a.ScenarioId))
                .ToList();

            foreach (var item in attachments)
            {
                var fullPath = Path.Combine(
                    Directory.GetCurrentDirectory(),
                    "wwwroot",
                    (item.FilePath ?? "").TrimStart('/')
                );

                if (System.IO.File.Exists(fullPath))
                    System.IO.File.Delete(fullPath);
            }

            _context.TestScenarioAttachments.RemoveRange(attachments);
            _context.TestScenarios.RemoveRange(scenarios);

            await _context.SaveChangesAsync();
            await RenumberScenarioCodesAsync(projectId);

            if (!string.IsNullOrWhiteSpace(returnUrl) && Url.IsLocalUrl(returnUrl))
                return LocalRedirect(returnUrl);

            return RedirectToAction("Index", new { projectId, scenarioType = selectedScenarioType, departmentId });
        }
        [HttpPost]
        [RequireMenu("TestScenarios.Sort")]
        public async Task<IActionResult> UpdateSort([FromBody] List<SortDto> data)
        {
            if (data == null || data.Count == 0)
                return BadRequest();

            var projectIds = new HashSet<int>();

            foreach (var item in data)
            {
                var scenario = await _context.TestScenarios.FindAsync(item.id);
                if (scenario != null)
                {
                    scenario.sort_order = item.sort;
                    projectIds.Add(scenario.project_id);
                }
            }

            await _context.SaveChangesAsync();

            foreach (var projectId in projectIds)
            {
                await RenumberScenarioCodesAsync(projectId);
            }

            return Ok();
        }

        private string ResolveIndexStatusFilter(string? status)
        {
            if (!Request.Query.ContainsKey("status"))
                return NormalizeIndexStatus(HttpContext.Session.GetString(IndexStatusFilterKey));

            var selectedStatus = NormalizeIndexStatus(status);
            if (string.IsNullOrWhiteSpace(selectedStatus))
            {
                HttpContext.Session.Remove(IndexStatusFilterKey);
                return "";
            }

            HttpContext.Session.SetString(IndexStatusFilterKey, selectedStatus);
            return selectedStatus;
        }

        private string ResolveIndexScenarioTypeFilter(string? scenarioType)
        {
            if (!Request.Query.ContainsKey("scenarioType"))
                return NormalizeScenarioTypeFilter(HttpContext.Session.GetString(IndexScenarioTypeFilterKey));

            var selectedScenarioType = NormalizeScenarioTypeFilter(scenarioType);
            if (string.IsNullOrWhiteSpace(selectedScenarioType))
            {
                HttpContext.Session.Remove(IndexScenarioTypeFilterKey);
                return "";
            }

            HttpContext.Session.SetString(IndexScenarioTypeFilterKey, selectedScenarioType);
            return selectedScenarioType;
        }

        private int? ResolveIndexDepartmentFilter(int? departmentId, IReadOnlySet<int> activeDepartmentIds)
        {
            if (!Request.Query.ContainsKey("departmentId"))
            {
                var rememberedValue = HttpContext.Session.GetString(IndexDepartmentFilterKey);
                return int.TryParse(rememberedValue, out var rememberedDepartmentId)
                    && activeDepartmentIds.Contains(rememberedDepartmentId)
                        ? rememberedDepartmentId
                        : null;
            }

            if (!departmentId.HasValue || !activeDepartmentIds.Contains(departmentId.Value))
            {
                HttpContext.Session.Remove(IndexDepartmentFilterKey);
                return null;
            }

            HttpContext.Session.SetString(IndexDepartmentFilterKey, departmentId.Value.ToString());
            return departmentId.Value;
        }

        private static string NormalizeIndexStatus(string? status)
        {
            var value = (status ?? "").Trim().ToUpperInvariant();
            return ScenarioStatusFilters.Any(x => x.Value == value) ? value : "";
        }

        private static string NormalizeScenarioType(string? scenarioType)
        {
            var value = (scenarioType ?? "").Trim().ToUpperInvariant();
            return value == "DEV" ? "DEV" : "BA";
        }

        private static string NormalizeScenarioTypeFilter(string? scenarioType)
        {
            var value = (scenarioType ?? "").Trim().ToUpperInvariant();
            return value is "BA" or "DEV" ? value : "";
        }

        private async Task RenumberScenarioCodesAsync(int projectId)
        {
            var scenarios = await _context.TestScenarios
                .Include(x => x.Group)
                    .ThenInclude(x => x!.Control)
                .Where(x => x.project_id == projectId)
                .OrderBy(x => x.Group != null && x.Group.Control != null ? x.Group.Control.sort_order : int.MaxValue)
                .ThenBy(x => x.Group != null ? x.Group.sort_order : int.MaxValue)
                .ThenBy(x => x.Group != null ? x.Group.group_name : string.Empty)
                .ThenBy(x => x.sort_order)
                .ThenBy(x => x.scenario_id)
                .ToListAsync();

            var number = 1;
            var changed = false;

            foreach (var scenario in scenarios)
            {
                var nextCode = $"TC-{number++:D4}";
                if (string.Equals(scenario.scenario_code, nextCode, StringComparison.OrdinalIgnoreCase))
                    continue;

                scenario.scenario_code = nextCode;
                scenario.updated_at = DateTime.Now;
                changed = true;
            }

            if (changed)
            {
                foreach (var scenario in scenarios)
                {
                    scenario.scenario_code = $"TMP{scenario.scenario_id:D7}";
                    scenario.updated_at = DateTime.Now;
                }

                await _context.SaveChangesAsync();

                number = 1;
                foreach (var scenario in scenarios)
                {
                    scenario.scenario_code = $"TC-{number++:D4}";
                    scenario.updated_at = DateTime.Now;
                }

                await _context.SaveChangesAsync();
            }
        }

        private async Task<int> GetNextScenarioNumberAsync(int projectId)
        {
            var codes = await _context.TestScenarios
                .AsNoTracking()
                .Where(x => x.project_id == projectId)
                .Select(x => x.scenario_code)
                .ToListAsync();

            var maxNumber = 0;
            foreach (var code in codes)
            {
                if (string.IsNullOrWhiteSpace(code) || !code.Contains("-"))
                    continue;

                var parts = code.Split('-');
                if (int.TryParse(parts.Last(), out var number) && number > maxNumber)
                    maxNumber = number;
            }

            return maxNumber + 1;
        }

        public class SortDto
        {
            public int id { get; set; }
            public int sort { get; set; }
        }
    }
}
