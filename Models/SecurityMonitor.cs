using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ProjectTracking.Models;

[Table("security_monitor_coops")]
public sealed class SecurityMonitorCoop
{
    public int Id { get; set; }
    [Required, MaxLength(200)] public string Name { get; set; } = "";
    public List<SecurityMonitorSite> Sites { get; set; } = [];
}

[Table("security_monitor_sites")]
public sealed class SecurityMonitorSite
{
    public const string WebInfoKind = nameof(SecurityMonitorForm.WebInfo);

    public int Id { get; set; }
    public int SecurityMonitorCoopId { get; set; }
    [MaxLength(20)] public string Kind { get; set; } = "";
    [MaxLength(1000), ConcurrencyCheck] public string? Url { get; set; }
    [MaxLength(1000)] public string? Host { get; set; }
    public bool MonitoringEnabled { get; set; } = true;
    [MaxLength(20)] public string Status { get; set; } = "Unknown";
    [MaxLength(160)] public string? Detail { get; set; }
    [ConcurrencyCheck] public DateTime? CheckedAtUtc { get; set; }
    public int? LastHttpErrorCode { get; set; }
    public DateTime? LastHttpErrorAtUtc { get; set; }
    public int? ResponseMilliseconds { get; set; }
    public int ConsecutiveFailures { get; set; }
    public DateTime? DownSinceUtc { get; set; }
    public bool RecoveryAlertPending { get; set; }
}

[Table("security_monitor_outages")]
public sealed class SecurityMonitorOutage
{
    public int Id { get; set; }
    public int SiteId { get; set; }
    [MaxLength(1000)] public string Url { get; set; } = "";
    public DateTime StartedAtUtc { get; set; }
    public DateTime? EndedAtUtc { get; set; }
    public int? ResponseMilliseconds { get; set; }
    public int? HttpStatusCode { get; set; }
    public int? FailedCheckMilliseconds { get; set; }
    [MaxLength(160)] public string? FailureDetail { get; set; }
}

public sealed class SecurityMonitorForm
{
    public bool MonitoringEnabled { get; set; } = true;
    [Required, StringLength(200)] public string Name { get; set; } = "";
    [StringLength(1000)] public string? WebInfo { get; set; }
    [StringLength(1000)] public string? Host { get; set; }
}
