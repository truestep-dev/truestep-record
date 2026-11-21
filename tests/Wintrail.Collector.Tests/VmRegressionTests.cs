using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Sources.Desktop;
using Wintrail.Collector.Sources.Desktop.Os;
using Xunit;

namespace Wintrail.Collector.Tests;

/// <summary>
/// Regressions from the first Windows VM run (2026-11-21, WpfOrderApp, recordings wintrail-wt-default / -ime). Times and
/// refs are the real ones from events.jsonl (main window hwnd 0x1660456 = w1, MessageBox dialogs = d1, d2, …).
/// </summary>
public class VmRegressionTests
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
        var enc = new EventEncoder("rec-20261121-043609-abcd");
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
