using Microsoft.EntityFrameworkCore;
using ProjectTracking.Data;
using ProjectTracking.Models;
namespace ProjectTracking.Services.Security;

public sealed record SecurityScanRun(SecurityScan Scan,IReadOnlyList<SecurityScan> Scans,IReadOnlyList<SecurityWebsiteScanPart> Parts)
{
    public bool IsBatch => Parts.Count > 0;
    public bool IsWebsiteBatch => IsBatch && Scan.Engine == "ZAP";
    public bool IsApplicationBatch => IsBatch && Scan.Engine == "MobSF";
    public string BatchLabel => IsApplicationBatch ? "Application" : "Website";
    public long[] Ids=>Scans.Select(x=>x.Id).ToArray();
    public bool HasResults=>Scans.Any(x=>x.Status=="Completed");
    public bool Terminal=>Scans.All(x=>x.Status is "Completed" or "Failed" or "Cancelled");
    public string Section(long scanId)=>Parts.FirstOrDefault(x=>x.ScanId==scanId)?.Section??"";
    public static SecurityScanRun Create(IEnumerable<SecurityScan> source,IEnumerable<SecurityWebsiteScanPart> sourceParts)
    {
        var scans=source.OrderBy(x=>x.Id).ToList();
        var parts=sourceParts.Where(x=>scans.Any(s=>s.Id==x.ScanId)).ToList();
        var first=scans[0];
        var status=scans.Any(x=>x.Status is "Running" or "Processing")?"Running":scans.Any(x=>x.Status=="Queued")?"Queued":scans.All(x=>x.Status=="Completed")?"Completed":scans.Any(x=>x.Status=="Failed")?"Failed":"Cancelled";
        // Display model only: never change the persisted per-engine jobs or their leases.
        var display=new SecurityScan{Id=first.Id,VersionId=first.VersionId,Workflow=first.Workflow,Engine=first.Engine,Mode=first.Mode,Status=status,
            CreatedAt=scans.Min(x=>x.CreatedAt),StartedAt=scans.Min(x=>x.StartedAt),
            FinishedAt=scans.All(x=>x.Status is "Completed" or "Failed" or "Cancelled")?scans.Max(x=>x.FinishedAt):null,
            TargetUrl=parts.Count>0 && first.Engine=="ZAP"?string.Join(" · ",scans.Select(x=>x.TargetUrl).Distinct()):first.TargetUrl,RequiresLogin=first.RequiresLogin,AuthProfile=first.AuthProfile,EngineVersion=first.EngineVersion,
            Coverage=string.Join(" · ",scans.Select(x=>parts.FirstOrDefault(p=>p.ScanId==x.Id) is {} part?SecurityValues.SectionLabel(part.Section)+": "+SecurityValues.StatusLabel(x.Status)+" — "+x.Coverage:x.Coverage)),
            Error=string.Join("\n",scans.Where(x=>x.Error!=null).Select(x=>(parts.FirstOrDefault(p=>p.ScanId==x.Id) is {} p?SecurityValues.SectionLabel(p.Section)+": ":"")+x.Error))};
        if(string.IsNullOrEmpty(display.Error))display.Error=null;
        return new(display,scans,parts);
    }
    public static List<SecurityScanRun> Group(IEnumerable<SecurityScan> scans,IEnumerable<SecurityWebsiteScanPart> parts)
    {
        var byId=parts.ToDictionary(x=>x.ScanId);
        return scans.GroupBy(s=>GroupKey(s.Id,s.VersionId,s.Workflow,s.Engine,s.Mode,byId.GetValueOrDefault(s.Id)?.BatchKey))
            .Select(g=>Create(g,g.Where(s=>byId.ContainsKey(s.Id)).Select(s=>byId[s.Id])))
            .OrderByDescending(x=>x.Scan.CreatedAt).ToList();
    }
    private static string GroupKey(long id, long versionId, string workflow, string engine, string mode, string? batchKey) =>
        batchKey == null ? $"single:{id}" : $"{(engine == "MobSF" ? 0 : versionId)}:{workflow}:{engine}:{mode}:{batchKey}";

    public static string RoundLabel(IReadOnlyDictionary<long, int> roundNumbers, long scanId) =>
        roundNumbers.TryGetValue(scanId, out var number) ? $"#{number}" : "—";

    public static async Task<Dictionary<long, int>> ReadRoundNumbersAsync(AppDbContext db, int projectId, CancellationToken ct)
    {
        var scans = await (from scan in db.SecurityScanRows
                           join version in db.SecurityVersionRows on scan.VersionId equals version.Id
                           join system in db.SecuritySystemRows on version.SystemId equals system.Id
                           join part in db.SecurityWebsiteScanParts on scan.Id equals part.ScanId into parts
                           from part in parts.DefaultIfEmpty()
                           where system.ProjectId == projectId
                           orderby scan.Id
                           select new { scan.Id, scan.VersionId, scan.Workflow, scan.Engine, scan.Mode, BatchKey = part == null ? null : part.BatchKey })
            .ToListAsync(ct);

        // GroupBy preserves first occurrence order, so each batch is numbered by its first scan ID.
        return scans.GroupBy(scan => GroupKey(scan.Id, scan.VersionId, scan.Workflow, scan.Engine, scan.Mode, scan.BatchKey))
            .SelectMany((group, index) => group.Select(scan => (scan.Id, Number: index + 1)))
            .ToDictionary(scan => scan.Id, scan => scan.Number);
    }

    public static async Task<SecurityScanRun> LoadAsync(AppDbContext db,SecurityScan scan,CancellationToken ct)
    {
        var part=await db.SecurityWebsiteScanParts.AsNoTracking().SingleOrDefaultAsync(x=>x.ScanId==scan.Id,ct);
        if(part==null)return Create(new[]{scan},Array.Empty<SecurityWebsiteScanPart>());
        var siblings=await (from p in db.SecurityWebsiteScanParts join s in db.SecurityScanRows on p.ScanId equals s.Id
            join version in db.SecurityVersionRows on s.VersionId equals version.Id
            join system in db.SecuritySystemRows on version.SystemId equals system.Id
            where p.BatchKey==part.BatchKey && s.Workflow==scan.Workflow && s.Engine==scan.Engine && s.Mode==scan.Mode
                && (s.VersionId==scan.VersionId || (scan.Engine=="MobSF"
                    && (from currentVersion in db.SecurityVersionRows
                        join currentSystem in db.SecuritySystemRows on currentVersion.SystemId equals currentSystem.Id
                        where currentVersion.Id==scan.VersionId select currentSystem.ProjectId).Contains(system.ProjectId)))
            select s).AsNoTracking().ToListAsync(ct);
        var ids=siblings.Select(x=>x.Id).ToArray();
        return Create(siblings,await db.SecurityWebsiteScanParts.AsNoTracking().Where(x=>ids.Contains(x.ScanId)).ToListAsync(ct));
    }
    public string ComparisonKey()=>string.Join("|",Scans.Select(s=>$"{Section(s.Id)}:{s.TargetUrl}:{s.RequiresLogin}").OrderBy(x=>x,StringComparer.Ordinal));
}
