using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Sources.Desktop;
using Wintrail.Collector.Sources.Excel;
using Xunit;
using W = Wintrail.Collector.Sources.Desktop.WinEventMap;

namespace Wintrail.Collector.Tests;

/// <summary>Regressions from the multi-application VM run (wintrail-wt-multi, rec-20261121-061452-d440: Notepad,
/// Excel, Edge with --read-values and --folder).</summary>
public class VmMultiAppTests
{
    private static readonly DateTimeOffset T = new(2026, 11, 21, 6, 15, 0, TimeSpan.Zero);
    private static readonly RawApp Excel = new(6300, "EXCEL.EXE", "Book1 - Excel", "Office");
    private const long XlMain = 0xDE05B4, FormulaBox = 0x900540, SaveChanges = 0x2A0522, AutoComplete = 0x910540;

    // ---- 1. Excel COM: attach timing and diagnostics

    /// <summary>A1 / B1 typed right after Ctrl+N produced no sheet_change: attach was retried only every 5 s after
    /// failing on the start screen ("no EXCEL7 window"), so the first edits happened before the sink was connected.</summary>
    [Fact]
    public void ExcelAttachIsRetriedAsSoonAsAWorkbookWindowAppears()
    {
        var withBook = TimeSpan.FromSeconds(1);
        var withoutBook = TimeSpan.FromSeconds(5);
        Assert.True(AttachRetry.ShouldAttempt(false, false, false, TimeSpan.Zero, withBook, withoutBook));          // first look
        Assert.False(AttachRetry.ShouldAttempt(true, false, false, TimeSpan.FromSeconds(2), withBook, withoutBook)); // start screen: wait
        Assert.True(AttachRetry.ShouldAttempt(true, false, true, TimeSpan.FromMilliseconds(400), withBook, withoutBook)); // Book1 appeared
        Assert.False(AttachRetry.ShouldAttempt(true, true, true, TimeSpan.FromMilliseconds(400), withBook, withoutBook)); // busy: 1 s
        Assert.True(AttachRetry.ShouldAttempt(true, true, true, TimeSpan.FromSeconds(1), withBook, withoutBook));
        Assert.True(AttachRetry.ShouldAttempt(true, false, false, TimeSpan.FromSeconds(5), withBook, withoutBook));
    }

    [Fact]
    public void ExcelDiagnosticsPrintContentNotTypeNames()
    {
        var check = new Dictionary<string, object?>
        {
            ["verified"] = true, ["typelibFunctions"] = 72, ["checked"] = 30,
            ["mismatches"] = new List<string>(), ["subscribedMismatches"] = new List<string> { "SheetChange" },
        };
        Assert.Equal("verified=True typelibFunctions=72 checked=30 mismatches=[] subscribedMismatches=[SheetChange]", ExcelAttachment.Describe(check));
        var counts = new Dictionary<int, long> { [0x061C] = 2, [0x0614] = 3, [0x0616] = 2, [0x0622] = 1 };
        var text = ExcelAttachment.DescribeCounts(counts);
        Assert.Contains("SheetChange=2", text);
        Assert.Contains("WindowActivate=3", text);   // invocations that are not subscribed are counted, not errors
        Assert.DoesNotContain("Dictionary", text);
    }

    /// <summary>workbook_before_close came with partial com_0x80010001 (Excel busy with "Save your changes?") and no book.</summary>
    [Fact]
    public void ABusyExcelEventIsNamedAfterTheLastKnownWorkbook()
    {
        var b = new LastWorkbook();
        b.Remember("Book1", null);                       // sheet_change $A$2, $A$3
        b.Remember(null, null);
        Assert.Equal(("Book1", (string?)null), b.Fill(null, null));
        b.Remember("memo.xlsx", @"C:\docs\memo.xlsx");
        Assert.Equal(("memo.xlsx", @"C:\docs\memo.xlsx"), b.Fill("", null));
        Assert.Equal(("other.xlsx", (string?)null), b.Fill("other.xlsx", null)); // never overrides what the event said
        b.Remember("Book2", null);
        Assert.Equal(("Book2", (string?)null), b.Fill(null, null));               // the path belonged to another book
    }

    // ---- 2. Office / modal dialogs

