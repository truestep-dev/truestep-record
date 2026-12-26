using System.Text.Json.Nodes;
using Truestep.Record.Browser;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Desktop;

namespace Truestep.Record.Collector.Sources.Browser;

/// <summary>The browser a connection belongs to (from the host's hello).</summary>
public sealed record BrowserClient(string Exe, int Pid);

/// <summary>
/// Maps one event of the extension's wire format (docs/browser.md) to a <see cref="RawEvent"/>, or rejects it. Checks
/// again what the extension already checked: a known verb, an allowed http(s) origin, sane sizes; reduces the URL
/// again. Page text (alerts, validation messages, field values, dialog messages) becomes <see cref="RawValue.Plain"/>,
/// which the privacy filter keeps only inside the value window; fixed words (on / off / invalid / OK / Cancel) are labels.
/// AI-chat facts (<c>ai_prompt</c>, <c>ai_answer</c>, a <c>copy</c> from an answer) get an <c>AiTurn</c> subject with an
/// <c>a…</c> ref; their hashes are kept only when the recorder handed the extension a key (<paramref name="hashKeyed"/>):
/// a hash that arrives without one cannot be a keyed hash and is dropped.
/// Thread-safe (one mapper serves every browser connection).
/// </summary>
public sealed class BrowserEventMap(RefRegistry refs, DomainList domains, Func<DateTimeOffset> clock, IValuePermission? values = null, IReadOnlySet<string>? valueDenyApps = null, bool hashKeyed = false)
{
    /// <summary>Where the raw titles of AI-chat tabs go (in memory only; see <see cref="Lineage.AiTabTitles"/>).</summary>
    public Lineage.AiTabTitles? AiTitles { get; init; }

    /// <summary>The service worker's "a tab the probe does not report is in front" (internal: not written).</summary>
    public const string TabLeave = "tab_leave";

    public static readonly IReadOnlySet<string> Verbs = new HashSet<string>
    {
        "navigate", "tab_activate", "title_change", "click", "double_click", "invoke", "submit", "value_change", "toggle_change", "focus",
        "itemstatus_change", "alert_show", "dialog_open", "dialog_close", "ai_prompt", "ai_answer", "copy", "tab_leave",
    };

    /// <summary>Prompt kinds of the keyword classifier (shared/prompt-kinds.json); anything else becomes <c>other</c>.</summary>
    public static readonly IReadOnlySet<string> PromptKinds = new HashSet<string> { "ocr", "transcribe", "translate", "summarize", "table", "extract", "code", "other" };

    /// <summary>Attachment kinds of an AI prompt.</summary>
    public static readonly IReadOnlySet<string> AttachmentKinds = new HashSet<string> { "image", "file", "clipboard_image" };

    public const int MaxAttachments = 10;

    /// <summary>Events older than this (a stalled tab, a changed clock) are written at the time they arrived.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(10);
    public const int MaxText = 1000, MaxLabel = 300, MaxPathSteps = 8;

    private readonly Lock _lock = new();
    private readonly Dictionary<(string exe, int pid, long tab), string> _tabs = [];
    private readonly Dictionary<(string exe, int pid, long tab), long> _dialogKeys = [];
    private int _t;
    private long _dialogKey;
    private long _rejected;

    /// <summary>Events rejected (unknown verb, origin not allowed, malformed).</summary>
    public long Rejected => Interlocked.Read(ref _rejected);

    public RawEvent? Map(JsonObject ev, BrowserClient client)
    {
        var r = MapCore(ev, client);
        if (r == null) Interlocked.Increment(ref _rejected);
        return r;
    }

