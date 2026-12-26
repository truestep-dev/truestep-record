using System.Text.Json.Nodes;

namespace Truestep.Record.Browser;

/// <summary>
/// What the extension may observe, decided by the recorder and passed through the host on connect and on every change
/// (docs/browser.md#policy-domains-values-pause). <see cref="Recorder"/> false (no recorder) means: observe nothing.
/// </summary>
public sealed record BrowserPolicy
{
    public bool Recorder { get; init; }
    public bool Paused { get; init; }
    public IReadOnlyList<string> Domains { get; init; } = [];
    /// <summary>The time-boxed value permission is active: text (alerts, validation messages, field values) may be sent
    /// until <see cref="ValuesUntil"/>.</summary>
    public bool Values { get; init; }
    public DateTimeOffset? ValuesUntil { get; init; }
    /// <summary>Observe JS dialogs through the main-world wrapper (opt-in).</summary>
    public bool Dialogs { get; init; }
    /// <summary>The key for the AI-chat hashes (<see cref="AiHash.DeriveKey"/> of the installation key), sent as base64.
    /// Null: the extension computes no hashes at all (it never falls back to an unkeyed hash).</summary>
    public byte[]? HashKey { get; init; }

    /// <summary>Key sizes accepted from a policy message.</summary>
    public const int MinKeyBytes = 16, MaxKeyBytes = 64;

    /// <summary>No recorder: nothing is observed.</summary>
    public static readonly BrowserPolicy Off = new();

    public JsonObject ToJson() => new()
    {
        ["type"] = "policy",
        ["recorder"] = Recorder,
        ["paused"] = Paused,
        ["domains"] = new JsonArray(Domains.Select(d => (JsonNode?)JsonValue.Create(d)).ToArray()),
        ["values"] = Values && ValuesUntil != null,
        ["valuesUntil"] = Values && ValuesUntil is { } u ? u.ToUnixTimeMilliseconds() : null,
        ["dialogs"] = Dialogs,
        ["hashKey"] = HashKey is { Length: >= MinKeyBytes and <= MaxKeyBytes } k ? Convert.ToBase64String(k) : null,
    };

    /// <summary>Reads a policy message. Only the known fields are taken (the host relays a rebuilt copy, never the
    /// message as received). Domains are normalized again; invalid ones are dropped.</summary>
    public static BrowserPolicy? FromJson(JsonObject m)
    {
        if (Framing.TypeOf(m) != "policy") return null;
        static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        var domains = m["domains"] is JsonArray a
            ? a.Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? DomainList.Normalize(s) : null).OfType<string>().Distinct().Take(500).ToList()
            : [];
        byte[]? key = null;
        if (m["hashKey"] is JsonValue kv && kv.TryGetValue<string>(out var k64) && k64.Length <= 128)
        {
            try { key = Convert.FromBase64String(k64); } catch (FormatException) { }
            if (key is not { Length: >= MinKeyBytes and <= MaxKeyBytes }) key = null;
        }
        DateTimeOffset? until = m["valuesUntil"] is JsonValue uv && uv.TryGetValue<long>(out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        return new BrowserPolicy
        {
            Recorder = Bool(m["recorder"]),
            Paused = Bool(m["paused"]),
            Domains = domains,
            Values = Bool(m["values"]) && until != null,
            ValuesUntil = until,
            Dialogs = Bool(m["dialogs"]),
            HashKey = key,
        };
    }

    public bool SameAs(BrowserPolicy? o) =>
        o != null && Recorder == o.Recorder && Paused == o.Paused && Values == o.Values && ValuesUntil == o.ValuesUntil
        && Dialogs == o.Dialogs && Domains.SequenceEqual(o.Domains)
        && (HashKey ?? []).AsSpan().SequenceEqual(o.HashKey ?? []);
}
