using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Truestep.Record.Collector.Recording;
using Truestep.Record.Store;

namespace Truestep.Record.Tray;

/// <summary>The user's answer to the first-run consent dialog. Nothing is recorded unless it is <see cref="Accepted"/>.</summary>
public enum Consent { NotAsked, Accepted, Declined }

/// <summary>
/// What the tray app records, kept in <c>tray-settings.json</c> in the data directory and applied when the recorder
/// (re)starts. Immutable; <see cref="Normalize"/> cleans user input.
/// </summary>
public sealed record TraySettings
{
    public const int CurrentVersion = 1;

    /// <summary>Applications allowed by default: the everyday office tools, shown in the consent dialog before anything
    /// is recorded. Password managers are always excluded by the privacy filter.</summary>
    public static IReadOnlyList<string> DefaultAllowedApps { get; } =
        ["EXCEL.EXE", "WINWORD.EXE", "POWERPNT.EXE", "OUTLOOK.EXE", "msedge.exe", "chrome.exe", "explorer.exe", "notepad.exe"];

    public Consent Consent { get; init; } = Consent.NotAsked;
    public DateTimeOffset? ConsentAt { get; init; }
    public IReadOnlyList<string> AllowedApps { get; init; } = DefaultAllowedApps;
    /// <summary>Read field / cell values (masked unless the application is in <see cref="ValueApps"/>). Off by default.</summary>
    public bool ReadValues { get; init; }
    public IReadOnlyList<string> ValueApps { get; init; } = [];
    public int RetainDays { get; init; } = RetentionPolicy.Default.RetainDays;
    public int MaxSizeMb { get; init; } = (int)(RetentionPolicy.Default.MaxBytes / (1024 * 1024));
    /// <summary>Days to keep values recorded during a time-boxed value permission (0 = as long as other events).</summary>
    public int ValueRetainDays { get; init; } = RetentionPolicy.Default.ValueRetainDays;
    public IReadOnlyList<string> Folders { get; init; } = [];
    /// <summary>Web sites the browser extension records (docs/browser.md). None by default.</summary>
    public IReadOnlyList<string> AllowedDomains { get; init; } = [];
    /// <summary>Observe JS dialogs in those sites (the extension's main-world wrapper). Off by default.</summary>
    public bool BrowserDialogs { get; init; }
    /// <summary>Observe screen captures, capture / OCR tools and the clipboard history for lineage. On by default.</summary>
    public bool CaptureLineage { get; init; } = true;

    public bool MayRecord => Consent == Consent.Accepted;

    /// <summary>Trims and de-duplicates the lists, adds ".exe" to bare application names, clamps the numbers.</summary>
    public TraySettings Normalize() => this with
    {
        AllowedApps = Apps(AllowedApps),
        ValueApps = Apps(ValueApps),
        Folders = Folders.Select(f => f.Trim()).Where(f => f.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        AllowedDomains = AllowedDomains.Select(Truestep.Record.Browser.DomainList.Normalize).OfType<string>().Distinct(StringComparer.Ordinal).ToList(),
        RetainDays = Math.Clamp(RetainDays, 0, 3650),
        MaxSizeMb = Math.Clamp(MaxSizeMb, 0, 1024 * 1024),
        ValueRetainDays = Math.Clamp(ValueRetainDays, 0, 3650),
    };

    private static List<string> Apps(IEnumerable<string> apps) => apps
        .Select(a => a.Trim().Trim('"'))
        .Where(a => a.Length > 0)
        .Select(a => a == "*" || a.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? a : a + ".exe")
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>Splits a comma / semicolon / newline separated list as typed in the settings dialog.</summary>
    public static IReadOnlyList<string> SplitList(string? text) =>
        (text ?? "").Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The recorder options these settings stand for (the same composition as <c>truestep-record record</c>).</summary>
    public RecorderConfig ToRecorderConfig() => new()
    {
        AllowedApps = AllowedApps,
        ValueApps = ReadValues ? ValueApps : [],
        Folders = Folders.Select(Environment.ExpandEnvironmentVariables).ToList(),
        ReadValues = ReadValues,
        Retention = new RetentionPolicy(RetainDays, (long)MaxSizeMb * 1024 * 1024, ValueRetainDays),
        AllowedDomains = AllowedDomains,
        BrowserDialogs = BrowserDialogs,
        CaptureLineage = CaptureLineage,
        ResumeOnStart = false, // a pause survives a restart of the tray app (sign-out, reboot)
    };
}

/// <summary>Loads and saves <see cref="TraySettings"/> (<c>tray-settings.json</c>), migrating older files.</summary>
public sealed class TraySettingsStore(string root)
{
    public const string FileName = "tray-settings.json";
    public string FilePath { get; } = Path.Combine(root, FileName);

    /// <summary>Why the last <see cref="Load"/> did not simply read the file (null = it did, or there was none).</summary>
    public string? LoadNote { get; private set; }