    private RawEvent? MapCore(JsonObject ev, BrowserClient client)
    {
        var verb = Str(ev["verb"], 40);
        if (verb == null || !Verbs.Contains(verb)) return null;
        if (verb == TabLeave)
        {
            // a reported tab is no longer in front of its window: no URL, no title — only for the recorder's window ↔
            // tab mapping (ElementAliases drops the windows linked to that tab); never written
            if (Num(ev["tab"]) is not { } leftTab) return null;
            return new RawEvent(SourceNames.Browser, TimeOf(ev["t"], clock()).time, TabLeave, new RawSubject("Window") { Ref = TabRef(client, leftTab) })
            {
                App = new RawApp(client.Pid, client.Exe, null, "Chromium"),
            };
        }
        var url = UrlReducer.Reduce(Str(ev["url"], 4096));
        if (url == null || !domains.AllowsUrl(url)) return null;
        if (Num(ev["tab"]) is not { } tab) return null;
        long frame = Num(ev["frame"]) ?? 0;
        var doc = Str(ev["doc"], 64) ?? "";
        var title = Str(ev["title"], MaxLabel);
        var now = clock();
        var (time, late) = TimeOf(ev["t"], now);
        var tabRef = TabRef(client, tab);
        // an AI chat page's title is the conversation's title (content): outside the value window only the site's name.
        // The raw title is remembered in memory, so the browser's own window showing it is recognised (privacy filter)
        // Every page title is remembered too (in memory only): a desktop event whose window title the extension has not
        // reported yet waits for it (AiTabTitles.AwaitsTitle), so a new AI chat title is known before it is written
        if (title != null && verb is "tab_activate" or "navigate" or "title_change")
        {
            if (Lineage.ToolCatalog.OfUrl(url) is { Role: "ai_chat" } aiSite) AiTitles?.Add(client.Exe, title, aiSite.Name);
            else AiTitles?.NotePage(client.Exe, title);
        }
        title = AiChatTitle(url, title, values?.IsActive(time) == true && valueDenyApps?.Contains(client.Exe) != true);
        var app = new RawApp(client.Pid, client.Exe, title, "Chromium");

        RawEvent E(RawSubject subject) => new(SourceNames.Browser, time, verb, subject with { Frame = frame, Document = doc })
        {
            App = app,
            PartialReason = late ? "browser_clock" : null,
        };

        switch (verb)
        {
            case "navigate" or "tab_activate" or "title_change":
                return E(new RawSubject("Window") { Ref = tabRef, Name = title, Url = url });
            case "dialog_open" or "dialog_close":
            {
                if (ev["dialog"] is not JsonObject d || Str(d["type"], 10) is not ("alert" or "confirm" or "prompt") || Str(d["type"], 10) is not { } type) return null;
                long key = DialogKey(client, tab); // a synthetic "window" per tab: one JS dialog at a time
                var dref = refs.TopLevel(key, dialog: true);
                if (verb == "dialog_close") refs.Forget(key);
                var buttons = type == "alert" ? new JsonArray("OK") : new JsonArray("OK", "Cancel");
                var e = E(new RawSubject("Dialog") { Ref = dref, TopLevelRef = tabRef, Name = type, Url = url }) with
                {
                    Payload = new JsonObject { ["kind"] = "Dialog", ["title"] = type, ["buttons"] = buttons, ["text"] = new JsonArray() },
                };
                if (verb == "dialog_open")
                    return Str(d["message"], MaxText) is { } msg ? e with { After = new RawValue.Plain(msg) } : e;
                return d["result"] is JsonValue rv && rv.TryGetValue<bool>(out var ok) ? e with { After = new RawValue.Label(ok ? "OK" : "Cancel") } : e;
            }
            case "ai_prompt" or "ai_answer" or "copy":
                return Ai(verb, ev, client, tab, frame, doc, title, tabRef, url, time, E);
        }

        if (ev["el"] is not JsonObject el) return null;
        // content names only in the value window, and never for a browser on the value deny list
        bool contentNames = values?.IsActive(time) == true && valueDenyApps?.Contains(client.Exe) != true;
        var element = Element(el, client, tab, frame, doc, title, tabRef, url, contentNames);
        if (element == null) return null;
        bool sensitive = el["sensitive"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && s;
        var ev0 = E(element);
        JsonObject Payload(string? property) => new JsonObject { ["kind"] = "Element", ["property"] = property, ["frameworkId"] = "DOM" }.WithoutNulls();
        return verb switch
        {
            "click" or "double_click" => ev0 with { Payload = ReplayFacts.WithFacts(new JsonObject { ["kind"] = "Input" }, PageUniqueness(ev["uniq"], element), Target(ev["target"])) },
            "invoke" or "submit" or "focus" => ev0 with { Payload = Payload(null) },
            "value_change" => ev0 with
            {
                After = !sensitive && Str(ev["value"], MaxText) is { } v ? (v.Length == 0 ? RawValue.EmptyValue : new RawValue.Plain(v)) : RawValue.NotReadValue,
                Payload = Payload("value"),
            },
            "toggle_change" => Str(ev["state"], 5) is "on" or "off" ? ev0 with { After = new RawValue.Label(Str(ev["state"], 5)!), Payload = Payload("checked") } : null,
            "itemstatus_change" => ev0 with
            {
                After = Str(ev["state"], 10) == "invalid"
                    ? (Str(ev["text"], MaxText) is { Length: > 0 } msg ? new RawValue.Plain(msg) : new RawValue.Label("invalid"))
                    : RawValue.EmptyValue,
                Payload = Payload("aria-invalid"),
            },
            "alert_show" => ev0 with
            {
                After = Str(ev["text"], MaxText) is { Length: > 0 } text ? new RawValue.Plain(text) : RawValue.NotReadValue,
                Payload = Payload(Str(ev["role"], 20) is { } role && LiveRoles.Contains(role) ? role : "alert"),
            },
            _ => null,
        };
    }

    /// <summary>The AI-chat facts. <c>ai</c> = <c>{turn, conv?, kind?, hash?, text?, attachments?}</c> (the extension's
    /// src/ai/observer.ts). A <c>copy</c> is reported only from an answer: without <c>ai</c> it is rejected.</summary>
    private RawEvent? Ai(string verb, JsonObject ev, BrowserClient client, long tab, long frame, string doc, string? title, string tabRef, string url, DateTimeOffset time, Func<RawSubject, RawEvent> E)
    {
        if (ev["ai"] is not JsonObject ai || Num(ai["turn"]) is not { } turn || turn < 1 || turn > 100_000) return null;
        var conv = hashKeyed && Str(ai["conv"], 64) is { } c && AiHash.IsHash(c) ? c : null;
        // the same turn of the same conversation is one subject, also from another tab; without a conversation hash
        // the turn is local to the page (tab + document)
        var identity = conv != null ? $"conv|{conv}|{turn}" : $"page|{client.Exe}|{client.Pid}|{tab}|{frame}|{doc}|{turn}";
        var turnSubject = new RawSubject("AiTurn") { Ref = refs.AiTurn(identity), TopLevelRef = tabRef, Url = url, ConversationHash = conv, TurnIndex = (int)turn };
        switch (verb)
        {
            case "ai_answer":
                return E(turnSubject) with { Payload = new JsonObject { ["kind"] = "AiAnswer", ["turnIndex"] = turn } };
            case "copy":
            {
                bool contentNames = values?.IsActive(time) == true && valueDenyApps?.Contains(client.Exe) != true;
                var subject = ev["el"] is JsonObject el ? Element(el, client, tab, frame, doc, title, tabRef, url, contentNames) : null;
                return E(subject ?? turnSubject) with { Payload = new JsonObject { ["kind"] = "Input", ["aiTurn"] = turnSubject.Ref } };
            }
        }
        var kind = Str(ai["kind"], 20) is { } k && PromptKinds.Contains(k) ? k : "other";
        var payload = new JsonObject
        {
            ["kind"] = "AiPrompt",
            ["site"] = SiteOf(url),
            ["promptKind"] = kind,
        };
        if (hashKeyed && Str(ai["hash"], 64) is { } h && AiHash.IsHash(h)) payload["promptHash"] = h;
        // page text: the privacy filter keeps it only inside the value window (by event time)
        payload["promptText"] = Str(ai["text"], MaxText) is { Length: > 0 } text ? new JsonObject { ["kind"] = "Text", ["text"] = text } : "NotRead";
        var attachments = new JsonArray();
        if (ai["attachments"] is JsonArray list)
            foreach (var a in list.OfType<JsonObject>().Take(MaxAttachments))
                if (Attachment(a) is { } att) attachments.Add(att);
        payload["attachments"] = attachments;
        return E(turnSubject) with { Payload = payload };
    }

    /// <summary>One attachment as recorded: kind, keyed name hash, size, modification time (ISO 8601). Never a name;
    /// the clipboard sequence number of a pasted image is the recorder's to set (fusion with the hook's paste).</summary>
    private JsonObject? Attachment(JsonObject a)
    {
        if (Str(a["kind"], 20) is not { } kind || !AttachmentKinds.Contains(kind)) return null;
        var o = new JsonObject { ["kind"] = kind };
        if (hashKeyed && Str(a["nameHash"], 64) is { } nh && AiHash.IsHash(nh)) o["nameHash"] = nh;
        if (Num(a["size"]) is { } size && size >= 0) o["size"] = size;
        if (Num(a["mtime"]) is { } mt && mt > 0 && mt < 253402300799000)
            o["mtime"] = DateTimeOffset.FromUnixTimeMilliseconds(mt).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        return o;
    }

    /// <summary>The chat site: scheme + host (+ port) of the reduced URL.</summary>
    /// <summary>The title of a page as recorded: on an AI chat site (shared/tool-catalog.json) it is the conversation's
    /// title, kept only inside the value window; otherwise the site's name ("ChatGPT").</summary>
    internal static string? AiChatTitle(string url, string? title, bool valueWindow) =>
        title != null && !valueWindow && Lineage.ToolCatalog.OfUrl(url) is { Role: "ai_chat" } site ? site.Name : title;

    internal static string SiteOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) : url;

