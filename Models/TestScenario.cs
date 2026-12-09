using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace ProjectTracking.Models
{
    [Table("project_test_scenarios")]
    public class TestScenario
    {
        [Key]
        public int scenario_id { get; set; }

        [Required]
        public int project_id { get; set; }

        public int? group_id { get; set; }

        [ForeignKey("group_id")]
        public TestTemplateGroup? Group { get; set; }

        [Required]
        public string scenario_code { get; set; } = string.Empty;

        [Required]
        public string title { get; set; } = string.Empty;

        public string? precondition { get; set; }

        [Required]
        public string steps { get; set; } = string.Empty;

        [Required]
        public string expected_result { get; set; } = string.Empty;

        public string? remark { get; set; }

        [Column(TypeName = "longtext")]
        [Microsoft.AspNetCore.Mvc.ModelBinding.BindNever]
        public string? log_response { get; set; }

        public string priority { get; set; } = "MEDIUM";

        [Column("scenario_type")]
        [StringLength(10)]
        public string scenario_type { get; set; } = "BA";

        public string status { get; set; } = "READY";

        public string? created_by { get; set; }

        public DateTime created_at { get; set; } = DateTime.Now;

        public DateTime? updated_at { get; set; }
        public int sort_order { get; set; } = 0;

        // 🔥 ใช้สำหรับ Report (ไม่ map ลง DB)
        [NotMapped]
        public string? GroupName { get; set; }

        [NotMapped]
        public string? ControlName { get; set; }
    }
}
