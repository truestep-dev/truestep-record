using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Desktop;
using Truestep.Record.Collector.Sources.Desktop.Os;
using Xunit;

namespace Truestep.Record.Collector.Tests;

/// <summary>
/// Regressions from the first recordings of a sample WPF order-entry app on Windows Server 2022. Times and
/// refs are the real ones from events.jsonl (main window hwnd 0x1660456 = w1, MessageBox dialogs = d1, d2, …).
/// </summary>
public class RecordedRegressionTests
{
    private static readonly DateTimeOffset T = new(2026, 11, 21, 4, 36, 0, TimeSpan.Zero);
    private static DateTimeOffset At(double s) => T.AddSeconds(s);
    private static readonly RawApp App = new(7740, "WpfOrderApp.exe", "受注入力 - WpfOrderApp", "Wpf");
    private const long Main = 0x1660456, Dialog = 0x2A0F12;

    private static RawSubject Btn(RefRegistry refs, string id, string name, int rid, string top) =>
        DesktopEvents.ElementSubject(new ElementInfo { Pid = 7740, RuntimeId = $"7.7740.{rid}", ControlTypeId = UiaIds.ButtonType, AutomationId = id, Name = name, FrameworkId = "WPF" },
            refs, top, App.Exe);

    private static List<JsonObject> Encode(IEnumerable<RawEvent> events)
    {
        var enc = new EventEncoder("rec-20261201-100000-abcd");
        return events.OrderBy(e => e.Time).Select(e => enc.Encode(new FusedEvent(e, [e.Source], e.Count))).ToList();
    }

    /// <summary>Bug 1: Space on the focused btnSave (seq 22) was attributed to the dialog's OK button that took the focus
    /// 224 ms later, so the invoke of btnSave (seq 26) was only sameProcess.</summary>
    [Fact]
    public void KeyIsAttributedToTheFocusAtKeyTimeNotAtProcessingTime()
    {
        var refs = new RefRegistry();
        var w1 = refs.TopLevel(Main, "HwndWrapper[WpfOrderApp;;1]");
        var save = Btn(refs, "btnSave", "保存", 1, w1);
        refs.SetFocus(At(22.229), new FocusFact(7740, save, App));                      // seq 21 (Tab)
        var d1 = refs.TopLevel(Dialog, "#32770");
        var ok = Btn(refs, "2", "OK", 2, d1);
        refs.SetFocus(At(23.368), new FocusFact(7740, ok, App));                         // seq 23, dialog opened by the key
        // the typing slice for Space is only closed (and attributed) 500 ms later, after the dialog took the focus
        var keySubject = InputSource.KeySubject(refs.FocusAt(At(23.144)), 7740);
        Assert.Equal(save.Ref, keySubject!.Ref);
        Assert.Equal(ok.Ref, refs.FocusAt(At(25.358))!.Subject.Ref);                   // Enter on the dialog (seq 29)
        Assert.Null(InputSource.KeySubject(refs.FocusAt(At(23.144)), 1234));            // another process: window subject

        var lines = Encode([
            new RawEvent(SourceNames.Input, At(23.144), "key", keySubject) { App = App, Count = 1 },
            new RawEvent(SourceNames.Uia, At(23.368), "focus", ok) { App = App },
            new RawEvent(SourceNames.Uia, At(23.428), "invoke", save) { App = App },
        ]);
        Assert.Equal("sameElement", (string?)lines[2]["causeConfidence"]);              // was sameProcess
        Assert.Equal("w1", (string?)lines[0]["subject"]!["topLevelRef"]);
    }

    [Fact]
    public void FocusReportedOutOfOrderIsStillFoundByTime()
    {
        var refs = new RefRegistry();
        var a = new FocusFact(1, new RawSubject("Element") { Ref = "e1" }, null);
        var b = new FocusFact(1, new RawSubject("Element") { Ref = "e2" }, null);
        refs.SetFocus(At(2), b);
        refs.SetFocus(At(1), a);                                                         // the UIA callback came late
        Assert.Equal("e1", refs.FocusAt(At(1.5))!.Subject.Ref);
        Assert.Equal("e2", refs.Focus!.Subject.Ref);
        Assert.Null(refs.FocusAt(At(0.5)));
        for (int i = 0; i < 100; i++) refs.SetFocus(At(10 + i), a);
        Assert.Null(refs.FocusAt(At(1.5)));                                             // bounded history
    }