    private static readonly HashSet<string> LiveRoles = ["alert", "alertdialog", "status", "log", "live"];

    /// <summary>Roles whose names the extension takes from their own (data) text only inside the value window
    /// (browser-extension/src/describe.ts). Outside the window (by event time) the recorder drops their names again —
    /// also an aria-label it cannot tell apart (defence in depth; the element table gets the stripped name too).</summary>
    public static readonly IReadOnlySet<string> ContentNamedRoles = new HashSet<string>
    {
        "link", "option", "treeitem", "heading", "listitem", "cell", "gridcell", "row", "rowheader", "columnheader",
    };

    /// <summary>A name as recorded: outside the value window (by event time) only a <c>label</c>-sourced name (UI text,
    /// per the extension's <c>nameSource</c>; absent = page data) of a role that is not content-named survives.</summary>
    private static string? NameFor(string? role, string? name, string? nameSource, bool contentNames) =>
        contentNames || (nameSource == "label" && (role == null || !ContentNamedRoles.Contains(role))) ? name : null;

    private RawSubject? Element(JsonObject el, BrowserClient client, long tab, long frame, string doc, string? title, string tabRef, string url, bool contentNames)
    {
        if (Num(el["key"]) is not { } key) return null;
        var role = Str(el["role"], 40) ?? "generic";
        var name = NameFor(role, Str(el["name"], MaxLabel), Str(el["nameSource"], 10), contentNames);
        var id = Str(el["id"], MaxLabel);
        var steps = new List<PathStepInfo>();
        if (el["path"] is JsonArray path)
            foreach (var p in path.OfType<JsonObject>().Take(MaxPathSteps - 1))
            {
                var stepRole = Str(p["role"], 40);
                steps.Add(new PathStepInfo(ControlTypeOf(stepRole), Str(p["id"], MaxLabel), NameFor(stepRole, Str(p["name"], MaxLabel), Str(p["nameSource"], 10), contentNames)));
            }
        var controlType = ControlTypeOf(role);
        steps.Add(new PathStepInfo(controlType, id, name));
        // the same subject without content names, for a privacy filter that finds the window closed at the event's time
        string? labelName = null, labelPath = null;
        bool hasContent = false;
        if (contentNames)
        {
            labelName = NameFor(role, Str(el["name"], MaxLabel), Str(el["nameSource"], 10), false);
            var labelSteps = new List<PathStepInfo>();
            if (el["path"] is JsonArray lp)
                foreach (var p in lp.OfType<JsonObject>().Take(MaxPathSteps - 1))
                {
                    var stepRole = Str(p["role"], 40);
                    labelSteps.Add(new PathStepInfo(ControlTypeOf(stepRole), Str(p["id"], MaxLabel), NameFor(stepRole, Str(p["name"], MaxLabel), Str(p["nameSource"], 10), false)));
                }
            labelSteps.Add(new PathStepInfo(controlType, id, labelName));
            labelPath = PathStepInfo.Render(labelSteps);
            hasContent = labelName != name || labelPath != PathStepInfo.Render(steps);
        }
        var info = new ElementInfo { Pid = client.Pid, RuntimeId = $"dom.{client.Exe}.{tab}.{frame}.{doc}.{key}", Name = name, ControlType = controlType, AutomationId = id };
        var r = refs.Element(info, new ElementDescription(id, name, controlType, null, "DOM", steps, client.Exe, null, title, TopLevelPid: client.Pid));
        return new RawSubject("Element")
        {
            Ref = r, TopLevelRef = tabRef, Name = name, ControlType = controlType, AutomationId = id,
            // the page's id count; an element inside a shadow root has an id unique only there: never matched by id
            InShadow = Bool(el["inShadow"]) == true,
            IdCount = id != null && Bool(el["inShadow"]) != true && Num(el["idCount"]) is { } ic and (1 or 2) ? (int)ic : null,
            Path = PathStepInfo.Render(steps), Url = url,
            HasContentNames = hasContent, LabelOnlyName = hasContent ? labelName : null, LabelOnlyPath = hasContent ? labelPath : null,
        };
    }

