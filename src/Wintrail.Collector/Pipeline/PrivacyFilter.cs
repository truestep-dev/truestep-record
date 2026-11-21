using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Wintrail.Collector.Pipeline;

/// <summary>
/// What the user allowed. The default records NOTHING from applications: the user opts in per application.
/// Values are not read by default; when a source reads one, it is masked unless the application is in
/// <see cref="ValueApps"/>.
/// </summary>
public sealed class PrivacyOptions
{
    /// <summary>Executable file names (case-insensitive) whose events are recorded. "*" = all applications.</summary>
    public HashSet<string> AllowedApps { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Executable file names whose values may be recorded as text (still pattern-redacted). Empty by default.</summary>
    public HashSet<string> ValueApps { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Executables never recorded, even if allowed (e.g. password managers).</summary>
    public HashSet<string> DeniedApps { get; init; } = new(StringComparer.OrdinalIgnoreCase) { "KeePass.exe", "KeePassXC.exe", "1Password.exe", "Bitwarden.exe" };

    /// <summary>Folders (prefixes) inside which file events are recorded.</summary>
    public List<string> AllowedFolders { get; init; } = [];

    /// <summary>Per-installation key for value hashes. Null = do not hash (length and type only).</summary>
    public byte[]? HashKey { get; init; }

    /// <summary>User profile directory, written as "~" in paths.</summary>
    public string? UserProfile { get; init; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    public int MaxTextLength { get; init; } = 200;

    public bool AllowsApp(string exeFileName) =>
        !DeniedApps.Contains(exeFileName) && (AllowedApps.Contains("*") || AllowedApps.Contains(exeFileName));
}

/// <summary>
/// Applies <see cref="PrivacyOptions"/> to fused events before anything is written: drops events of applications the
/// user did not allow, reduces executables to file names, rewrites the profile directory to "~", masks values,
/// redacts e-mail / phone / account-number patterns in any text that is kept, and caps text length.
/// </summary>
public sealed partial class PrivacyFilter(PrivacyOptions options)
{
    public PrivacyOptions Options { get; } = options;
    public long Dropped { get; private set; }

    /// <summary>Returns the filtered event, or null when it must not be recorded.</summary>
    public FusedEvent? Apply(FusedEvent f)
    {
        var e = f.Event;
        RawApp? app = null;
        if (e.App != null)
        {
            var exe = Path.GetFileName(e.App.Exe.Replace('\\', '/'));
            if (!Options.AllowsApp(exe)) { Dropped++; return null; }
            app = e.App with { Exe = exe, Title = Text(e.App.Title) };
        }
        else if (e.Source is not (SourceNames.Recorder or SourceNames.Session) && !IsFileAllowed(e))
        {
            // app-less events are system facts (session, recording); file events need an allowed folder
            Dropped++;
            return null;
        }
        if (e.Subject.Kind == "File" && !IsFileAllowed(e)) { Dropped++; return null; }

        bool values = app != null && Options.ValueApps.Contains(app.Exe);
        var s = e.Subject;
        var filtered = e with
        {
            App = app,
            Subject = s with { Name = Text(s.Name), Path = PathOf(s.Path), Url = UrlOf(s.Url) },
            Before = Value(e.Before, values),
            After = Value(e.After, values),
            Payload = Payload(e.Payload),
        };
        return f with { Event = filtered };
    }

    private bool IsFileAllowed(RawEvent e)
    {
        if (e.Subject.Kind != "File") return false;
        var p = e.Subject.Path;
        return p != null && Options.AllowedFolders.Any(f => p.StartsWith(f, StringComparison.OrdinalIgnoreCase));
    }

    internal string? PathOf(string? p)
    {
        if (p == null) return null;
        var profile = Options.UserProfile;
        if (!string.IsNullOrEmpty(profile) && p.StartsWith(profile, StringComparison.OrdinalIgnoreCase))
            p = "~" + p[profile.Length..];
        return Cap(p);
    }

    /// <summary>Scheme + host + path only: query strings and fragments often carry personal data.</summary>
    private string? UrlOf(string? url)
    {
        if (url == null) return null;
        return Uri.TryCreate(url, UriKind.Absolute, out var u) ? Cap(u.GetLeftPart(UriPartial.Path)) : null;
    }

    internal string? Text(string? s) => s == null ? null : Cap(Redact(s));

    private string Cap(string s) => s.Length <= Options.MaxTextLength ? s : s[..Options.MaxTextLength] + "…";

    internal static string Redact(string s)
    {
        s = Email().Replace(s, "[email]");
        s = LongDigits().Replace(s, "[number]");
        return s;
    }

    /// <summary>Text only for value-allowlisted apps (redacted, capped); otherwise masked with a keyed hash.
    /// Password fields are always masked and never hashed.</summary>
    private RawValue? Value(RawValue? v, bool allowText) => v switch
    {
        RawValue.Label l => l with { Text = Text(l.Text) ?? "" },
        RawValue.Plain p when allowText && !p.IsPassword => p with { Text = Text(p.Text) ?? "" },
        RawValue.Plain p => new RawValue.Masked(p.ValueType, p.Text.Length, p.IsPassword ? null : Hash(p.Text)),
        _ => v,
    };

    /// <summary>Keyed hash (HMAC-SHA256, first 16 hex chars): lets a reader match equal values without the content.</summary>
    public string? Hash(string text)
    {
        if (Options.HashKey == null) return null;
        var mac = HMACSHA256.HashData(Options.HashKey, Encoding.UTF8.GetBytes(text));
        return "hmac:" + Convert.ToHexStringLower(mac.AsSpan(0, 8));
    }

    private JsonObject? Payload(JsonObject? payload)
    {
        if (payload == null) return null;
        var copy = (JsonObject)payload.DeepClone();
        // dialog labels (title, buttons, text) follow the same rules as other UI labels
        foreach (var key in new[] { "text", "buttons" })
            if (copy[key] is JsonArray arr)
                for (int i = 0; i < arr.Count; i++)
                    if (arr[i] is JsonValue jv && jv.TryGetValue<string>(out var t)) arr[i] = Text(t);
        if (copy["title"] is JsonValue tv && tv.TryGetValue<string>(out var title)) copy["title"] = Text(title);
        if (copy["owner"] is JsonObject owner)
        {
            if (owner["exe"] is JsonValue ev && ev.TryGetValue<string>(out var exe)) owner["exe"] = Path.GetFileName(exe.Replace('\\', '/'));
            if (owner["title"] is JsonValue otv && otv.TryGetValue<string>(out var ot)) owner["title"] = Text(ot);
        }
        foreach (var key in new[] { "oldPath" })
            if (copy[key] is JsonValue jv && jv.TryGetValue<string>(out var p)) copy[key] = PathOf(p);
        return copy;
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    /// <summary>Phone, account and card numbers: 7+ digits, optionally separated by '-' or spaces.</summary>
    [GeneratedRegex(@"(?<!\d)\d(?:[- ]?\d){6,}(?!\d)")]
    private static partial Regex LongDigits();
}