    /// <summary>Bug 2: the mouse click on Save (seq 101) was recorded on the inner Text
    /// (/Button[@AutomationId='btnSave']/Text[@Name='保存']), so the invoke (seq 105) was only sameProcess.</summary>
    [Fact]
    public void ClickIsRetargetedToTheNearestActionableAncestor()
    {
        // ElementFromPoint: Text '保存' → Button btnSave (Invoke) → Window (top level)
        Assert.Equal(1, ClickTarget.Pick([(false, false), (true, false), (false, true)]));
        Assert.Equal(0, ClickTarget.Pick([(true, false), (true, false)]));              // already actionable
        Assert.Equal(0, ClickTarget.Pick([(false, false), (false, false), (false, true)])); // nothing to act on: keep
        Assert.Equal(0, ClickTarget.Pick([(false, false), (false, true), (true, false)])); // never past the top level
        var deep = Enumerable.Repeat((false, false), ClickTarget.MaxUp + 1).Append((true, false)).ToList();
        Assert.Equal(0, ClickTarget.Pick(deep));                                         // bounded walk
    }

    [Fact]
    public void AnEffectOnAnAncestorOfTheClickedElementIsTheSamePress()
    {
        var refs = new RefRegistry();
        var save = Btn(refs, "btnSave", "保存", 1, "w1");
        var text = new RawSubject("Element") { Ref = "e25", TopLevelRef = "w1", ControlType = "Text", Name = "保存", AncestorRefs = [save.Ref!] };
        var lines = Encode([
            new RawEvent(SourceNames.Input, At(52.563), "click", text) { App = App },
            new RawEvent(SourceNames.Uia, At(52.661), "invoke", save) { App = App },
        ]);
        Assert.Equal("sameElement", (string?)lines[1]["causeConfidence"]);
        Assert.Null(lines[0]["subject"]!["ancestorRefs"]);                              // not part of the schema
        Assert.Empty(Repo.SchemaErrors(lines[0]));
    }

    /// <summary>Bug 3: the dialog window got w2 from its foreground event (seq 24) and d1 from dialog_open (seq 25);
    /// its OK button had topLevelRef w2; after it closed, the focus back on btnSave (seq 30) had topLevelRef d1.</summary>
    [Fact]
    public void DialogRefsAreConsistentAndMainWindowElementsStayInW1()
    {
        var refs = new RefRegistry();
        var main = DesktopEvents.Window(SourceNames.WinEvent, At(16.390), "foreground", new WindowFact(Main, "HwndWrapper[WpfOrderApp;;1]", "受注入力 - WpfOrderApp", App), refs);
        Assert.Equal("w1", main.Subject.Ref);
        var save = Btn(refs, "btnSave", "保存", 1, "w1");
        // property / invoke events come from the subscription of the main window: reliable
        Assert.Equal(Main, refs.ResolveTopLevel(save.Ref!, Main, 0, _ => true));

        var dlg = new WindowFact(Dialog, "#32770", "入力エラー", App, Main, true);
        var fg = DesktopEvents.Window(SourceNames.WinEvent, At(23.381), "foreground", dlg, refs);
        var open = DesktopEvents.Window(SourceNames.WinEvent, At(23.391), "dialog_open", dlg, refs);
        Assert.Equal(("Dialog", "d1"), (fg.Subject.Kind, fg.Subject.Ref));             // was Window w2
        Assert.Equal("d1", open.Subject.Ref);
        Assert.Equal("d1", refs.TopLevel(Dialog, "#32770"));                            // the OK button's topLevelRef (was w2)
        Assert.Equal("d1", refs.TopLevel(Dialog, (string?)null));                       // also when the class is not at hand

        // focus back on btnSave while the dialog is still the foreground window (seq 30): UIA focus carries no window
        long top = refs.ResolveTopLevel(save.Ref!, reliable: 0, fallback: Dialog, exists: h => h == Main);
        Assert.Equal("w1", refs.TopLevel(top, (string?)null));                          // was d1

        refs.Forget(Dialog);                                                            // window_destroy
        Assert.Null(refs.PeekTopLevel(Dialog));
        Assert.Equal("w2", refs.TopLevel(Dialog, "HwndWrapper[Other;;2]"));             // a reused handle is a new window
        refs.Forget(Main);
        Assert.Equal(0, refs.KnownTopLevel(save.Ref!));                                 // elements of a destroyed window are forgotten
        Assert.Equal(Dialog, refs.ResolveTopLevel(save.Ref!, 0, Dialog, _ => true));
    }