    /// <summary>W1 <c>uniqueness</c> as the content script counted it in the page (<c>{automationId?, name?, path?}</c>,
    /// whole numbers, capped at 2); anything else is dropped.</summary>
    internal static JsonObject? Uniqueness(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        int? Count(string key) => Num(o[key]) is { } v && v >= 1 ? (int)Math.Min(v, ReplayFacts.Cap) : null;
        return ReplayFacts.Uniqueness(Count("automationId"), Count("name"), Count("path"));
    }

    /// <summary>The page's counts as recorded: the name count only when the name it counted is the one the record keeps
    /// whatever the value window does (a label name; a content name may be dropped by the privacy filter); scope
    /// <c>page</c>.</summary>
    private static JsonObject? PageUniqueness(JsonNode? n, RawSubject element)
    {
        var u = Uniqueness(n);
        if (u == null) return null;
        if (element.Name == null || element.HasContentNames) u.Remove("name");
        if (u.Count == 0) return null;
        u["scope"] = "page";
        return u;
    }

    /// <summary>W2 <c>target</c> as the content script read it from the DOM (<c>{enabled, offscreen, readOnly?,
    /// patterns}</c>); malformed = dropped, unknown pattern names are left out.</summary>
    internal static JsonObject? Target(JsonNode? n)
    {
        if (n is not JsonObject o || Bool(o["enabled"]) is not { } enabled) return null;
        var offscreen = Bool(o["offscreen"]);
        var patterns = o["patterns"] is JsonArray a
            ? a.Take(10).Select(p => Str(p, 20)).OfType<string>().Where(ReplayFacts.PatternNames.Contains)
            : [];
        return ReplayFacts.Target(enabled, offscreen, Bool(o["readOnly"]), patterns);
    }

