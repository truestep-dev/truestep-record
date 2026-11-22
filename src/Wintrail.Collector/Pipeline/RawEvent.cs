using System.Text.Json.Nodes;

namespace Wintrail.Collector.Pipeline;

/// <summary>
/// Names of the schema's <c>Source</c> cases (see schema/wintrail-event.schema.json, <c>$defs/source</c>).
/// </summary>
public static class SourceNames
{
    public const string WinEvent = "WinEvent", Uia = "Uia", Msaa = "Msaa", Win32 = "Win32", Com = "Com",
        Clipboard = "Clipboard", FileSystem = "FileSystem", Session = "Session", Shell = "Shell", Wmi = "Wmi",
        Input = "Input", Browser = "Browser", Ime = "Ime", Recorder = "Recorder";

    /// <summary>When two sources report the same fact, the richer one wins the payload (lower index = richer).</summary>
    public static readonly IReadOnlyList<string> Richness = [Com, Uia, Msaa, Browser, Clipboard, FileSystem, Input, WinEvent, Win32, Shell, Ime, Session, Wmi, Recorder];

    public static int RankOf(string source)
    {
        for (int i = 0; i < Richness.Count; i++) if (Richness[i] == source) return i;
        return Richness.Count;
    }
}

/// <summary>Process of the event. <see cref="Exe"/> may be a full path here; the privacy filter reduces it to the file name.</summary>
public sealed record RawApp(int Pid, string Exe, string? Title = null, string? Tech = null);

/// <summary>Subject of a raw event (schema <c>subject</c>). <see cref="Kind"/> is a schema SubjectKind case name.</summary>
public sealed record RawSubject(string Kind)
{
    public string? Ref { get; init; }
    /// <summary>Ref of the top-level window (w…) or dialog (d…) the subject lives in, when the source knows it.</summary>
    public string? TopLevelRef { get; init; }
    public string? Name { get; init; }
    public string? ControlType { get; init; }
    public string? AutomationId { get; init; }
    public string? ClassName { get; init; }
    public string? Path { get; init; }
    public string? Url { get; init; }
    /// <summary>AiTurn subjects: keyed hash of the conversation id (32 hex), and the 1-based turn index.</summary>
    public string? ConversationHash { get; init; }
    public int? TurnIndex { get; init; }

    /// <summary>Refs of ancestors that act for this element (e.g. the Button around the clicked Text). Not written; the
    /// encoder treats an effect on one of them as <c>sameElement</c>.</summary>
    public IReadOnlyList<string> AncestorRefs { get; init; } = [];

    /// <summary>A click the page reported fused with the hook's report of it: the hook's subject (its UI Automation
    /// element). Not written; <see cref="ElementAliases"/> aliases the two when their descriptions agree.</summary>
    public RawSubject? FusedWith { get; init; }

    /// <summary>Browser probe: the frame (0 = the tab's top-level document) and the document id the event came from.
    /// Not written; <see cref="ElementAliases"/> keeps one document's elements per tab.</summary>
    public long? Frame { get; init; }
    public string? Document { get; init; }
    /// <summary>Browser probe: how many elements of the page have this element's id (1, or 2 = two or more), as the
    /// extension reports it with every element. Not written.</summary>
    public int? IdCount { get; init; }
    /// <summary>Browser probe: the element is inside a shadow root (its id is unique only there). Not written.</summary>
    public bool InShadow { get; init; }

    /// <summary>A UI Automation element of web content in a browser window: its path is page-relative (below the
    /// Document element). Not written; <see cref="ElementAliases"/> matches it with the browser probe's element.</summary>
    public bool WebContent { get; init; }

    /// <summary>The browser probe kept names that come from page content (the value window was on when it mapped the
    /// event). <see cref="LabelOnlyName"/> / <see cref="LabelOnlyPath"/> are the subject without them: the privacy
    /// filter uses those when the window is not active at the event's time, and flags the event otherwise.</summary>
    public bool HasContentNames { get; init; }
    public string? LabelOnlyName { get; init; }
    public string? LabelOnlyPath { get; init; }

    /// <summary>Identity used to coalesce/fuse reports about the same thing.</summary>
    public string Key => Ref ?? $"{Kind}|{ClassName}|{AutomationId}|{Name}|{Path}";
}

/// <summary>
/// A value as a source saw it. Sources that did not read the value use <see cref="NotRead"/>; the privacy filter turns
/// <see cref="Plain"/> into a masked representation unless the user allowlisted the app for values.
/// </summary>
public abstract record RawValue
{
    private RawValue() { }

    public sealed record Plain(string Text, string ValueType = "string", bool IsPassword = false) : RawValue;
    /// <summary>Non-sensitive UI text (a label, a window title, a validation message, a state name such as "on"):
    /// kept as text (schema <c>Text</c>) after the same redaction and length cap as every other label.</summary>
    public sealed record Label(string Text) : RawValue;
    public sealed record Empty : RawValue;
    public sealed record NotRead : RawValue;
    /// <summary>Masked: type, length and (optionally) a keyed hash. Produced by the privacy filter or by a source that
    /// never sees the content.</summary>
    public sealed record Masked(string ValueType, int Length, string? Hash = null) : RawValue;

    public static readonly RawValue EmptyValue = new Empty();
    public static readonly RawValue NotReadValue = new NotRead();
}

/// <summary>One observation from one source, before fusion. Sources write these to the shared Channel.</summary>
public sealed record RawEvent(string Source, DateTimeOffset Time, string Verb, RawSubject Subject)
{
    public RawApp? App { get; init; }
    public RawValue? Before { get; init; }
    public RawValue? After { get; init; }
    /// <summary>Some content could not be read (timeout, access denied). Null = complete.</summary>
    public string? PartialReason { get; init; }
    /// <summary>Schema payload object (<c>{"kind": "...", ...}</c>) or null.</summary>
    public JsonObject? Payload { get; init; }
    /// <summary>Other sources that contributed to this one report (e.g. a WinEvent enriched by UIA and MSAA is one
    /// raw event from <c>WinEvent</c> with <c>AlsoFrom = [Uia, Msaa]</c>). They appear in the event's <c>source</c>.</summary>
    public IReadOnlyList<string> AlsoFrom { get; init; } = [];
    /// <summary>How many occurrences this report already stands for (a source that coalesces itself, e.g. a burst of
    /// typing reported as one <c>key</c>). Becomes the event's <c>count</c>.</summary>
    public int Count { get; init; } = 1;
    /// <summary>When the <see cref="After"/> value was observed, when that is later than <see cref="Time"/> (a typing
    /// burst merged by the fusion stage is dated at its start and ends with a later value). Not written; the privacy
    /// filter keeps a value as text only when the value window covers both times.</summary>
    public DateTimeOffset? ValueTime { get; init; }
    /// <summary>True for input facts (click, double_click, right_click, key, shortcut, paste, copy, cut; see
    /// <c>Wintrail.Schema.Verbs.input</c>): the only events later effects are attributed to (causedBy), never merged.</summary>
    public bool IsCause => Wintrail.Schema.Verbs.isInput(Verb);
}
