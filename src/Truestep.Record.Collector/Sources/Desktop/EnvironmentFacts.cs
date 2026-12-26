using System.Text.Json.Nodes;

namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>
/// W6 <c>env</c> of <c>recording_state</c> Started (schema <c>RecordingEnv</c>): where the recording was made. Only the OS
/// version string, the primary screen's DPI, the screens' sizes (rounded to multiples of 8) and the UI language: no
/// user, machine, domain or path names. Pure builder; the values come from <c>Os.EnvironmentProbe</c> on Windows.
/// </summary>
public static class EnvironmentFacts
{
    public const int MaxScreens = 8;

    public static JsonObject Json(string os, int? dpi, IEnumerable<(int width, int height)> screens, string? uiLanguage)
    {
        var o = new JsonObject { ["os"] = os.Length > 100 ? os[..100] : os };
        if (dpi is > 0) o["dpi"] = dpi.Value;
        o["screens"] = new JsonArray(screens.Take(MaxScreens)
            .Select(s => (JsonNode)new JsonObject { ["width"] = Round8(s.width), ["height"] = Round8(s.height) }).ToArray());
        if (!string.IsNullOrEmpty(uiLanguage)) o["uiLanguage"] = uiLanguage;
        return o;
    }

    public static int Round8(int v) => v <= 0 ? 0 : (int)Math.Round(v / 8.0, MidpointRounding.AwayFromZero) * 8;
}