    /// <summary>Set when the file was written by a newer truestep-record: it is read, but never overwritten (no downgrade).</summary>
    public bool ReadOnly { get; private set; }

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Reads the settings. No file = defaults (consent not asked). An unreadable file is moved aside to
    /// <c>tray-settings.json.bad</c> and the defaults are returned, so the consent dialog is shown again.</summary>
    public TraySettings Load()
    {
        LoadNote = null;
        ReadOnly = false;
        if (!File.Exists(FilePath)) return new TraySettings();
        string text;
        try { text = File.ReadAllText(FilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LoadNote = $"could not read {FilePath}: {ex.Message}";
            ReadOnly = true; // do not overwrite what we could not read
            return new TraySettings();
        }
        try
        {
            if (JsonNode.Parse(text) is not JsonObject o) throw new JsonException("not a JSON object");
            int version = o["version"] is JsonValue v && v.TryGetValue<int>(out var n) ? n : 0;
            if (version > TraySettings.CurrentVersion)
            {
                ReadOnly = true;
                LoadNote = $"{FilePath} was written by a newer truestep-record (version {version}); it is read but not changed";
            }
            return FromJson(Migrate(o, version)).Normalize();
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidOperationException)
        {
            var bad = FilePath + ".bad";
            try { File.Move(FilePath, bad, overwrite: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            LoadNote = $"{FilePath} could not be read ({ex.Message}); moved to {bad}, defaults used";
            return new TraySettings();
        }
    }

    /// <summary>Upgrades a settings object of an older <paramref name="version"/> to <see cref="TraySettings.CurrentVersion"/>.
    /// Version 0 is a hand-written file without "version": lists may be comma-separated strings and consent a boolean
    /// ("consent": true).</summary>
    internal static JsonObject Migrate(JsonObject o, int version)
    {
        if (version < 1)
        {
            foreach (var key in new[] { "allowedApps", "valueApps", "folders" })
                if (o[key] is JsonValue s && s.TryGetValue<string>(out var list))
                    o[key] = new JsonArray(TraySettings.SplitList(list).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            if (o["consent"] is JsonValue c && c.TryGetValue<bool>(out var accepted))
                o["consent"] = accepted ? nameof(Consent.Accepted) : nameof(Consent.Declined);
            o["version"] = 1;
        }
        return o;
    }

    private static TraySettings FromJson(JsonObject o)
    {
        var d = new TraySettings();
        IReadOnlyList<string> List(string key, IReadOnlyList<string> fallback) =>
            o[key] is JsonArray a ? a.Select(x => x?.GetValue<string>() ?? "").ToList() : fallback;
        int Int(string key, int fallback) => o[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : fallback;
        return new TraySettings
        {
            Consent = o["consent"] is JsonValue c && c.TryGetValue<string>(out var cs) && Enum.TryParse<Consent>(cs, true, out var consent) ? consent : Consent.NotAsked,
            ConsentAt = o["consentAt"] is JsonValue ca && ca.TryGetValue<string>(out var cas)
                && DateTimeOffset.TryParse(cas, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null,
            AllowedApps = List("allowedApps", d.AllowedApps),
            ReadValues = o["readValues"] is JsonValue rv && rv.TryGetValue<bool>(out var r) && r,
            ValueApps = List("valueApps", d.ValueApps),
            RetainDays = Int("retainDays", d.RetainDays),
            MaxSizeMb = Int("maxSizeMb", d.MaxSizeMb),
            ValueRetainDays = Int("valueRetainDays", d.ValueRetainDays),
            Folders = List("folders", d.Folders),
            AllowedDomains = List("allowedDomains", d.AllowedDomains),
            BrowserDialogs = o["browserDialogs"] is JsonValue bd && bd.TryGetValue<bool>(out var dialogs) && dialogs,
            CaptureLineage = o["captureLineage"] is not JsonValue cl || !cl.TryGetValue<bool>(out var capture) || capture,
        };
    }

    internal static JsonObject ToJson(TraySettings s) => new()
    {
        ["version"] = TraySettings.CurrentVersion,
        ["consent"] = s.Consent.ToString(),
        ["consentAt"] = s.ConsentAt?.ToString("o", CultureInfo.InvariantCulture),
        ["allowedApps"] = new JsonArray(s.AllowedApps.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
        ["readValues"] = s.ReadValues,
        ["valueApps"] = new JsonArray(s.ValueApps.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
        ["retainDays"] = s.RetainDays,
        ["maxSizeMb"] = s.MaxSizeMb,
        ["valueRetainDays"] = s.ValueRetainDays,
        ["folders"] = new JsonArray(s.Folders.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
        ["allowedDomains"] = new JsonArray(s.AllowedDomains.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()),
        ["browserDialogs"] = s.BrowserDialogs,
        ["captureLineage"] = s.CaptureLineage,
    };

    /// <summary>Writes the settings (normalized) atomically: a crash never leaves a half-written file.</summary>
    public void Save(TraySettings settings)
    {
        if (ReadOnly) throw new InvalidOperationException(LoadNote ?? $"{FilePath} is read-only");
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, ToJson(settings.Normalize()).ToJsonString(Indented) + "\n");
        File.Move(tmp, FilePath, overwrite: true);
    }
}
