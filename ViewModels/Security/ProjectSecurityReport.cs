using ProjectTracking.Services.Security;

namespace ProjectTracking.ViewModels.Security;

public sealed record ProjectSecurityReport(int ProjectId, string ProjectName, IReadOnlyList<ProjectSecurityReportGroup> Groups)
{
    public Dictionary<long, int> RoundNumbers { get; init; } = [];
}

public sealed record ProjectSecurityReportGroup(string Category, SecurityScanRun? Run, IReadOnlyList<ProjectSecurityReportFinding> Findings, long? PreviousScanId, int NotSeenAgain);

public sealed record ProjectSecurityReportFinding(string Title, string Severity, string Section, string Status,
    bool? IsNew, string Location, string? Cwe, string Description)
{
    public string? IssueCode { get; init; }
    public string? Evidence { get; init; }
    public string? Remediation { get; init; }
    public string? References { get; init; }
}