    [Theory]
    [InlineData("NUIDialog", true, true, false, true)]        // "Microsoft Excel" formula error box (w7)
    [InlineData("NUIDialog", false, null, false, true)]       // class alone
    [InlineData("#32770", false, null, false, true)]
    [InlineData("HwndWrapper[App;;2]", true, true, false, true)] // WPF ShowDialog: owner disabled
    [InlineData("SomeAppForm", true, false, true, true)]      // WS_EX_DLGMODALFRAME
    [InlineData("__XLACOOUTER", true, false, false, false)]   // Excel auto-complete list: owner stays enabled
    [InlineData("HwndWrapper[App;;3]", true, false, false, false)] // WPF tool window
    [InlineData("XLMAIN", false, null, false, false)]
    public void ModalOwnedWindowsAreDialogs(string cls, bool hasOwner, bool? ownerDisabled, bool modalFrame, bool dialog) =>
        Assert.Equal(dialog, W.IsDialogWindow(cls, hasOwner, ownerDisabled, modalFrame));

    [Fact]
    public void OfficeShadowAndTooltipWindowsAreIgnored()
    {
        Assert.Contains("MSO_BORDEREFFECT_WINDOW_CLASS", W.IgnoredWindowClasses);  // w8–w11 around the formula box
        Assert.Contains("XLToolTip", W.IgnoredWindowClasses);
    }

    [Fact]
    public void OfficeDialogsGetDialogRefsAndTheirElementsUseThem()
    {
        var refs = new RefRegistry();
        var main = DesktopEvents.Window(SourceNames.WinEvent, T, "foreground", new WindowFact(XlMain, "XLMAIN", "Book1 - Excel", Excel), refs);
        Assert.Equal("w1", main.Subject.Ref);
        // seq 160: the first event of the formula error box is a title_change; the source marks it a dialog first
        refs.TopLevel(FormulaBox, dialog: W.IsDialogWindow("NUIDialog", true, true, false));
        var title = DesktopEvents.Window(SourceNames.WinEvent, T.AddSeconds(26.103), "title_change",
            new WindowFact(FormulaBox, "NUIDialog", "Microsoft Excel", Excel, XlMain, true), refs);
        Assert.Equal(("Dialog", "d1"), (title.Subject.Kind, title.Subject.Ref));
        var open = DesktopEvents.Window(SourceNames.WinEvent, T.AddSeconds(26.103), "dialog_open",
            new WindowFact(FormulaBox, "NUIDialog", "Microsoft Excel", Excel, XlMain, true), refs,
            [new DialogChild(UiaIds.ButtonType, "OK"), new DialogChild(UiaIds.TextType, "There's a problem with this formula.")], Excel);
        Assert.Equal("d1", open.Subject.Ref);
        Assert.Equal(["OK"], open.Payload!["buttons"]!.AsArray().Select(n => (string)n!));
        Assert.True((bool)open.Payload!["modal"]!);
        Assert.Equal("d1", refs.TopLevel(FormulaBox, "NUIDialog"));                  // seq 162: the OK button's topLevelRef (was w7)
        // seq 262: "Save your changes?" (NUIDialog, no window text) — even before any window event of it
        Assert.Equal("d2", refs.TopLevel(SaveChanges, "NUIDialog"));
        // the auto-complete list stays a window
        Assert.Equal("w2", refs.TopLevel(AutoComplete, W.IsDialogWindow("__XLACOOUTER", true, false, false)));
    }

    [Fact]
    public void DialogContentStepsIntoALoneContainerPane()
    {
        const int Pane = UiaIds.PaneType, Window = UiaIds.WindowType, TitleBar = 50037;
        // formula error box: NUIDialog → Pane 'Microsoft Excel' → Button OK, Text
        Assert.Equal(0, DialogContent.LoneContainer([new DialogChild(Pane, "Microsoft Excel")]));
        Assert.Equal(-1, DialogContent.LoneContainer([new DialogChild(UiaIds.ButtonType, "OK"), new DialogChild(UiaIds.TextType, "There's a problem")]));
        // "Save your changes?": Pane → Window 'Save your changes to this file?' → Pane → …
        Assert.Equal(0, DialogContent.LoneContainer([new DialogChild(Window, "Save your changes to this file?")]));
        // #32770 MessageBox: buttons are direct children
        Assert.Equal(-1, DialogContent.LoneContainer([new DialogChild(TitleBar, null), new DialogChild(UiaIds.ButtonType, "Yes"), new DialogChild(UiaIds.TextType, "Save?")]));
        Assert.Equal(1, DialogContent.LoneContainer([new DialogChild(TitleBar, null), new DialogChild(Pane, null)]));
        Assert.Equal(-1, DialogContent.LoneContainer([new DialogChild(Pane, "a"), new DialogChild(Pane, "b")]));  // ambiguous: stop
        Assert.Equal(-1, DialogContent.LoneContainer([]));
        Assert.Equal(3, DialogContent.MaxDescent);
    }

