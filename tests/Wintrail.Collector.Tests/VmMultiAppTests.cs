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
        Assert.True(W.IsOfficeCommandBar(["NetUIHWND", "NUIPane", "MsoWorkPane", "MsoCommandBar", "MsoCommandBarDock", "XLMAIN"]));
        Assert.False(W.IsOfficeCommandBar(["EXCEL6", "XLDESK", "XLMAIN"]));             // the formula bar / cells
        Assert.False(W.IsOfficeCommandBar(["NetUIHWND", "NUIDialog"]));                 // dialog content is NetUI too
        // paths of seq 110–122 (Font, Font Size, Fill Color, Number Format, Zoom …)
        Assert.True(W.IsOfficeCommandBarPath("/Pane/ToolBar/Pane[@Name='Ribbon']/Pane/Pane/Pane[@Name='Ribbon']/Edit[@Name='Font']"));
        Assert.True(W.IsOfficeCommandBarPath("/Pane/ToolBar/Pane[@Name='Status Bar']/Pane/Pane[@Name='Status Bar']/Slider[@Name='Zoom']"));
        Assert.True(W.IsOfficeCommandBarPath("/Pane/ToolBar/Pane[@Name='リボン']/Pane"));
        Assert.False(W.IsOfficeCommandBarPath("/Pane/Pane[@AutomationId='1']/ScrollBar[@Name='Vertical']"));
        Assert.False(W.IsOfficeCommandBarPath("/Pane[@Name='Save your changes to this file?']/Pane/Edit[@Name='File name']"));
        Assert.False(W.IsOfficeCommandBarPath(null));
        Assert.False(new DesktopOptions().OfficeCommandBars);                         // dropped by default
    }
}
