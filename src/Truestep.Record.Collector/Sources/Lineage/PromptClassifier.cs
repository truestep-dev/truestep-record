using System.Text;
using System.Text.Json;

namespace Truestep.Record.Collector.Sources.Lineage;

/// <summary>
/// The prompt classifier of the desktop AI-app observer: the same keyword rules as the browser extension
/// (shared/prompt-kinds.json, embedded at build time; both are tested with tests/shared/prompt-kind-vectors.json).
/// The text is classified where it was read and then dropped: only the kind leaves this class.
/// </summary>
public static class PromptClassifier
{
    private sealed record Rule(string Kind, string[] Ja, string[] En);

    private static readonly List<Rule> Ordered = Load();

    private static List<Rule> Load()
    {
        using var s = typeof(PromptClassifier).Assembly.GetManifestResourceStream("prompt-kinds.json")
            ?? throw new InvalidOperationException("prompt-kinds.json is not embedded");
        using var doc = JsonDocument.Parse(s);
        var root = doc.RootElement;
        var byKind = new Dictionary<string, Rule>();
        foreach (var k in root.GetProperty("kinds").EnumerateArray())
        {
            static string[] Terms(JsonElement e, string name) =>
                e.TryGetProperty(name, out var a) ? a.EnumerateArray().Select(x => Normalize(x.GetString() ?? "")).Where(x => x.Length > 0).ToArray() : [];
            var kind = k.GetProperty("kind").GetString()!;
            byKind[kind] = new Rule(kind, Terms(k, "ja"), Terms(k, "en"));
        }
        return root.GetProperty("order").EnumerateArray().Select(o => byKind.GetValueOrDefault(o.GetString()!)).OfType<Rule>().ToList();
    }

    /// <summary>NFKC (full-width letters and digits become ASCII) and lower case.</summary>
    public static string Normalize(string text) => text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();

    private static bool AtWordStart(string text, string term)
    {
        for (int i = text.IndexOf(term, StringComparison.Ordinal); i >= 0; i = text.IndexOf(term, i + 1, StringComparison.Ordinal))
            if (i == 0 || !char.IsAsciiLetterOrDigit(text[i - 1])) return true;
        return false;
    }

    /// <summary>The kind of a prompt: the first kind (in the shared order) with a matching term, else "other".</summary>
    public static string Classify(string? text)
    {
        var t = Normalize(text ?? "");
        if (t.Trim().Length == 0) return "other";
        foreach (var r in Ordered)
        {
            if (r.Ja.Any(term => t.Contains(term, StringComparison.Ordinal))) return r.Kind;
            if (r.En.Any(term => AtWordStart(t, term))) return r.Kind;
        }
        return "other";
    }
}