    // ---- 3. Office command bar noise

    [Fact]
    public void OfficeRibbonAndStatusBarChangesAreRecognized()
    {
        // NetUIHWND of the Ribbon: NetUIHWND → NUIPane → MsoWorkPane → MsoCommandBar ("Ribbon") → MsoCommandBarDock → XLMAIN
        Assert.True(W.IsChrome(["NetUIHWND", "NUIPane", "MsoWorkPane", "MsoCommandBar", "MsoCommandBarDock", "XLMAIN"]));
        Assert.False(W.IsChrome(["EXCEL6", "XLDESK", "XLMAIN"]));             // the formula bar / cells
        Assert.False(W.IsChrome(["NetUIHWND", "NUIDialog"]));                 // dialog content is NetUI too
        // paths of seq 110–122 (Font, Font Size, Fill Color, Number Format, Zoom …)
        Assert.True(W.IsChromeElement(null, "/Pane/ToolBar/Pane[@Name='Ribbon']/Pane/Pane/Pane[@Name='Ribbon']/Edit[@Name='Font']"));
        Assert.True(W.IsChromeElement(null, "/Pane/ToolBar/Pane[@Name='Status Bar']/Pane/Pane[@Name='Status Bar']/Slider[@Name='Zoom']"));
        Assert.True(W.IsChromeElement(null, "/Pane/ToolBar/Pane[@Name='リボン']/Pane"));
        Assert.False(W.IsChromeElement(null, "/Pane/Pane[@AutomationId='1']/ScrollBar[@Name='Vertical']"));
        Assert.False(W.IsChromeElement(null, "/Pane[@Name='Save your changes to this file?']/Pane/Edit[@Name='File name']"));
        Assert.False(W.IsChromeElement(null, null));
        Assert.False(new DesktopOptions().KeepChromeChanges);                         // dropped by default
    }
}

/// <summary>Follow-ups from the second multi-application run (wintrail-wt-multi2).</summary>
public class VmMultiApp2Tests
{
    private static readonly DateTimeOffset T = new(2026, 11, 21, 6, 28, 0, TimeSpan.Zero);
    private static readonly RawApp Notepad = new(1488, "notepad.exe", "*Untitled - Notepad", "Win32");

    /// <summary>1: Notepad's Save As gave dialog_open twice (seq 39 partial uia_timeout with no buttons, seq 47 with
    /// buttons 0.57 s later); Excel's Save As twice (seq 127, 138, both target_slow).</summary>
    [Fact]
    public void DialogOpenIsReportedOnceAndALateReadFillsItIn()
    {
        var fill = TimeSpan.FromSeconds(1);
        Assert.Equal(DialogReports.Action.Emit, DialogReports.Decide(false, false, false, TimeSpan.Zero, fill));
        Assert.Equal(DialogReports.Action.FillIn, DialogReports.Decide(true, false, true, TimeSpan.FromMilliseconds(573), fill)); // Notepad
        Assert.Equal(DialogReports.Action.Skip, DialogReports.Decide(true, false, false, TimeSpan.FromMilliseconds(634), fill));  // Excel: still slow
        Assert.Equal(DialogReports.Action.Skip, DialogReports.Decide(true, true, true, TimeSpan.FromMilliseconds(100), fill));
        Assert.Equal(DialogReports.Action.Skip, DialogReports.Decide(true, false, true, TimeSpan.FromSeconds(2), fill));         // already written

        // the fill-in carries the first report's time and is fused into it by the pipeline
        var refs = new RefRegistry();
        var fact = new WindowFact(0x1520534, "#32770", "Save As", Notepad, 0x21004A6, true);
        var first = DesktopEvents.Window(SourceNames.WinEvent, T.AddSeconds(22.283), "dialog_open", fact, refs) with { PartialReason = "uia_timeout" };
        var later = DesktopEvents.Window(SourceNames.WinEvent, T.AddSeconds(22.283), "dialog_open", fact, refs,
            [new DialogChild(UiaIds.ButtonType, "Save"), new DialogChild(UiaIds.ButtonType, "Cancel"), new DialogChild(UiaIds.TextType, "Encoding:")], Notepad)
            with { Source = SourceNames.Uia, AlsoFrom = [SourceNames.WinEvent] };
        var fusion = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        fusion.Push(first);
        fusion.Push(later);
        var e = Assert.Single(fusion.FlushAll());
        Assert.Equal(["Save", "Cancel"], e.Event.Payload!["buttons"]!.AsArray().Select(n => (string)n!));
        Assert.Null(e.Event.PartialReason);
        Assert.Equal(1, e.Count);
        Assert.Equal([SourceNames.Uia, SourceNames.WinEvent], e.Sources);
    }

