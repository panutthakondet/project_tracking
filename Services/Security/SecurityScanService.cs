using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using ProjectTracking.Data;
using ProjectTracking.Models;
using System.Text;
namespace ProjectTracking.Services.Security;
public class SecurityScanService(AppDbContext db,SecurityStorage storage,IConfiguration config,SecurityLoginStore? loginStore=null, ILogger<SecurityScanService>? logger=null)
{
    private int? issueNameLimit;

    private Task<IDbContextTransaction> BeginReadCommittedTransactionAsync(CancellationToken ct) =>
        db.Database.IsMySql()
            ? db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct)
            : db.Database.BeginTransactionAsync(ct);

    private async Task<int> GetIssueNameLimitAsync(CancellationToken ct)
    {
        if (issueNameLimit.HasValue) return issueNameLimit.Value;
        const int applicationLimit = 500;
        if (db.Database.ProviderName != "Pomelo.EntityFrameworkCore.MySql") return applicationLimit;

        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText = """
            SELECT CHARACTER_MAXIMUM_LENGTH
            FROM information_schema.COLUMNS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'ProjectIssues' AND COLUMN_NAME = 'IssueName'
            """;
        var capacity = await command.ExecuteScalarAsync(ct);
        issueNameLimit = capacity is null or DBNull
            ? applicationLimit
            : (int)Math.Clamp(Convert.ToInt64(capacity), 1, applicationLimit);
        return issueNameLimit.Value;
    }

    public bool WorkerConfigured=>(Environment.GetEnvironmentVariable("SECURITY_WORKER_KEY")??config["SECURITY_WORKER_KEY"])?.Length>=32;
    public static Uri ValidateUrl(string? value)
    {
        if(value?.Length>2000||!Uri.TryCreate(value,UriKind.Absolute,out var uri)||uri.Scheme is not ("http" or "https")||uri.UserInfo!=""||uri.Fragment!=""||uri.HostNameType==UriHostNameType.Unknown)throw new InvalidOperationException("ระบุ URL http/https โดยไม่ใส่รหัสผ่านหรือ fragment ใน URL");
        return uri;
    }
    public static string TargetHost(string? url)
    {
        var host=ValidateUrl(url).IdnHost.TrimEnd('.').ToLowerInvariant();
        if(host.Length is 0 or >253)throw new InvalidOperationException("ชื่อโดเมนไม่ถูกต้อง");
        return host;
    }
    public Task<bool> IsHostApprovedAsync(int projectId,string host,CancellationToken ct)=>db.SecurityHostApprovals.AnyAsync(x=>x.ProjectId==projectId&&x.Host==host&&x.IsApproved,ct);
    public async Task SetHostApprovalAsync(int projectId,string host,bool approved,int userId,CancellationToken ct)
    {
        var row=await db.SecurityHostApprovals.SingleOrDefaultAsync(x=>x.ProjectId==projectId&&x.Host==host,ct);
        if(row==null){row=new(){ProjectId=projectId,Host=host};db.SecurityHostApprovals.Add(row);}
        row.IsApproved=approved;row.UpdatedBy=userId;row.UpdatedAt=DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
    }
    public async Task<long> QueueAsync(long versionId,string mode,string requestKey,int userId,CancellationToken ct,SecurityWebsiteTarget? websiteTarget=null,string workflow="Formal")
    {
        if(workflow is not ("Formal" or "Development"))throw new InvalidOperationException("รูปแบบการทำงานไม่ถูกต้อง");
        if(!WorkerConfigured)throw new InvalidOperationException("ยังไม่ได้ตั้งค่า SECURITY_WORKER_KEY และเครื่องสแกน กรุณาติดตั้งตามคู่มือก่อน");
        if(!Guid.TryParse(requestKey,out _))throw new InvalidOperationException("รหัสคำขอไม่ถูกต้อง");
        var existing=await db.SecurityScanRows.SingleOrDefaultAsync(x=>x.RequestKey==requestKey,ct);if(existing!=null){if(existing.VersionId!=versionId||existing.CreatedBy!=userId||existing.Workflow!=workflow)throw new InvalidOperationException("คำขอสแกนไม่ตรงกัน");return existing.Id;}
        var version=await db.SecurityVersionRows.SingleAsync(x=>x.Id==versionId,ct);var system=await db.SecuritySystemRows.SingleAsync(x=>x.Id==version.SystemId,ct);
        if(system.Workflow!=workflow)throw new InvalidOperationException("ระบบนี้อยู่คนละฝั่งกับรูปแบบการสแกนที่เลือก");
        if(websiteTarget!=null){
            if(websiteTarget.SystemId!=system.Id||SecurityValues.IsMobile(system.Kind)||!websiteTarget.Enabled)throw new InvalidOperationException("ส่วนเว็บไซต์ไม่ตรงกับระบบ");
            system.TargetUrl=websiteTarget.TargetUrl;system.RequiresLogin=websiteTarget.RequiresLogin;system.AuthProfile=websiteTarget.AuthProfile;
            // Execution settings are snapshots; do not persist these overrides to the parent system.
            db.Entry(system).State=EntityState.Detached;
        }
        if(SecurityValues.IsMobile(system.Kind)){
            if(mode!="Static")throw new InvalidOperationException("แอปมือถือรองรับ Static Analysis ในรุ่นนี้");
            if(!await db.SecurityArtifactRows.AnyAsync(x=>x.VersionId==versionId,ct))throw new InvalidOperationException("เวอร์ชันนี้ยังไม่มีไฟล์ APK/IPA");
        }else{
            if(!await IsHostApprovedAsync(system.ProjectId,TargetHost(system.TargetUrl),ct))throw new InvalidOperationException("โดเมนนี้ยังไม่ได้รับอนุมัติ กรุณาให้ผู้มีสิทธิ์อนุมัติโดเมนจากหน้านี้ก่อนสั่งสแกน");
            ValidateUrl(system.TargetUrl);if(mode is not ("Passive" or "Active"))throw new InvalidOperationException("โหมดสแกนไม่ถูกต้อง");
            if(mode=="Active"&&version.Environment!="UAT")throw new InvalidOperationException("Active Scan เปิดใช้เฉพาะ UAT");
            if(system.RequiresLogin&&string.IsNullOrWhiteSpace(system.AuthProfile))throw new InvalidOperationException("กรุณาระบุโปรไฟล์ Login ที่ตั้งค่าบนเครื่องสแกน");
        }
        var scan=new SecurityScan{Workflow=workflow,VersionId=versionId,Mode=mode,Engine=SecurityValues.IsMobile(system.Kind)?"MobSF":"ZAP",TargetUrl=system.TargetUrl,AuthProfile=system.AuthProfile,RequiresLogin=system.RequiresLogin,CreatedBy=userId,RequestKey=requestKey};
        db.SecurityScanRows.Add(scan);
        try{await db.SaveChangesAsync(ct);return scan.Id;}
        catch(DbUpdateException){
            db.Entry(scan).State=EntityState.Detached;
            var duplicate=await db.SecurityScanRows.AsNoTracking().SingleOrDefaultAsync(x=>x.RequestKey==requestKey,ct);
            if(duplicate!=null&&duplicate.VersionId==versionId&&duplicate.CreatedBy==userId&&duplicate.Workflow==workflow)return duplicate.Id;
            throw;
        }
    }
    public async Task<IReadOnlyList<long>> QueueWebsiteAsync(long versionId,string mode,string requestKey,int userId,CancellationToken ct,string workflow="Formal")
    {
        if(workflow is not ("Formal" or "Development"))throw new InvalidOperationException("รูปแบบการทำงานไม่ถูกต้อง");
        if(!Guid.TryParse(requestKey,out var batch))throw new InvalidOperationException("รหัสคำขอไม่ถูกต้อง");
        var version=await db.SecurityVersionRows.AsNoTracking().SingleAsync(x=>x.Id==versionId,ct);
        var system=await db.SecuritySystemRows.AsNoTracking().SingleAsync(x=>x.Id==version.SystemId,ct);
        if(system.Workflow!=workflow)throw new InvalidOperationException("ระบบนี้อยู่คนละฝั่งกับรูปแบบการสแกนที่เลือก");
        if(SecurityValues.IsMobile(system.Kind))throw new InvalidOperationException("ระบบนี้ไม่ใช่ Website");
        await using var transaction=await db.Database.BeginTransactionAsync(ct);
        // Serialize requests for this Website before checking batch idempotency.
        await db.SecuritySystemRows.Where(x=>x.Id==system.Id).ExecuteUpdateAsync(set=>set.SetProperty(x=>x.CreatedBy,x=>x.CreatedBy),ct);
        var batchKey=batch.ToString();
        var previous=await (from part in db.SecurityWebsiteScanParts join scan in db.SecurityScanRows on part.ScanId equals scan.Id where part.BatchKey==batchKey select scan).AsNoTracking().ToListAsync(ct);
        if(previous.Count>0){if(previous.Any(x=>x.VersionId!=versionId||x.CreatedBy!=userId||x.Workflow!=workflow))throw new InvalidOperationException("คำขอสแกนไม่ตรงกัน");return previous.Select(x=>x.Id).ToArray();}
        var configured=await db.SecurityWebsiteTargets.AsNoTracking().Where(x=>x.SystemId==system.Id).ToListAsync(ct);
        var targets=configured.Where(x=>x.Enabled).OrderBy(x=>x.Section).ToList();
        if(configured.Count==0 && !string.IsNullOrWhiteSpace(system.TargetUrl))targets.Add(new(){SystemId=system.Id,Section=SecurityValues.LegacySection(system.Kind),TargetUrl=system.TargetUrl,Enabled=true,RequiresLogin=system.RequiresLogin,AuthProfile=system.AuthProfile});
        if(targets.Count==0)throw new InvalidOperationException("เปิดใช้งานและบันทึกอย่างน้อยหนึ่งส่วนของ Website ก่อนสแกน");
        foreach(var target in targets){
            if(!SecurityValues.WebsiteSections.Contains(target.Section))throw new InvalidOperationException("ประเภทส่วนเว็บไซต์ไม่ถูกต้อง");
            if(target.Section!="WebInfo"&&target.RequiresLogin&&!SecurityLoginStore.IsManaged(target.AuthProfile))throw new InvalidOperationException($"กรุณาบันทึก Login สำหรับ {SecurityValues.SectionLabel(target.Section)} ก่อนสแกน");
            if (target.RequiresLogin && SecurityLoginStore.IsManaged(target.AuthProfile))
            {
                if (loginStore == null) throw new InvalidOperationException("ระบบอ่านการตั้งค่า Login ไม่พร้อมใช้งาน");
                var login = await loginStore.ReadAsync(system.Id, target.AuthProfile!, target.TargetUrl, ct, allowDraft: true);
                try { SecurityLoginStore.Validate(login, target.TargetUrl); }
                catch (InvalidOperationException error)
                {
                    throw new InvalidOperationException($"{SecurityValues.SectionLabel(target.Section)}: {error.Message}", error);
                }
            }
        }
        var ids=new List<long>();
        foreach(var target in targets){
            var bytes=System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(batchKey+":"+target.Section));
            var key=new Guid(bytes.AsSpan(0,16)).ToString();
            var id=await QueueAsync(versionId,mode,key,userId,ct,target,workflow);
            db.SecurityWebsiteScanParts.Add(new(){ScanId=id,BatchKey=batchKey,Section=target.Section});ids.Add(id);
        }
        await db.SaveChangesAsync(ct);
