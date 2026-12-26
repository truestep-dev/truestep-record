namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>
/// Whether a field value may be read (or, for UIA events that carry it, kept). Reads can have side effects: reading
/// Outlook's recipient box accepted an auto-complete suggestion (screenpipe #3121). Values are off by default; when on,
/// never for password fields, deny-listed applications, combo boxes, or controls whose dropdown is open.
/// </summary>
public sealed class ValuePolicy(bool readValues, IEnumerable<string>? denyApps = null, Func<bool>? temporary = null)
{
    public bool ReadValues { get; } = readValues;

    /// <summary>Values are read now: <see cref="ReadValues"/>, or the user's time-boxed value permission is on.</summary>
    public bool ReadsValues => ReadValues || (temporary?.Invoke() ?? false);
    public HashSet<string> DenyApps { get; } = new(denyApps ?? ["OUTLOOK.EXE"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Web browsers. Their windows are web content and the address bar: the desktop sources never read values
    /// there (the browser probe is the value source for pages: it knows password, card and one-time-code fields; the
    /// address bar holds full URLs with query strings).</summary>
    public static IReadOnlySet<string> Browsers { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe", "msedge.exe", "firefox.exe", "brave.exe", "opera.exe", "vivaldi.exe", "chromium.exe", "iexplore.exe", "arc.exe",
    };

    /// <summary>Whether <paramref name="exe"/> (a file name or path) is a web browser.</summary>
    public static bool IsBrowser(string? exe) => exe != null && Browsers.Contains(Path.GetFileName(exe.Replace('\\', '/')));

    /// <summary>Null when the value may be read; otherwise why not: off | password | browser | deny-app | combobox |
    /// dropdown-open.</summary>
    public string? DenyReason(bool isPassword, string? exe, int controlTypeId, int? expandState)
    {
        if (!ReadsValues) return "off";
        if (isPassword) return "password";
        if (IsBrowser(exe)) return "browser";
        var file = exe == null ? "" : Path.GetFileName(exe.Replace('\\', '/'));
        if (file.Length > 0 && DenyApps.Contains(file)) return "deny-app";
        if (controlTypeId == UiaIds.ComboBoxType) return "combobox";
        if (expandState is 1 or 2) return "dropdown-open"; // an open auto-complete list
        return null;
    }

    public string? DenyReason(ElementInfo e, string? exe) => DenyReason(e.IsPassword, exe, e.ControlTypeId, e.ExpandState);

    /// <summary>
    /// The Name of an edit, a document, or any element with a value pattern can be its content (some edits expose their
    /// text as the name; Chromium links are named by their text). Such names are treated as values: never written as
    /// <c>subject.name</c> or in elements.json, and a name change is a value change under this policy (NotRead by default).
    /// </summary>
    public static bool NameIsValue(ElementInfo e) => NameIsValue(e.ControlTypeId, e.HasValue);

    public static bool NameIsValue(int controlTypeId, bool hasValue) =>
        controlTypeId is UiaIds.EditType or UiaIds.DocumentType || hasValue;

    /// <summary>The name that may be written as a label (null when it may be content).</summary>
    public static string? LabelName(ElementInfo e) => NameIsValue(e) || string.IsNullOrEmpty(e.Name) ? null : e.Name;

    /// <summary>The value to record: <c>NotRead</c> unless allowed; the privacy filter masks <c>Plain</c> later.</summary>
    public static Pipeline.RawValue ToRaw(string? denyReason, string? text) =>
        denyReason != null || text == null ? Pipeline.RawValue.NotReadValue
        : text.Length == 0 ? Pipeline.RawValue.EmptyValue
        : new Pipeline.RawValue.Plain(text);
}
