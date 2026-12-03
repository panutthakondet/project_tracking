using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ProjectTracking.Models
{
    [Table("phase_assign")]
    public class PhaseAssign
    {
        [Key]
        [Column("assign_id")]
        public int AssignId { get; set; }

        [Required]
        [Column("phase_id")]
        public int PhaseId { get; set; }

        // สำเนาเลขส่วนงานจาก project_phase.phase_order ใช้ช่วยจัดเรียงรายการมอบหมาย
        [Column("phase_order")]
        public int? PhaseOrder { get; set; }

        // ✅ เตรียมไว้ทำสลับแถว (drag & drop) แบบถาวร
        [Column("phase_sort")]
        public int? PhaseSort { get; set; }

        [Required]
        [Column("emp_id")]
        public int EmpId { get; set; }

        [Column("role", TypeName = "longtext")]
        public string? Role { get; set; }

        [Column("work_detail", TypeName = "longtext")]
        public string? WorkDetail { get; set; }

        public static IReadOnlyDictionary<string, string> WorkTypes { get; } = new Dictionary<string, string>
        {
            ["Design"] = "งานออกแบบระบบ",
            ["Development"] = "งานพัฒนาระบบ",
            ["Testing"] = "งานทดสอบระบบ",
            ["ProductionInstall"] = "ติดตั้งบนระบบจริง",
            ["HardwareInstall"] = "การติดตั้งอุปกรณ์ฮาร์ดแวร์"
        };

        [Column("work_type", TypeName = "varchar(20)")]
        [MaxLength(20)]
        public string? WorkType { get; set; }

        [NotMapped]
        public string? WorkTypeLabel => WorkType != null && WorkTypes.TryGetValue(WorkType, out var label) ? label : null;

        [Column("plan_start")]
        public DateTime? PlanStart { get; set; }

        [Column("plan_end")]
        public DateTime? PlanEnd { get; set; }

        [Column("actual_start")]
        public DateTime? ActualStart { get; set; }

        [Column("actual_end")]
        public DateTime? ActualEnd { get; set; }

        [Column("created_at")]
        public DateTime? CreatedAt { get; set; }

        [Column("entry_id")]
        public int? EntryId { get; set; }

        [Column("work_status")]
        public string? WorkStatus { get; set; } = "กำลังดำเนินการ";

        [Column("status_id")]
        public int? StatusId { get; set; }

        [ForeignKey(nameof(StatusId))]
        public PhaseAssignStatusDefinition? StatusDefinition { get; set; }

        [NotMapped]
        public string StatusDescription => StatusDefinition?.StatusDesc ?? WorkStatus ?? "-";


        // remark ใน MySQL เป็น varchar(1000)
        [MaxLength(1000)]
        [Column("remark")]
        public string? Remark { get; set; }

        // =========================
        // Navigation
        // =========================

        [ForeignKey(nameof(PhaseId))]
        public ProjectPhase? Phase { get; set; }

        [ForeignKey(nameof(EmpId))]
        public Employee? Employee { get; set; }

        // 🔗 Logs history (PASS / REWORK)
        public ICollection<PhaseAssignLog>? Logs { get; set; }
    }
}