    /// <summary>2: Excel saved through "8FA87100" (created + changed, seq 176–177) before renaming it to invoice.xlsx.</summary>
    [Theory]
    [InlineData("file_created", @"C:\docs\8FA87100", false)]
    [InlineData("file_changed", @"C:\docs\8FA87100", false)]
    [InlineData("file_deleted", @"C:\docs\0a1b2c3d", false)]
    [InlineData("file_renamed", @"C:\docs\invoice.xlsx", true)]          // the rename to the real name is kept
    [InlineData("file_created", @"C:\docs\12345678.txt", true)]          // has an extension
    [InlineData("file_created", @"C:\docs\DEADBEEFX", true)]             // 9 characters
    [InlineData("file_created", @"C:\docs\invoice", true)]               // not hex
    public void OfficeHexTempFilesAreNotReported(string verb, string path, bool report) =>
        Assert.Equal(report, FileRules.Report(verb, path, null, false));

    /// <summary>3: a second clipboard_update (seq 116) with the same hash and owner when Excel pasted (delayed render).</summary>
    [Fact]
    public void ClipboardRepeatsFromDelayedRenderingAreDropped()
    {
        var copied = new ClipboardReports.Content(1488, ["CF_UNICODETEXT", "CF_LOCALE", "CF_TEXT", "CF_OEMTEXT"], 10, "hmac:b3f8b65a68f1c6a0");
        var rendered = copied with { Formats = ["CF_TEXT", "CF_UNICODETEXT", "CF_LOCALE", "CF_OEMTEXT"] };
        Assert.True(ClipboardReports.IsRepeat(copied, rendered, copyInputSincePrevious: false));
        Assert.False(ClipboardReports.IsRepeat(copied, rendered, copyInputSincePrevious: true));     // Ctrl+C again: a real copy
        Assert.False(ClipboardReports.IsRepeat(copied, copied with { TextHash = "hmac:0000000000000000" }, false));
        Assert.False(ClipboardReports.IsRepeat(copied, copied with { OwnerPid = 6300 }, false));
        Assert.False(ClipboardReports.IsRepeat(copied, copied with { Formats = ["CF_UNICODETEXT", "HTML Format"] }, false));
        Assert.False(ClipboardReports.IsRepeat(null, copied, false));
    }
}

/// <summary>Follow-ups from the Office dialog run (wintrail-wt-multi4): formula box d3 (seq 185–191) and
/// "Want to save your changes?" d4 (seq 339–343).</summary>
public class VmMultiApp4Tests
{
    private static readonly DateTimeOffset T = new(2026, 11, 21, 6, 30, 0, TimeSpan.Zero);

    /// <summary>(1) dialog_open said modal false, the foreground 11 ms later modal true.</summary>
    [Fact]
    public void ModalIsStickyPerDialog()
    {
        var refs = new RefRegistry();
        var d3 = refs.TopLevel(0x95028A, "NUIDialog");
        Assert.True(refs.Modal(d3, true));            // owner disabled (seen at open after a short wait, or at foreground)
        Assert.True(refs.Modal(d3, false));           // window_hide: the owner is enabled again
        Assert.True(refs.Modal(d3, null));
        var find = refs.TopLevel(0x123, "#32770");    // a modeless dialog (Find) stays non-modal
        Assert.False(refs.Modal(find, false));
    }

