using ProjectTracking.Models;
using ProjectTracking.ViewModels.Security;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace ProjectTracking.Services.Security;

public static class SecurityScanPdf
{
    private static readonly (string Level, string Color)[] SeverityColors =
    [
        ("Critical", "#a81939"), ("High", "#c34223"), ("Medium", "#916000"),
        ("Low", "#2367a0"), ("Info", "#58647a")
    ];

    public static byte[] Create(ProjectSecurityReport report, SecuritySystem system, SecurityVersion version, string fontDirectory)
    {
        var fontFamily = RegisterFonts(fontDirectory);
        var findings = report.Groups.SelectMany(group => group.Findings).ToList();
        var statuses = findings.ToLookup(item => item.Status);
        var awaitingAction = findings.Count(item => item.Severity is "Critical" or "High" &&
            item.Status is "Open" or "InProgress" or "FixedPendingVerification");

        return Document.Create(document => document.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.MarginLeft(18, Unit.Millimetre);
            page.MarginRight(16, Unit.Millimetre);
            page.MarginTop(14, Unit.Millimetre);
            page.MarginBottom(12, Unit.Millimetre);
            page.DefaultTextStyle(style => style.FontFamily(fontFamily).FontSize(14).FontColor("#111111"));
            page.Content().Column(column =>
            {
                column.Item().AlignCenter().Text("ผลการทดสอบความปลอดภัย").FontSize(18).Bold();
                column.Item().AlignCenter().Text(report.ProjectName);
                column.Item().AlignCenter().Text($"{system.Name} · {version.VersionName} / {version.Environment}");

                Heading(column, "สรุปผลรอบสแกน");
                Metrics(column, [("ประเด็นที่พบจากส่วนที่สแกนเสร็จ", findings.Count),
                    ("Critical / High ที่ต้องแก้ไขหรือตรวจยืนยัน", awaitingAction)]);
                column.Item().PaddingTop(5).Row(row =>
                {
                    row.Spacing(12);
                    row.RelativeItem().Column(risks =>
                    {
                        Heading(risks, "ระดับความเสี่ยง");
                        Chart(risks, SeverityColors.Select(level =>
                            (level.Level, level.Color, findings.Count(item => item.Severity == level.Level))).ToArray());
                    });
                    row.RelativeItem().Column(review =>
                    {
                        Heading(review, "สถานะการจัดการ");
                        foreach (var status in SecurityValues.ReviewStatuses.Union(statuses.Select(group => group.Key)))
                        {
                            review.Item().Row(statusRow =>
                            {
                                statusRow.RelativeItem().Text(SecurityValues.StatusLabel(status));
                                statusRow.ConstantItem(22).AlignRight().Text(statuses[status].Count().ToString());
                            });
                        }
                    });
                });

                var compared = report.Groups.Where(group => group.PreviousScanId.HasValue).ToList();
                if (compared.Count > 0)
                {
                    Heading(column, "เทียบกับรอบสแกนก่อนหน้า");
                    Metrics(column, [("พบใหม่", compared.Sum(group => group.Findings.Count(item => item.IsNew == true))),
                        ("ยังพบอยู่", compared.Sum(group => group.Findings.Count(item => item.IsNew == false))),
                        ("ไม่พบซ้ำ", compared.Sum(group => group.NotSeenAgain))]);
                }

                foreach (var group in report.Groups.Where(group => group.Run != null && group.Findings.Count > 0))
                {
                    var run = group.Run!;
                    if (group.Category == "Website")
                    {
                        foreach (var (section, title) in new[]
                        {
                            ("WebAdmin", "Website Admin"), ("WebInfo", "Website Information"), ("WebMember", "Website Member")
                        })
                        {
                            var items = group.Findings.Where(item => item.Section == SecurityValues.SectionLabel(section)
                                || (section == "WebInfo" && string.IsNullOrWhiteSpace(item.Section))).ToList();
                            if (items.Count == 0) continue;

                            var scan = run.Scans.FirstOrDefault(scan => run.Section(scan.Id) == section) ?? run.Scan;
                            Heading(column, $"{title} · {items.Count} รายการ");
                            ScanMetadata(column, report.RoundNumbers, scan, group.PreviousScanId, items);
                            Heading(column, $"รายการจากรอบล่าสุด · {items.Count} รายการ");
                            FindingTable(column, items, showSection: false, showComparison: true);
                        }
                        continue;
                    }

                    Heading(column, $"{group.Category} · {group.Findings.Count} รายการ");
                    ScanMetadata(column, report.RoundNumbers, run.Scan, group.PreviousScanId, group.Findings);
                    if (run.Scan.Status != "Completed")
                        column.Item().Text("ผลยังไม่ครบ สรุปได้เฉพาะส่วนที่สแกนเสร็จแล้ว");
                    foreach (var scan in run.Scans.Where(_ => run.Parts.Count > 0))
                        column.Item().Text($"{SecurityValues.SectionLabel(run.Section(scan.Id))} · {SecurityValues.StatusLabel(scan.Status)}");

                    foreach (var findingGroup in group.Findings.GroupBy(item => item.IsNew).OrderByDescending(items => items.Key == true))
                    {
                        var title = findingGroup.Key switch
                        {
                            true => "รายการที่พบใหม่",
                            false => "รายการที่ยังพบอยู่",
                            null => "รายการจากรอบล่าสุด"
                        };
                        var items = findingGroup.ToList();
                        Heading(column, $"{title} · {items.Count} รายการ");
                        FindingTable(column, items, showSection: true, showComparison: false);
                    }
                }
            });
            page.Footer().AlignRight().Text(line =>
            {
                line.CurrentPageNumber();
                line.Span(" / ");
                line.TotalPages();
            });
        })).GeneratePdf();
    }

    private static string RegisterFonts(string directory)
    {
        const string family = "TH Sarabun New";
        var regular = Path.Combine(directory, "THSarabunNew.ttf");
        if (!File.Exists(regular)) return "Lato";

        foreach (var path in new[] { regular, Path.Combine(directory, "THSarabunNew Bold.ttf") }.Where(File.Exists))
        {
            using var stream = File.OpenRead(path);
            QuestPDF.Drawing.FontManager.RegisterFontWithCustomName(family, stream);
        }
        return family;
    }

    private static void Heading(ColumnDescriptor column, string title) =>
        column.Item().PaddingTop(10).PaddingBottom(2).Text(title).Bold();

    private static void Metrics(ColumnDescriptor column, IReadOnlyList<(string Label, int Value)> values)
    {
        column.Item().PaddingBottom(4).Row(row =>
        {
            row.Spacing(6);
            foreach (var (label, value) in values)
            {
                row.RelativeItem().Border(1).BorderColor("#DBE4EC").Background("#F1F5F9").Padding(6).Column(metric =>
                {
                    metric.Item().Text(value.ToString()).FontSize(21).Bold();
                    metric.Item().Text(label);
                });
            }
        });
    }

    private static void ScanMetadata(ColumnDescriptor column, IReadOnlyDictionary<long, int> roundNumbers, SecurityScan scan, long? previousId,
        IReadOnlyList<ProjectSecurityReportFinding> items)
    {
        column.Item().Text($"รอบ {SecurityScanRun.RoundLabel(roundNumbers, scan.Id)} · {SecurityValues.StatusLabel(scan.Status)} · {scan.Engine} / {scan.Mode}");
        if (scan.FinishedAt.HasValue)
            column.Item().Text($"เวลาสิ้นสุด (เวลาไทย) {SecurityDisplayDate.Utc(scan.FinishedAt)}");
        Detail(column, "ขอบเขตการตรวจ", scan.Coverage);
        if (previousId is long previous)
            column.Item().Text($"เทียบกับรอบ {SecurityScanRun.RoundLabel(roundNumbers, previous)} · พบใหม่ {items.Count(item => item.IsNew == true)} · ยังพบอยู่ {items.Count(item => item.IsNew == false)}");
    }

    private static void FindingTable(ColumnDescriptor column, IReadOnlyList<ProjectSecurityReportFinding> items,
        bool showSection, bool showComparison)
    {
        column.Item().PaddingBottom(4).Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                columns.RelativeColumn(6);
                columns.RelativeColumn(10);
                columns.RelativeColumn(72);
                columns.RelativeColumn(12);
            });
            table.Header(header =>
            {
                foreach (var label in new[] { "ลำดับ", "ความเสี่ยง", "ประเด็นและรายละเอียด", "สถานะ" })
                    header.Cell().Background("#EDF1F6").Border(0.5f).BorderColor("#CBD5E1")
                        .PaddingVertical(3).PaddingHorizontal(2).AlignCenter().Text(label).FontSize(12).Bold();
            });
            var number = 0;
            foreach (var item in items)
            {
                table.Cell().Element(FindingCell).AlignCenter().Text((++number).ToString());
                table.Cell().Element(FindingCell).Text(item.Severity);
                table.Cell().Element(FindingCell).Column(detail =>
                {
                    var prefix = string.IsNullOrWhiteSpace(item.IssueCode) ? "" : $"{item.IssueCode} · ";
                    detail.Item().Text(prefix + item.Title).Bold();
                    if (showSection && !string.IsNullOrWhiteSpace(item.Section))
                        detail.Item().Text(item.Section);
                    if (showComparison && item.IsNew.HasValue)
                        detail.Item().Text(item.IsNew.Value ? "พบใหม่" : "ยังพบอยู่");

                    var locations = string.Join(" · ", item.Location.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                    Detail(detail, "ตำแหน่งที่พบ", locations);
                    Detail(detail, "CWE", item.Cwe);
                    Detail(detail, "รายละเอียด", item.Description);
                    Detail(detail, "หลักฐาน", item.Evidence);
                    Detail(detail, "แนวทางแก้ไข", item.Remediation);
                    Detail(detail, "อ้างอิง", item.References);
                });
                table.Cell().Element(FindingCell).Text(SecurityValues.StatusLabel(item.Status));
            }
        });
    }

    private static IContainer FindingCell(IContainer cell) =>
        cell.Border(0.5f).BorderColor("#CBD5E1").PaddingVertical(3).PaddingHorizontal(4);

    private static void Detail(ColumnDescriptor column, string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;

        column.Item().Text(line =>
        {
            line.Span(label + " ").Bold();
            line.Span(value.Trim());
        });
    }

    private static void Chart(ColumnDescriptor column, IReadOnlyList<(string Label, string Color, int Count)> values)
    {
        var scale = Math.Max(1, values.Max(value => value.Count));
        foreach (var value in values)
        {
            column.Item().Row(row =>
            {
                row.ConstantItem(66).Text(value.Label);
                row.RelativeItem().AlignMiddle().Height(8).Background("#E9ECEF").Row(bar =>
                {
                    if (value.Count > 0) bar.RelativeItem(value.Count).Background(value.Color);
                    if (value.Count < scale) bar.RelativeItem(scale - value.Count);
                });
                row.ConstantItem(38).AlignRight().Text(value.Count.ToString());
            });
        }
    }
}
