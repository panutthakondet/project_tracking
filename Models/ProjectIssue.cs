using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ProjectTracking.Models
{
    public class ProjectIssue
    {
        // ===== PRIMARY KEY =====
        [Key]
        public int IssueId { get; set; }

        [Column("project_issue_number")]
        public int? ProjectIssueNumber { get; private set; }

        [NotMapped]
        public string IssueCode => ProjectIssueNumber is int number ? $"ISS{number:D3}" : $"Issue #{IssueId}";

        // ===== Project =====
        [Required]
        public int ProjectId { get; set; }
        public virtual Project? Project { get; set; }

        // ===== Issue Info =====
        [Required]
        [StringLength(500)]
        public string IssueName { get; set; } = "";

        // ===== BA Detail =====
        [Column(TypeName = "text")]
        public string? IssueDetail { get; set; }

        // ===== Developer Fix Detail =====
        [Column(TypeName = "text")]
        public string? DevDetail { get; set; }

        // ===== Assigned Employee FK =====
        [Required]
        [Column("assign_to")]
        public int AssignTo { get; set; }

        [ForeignKey(nameof(AssignTo))]
        public virtual Employee? Employee { get; set; }

        [Column("created_by")]
        public int? CreatedBy { get; set; }

        // ⭐ ใช้แสดงผลในหน้า View เท่านั้น (ไม่เก็บ DB)
        [NotMapped]
        public string EmpName => Employee?.EmpName ?? "";

        // ===== Status =====
        [Required]
        [StringLength(20)]
        [Column("IssueStatus", TypeName = "varchar(20)")]
        public string IssueStatus { get; set; } = "OPEN";

        // ===== Dev Status (Programmer) =====
        // Programmer UI uses WIP / FIXED.
        [Required]
        [StringLength(20)]
        [Column("DevStatus", TypeName = "varchar(20)")]
        public string DevStatus { get; set; } = "WIP";

        // ===== Priority =====
        [Required]
        [StringLength(10)]
        [Column("IssuePriority", TypeName = "varchar(10)")]
        public string IssuePriority { get; set; } = "NORMAL";

        // ===== Issue Period =====
        [Column("StartDate", TypeName = "date")]
        [DataType(DataType.Date)]
        public DateTime? StartDate { get; set; }

        [Column("EndDate", TypeName = "date")]
        [DataType(DataType.Date)]
        public DateTime? EndDate { get; set; }

        // MySQL datetime mapping
        [Column(TypeName = "datetime")]
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        // =====================================================
        // 🔁 REOPEN TRACKING  (สำคัญมากสำหรับ MySQL)
        // =====================================================

        // tinyint(1) เท่านั้น MySQL ถึง update
        [Column(TypeName = "tinyint(1)")]
        public bool IsReopen { get; set; } = false;

        [Column(TypeName = "int")]
        public int ReopenCount { get; set; } = 0;

        [Column("updated_at", TypeName = "datetime")]
        public DateTime? UpdatedAt { get; set; }

        // =====================================================
        // 📷 IMAGES (ก่อนแก้)
        // =====================================================
        [InverseProperty(nameof(ProjectIssueImage.Issue))]
        public virtual ICollection<ProjectIssueImage> Images { get; set; }
            = new List<ProjectIssueImage>();

        // =====================================================
        // 🛠 IMAGES (หลังแก้)
        // =====================================================
        [InverseProperty(nameof(ProjectIssueFixImage.Issue))]
        public virtual ICollection<ProjectIssueFixImage> FixImages { get; set; }
            = new List<ProjectIssueFixImage>();
    }
}
