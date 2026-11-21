namespace Wintrail.Collector.Sources.Desktop;

/// <summary>
/// Whether a field value may be read (or, for UIA events that carry it, kept). Reads can have side effects: reading
/// Outlook's recipient box accepted an auto-complete suggestion (screenpipe #3121). Values are off by default; when on,
/// never for password fields, deny-listed applications, combo boxes, or controls whose dropdown is open.
/// </summary>
public sealed class ValuePolicy(bool readValues, IEnumerable<string>? denyApps = null)
{
    public bool ReadValues { get; } = readValues;
    public HashSet<string> DenyApps { get; } = new(denyApps ?? ["OUTLOOK.EXE"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Null when the value may be read; otherwise why not: off | password | deny-app | combobox | dropdown-open.</summary>
    public string? DenyReason(bool isPassword, string? exe, int controlTypeId, int? expandState)
    {
        if (!ReadValues) return "off";
        if (isPassword) return "password";
        var file = exe == null ? "" : Path.GetFileName(exe.Replace('\\', '/'));
        if (file.Length > 0 && DenyApps.Contains(file)) return "deny-app";
        if (controlTypeId == UiaIds.ComboBoxType) return "combobox";
        if (expandState is 1 or 2) return "dropdown-open"; // an open auto-complete list
        return null;
    }

    public string? DenyReason(ElementInfo e, string? exe) => DenyReason(e.IsPassword, exe, e.ControlTypeId, e.ExpandState);

    /// <summary>The value to record: <c>NotRead</c> unless allowed; the privacy filter masks <c>Plain</c> later.</summary>
    public static Pipeline.RawValue ToRaw(string? denyReason, string? text) =>
        denyReason != null || text == null ? Pipeline.RawValue.NotReadValue
        : text.Length == 0 ? Pipeline.RawValue.EmptyValue
        : new Pipeline.RawValue.Plain(text);
}