    /// <summary>(2) title_change to the dialog's own title right after dialog_open (seq 186, 340);
    /// (3) name_change of its buttons and icon while it builds itself (seq 189–191, 343).</summary>
    [Fact]
    public void DialogsBuildingThemselvesAreNotReported()
    {
        var refs = new RefRegistry();
        var d3 = refs.TopLevel(0x95028A, "NUIDialog");
        var opened = T.AddSeconds(44.723);
        refs.NoteDialogOpen(d3, opened, "Microsoft Excel");
        Assert.True(DialogNoise.IsOwnTitle(refs.DialogOpenInfo(d3)?.title, "Microsoft Excel"));
        Assert.False(DialogNoise.IsOwnTitle("Microsoft Excel", "Microsoft Excel - Book1"));
        Assert.False(DialogNoise.IsOwnTitle(null, "Microsoft Excel"));
        Assert.False(DialogNoise.IsOwnTitle("", ""));

        var at = refs.DialogOpenInfo(d3)?.at;
        Assert.True(DialogNoise.IsBuilding(at, T.AddSeconds(44.746)));   // Yes
        Assert.True(DialogNoise.IsBuilding(at, T.AddSeconds(44.806)));   // Information Icon
        Assert.True(DialogNoise.IsBuilding(at, T.AddSeconds(44.808)));   // No
        Assert.False(DialogNoise.IsBuilding(at, T.AddSeconds(46.5)));    // a later rename is a real change
        Assert.False(DialogNoise.IsBuilding(null, T.AddSeconds(44.746)));
        Assert.Null(refs.DialogOpenInfo(refs.TopLevel(0x777, "#32770")));
    }
}

/// <summary>Focus on an Office dialog's own button (multi4 old seq 187 "Yes", 341 "Save") had topLevelRef w5: Office
/// raises the focus WinEvent on its main window, and the NetUI button has no window handle of its own.</summary>
public class VmMultiApp4FocusTests
{
    private const long XlMain = 0xDE05B4, FormulaBox = 0x95028A, NetUiInDialog = 0x9502A0;

    [Fact]
    public void AWindowlessButtonInAnOfficeDialogBelongsToTheDialog()
    {
        // Yes (no handle) → pane (no handle) → NetUIHWND (child of the NUIDialog)
        Assert.Equal(NetUiInDialog, PathBuilder.FirstWindowHandle([0, 0, NetUiInDialog, FormulaBox]));
        Assert.Equal(0, PathBuilder.FirstWindowHandle([0, 0]));

        var refs = new RefRegistry();
        var w5 = refs.TopLevel(XlMain, "XLMAIN");
        var d3 = refs.TopLevel(FormulaBox, "NUIDialog");
        var yes = refs.Element(new ElementInfo { Pid = 6300, RuntimeId = "42.9831050.2.1", ControlTypeId = UiaIds.ButtonType, Name = "Yes" });
        long ownRoot = FormulaBox;    // GA_ROOT of the NetUIHWND
        long reliable = Wintrail.Collector.Sources.Desktop.Os.WinEventSource.ReliableWindow(viaFocused: true, eventRoot: XlMain, elementOwnRoot: ownRoot);
        long top = refs.ResolveTopLevel(yes, reliable, fallback: XlMain, exists: _ => true);
        Assert.Equal(d3, refs.TopLevel(top, (string?)null));                          // was w5
        Assert.Equal(FormulaBox, refs.KnownTopLevel(yes));                             // remembered: no second walk
        Assert.NotEqual(w5, d3);
    }
}

/// <summary>Focus-jump audit (wintrail-wt4-default seq 36, wintrail-wt-ime2 seq 41): the third Shift+Tab moved the focus
/// back to cmbKind within 300 ms of the first visit, and fusion merged it into that earlier focus (count 2), which hid
/// the jump. Guards against wintrail itself moving focus.</summary>
public class FocusAuditTests
{
    private static readonly DateTimeOffset T = new(2026, 11, 21, 5, 26, 39, TimeSpan.Zero);
    private static readonly RawApp App = new(7740, "WpfOrderApp.exe", "受注入力 - WpfOrderApp", "Wpf");

