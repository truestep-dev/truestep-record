using System.Text.Json;
using System.Text.Json.Nodes;
using Truestep.Record.Browser;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Desktop;
using Truestep.Record.Collector.Sources.Lineage;
using Xunit;

namespace Truestep.Record.Collector.Tests;

/// <summary>The recorder side of lineage (docs/lineage.md): the platform-independent parts.</summary>
public class LineageRecorderTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 14, 0, 0, TimeSpan.FromHours(9));
    private static readonly byte[] Key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

    // ---- prompt kinds: the shared vectors the browser extension runs too

    [Fact]
    public void PromptClassifierGivesTheSharedVectors()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(Repo.Root, "tests", "shared", "prompt-kind-vectors.json")));
        int n = 0;
        foreach (var v in doc.RootElement.EnumerateArray())
        {
            var text = v.GetProperty("text").GetString()!;
            Assert.True(v.GetProperty("kind").GetString() == PromptClassifier.Classify(text), $"\"{text}\": expected {v.GetProperty("kind").GetString()}, got {PromptClassifier.Classify(text)}");
            n++;
        }
        Assert.True(n >= 20);
        Assert.Equal("other", PromptClassifier.Classify(null));
    }

    // ---- capture region → windows (z-order, occlusion, at most 3)

    private static TopWindow W(long h, string exe, int l, int t, int r, int b) => new(h, (int)h, exe, exe + " window", new CaptureRect(l, t, r, b));

    [Fact]
    public void CaptureRegionPicksTheVisibleWindowsLargestFirst()
    {
        // z-order topmost first: a small dialog over the order app, the order app, a browser behind both, the desktop
        var z = new List<TopWindow>
        {
            W(1, "Dialog.exe", 100, 100, 200, 200),
            W(2, "OrderApp.exe", 0, 0, 800, 600),
            W(3, "msedge.exe", 0, 0, 1600, 900),
            W(4, "explorer.exe", 0, 0, 1920, 1080),
        };
        // the region lies inside the order app, partly under the dialog: the browser behind is hidden there
        var hits = CaptureRegion.Select(z, new CaptureRect(50, 50, 450, 250));
        Assert.Equal(["OrderApp.exe", "Dialog.exe"], hits.Select(h => h.Window.Exe));
        Assert.True(hits[0].Share > hits[1].Share);
        // a region across the order app's right edge: the browser shows there
        var across = CaptureRegion.Select(z, new CaptureRect(600, 100, 1000, 300));
        Assert.Equal(["OrderApp.exe", "msedge.exe"], across.Select(h => h.Window.Exe).Order(StringComparer.Ordinal));
        // at most three, never an empty region
        var many = CaptureRegion.Select(z, new CaptureRect(0, 0, 1920, 1080));
        Assert.Equal(3, many.Count);
        Assert.Empty(CaptureRegion.Select(z, new CaptureRect(5, 5, 5, 90)));
        Assert.Empty(CaptureRegion.Select([], new CaptureRect(0, 0, 10, 10)));
    }

    [Fact]
    public void CaptureRectsAreRoundedAndDragsTellRegionsFromClicks()
    {
        var r = CaptureRect.FromCorners(483, 219, 1121, 418);
        Assert.Equal(new CaptureRect(480, 216, 1120, 416), r.Rounded());
        Assert.True(CaptureRegion.IsDrag(r));
        Assert.False(CaptureRegion.IsDrag(CaptureRect.FromCorners(10, 10, 13, 12)));
        Assert.Equal((802, 318), CaptureRegion.Centre(r));
    }

    [Fact]
    public void DibHeaderGivesTheImageSizeOnly()
    {
        var header = new byte[40];
        BitConverter.GetBytes(40u).CopyTo(header, 0);
        BitConverter.GetBytes(640).CopyTo(header, 4);
        BitConverter.GetBytes(-200).CopyTo(header, 8); // top-down bitmap
        Assert.Equal((640, 200), CaptureRegion.DibSize(header));
        Assert.Null(CaptureRegion.DibSize(header.AsSpan(0, 8)));
        BitConverter.GetBytes(7u).CopyTo(header, 0);
        Assert.Null(CaptureRegion.DibSize(header));
    }

    [Fact]
    public void CapturePayloadMarksNotRecordedApps()
    {
        var p = CaptureRegion.Payload("ScreenClippingHost.exe", "region", CaptureRect.FromCorners(483, 219, 1121, 418),
            [CaptureRegion.CapturedEntry(true, @"C:\Apps\OrderApp.exe", "w1", "受注入力", "e6"), CaptureRegion.CapturedEntry(false, "KeePass.exe", "w2", "secret", null)],
            4711, (640, 200));
        Assert.Equal("""{"kind":"ScreenCapture","tool":"ScreenClippingHost.exe","mode":"region","rect":{"x":480,"y":216,"width":640,"height":200},"captured":[{"exe":"OrderApp.exe","windowRef":"w1","title":"受注入力","elementRef":"e6"},{"exe":"(not recorded app)"}],"clipSeq":4711,"imageWidth":640,"imageHeight":200}""",
            p.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }

    // ---- commands, tools, captures from the clipboard

    [Theory]
    [InlineData("貼り付け", 50031, "paste")]
    [InlineData("貼り付け (Ctrl+V)", 50011, "paste")]
    [InlineData("&Paste\tCtrl+V", 50011, "paste")]
    [InlineData("Copy", 50000, "copy")]
    [InlineData("コピー", 50000, "copy")]
    [InlineData("切り取り(T)", 50011, "cut")]
    [InlineData("形式を選択して貼り付け", 50011, null)]
    [InlineData("Paste Special…", 50011, null)]
    [InlineData("Copy link", 50011, null)]
    [InlineData("Paste", 50004, null)] // an edit named Paste is not a command
    public void ClipboardCommandsByName(string name, int controlType, string? verb) =>
        Assert.Equal(verb, ClipboardCommands.Classify(name, controlType));

    [Fact]
    public void ToolsAndCaptureCompletion()
    {
        Assert.True(ToolCatalog.IsCaptureOverlay("screenclippinghost.exe"));
        Assert.True(ToolCatalog.IsCaptureOverlay(@"C:\Program Files\PowerToys\PowerToys.TextExtractor.exe"));
        Assert.False(ToolCatalog.IsCaptureOverlay("ONENOTE.EXE"));
        Assert.True(ToolCatalog.IsAiChatApp("ChatGPT.exe"));
        Assert.True(ClipboardLineage.IsLineageTool("TextInputHost.exe"));
        Assert.False(ClipboardLineage.IsLineageTool("EXCEL.EXE"));
        Assert.False(ClipboardLineage.IsLineageTool("ONENOTE.EXE"));
        var pending = new PendingCapture(T0, "PrintScreen", "fullscreen", null, []);
        Assert.Equal("ScreenClippingHost.exe", ClipboardLineage.CaptureFor(null, "ScreenClippingHost.exe", bitmap: true, text: false));
        Assert.Equal("PrintScreen", ClipboardLineage.CaptureFor(pending, null, bitmap: true, text: false));
        Assert.Null(ClipboardLineage.CaptureFor(null, "mspaint.exe", bitmap: true, text: false));
        Assert.Equal("PowerToys.TextExtractor.exe", ClipboardLineage.CaptureFor(null, "PowerToys.TextExtractor.exe", bitmap: false, text: true));
        Assert.Null(ClipboardLineage.CaptureFor(null, "ScreenClippingHost.exe", bitmap: false, text: true)); // text without a capture of its own
        Assert.Equal("ShareX.exe", ClipboardLineage.CaptureFor(pending with { Tool = "ShareX.exe" }, "ShareX.exe", bitmap: false, text: true));
    }

    [Fact]
    public void PendingCapturesExpire()
    {
        var s = new LineageState();
        s.StartCapture(new PendingCapture(T0, "PrintScreen", "fullscreen", null, []));
        Assert.Null(s.TakeCapture(T0 + LineageState.CaptureWait + TimeSpan.FromSeconds(1)));
        s.StartCapture(new PendingCapture(T0, "PrintScreen", "fullscreen", null, []));
        Assert.NotNull(s.TakeCapture(T0 + TimeSpan.FromSeconds(2)));
        Assert.Null(s.TakeCapture(T0 + TimeSpan.FromSeconds(2))); // taken once
        s.HistoryOpened(T0);
        Assert.True(s.HistoryOpenSince(T0 + TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(15)));
        Assert.False(s.HistoryOpenSince(T0 + TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15)));
        s.NoteClipboard(7, true);
        Assert.True(s.IsBitmap(7));
        Assert.Null(s.IsBitmap(8));
    }

    // ---- capture arming (review major 1): only the overlay, only its own press / release

    private static readonly CaptureRect Screen = new(0, 0, 1920, 1080);

    [Fact]
    public void OnlyATopmostFullScreenOverlayArms()
    {
        Assert.True(CaptureArming.IsOverlay("ShareX.exe", topmost: true, new CaptureRect(0, 0, 1920, 1080), Screen, Screen));
        Assert.True(CaptureArming.IsOverlay("ScreenClippingHost.exe", topmost: false, new CaptureRect(-8, -8, 1928, 1088), Screen, Screen));
        // the ShareX / Greenshot editor, maximized: not the whole screen (taskbar), not topmost
        Assert.False(CaptureArming.IsOverlay("ShareX.exe", topmost: false, new CaptureRect(0, 0, 1920, 1040), Screen, Screen));
        Assert.False(CaptureArming.IsOverlay("ShareX.exe", topmost: true, new CaptureRect(100, 100, 900, 700), Screen, Screen));
        Assert.False(CaptureArming.IsOverlay("mspaint.exe", topmost: true, Screen, Screen, Screen));
    }

    [Fact]
    public void StrokesInAnEditorAndMissedReleasesGiveNoRegion()
    {
        var a = new CaptureArming();
        // an editor in front: presses and releases there are never a region
        a.Foreground(0x20, isOverlay: false, "ShareX.exe", T0);
        Assert.False(a.Down(false, 10, 10, T0));
        Assert.Null(a.Up(false, 300, 300, T0.AddSeconds(1)));
        // the overlay: press and release in it give the region
        a.Foreground(0x30, isOverlay: true, "ShareX.exe", T0.AddSeconds(2));
        Assert.Equal(0x30, a.OverlayHwnd);
        Assert.True(a.Down(true, 100, 100, T0.AddSeconds(3)));
        Assert.Equal(new CaptureRect(100, 100, 400, 300), a.Up(true, 400, 300, T0.AddSeconds(4)));
        // a release without its press (missed), or outside the overlay, gives nothing
        Assert.Null(a.Up(true, 500, 500, T0.AddSeconds(5)));
        Assert.True(a.Down(true, 100, 100, T0.AddSeconds(6)));
        Assert.Null(a.Up(false, 400, 300, T0.AddSeconds(7)));
        // the overlay goes away between press and release: disarmed, and the hook saw the release elsewhere
        Assert.True(a.Down(true, 100, 100, T0.AddSeconds(8)));
        a.Foreground(0x40, isOverlay: false, "notepad.exe", T0.AddSeconds(9));
        Assert.Equal(0, a.OverlayHwnd);
        Assert.Null(a.Up(false, 400, 300, T0.AddSeconds(9)));
        Assert.False(a.OverlayClosedLongAgo(T0.AddSeconds(10)));
        Assert.True(a.OverlayClosedLongAgo(T0.AddSeconds(13)));
        Assert.False(a.OverlayClosedLongAgo(T0.AddSeconds(14))); // once
        // an overlay left in front too long is disarmed
        a.Foreground(0x30, isOverlay: true, "ShareX.exe", T0.AddSeconds(20));
        a.Tick(T0.AddSeconds(20) + CaptureArming.MaxArmed + TimeSpan.FromSeconds(1));
        Assert.Equal(0, a.OverlayHwnd);
    }

    [Fact]
    public void AReleaseTheHookSawInTheOverlayCountsAfterTheOverlayClosed()
    {
        // VM 2026-11-22, classic Snipping Tool: the tool closes its overlay on the release; the consumer can see that
        // foreground change before it handles the queued release, which the hook saw in the overlay
        var a = new CaptureArming();
        a.Foreground(0x30, isOverlay: true, "SnippingTool.exe", T0);
        Assert.True(a.Down(true, 100, 100, T0.AddSeconds(1)));
        Assert.True(a.PressPending);
        a.Foreground(0x31, isOverlay: false, "SnippingTool.exe", T0.AddSeconds(2)); // the editor
        Assert.Equal(0, a.OverlayHwnd);
        Assert.True(a.PressPending);
        Assert.Equal("SnippingTool.exe", a.PressTool);
        Assert.Equal(new CaptureRect(100, 100, 400, 300), a.Up(true, 400, 300, T0.AddSeconds(2)));
        Assert.False(a.PressPending);
        // a press elsewhere afterwards clears nothing it should not, and a new press outside an overlay is no press
        Assert.False(a.Down(false, 10, 10, T0.AddSeconds(3)));
        Assert.False(a.PressPending);
        Assert.Null(a.Up(true, 400, 300, T0.AddSeconds(3)));
    }

    [Fact]
    public void AnOverlayThatComesToTheFrontUnderAHeldButtonTakesOverThePress()
    {
        // VM 2026-11-22, classic Snipping Tool: the press lands on the dimmed screen while the toolbar is still in front;
        // the capture form (the overlay) comes to the front during the drag
        var a = new CaptureArming();
        a.Foreground(0x20, isOverlay: false, "SnippingTool.exe", T0);
        Assert.False(a.Down(false, 98, 108, T0.AddMilliseconds(100)));
        Assert.True(a.Foreground(0x21, isOverlay: true, "SnippingTool.exe", T0.AddMilliseconds(150), buttonDown: true));
        Assert.Equal("SnippingTool.exe", a.PressTool);
        Assert.Equal(new CaptureRect(98, 108, 318, 248), a.Up(true, 318, 248, T0.AddSeconds(1)));
        // without the button held, or a press too long ago: no region
        var b = new CaptureArming();
        b.Down(false, 98, 108, T0);
        Assert.False(b.Foreground(0x21, isOverlay: true, "SnippingTool.exe", T0.AddMilliseconds(150), buttonDown: false));
        Assert.Null(b.Up(true, 318, 248, T0.AddSeconds(1)));
        var c = new CaptureArming();
        c.Down(false, 98, 108, T0);
        c.Tick(T0 + CaptureArming.AdoptWithin + TimeSpan.FromMilliseconds(10)); // forgotten
        Assert.False(c.Foreground(0x21, isOverlay: true, "SnippingTool.exe", T0.AddSeconds(2), buttonDown: true));
        // a press in an overlay is never also kept as "the last press elsewhere"
        var d = new CaptureArming();
        d.Foreground(0x30, isOverlay: true, "ShareX.exe", T0);
        Assert.True(d.Down(true, 1, 1, T0.AddMilliseconds(10)));
        d.Up(true, 100, 100, T0.AddMilliseconds(500));
        Assert.False(d.Foreground(0x31, isOverlay: true, "ShareX.exe", T0.AddMilliseconds(600), buttonDown: true));
    }

    [Fact]
    public void AWinShiftSPlaceholderIsNotARegion()
    {
        var key = new PendingCapture(T0, "ScreenClippingHost.exe", "unknown", null, []);
        Assert.False(ClipboardLineage.HasRegion(key, "ScreenClippingHost.exe"));
        Assert.True(ClipboardLineage.HasRegion(key with { Mode = "region", Rect = new CaptureRect(0, 0, 8, 8) }, "screenclippinghost.exe"));
        Assert.False(ClipboardLineage.HasRegion(key with { Mode = "region" }, "SnippingTool.exe"));
        Assert.False(ClipboardLineage.HasRegion(null, "SnippingTool.exe"));
    }

    [Fact]
    public void MenuItemsKeepTheirNamesOnlyAsCommands()
    {
        // review M1: spelling suggestions (typed words), recent files and people are menu items too
        var menu = new[]
        {
            Box("Paste Options:", 50026, 0, 0, 200, 60), Box("Keep Text Only", 50007, 10, 30, 40, 60),
            Box("Copy", 50011, 0, 70, 200, 90), Box("Delete...", 50011, 0, 90, 200, 110), Box("削除", 50011, 0, 110, 200, 130),
            Box("Yamada Taro", 50011, 0, 130, 200, 150), Box("請求書_山田様.xlsx", 50011, 0, 150, 200, 170), Box("recieve", 50011, 0, 170, 200, 190),
        };
        Assert.Equal("Keep Text Only", PopupMenus.RecordedName(menu[1], menu));
        Assert.Equal("Copy", PopupMenus.RecordedName(menu[2], menu));
        Assert.Equal("Delete...", PopupMenus.RecordedName(menu[3], menu));
        Assert.Equal("削除", PopupMenus.RecordedName(menu[4], menu));
        Assert.Null(PopupMenus.RecordedName(menu[5], menu));
        Assert.Null(PopupMenus.RecordedName(menu[6], menu));
        Assert.Null(PopupMenus.RecordedName(menu[7], menu)); // a spelling suggestion
    }

    [Fact]
    public void MenuHitsAreOnScreenInsideTheMenuAndNotTheGroupHeader()
    {
        var offscreen = Box("Keep Text Only", 50007, 10, 30, 40, 60);
        offscreen.Info.IsOffscreen = true;
        var header = Box("Paste Options:", 50011, 0, 0, 200, 28); // a header exposed as a menu item
        var menu = new[] { Box("Paste Options:", 50026, 0, 0, 200, 60), header, offscreen, Box("Values", 50007, 50, 30, 80, 60) };
        Assert.Null(PopupMenus.Hit(menu, 20, 45)); // the only item there is off screen
        Assert.Equal("Values", PopupMenus.Hit(menu, 60, 45)!.Info.Name);
        Assert.Null(PopupMenus.Hit(menu, 60, 45, menu: new CaptureRect(100, 0, 300, 200))); // outside the menu window
        Assert.Null(PopupMenus.Command(header, menu)); // the group's header is no paste
        Assert.Equal("paste", PopupMenus.Command(menu[3], menu));
        Assert.True(PopupMenus.MaxVisitedHeavy < PopupMenus.MaxVisited);
    }

    [Fact]
    public void ADelegatedChangeStandsForTheToolOnlyWithWhatTheToolMakes()
    {
        // review M3 / m5: without a pending capture the source skips it; with one, only an image (or OCR text) is the tool's
        Assert.True(ClipboardLineage.DelegatedFits("ScreenClippingHost.exe", bitmap: true, text: false));
        Assert.True(ClipboardLineage.DelegatedFits("ScreenClippingHost.exe", bitmap: false, text: true)); // its text action (alsoOcr)
        Assert.True(ClipboardLineage.DelegatedFits("PowerToys.TextExtractor.exe", bitmap: false, text: true));
        Assert.False(ClipboardLineage.DelegatedFits("ShareX.exe", bitmap: false, text: true) && ToolCatalog.Of("ShareX.exe")?.AlsoOcr != true);
        Assert.False(ClipboardLineage.DelegatedFits("ScreenClippingHost.exe", bitmap: false, text: false)); // files, HTML, …
    }

    [Fact]
    public void EmptyChangesAreAliasesOnlyOfTheSameOwnerShortlyBefore()
    {
        // review m4
        Assert.True(ClipboardLineage.AliasEmpty(100, T0, 100, T0.AddSeconds(1)));
        Assert.False(ClipboardLineage.AliasEmpty(100, T0, 200, T0.AddSeconds(1))); // another owner
        Assert.False(ClipboardLineage.AliasEmpty(100, T0, 100, T0.AddSeconds(5))); // too late: the clipboard was emptied
        Assert.False(ClipboardLineage.AliasEmpty(0, T0, 0, T0.AddSeconds(1)));
        Assert.False(ClipboardLineage.AliasEmpty(100, null, 100, T0));
    }

    [Fact]
    public void APressCaughtByTheToolbarInAFlickerIsTakenOverWhileHeld()
    {
        // VM 2026-11-22 (final build): the consumer never saw the toolbar in front; the hook did, at the press
        var a = new CaptureArming();
        a.Foreground(0x21, isOverlay: true, "SnippingTool.exe", T0);
        Assert.False(a.Down(false, 46, 56, T0.AddMilliseconds(500)));
        Assert.False(a.AdoptHeldPress(0x21, T0.AddMilliseconds(510), buttonDown: false)); // released already
        Assert.True(a.AdoptHeldPress(0x21, T0.AddMilliseconds(520), buttonDown: true));
        Assert.False(a.AdoptHeldPress(0x21, T0.AddMilliseconds(530), buttonDown: true)); // once
        Assert.Equal(new CaptureRect(46, 56, 266, 196), a.Up(true, 266, 196, T0.AddSeconds(2)));
        // not when another window is in front, nor for an old press
        var b = new CaptureArming();
        b.Foreground(0x21, isOverlay: true, "SnippingTool.exe", T0);
        b.Down(false, 1, 1, T0.AddMilliseconds(10));
        Assert.False(b.AdoptHeldPress(0x99, T0.AddMilliseconds(20), buttonDown: true));
        Assert.False(b.AdoptHeldPress(0x21, T0.AddSeconds(3), buttonDown: true));
    }

    [Fact]
    public void TheClipboardServicesReRendersOfACaptureAreAliases()
    {
        Assert.True(ClipboardLineage.AliasDelegated(T0, T0.AddSeconds(2)));
        Assert.False(ClipboardLineage.AliasDelegated(T0, T0.AddSeconds(10)));
        Assert.False(ClipboardLineage.AliasDelegated(null, T0));
    }

    [Fact]
    public void TheClassicSnippingToolOverlayArms()
    {
        // Microsoft-Windows-SnipperCaptureForm: 0,0-640,480 on a 640x480 screen, WS_EX_TOPMOST | WS_EX_TOOLWINDOW
        var screen = new CaptureRect(0, 0, 640, 480);
        Assert.True(CaptureArming.IsOverlay(@"C:\Windows\System32\SnippingTool.exe", topmost: true, screen, screen, screen));
        // its toolbar and editor do not
        Assert.False(CaptureArming.IsOverlay("SnippingTool.exe", topmost: false, new CaptureRect(170, 191, 585, 315), screen, screen));
        Assert.False(CaptureArming.IsOverlay("SnippingTool.exe", topmost: false, new CaptureRect(0, 0, 519, 440), screen, screen));
    }

    [Fact]
    public void TheClipboardServiceIsNotAnOwner()
    {
        // VM 2026-11-22: Win+Shift+S puts its image on the clipboard through the clipboard user service
        Assert.True(ClipboardLineage.IsDelegatedOwner(@"C:\Windows\system32\svchost.exe", "CLIPBRDWNDCLASS"));
        Assert.False(ClipboardLineage.IsDelegatedOwner("EXCEL.EXE", "CLIPBRDWNDCLASS")); // Excel's own OLE clipboard
        Assert.False(ClipboardLineage.IsDelegatedOwner("svchost.exe", "SomeOtherWindow"));
        Assert.False(ClipboardLineage.IsDelegatedOwner(null, "CLIPBRDWNDCLASS"));
        var snip = new PendingCapture(T0, "ScreenClippingHost.exe", "region", new CaptureRect(0, 0, 200, 100), []);
        Assert.Equal("ScreenClippingHost.exe", ClipboardLineage.DelegatedTool(snip));
        Assert.Null(ClipboardLineage.DelegatedTool(snip with { Tool = ClipboardLineage.PrintScreenOwner }));
        Assert.Null(ClipboardLineage.DelegatedTool(null));
        // the delegated change then completes the snipping capture like the tool's own image
        Assert.Equal("ScreenClippingHost.exe", ClipboardLineage.CaptureFor(snip, ClipboardLineage.DelegatedTool(snip), bitmap: true, text: false));
        Assert.True(ClipboardLineage.IsLineageTool(ClipboardLineage.DelegatedTool(snip)));
    }

    [Fact]
    public void EmptyClipboardChangesAreAliasesOfTheContentBefore()
    {
        Assert.True(ClipboardLineage.IsEmptyRender([], null));
        Assert.False(ClipboardLineage.IsEmptyRender([], "clipboard_timeout")); // not read: nothing is known
        Assert.False(ClipboardLineage.IsEmptyRender(["CF_UNICODETEXT"], null));
        // Excel: copy (number 327) is recorded; its empty re-render 328 is not; a paste reading 328 links to 327
        var s = new LineageState();
        s.Alias(328, 327);
        Assert.Equal(327, s.Canonical(328));
    }

    private static MenuBox Box(string? name, int type, int l, int t, int r, int b) =>
        new(new ElementInfo { Name = name, ControlTypeId = type }, new CaptureRect(l, t, r, b));

    /// <summary>Excel's cell context menu as read on the VM (640x480; 2026-11-22).</summary>
    private static readonly MenuBox[] ExcelCellMenu =
    [
        Box("Context Menu", 50009, 205, 0, 425, 440),
        Box("Cut", 50011, 205, 33, 425, 61),
        Box("Copy", 50011, 205, 61, 425, 89),
        Box("Paste Options:", 50026, 236, 92, 424, 150),
        Box("Keep Source Formatting", 50007, 236, 120, 268, 152),
        Box("Keep Text Only", 50007, 236, 120, 268, 152),
        Box("Values", 50007, 270, 120, 302, 152),
        Box("Picture", 50007, 304, 120, 336, 152),
        Box("Paste Special...", 50011, 205, 153, 425, 181),
        Box("Number", 50011, 205, 300, 425, 328),
    ];

    [Fact]
    public void PasteOptionsInAContextMenuArePastes()
    {
        var hit = PopupMenus.Hit(ExcelCellMenu, 252, 136);
        Assert.NotNull(hit);
        Assert.Equal("paste", PopupMenus.Command(hit!, ExcelCellMenu));
        Assert.Equal("paste", PopupMenus.Command(PopupMenus.Hit(ExcelCellMenu, 285, 136)!, ExcelCellMenu)); // Values
        Assert.Equal("paste", PopupMenus.Command(PopupMenus.Hit(ExcelCellMenu, 320, 136)!, ExcelCellMenu)); // Picture
        Assert.Equal("copy", PopupMenus.Command(PopupMenus.Hit(ExcelCellMenu, 300, 75)!, ExcelCellMenu));
        Assert.Equal("cut", PopupMenus.Command(PopupMenus.Hit(ExcelCellMenu, 300, 45)!, ExcelCellMenu));
        Assert.Null(PopupMenus.Command(PopupMenus.Hit(ExcelCellMenu, 300, 165)!, ExcelCellMenu)); // Paste Special… opens a dialog
        Assert.Null(PopupMenus.Command(PopupMenus.Hit(ExcelCellMenu, 300, 310)!, ExcelCellMenu)); // Number
        // "Values" / "Picture" outside a Paste Options group are not commands
        Assert.Null(PopupMenus.Command(Box("Values", 50007, 0, 0, 10, 10), [Box("Values", 50007, 0, 0, 10, 10)]));
        Assert.Null(PopupMenus.Hit(ExcelCellMenu, 600, 300)); // outside the menu
        Assert.True(PopupMenus.IsMenuWindowClass("Net UI Tool Window"));
        Assert.False(PopupMenus.IsMenuWindowClass("XLMAIN"));
        // the Japanese group name
        var ja = new[] { Box("貼り付けのオプション:", 50026, 0, 0, 100, 40), Box("テキストのみ保持", 50007, 0, 10, 30, 40) };
        Assert.Equal("paste", PopupMenus.Command(ja[1], ja));
    }

    [Fact]
    public void OfficeRangeCopiesAreNotImagesAndCapturesBelongToTheirOwner()
    {
        Assert.False(LineageState.IsBitmapFormats(["CF_BITMAP", "CF_UNICODETEXT", "Biff12", "HTML Format"])); // Excel cells
        Assert.True(LineageState.IsBitmapFormats(["CF_DIB", "HTML Format"])); // a browser's Copy image
        Assert.True(LineageState.IsBitmapFormats(["CF_DIB", "CF_BITMAP", "PNG"]));
        var s = new LineageState();
        s.StartCapture(new PendingCapture(T0, "ShareX.exe", "region", null, []));
        Assert.Null(s.TakeCapture(T0.AddSeconds(1), "ScreenClippingHost.exe")); // another tool's image: stays pending
        Assert.NotNull(s.TakeCapture(T0.AddSeconds(1), "ShareX.exe"));
        s.StartCapture(new PendingCapture(T0, "ShareX.exe", "region", null, []));
        s.CancelCapture(); // Escape / overlay closed
        Assert.Null(s.Capture);
        // PrintScreen: only an ownerless image completes it, never an application's
        var print = new PendingCapture(T0, "PrintScreen", "fullscreen", null, []);
        Assert.Equal("PrintScreen", ClipboardLineage.CaptureFor(print, null, bitmap: true, text: false));
        Assert.Null(ClipboardLineage.CaptureFor(print, "EXCEL.EXE", bitmap: true, text: false));
        Assert.True(ClipboardLineage.IsLineageTool("PrintScreen"));
    }

    [Fact]
    public void DelayedRenderNumbersStandForTheRecordedUpdate()
    {
        var s = new LineageState();
        s.Alias(42, 41);
        s.Alias(43, 42);
        Assert.Equal(41, s.Canonical(43));
        Assert.Equal(41, s.Canonical(42));
        Assert.Equal(7, s.Canonical(7));
    }

    // ---- desktop AI apps: IME and the composer (review major 5)

    /// <summary>Drives the confirmation like the input consumer (every 15 ms) against a fake composer that is empty
    /// from <paramref name="emptyAt"/> on (null = never): returns the confirmation time, or null.</summary>
    private static int _reads;

    private static DateTimeOffset? Confirm(PromptConfirmations p, PromptCandidate c, TimeSpan? emptyAt)
    {
        p.Add(c);
        _reads = 0;
        for (var now = c.Time; now <= c.Time + TimeSpan.FromSeconds(3); now += TimeSpan.FromMilliseconds(15))
            foreach (var due in p.Due(now))
            {
                _reads++; // one read of the fake composer's emptiness
                if (p.Resolve(due, emptyAt is { } e && now - c.Time >= e, now)) return now;
            }
        return null;
    }

    private static PromptCandidate Candidate(long hwnd = 0x10) =>
        new(T0, hwnd, new RawApp(5, "ChatGPT.exe"), "ChatGPT", "この画像の文字を読み取って", "42.1", KeepText: false);

    [Fact]
    public void APromptIsWrittenOnlyWhenTheComposerEmptied()
    {
        var p = new PromptConfirmations();
        // sent: the composer empties 100 ms later; confirmed at the first check (300 ms), not before
        var at = Confirm(p, Candidate(), TimeSpan.FromMilliseconds(100));
        Assert.NotNull(at);
        Assert.True(at!.Value - T0 >= PromptConfirmations.MinWait && at.Value - T0 < PromptConfirmations.MinWait + TimeSpan.FromMilliseconds(30));
        // sent slowly: confirmed when it empties (800 ms)
        Assert.True(Confirm(p, Candidate(), TimeSpan.FromMilliseconds(800)) is { } slow && slow - T0 >= TimeSpan.FromMilliseconds(800));
        // an IME commit / a line break: the composer keeps its text: nothing, and the candidate is gone
        Assert.Null(Confirm(p, Candidate(), null));
        Assert.Equal(0, p.Count);
        // emptied only after the last check: not a send
        Assert.Null(Confirm(p, Candidate(), TimeSpan.FromSeconds(1.5)));
        Assert.Equal(2, _reads); // at most two reads: +300 ms and +1.2 s
        var slow2 = Confirm(p, Candidate(), TimeSpan.FromMilliseconds(800));
        Assert.True(slow2 is { } s2 && s2 - T0 >= PromptConfirmations.MaxWait && _reads == 2);
        var turns = new AiAppTurns(new RefRegistry(), null);
        Assert.False(turns.HasImages(0x10));
        turns.Pasted(0x10, 5, image: true);
        Assert.True(turns.HasImages(0x10)); // an empty composer with an image may send
    }

    [Fact]
    public void AnUnconfirmedPromptKeepsThePastedImagesAndTheTurn()
    {
        var turns = new AiAppTurns(new RefRegistry(), AiHash.DeriveKey(Key));
        turns.Pasted(0x10, 120, image: true);
        var p = new PromptConfirmations();
        var c = Candidate();
        if (Confirm(p, c, null) != null) turns.Prompt(c.App.Exe, c.Hwnd, c.Title, c.Text, c.KeepText); // not confirmed: not called
        var c2 = Candidate();
        Assert.NotNull(Confirm(p, c2, TimeSpan.Zero));
        var (subject, payload) = turns.Prompt(c2.App.Exe, c2.Hwnd, c2.Title, c2.Text, c2.KeepText);
        Assert.Equal(1, subject.TurnIndex); // the unconfirmed Enter did not count
        Assert.Equal("""[{"kind":"clipboard_image","clipSeq":120}]""", payload["attachments"]!.ToJsonString());
        Assert.Equal("ocr", (string)payload["promptKind"]!);
    }

    [Fact]
    public void OnlyTheComposerSends()
    {
        Assert.True(AiAppAdapters.IsComposer("ChatGPT.exe", "Edit", "prompt-textarea", null));
        Assert.True(AiAppAdapters.IsComposer(@"C:\x\Claude.exe", "Group", null, "ProseMirror break-word"));
        Assert.False(AiAppAdapters.IsComposer("ChatGPT.exe", "Edit", "search", "SearchBox")); // another field of the app
        Assert.False(AiAppAdapters.IsComposer("ChatGPT.exe", "Button", "prompt-textarea", null));
        Assert.False(AiAppAdapters.IsComposer("notepad.exe", "Edit", "prompt-textarea", null));
    }

    // ---- pasted images linked to AI prompts (browser probe)

    private static FusedEvent F(RawEvent e) => new(e, [e.Source], 1);

    private static RawEvent Clip(DateTimeOffset t, long seq, params string[] formats) =>
        new(SourceNames.Clipboard, t, "clipboard_update", new RawSubject("Clipboard")) { App = new RawApp(9, "ScreenClippingHost.exe"), Payload = DesktopEvents.ClipboardPayload(formats, null, null, "ScreenClippingHost.exe", seq, false, null) };

    private static RawEvent Paste(DateTimeOffset t, int pid, long seq) =>
        new(SourceNames.Input, t, "paste", new RawSubject("Element") { Ref = "e1" }) { App = new RawApp(pid, "msedge.exe"), Payload = DesktopEvents.InputPayload("Ctrl+V", seq, null, null, null) };

    private static RawEvent Prompt(DateTimeOffset t, int pid, params string[] attachmentKinds) =>
        new(SourceNames.Browser, t, "ai_prompt", new RawSubject("AiTurn") { Ref = "a1" })
        {
            App = new RawApp(pid, "msedge.exe"),
            Payload = new JsonObject
            {
                ["kind"] = "AiPrompt", ["site"] = "https://chatgpt.com", ["promptKind"] = "ocr", ["promptText"] = "NotRead",
                ["attachments"] = new JsonArray(attachmentKinds.Select(k => (JsonNode)new JsonObject { ["kind"] = k }).ToArray()),
            },
        };

    [Fact]
    public void PastedImagesAreLinkedToThePromptOfTheSameBrowser()
    {
        var l = new LineageLinker();
        l.Apply(F(Clip(T0, 120, "CF_DIB", "CF_BITMAP")));
        l.Apply(F(Clip(T0.AddSeconds(1), 121, "CF_UNICODETEXT")));
        l.Apply(F(Paste(T0.AddSeconds(5), 6120, 121))); // text: not an image
        l.Apply(F(Paste(T0.AddSeconds(6), 7000, 120))); // another process
        l.Apply(F(Paste(T0.AddSeconds(8), 6120, 120)));
        var out1 = l.Apply(F(Prompt(T0.AddSeconds(20), 6120, "clipboard_image", "file")));
        var atts = (JsonArray)out1.Event.Payload!["attachments"]!;
        Assert.Equal(120L, (long)atts[0]!["clipSeq"]!);
        Assert.Null(atts[1]!["clipSeq"]);
        Assert.Equal(1, l.Linked);
        // the next prompt does not reuse the paste
        var out2 = l.Apply(F(Prompt(T0.AddSeconds(40), 6120, "clipboard_image")));
        Assert.Null(((JsonArray)out2.Event.Payload!["attachments"]!)[0]!["clipSeq"]);
    }

    [Fact]
    public void PastedImagesStayWithTheirTab()
    {
        var l = new LineageLinker();
        RawEvent Act(DateTimeOffset t, string tab) =>
            new(SourceNames.Browser, t, "focus", new RawSubject("Element") { Ref = "e9", TopLevelRef = tab }) { App = new RawApp(6120, "msedge.exe") };
        l.Apply(F(Clip(T0, 120, "CF_DIB")));
        l.Apply(F(Clip(T0, 121, "CF_DIB")));
        l.Apply(F(Act(T0.AddSeconds(1), "t1")));
        l.Apply(F(Paste(T0.AddSeconds(2), 6120, 120))); // into t1
        l.Apply(F(Act(T0.AddSeconds(3), "t2")));
        l.Apply(F(Paste(T0.AddSeconds(4), 6120, 121))); // into t2
        var prompt = Prompt(T0.AddSeconds(10), 6120, "clipboard_image") is var p ? p with { Subject = p.Subject with { TopLevelRef = "t1" } } : null;
        var linked = l.Apply(F(prompt!));
        Assert.Equal(120L, (long)((JsonArray)linked.Event.Payload!["attachments"]!)[0]!["clipSeq"]!);
    }

    // ---- desktop AI apps

    [Fact]
    public void DesktopAiPromptsAreClassifiedHashedAndNumbered()
    {
        var refs = new RefRegistry();
        var key = AiHash.DeriveKey(Key);
        var turns = new AiAppTurns(refs, key);
        turns.Pasted(0x10, 120, image: true);
        turns.Pasted(0x10, 121, image: false);
        var (s1, p1) = turns.Prompt(@"C:\Apps\ChatGPT.exe", 0x10, "ChatGPT", "この画像の文字を読み取ってください", keepText: false);
        Assert.Equal("AiTurn", s1.Kind);
        Assert.Equal(1, s1.TurnIndex);
        Assert.Equal(AiHash.Conversation(key, "ChatGPT.exe", "ChatGPT"), s1.ConversationHash);
        Assert.Equal("ChatGPT.exe", (string)p1["site"]!);
        Assert.Equal("ocr", (string)p1["promptKind"]!);
        Assert.Equal(AiHash.Prompt(key, "この画像の文字を読み取ってください"), (string)p1["promptHash"]!);
        Assert.Equal("NotRead", (string)p1["promptText"]!);
        Assert.Equal("""[{"kind":"clipboard_image","clipSeq":120}]""", p1["attachments"]!.ToJsonString());
        Assert.Equal(s1.Ref, turns.LastTurn(0x10));
        var (s2, p2) = turns.Prompt("ChatGPT.exe", 0x10, "ChatGPT", "Translate this into Japanese", keepText: true);
        Assert.Equal(2, s2.TurnIndex);
        Assert.NotEqual(s1.Ref, s2.Ref);
        Assert.Equal("translate", (string)p2["promptKind"]!);
        Assert.Equal("Translate this into Japanese", (string)p2["promptText"]!["text"]!);
        Assert.Empty((JsonArray)p2["attachments"]!);
        // unreadable composer: kind other, no hash
        var (_, p3) = turns.Prompt("ChatGPT.exe", 0x10, "ChatGPT", null, keepText: true);
        Assert.Equal("other", (string)p3["promptKind"]!);
        Assert.Null(p3["promptHash"]);
        Assert.Equal("NotRead", (string)p3["promptText"]!);
        Assert.True(AiAppTurns.IsSendButton("送信", 50000));
        Assert.True(AiAppTurns.IsSendButton("Send message", 50000));
        Assert.False(AiAppTurns.IsSendButton("Send feedback", 50000));
    }

    // ---- privacy filter

    private static PrivacyOptions Opts(params string[] apps) => new()
    {
        AllowedApps = new(apps, StringComparer.OrdinalIgnoreCase),
        HashKey = Key,
        UserProfile = @"C:\Users\someone",
    };

    [Fact]
    public void ScreenCapturesAndToolClipboardsAreKeptWithoutTheirApplication()
    {
        var p = new PrivacyFilter(Opts("OrderApp.exe"));
        var capture = new RawEvent(SourceNames.Clipboard, T0, "screen_capture", new RawSubject("Process") { Name = "ScreenClippingHost.exe" })
        {
            Payload = CaptureRegion.Payload(@"C:\Windows\ScreenClippingHost.exe", "region", null,
                [CaptureRegion.CapturedEntry(true, "OrderApp.exe", "w1234567", "Customer 0312345678 - Orders", null)], 120, null),
        };
        var r = p.Apply(F(capture))!.Event.Payload!;
        Assert.Equal("ScreenClippingHost.exe", (string)r["tool"]!);
        Assert.Equal("w1234567", (string)r["captured"]![0]!["windowRef"]!); // a ref, not a number
        Assert.Equal("Customer [number] - Orders", (string)r["captured"]![0]!["title"]!); // a title, redacted like titles
        Assert.NotNull(p.Apply(F(Clip(T0, 120, "CF_DIB") with { App = null })));
        var history = new RawEvent(SourceNames.Clipboard, T0, "clipboard_update", new RawSubject("Clipboard")) { Payload = DesktopEvents.ClipboardPayload(["CF_UNICODETEXT"], null, null, "TextInputHost.exe", 130, true, null) };
        Assert.NotNull(p.Apply(F(history)));
        var other = history with { Payload = DesktopEvents.ClipboardPayload(["CF_UNICODETEXT"], null, null, "notepad.exe", 131, false, null) };
        Assert.Null(p.Apply(F(other)));
    }

    [Fact]
    public void DesktopPromptTextOnlyInTheValueWindow()
    {
        var turns = new AiAppTurns(new RefRegistry(), AiHash.DeriveKey(Key));
        var (subject, payload) = turns.Prompt("ChatGPT.exe", 1, "ChatGPT", "請求書を読み取って", keepText: true);
        var e = new RawEvent(SourceNames.Input, T0, "ai_prompt", subject) { App = new RawApp(5, @"C:\Apps\ChatGPT.exe"), Payload = payload };
        var outside = new PrivacyFilter(Opts("ChatGPT.exe")).Apply(F(e))!.Event.Payload!;
        Assert.Equal("ChatGPT.exe", (string)outside["site"]!);
        Assert.Equal("NotRead", (string)outside["promptText"]!);
        Assert.Equal("ocr", (string)outside["promptKind"]!);
        var window = new FakePermission(T0.AddMinutes(-1), T0.AddMinutes(10));
        var f = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(["ChatGPT.exe"], StringComparer.OrdinalIgnoreCase), HashKey = Key, ValuePermission = window });
        var inside = f.Apply(F(e))!.Event.Payload!;
        Assert.Equal("請求書を読み取って", (string)inside["promptText"]!["text"]!);
        Assert.True(f.LastHadWindowData);
    }

    // ---- AI chats: message names and conversation titles are content (review majors 6, 7)

    [Fact]
    public void DesktopAiAppMessagesAndTitlesAreDroppedOutsideTheWindow()
    {
        var app = new RawApp(5, @"C:\Apps\ChatGPT.exe", "請求書の読み取り - ChatGPT");
        RawEvent Focus(string controlType, string name) =>
            new(SourceNames.Uia, T0, "focus", new RawSubject("Element")
            {
                Ref = "e3", ControlType = controlType, Name = name,
                Path = "/Group[@Name='請求書の読み取り']/Text[@Name='金額は 12,300 円です']/Button[@Name='コピーする']",
            }) { App = app };
        var outside = new PrivacyFilter(Opts("ChatGPT.exe"));
        var text = outside.Apply(F(Focus("Text", "金額は 12,300 円です")))!.Event;
        Assert.Null(text.Subject.Name);
        Assert.Equal("/Group/Text/Button[@Name='コピーする']", text.Subject.Path);
        Assert.Equal("ChatGPT", text.App!.Title); // the conversation's title is not kept
        Assert.Equal("コピーする", outside.Apply(F(Focus("Button", "コピーする")))!.Event.Subject.Name);
        var title = new RawEvent(SourceNames.WinEvent, T0, "title_change", new RawSubject("Window") { Ref = "w1", Name = "請求書の読み取り - ChatGPT" })
        { App = app, After = new RawValue.Label("請求書の読み取り - ChatGPT") };
        var t = outside.Apply(F(title))!.Event;
        Assert.Equal("ChatGPT", t.Subject.Name);
        Assert.Equal("ChatGPT", ((RawValue.Label)t.After!).Text);
        // inside the value window the message names are kept, and the event is flagged for the short retention
        var inside = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(["ChatGPT.exe"], StringComparer.OrdinalIgnoreCase), HashKey = Key, ValuePermission = new FakePermission(T0.AddMinutes(-1), T0.AddMinutes(5)) });
        Assert.Equal("金額は 12,300 円です", inside.Apply(F(Focus("Text", "金額は 12,300 円です")))!.Event.Subject.Name);
        Assert.True(inside.LastHadWindowData);
        // element table: labels only, the app's name as the title
        Assert.Null(outside.RedactAiStep(new PathStepInfo("Text", Name: "金額は 12,300 円です"), "ChatGPT.exe").Name);
        Assert.Equal("Send", outside.RedactAiStep(new PathStepInfo("Button", Name: "Send"), "ChatGPT.exe").Name);
        Assert.Equal("Total", outside.RedactAiStep(new PathStepInfo("Text", Name: "Total"), "EXCEL.EXE").Name);
    }

    [Fact]
    public void RetentionRedactsAiAppNamesAndPromptTextAndKnowsTheCatalogsApps()
    {
        foreach (var exe in new[] { "ChatGPT.exe", "Claude.exe", "Copilot.exe", "M365Copilot.exe" })
            Assert.Equal(ToolCatalog.IsAiChatApp(exe), Truestep.Record.Store.EventStore.AiChatApps.Contains(exe));
    }

    [Fact]
    public void DesktopEventsInABrowserOnAnAiChatPageLoseTheConversationTitle()
    {
        var titles = new AiTabTitles();
        var p = new PrivacyFilter(new PrivacyOptions
        {
            AllowedApps = new(["msedge.exe"], StringComparer.OrdinalIgnoreCase), HashKey = Key, AiTabTitles = titles,
        });
        var edge = new RawApp(6120, "msedge.exe", "請求書の読み取り - 個人 - Microsoft\u200b Edge");
        RawEvent Desktop(string verb, string title) => new(SourceNames.WinEvent, T0.AddSeconds(1), verb, new RawSubject("Window") { Ref = "w9", Name = title })
        { App = edge with { Title = title }, After = verb == "title_change" ? new RawValue.Label(title) : null };
        // the browser source mapped the extension's tab_activate of a chatgpt.com tab: its raw title is known
        var map = new Sources.Browser.BrowserEventMap(new RefRegistry(), new Truestep.Record.Browser.DomainList(["chatgpt.com"]), () => T0) { AiTitles = titles };
        map.Map(new JsonObject { ["verb"] = "tab_activate", ["url"] = "https://chatgpt.com/c/abc", ["tab"] = 1, ["title"] = "請求書の読み取り", ["t"] = T0.ToUnixTimeMilliseconds() },
            new Sources.Browser.BrowserClient("msedge.exe", 6120));
        var fg = p.Apply(F(Desktop("foreground", edge.Title!)))!.Event;
        Assert.Equal("ChatGPT", fg.App!.Title);
        Assert.Equal("ChatGPT", fg.Subject.Name);
        Assert.Equal("ChatGPT", ((RawValue.Label)p.Apply(F(Desktop("title_change", "請求書の読み取り - Microsoft Edge")))!.Event.After!).Text);
        Assert.Equal("ChatGPT", p.Apply(F(Desktop("foreground", "請求書の読み取り and 2 more pages - Microsoft Edge")))!.Event.App!.Title);
        // another page: its title stays (no marker, not a known AI tab)
        Assert.Equal("受注一覧 - Microsoft Edge", p.Apply(F(Desktop("foreground", "受注一覧 - Microsoft Edge")))!.Event.App!.Title);
        // without the extension: a title that names an AI chat
        var q = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(["chrome.exe"], StringComparer.OrdinalIgnoreCase), HashKey = Key });
        var chrome = new RawEvent(SourceNames.WinEvent, T0, "foreground", new RawSubject("Window") { Ref = "w2", Name = "請求書の読み取り - Claude - Google Chrome" })
        { App = new RawApp(77, "chrome.exe", "請求書の読み取り - Claude - Google Chrome") };
        Assert.Equal("Claude", q.Apply(F(chrome))!.Event.App!.Title);
        // windows under a capture and the element table
        var cap = new RawEvent(SourceNames.Clipboard, T0, "screen_capture", new RawSubject("Process") { Name = "ScreenClippingHost.exe" })
        {
            Payload = CaptureRegion.Payload("ScreenClippingHost.exe", "region", null,
                [CaptureRegion.CapturedEntry(true, "msedge.exe", "w9", "請求書の読み取り - ChatGPT - Microsoft Edge", null)], 5, null),
        };
        Assert.Equal("ChatGPT", (string)q.Apply(F(cap))!.Event.Payload!["captured"]![0]!["title"]!);
        Assert.Equal("Gemini", PrivacyFilter.AiTitleMarker("x - Gemini"));
        Assert.Null(PrivacyFilter.AiTitleMarker("受注一覧 - Microsoft Edge"));
    }

    [Fact]
    public void NameChangesOfAiAppMessagesAreNotKept()
    {
        var p = new PrivacyFilter(Opts("ChatGPT.exe"));
        var e = new RawEvent(SourceNames.Uia, T0, "name_change", new RawSubject("Element") { Ref = "e5", ControlType = "Text", Name = "途中の回答" })
        { App = new RawApp(5, "ChatGPT.exe"), Before = new RawValue.Label("途中"), After = new RawValue.Label("途中の回答") };
        var r = p.Apply(F(e))!.Event;
        Assert.IsType<RawValue.NotRead>(r.After);
        Assert.IsType<RawValue.NotRead>(r.Before);
        var button = e with { Subject = e.Subject with { ControlType = "Button" }, After = new RawValue.Label("停止") };
        Assert.Equal("停止", ((RawValue.Label)p.Apply(F(button))!.Event.After!).Text);
    }

    [Fact]
    public void AnOverlayCoveringASecondaryMonitorArms()
    {
        var second = new CaptureRect(1920, 0, 3840, 1080);
        Assert.True(CaptureArming.IsOverlay("ShareX.exe", topmost: true, second, Screen, new CaptureRect(0, 0, 3840, 1080), second));
        Assert.False(CaptureArming.IsOverlay("ShareX.exe", topmost: false, second, Screen, new CaptureRect(0, 0, 3840, 1080), second));
    }

    [Fact]
    public void TheExtensionsTitleMayArriveAfterTheDesktopForeground()
    {
        // the desktop foreground (time T0) is pushed first; the extension's report of the tab arrives 0.8 s later, while
        // the fused event is still held (1.5 s): the title is recognised when the held event reaches the filter
        var titles = new AiTabTitles();
        var p = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(["chrome.exe"], StringComparer.OrdinalIgnoreCase), HashKey = Key, AiTabTitles = titles });
        var fusion = new FusionStage(hold: TimeSpan.FromMilliseconds(1500));
        var fg = new RawEvent(SourceNames.WinEvent, T0, "foreground", new RawSubject("Window") { Ref = "w1", Name = "見積の確認 - Google Chrome" })
        { App = new RawApp(77, "chrome.exe", "見積の確認 - Google Chrome") };
        Assert.Empty(fusion.Push(fg));
        Assert.Empty(fusion.FlushExpired(T0.AddMilliseconds(800)));
        titles.Add("chrome.exe", "見積の確認", "Claude"); // the browser source maps the late report
        var out1 = Assert.Single(fusion.FlushExpired(T0.AddSeconds(2)));
        Assert.Equal("Claude", p.Apply(out1)!.Event.App!.Title);
    }

    [Theory]
    [InlineData("見積 - Google Chrome", "見積")]
    [InlineData("見積 - Personal - Microsoft\u200b Edge", "見積 - Personal|見積")]
    [InlineData("見積 and 3 more pages - Microsoft Edge", "見積")]
    [InlineData("見積 and 1 more page - Profile 1 - Microsoft​ Edge", "見積 and 1 more page - Profile 1|見積")]
    [InlineData("見積 他 3 ページ - Microsoft Edge", "見積")]
    [InlineData("ChatGPT", "ChatGPT")]
    public void BrowserSuffixesAreStripped(string title, string expected) =>
        Assert.Equal(expected.Split('|'), AiTabTitles.Stripped(title));

    [Fact]
    public void TitlesTheExtensionRedactedMatchTheRawWindowTitle()
    {
        var t = new AiTabTitles();
        // the extension redacted the tab title (digit run, e-mail) before reporting it
        t.Add("msedge.exe", "注文 [number] の確認 [email]  への返信", "ChatGPT");
        Assert.Equal("ChatGPT", t.SiteOf("msedge.exe", "注文 0312345678 の確認 sato@example.com への返信 - Microsoft Edge"));
        // a raw report matches too, and a different number is the same redacted title
        var u = new AiTabTitles();
        u.Add("chrome.exe", "請求 20261201004 sato@example.com", "Claude");
        Assert.Equal("Claude", u.SiteOf("chrome.exe", "請求 [number] [email] - Google Chrome"));
        Assert.Null(u.SiteOf("chrome.exe", "請求 12 - Google Chrome"));
        // a title the cap cut ("…") still matches by its start
        var longTitle = new string('a', 250);
        u.Add("chrome.exe", longTitle[..200] + "…", "Claude");
        Assert.Equal("Claude", u.SiteOf("chrome.exe", longTitle + " - Google Chrome"));
    }

    [Fact]
    public void AiTabTitlesAndReportedPagesEvictLeastRecentlySeen()
    {
        var now = T0;
        var titles = new AiTabTitles(() => now);
        titles.Add("msedge.exe", "Original chat", "ChatGPT");
        titles.NotePage("msedge.exe", "Original page");
        now = T0.AddDays(2);
        titles.Add("msedge.exe", "Old chat", "Claude");
        titles.NotePage("msedge.exe", "Old page");
        for (int i = 0; i < 2100; i++)
        {
            Assert.Equal("ChatGPT", titles.SiteOf("msedge.exe", "Original chat - Microsoft Edge"));
            Assert.True(titles.IsReported("msedge.exe", "Original page - Microsoft Edge"));
            titles.Add("msedge.exe", "Chat " + i, "Claude");
            titles.NotePage("msedge.exe", "Page " + i);
        }
        Assert.Equal("ChatGPT", titles.SiteOf("msedge.exe", "Original chat - Microsoft Edge"));
        Assert.True(titles.IsReported("msedge.exe", "Original page - Microsoft Edge"));
        Assert.Null(titles.SiteOf("msedge.exe", "Old chat - Microsoft Edge"));
        Assert.False(titles.IsReported("msedge.exe", "Old page - Microsoft Edge"));
        Assert.Null(titles.SiteOf("chrome.exe", "Original chat - Google Chrome"));
    }

    [Fact]
    public void AnAiTabTitleKeptInTheWindowIsFlagged()
    {
        var titles = new AiTabTitles();
        titles.Add("msedge.exe", "見積", "ChatGPT");
        var f = new PrivacyFilter(new PrivacyOptions { AllowedApps = new(["msedge.exe"], StringComparer.OrdinalIgnoreCase), HashKey = Key, AiTabTitles = titles, ValuePermission = new FakePermission(T0.AddMinutes(-1), T0.AddMinutes(5)) });
        var e = new RawEvent(SourceNames.WinEvent, T0, "foreground", new RawSubject("Window") { Ref = "w1", Name = "見積 - Microsoft Edge" }) { App = new RawApp(6, "msedge.exe", "見積 - Microsoft Edge") };
        Assert.Equal("見積 - Microsoft Edge", f.Apply(F(e))!.Event.App!.Title);
        Assert.True(f.LastHadWindowData);
    }

    [Fact]
    public void AiChatPageTitlesAreTheSiteNameOutsideTheWindow()
    {
        Assert.Equal("ChatGPT", Sources.Browser.BrowserEventMap.AiChatTitle("https://chatgpt.com/c/:id", "請求書の読み取り", valueWindow: false));
        Assert.Equal("請求書の読み取り", Sources.Browser.BrowserEventMap.AiChatTitle("https://chatgpt.com/c/:id", "請求書の読み取り", valueWindow: true));
        Assert.Equal("受注一覧", Sources.Browser.BrowserEventMap.AiChatTitle("https://orders.example.com/orders", "受注一覧", valueWindow: false));
        Assert.Equal("Claude", Sources.Browser.BrowserEventMap.AiChatTitle("https://claude.ai/chat/:id", "x", valueWindow: false));
    }

    private sealed class FakePermission(DateTimeOffset from, DateTimeOffset until) : IValuePermission
    {
        public bool IsActive(DateTimeOffset at) => at >= from && at < until;
        public DateTimeOffset? ExpiresAt => until;
        public event EventHandler? Changed { add { } remove { } }
    }

    [Fact]
    public void PrintScreenIsANamedKeyAndInputPayloadsKeepTheSchemaOrder()
    {
        Assert.Equal(new KeyFact(KeyKind.Command, "PrintScreen"), KeyClassifier.Classify(KeyClassifier.VK_SNAPSHOT, Modifiers.None));
        Assert.Equal(new KeyFact(KeyKind.Shortcut, "Alt+PrintScreen"), KeyClassifier.Classify(KeyClassifier.VK_SNAPSHOT, Modifiers.LAlt));
        Assert.Equal(new KeyFact(KeyKind.Shortcut, "Shift+Win+S"), KeyClassifier.Classify('S', Modifiers.LShift | Modifiers.LWin));
        Assert.Equal("""{"kind":"Input","keys":"Ctrl+C","aiTurn":"a2","clipSeq":7,"via":"command","range":{"book":"b.xlsx","sheet":"S","address":"$B$3"}}""",
            DesktopEvents.InputPayload("Ctrl+C", 7, "command", "a2", new ExcelRange("b.xlsx", "S", "$B$3")).ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        Assert.True(Sources.Desktop.Os.InputSource.ReadsClipSeq('V'));
        Assert.False(Sources.Desktop.Os.InputSource.ReadsClipSeq('A'));
    }
}
