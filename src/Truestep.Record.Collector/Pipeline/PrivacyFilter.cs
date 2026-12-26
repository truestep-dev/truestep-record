using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.FSharp.Collections;
using Microsoft.FSharp.Core;
using Truestep.Record.Browser;
using Truestep.Record.Schema;

namespace Truestep.Record.Collector.Pipeline;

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

    /// <summary>Web sites whose browser-probe events are recorded (<c>--allow-domain</c>). Browser events are gated by
    /// this list, not by <see cref="AllowedApps"/> (the deny list still applies). Empty by default.</summary>
    public DomainList AllowedDomains { get; init; } = DomainList.None;

    /// <summary>The user's time-boxed value permission: while it is active at an event's time, values in every allowed
    /// application, and page text and field values from the browser probe, are kept as text by the value rule
    /// (<see cref="ValueText"/>; never for password fields). Null = never.</summary>
    public IValuePermission? ValuePermission { get; init; }

    /// <summary>Raw titles of AI-chat tabs (in memory, from the browser probe): a browser window showing one is
    /// recorded with the site's name outside the value window. Null = only the title markers.</summary>
    public Sources.Lineage.AiTabTitles? AiTabTitles { get; init; }

    /// <summary>Whether the browser extension is connected for this browser (executable, pid; 0 = any), or its last
    /// connection dropped at most the given time before capture (null checks the current time). While it is, a browser window title (or tab-strip item) that shows
    /// a page title the extension has not reported is recorded as the browser's name (<see cref="PrivacyFilter.BrowserTitles"/>).
    /// Null = never (titles as read).</summary>
    public Func<string, int, TimeSpan, DateTimeOffset?, bool>? BrowserConnected { get; init; }

    /// <summary>Events: how long after the extension's last connection dropped it still counts as connected (the
    /// events held then: ordering hold and title wait).</summary>
    public static readonly TimeSpan EventGrace = PipelineOptions.DefaultReorderHold + FusionStage.DefaultTitleWait;

    /// <summary>The element table: how long after the extension's last connection dropped it still counts as connected
    /// (the table is saved every minute).</summary>
    public static readonly TimeSpan TableGrace = TimeSpan.FromMinutes(3);

    /// <summary>Applications whose values are never kept, even in the value window (OUTLOOK.EXE by default; also
    /// browsers: a browser here gets no page text from the probe).</summary>
    public HashSet<string> ValueDenyApps { get; init; } = new(StringComparer.OrdinalIgnoreCase) { "OUTLOOK.EXE" };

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

    /// <summary>Whether the event last returned by <see cref="Apply"/> holds data kept only because of the value window
    /// (a value as text, page text, or — for the browser probe — names that may come from page content). The store
    /// flags such rows (<c>has_values</c>) for the shorter value retention.</summary>
    public bool LastHadWindowData { get; private set; }

    /// <summary>Whether a value of this event would be written as text because of the value window (the rule
    /// <see cref="Apply"/> uses: an allowed application not on the value deny list and not an <c>--allow-values</c> one,
    /// a browser's values only from the browser probe, the window on at the event's time). <see cref="ValueSettle"/>
    /// holds such values until they are settled.</summary>
    public bool KeepsValueText(FusedEvent f)
    {
        var e = f.Event;
        if (e.App == null || Options.ValuePermission?.IsActive(e.Time) != true) return false;
        bool browser = e.Source == SourceNames.Browser || f.Sources.Contains(SourceNames.Browser);
        var exe = Path.GetFileName(e.App.Exe.Replace('\\', '/'));
        if (Options.ValueDenyApps.Contains(exe)) return false;
        return browser || !Options.ValueApps.Contains(exe) && !Sources.Desktop.ValuePolicy.IsBrowser(exe);
    }

    /// <summary>Returns the filtered event, or null when it must not be recorded.</summary>
    public FusedEvent? Apply(FusedEvent f)
    {
        var e = f.Event;
        // browser-probe events (alone or fused with the input hook's click) are gated by the domain list
        bool browser = e.Source == SourceNames.Browser || f.Sources.Contains(SourceNames.Browser);
        RawApp? app = null;
        if (e.App != null)
        {
            var exe = Path.GetFileName(e.App.Exe.Replace('\\', '/'));
            bool allowed = browser
                ? !Options.DeniedApps.Contains(exe) && Options.AllowedDomains.AllowsUrl(e.Subject.Url)
                : Options.AllowsApp(exe);
            if (!allowed) { Dropped++; return null; }
            app = e.App with { Exe = exe, Title = Text(e.App.Title) };
        }
        else if (e.Source is not (SourceNames.Recorder or SourceNames.Session) && !IsLineageFact(e) && !IsFileAllowed(e))
        {
            // app-less events are system facts (session, recording); file events need an allowed folder
            Dropped++;
            return null;
        }
        if (e.Subject.Kind == "File" && !IsFileAllowed(e)) { Dropped++; return null; }

        // a desktop event of a browser window while the extension is connected: a title it has not reported is recorded
        // as the browser's name (also a title the catalog filled into the path after fusion)
        if (!browser && app != null && Sources.Desktop.ValuePolicy.IsBrowser(app.Exe)
            && Options.BrowserConnected?.Invoke(app.Exe, app.Pid, PrivacyOptions.EventGrace, e.Time) == true)
        {
            e = BrowserTitles(e, app.Exe);
            app = app with { Title = Text(e.App!.Title) };
        }
        bool valueApp = app != null && Options.ValueApps.Contains(app.Exe);
        // a browser's values come from the browser probe only: a desktop source's value in a browser window (the
        // address bar, web content seen through UI Automation) is never kept as text, not even in the window
        bool window = app != null && !valueApp && !Options.ValueDenyApps.Contains(app.Exe) && !(!browser && Sources.Desktop.ValuePolicy.IsBrowser(app.Exe))
            && Options.ValuePermission?.IsActive(e.Time) == true;
        var values = valueApp ? ValueMode.Label : window ? ValueMode.Window : ValueMode.Masked;
        bool pageText = browser && app != null && !Options.ValueDenyApps.Contains(app.Exe) && Options.ValuePermission?.IsActive(e.Time) == true;
        var s = e.Subject;
        // names the browser probe took from page content while the window was on, but the window is not on at the
        // event's time (it ended in between): the subject without them
        if (browser && s.HasContentNames && !pageText) s = s with { Name = s.LabelOnlyName, Path = s.LabelOnlyPath };
        // AI chats (docs/lineage.md): the conversation's title and the messages shown are content. A desktop AI app's
        // title is always its name; an AI site's title, and the names of message elements, only inside the value window
        var aiTool = browser ? Sources.Lineage.ToolCatalog.OfUrl(e.Subject.Url) : Sources.Lineage.ToolCatalog.Of(app?.Exe);
        if (aiTool?.Role != "ai_chat") aiTool = null;
        // a desktop event in a browser window whose title is an AI chat tab's (the extension reported it) or names an AI
        // chat product: the title is the conversation's
        bool browserWindow = !browser && app != null && Sources.Desktop.ValuePolicy.IsBrowser(app.Exe);
        if (browserWindow && aiTool == null && AiSiteOfTitle(e.App!.Exe, e.App.Title ?? e.Subject.Name, e.App.Pid) is { } siteName)
            aiTool = new Sources.Lineage.ToolCatalog.Tool("", "ai_chat", siteName, false);
        bool aiWindow = browser ? pageText
            : app != null && !Options.ValueDenyApps.Contains(app.Exe) && Options.ValuePermission?.IsActive(e.Time) == true;
        bool gateAiNames = aiTool != null && !browser && !browserWindow && !aiWindow;
        // a desktop event in a browser outside the value window: the titles of AI chat tabs the extension reported are
        // replaced by the site's name in every name and title (tab strip, root pane, other windows), not only the window's
        string? aiScrub = browserWindow && !aiWindow && Options.AiTabTitles is { } titles ? titles.StoreKey(app!.Exe, app.Pid)
            // the shell names other applications' windows (taskbar buttons, the Alt+Tab switcher): every browser's AI tab titles
            : !browser && Options.AiTabTitles != null && IsShell(app?.Exe) ? Sources.Lineage.AiTabTitles.AnyBrowser : null;
        if (aiScrub != null && aiTool == null) app = app! with { Title = Text(e.App!.Title, aiScrub) };
        // an item of the browser's address-bar dropdown: history, open tabs and search suggestions (what was typed)
        bool omnibox = !browser && s.Kind == "Element" && IsOmniboxPopup(app?.Exe, s.ClassName);
        if (omnibox) s = s with { Name = null };
        var after = e.After;
        var before = e.Before;
        if (omnibox && e.Verb == "name_change")
        {
            if (after is RawValue.Label) after = RawValue.NotReadValue;
            if (before is RawValue.Label) before = RawValue.NotReadValue;
        }
        if (aiTool != null && (!browser && !browserWindow || !aiWindow))
        {
            if (app != null) app = app with { Title = aiTool.Name };
            if (s.Kind is "Window" or "Dialog") s = s with { Name = aiTool.Name };
            if (e.Verb == "title_change" && after is RawValue.Label) after = new RawValue.Label(aiTool.Name);
        }
        if (gateAiNames && s.Kind == "Element")
        {
            s = s with { Name = AiAppName(s.ControlType, s.Name) };
            // a name change of a message element: its new name is content too
            if (e.Verb == "name_change" && after is RawValue.Label && AiAppName(s.ControlType, "x") == null) after = RawValue.NotReadValue;
            if (e.Verb == "name_change" && e.Before is RawValue.Label && AiAppName(s.ControlType, "x") == null) before = RawValue.NotReadValue;
        }
        var filtered = e with
        {
            App = app,
            // AutomationIds and class names are labels too: Chromium's AutomationIds are DOM ids, which can carry e-mail
            // addresses or account numbers
            Subject = s with
            {
                Name = Text(s.Name, aiScrub), AutomationId = Text(DomId(app?.Exe, s.AutomationId)), ClassName = Text(s.ClassName),
                Path = s.Kind == "Element" ? ElementPathOf(s.Path, app?.Exe, gateAiNames, omnibox, aiScrub) : PathOf(s.Path), Url = browser ? PageUrl(s.Url) : UrlOf(s.Url),
                ConversationHash = AiHash.IsHash(s.ConversationHash) ? s.ConversationHash : null,
            },
            Before = browser ? PageValue(before, pageText) : Value(before, values, aiScrub),
            After = browser ? PageValue(after, pageText) : Value(after, values, aiScrub),
            Payload = AiPromptPayload(e.Payload, browser ? pageText : window, browser ? null : app?.Exe) ?? CaptureTitles(Payload(e.Payload), e.Time),
        };
        // a browser event mapped with content names is flagged even when they were dropped here: the element table
        // entry the probe registered may hold them
        LastHadWindowData = browser ? pageText || e.Subject.HasContentNames
            : (values == ValueMode.Window && (filtered.Before is RawValue.Plain || filtered.After is RawValue.Plain)) || filtered.Payload?["promptText"] is JsonObject
              || (aiTool != null && aiWindow && s.Kind == "Element") // message names of an AI app kept in the window
              || (browserWindow && aiTool != null && aiWindow) // an AI chat tab's title kept in the window
              || (browserWindow && aiWindow && (HasAiTabTitle(app!.Exe, filtered.App?.Title, app.Pid) || HasAiTabTitle(app.Exe, filtered.Subject.Name, app.Pid) || PathHasAiTabTitle(app.Exe, filtered.Subject.Path, app.Pid)));
        return f with { Event = filtered };
    }

    /// <summary>
    /// A desktop event of a browser window (<paramref name="exe"/>) with every window title the browser extension has not
    /// reported replaced by the browser's name: the application's title, a window's or dialog's name, a title change,
    /// tab-strip items (<c>TabItem</c>) and path steps named like a browser window ("… - Microsoft Edge") or like a tab.
    /// Window titles, tab-strip names and root pane or document names are checked even without a browser suffix.
    /// A distinct dialog caption such as "Save As" stays. Raw texts are compared before redaction.
    /// </summary>
    internal RawEvent BrowserTitles(RawEvent e, string exe)
    {
        string? N(string? title, bool isTitle) => NeutralTitle(exe, title, isTitle, e.App?.Pid ?? 0);
        bool MatchesWindowTitle(string? name) => name != null && name == e.App?.Title;
        var s = e.Subject;
        bool tabItem = s.ControlType == "TabItem";
        s = s with { Name = N(s.Name, s.Kind == "Window" || tabItem || MatchesWindowTitle(s.Name)) };
        if (s.Path != null && ElementPath.tryParse(s.Path) is { } parsed)
        {
            bool changed = false;
            var steps = parsed.Value.Select((st, index) =>
            {
                var name = st.name?.Value;
                var n = N(name, st.controlType == "TabItem" || IsBrowserRoot(index, st.controlType) || MatchesWindowTitle(name));
                if (n == name) return st;
                changed = true;
                return new PathStep(st.controlType, st.automationId, FSharpOption<string>.Some(n!), st.className, st.index);
            }).ToList();
            if (changed) s = s with { Path = ElementPath.render(ListModule.OfSeq(steps)) };
        }
        bool titleChange = e.Verb == "title_change" || tabItem && e.Verb == "name_change";
        RawValue? V(RawValue? v) => titleChange && v is RawValue.Label label ? new RawValue.Label(N(label.Text, true)!) : v;
        return e with
        {
            App = e.App is { } a ? a with { Title = N(a.Title, true) } : null,
            Subject = s,
            Before = V(e.Before),
            After = V(e.After),
        };
    }

    /// <summary>The Windows shell (explorer.exe): its taskbar and task switcher name other applications' windows.</summary>
    internal static bool IsShell(string? exe) => string.Equals(exe, "explorer.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>The title of a window an on-demand capture reads: a browser window showing an AI chat (a tab title the
    /// recorder knows, or a product named in the title) is the site's name; AI tab titles elsewhere in it are replaced
    /// (<see cref="Text"/>).</summary>
    internal string CaptureTitle(string exe, string title, int pid = 0) =>
        Sources.Desktop.ValuePolicy.IsBrowser(exe) && AiSiteOfTitle(exe, title, pid) is { } site ? site
        : Text(title, Sources.Desktop.ValuePolicy.IsBrowser(exe) ? Options.AiTabTitles?.StoreKey(exe, pid) : null)!;

    /// <summary>A browser window title or tab-strip item of the element table: the browser's
    /// name when the extension is (or was a few minutes ago) connected and has not reported it (<see cref="BrowserTitles"/>).</summary>
    internal string? TableTitle(string exe, string? text, bool isTitle, int pid) =>
        Options.BrowserConnected?.Invoke(exe, pid, PrivacyOptions.TableGrace, null) == true ? NeutralTitle(exe, text, isTitle, pid) : text;

    private string? NeutralTitle(string exe, string? text, bool isTitle, int pid) =>
        !string.IsNullOrWhiteSpace(text) && (isTitle || Sources.Lineage.AiTabTitles.HasBrowserSuffix(text))
            && Options.AiTabTitles?.IsReported(exe, text, pid) != true ? FusionStage.BrowserName(exe) : text;

    internal static bool IsBrowserRoot(int index, string controlType) => index == 0 && controlType is "Window" or "Pane" or "Document";

    /// <summary>The site's name when a browser window title shows an AI chat: a tab title the extension reported
    /// (<see cref="PrivacyOptions.AiTabTitles"/>), else a product named in the title.</summary>
    internal string? AiSiteOfTitle(string? browserExe, string? title, int pid = 0) =>
        Options.AiTabTitles?.SiteOf(browserExe, title, pid) ?? AiTitleMarker(title);

    /// <summary>AI chat products named in window titles ("… - ChatGPT", "Claude", "Gemini", "Copilot"): without the
    /// browser extension, the only way to recognise an AI chat page's window (a site whose title has none of them is not
    /// recognised).</summary>
    private static readonly string[] AiTitleMarkers = ["ChatGPT", "Claude", "Gemini", "Copilot"];

    internal static string? AiTitleMarker(string? title) =>
        title == null ? null : AiTitleMarkers.FirstOrDefault(m => title.Contains(m, StringComparison.Ordinal));

    /// <summary>A screen capture's windows: a browser window whose title names an AI chat, or an AI app, shows its
    /// conversation's title: outside the value window only the product's name.</summary>
    private JsonObject? CaptureTitles(JsonObject? payload, DateTimeOffset t)
    {
        if (payload?["kind"] is not JsonValue k || (string?)k != "ScreenCapture" || payload["captured"] is not JsonArray captured) return payload;
        if (Options.ValuePermission?.IsActive(t) == true) return payload;
        foreach (var c in captured.OfType<JsonObject>())
        {
            var exe = (string?)c["exe"];
            var title = (string?)c["title"];
            if (title == null || exe == null) continue;
            if (Sources.Lineage.ToolCatalog.Of(exe) is { Role: "ai_chat" } app) c["title"] = app.Name;
            else if (Sources.Desktop.ValuePolicy.IsBrowser(exe) && AiSiteOfTitle(exe, title) is { } site) c["title"] = site;
            else if (Sources.Desktop.ValuePolicy.IsBrowser(exe) && Options.AiTabTitles is { } ai) c["title"] = ai.Scrub(exe, title);
        }
        return payload;
    }

    /// <summary>App-less lineage facts (docs/lineage.md): a screen capture, and the clipboard change of a capture / OCR
    /// tool or the clipboard history (or an image without an owner, after PrintScreen). Their sources leave out the
    /// application (it need not be allowed); they hold formats, a clipboard number and the capture's windows only.</summary>
    internal static bool IsLineageFact(RawEvent e)
    {
        if (e.Verb == "screen_capture") return true;
        if (e.Verb != "clipboard_update" || e.Payload is not { } p) return false;
        var owner = p["ownerExe"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        if (owner != null) return Sources.Lineage.ClipboardLineage.IsLineageTool(owner);
        return p["formats"] is JsonArray formats
            && Sources.Lineage.LineageState.IsBitmapFormats(formats.Select(x => x is JsonValue f && f.TryGetValue<string>(out var str) ? str : ""));
    }

    private bool IsFileAllowed(RawEvent e)
    {
        if (e.Subject.Kind != "File") return false;
        var p = e.Subject.Path;
        return p != null && Options.AllowedFolders.Any(f => IsUnder(p, f));
    }

    /// <summary>True when <paramref name="path"/> is <paramref name="folder"/> or inside it: the prefix must end at a
    /// separator, so C:\Users\bob does not contain C:\Users\bobby\x.</summary>
    internal static bool IsUnder(string path, string folder)
    {
        folder = folder.TrimEnd('\\', '/');
        return folder.Length > 0 && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
            && (path.Length == folder.Length || path[folder.Length] is '\\' or '/');
    }

    /// <summary><c>subject.path</c>: an element path (built from raw UI Automation names) or a file-system path.</summary>
    internal string? SubjectPath(string kind, string? p) => kind == "Element" ? ElementPathOf(p) : PathOf(p);

    /// <summary>A file-system path: the profile directory becomes "~", and every file / folder name segment is
    /// redacted like a label (a folder named after a customer's phone number or e-mail address is personal data).</summary>
    internal string? PathOf(string? p)
    {
        if (p == null) return null;
        return Cap(PathSegment().Replace(Tilde(p), m => Redact(m.Value)));
    }

    /// <summary>An element path ("/Pane[@AutomationId='form']/Edit[@Name='…']"): each step's Name goes through
    /// <see cref="Text"/>, exactly as in the element table (<see cref="RedactStep(PathStepInfo)"/>). A path that does not
    /// parse is redacted as a whole.</summary>
    internal string? ElementPathOf(string? p, string? exe = null, bool gateAiNames = false, bool dropLeafName = false, string? aiScrub = null)
    {
        if (p == null) return null;
        var steps = ElementPath.tryParse(p);
        if (steps == null) return dropLeafName ? null : Text(p, aiScrub);
        var list = steps.Value.ToList();
        // the element's own step (the last) without its name: an address-bar dropdown item
        if (dropLeafName && list.Count > 0 && list[^1] is { } leaf) list[^1] = new PathStep(leaf.controlType, leaf.automationId, null, leaf.className, leaf.index);
        return Cap(ElementPath.render(ListModule.OfSeq(list.Select(st => RedactSchemaStep(gateAiNames ? new PathStep(st.controlType, st.automationId, AiAppName(st.controlType, st.name?.Value) is { } n ? FSharpOption<string>.Some(n) : null, st.className, st.index) : st, exe, aiScrub)))));
    }

    /// <summary>Chromium's address-bar dropdown (Edge, Chrome): its rows (<c>OmniboxResultView</c> in an
    /// <c>OmniboxPopupViewViews</c> list) are named after history entries, open tabs and search suggestions — full URLs of
    /// any site and the text being typed. Their names are never recorded (the address bar itself,
    /// <c>OmniboxViewViews</c>, keeps its label "Address and search bar").</summary>
    internal static bool IsOmniboxPopup(string? exe, string? className) => DomIds.IsChromium(exe) && IsOmniboxPopupClass(className);

    /// <summary>The class-name part of <see cref="IsOmniboxPopup"/> (the caller knows the window is a browser's).</summary>
    internal static bool IsOmniboxPopupClass(string? className) =>
        className != null && className.StartsWith("Omnibox", StringComparison.Ordinal) && className != "OmniboxViewViews";

    /// <summary>An element of <paramref name="exe"/> whose description is in or below the address-bar dropdown.</summary>
    internal static bool InOmniboxPopup(string? exe, string? className, IEnumerable<PathStepInfo>? path) =>
        DomIds.IsChromium(exe) && (IsOmniboxPopupClass(className) || path?.Any(p => IsOmniboxPopupClass(p.ClassName)) == true);

    /// <summary>A path step as recorded: its Name, AutomationId and class name redacted and capped like any label
    /// (in Chromium browsers, a data-like DOM id dropped: <see cref="DomId"/>).</summary>
    /// <summary>Control types whose names are UI labels in an AI chat app (buttons, menus, tabs); every other element's
    /// name there may be a message (text, list items, groups of the conversation) and is dropped outside the value window.</summary>
    private static readonly HashSet<string> AiLabelTypes = new(StringComparer.Ordinal)
    {
        "Button", "SplitButton", "MenuItem", "Menu", "MenuBar", "TabItem", "Tab", "ToolBar", "TitleBar", "CheckBox", "RadioButton", "ComboBox", "Window",
    };

    /// <summary>The name of an element of an AI chat app as recorded outside the value window: labels only.</summary>
    internal static string? AiAppName(string? controlType, string? name) => controlType != null && AiLabelTypes.Contains(controlType) ? name : null;

    /// <summary>An element-table path step of <paramref name="exe"/>: in an AI chat app, the names of message elements are
    /// dropped (the table is not time-boxed; docs/lineage.md).</summary>
    internal PathStepInfo RedactAiStep(PathStepInfo s, string exe, string? aiScrub = null) =>
        Sources.Lineage.ToolCatalog.IsAiChatApp(exe) ? RedactStep(s with { Name = AiAppName(s.ControlType, s.Name) }, exe)
        // a browser: AI chat tab titles in names are replaced (the element table is not time-boxed)
        : RedactStep(s, exe, aiScrub ?? (Sources.Desktop.ValuePolicy.IsBrowser(exe) ? exe : IsShell(exe) ? Sources.Lineage.AiTabTitles.AnyBrowser : null));

    internal PathStepInfo RedactStep(PathStepInfo s, string? exe = null, string? aiScrub = null) =>
        s with { Name = Text(s.Name, aiScrub), AutomationId = Text(DomId(exe, s.AutomationId)), ClassName = Text(s.ClassName) };

    /// <summary>An AutomationId of <paramref name="exe"/>: in chrome.exe / msedge.exe it is a DOM id, kept only when it
    /// looks hand-written (the browser probe's rule, <see cref="DomIds.Stable"/>): <c>o48213</c> is a record key.</summary>
    internal static string? DomId(string? exe, string? automationId) =>
        DomIds.IsChromium(exe) ? DomIds.Stable(automationId) : automationId;

    private PathStep RedactSchemaStep(PathStep s, string? exe, string? aiScrub = null) =>
        new(s.controlType, Label(DomId(exe, s.automationId?.Value) is { } id ? FSharpOption<string>.Some(id) : null), Label(s.name, aiScrub), Label(s.className), s.index);

    private FSharpOption<string> Label(FSharpOption<string>? v, string? aiScrub = null) =>
        Text(v?.Value, aiScrub) is { Length: > 0 } t ? FSharpOption<string>.Some(t) : FSharpOption<string>.None;

    /// <summary>Scheme + host + path only: query strings and fragments often carry personal data.</summary>
    private string? UrlOf(string? url)
    {
        if (url == null) return null;
        return Uri.TryCreate(url, UriKind.Absolute, out var u) ? Cap(u.GetLeftPart(UriPartial.Path)) : null;
    }

    /// <summary>A label (title, name, dialog text, …) as recorded: the profile directory written as "~", URLs reduced,
    /// patterns redacted, length capped. <paramref name="aiScrub"/>: the browser whose AI chat tab titles are replaced
    /// by the site's name (<see cref="Sources.Lineage.AiTabTitles.Scrub"/>), null = none.</summary>
    internal string? Text(string? s, string? aiScrub = null)
    {
        if (s == null) return null;
        // cut first (any UI Automation name can be huge): the label cap is far below it, so nothing kept is lost
        int max = Math.Max(UrlReducer.MaxLabelScan, Options.MaxTextLength + 1);
        if (s.Length > max) s = s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)];
        // AI tab titles are compared as the extension reported them (redacted, without the profile directory as "~"),
        // so they are replaced before the profile directory is
        var r = Redact(s);
        if (aiScrub != null && Options.AiTabTitles is { } ai) r = ai.Scrub(aiScrub, r);
        return Cap(Tilde(r));
    }

    /// <summary>A recorded label of a browser window still shows an AI chat tab's title (kept in the value window).</summary>
    private bool HasAiTabTitle(string exe, string? recorded, int pid) =>
        recorded != null && Options.AiTabTitles is { } ai && ai.Scrub(ai.StoreKey(exe, pid), recorded) != recorded;

    /// <summary>As <see cref="HasAiTabTitle"/> for an element path: any step's name.</summary>
    private bool PathHasAiTabTitle(string exe, string? path, int pid) =>
        path != null && ElementPath.tryParse(path) is { } steps && steps.Value.Any(st => HasAiTabTitle(exe, st.name?.Value, pid));

    private readonly Regex? _profile = ProfilePattern(options.UserProfile);

    /// <summary>Every occurrence of the profile directory (either separator, any case) becomes "~". A match must end
    /// at a boundary: C:\Users\bob does not match inside C:\Users\bobby or C:\Users\bob.smith.</summary>
    internal string Tilde(string s) => _profile == null ? s : _profile.Replace(s, "~");

    private static Regex? ProfilePattern(string? profile)
    {
        var dir = profile?.TrimEnd('\\', '/');
        if (string.IsNullOrEmpty(dir)) return null;
        var pattern = string.Join(@"[\\/]", dir.Split('\\', '/').Select(Regex.Escape));
        return new Regex(pattern + @"(?![\w-]|\.[\w-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private string Cap(string s) => s.Length <= Options.MaxTextLength ? s : s[..Options.MaxTextLength] + "…";

    internal static string Redact(string s)
    {
        // URLs first (their query strings may hold e-mail addresses or numbers): reduced like a page URL
        s = UrlReducer.ReduceUrlsIn(s);
        s = Email().Replace(s, "[email]");
        s = LongDigits().Replace(s, "[number]");
        return s;
    }

    /// <summary>Text only for value-allowlisted apps (redacted, capped); otherwise masked with a keyed hash.
    /// Password fields are always masked and never hashed.</summary>
    private enum ValueMode { Masked, Label, Window }

    /// <summary>A typed value kept as text during the user's value window (or in a capture that includes values):
    /// the profile directory as "~", e-mail addresses, payment-card-like numbers (13–19 digits, Luhn-valid) and
    /// My Number-like numbers (12 digits, valid check digit) masked, 200 characters. Other digit runs stay — order
    /// and invoice numbers are the point of recording values.</summary>
    internal string? ValueText(string? s) => s == null ? null : Cap(RedactValue(Tilde(s.Length > MaxScan ? s[..MaxScan] : s)));

    /// <summary>A value is cut to this many characters before it is scanned (then capped like any text).</summary>
    public const int MaxScan = 4096;

    /// <summary>The pattern part of <see cref="ValueText"/> (no profile rewrite, no cap): e-mail → [email], card-like
    /// → [card], My Number-like → [my-number]; and an e-mail address begun ("sato@", "sato@e", "sato@example.") →
    /// [email]. A number on its way to a card or My Number cannot be told from an order number and is kept (only settled
    /// values are text: <see cref="ValueSettle"/>). Public for other value sources (browser page text in the
    /// value window).</summary>
    public static string RedactValue(string s)
    {
        s = Email().Replace(s, "[email]");
        s = PartialEmail().Replace(s, "[email]");
        return DigitRun().Replace(s, m => MaskNumbersIn(m.Value));
    }

    /// <summary>
    /// Within one run of digits (separated by single spaces or hyphens), masks every whole-group part of 13–19 digits
    /// that is Luhn-valid as <c>[card]</c> and every whole-group part of 12 digits with a valid My Number check digit
    /// as <c>[my-number]</c> (cards first). A part must start at the run's start or after a separator and end at the
    /// run's end or before one — so "4111 1111 1111 1111 123" masks the card and keeps the CVC, while digits glued to
    /// other digits ("20261201004212345") are a single token, checked as a whole. The masked digits and the separators
    /// between them become one token; the other digits stay.
    /// </summary>
    internal static string MaskNumbersIn(string run)
    {
        var pos = new List<int>();
        for (int i = 0; i < run.Length; i++) if (char.IsAsciiDigit(run[i])) pos.Add(i);
        var digits = string.Concat(pos.Select(i => run[i]));
        var label = new byte[digits.Length]; // 0 = keep, 1 = card, 2 = my number
        // group boundaries: a part may start at a digit that begins a group and end at one that ends a group
        bool Starts(int d) => d == 0 || pos[d] - pos[d - 1] > 1;
        bool Ends(int d) => d == digits.Length - 1 || pos[d + 1] - pos[d] > 1;
        for (int len = 13; len <= 19 && len <= digits.Length; len++)
            for (int a = 0; a + len <= digits.Length; a++)
                if (Starts(a) && Ends(a + len - 1) && LuhnValid(digits.Substring(a, len)))
                    for (int k = a; k < a + len; k++) label[k] = 1;
        for (int a = 0; a + 12 <= digits.Length; a++)
            if (Starts(a) && Ends(a + 11) && MyNumberValid(digits.Substring(a, 12)))
                for (int k = a; k < a + 12; k++) if (label[k] == 0) label[k] = 2;
        if (label.All(l => l == 0)) return run;
        var sb = new StringBuilder();
        int d = 0;
        for (int i = 0; i < run.Length; i++)
        {
            if (!char.IsAsciiDigit(run[i]))
            {
                // a separator between two masked digits of the same kind is part of the token
                bool inside = d > 0 && d < label.Length && label[d - 1] != 0 && label[d - 1] == label[d];
                if (!inside) sb.Append(run[i]);
                continue;
            }
            var l = label[d];
            if (l == 0) sb.Append(run[i]);
            else if (d == 0 || label[d - 1] != l) sb.Append(l == 1 ? "[card]" : "[my-number]");
            d++;
        }
        return sb.ToString();
    }

    /// <summary>Luhn checksum (payment cards).</summary>
    internal static bool LuhnValid(string digits)
    {
        int sum = 0;
        bool dbl = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int d = digits[i] - '0';
            if (dbl) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
            dbl = !dbl;
        }
        return sum % 10 == 0;
    }

    /// <summary>Check digit of the Japanese individual number (My Number): 11 digits + check digit.</summary>
    internal static bool MyNumberValid(string digits)
    {
        if (digits.Length != 12) return false;
        int sum = 0;
        for (int n = 1; n <= 11; n++)
        {
            int p = digits[11 - n] - '0';
            int q = n <= 6 ? n + 1 : n - 5;
            sum += p * q;
        }
        int r = sum % 11;
        int check = r <= 1 ? 0 : 11 - r;
        return check == digits[11] - '0';
    }

    /// <summary>The start of an e-mail address (a complete one is matched by <see cref="Email"/> first): a local part of
    /// two or more characters, "@", and the letters of a domain typed so far ("sato@", "sato@e", "sato@example.") — not
    /// a package version ("react@18.3.1") or a count ("3@100円").</summary>
    [GeneratedRegex(@"(?<![A-Za-z0-9._%+-])[A-Za-z0-9._%+-]{2,}@[A-Za-z]*(?:\.[A-Za-z]*)*(?![A-Za-z0-9@._%+-])")]
    private static partial Regex PartialEmail();

    /// <summary>Digit runs, optionally separated by single spaces or hyphens (candidates for card / My Number).</summary>
    [GeneratedRegex(@"(?<![\d])\d(?:[- ]?\d){11,}(?![\d])")]
    private static partial Regex DigitRun();

    private RawValue? Value(RawValue? v, ValueMode mode, string? aiScrub = null) => v switch
    {
        RawValue.Label l => l with { Text = Text(l.Text, aiScrub) ?? "" },
        RawValue.Plain p when mode == ValueMode.Label && !p.IsPassword => p with { Text = Text(p.Text) ?? "" },
        RawValue.Plain p when mode == ValueMode.Window && !p.IsPassword => p with { Text = ValueText(p.Text) ?? "" },
        RawValue.Plain p => new RawValue.Masked(p.ValueType, p.Text.Length, p.IsPassword ? null : Hash(p.Text)),
        _ => v,
    };

    /// <summary>A browser-probe value: page text (<see cref="RawValue.Plain"/>: alert text, validation messages, field
    /// values, dialog messages) is kept as text only inside the value window, by the value rule (<see cref="ValueText"/>:
    /// order numbers stay, e-mail addresses, cards and My Numbers are masked, 200 characters), and never for sensitive
    /// fields; outside it only the fact remains (<c>NotRead</c>), not even a length. Fixed words (labels) are kept.</summary>
    private RawValue? PageValue(RawValue? v, bool pageText) => v switch
    {
        RawValue.Plain p when pageText && !p.IsPassword => new RawValue.Plain(ValueText(p.Text) ?? ""),
        RawValue.Plain or RawValue.Masked => RawValue.NotReadValue,
        _ => Value(v, ValueMode.Masked),
    };

    /// <summary>A page URL: origin + path with identifier segments templated (<see cref="UrlReducer"/>), capped.</summary>
    private string? PageUrl(string? url) => UrlReducer.Reduce(url) is { } u ? Cap(u) : null;

    /// <summary>Keyed hash (HMAC-SHA256, first 16 hex chars): lets a reader match equal values without the content.</summary>
    public string? Hash(string text)
    {
        if (Options.HashKey == null) return null;
        var mac = HMACSHA256.HashData(Options.HashKey, Encoding.UTF8.GetBytes(text));
        return "hmac:" + Convert.ToHexStringLower(mac.AsSpan(0, 8));
    }

    /// <summary>An <c>AiPrompt</c> payload, rebuilt from its known fields (null for any other payload): the prompt text
    /// only inside the value window at the event's time (by the value rule), else <c>NotRead</c>; a hash only when it
    /// has the shape of a keyed one; attachments with kind, name hash, size, modification time and clipboard sequence
    /// number only — never a name.</summary>
    internal JsonObject? AiPromptPayload(JsonObject? payload, bool pageText, string? desktopApp = null)
    {
        if (payload == null || payload["kind"] is not JsonValue k || !k.TryGetValue<string>(out var kind) || kind != "AiPrompt") return null;
        static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        // a whole, non-negative number (parsed JSON or built in code)
        static long? N(JsonNode? n) => n is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number
            && long.TryParse(v.ToJsonString(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var l) ? l : null;
        var promptKind = S(payload["promptKind"]);
        var o = new JsonObject
        {
            ["kind"] = "AiPrompt",
            ["site"] = desktopApp ?? (Uri.TryCreate(S(payload["site"]), UriKind.Absolute, out var site) ? site.GetLeftPart(UriPartial.Authority) : ""),
            ["promptKind"] = promptKind != null && Sources.Browser.BrowserEventMap.PromptKinds.Contains(promptKind) ? promptKind : "other",
        };
        if (S(payload["promptHash"]) is { } h && AiHash.IsHash(h)) o["promptHash"] = h;
        var text = payload["promptText"] is JsonObject t && S(t["kind"]) == "Text" ? S(t["text"]) : null;
        o["promptText"] = pageText && !string.IsNullOrEmpty(text) ? new JsonObject { ["kind"] = "Text", ["text"] = ValueText(text) } : "NotRead";
        var attachments = new JsonArray();
        if (payload["attachments"] is JsonArray list)
            foreach (var a in list.OfType<JsonObject>().Take(Sources.Browser.BrowserEventMap.MaxAttachments))
            {
                if (S(a["kind"]) is not { } ak || !Sources.Browser.BrowserEventMap.AttachmentKinds.Contains(ak)) continue;
                var x = new JsonObject { ["kind"] = ak };
                if (S(a["nameHash"]) is { } nh && AiHash.IsHash(nh)) x["nameHash"] = nh;
                if (N(a["size"]) is { } size) x["size"] = size;
                if (S(a["mtime"]) is { } mt && DateTimeOffset.TryParse(mt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _)) x["mtime"] = mt;
                if (N(a["clipSeq"]) is { } seq) x["clipSeq"] = seq;
                attachments.Add(x);
            }
        o["attachments"] = attachments;
        return o;
    }

    /// <summary>Every string of the payload, nested objects and arrays included, goes through <see cref="PayloadString"/>:
    /// sources put screen text, workbook / sheet names, paths and exception messages there.</summary>
    private JsonObject? Payload(JsonObject? payload)
    {
        if (payload == null) return null;
        var copy = (JsonObject)payload.DeepClone();
        Scrub(copy);
        return copy;
    }

    private void Scrub(JsonObject o)
    {
        foreach (var key in o.Select(kv => kv.Key).ToList())
            switch (o[key])
            {
                case JsonObject child: Scrub(child); break;
                case JsonArray arr: Scrub(arr, key); break;
                case JsonValue v when v.TryGetValue<string>(out var s): o[key] = PayloadString(key, s); break;
            }
    }

    private void Scrub(JsonArray a, string key)
    {
        for (int i = 0; i < a.Count; i++)
            switch (a[i])
            {
                case JsonObject child: Scrub(child); break;
                case JsonArray arr: Scrub(arr, key); break;
                case JsonValue v when v.TryGetValue<string>(out var s): a[i] = PayloadString(key, s); break;
            }
    }

    /// <summary>One payload string, by its key. Identifiers that truestep-record itself produces (window handles, refs, keyed
    /// hashes, keyboard layout ids, cell addresses, the payload kind) are kept as they are — the digit rule would
    /// otherwise turn "0x00A2F3C4" or "$A$1:$A$1048576" into "[number]". Executables become file names, paths go
    /// through <see cref="PathOf"/>, recorder diagnostics (<c>detail</c>, <c>error</c>: exception messages, COM
    /// moniker names) lose anything path-like, and every other string is treated as a label.</summary>
    internal string? PayloadString(string key, string s) => key switch
    {
        "kind" or "hwnd" or "ownerRef" or "hash" or "textHash" or "keyboardLayout" or "address" or "since" or "aiTurn" or "windowRef" or "elementRef" or "via" or "enabledAt" or "cursor" => s,
        "tool" => s == "PrintScreen" ? s : Path.GetFileName(s.Replace('\\', '/')),
        "exe" or "ownerExe" => Path.GetFileName(s.Replace('\\', '/')),
        "oldPath" => PathOf(s),
        "detail" or "error" => Diagnostic(ScrubPaths(s)),
        _ => Text(s),
    };

    /// <summary>A recorder diagnostic (source health detail, error): redacted like a label, except that error codes of
    /// the form <c>0x80010001</c> (HRESULTs: no personal data) survive the digit rule.</summary>
    internal string Diagnostic(string s)
    {
        var parts = HexCode().Split(Tilde(s)); // the capturing group keeps the codes at the odd indexes
        for (int i = 0; i < parts.Length; i += 2) parts[i] = Redact(parts[i]);
        return Cap(string.Concat(parts));
    }

    [GeneratedRegex(@"(\b0x[0-9A-Fa-f]{8}\b)")]
    private static partial Regex HexCode();

    /// <summary>Replaces anything path-like — drive paths (<c>C:\…</c>), UNC paths (<c>\\server\…</c>), <c>~\…</c>
    /// and <c>file:</c> URIs — by "[path]", up to the next quote, colon or line break. For free text that is not a
    /// path itself but may contain one (exception messages, source diagnostics, <c>tray.log</c>).</summary>
    public static string ScrubPaths(string s) => PathLike().Replace(s, "[path]");

    [GeneratedRegex(@"(?:\b[A-Za-z]:[\\/]|\\\\[^\\/\s]|(?<![\w~])~[\\/]|\bfile:/+(?:[A-Za-z]:)?)[^""'<>|:*?\r\n\t]*", RegexOptions.IgnoreCase)]
    private static partial Regex PathLike();

    [GeneratedRegex(@"[^\\/]+")]
    private static partial Regex PathSegment();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    /// <summary>Phone, account and card numbers: 7+ digits, optionally separated by '-' or spaces.</summary>
    [GeneratedRegex(@"(?<!\d)\d(?:[- ]?\d){6,}(?!\d)")]
    private static partial Regex LongDigits();
}