    /// <summary>Bug 4: the hook callback took up to 4.6 ms. It now only copies plain fields into a queue.</summary>
    [Fact]
    public void HookRecordsArePlainData()
    {
        Assert.False(RuntimeHelpers.IsReferenceOrContainsReferences<InputSource.RawInput>());
    }
}

/// <summary>Regressions from the second recording of the sample WPF app.</summary>
public class RecordedRegression2Tests
{
    private static readonly DateTimeOffset T = new(2026, 11, 21, 5, 8, 0, TimeSpan.Zero);
    private static DateTimeOffset At(double s) => T.AddSeconds(s);
    private static readonly RawApp App = new(7740, "WpfOrderApp.exe", "受注入力 - WpfOrderApp", "Wpf");
    private const long Main = 0x1660456, Confirm = 0x3B0A1C;

    /// <summary>A: Alt+Y on the 確認 dialog (≈35.6 s) was dropped: it was attributed 150 ms later, after the dialog
    /// window was destroyed, so its process could not be found. The dialog_close / focus it caused (seq 81–85) had
    /// actor app and no causedBy.</summary>
    [Fact]
    public void AKeyThatClosesItsWindowIsStillRecordedAndCausesTheClose()
    {
        var refs = new RefRegistry();
        var w1 = refs.TopLevel(Main, "HwndWrapper[WpfOrderApp;;1]");
        var save = DesktopEvents.ElementSubject(new ElementInfo { Pid = 7740, RuntimeId = "7.7740.1", ControlTypeId = UiaIds.ButtonType, AutomationId = "btnSave", FrameworkId = "WPF" }, refs, w1, App.Exe);
        refs.NoteTopLevel(save.Ref!, Main);                                              // invoke from the main window's subscription (seq 79)
        var d2 = refs.TopLevel(Confirm, "#32770");
        var yes = DesktopEvents.ElementSubject(new ElementInfo { Pid = 7740, RuntimeId = "42.3869212.6", ControlTypeId = UiaIds.ButtonType, AutomationId = "6", Name = "Yes" }, refs, d2, App.Exe);
        refs.SetFocus(At(33.585), new FocusFact(7740, yes, App));                         // seq 78

        // captured when the key was taken off the hook queue, while the dialog still existed
        var ctx = new InputSource.KeyContext(Confirm, 7740, App with { Title = "確認" }, new RawSubject("Dialog") { Ref = d2 });
        refs.Forget(Confirm);                                                            // window_destroy (35.634) before attribution
        var (app, subject) = InputSource.Attribute(ctx, refs.FocusAt(At(35.610)))!.Value;
        Assert.Equal(yes.Ref, subject.Ref);
        Assert.Equal(d2, subject.TopLevelRef);
        Assert.Equal(7740, app.Pid);

        // captured too late (window already gone): the focus at key time still names the app
        var late = InputSource.Attribute(new InputSource.KeyContext(Confirm, 0, null, null), refs.FocusAt(At(35.610)))!.Value;
        Assert.Equal((yes.Ref, 7740), (late.subject.Ref, late.app.Pid));
        // nothing known at all: no app, nothing to attribute
        Assert.Null(InputSource.Attribute(new InputSource.KeyContext(0, 0, null, null), null));
        // a window captured but no focus in it: the window
        var win = InputSource.Attribute(ctx, null)!.Value;
        Assert.Equal(d2, win.subject.Ref);

        var enc = new EventEncoder("rec-20261201-110000-2f41");
        var key = enc.Encode(new FusedEvent(new RawEvent(SourceNames.Input, At(35.610), "shortcut", subject) { App = app, Payload = DesktopEvents.InputPayload("Alt+Y") }, [SourceNames.Input], 1));
        var close = enc.Encode(new FusedEvent(new RawEvent(SourceNames.WinEvent, At(35.630), "dialog_close", new RawSubject("Dialog") { Ref = d2 }) { App = App }, [SourceNames.WinEvent], 1));
        Assert.Equal("Alt+Y", (string?)key["payload"]!["keys"]);
        Assert.Equal((long)key["seq"]!, (long)close["causedBy"]!);
        Assert.Equal("user", (string?)close["actor"]);
    }