    private static bool? Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    /// <summary>Tabs are keyed by browser kind as well as pid: when the host could not find the browser process (pid 0),
    /// Chrome's tab 5 and Edge's tab 5 must still differ. (Fusion with the hook's click needs the real pid.)</summary>
    private string TabRef(BrowserClient client, long tab)
    {
        lock (_lock)
        {
            if (_tabs.TryGetValue((client.Exe, client.Pid, tab), out var r)) return r;
            if (_tabs.Count > 10_000) _tabs.Clear();
            return _tabs[(client.Exe, client.Pid, tab)] = $"t{++_t}";
        }
    }

    /// <summary>A synthetic negative "window handle" per browser tab for the ref registry's dialog refs.</summary>
    private long DialogKey(BrowserClient client, long tab)
    {
        lock (_lock)
        {
            if (_dialogKeys.TryGetValue((client.Exe, client.Pid, tab), out var k)) return k;
            if (_dialogKeys.Count > 10_000) _dialogKeys.Clear();
            return _dialogKeys[(client.Exe, client.Pid, tab)] = --_dialogKey; // distinct, negative: never a real handle
        }
    }

    /// <summary>The event's time: the page's wall-clock stamp, unless it is in the future (then now) or older than
    /// <see cref="MaxAge"/> (then now, and the event is marked).</summary>
    internal static (DateTimeOffset time, bool late) TimeOf(JsonNode? t, DateTimeOffset now)
    {
        if (t is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.Number
            || !double.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ms)
            || ms < 0 || ms > 253402300799000) return (now, true);
        var time = DateTimeOffset.FromUnixTimeMilliseconds((long)ms).AddTicks((long)((ms - Math.Floor(ms)) * TimeSpan.TicksPerMillisecond)).ToOffset(now.Offset);
        if (time > now) return (now, false);
        if (now - time > MaxAge) return (now, true);
        return (time, false);
    }

    /// <summary>The UI Automation control type Chromium exposes for an ARIA role, so DOM paths read like desktop paths.</summary>
    public static string ControlTypeOf(string? role) => role switch
    {
        "button" or "switch" => "Button",
        "link" => "Hyperlink",
        "textbox" or "searchbox" => "Edit",
        "checkbox" => "CheckBox",
        "radio" => "RadioButton",
        "combobox" => "ComboBox",
        "listbox" or "list" => "List",
        "option" or "listitem" => "ListItem",
        "menu" => "Menu",
        "menubar" => "MenuBar",
        "menuitem" or "menuitemcheckbox" or "menuitemradio" => "MenuItem",
        "tab" => "TabItem",
        "tablist" => "Tab",
        "tabpanel" => "Pane",
        "dialog" or "alertdialog" => "Window",
        "table" => "Table",
        "grid" or "treegrid" => "DataGrid",
        "row" or "cell" or "gridcell" => "DataItem",
        "columnheader" or "rowheader" => "HeaderItem",
        "heading" => "Text",
        "img" => "Image",
        "spinbutton" => "Spinner",
        "slider" => "Slider",
        "progressbar" => "ProgressBar",
        "tree" => "Tree",
        "treeitem" => "TreeItem",
        "toolbar" => "ToolBar",
        "separator" => "Separator",
        "document" => "Document",
        "main" or "navigation" or "banner" or "contentinfo" or "complementary" or "region" or "form" or "search" or "group"
            or "alert" or "status" or "log" or "article" or "section" => "Group",
        _ => "Custom",
    };

    private static string? Str(JsonNode? n, int max)
    {
        if (n is not JsonValue v || !v.TryGetValue<string>(out var s)) return null;
        s = s.Trim();
        if (s.Length == 0) return max == MaxText ? "" : null;
        return s.Length > max ? s[..max] : s;
    }

    /// <summary>A whole number (parsed JSON or built in code), else null.</summary>
    private static long? Num(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number
        && double.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d)
        && d == Math.Floor(d) && Math.Abs(d) < 1e15 ? (long)d : null;
}
