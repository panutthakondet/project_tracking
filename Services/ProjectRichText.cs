namespace ProjectTracking.Services;

public static class ProjectRichText
{
    public const string Prefix = "PT-RICH-1:";
    public static string PlainText(string? value) => value?.StartsWith(Prefix, StringComparison.Ordinal) == true
        ? EmployeeNoteRichText.PlainText(value[Prefix.Length..]) : value ?? "";
    public static string ToHtml(string? value, bool includeFontSize = true, bool preserveLineBreaks = true)
    {
        var whiteSpace = preserveLineBreaks ? "pre-wrap" : "normal";
        var rich = value?.StartsWith(Prefix, StringComparison.Ordinal) == true;
        var text = rich ? value![Prefix.Length..] : value ?? "";
        return $"<span style=\"white-space:{whiteSpace};overflow-wrap:anywhere\">"
            + EmployeeNoteRichText.ToHtml(text, rich, includeFontSize, preserveLineBreaks) + "</span>";
    }
}
