using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using ProjectTracking.Data;
using ProjectTracking.Middleware;
using ProjectTracking.Models;
using ProjectTracking.Services;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ProjectTracking.Controllers;

[RequireMenu("Projects.Index")]
public sealed class ProjectSyncController(AppDbContext db) : BaseController
{
    [HttpGet]
    public async Task<IActionResult> Index(int projectId, int? runId, bool edit, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.ProjectId == projectId, ct);
        if (project == null) return NotFound();
        var runs = db.Set<ProjectSyncRun>().AsNoTracking().Where(run => run.ProjectId == projectId);
        ViewBag.ProjectName = project.ProjectName;
        ViewBag.ProjectId = projectId;
        var history = await runs.OrderByDescending(run => run.Id).Take(100)
            .Select(run => new ProjectSyncRun { Id = run.Id, CreatedAtUtc = run.CreatedAtUtc, ComparedAtUtc = run.ComparedAtUtc })
            .ToListAsync(ct);
        if (history.Count > 0)
        {
            var latestId = history[0].Id;
            var latestRound = await runs.CountAsync(run => run.Id <= latestId, ct);
            for (var index = 0; index < history.Count; index++)
                history[index].RoundNumber = latestRound - index;
        }
        ViewBag.History = history;
        if (runId == null) return View();
        var selected = await runs.FirstOrDefaultAsync(run => run.Id == runId, ct);
        if (selected == null) return NotFound();
        selected.RoundNumber = history.FirstOrDefault(run => run.Id == selected.Id)?.RoundNumber
            ?? await runs.CountAsync(run => run.Id <= selected.Id, ct);
        ViewBag.EditPairs = edit && selected.PlanJson != null;
        return View(selected);
    }

    [HttpGet]
    public async Task<IActionResult> Report(int projectId, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().Include(p => p.Coop)
            .FirstOrDefaultAsync(p => p.ProjectId == projectId, ct);
        if (project == null) return NotFound();

        ViewBag.ProjectId = projectId;
        ViewBag.ProjectName = project.ProjectDisplayName;
        return View(await ProjectSyncReportReader.ReadLatestAsync(db, projectId, ct));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(int projectId, IFormFile? maria, IFormFile? oracle, CancellationToken ct)
    {
        if (!await db.Projects.AnyAsync(project => project.ProjectId == projectId, ct)) return NotFound();
        try
        {
            var draft = new SyncDraft(
                SyncComparison.ReadStructure(await Read(maria, ct), false),
                SyncComparison.ReadStructure(await Read(oracle, ct), true));
            var run = new ProjectSyncRun
            {
                ProjectId = projectId,
                CreatedAtUtc = DateTime.UtcNow,
                StructureJson = JsonSerializer.Serialize(draft)
            };
            db.Add(run);
            await db.SaveChangesAsync(ct);
            return RedirectToAction(nameof(Index), new { projectId, runId = run.Id });
        }
        catch (Exception ex) when (ex is FormatException or RegexMatchTimeoutException or ArgumentException)
        {
            TempData["SyncError"] = ex is FormatException ? ex.Message : "อ่านไฟล์โครงสร้างไม่ได้";
            return RedirectToAction(nameof(Index), new { projectId });
        }
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Process(int projectId, int runId, string operation,
        List<SyncPair> pairs, [FromForm] Dictionary<string, string>? dateColumns, IFormFile? maria, IFormFile? oracle, CancellationToken ct)
    {
        var run = await db.Set<ProjectSyncRun>().FirstOrDefaultAsync(r => r.ProjectId == projectId && r.Id == runId, ct);
        if (run == null) return NotFound();
        if (operation is not ("plan" or "edit-plan" or "oracle" or "mariadb" or "data-pack" or "difference-data-pack" or "save-data-pack-dates" or "save-difference-pack-dates" or "compare" or "compare-again")) return BadRequest();
        try
        {
            if (!ModelState.IsValid) throw new FormatException("ข้อมูลที่ส่งมาไม่ถูกต้อง");
            var draft = JsonSerializer.Deserialize<SyncDraft>(run.StructureJson)!;
            var saved = run.ResultJson == null ? null : JsonSerializer.Deserialize<SyncResult>(run.ResultJson);
            var plan = run.PlanJson == null ? null : JsonSerializer.Deserialize<SyncPair[]>(run.PlanJson);
            if ((operation == "plan") != (plan == null))
                throw new FormatException("กรุณายืนยันคู่ตารางก่อนดาวน์โหลด SQL หรือนำเข้า CSV");
            var selected = operation is "plan" or "edit-plan"
                ? pairs.Where(pair => pair.Oracle >= 0).ToArray()
                : plan!;
            if (operation is "save-data-pack-dates" or "save-difference-pack-dates" or "data-pack" or "difference-data-pack")
            {
                var datePlan = SyncComparison.ApplyDataPackDateChoices(draft, selected, dateColumns);
                if (operation is "save-data-pack-dates" or "save-difference-pack-dates")
                {
                    run.PlanJson = JsonSerializer.Serialize(datePlan);
                    await db.SaveChangesAsync(ct);
                    var section = operation == "save-difference-pack-dates" ? "sync-result" : "sync-setup";
                    TempData["SyncDateChoicesSaved"] = section;
                    return RedirectToAction(nameof(Index), controllerName: null, routeValues: new { projectId, runId }, fragment: section);
                }

                var exportDates = datePlan.ToDictionary(pair => draft.Maria[pair.Maria].Name,
                    pair => pair.DataPackDateColumn ?? "", StringComparer.OrdinalIgnoreCase);
                if (operation == "data-pack")
                    return File(Encoding.UTF8.GetBytes(SyncComparison.MakeDataPack(draft, selected, exportDates)),
                        "application/octet-stream", $"sync-{runId}-data-pack.sql");

                if (saved == null)
                    throw new FormatException("กรุณาบันทึกผลเปรียบเทียบก่อนดาวน์โหลด SQL Pack Data เฉพาะตารางที่มีผลต่าง");
                return File(Encoding.UTF8.GetBytes(SyncComparison.MakeDifferenceDataPack(draft, saved, exportDates)),
                    "application/octet-stream", $"sync-{runId}-difference-data-pack.sql");
            }
            var sql = SyncComparison.MakeSql(draft, selected);
            if (operation is "plan" or "edit-plan")
            {
                var destination = run;
                if (saved != null)
                {
                    destination = new ProjectSyncRun
                    {
                        ProjectId = run.ProjectId,
                        CreatedAtUtc = DateTime.UtcNow,
                        StructureJson = run.StructureJson
                    };
                    db.Add(destination);
                }

                destination.PlanJson = JsonSerializer.Serialize(selected);
                await db.SaveChangesAsync(ct);
                return RedirectToAction(nameof(Index), controllerName: null,
                    routeValues: new { projectId, runId = destination.Id }, fragment: "sync-setup");
            }
            else if (operation is "compare" or "compare-again")
            {
                var compareAgain = operation == "compare-again";
                if (compareAgain != (saved != null))
                    throw new FormatException(compareAgain ? "กรุณาเลือกใช้โครงสร้างจากรอบที่บันทึกผลแล้ว" : "รอบนี้บันทึกผลแล้ว");

                var metrics = SyncComparison.Compare(await Read(maria, ct), await Read(oracle, ct), sql.Maria, draft);
                var comparedAt = DateTime.UtcNow;
                var destination = run;
                if (compareAgain)
                {
                    destination = new ProjectSyncRun
                    {
                        ProjectId = run.ProjectId,
                        CreatedAtUtc = comparedAt,
                        StructureJson = run.StructureJson,
                        PlanJson = run.PlanJson
                    };
                    db.Add(destination);
                }

                destination.ResultJson = JsonSerializer.Serialize(new SyncResult(selected, metrics));
                destination.ComparedAtUtc = comparedAt;
                await db.SaveChangesAsync(ct);
                return RedirectToAction(nameof(Index), controllerName: null, routeValues: new { projectId, runId = destination.Id }, fragment: "sync-result");
            }
            else
            {
                return File(Encoding.UTF8.GetBytes(operation == "oracle" ? sql.Oracle : sql.Maria),
                    "application/octet-stream", $"sync-{runId}-{operation}.sql");
            }
        }
        catch (Exception ex) when (ex is FormatException or Microsoft.VisualBasic.FileIO.MalformedLineException or DbUpdateConcurrencyException)
        {
            TempData["SyncError"] = ex switch
            {
                FormatException => ex.Message,
                DbUpdateConcurrencyException => "รอบนี้ถูกแก้ไขพร้อมกัน กรุณาลองอีกครั้ง",
                _ => "อ่าน CSV ไม่ได้"
            };
        }
        return RedirectToAction(nameof(Index), new { projectId, runId, edit = operation == "edit-plan" });
    }

    [HttpPost, ValidateAntiForgeryToken, RequireMenu("Projects.Delete")]
    public async Task<IActionResult> DeleteRun(int projectId, int runId, CancellationToken ct)
    {
        var deleted = await db.Set<ProjectSyncRun>()
            .Where(run => run.ProjectId == projectId && run.Id == runId)
            .ExecuteDeleteAsync(ct);

        if (deleted == 0) return NotFound();
        TempData["SyncSuccess"] = "ลบรอบเปรียบเทียบแล้ว";
        return RedirectToAction(nameof(Index), controllerName: null,
            routeValues: new { projectId }, fragment: "sync-history");
    }

    private static async Task<string> Read(IFormFile? file, CancellationToken ct)
    {
        if (file == null || file.Length is < 1 or > 2097152)
            throw new FormatException("กรุณาเลือกไฟล์ขนาดไม่เกิน 2 MB");
        using var reader = new StreamReader(file.OpenReadStream(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(ct);
    }
}
