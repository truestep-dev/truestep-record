using System.Text.Json;

namespace Wintrail.Collector.Sources.Lineage;

/// <summary>
/// Executables of tools that matter for lineage (shared/tool-catalog.json, embedded; the lineage builder reads the same
/// file): screen-capture tools (whose overlay arms the capture observation), OCR tools, desktop AI chat apps.
/// Also the shell processes that own the clipboard when an item is put back from the clipboard history (Win+V).
/// </summary>
public static class ToolCatalog
{
    public sealed record Tool(string Exe, string Role, string Name, bool AlsoOcr);

    private static readonly Dictionary<string, Tool> Exes = Load();

    private static Dictionary<string, Tool> Load()
    {
        using var s = typeof(ToolCatalog).Assembly.GetManifestResourceStream("tool-catalog.json")
            ?? throw new InvalidOperationException("tool-catalog.json is not embedded");
        using var doc = JsonDocument.Parse(s);
        var d = new Dictionary<string, Tool>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in doc.RootElement.GetProperty("exes").EnumerateObject())
        {
            var v = p.Value;
            d[p.Name] = new Tool(p.Name, v.GetProperty("role").GetString() ?? "", v.TryGetProperty("name", out var n) ? n.GetString() ?? p.Name : p.Name,
                v.TryGetProperty("alsoOcr", out var o) && o.ValueKind == JsonValueKind.True);
        }
        return d;
    }

    public static Tool? Of(string? exe) => exe != null && Exes.TryGetValue(Path.GetFileName(exe.Replace('\\', '/')), out var t) ? t : null;

    /// <summary>A tool whose overlay selects a region of the screen: capture tools, and OCR tools that are not
    /// "weak" (PowerToys Text Extractor; not OneNote).</summary>
    public static bool IsCaptureOverlay(string? exe) =>
        Of(exe) is { } t && (t.Role == "capture" || t.Exe.Equals("PowerToys.TextExtractor.exe", StringComparison.OrdinalIgnoreCase));

    public static bool IsAiChatApp(string? exe) => Of(exe)?.Role == "ai_chat";

    /// <summary>Owners of the clipboard when Windows puts an item back from the clipboard history (Win+V).</summary>
    public static readonly IReadOnlySet<string> HistoryOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "TextInputHost.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe",
    };

    public static bool IsHistoryOwner(string? exe) => exe != null && HistoryOwners.Contains(Path.GetFileName(exe.Replace('\\', '/')));
}