    [Fact]
    public void AFocusThatReturnsToAnElementIsNotMergedIntoItsEarlierVisit()
    {
        var f = new FusionStage(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(1500));
        RawEvent Focus(double s, string r) => new(SourceNames.Uia, T.AddSeconds(s), "focus", new RawSubject("Element") { Ref = r }) { App = App };
        f.Push(Focus(0.2038, "e4"));   // cmbKind
        f.Push(Focus(0.2671, "e3"));   // txtAmount
        f.Push(Focus(0.3300, "e4"));   // back to cmbKind (was merged: count 2)
        f.Push(Focus(0.3350, "e4"));   // a real repeat (WinEvent + UIA reports) is still merged
        var outp = f.FlushAll();
        Assert.Equal(["e4", "e3", "e4"], outp.Select(o => o.Event.Subject.Ref));
        Assert.Equal([1, 1, 2], outp.Select(o => o.Count));
    }

    /// <summary>Win32 functions that move focus, activate windows or send input / messages must never be declared.
    /// (UIA and MSAA actions are banned in BannedSymbols.txt, RS0030.)</summary>
    [Fact]
    public void NoFocusOrInputMovingWin32FunctionIsDeclared()
    {
        string[] forbidden =
        [
            "SetFocus", "SetForegroundWindow", "SetActiveWindow", "BringWindowToTop", "SwitchToThisWindow", "AttachThreadInput",
            "ShowWindow", "SetWindowPos", "PostMessage", "SendMessage", "SendNotifyMessage", "SendInput", "keybd_event",
            "mouse_event", "SetCursorPos", "AllowSetForegroundWindow", "LockSetForegroundWindow", "SetKeyboardState",
            "ActivateKeyboardLayout", "ImmSetOpenStatus", "ImmSetConversionStatus", "EnableWindow",
        ];
        var files = Directory.GetFiles(Path.Combine(Repo.Root, "src"), "NativeMethods.txt", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (var file in files)
            foreach (var line in File.ReadAllLines(file).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal)))
                Assert.DoesNotContain(line, forbidden);
        var banned = File.ReadAllText(Path.Combine(Repo.Root, "BannedSymbols.txt"));
        foreach (var api in new[] { "IUIAutomationElement.SetFocus", "IUIAutomationElement.GetCurrentPattern(", "IUIAutomationInvokePattern.Invoke",
                     "IUIAutomationExpandCollapsePattern.Expand", "IUIAutomationSelectionItemPattern.Select", "IUIAutomationLegacyIAccessiblePattern.DoDefaultAction",
                     "IAccessible.accSelect", "IAccessible.accDoDefaultAction" })
            Assert.Contains(api, banned);
    }
}

public class DialogDeepAndBuildTests
{
    private sealed record Node(int Type, string? Name, params Node[] Children);

    private static IReadOnlyList<(Node, DialogChild)> Kids(Node n) => n.Children.Select(c => (c, new DialogChild(c.Type, c.Name))).ToList();

    [Fact]
    public void DeepButtonSearchIsBoundedAndSkipsLists()
    {
        const int Pane = UiaIds.PaneType, Button = UiaIds.ButtonType, List = 50008, Group = 50026;
        // Explorer Save As-like: buttons three levels down, a big file list that must not be entered
        var files = new Node(List, "Items View", Enumerable.Range(0, 500).Select(i => new Node(Button, $"file{i}")).ToArray());
        var dialog = new Node(UiaIds.WindowType, "Save As",
            new Node(Pane, null, new Node(Group, null, new Node(Pane, null, new Node(Button, "Save"), new Node(Button, "Cancel")))),
            new Node(Pane, "Shell Folder View", files),
            new Node(Button, "Help"));
        Assert.Equal(["Help", "Save", "Cancel"], DialogContent.DeepButtons(dialog, Kids));
        // deeper than 4 levels: not searched
        var deep = new Node(Pane, null, new Node(Pane, null, new Node(Pane, null, new Node(Pane, null, new Node(Pane, null, new Node(Button, "Too deep"))))));
        Assert.Empty(DialogContent.DeepButtons(deep, Kids));
        // node budget: 60 panes side by side, each with a button; at most 50 containers are queried
        var wide = new Node(Pane, null, Enumerable.Range(0, 60).Select(i => new Node(Pane, null, new Node(Button, $"b{i}"))).ToArray());
        int queried = 0;
        var buttons = DialogContent.DeepButtons(wide, n => { queried++; return Kids(n); });
        Assert.True(queried <= DialogContent.DeepMaxNodes, $"{queried} containers queried");
        Assert.True(buttons.Count <= DesktopEvents.MaxDialogItems);
    }

