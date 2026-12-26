using System.Text.Json.Nodes;
using System.Threading.Channels;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Desktop;
using Xunit;
using W = Truestep.Record.Collector.Sources.Desktop.WinEventMap;

namespace Truestep.Record.Collector.Tests;

/// <summary>The platform-independent half of the desktop sources: raw OS facts → schema 0.2 events.</summary>
public class DesktopLogicTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.FromHours(9));
    private static readonly RawApp App = new(3172, @"C:\Apps\SampleOrderApp.exe", "Order entry - SampleOrderApp", "Wpf");

    /// <summary>Encodes through the real privacy filter and encoder, and validates against the JSON Schema.</summary>
    private static List<JsonObject> Encode(params RawEvent[] events)
    {
        var p = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, HashKey = new byte[32] });
        var enc = new EventEncoder("rec-20261201-090000-7f3a");
        var outp = events.Select(e => enc.Encode(p.Apply(new FusedEvent(e, [e.Source, .. e.AlsoFrom], e.Count))!)).ToList();
        foreach (var o in outp) Assert.True(Repo.SchemaErrors(o) is { Count: 0 }, o.ToJsonString() + "\n" + string.Join("\n", Repo.SchemaErrors(o)));
        return outp;
    }

    [Theory]
    [InlineData(W.EVENT_SYSTEM_FOREGROUND, 0, true, false, false, "foreground")]
    [InlineData(W.EVENT_SYSTEM_DIALOGSTART, 0, true, false, false, "dialog_open")]
    [InlineData(W.EVENT_SYSTEM_DIALOGEND, 0, true, true, false, "dialog_close")]
    [InlineData(W.EVENT_OBJECT_SHOW, 0, true, false, false, "window_show")]
    [InlineData(W.EVENT_OBJECT_SHOW, 0, false, false, false, null)]     // child windows are not windows to report
    [InlineData(W.EVENT_OBJECT_SHOW, -4, true, false, false, null)]     // OBJID_CLIENT
    [InlineData(W.EVENT_OBJECT_HIDE, 0, true, true, false, "window_hide")]
    [InlineData(W.EVENT_OBJECT_HIDE, 0, true, false, false, null)]      // never seen: nothing to hide
    [InlineData(W.EVENT_OBJECT_DESTROY, 0, true, true, false, "window_destroy")]
    [InlineData(W.EVENT_OBJECT_FOCUS, -4, false, false, true, "focus")]
    [InlineData(W.EVENT_OBJECT_VALUECHANGE, -4, false, false, false, "value_change")]
    [InlineData(W.EVENT_OBJECT_NAMECHANGE, 0, true, true, false, "title_change")]
    [InlineData(W.EVENT_OBJECT_NAMECHANGE, -4, false, false, true, "name_change")]
    [InlineData(W.EVENT_OBJECT_NAMECHANGE, -4, false, false, false, null)] // background windows: noise
    [InlineData(W.EVENT_OBJECT_IME_SHOW, 0, false, false, false, "ime_show")]
    [InlineData(W.EVENT_OBJECT_IME_CHANGE, 0, false, false, false, "ime_change")]
    [InlineData(0x8004u, 0, true, true, true, null)]                       // EVENT_OBJECT_REORDER: not hooked
    public void WinEventsMapToSchemaVerbs(uint ev, int idObject, bool top, bool known, bool fgRoot, string? verb) =>
        Assert.Equal(verb, W.Verb(ev, idObject, 0, top, known, fgRoot));

    [Theory]
    [InlineData(7, "session_lock")]
    [InlineData(8, "session_unlock")]
    [InlineData(3, "remote_connect")]
    [InlineData(4, "remote_disconnect")]
    [InlineData(1, "console_connect")]
    [InlineData(2, "console_disconnect")]
    [InlineData(6, "logoff")]
    [InlineData(5, null)]
    [InlineData(9, null)]
    public void SessionNotificationsMapToSessionVerbs(int code, string? verb)
    {
        Assert.Equal(verb, SessionMap.Wts(code));
        if (verb != null) Assert.True(Truestep.Record.Schema.Verbs.session.Contains(verb));
    }

    [Fact]
    public void PowerBroadcastsMapToSessionVerbs()
    {
        Assert.Equal("power_suspend", SessionMap.Power(0x4));
        Assert.Equal("power_resume", SessionMap.Power(0x12));
        Assert.Null(SessionMap.Power(0x7));  // PBT_APMRESUMESUSPEND duplicates the automatic resume
        Assert.Null(SessionMap.Power(0xA));
        var o = Encode(new RawEvent(SourceNames.Session, T0, "session_lock", new RawSubject("Session")) { Payload = DesktopEvents.SessionPayload(1) }).Single();
        Assert.Equal("system", (string?)o["actor"]);
        Assert.Equal(1, (int)o["payload"]!["sessionId"]!);
    }

    [Theory]
    [InlineData("HwndWrapper[App;;1]", null, "Wpf")]
    [InlineData("WindowsForms10.Window.8.app.0.1a2b3c_r6_ad1", null, "WinForms")]
    [InlineData("Chrome_WidgetWin_1", null, "Chromium")]
    [InlineData("ThunderRT6FormDC", null, "Vb6")]
    [InlineData("TForm1", null, "Delphi")]
    [InlineData("SunAwtFrame", null, "Java")]
    [InlineData("XLMAIN", null, "Office")]
    [InlineData("ApplicationFrameWindow", null, "Uwp")]
    [InlineData("#32770", null, "Win32")]
    [InlineData("Notepad", null, "Win32")]
    [InlineData("Notepad", "WPF", "Wpf")]
    [InlineData("", null, "Unknown")]
    public void AppTechnologyIsASchemaAppTech(string cls, string? framework, string tech)
    {
        Assert.Equal(tech, AppTechMap.Classify(cls, framework));
        Assert.Contains(tech, Reflection.FSharpCases<Truestep.Record.Schema.AppTech>());
    }

    [Fact]
    public void UiaPropertiesMapToElementVerbsAndStateLabels()
    {
        Assert.Equal(("value_change", "Value"), UiaEventMap.Property(UiaIds.ValueValue));
        Assert.Equal(("itemstatus_change", "ItemStatus"), UiaEventMap.Property(UiaIds.ItemStatus));
        Assert.Equal(("toggle_change", "ToggleState"), UiaEventMap.Property(UiaIds.ToggleState));
        Assert.Equal(("expand_change", "ExpandCollapseState"), UiaEventMap.Property(UiaIds.ExpandCollapseState));
        Assert.Equal(("selection_change", "IsSelected"), UiaEventMap.Property(UiaIds.SelectionItemIsSelected));
        Assert.Equal(("enabled_change", "IsEnabled"), UiaEventMap.Property(UiaIds.IsEnabled));
        Assert.Null(UiaEventMap.Property(UiaIds.HelpText));
        Assert.Equal("on", UiaEventMap.StateLabel(UiaIds.ToggleState, 1));
        Assert.Equal("expanded", UiaEventMap.StateLabel(UiaIds.ExpandCollapseState, 1));
        Assert.Equal("selected", UiaEventMap.StateLabel(UiaIds.SelectionItemIsSelected, true));
        Assert.Equal("disabled", UiaEventMap.StateLabel(UiaIds.IsEnabled, false));
        Assert.Equal("入力エラー", UiaEventMap.StateLabel(UiaIds.ItemStatus, "入力エラー"));
        Assert.Equal("invoke", UiaEventMap.Automation(UiaIds.InvokeInvokedEvent));
        Assert.Equal("window_show", UiaEventMap.Automation(UiaIds.WindowOpenedEvent));
    }

    [Fact]
    public void PropertyTrackerDropsPeerCreationNoise()
    {
        var p = new PropertyChangeTracker(TimeSpan.FromSeconds(1));
        Assert.False(p.Accept("e1", UiaIds.ItemStatus, "", T0, out _));                 // first value = default
        Assert.True(p.Accept("e1", UiaIds.ItemStatus, "入力エラー", T0.AddSeconds(1), out var before));
        Assert.Equal("", before);
        Assert.False(p.Accept("e1", UiaIds.ItemStatus, "入力エラー", T0.AddSeconds(2), out _)); // unchanged
        Assert.True(p.Accept("e1", UiaIds.ItemStatus, "", T0.AddSeconds(3), out _));       // cleared: a change
        Assert.False(p.Accept("e2", UiaIds.IsEnabled, "enabled", T0, out _));
        Assert.True(p.Accept("e3", UiaIds.IsEnabled, "disabled", T0, out _));
        p.ChildAdded("e4", T0);
        Assert.False(p.Accept("e4", UiaIds.Name, "Row 7", T0.AddMilliseconds(200), out _)); // just created
        Assert.True(p.Accept("e4", UiaIds.Name, "Row 8", T0.AddSeconds(3), out _));
        Assert.Equal(4, p.Dropped);
    }

    [Theory]
    [InlineData(false, false, "notepad.exe", UiaIds.EditType, null, "off")]
    [InlineData(true, true, "notepad.exe", UiaIds.EditType, null, "password")]
    [InlineData(true, false, @"C:\Program Files\Microsoft Office\root\Office16\OUTLOOK.EXE", UiaIds.EditType, null, "deny-app")]
    [InlineData(true, false, "outlook.exe", UiaIds.EditType, null, "deny-app")]
    [InlineData(true, false, "app.exe", UiaIds.ComboBoxType, null, "combobox")]
    [InlineData(true, false, "app.exe", UiaIds.EditType, 1, "dropdown-open")]
    [InlineData(true, false, "app.exe", UiaIds.EditType, 2, "dropdown-open")]
    [InlineData(true, false, "app.exe", UiaIds.EditType, 0, null)]
    [InlineData(true, false, "app.exe", UiaIds.EditType, null, null)]
    public void ValuesAreReadOnlyWhenEnabledAndNeverForDangerousControls(bool read, bool password, string exe, int controlType, int? expand, string? reason) =>
        Assert.Equal(reason, new ValuePolicy(read).DenyReason(password, exe, controlType, expand));

    [Fact]
    public void ValueDenyListIsExtensibleAndDeniedValuesAreNotRead()
    {
        var p = new ValuePolicy(true, ["OUTLOOK.EXE", "crm.exe"]);
        Assert.Equal("deny-app", p.DenyReason(false, "CRM.exe", UiaIds.EditType, null));
        Assert.IsType<RawValue.NotRead>(ValuePolicy.ToRaw("deny-app", "secret"));
        Assert.IsType<RawValue.NotRead>(ValuePolicy.ToRaw(null, null));
        Assert.IsType<RawValue.Empty>(ValuePolicy.ToRaw(null, ""));
        Assert.Equal(new RawValue.Plain("12500"), ValuePolicy.ToRaw(null, "12500"));
    }

    [Fact]
    public void ReadValuesAreHashedWithTheInstallationKeyNeverPlainSha256()
    {
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var p = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" }, HashKey = key });
        var raw = new RawEvent(SourceNames.Uia, T0, "value_change", new RawSubject("Element") { Ref = "e1" }) { App = App, After = ValuePolicy.ToRaw(null, "abc") };
        var o = new EventEncoder("rec-x").Encode(p.Apply(new FusedEvent(raw, [raw.Source], 1))!);
        var hash = (string)o["after"]!["hash"]!;
        Assert.Equal(p.Hash("abc"), hash);
        Assert.DoesNotContain("ba7816bf", hash); // unkeyed SHA-256("abc") would start like this
        Assert.Equal(3, (int)o["after"]!["len"]!);
    }

    [Fact]
    public void DialogPayloadKeepsDirectButtonsAndTextsWithOwnerAndModality()
    {
        var children = new[]
        {
            new DialogChild(UiaIds.TextType, "Save this order?"), new DialogChild(UiaIds.ButtonType, "Yes"),
            new DialogChild(UiaIds.ButtonType, "No"), new DialogChild(UiaIds.ButtonType, "  "), new DialogChild(UiaIds.EditType, "typed text"),
            new DialogChild(UiaIds.TextType, null),
        };
        var p = DesktopEvents.DialogPayload("Confirm", "#32770", children, App, true);
        Assert.Equal("Dialog", (string?)p["kind"]);
        Assert.Equal(["Yes", "No"], p["buttons"]!.AsArray().Select(n => (string)n!));
        Assert.Equal(["Save this order?"], p["text"]!.AsArray().Select(n => (string)n!));  // edits are not dialog text
        Assert.Equal(3172, (int)p["owner"]!["pid"]!);
        Assert.True((bool)p["modal"]!);
        var many = Enumerable.Range(0, 100).Select(i => new DialogChild(UiaIds.ButtonType, $"b{i}"));
        Assert.Equal(DesktopEvents.MaxDialogItems, DesktopEvents.DialogPayload(null, null, many, null, null)["buttons"]!.AsArray().Count);
        var bare = DesktopEvents.DialogPayload(null, null, [], null, null);
        Assert.Equal(["kind", "buttons", "text"], bare.Select(kv => kv.Key));
    }

    [Fact]
    public void A32770WindowShowIsADialogOpenAndElementsInsideGetItsRef()
    {
        var refs = new RefRegistry();
        var main = DesktopEvents.Window(SourceNames.WinEvent, T0, "foreground", new WindowFact(0x10, "HwndWrapper[App]", "Order entry", App), refs);
        Assert.Equal(("Window", "w1"), (main.Subject.Kind, main.Subject.Ref));
        Assert.Null(main.Subject.TopLevelRef);
        Assert.Equal("0x10", (string?)main.Payload!["hwnd"]);

        var fact = new WindowFact(0x20, "#32770", "Confirm", App, OwnerHwnd: 0x10, OwnerDisabled: true);
        var show = DesktopEvents.Window(SourceNames.WinEvent, T0.AddMilliseconds(10), "window_show", fact, refs,
            [new DialogChild(UiaIds.ButtonType, "Yes"), new DialogChild(UiaIds.TextType, "Save?")], App);
        var start = DesktopEvents.Window(SourceNames.WinEvent, T0.AddMilliseconds(12), "dialog_open", fact, refs);
        Assert.Equal(("dialog_open", "Dialog", "d1"), (show.Verb, show.Subject.Kind, show.Subject.Ref));
        Assert.Equal("d1", start.Subject.Ref);                    // same dialog, same ref: fused downstream
        Assert.True(refs.DialogOpened("d1"));
        Assert.False(refs.DialogOpened("d1"));

        var button = new ElementInfo { Pid = 3172, RuntimeId = "42.1.7", ControlTypeId = UiaIds.ButtonType, Name = "Yes", FrameworkId = "Win32" };
        var subject = DesktopEvents.ElementSubject(button, refs, refs.TopLevel(0x20, refs.IsDialog(0x20)), App.Exe, "#32770", "Confirm");
        Assert.Equal(("e1", "d1", "Button", "Yes"), (subject.Ref, subject.TopLevelRef, subject.ControlType, subject.Name));
        var again = DesktopEvents.ElementSubject(new ElementInfo { Pid = 3172, RuntimeId = "42.1.7", ControlTypeId = UiaIds.ButtonType }, refs, "d1", App.Exe);
        Assert.Equal("e1", again.Ref);                             // the same element from another source

        var close = DesktopEvents.Window(SourceNames.WinEvent, T0.AddSeconds(1), "dialog_close", fact, refs);
        Assert.Equal("d1", close.Subject.Ref);
        Assert.True(refs.DialogClosed("d1"));
        Assert.False(refs.DialogClosed("d1"));                     // reported once

        var lines = Encode(main, show, start, close);
        Assert.Equal("Yes", (string?)lines[1]["payload"]!["buttons"]![0]);
        Assert.Equal("SampleOrderApp.exe", (string?)lines[1]["payload"]!["owner"]!["exe"]);
        Assert.True((bool)lines[1]["payload"]!["modal"]!);

        refs.Forget(0x20);                                          // destroyed; the handle may be reused
        Assert.Equal("w2", refs.TopLevel(0x20));
    }

    [Fact]
    public void AWindowThatTurnsOutToBeADialogGetsADialogRef()
    {
        var refs = new RefRegistry();
        Assert.Equal("w1", refs.TopLevel(0x30));
        Assert.Equal("d1", refs.TopLevel(0x30, dialog: true));
        Assert.Equal("d1", refs.TopLevel(0x30));
        Assert.True(refs.IsDialog(0x30));
    }

    [Fact]
    public void ElementsWithoutRuntimeIdAreIdentifiedByTheirDescription()
    {
        var refs = new RefRegistry();
        var a = new ElementInfo { Pid = 5, NativeHwnd = 0x99, ControlTypeId = UiaIds.EditType, Name = "Customer", MsaaRole = "editable text" };
        var b = new ElementInfo { Pid = 5, NativeHwnd = 0x99, ControlTypeId = UiaIds.EditType, Name = "Customer", MsaaRole = "editable text" };
        var c = new ElementInfo { Pid = 6, NativeHwnd = 0x99, ControlTypeId = UiaIds.EditType, Name = "Customer" };
        Assert.Equal(refs.Element(a), refs.Element(b));
        Assert.NotEqual(refs.Element(a), refs.Element(c));
    }

    [Fact]
    public void ElementEventsCarryPathAndEncodeToSchema()
    {
        var refs = new RefRegistry();
        var info = new ElementInfo { Pid = 3172, RuntimeId = "7.3172.1", ControlTypeId = UiaIds.EditType, AutomationId = "txtAmount", ClassName = "TextBox", FrameworkId = "WPF" };
        var s1 = DesktopEvents.ElementSubject(info, refs, "w7", App.Exe, "HwndWrapper[App]", "Order entry");
        Assert.Null(s1.Path);
        refs.SetPath(s1.Ref!, PathBuilder.Build([
            new AncestorFact(UiaIds.EditType, "txtAmount", null, "TextBox", 0),
            new AncestorFact(UiaIds.PaneType, "orderForm", null, null, 0),
            new AncestorFact(UiaIds.WindowType, null, "Order entry", null, 0x700),
        ], 0x700)!);
        var s2 = DesktopEvents.ElementSubject(info, refs, "w7", App.Exe);
        Assert.Equal("/Pane[@AutomationId='orderForm']/Edit[@AutomationId='txtAmount']", s2.Path);
        Assert.NotNull(refs.Describe(s2.Ref!)!.Path);               // a later description without a path keeps it

        var e = new RawEvent(SourceNames.Uia, T0, "itemstatus_change", s2)
        {
            App = App, Before = RawValue.EmptyValue, After = new RawValue.Label("Amount must be greater than 0"),
            Payload = DesktopEvents.ElementPayload("ItemStatus", "WPF"),
        };
        var o = Encode(e).Single();
        Assert.Equal("w7", (string?)o["subject"]!["topLevelRef"]);
        Assert.Equal("Amount must be greater than 0", (string?)o["after"]!["text"]);
        Assert.Equal("ItemStatus", (string?)o["payload"]!["property"]);
    }

    [Fact]
    public void PathsAreBuiltOneBasedBelowTheTopLevelOnly()
    {
        var chain = new[]
        {
            new AncestorFact(UiaIds.ButtonType, "", "Delete", "WindowsForms10.BUTTON", 0x0),
            new AncestorFact(UiaIds.PaneType, null, "", "WindowsForms10.Window", 0x0, Index: 2),
            new AncestorFact(UiaIds.PaneType, null, null, null, 0x0, Index: 0),
            new AncestorFact(UiaIds.WindowType, null, "Stock lookup", null, 0x500),
            new AncestorFact(UiaIds.PaneType, null, "Desktop", null, 0x10010),
        };
        var steps = PathBuilder.Build(chain, 0x500)!;
        Assert.Equal(3, steps.Count);                                // the window itself is not a step
        Assert.Equal("/Pane/Pane[2]/Button[@Name='Delete']", PathStepInfo.Render(steps));
        Assert.Null(steps[0].Index);                                 // index < 1 is dropped
        Assert.Equal(2, steps[1].Index);
        Assert.Null(steps[2].AutomationId);                          // empty strings count as absent
        Assert.Equal("WindowsForms10.BUTTON", steps[2].ClassName);
        Assert.Null(PathBuilder.Build(chain, 0x777));                // top level not reached: unknown
        Assert.Empty(PathBuilder.Build([new AncestorFact(UiaIds.WindowType, null, null, null, 0x500)], 0x500)!);
        Assert.Equal("/Edit[@Name='Customer''s note']", PathStepInfo.Render([new PathStepInfo("Edit", Name: "Customer's note")]));
        var parsed = Truestep.Record.Schema.ElementPath.tryParse(PathStepInfo.Render(steps));
        Assert.NotNull(parsed);
    }

    [Fact]
    public void ResponsivenessReportsTransitionsAndBacksOff()
    {
        var r = new ResponsivenessTracker(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5));
        Assert.Null(r.Observe(7, true, TimeSpan.FromMilliseconds(3), T0));
        Assert.False(r.IsSlow(7, T0));
        Assert.Equal("Slow", r.Observe(7, true, TimeSpan.FromMilliseconds(150), T0.AddSeconds(1)));
        Assert.True(r.IsSlow(7, T0.AddSeconds(2)));
        Assert.Equal("NotResponding", r.Observe(7, false, TimeSpan.FromMilliseconds(200), T0.AddSeconds(2)));
        Assert.Null(r.Observe(7, false, TimeSpan.FromMilliseconds(200), T0.AddSeconds(3)));
        Assert.Equal("Responsive", r.Observe(7, true, TimeSpan.FromMilliseconds(2), T0.AddSeconds(4)));
        Assert.True(r.IsSlow(7, T0.AddSeconds(6)));                  // back-off continues 5 s after the last slow ping
        Assert.False(r.IsSlow(7, T0.AddSeconds(8)));
        Assert.Equal(2, r.Skipped);
        var o = Encode(new RawEvent(SourceNames.Win32, T0, "app_responsiveness", new RawSubject("Process") { Name = "EXCEL.EXE" })
            { App = App, Payload = DesktopEvents.ResponsivenessPayload("NotResponding", 200) }).Single();
        Assert.Equal("NotResponding", (string?)o["payload"]!["state"]);
    }

    [Fact]
    public void InputClipboardImeAndWindowPayloadsValidate()
    {
        var subject = new RawSubject("Element") { Ref = "e1", TopLevelRef = "w1" };
        var lines = Encode(
            new RawEvent(SourceNames.Input, T0, "key", subject) { App = App, Payload = DesktopEvents.InputPayload(null), Count = 12 },
            new RawEvent(SourceNames.Input, T0.AddSeconds(1), "key", subject) { App = App, Payload = DesktopEvents.InputPayload("Enter") },
            new RawEvent(SourceNames.Input, T0.AddSeconds(2), "shortcut", subject) { App = App, Payload = DesktopEvents.InputPayload("Ctrl+S") },
            new RawEvent(SourceNames.Clipboard, T0.AddSeconds(3), "clipboard_update", new RawSubject("Clipboard"))
            {
                App = App,
                Payload = DesktopEvents.ClipboardPayload([DesktopEvents.ClipboardFormatName(13, null), DesktopEvents.ClipboardFormatName(0xC123, "HTML Format"), DesktopEvents.ClipboardFormatName(0xC200, null)],
                    5, "hmac:0011223344556677", @"C:\Program Files\Microsoft Office\EXCEL.EXE"),
            },
            new RawEvent(SourceNames.WinEvent, T0.AddSeconds(4), "ime_change", new RawSubject("Ime")) { App = App, Payload = DesktopEvents.ImePayload(unchecked((long)0xFFFFFFFF04110411), true, 9) },
            new RawEvent(SourceNames.WinEvent, T0.AddSeconds(5), "title_change", new RawSubject("Window") { Ref = "w1" }) { App = App, After = new RawValue.Label("memo.txt - Notepad"), Payload = DesktopEvents.WindowPayload(0xABC) });
        Assert.Equal(12, (int)lines[0]["count"]!);
        Assert.Null(lines[0]["payload"]!["keys"]);
        Assert.Equal("Enter", (string?)lines[1]["payload"]!["keys"]);
        Assert.Equal(["CF_UNICODETEXT", "HTML Format", "0xC200"], lines[3]["payload"]!["formats"]!.AsArray().Select(n => (string)n!));
        Assert.Equal("EXCEL.EXE", (string?)lines[3]["payload"]!["ownerExe"]);
        Assert.Equal("0x0411", (string?)lines[4]["payload"]!["keyboardLayout"]);
        Assert.Equal("0x9", (string?)lines[4]["payload"]!["conversionMode"]);
        Assert.Equal(["user", "user", "user"], lines.Take(3).Select(l => (string?)l["actor"]));
        Assert.Null(lines[1]["causedBy"]);
    }

    [Theory]
    [InlineData("file_created", @"C:\u\Documents\~$book.xlsx", false, false)]
    [InlineData("file_changed", @"C:\u\Downloads\a.pdf.crdownload", false, false)]
    [InlineData("file_created", @"C:\u\Documents\x.tmp", false, false)]
    [InlineData("file_changed", @"C:\u\Documents", true, false)]
    [InlineData("file_renamed", @"C:\u\Downloads\a.pdf", false, true)]       // finished download
    [InlineData("file_renamed", @"C:\u\Documents\abc.tmp", false, false)]
    [InlineData("file_changed", @"C:\u\Documents\book.xlsx", false, true)]
    [InlineData("file_deleted", @"C:\u\Documents\book.xlsx", false, true)]
    public void TemporaryFilesAndDirectoryChangesAreNotReported(string verb, string path, bool dir, bool report) =>
        Assert.Equal(report, FileRules.Report(verb, path, null, dir));

    [Fact]
    public async Task FileSystemSourceReportsChangesInAllowedFolders()
    {
        var dir = Path.Combine(Path.GetTempPath(), "truestep-record-fs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var src = new FileSystemSource(new DesktopOptions { Folders = [dir] });
            var ch = Channel.CreateUnbounded<RawEvent>();
            using var cts = new CancellationTokenSource();
            var run = src.RunAsync(ch.Writer, cts.Token);
            await Task.Delay(300);
            var file = Path.Combine(dir, "invoice.txt");
            await File.WriteAllTextAsync(file, "x");
            File.Move(file, Path.Combine(dir, "invoice-2026.txt"));
            await File.WriteAllTextAsync(Path.Combine(dir, "~$lock.tmp"), "x");
            var seen = new List<RawEvent>();
            var deadline = DateTime.UtcNow + Wait.Generous;
            while (DateTime.UtcNow < deadline && !seen.Any(e => e.Verb == "file_renamed"))
            {
                while (ch.Reader.TryRead(out var e)) seen.Add(e);
                await Task.Delay(50);
            }
            await cts.CancelAsync();
            await run;
            Assert.Contains(seen, e => e.Verb == "file_created" && e.Subject.Path == file);
            var renamed = seen.First(e => e.Verb == "file_renamed");
            Assert.Equal(file, (string?)renamed.Payload!["oldPath"]);
            Assert.DoesNotContain(seen, e => e.Subject.Path!.Contains("~$"));
            Assert.All(seen, e => Assert.Equal(SourceNames.FileSystem, e.Source));
            var p = new PrivacyFilter(new PrivacyOptions { AllowedFolders = [dir], UserProfile = null });
            Assert.NotNull(p.Apply(new FusedEvent(renamed, [renamed.Source], 1)));
            Assert.Equal(HealthState.Healthy, src.Health.State);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task FileSystemSourceWithoutFoldersIsDisabledNotSilent()
    {
        var src = new FileSystemSource(new DesktopOptions());
        await src.RunAsync(Channel.CreateUnbounded<RawEvent>().Writer, CancellationToken.None);
        Assert.Equal(HealthState.Disabled, src.Health.State);       // turned off by the user, not "cannot see"
        var missing = new FileSystemSource(new DesktopOptions { Folders = [Path.Combine(Path.GetTempPath(), "no-such-" + Guid.NewGuid().ToString("N"))] });
        await missing.RunAsync(Channel.CreateUnbounded<RawEvent>().Writer, CancellationToken.None);
        Assert.Equal(HealthState.Unavailable, missing.Health.State);
    }

    // ---- a click in a message box that closed on the release ----

    private static DialogHit OkHit(int style = 0x50010001) =>
        new(0x1B103C2, 3172, "Input error", 0x2A0400, 2, "Button", style, "&OK");

    [Fact]
    public void AClickInAMessageBoxThatClosedIsTheBoxsButton()
    {
        var hit = OkHit();
        Assert.True(DialogClicks.Applies(hit, topNow: 0x1F70168, dialogStillShown: false));    // the box is gone: the owner is under the point
        Assert.False(DialogClicks.Applies(hit, topNow: 0x1F70168, dialogStillShown: true));    // still there: UI Automation finds the button
        Assert.False(DialogClicks.Applies(hit, topNow: 0x1B103C2, dialogStillShown: false));
        Assert.False(DialogClicks.Applies(null, topNow: 0x1F70168, dialogStillShown: false));
        // the press opened another dialog (owned by this one) that now covers the point
        Assert.True(DialogClicks.Applies(hit, topNow: 0x3C0200, dialogStillShown: true, topOwnedByDialog: true));
        // the box is still the window under the point but closing (Information / Warning / Error play a sound):
        // UI Automation finds the list underneath, or nothing — the hook's button wins; the button itself agrees
        Assert.True(DialogClicks.Contradicts(hit, topNow: hit.Dialog, new ElementInfo { ControlTypeId = 50008, ControlType = "List", AutomationId = "lstUnder", Name = "under" }));
        Assert.True(DialogClicks.Contradicts(hit, topNow: hit.Dialog, null));
        Assert.False(DialogClicks.Contradicts(hit, topNow: hit.Dialog, new ElementInfo { ControlTypeId = UiaIds.ButtonType, ControlType = "Button", AutomationId = "2", Name = "OK" }));
        Assert.False(DialogClicks.Contradicts(hit, topNow: hit.Dialog, new ElementInfo { ControlTypeId = UiaIds.ButtonType, ControlType = "Button", AutomationId = "2" }));
        Assert.False(DialogClicks.Contradicts(hit, topNow: 0x1F70168, null));        // another window under the point: Applies decides
        Assert.False(DialogClicks.Contradicts(hit with { Control = 0, ControlClass = null }, topNow: hit.Dialog, null)); // no button seen

        var refs = new RefRegistry();
        var d = refs.TopLevel(0x1B103C2, dialog: true);
        // the button was seen by UI Automation while the box was open (focus): its RuntimeId is remembered by window
        var focused = new ElementInfo { Name = "OK", ControlTypeId = UiaIds.ButtonType, AutomationId = "2", ClassName = "Button", Pid = 3172, NativeHwnd = 0x2A0400, RuntimeId = "42.2753536" };
        var seen = DesktopEvents.ElementSubject(focused, refs, d, App.Exe, "#32770", "Input error");
        refs.Forget(0x1B103C2);                                                                 // destroyed before the click is attributed
        Assert.Null(refs.PeekTopLevel(0x1B103C2));
        Assert.Equal(d, refs.RecentTopLevel(0x1B103C2));

        var info = DialogClicks.Element(hit)!;
        info.RuntimeId = refs.RuntimeIdOf(hit.Pid, hit.Control);
        var subject = DesktopEvents.ElementSubject(info, refs, refs.RecentTopLevel(hit.Dialog), App.Exe, "#32770", hit.Title);
        Assert.Equal((seen.Ref, d, "OK", "Button", "2"), (subject.Ref, subject.TopLevelRef, subject.Name, subject.ControlType, subject.AutomationId));

        var click = new RawEvent(SourceNames.Input, T0, "click", subject) { App = App with { Title = hit.Title, Tech = "Win32" }, Payload = DesktopEvents.InputPayload(null) };
        var o = Assert.Single(Encode(click));
        Assert.Equal("OK", (string?)o["subject"]!["name"]);
        Assert.Equal("d1", (string?)o["subject"]!["topLevelRef"]);
    }

    [Fact]
    public void TheHooksDialogPressIsPlainDataWithTheButtonsText()
    {
        var press = new Truestep.Record.Collector.Sources.Desktop.Os.InputSource.DialogPress
        {
            Dialog = 0x1B103C2, Pid = 3172, Control = 0x2A0400, ControlId = 2, ControlStyle = 0x50010001, Button = true, TextLength = 3,
        };
        Span<char> text = press.Text;
        "&OK".AsSpan().CopyTo(text);
        Assert.Equal(OkHit(), press.ToHit("Input error"));
        Assert.Null(default(Truestep.Record.Collector.Sources.Desktop.Os.InputSource.DialogPress).ToHit("x"));
        var notButton = press with { Button = false };
        Assert.Null(DialogClicks.Element(notButton.ToHit(null)!));                      // an edit's text is never copied
        Assert.Null(notButton.ToHit(null)!.ControlText);
    }

    [Fact]
    public void OnlyButtonsOfTheClosedDialogBecomeElements()
    {
        Assert.Equal("CheckBox", DialogClicks.Element(OkHit(0x50010003))!.ControlType);       // BS_AUTOCHECKBOX
        Assert.Equal("RadioButton", DialogClicks.Element(OkHit(0x50010009))!.ControlType);    // BS_AUTORADIOBUTTON
        Assert.Null(DialogClicks.Element(OkHit(0x50000007)));                                 // group box
        Assert.Null(DialogClicks.Element(OkHit() with { ControlClass = "Edit", ControlText = null }));
        Assert.Null(DialogClicks.Element(OkHit() with { Control = 0 }));                      // the dialog's own area
        Assert.Null(new RefRegistry().RecentTopLevel(0x99));
    }
}

internal static class Reflection
{
    public static IEnumerable<string> FSharpCases<T>() => Microsoft.FSharp.Reflection.FSharpType.GetUnionCases(typeof(T), null).Select(c => c.Name);
}

/// <summary>M3 (review): with values off, edit / document content could still land in subject.name and in name_change
/// labels.</summary>
public class NameAsValueTests
{
    [Fact]
    public void NamesOfValueElementsAreNotWrittenAsLabels()
    {
        var refs = new RefRegistry();
        var edit = new ElementInfo { Pid = 5, RuntimeId = "1.2", ControlTypeId = UiaIds.EditType, Name = "tanaka@example.com 090-1234-5678" };
        var doc = new ElementInfo { Pid = 5, RuntimeId = "1.3", ControlTypeId = UiaIds.DocumentType, Name = "Dear Mr. Tanaka, ..." };
        var link = new ElementInfo { Pid = 5, RuntimeId = "1.4", ControlTypeId = 50005, HasValue = true, Name = "my account page" };
        var button = new ElementInfo { Pid = 5, RuntimeId = "1.5", ControlTypeId = UiaIds.ButtonType, Name = "Save" };
        foreach (var e in new[] { edit, doc, link })
        {
            var s = DesktopEvents.ElementSubject(e, refs, "w1", "app.exe");
            Assert.Null(s.Name);
            Assert.Null(refs.Describe(s.Ref!)!.Name);                                  // not in elements.json either
            Assert.True(ValuePolicy.NameIsValue(e));
        }
        Assert.Equal("Save", DesktopEvents.ElementSubject(button, refs, "w1", "app.exe").Name);
    }

    [Fact]
    public void ANameChangeOfAValueElementIsAValueUnderThePolicy()
    {
        var edit = new ElementInfo { Pid = 5, ControlTypeId = UiaIds.EditType, Name = "typed text" };
        Assert.IsType<RawValue.NotRead>(ValuePolicy.ToRaw(new ValuePolicy(false).DenyReason(edit, "app.exe"), edit.Name));  // default
        Assert.IsType<RawValue.Plain>(ValuePolicy.ToRaw(new ValuePolicy(true).DenyReason(edit, "app.exe"), edit.Name));    // masked downstream
        Assert.IsType<RawValue.NotRead>(ValuePolicy.ToRaw(new ValuePolicy(true).DenyReason(edit, "OUTLOOK.EXE"), edit.Name));
    }
}

/// <summary>M4 / M7 (review): the clipboard source read text of opted-out content and made render-on-demand owners
/// render it; and sources kept reading while the recording was paused.</summary>
public class ClipboardPolicyTests
{
    private static readonly string[] Text = ["CF_UNICODETEXT", "CF_LOCALE", "CF_TEXT", "CF_OEMTEXT"];

    [Fact]
    public void TextIsHashedOnlyWhenEnabledAndNeverForOfficeOwners()
    {
        Assert.Equal(ClipboardPolicy.Decision.FormatsOnly, ClipboardPolicy.Decide(Text, null, null, textEnabled: false, "notepad.exe")); // default
        Assert.Equal(ClipboardPolicy.Decision.FormatsAndText, ClipboardPolicy.Decide(Text, null, null, true, @"C:\Windows\notepad.exe"));
        Assert.Equal(ClipboardPolicy.Decision.FormatsOnly, ClipboardPolicy.Decide(Text, null, null, true, @"C:\Program Files\Microsoft Office\root\Office16\EXCEL.EXE"));
        Assert.Equal(ClipboardPolicy.Decision.FormatsOnly, ClipboardPolicy.Decide(["CF_BITMAP"], null, null, true, "mspaint.exe"));
        Assert.False(new DesktopOptions().ClipboardText);
        Assert.False(new Truestep.Record.Collector.Recording.RecorderConfig().ClipboardText);
    }

    [Fact]
    public void OptedOutContentIsNotReadOrNotRecorded()
    {
        // password managers: ExcludeClipboardContentFromMonitorProcessing -> no event at all
        Assert.Equal(ClipboardPolicy.Decision.Skip, ClipboardPolicy.Decide([.. Text, ClipboardPolicy.ExcludeFromMonitor], null, null, true, "KeePass.exe"));
        Assert.Equal(ClipboardPolicy.Decision.Skip, ClipboardPolicy.Decide([.. Text, ClipboardPolicy.ViewerIgnore], null, null, false, "ditto.exe"));
        // "do not keep in history / do not sync": formats only, never the text
        Assert.Equal(ClipboardPolicy.Decision.FormatsOnly, ClipboardPolicy.Decide([.. Text, ClipboardPolicy.CanIncludeInClipboardHistory], 0, null, true, "app.exe"));
        Assert.Equal(ClipboardPolicy.Decision.FormatsOnly, ClipboardPolicy.Decide([.. Text, ClipboardPolicy.CanUploadToCloudClipboard], null, 0, true, "app.exe"));
        Assert.Equal(ClipboardPolicy.Decision.FormatsAndText, ClipboardPolicy.Decide([.. Text, ClipboardPolicy.CanIncludeInClipboardHistory], 1, null, true, "app.exe"));
    }

    [Fact]
    public void SourcesSeeThePauseCheaply()
    {
        int calls = 0;
        bool paused = true;
        var ctx = new DesktopContext(new DesktopOptions { IsPaused = () => { calls++; return paused; } });
        Assert.True(ctx.IsPaused);
        Assert.True(ctx.IsPaused);
        Assert.Equal(1, calls);                                 // cached (the pause flag is a file)
        Assert.False(new DesktopContext(new DesktopOptions()).IsPaused);
    }

    /// <summary>Found on a real machine: the tray app runs the recorder in its own process. truestep-record never looks into
    /// its own windows (no UI Automation call from the recorder into the tray's menus and dialogs), whatever the
    /// allowlist says.</summary>
    [Fact]
    public void TheRecorderNeverObservesItsOwnProcess()
    {
        var everything = new DesktopContext(new DesktopOptions { IsAppAllowed = _ => true });
        Assert.Equal(Environment.ProcessId, everything.OwnPid);
        Assert.False(everything.Observes(Environment.ProcessId, @"C:\tools\truestep-record-tray.exe"));
        Assert.True(everything.Observes(Environment.ProcessId + 1, @"C:\tools\truestep-record-tray.exe")); // another process
        Assert.True(everything.Observes(4242, @"C:\Windows\notepad.exe"));
        Assert.False(everything.Observes(4242, null));
        var notepadOnly = new DesktopContext(new DesktopOptions { IsAppAllowed = exe => exe == "notepad.exe" }) { OwnPid = 7 };
        Assert.True(notepadOnly.Observes(4242, @"C:\Windows\notepad.exe"));
        Assert.False(notepadOnly.Observes(7, @"C:\Windows\notepad.exe"));
        Assert.False(notepadOnly.Observes(4242, @"C:\Windows\regedit.exe"));
    }
}

/// <summary>Review round 2 (Major): element paths still carried edit / document contents in their steps.</summary>
public class PathContentTests
{
    [Fact]
    public void ValueElementsNeverPutTheirNameIntoThePath()
    {
        var path = PathBuilder.Build([
            new AncestorFact(UiaIds.EditType, null, "confidential: merger with ACME", null, 0),          // the element itself
            new AncestorFact(UiaIds.DocumentType, "body", "Dear Mr. Tanaka, the merger …", null, 0),     // keeps its AutomationId
            new AncestorFact(50005 /*Hyperlink*/, null, "my secret page", null, 0, HasValue: true),
            new AncestorFact(UiaIds.PaneType, null, "Compose", null, 0),                                 // labels stay
            new AncestorFact(UiaIds.WindowType, null, "Mail", null, 0x100),
        ], 0x100)!;
        var rendered = PathStepInfo.Render(path);
        Assert.Equal("/Pane[@Name='Compose']/Hyperlink/Document[@AutomationId='body']/Edit", rendered);
        Assert.DoesNotContain("merger", rendered);
        Assert.All(path.Take(3).Skip(1), s => Assert.Null(s.Name));
        Assert.Null(path[^1].Name);                                                                     // the last step always
    }
}

/// <summary>Review 2, minor 6: opt-out markers after the 64th format were missed.</summary>
public class ClipboardMarkerScanTests
{
    [Fact]
    public void MarkersAfterTheRecordedFormatsStillCount()
    {
        var names = Enumerable.Range(0, 100).Select(i => $"Private Format {i}").ToList();
        names.Insert(80, ClipboardPolicy.ExcludeFromMonitor);
        Assert.True(ClipboardPolicy.MaxFormatsScanned > 80);
        Assert.Equal(ClipboardPolicy.Decision.Skip, ClipboardPolicy.Decide(names.Take(ClipboardPolicy.MaxFormatsScanned).ToList(), null, null, false, "app.exe"));
        Assert.Equal(ClipboardPolicy.Decision.FormatsOnly, ClipboardPolicy.Decide(names.Take(ClipboardPolicy.MaxFormatsRecorded).ToList(), null, null, false, "app.exe")); // what the old scan saw
    }
}

/// <summary>Review 3, minor 3: the opt-out scan failed open past 512 formats.</summary>
public class ClipboardScanTests
{
    /// <summary>A fake clipboard: registered formats 0xC000.. with the given names (EnumClipboardFormats semantics).</summary>
    private static (Func<uint, uint> next, Func<uint, string?> name) Clipboard(IReadOnlyList<string> names) =>
        (f => f == 0 ? (names.Count > 0 ? 0xC000u : 0u) : f - 0xC000 + 1 < names.Count ? f + 1 : 0u,
         f => f >= 0xC000 && f - 0xC000 < names.Count ? names[(int)(f - 0xC000)] : null);

    [Fact]
    public void ScanFindsMarkersAndFlagFormats()
    {
        var names = new List<string> { "HTML Format", ClipboardPolicy.CanIncludeInClipboardHistory, "Rich Text Format" };
        var (next, name) = Clipboard(names);
        var scan = ClipboardPolicy.Scan(next, name);
        Assert.False(scan.Truncated);
        Assert.Equal(names, scan.Formats);
        Assert.Equal(0xC001u, scan.CanIncludeInHistoryFormat);
        Assert.Equal(0u, scan.CanUploadToCloudFormat);
    }

    [Fact]
    public void MoreFormatsThanScannedIsTruncatedAndMustBeSkipped()
    {
        var names = Enumerable.Range(0, ClipboardPolicy.MaxFormatsScanned + 10).Select(i => $"F{i}").ToList();
        names[^1] = ClipboardPolicy.ExcludeFromMonitor;                // the marker comes after the cap
        var (next, name) = Clipboard(names);
        var scan = ClipboardPolicy.Scan(next, name);
        Assert.True(scan.Truncated);
        Assert.Equal(ClipboardPolicy.MaxFormatsScanned, scan.Formats.Count);
        var exact = Enumerable.Range(0, ClipboardPolicy.MaxFormatsScanned).Select(i => $"F{i}").ToList();
        var (n2, nm2) = Clipboard(exact);
        Assert.False(ClipboardPolicy.Scan(n2, nm2).Truncated);           // exactly the cap: all seen
        var (n3, nm3) = Clipboard([]);
        Assert.Empty(ClipboardPolicy.Scan(n3, nm3).Formats);
    }
}
