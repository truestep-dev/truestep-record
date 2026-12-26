using System.Text.Json;
using System.Text.Json.Nodes;

namespace Truestep.Record.Collector.Recording;

/// <summary>
/// The application lists the running recorder was started with (<c>recorder-policy.json</c> in the data directory,
/// written at every start; executable names only). A capture of the window in front for a context pack follows the
/// same lists as recording — the CLI and the tray read them here, so a <c>--value-deny</c> given to
/// <c>truestep-record record</c> also keeps values (and content names) of those applications out of captures.
/// </summary>
public sealed record RecorderPolicy(IReadOnlyList<string> AllowedApps, IReadOnlyList<string> ValueDenyApps)
{
    public const string FileName = "recorder-policy.json";

    /// <summary>Applications whose values are never read, even without any configuration.</summary>
    public static IReadOnlyList<string> AlwaysValueDenied { get; } = ["OUTLOOK.EXE"];

    public static string PathFor(string root) => Path.Combine(root, FileName);

    public void Save(string root)
    {
        Directory.CreateDirectory(root);
        var json = new JsonObject
        {
            ["allowedApps"] = new JsonArray(AllowedApps.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
            ["valueDenyApps"] = new JsonArray(ValueDenyApps.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
        }.ToJsonString();
        var tmp = PathFor(root) + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, PathFor(root), overwrite: true);
    }

    /// <summary>Deletes the file (the recorder stops; purge). Never throws.</summary>
    public static void Delete(string root)
    {
        try { if (File.Exists(PathFor(root))) File.Delete(PathFor(root)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The running recorder's lists, or null when no recorder is running (a file left by a stopped or crashed
    /// recorder is stale: captures then use the conservative defaults).</summary>
    public static RecorderPolicy? LoadIfRunning(string root) => RecorderLock.IsHeld(root) ? Load(root) : null;

    /// <summary>The lists of the last recorder start, or null (none yet, unreadable).</summary>
    public static RecorderPolicy? Load(string root)
    {
        try
        {
            var path = PathFor(root);
            if (!File.Exists(path)) return null;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) return null;
            static List<string> List(JsonNode? n) => n is JsonArray a ? a.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToList() : [];
            return new RecorderPolicy(List(o["allowedApps"]), List(o["valueDenyApps"]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { return null; }
    }

    /// <summary>The value deny list for captures: always Outlook, the running recorder's list, and any given in addition.</summary>
    public static HashSet<string> ValueDenyFor(string root, IEnumerable<string>? extra = null) =>
        new([.. AlwaysValueDenied, .. LoadIfRunning(root)?.ValueDenyApps ?? [], .. extra ?? []], StringComparer.OrdinalIgnoreCase);
}