    /// <summary>Save As (multi5): "Save Fields" name changes ~740 ms after dialog_open.</summary>
    [Fact]
    public void BuildUpWindowLastsUntilTheFirstInput()
    {
        var o = new DateTimeOffset(2026, 11, 21, 8, 0, 0, TimeSpan.Zero);
        Assert.True(DialogNoise.IsBuilding(o, o.AddMilliseconds(740)));
        Assert.True(DialogNoise.IsBuilding(o, o.AddMilliseconds(1400), lastInput: o.AddSeconds(-3)));   // input before the dialog
        Assert.False(DialogNoise.IsBuilding(o, o.AddMilliseconds(900), lastInput: o.AddMilliseconds(600))); // the user acted: real changes
        Assert.False(DialogNoise.IsBuilding(o, o.AddMilliseconds(1600)));
    }
}

/// <summary>Notepad's status bar ("Ln 1, Col 2" → "Ln 1, Col 3" …) raised a name_change on every keystroke.</summary>
public class ChromeNoiseTests
{
    [Fact]
    public void StatusBarChangesAreChrome()
    {
        // classic Win32 Notepad: the status bar is an msctls_statusbar32 child window
        Assert.True(W.IsChrome(["msctls_statusbar32", "Notepad"]));
        Assert.False(W.IsChrome(["Edit", "Notepad"]));                                            // the text itself
        // UIA: Windows 11 Notepad / WPF status bars have no window of their own
        Assert.True(W.IsChromeElement("Text", "/StatusBar/Text[@Name='Ln 1, Col 3']"));
        Assert.True(W.IsChromeElement("Text", "/Pane/StatusBar[@AutomationId='status']/Text"));
        Assert.True(W.IsChromeElement("StatusBar", null));
        Assert.False(W.IsChromeElement("Text", "/Pane/StatusBarHost/Text"));                     // a step merely starting with the word
        Assert.False(W.IsChromeElement("Edit", "/Document[@AutomationId='15']"));
    }

    [Fact]
    public void TheTypingSequenceKeepsTheValueChangesAndDropsTheCaretPosition()
    {
        // synthetic sequence from a Notepad run: key → value_change (Document) → name_change (status bar), 5 times
        var events = Enumerable.Range(0, 5).SelectMany(i => new (string verb, string? ct, string? path, string[] classes)[]
        {
            ("value_change", "Document", "/Document[@AutomationId='15']", ["Edit", "Notepad"]),
            ("name_change", "Text", null, ["msctls_statusbar32", "Notepad"]),
        }).ToList();
        var kept = events.Where(e => !(W.IsChrome(e.classes) || W.IsChromeElement(e.ct, e.path))).ToList();
        Assert.Equal(5, kept.Count);
        Assert.All(kept, e => Assert.Equal("value_change", e.verb));
    }
}

/// <summary>Tray check: explorer.exe (allowed by the tray's defaults) reported "Action Center, 2 new notifications"
/// value changes from the taskbar again and again.</summary>
public class ShellChromeTests
{
    [Theory]
    [InlineData(new[] { "Shell_TrayWnd" }, true)]                                              // taskbar itself
    [InlineData(new[] { "TrayButton", "Shell_TrayWnd" }, true)]                                // Action Center button
    [InlineData(new[] { "ToolbarWindow32", "SysPager", "TrayNotifyWnd", "Shell_TrayWnd" }, true)] // notification icons
    [InlineData(new[] { "Shell_SecondaryTrayWnd" }, true)]                                     // taskbar on a second monitor
    [InlineData(new[] { "ToolbarWindow32", "NotifyIconOverflowWindow" }, true)]                // hidden icons flyout
    [InlineData(new[] { "DirectUIHWND", "DUIViewWndClassName", "ShellTabWindowClass", "CabinetWClass" }, false)] // File Explorer
    [InlineData(new[] { "Edit", "Notepad" }, false)]
    public void ShellTaskbarAndNotificationAreaAreChrome(string[] classes, bool chrome) =>
        Assert.Equal(chrome, W.IsChrome(classes));
}