    [Fact]
    public void KeyContextsAreTheSameTargetWhenWindowAndProcessMatch()
    {
        var a = new InputSource.KeyContext(Main, 7740, App, new RawSubject("Window") { Ref = "w1" });
        var b = new InputSource.KeyContext(Main, 7740, App with { Title = "renamed" }, null);
        Assert.Equal(a, b);                                                               // a title change does not split typing
        Assert.NotEqual(a, new InputSource.KeyContext(Confirm, 7740, App, null));
    }

    /// <summary>B: focus back on btnSave (seq 81, 35.627) still had topLevelRef d2: the focus WinEvent named the closing
    /// dialog, the element was found as "the focused element", and the dialog was taken as its window.</summary>
    [Fact]
    public void FocusFoundAsTheFocusedElementUsesTheElementsKnownWindow()
    {
        Assert.Equal(0, WinEventSource.ReliableWindow(viaFocused: true, eventRoot: Confirm, elementOwnRoot: 0));
        Assert.Equal(Main, WinEventSource.ReliableWindow(viaFocused: true, eventRoot: Confirm, elementOwnRoot: Main));
        Assert.Equal(Confirm, WinEventSource.ReliableWindow(viaFocused: false, eventRoot: Confirm, elementOwnRoot: 0));

        var refs = new RefRegistry();
        var w1 = refs.TopLevel(Main, "HwndWrapper[WpfOrderApp;;1]");
        var d2 = refs.TopLevel(Confirm, "#32770");
        var save = new ElementInfo { Pid = 7740, RuntimeId = "7.7740.1", ControlTypeId = UiaIds.ButtonType, AutomationId = "btnSave" };
        var e5 = refs.Element(save);
        refs.NoteTopLevel(e5, Main);                                                      // invoke, seq 79
        long top = refs.ResolveTopLevel(e5, WinEventSource.ReliableWindow(true, Confirm, 0), Confirm, _ => true);
        Assert.Equal(w1, refs.TopLevel(top, (string?)null));                              // was d2
        Assert.Equal(Main, refs.KnownTopLevel(e5));                                       // and the dialog was not remembered as its window
        Assert.NotEqual(d2, w1);
    }
}

/// <summary>Regression from the third recording of the sample WPF app: elements inside the
/// #32770 dialogs (e7 OK, e13 / e26 Yes) lost their path, which recording 2 had ("/Button[@AutomationId='2']").</summary>
public class RecordedRegression3Tests
{
    private const long Main = 0x1660456, Dialog = 0x2A0F12, OkButton = 0x2A0F30;

    [Fact]
    public void ElementsFoundAsTheFocusedElementGetAPathRelativeToTheirOwnTopLevel()
    {
        // the dialog's OK button is a Win32 control: its own handle's root is the dialog
        Assert.Equal(Dialog, Resolve.PathTopLevel(viaFocused: true, eventRoot: Dialog, elementOwnRoot: Dialog, knownTopLevel: 0));
        // a WPF element has no handle: the window it was last reliably seen in (btnSave after the dialog closed)
        Assert.Equal(Main, Resolve.PathTopLevel(viaFocused: true, eventRoot: Dialog, elementOwnRoot: 0, knownTopLevel: Main));
        Assert.Equal(0, Resolve.PathTopLevel(viaFocused: true, eventRoot: Dialog, elementOwnRoot: 0, knownTopLevel: 0)); // unknown: no path
        Assert.Equal(Dialog, Resolve.PathTopLevel(viaFocused: false, eventRoot: Dialog, elementOwnRoot: 0, knownTopLevel: Main));

        var path = PathBuilder.Build([
            new AncestorFact(UiaIds.ButtonType, "2", "OK", "Button", OkButton),
            new AncestorFact(UiaIds.WindowType, null, "入力エラー", "#32770", Dialog),
        ], Resolve.PathTopLevel(true, Dialog, Dialog, 0));
        Assert.Equal("/Button[@AutomationId='2']", Truestep.Record.Collector.Pipeline.PathStepInfo.Render(path!));
        Assert.Null(PathBuilder.Build([
            new AncestorFact(UiaIds.ButtonType, "2", "OK", "Button", OkButton),
            new AncestorFact(UiaIds.WindowType, null, "入力エラー", "#32770", Dialog),
        ], 0));                                                                          // what recording 3 did: no top level, no path
    }
}

