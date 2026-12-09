using System.Text.Encodings.Web;
using System.Text.Json;

namespace ProjectTracking.Helpers;

public static class TestScenarioLogFormatter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static string? Format(string? log)
    {
        if (string.IsNullOrWhiteSpace(log))
            return log;

        try
        {
            using var document = JsonDocument.Parse(log);
            return document.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array
                ? JsonSerializer.Serialize(document.RootElement, JsonOptions)
                : log;
        }
        catch (JsonException)
        {
            return log;
        }
    }
}