await transaction.CommitAsync(ct);return ids;
    }

    public async Task<long> QueueApplicationAsync(int projectId, long[] versionIds, string requestKey,
        int userId, CancellationToken ct, string workflow)
    {
        if (workflow is not ("Formal" or "Development") || !Guid.TryParse(requestKey, out var request)
            || versionIds.Length is < 1 or > 2 || versionIds.Distinct().Count() != versionIds.Length)
            throw new InvalidOperationException("เลือกไฟล์ Application อย่างน้อยหนึ่งแพลตฟอร์ม");

        await using var transaction = await BeginReadCommittedTransactionAsync(ct);
        var versions = await (from version in db.SecurityVersionRows.AsNoTracking()
            join system in db.SecuritySystemRows.AsNoTracking() on version.SystemId equals system.Id
            where versionIds.Contains(version.Id) && system.ProjectId == projectId && system.Workflow == workflow
                && (system.Kind == "Android" || system.Kind == "iOS")
            orderby system.Id
            select new { version.Id, version.Environment, SystemId = system.Id, system.Kind }).ToListAsync(ct);
        if (versions.Count != versionIds.Length || versions.Select(version => version.Kind).Distinct().Count() != versions.Count)
            throw new InvalidOperationException("เลือกเวอร์ชัน Android และ iOS ของโครงการนี้ได้แพลตฟอร์มละหนึ่งเวอร์ชัน");
        if (versions.Select(version => version.Environment).Distinct().Count() != 1)
            throw new InvalidOperationException("Android และ iOS ต้องใช้สภาพแวดล้อมเดียวกัน");

        foreach (var version in versions)
            await db.SecuritySystemRows.Where(system => system.Id == version.SystemId)
                .ExecuteUpdateAsync(update => update.SetProperty(system => system.CreatedBy, system => system.CreatedBy), ct);

        var batchKey = request.ToString();
        var previous = await (from part in db.SecurityWebsiteScanParts.AsNoTracking()
            join scan in db.SecurityScanRows.AsNoTracking() on part.ScanId equals scan.Id
            where part.BatchKey == batchKey
            select scan).ToListAsync(ct);
        if (previous.Count > 0)
        {
            if (previous.Any(scan => scan.CreatedBy != userId || scan.Workflow != workflow || scan.Engine != "MobSF")
                || !previous.Select(scan => scan.VersionId).ToHashSet().SetEquals(versionIds))
                throw new InvalidOperationException("คำขอสแกนไม่ตรงกัน");

            return previous.Min(scan => scan.Id);
        }

        var scanIds = new List<long>();
        foreach (var version in versions.OrderBy(version => version.Kind, StringComparer.Ordinal))
        {
            var bytes = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(batchKey + ":" + version.Kind));
            var scanId = await QueueAsync(version.Id, "Static", new Guid(bytes.AsSpan(0, 16)).ToString(),
                userId, ct, workflow: workflow);
            scanIds.Add(scanId);
            db.SecurityWebsiteScanParts.Add(new() { ScanId = scanId, BatchKey = batchKey, Section = version.Kind });
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return scanIds.Min();
    }

    public async Task<SecurityJob?> ClaimAsync(CancellationToken ct)
    {
        var now=DateTime.UtcNow;
        await db.SecurityScanRows.Where(x=>x.Status=="Running"&&x.LeaseUntil<now).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Status,"Failed").SetProperty(x=>x.Error,"เครื่องสแกนขาดการติดต่อ กรุณาตรวจเครื่องแล้วสั่งรอบใหม่").SetProperty(x=>x.FinishedAt,now),ct);
        foreach(var id in await db.SecurityScanRows.AsNoTracking().Where(x=>x.Status=="Queued").OrderBy(x=>x.CreatedAt).Select(x=>x.Id).Take(10).ToListAsync(ct)){
            var token=Guid.NewGuid().ToString("N");
            var changed=await db.SecurityScanRows.Where(x=>x.Id==id&&x.Status=="Queued").ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Status,"Running").SetProperty(x=>x.LeaseToken,token).SetProperty(x=>x.LeaseUntil,now.AddMinutes(3)).SetProperty(x=>x.StartedAt,now),ct);
            if(changed==0)continue;
            var scan=await db.SecurityScanRows.AsNoTracking().SingleAsync(x=>x.Id==id,ct);var version=await db.SecurityVersionRows.AsNoTracking().SingleAsync(x=>x.Id==scan.VersionId,ct);var system=await db.SecuritySystemRows.AsNoTracking().SingleAsync(x=>x.Id==version.SystemId,ct);var artifact=await db.SecurityArtifactRows.AsNoTracking().SingleOrDefaultAsync(x=>x.VersionId==version.Id,ct);
            string[] approvedHosts=[];
            if(scan.Engine=="ZAP"){
                var host=TargetHost(scan.TargetUrl);
                if(!await IsHostApprovedAsync(system.ProjectId,host,ct)){
                    await db.SecurityScanRows.Where(x=>x.Id==id&&x.LeaseToken==token&&x.Status=="Running").ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Status,"Failed").SetProperty(x=>x.Error,"โดเมนถูกถอนหรือยังไม่ได้รับอนุมัติก่อนเริ่มงาน กรุณาตรวจสิทธิ์โดเมนแล้วสั่งรอบใหม่").SetProperty(x=>x.FinishedAt,DateTime.UtcNow),ct);
                    continue;
                }
                approvedHosts=[host];
            }
            SecurityLoginCredentials? login=null;
            if(scan.Engine=="ZAP"&&scan.RequiresLogin&&SecurityLoginStore.IsManaged(scan.AuthProfile)){
                try{
                    if(loginStore==null)throw new InvalidOperationException("Login store is not configured");
                    login=await loginStore.ReadAsync(system.Id,scan.AuthProfile!,scan.TargetUrl,ct);
                }catch(InvalidOperationException){
                    await db.SecurityScanRows.Where(x=>x.Id==id&&x.LeaseToken==token&&x.Status=="Running").ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Status,"Failed").SetProperty(x=>x.Error,"อ่านการตั้งค่า Login ไม่ได้ กรุณาบันทึก Login ใหม่และตรวจสอบ Data Protection keys").SetProperty(x=>x.FinishedAt,DateTime.UtcNow),ct);
                    continue;
                }
            }
            return new(id,token,system.Kind,scan.Engine,scan.Mode,version.VersionName,version.BuildNumber,version.Environment,scan.TargetUrl,scan.RequiresLogin,scan.AuthProfile,artifact?.OriginalName,artifact?.Sha256,approvedHosts,login);
        }
        return null;
    }
    public async Task<bool> HeartbeatAsync(long id,string lease,CancellationToken ct,ScanProgressUpdate? progress=null)
    {
        if(progress!=null&&!SecurityProgress.IsValid(progress))throw new InvalidOperationException("Invalid scan progress");
        // Old workers keep the existing lease-only behaviour and do not require a progress row.
        if(progress==null)return await RenewLease(id,lease,ct)>0;
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        if(await RenewLease(id,lease,ct)==0){await tx.RollbackAsync(ct);return false;}
        var scan=await db.SecurityScanRows.AsNoTracking().SingleAsync(x=>x.Id==id,ct);
        var plan=SecurityProgress.Stages(scan.Engine,scan.Mode,scan.RequiresLogin);
        var nextIndex=Array.FindIndex(plan,s=>s.Stage==progress.Stage);
        if(nextIndex<0)throw new InvalidOperationException("Progress stage does not match the scan engine");
        var row=await db.SecurityScanProgressRows.SingleOrDefaultAsync(x=>x.ScanId==id,ct);
        if(row==null){row=new(){ScanId=id};db.SecurityScanProgressRows.Add(row);}
        var currentIndex=Array.FindIndex(plan,s=>s.Stage==row.Stage);
        if(nextIndex>=currentIndex){
            row.Stage=progress.Stage;row.Percent=progress.Percent;row.BytesDone=progress.BytesDone;row.BytesTotal=progress.BytesTotal;
        }
        row.UpdatedAt=DateTime.UtcNow;
        await db.SaveChangesAsync(ct);await tx.CommitAsync(ct);return true;
    }
    private Task<int> RenewLease(long id,string lease,CancellationToken ct)=>db.SecurityScanRows.Where(x=>x.Id==id&&x.Status=="Running"&&x.LeaseToken==lease&&x.LeaseUntil>DateTime.UtcNow).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.LeaseUntil,DateTime.UtcNow.AddMinutes(3)),ct);
    public async Task<bool> HasLeaseAsync(long id,string lease,CancellationToken ct)=>await db.SecurityScanRows.AnyAsync(x=>x.Id==id&&x.Status=="Running"&&x.LeaseToken==lease&&x.LeaseUntil>DateTime.UtcNow,ct);
    public async Task CompleteAsync(long id,string lease,string json,ScanCompletion completion,CancellationToken ct)
    {
        var scan=await db.SecurityScanRows.SingleAsync(x=>x.Id==id,ct);
        await db.Entry(scan).ReloadAsync(ct);
        if(scan.Status=="Completed"&&scan.LeaseToken==lease)return; // Idempotent retry after a lost response.
        if(!await HasLeaseAsync(id,lease,ct))throw new InvalidOperationException("งานหมดสิทธิ์การส่งผลหรือถูกยกเลิก");
        var observations=SecurityReportParser.Parse(scan.Engine,json);var version=await db.SecurityVersionRows.SingleAsync(x=>x.Id==scan.VersionId,ct);
        var file=await storage.WriteAsync(new MemoryStream(Encoding.UTF8.GetBytes(json)),".json",50*1024*1024,ct);
        try{
            await using var transaction=await db.Database.BeginTransactionAsync(ct);
            var claimed=await db.SecurityScanRows.Where(x=>x.Id==id&&x.Status=="Running"&&x.LeaseToken==lease&&x.LeaseUntil>DateTime.UtcNow).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Status,"Processing"),ct);
            if(claimed!=1)throw new InvalidOperationException("งานถูกยกเลิกหรือมีผู้ส่งผลแล้ว");
            // Serialize case identity updates for scans of the same registered system.
            await db.SecuritySystemRows.Where(x=>x.Id==version.SystemId)
                .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Name,x=>x.Name),ct);
            var system=await db.SecuritySystemRows.AsNoTracking().SingleAsync(x=>x.Id==version.SystemId,ct);
            var section=scan.Engine=="ZAP"
                ? await db.SecurityWebsiteScanParts.Where(x=>x.ScanId==id).Select(x=>x.Section).SingleOrDefaultAsync(ct)
                    ?? SecurityValues.LegacySection(system.Kind)
                : "";
            var known=await db.SecurityFindingRows.Where(x=>x.SystemId==version.SystemId).ToDictionaryAsync(x=>x.Fingerprint,ct);
            var legacyScope=(scan.Workflow=="Development"?"Development:":"")+scan.Engine+":"+version.Environment;
            var cases=new List<(SecurityFinding Finding, ScanObservation[] Observations)>();
            foreach(var group in observations.GroupBy(SecurityFindingGrouping.Key)){
                var members=group.ToArray();
                var first=members[0];
                var fingerprint=SecurityFindingGrouping.Fingerprint(scan.Workflow,scan.Engine,version.Environment,section,first);
                if(!known.TryGetValue(fingerprint,out var finding)){
                    var legacyCandidates=members.Select(x=>SecurityReportParser.Fingerprint(legacyScope,x))
                        .Distinct().Where(known.ContainsKey).Select(key=>known[key]).OrderBy(x=>x.Id).ToArray();
                    if(legacyCandidates.Length>0){
                        var candidateIds=legacyCandidates.Select(x=>x.Id).ToArray();
                        var allowsLegacySection=section==SecurityValues.LegacySection(system.Kind)||section=="";
                        var sameSectionIds=await (from observation in db.SecurityScanFindingRows
                            join part in db.SecurityWebsiteScanParts on observation.ScanId equals part.ScanId into parts
                            from part in parts.DefaultIfEmpty()
                            where candidateIds.Contains(observation.FindingId)
                                && (part==null || scan.Engine=="MobSF" ? allowsLegacySection : part.Section==section)
                            select observation.FindingId).Distinct().ToListAsync(ct);
                        finding=legacyCandidates.Where(x=>sameSectionIds.Contains(x.Id))
                            .OrderBy(x=>x.ReviewStatus switch { "AcceptedRisk"=>0, "VerifiedFixed"=>1, _=>2 })
                            .ThenBy(x=>x.Id).FirstOrDefault();
                    }
                    if(finding==null){
                        finding=new SecurityFinding{SystemId=version.SystemId,Fingerprint=fingerprint,Title=first.Title};
                        db.SecurityFindingRows.Add(finding);
                    }else{
                        known.Remove(finding.Fingerprint);
                        finding.Fingerprint=fingerprint;
                    }
                    known.Add(fingerprint,finding);
                }
                finding.LastSeenAt=DateTime.UtcNow;
                cases.Add((finding,members));
            }
            await db.SaveChangesAsync(ct);
            foreach(var (finding,members) in cases){
                var first=members[0];
                var locations=members.Select(x=>x.Location).Where(x=>!string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal);
                var evidence=members.Length==1 ? first.Evidence : string.Join("\n\n",members
                    .Where(x=>!string.IsNullOrWhiteSpace(x.Evidence)).Select(x=>$"{x.Location}\n{x.Evidence}"));
                db.SecurityScanFindingRows.Add(new(){
                    ScanId=id,FindingId=finding.Id,Title=first.Title,RuleId=first.RuleId,Severity=first.Severity,
                    Location=string.Join("\n",locations),Description=first.Description,Evidence=evidence,
                    Remediation=first.Remediation,References=first.References,Cwe=first.Cwe
                });
            }
            db.SecurityReportRows.Add(new(){ScanId=id,StorageKey=file.Key,Sha256=file.Hash,Size=file.Size});
            scan.Status="Completed";scan.EngineVersion=SecurityValues.Cut(completion.EngineVersion,200);scan.Coverage=SecurityValues.Cut(completion.Coverage,2000);scan.FinishedAt=DateTime.UtcNow;
            // ExecuteUpdate bypasses tracking; explicitly persist the completed state.
            db.Entry(scan).Property(x=>x.Status).IsModified=true;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }catch{storage.Delete(file.Key);throw;}

        if (scan.Workflow != "Formal") return;
        try
        {
            var defaults=await db.SecurityIssueDefaults.AsNoTracking().SingleOrDefaultAsync(x=>x.SystemId==version.SystemId,ct);
            if(defaults!=null){
                await using var issueTransaction = await BeginReadCommittedTransactionAsync(ct);
                var candidates=await db.SecurityScanFindingRows.AsNoTracking()
                    .Where(x=>x.ScanId==id&&(x.Severity=="Critical"||x.Severity=="High"||x.Severity=="Medium"||x.Severity=="Low"))
                    .Select(SecurityFindingGrouping.Summary).ToListAsync(ct);
                foreach(var finding in SecurityFindingGrouping.InIssueCreationOrder(candidates))
                    await CreateIssueAsync(finding.Id,defaults.AssignedEmpId,defaults.StartDate,defaults.EndDate,defaults.CreatedBy,defaults.CreatorEmpId,ct);
                await issueTransaction.CommitAsync(ct);
            }
        }
        catch (Exception error)
        {
            db.ChangeTracker.Clear();
            logger?.LogError(error, "Automatic Issue creation failed for scan {ScanId}", id);
            await db.SecurityScanRows.Where(x => x.Id == id && x.Status == "Completed")
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.Error,
                    "บันทึกผลสแกนแล้ว แต่สร้าง Issue อัตโนมัติไม่สำเร็จ สามารถสร้าง Issue จากหน้าผลสแกนได้"), CancellationToken.None);
        }
    }
    public async Task<IReadOnlyList<string>> DeleteVersionAsync(long versionId,CancellationToken ct)
    {
        await using var tx=await db.Database.BeginTransactionAsync(ct);
        var version=await db.SecurityVersionRows.AsNoTracking().SingleAsync(x=>x.Id==versionId,ct);
        await db.SecuritySystemRows.Where(x=>x.Id==version.SystemId).ExecuteUpdateAsync(x=>x.SetProperty(v=>v.CreatedBy,v=>v.CreatedBy),ct);
        await db.SecurityVersionRows.Where(x=>x.Id==versionId).ExecuteUpdateAsync(x=>x.SetProperty(v=>v.CreatedBy,v=>v.CreatedBy),ct);
        var ids=await db.SecurityScanRows.Where(x=>x.VersionId==versionId).Select(x=>x.Id).ToListAsync(ct);
        await db.SecurityScanRows.Where(x=>ids.Contains(x.Id)).ExecuteUpdateAsync(x=>x.SetProperty(v=>v.Status,v=>v.Status),ct);
        if(await db.SecurityScanRows.AnyAsync(x=>ids.Contains(x.Id)&&x.Status!="Completed"&&x.Status!="Failed"&&x.Status!="Cancelled",ct))
            throw new InvalidOperationException("เวอร์ชันมีงานในคิวหรือกำลังสแกน กรุณายกเลิกหรือรอให้เสร็จก่อนลบ");
        var files=await db.SecurityArtifactRows.Where(x=>x.VersionId==versionId).Select(x=>x.StorageKey).ToListAsync(ct);
        files.AddRange(await db.SecurityReportRows.Where(x=>ids.Contains(x.ScanId)).Select(x=>x.StorageKey).ToListAsync(ct));
        await db.SecurityWebsiteScanParts.Where(x=>ids.Contains(x.ScanId)).ExecuteDeleteAsync(ct);
        await db.SecurityScanProgressRows.Where(x=>ids.Contains(x.ScanId)).ExecuteDeleteAsync(ct);
        await db.SecurityScanFindingRows.Where(x=>ids.Contains(x.ScanId)).ExecuteDeleteAsync(ct);
        await db.SecurityReportRows.Where(x=>ids.Contains(x.ScanId)).ExecuteDeleteAsync(ct);
        await db.SecurityScanRows.Where(x=>ids.Contains(x.Id)).ExecuteDeleteAsync(ct);
        await db.SecurityArtifactRows.Where(x=>x.VersionId==versionId).ExecuteDeleteAsync(ct);
        await db.SecurityVersionRows.Where(x=>x.Id==versionId).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return files;
    }

    private const int IssueDetailByteLimit = 60000;

    public static string IssueDetailsForStorage(string details,long scanId)
    {
        // Existing ProjectIssues.IssueDetail is MySQL TEXT: reserve room below its 65,535-byte limit.
        if(Encoding.UTF8.GetByteCount(details)<=IssueDetailByteLimit)return details;
        var suffix=$"\n\n[รายละเอียดใน Issue เป็นข้อความย่อ เนื่องจากผลสแกนมีขนาดใหญ่ ดูรายละเอียด หลักฐาน และรายงานฉบับเต็มที่ /SecurityScans/Scan/{scanId}]";
        var budget=IssueDetailByteLimit-Encoding.UTF8.GetByteCount(suffix);var length=0;var used=0;
        foreach(var rune in details.EnumerateRunes()){
            if(used+rune.Utf8SequenceLength>budget)break;
            used+=rune.Utf8SequenceLength;length+=rune.Utf16SequenceLength;
        }
        return details[..length]+suffix;
    }
    public async Task<int> CreateIssueAsync(long observationId,int employeeId,DateTime start,DateTime end,int userId,int? creatorEmpId,CancellationToken ct)
    {
        if(end.Date<start.Date)throw new InvalidOperationException("กำหนดส่งต้องไม่ก่อนวันเริ่ม");
        if(!await db.Employees.AnyAsync(e=>e.EmpId==employeeId&&e.Status=="ACTIVE",ct))throw new InvalidOperationException("เลือกผู้รับผิดชอบที่ยังใช้งาน");
        var observation=await db.SecurityScanFindingRows.AsNoTracking().SingleAsync(x=>x.Id==observationId,ct);
        var scan=await db.SecurityScanRows.AsNoTracking().SingleAsync(x=>x.Id==observation.ScanId,ct);
        if(scan.Workflow=="Development")throw new InvalidOperationException("รอบสแกนระหว่างพัฒนาไม่สร้าง Issue");
        var key=SecurityFindingGrouping.Key(observation);
        var candidates=await db.SecurityScanFindingRows.AsNoTracking()
            .Where(x=>x.ScanId==scan.Id&&x.RuleId==observation.RuleId)
            .Select(SecurityFindingGrouping.Summary).ToListAsync(ct);
        var members=candidates.Where(x=>SecurityFindingGrouping.Key(x)==key).OrderBy(x=>x.Id).ToArray();
        var findingIds=members.Select(x=>x.FindingId).Distinct().OrderBy(x=>x).ToArray();
        var locations=members.SelectMany(x=>SecurityFindingGrouping.Locations(x.Location)).Where(x=>!string.IsNullOrWhiteSpace(x))
            .Distinct(StringComparer.Ordinal).ToArray();
        await using var tx=db.Database.CurrentTransaction==null?await BeginReadCommittedTransactionAsync(ct):null;
        // Lock in ID order so overlapping groups cannot create competing Issues for the same findings.
        foreach(var findingId in findingIds)
            await db.SecurityFindingRows.Where(x=>x.Id==findingId).ExecuteUpdateAsync(
                s=>s.SetProperty(x=>x.LastSeenAt,x=>x.LastSeenAt),ct);

        var findings=await db.SecurityFindingRows.Where(x=>findingIds.Contains(x.Id)).ToListAsync(ct);
        var version=await db.SecurityVersionRows.SingleAsync(x=>x.Id==scan.VersionId,ct);
        var system=await db.SecuritySystemRows.SingleAsync(x=>x.Id==version.SystemId,ct);
        var links=await (from link in db.SecurityFindingIssueLinkRows
                         join linkedIssue in db.ProjectIssues on link.IssueId equals linkedIssue.IssueId
                         where findingIds.Contains(link.FindingId)
                         orderby link.Id descending
                         select new { Link=link, Issue=linkedIssue }).ToListAsync(ct);
        var orphanedLinks=await db.SecurityFindingIssueLinkRows
            .Where(link=>findingIds.Contains(link.FindingId)&&
                !db.ProjectIssues.Any(issue=>issue.IssueId==link.IssueId)).ToListAsync(ct);
        db.SecurityFindingIssueLinkRows.RemoveRange(orphanedLinks);
        var latest=links.DistinctBy(x=>x.Link.FindingId).ToArray();
        if(latest.Any(x=>x.Issue.ProjectId!=system.ProjectId))
            throw new InvalidOperationException("Issue ที่เชื่อมอยู่ไม่ตรงกับโครงการ กรุณาตรวจสอบการเชื่อม Issue");

        var reusable=latest.Where(x=>x.Issue.IssueStatus!="PASS"||scan.CreatedAt<=x.Link.CreatedAt).ToArray();
        var linkedIds=reusable.Select(x=>x.Link.FindingId).ToHashSet();
        var pending=findings.Where(x=>!linkedIds.Contains(x.Id)).ToArray();
        var existing=reusable.OrderBy(x=>x.Issue.IssueStatus switch { "PASS"=>2, "REJECT"=>1, _=>0 })
            .ThenBy(x=>x.Issue.IssueId).FirstOrDefault();
        if(existing!=null){
            var issueDetail=existing.Issue.IssueDetail??"";
            var knownLocations=issueDetail.Split('\n')
                .Select(line=>line.StartsWith("ตำแหน่ง: ",StringComparison.Ordinal)?line["ตำแหน่ง: ".Length..]:line)
                .ToHashSet(StringComparer.Ordinal);
            var missing=locations.Where(location=>!knownLocations.Contains(location)).ToArray();
            if(missing.Length>0){
                var updatedDetail=issueDetail+"\n\nตำแหน่งที่พบเพิ่มเติม:\n"+string.Join("\n",missing);
                if(Encoding.UTF8.GetByteCount(updatedDetail)<=IssueDetailByteLimit)
                    existing.Issue.IssueDetail=updatedDetail;
            }
            foreach(var finding in pending){
                db.SecurityFindingIssueLinkRows.Add(new(){FindingId=finding.Id,IssueId=existing.Issue.IssueId,CreatedBy=userId});
                finding.AssignedEmpId=existing.Issue.AssignTo;
                finding.DueDate=existing.Issue.EndDate;
                finding.ReviewStatus=SecurityIssueWorkflow.CurrentReviewStatus(existing.Issue);
            }
            await db.SaveChangesAsync(ct);
            if(tx!=null)await tx.CommitAsync(ct);
            return existing.Issue.IssueId;
        }

        var previousIssueIds=latest.Select(x=>x.Issue.IssueId).Distinct().OrderBy(x=>x).ToArray();
        var locationDetails=string.Join("\n",locations);
        var details=$"Security scan #{scan.Id} / {scan.Engine}\nระบบ: {system.Name} / {version.Environment}\nVersion: {version.VersionName} Build: {version.BuildNumber}\nความเสี่ยง: {observation.Severity} / CWE: {observation.Cwe}\nตำแหน่งที่พบ:\n{locationDetails}\n\nรายละเอียด:\n{observation.Description}\n\nหลักฐาน:\n{observation.Evidence}\n\nแนวทางแก้ไขจากเครื่องมือ:\n{observation.Remediation}\n\nอ้างอิง:\n{observation.References}\n\nผลสแกน: /SecurityScans/Scan/{scan.Id}";
        if(previousIssueIds.Length>0)
            details="พบปัญหาซ้ำหลังทดสอบผ่านแล้ว\n"+string.Join("\n",previousIssueIds.Select(id=>$"Issue #{id}: /ProjectIssues/DevDetails/{id}"))+"\n\n"+details;
        var fullIssueName = $"[Security / {observation.Severity}] {observation.Title}";
        var limit = await GetIssueNameLimitAsync(ct);
        var titleLength = fullIssueName.EnumerateRunes().Take(limit).Sum(rune => rune.Utf16SequenceLength);
        var issueName = fullIssueName[..titleLength];
        if (issueName.Length < fullIssueName.Length)
            details = $"หัวข้อเต็ม: {fullIssueName}\n\n{details}";
        var issue=new ProjectIssue{ProjectId=system.ProjectId,IssueName=issueName,IssueDetail=IssueDetailsForStorage(details,scan.Id),AssignTo=employeeId,CreatedBy=creatorEmpId,StartDate=start.Date,EndDate=end.Date,IssueStatus="OPEN",DevStatus="WIP",IssuePriority=observation.Severity is "Critical" or "High"?"HIGH":"NORMAL"};
        db.ProjectIssues.Add(issue);await db.SaveChangesAsync(ct);
        db.ProjectIssueStatusHistories.Add(new(){IssueId=issue.IssueId,NewStatus="OPEN",ChangedByEmpId=creatorEmpId??employeeId,ChangedAt=issue.CreatedAt});
        foreach(var finding in pending){
            db.SecurityFindingIssueLinkRows.Add(new(){FindingId=finding.Id,IssueId=issue.IssueId,CreatedBy=userId});
            finding.AssignedEmpId=employeeId;
            finding.DueDate=end.Date;
            finding.ReviewStatus="InProgress";
            db.SecurityFindingHistoryRows.Add(new(){FindingId=finding.Id,Status="InProgress",
                Note=previousIssueIds.Length>0?$"พบซ้ำจากผลสแกน #{scan.Id}: สร้าง Issue #{issue.IssueId}":"สร้าง Issue #"+issue.IssueId,CreatedBy=userId});
        }
        await db.SaveChangesAsync(ct);if(tx!=null)await tx.CommitAsync(ct);return issue.IssueId;
    }
}
