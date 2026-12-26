using System.Globalization;
using System.Text.Json.Nodes;

namespace Truestep.Record.Store;

/// <summary>
/// What the user changed in a context pack before copying it (docs/context.md, "Feedback"): which items were left
/// out, and how much and where the text was edited — never the edited text. Kept only in the local store, encrypted
/// like events (the goal the user typed is in it too), and pruned with the events' retention.
/// </summary>
public sealed record ContextFeedback
{
    public required DateTimeOffset At { get; init; }
    public string? RecordingId { get; init; }
    public required string Template { get; init; }
    public required string Lang { get; init; }
    public int Minutes { get; init; }
    /// <summary>Ids of the items and sections the user left out (ids never contain screen text).</summary>
    public IReadOnlyList<string> Excluded { get; init; } = [];
    public bool Edited { get; init; }
    public int GeneratedChars { get; init; }
    public int FinalChars { get; init; }
    /// <summary>Ids of the sections whose text was changed ("header", "added" for new sections).</summary>
    public IReadOnlyList<string> SectionsEdited { get; init; } = [];
    /// <summary>none | structure | values: what a foreground capture contributed.</summary>
    public string Capture { get; init; } = "none";
    /// <summary>The goal as the user typed it (only ever stored encrypted).</summary>
    public string? Goal { get; init; }
    /// <summary>cli | tray.</summary>
    public string Origin { get; init; } = "tray";

    /// <summary>Worth keeping: the user excluded something or edited the text.</summary>
    public bool HasChanges => Excluded.Count > 0 || Edited;

    public string ToJson() => new JsonObject
    {
        ["at"] = At.ToString("o", CultureInfo.InvariantCulture),
        ["origin"] = Origin,
        ["recording"] = RecordingId,
        ["template"] = Template,
        ["lang"] = Lang,
        ["minutes"] = Minutes,
        ["excluded"] = new JsonArray(Excluded.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
        ["edited"] = Edited,
        ["generatedChars"] = GeneratedChars,
        ["finalChars"] = FinalChars,
        ["sectionsEdited"] = new JsonArray(SectionsEdited.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
        ["capture"] = Capture,
        ["goal"] = Goal,
    }.ToJsonString();
}

/// <summary>Writing and reading <see cref="ContextFeedback"/> entries (the store's <c>feedback</c> table).</summary>
public static class FeedbackLog
{
    /// <summary>Stores the entry; returns its id.</summary>
    public static string Add(string root, IDataKeyProvider keys, ContextFeedback entry)
    {
        using var store = EventStore.OpenOrCreate(root, keys);
        return store.AddFeedback(entry.ToJson(), entry.At);
    }

    /// <summary>Entries as JSON, oldest first (none when there is no store yet).</summary>
    public static RecordingLines Read(string root, IDataKeyProvider keys)
    {
        using var store = EventStore.OpenExisting(root, keys);
        return store?.ReadFeedback() ?? new RecordingLines([], 0);
    }
}