/// <summary>Regressions from the fifth recording of the sample WPF app.</summary>
public class RecordedRegression5Tests
{
    private static readonly DateTimeOffset T = new(2026, 11, 21, 5, 30, 0, TimeSpan.Zero);
    private static DateTimeOffset At(double s) => T.AddSeconds(s);
    private static readonly RawApp App = new(7740, "WpfOrderApp.exe", "受注入力 - WpfOrderApp", "Wpf");
    private const long Main = 0x1660456, Dialog = 0x2A0F12;

    [Fact]
    public void HookStampsConvertToWallClockWithSubMillisecondResolution()
    {
        long now = 1_000_000_000, freq = System.Diagnostics.Stopwatch.Frequency;
        var t = InputSource.WallClock(At(15.8240), now, now - freq * 45 / 10_000);        // stamped 4.5 ms earlier
        Assert.Equal(At(15.8195), t);
    }

    /// <summary>1: Enter on the 入力エラー dialog's OK (seq 34, t = 15.826 from the coarse tick count) was written after
    /// the dialog_close it caused (seq 31, 15.8217), attributed to btnSave / w1; the effects had actor app.</summary>
    [Fact]
    public void EnterIsTimedAtKeyDownAndAttributedToTheDialogItClosed()
    {
        var refs = new RefRegistry();
        var w1 = refs.TopLevel(Main, "HwndWrapper[WpfOrderApp;;1]");
        var d1 = refs.TopLevel(Dialog, "#32770");
        var save = DesktopEvents.ElementSubject(new ElementInfo { Pid = 7740, RuntimeId = "7.7740.1", ControlTypeId = UiaIds.ButtonType, AutomationId = "btnSave" }, refs, w1, App.Exe);
        var ok = DesktopEvents.ElementSubject(new ElementInfo { Pid = 7740, RuntimeId = "42.2.1", ControlTypeId = UiaIds.ButtonType, AutomationId = "2", Name = "OK" }, refs, d1, App.Exe);
        refs.SetFocus(At(13.8147), new FocusFact(7740, ok, App));                         // seq 24
        refs.SetFocus(At(15.8204), new FocusFact(7740, save, App));                       // seq 29: the focus came back after Enter
        var keyDown = At(15.8195);                                                         // hook stamp: before the dialog saw WM_KEYDOWN
        var ctx = new InputSource.KeyContext(Dialog, 7740, App with { Title = "入力エラー" }, new RawSubject("Dialog") { Ref = d1 });
        var (app, subject) = InputSource.Attribute(ctx, refs.FocusAt(keyDown))!.Value;
        Assert.Equal((ok.Ref, d1), (subject.Ref, subject.TopLevelRef));                   // was btnSave / w1

        var fusion = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        RawEvent Ev(string src, double s, string verb, RawSubject subj) => new(src, At(s), verb, subj) { App = App };
        // arrival order as in the recording: the WinEvents and the UIA focus reach the pipeline before the key
        fusion.Push(Ev(SourceNames.Uia, 15.8204, "focus", save));
        fusion.Push(Ev(SourceNames.WinEvent, 15.8217, "window_hide", new RawSubject("Dialog") { Ref = d1 }));
        fusion.Push(Ev(SourceNames.WinEvent, 15.8217, "dialog_close", new RawSubject("Dialog") { Ref = d1 }));
        fusion.Push(Ev(SourceNames.WinEvent, 15.8240, "foreground", new RawSubject("Window") { Ref = w1 }));
        fusion.Push(new RawEvent(SourceNames.Input, keyDown, "key", subject) { App = app, Payload = DesktopEvents.InputPayload("Enter") });
        var enc = new EventEncoder("rec-x");
        var lines = fusion.FlushAll().Select(enc.Encode).ToList();
        Assert.Equal(["key", "focus", "window_hide", "dialog_close", "foreground"], lines.Select(l => (string)l["verb"]!));
        Assert.All(lines.Skip(1), l => Assert.Equal(1L, (long)l["causedBy"]!));
        Assert.All(lines, l => Assert.Equal("user", (string?)l["actor"]));
    }

    private sealed class LateCatalog : IElementCatalog
    {
        public IReadOnlyList<PathStepInfo>? Path;
        public ElementDescription? Describe(string localRef) =>
            localRef == "e2" ? new ElementDescription("txtCustomer", null, "Edit", "TextBox", "WPF", Path, "WpfOrderApp.exe") : null;
    }

    /// <summary>2: the first events of an element (seq 41 focus, 43 value_change on txtCustomer) had no path: it was
    /// computed after they were reported. Events still in the reorder hold get it when they are written.</summary>
    [Fact]
    public void EventsStillHeldGetAPathLearnedAfterTheyWereReported()
    {
        var catalog = new LateCatalog();
        var e = new RawEvent(SourceNames.Uia, At(19.0283), "value_change", new RawSubject("Element") { Ref = "e2", TopLevelRef = "w1" }) { App = App };
        var f = new FusedEvent(e, [e.Source], 1);
        Assert.Null(RecordingPipeline.WithKnownPath(f, catalog).Event.Subject.Path);        // not known yet: unchanged
        catalog.Path = [new PathStepInfo("Edit", AutomationId: "txtCustomer")];              // the paths worker finished
        Assert.Equal("/Edit[@AutomationId='txtCustomer']", RecordingPipeline.WithKnownPath(f, catalog).Event.Subject.Path);
        var window = new FusedEvent(e with { Subject = new RawSubject("Window") { Ref = "w1" } }, [e.Source], 1);
        Assert.Null(RecordingPipeline.WithKnownPath(window, catalog).Event.Subject.Path);   // only element subjects
        var known = new FusedEvent(e with { Subject = e.Subject with { Path = "/Edit" } }, [e.Source], 1);
        Assert.Equal("/Edit", RecordingPipeline.WithKnownPath(known, catalog).Event.Subject.Path); // never overwritten
    }

    [Fact]
    public async Task ThePipelineWritesThePathLearnedDuringTheHold()
    {
        var catalog = new LateCatalog();
        var now = At(19.0);
        var sw = new StringWriter();
        using var jsonl = new JsonlWriter(sw);
        var writer = new WatchedSink(jsonl);
        var src = new OneShot(new RawEvent(SourceNames.Uia, At(19.0283), "value_change", new RawSubject("Element") { Ref = "e2", TopLevelRef = "w1" }) { App = App },
            () => writer.AfterTicks(2),                                                  // the pipeline holds the event
            () => catalog.Path = [new PathStepInfo("Edit", AutomationId: "txtCustomer")]);
        await new RecordingPipeline([src], new PipelineOptions
        {
            RecordingId = "rec-x",
            Privacy = new PrivacyOptions { AllowedApps = new(StringComparer.OrdinalIgnoreCase) { "*" } },
            Elements = catalog,
            Clock = () => now = now.AddMilliseconds(50),
        }, writer).RunUntilAsync(src.Done);
        var change = sw.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).Single(n => (string)n["verb"]! == "value_change");
        Assert.Equal("/Edit[@AutomationId='txtCustomer']", (string?)change["subject"]!["path"]);
    }

    private sealed class OneShot(RawEvent e, Func<Task> held, Action afterWrite) : ISource
    {
        private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Name => SourceNames.Uia;
        public SourceHealth Health { get; } = new();
        public Task Done => _done.Task;
        public async Task RunAsync(System.Threading.Channels.ChannelWriter<RawEvent> output, CancellationToken ct)
        {
            await output.WriteAsync(e, ct);
            await held().WaitAsync(ct);
            afterWrite();                                                                 // the path arrives after the event
            _done.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }
    }
}
