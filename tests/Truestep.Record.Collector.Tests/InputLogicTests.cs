using Truestep.Record.Collector.Sources.Desktop;
using Xunit;
using M = Truestep.Record.Collector.Sources.Desktop.Modifiers;

namespace Truestep.Record.Collector.Tests;

public class InputLogicTests
{
    private const int A = 'A', C = 'C', S = 'S', V = 'V', X = 'X', Z = 'Z', D1 = '1';
    private const int Left = 0x25, Home = 0x24, PageDown = 0x22, Back = 0x08, F5 = 0x74, F12 = 0x7B, OemPeriod = 0xBE;

    [Theory]
    [InlineData(true, false, false, false, S, "Ctrl+S")]
    [InlineData(true, true, true, true, Z, "Ctrl+Alt+Shift+Win+Z")]
    [InlineData(false, true, false, false, 0x73, "Alt+F4")]
    [InlineData(false, false, true, true, D1, "Shift+Win+D1")]
    [InlineData(true, false, true, false, OemPeriod, "Ctrl+Shift+OemPeriod")]
    [InlineData(false, false, false, false, 0x0D, "Enter")]
    [InlineData(true, false, false, false, 0x21, "Ctrl+PageUp")]
    [InlineData(false, false, false, false, 0x67, "NumPad7")]
    [InlineData(false, false, false, false, 0xFF, "VKFF")]
    public void ShortcutsAreFormattedCtrlAltShiftWinThenTheKeysName(bool ctrl, bool alt, bool shift, bool win, int vk, string expected) =>
        Assert.Equal(expected, ShortcutFormatter.Format(ctrl, alt, shift, win, vk));

    public static TheoryData<int, M, KeyKind, string?> Cases => new()
    {
        // typing: never a key identity
        { A, M.None, KeyKind.Typing, null },
        { A, M.LShift, KeyKind.Typing, null },
        { D1, M.RShift, KeyKind.Typing, null },
        { Back, M.None, KeyKind.Typing, null },
        { Left, M.None, KeyKind.Typing, null },
        { Home, M.LShift, KeyKind.Typing, null },
        { PageDown, M.None, KeyKind.Typing, null },
        { 0x20, M.None, KeyKind.Typing, null },
        // AltGr (right Alt + synthetic left Ctrl) types characters on many layouts
        { 'Q', M.LCtrl | M.RAlt, KeyKind.Typing, null },
        // command keys: their own key event with keys
        { 0x0D, M.None, KeyKind.Command, "Enter" },
        { 0x1B, M.None, KeyKind.Command, "Escape" },
        { 0x2E, M.None, KeyKind.Command, "Delete" },
        { 0x09, M.None, KeyKind.Command, "Tab" },
        { 0x09, M.LShift, KeyKind.Command, "Shift+Tab" },
        // function keys: shortcuts, with or without modifiers
        { F5, M.None, KeyKind.Shortcut, "F5" },
        { F12, M.RShift, KeyKind.Shortcut, "Shift+F12" },
        { 0x87, M.LCtrl, KeyKind.Shortcut, "Ctrl+F24" },
        // modifier combinations
        { S, M.LCtrl, KeyKind.Shortcut, "Ctrl+S" },
        { S, M.RCtrl | M.LShift, KeyKind.Shortcut, "Ctrl+Shift+S" },
        { 'F', M.LAlt, KeyKind.Shortcut, "Alt+F" },
        { 'E', M.LWin, KeyKind.Shortcut, "Win+E" },
        { 0x0D, M.LCtrl, KeyKind.Shortcut, "Ctrl+Enter" },
        // clipboard
        { C, M.LCtrl, KeyKind.Copy, "Ctrl+C" },
        { 0x2D, M.RCtrl, KeyKind.Copy, "Ctrl+Insert" },
        { X, M.LCtrl, KeyKind.Cut, "Ctrl+X" },
        { 0x2E, M.LShift, KeyKind.Cut, "Shift+Delete" },
        { V, M.LCtrl, KeyKind.Paste, "Ctrl+V" },
        { 0x2D, M.LShift, KeyKind.Paste, "Shift+Insert" },
        { V, M.LCtrl | M.LShift, KeyKind.Shortcut, "Ctrl+Shift+V" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public void KeysAreClassifiedWithoutLeakingCharacters(int vk, M held, KeyKind kind, string? keys)
    {
        var f = KeyClassifier.Classify(vk, held);
        Assert.Equal(kind, f.Kind);
        Assert.Equal(keys, f.Keys);
        if (kind == KeyKind.Typing) Assert.Equal("key", f.Verb);
    }

    [Fact]
    public void VerbsFollowTheSchemaInputFamily()
    {
        Assert.Equal("key", new KeyFact(KeyKind.Command, "Enter").Verb);
        Assert.Equal("shortcut", new KeyFact(KeyKind.Shortcut, "F5").Verb);
        Assert.Equal(["copy", "cut", "paste"], new[] { KeyKind.Copy, KeyKind.Cut, KeyKind.Paste }.Select(k => new KeyFact(k).Verb));
        foreach (var k in Enum.GetValues<KeyKind>().Where(k => k != KeyKind.None))
            Assert.True(Truestep.Record.Schema.Verbs.isInput(new KeyFact(k).Verb!));
        Assert.Null(new KeyFact(KeyKind.None).Verb);
    }

    [Fact]
    public void TheClassifierTracksModifiersFromTheHookStreamAndIgnoresShortcutRepeats()
    {
        var k = new KeyClassifier();
        Assert.Equal(KeyKind.None, k.OnKey(KeyClassifier.VK_LCONTROL, true).Kind);
        Assert.Equal("Ctrl+S", k.OnKey(S, true).Keys);
        Assert.Equal(KeyKind.None, k.OnKey(S, true).Kind);      // auto-repeat of a held shortcut
        k.OnKey(S, false);
        Assert.Equal("Ctrl+S", k.OnKey(S, true).Keys);         // pressed again
        k.OnKey(S, false);
        k.OnKey(KeyClassifier.VK_LCONTROL, false);
        Assert.Equal(KeyKind.Typing, k.OnKey(S, true).Kind);    // Ctrl released: typing
        Assert.Equal(KeyKind.Typing, k.OnKey(S, true).Kind);    // typing repeats count (they type)
        k.OnKey(KeyClassifier.VK_LSHIFT, true);
        Assert.Equal(KeyKind.Typing, k.OnKey(A, true).Kind);
        k.Reset();
        Assert.Equal(M.None, k.Held);
    }

    [Fact]
    public void TypingIsSlicedByIdleGapAgeTargetAndOtherInput()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        var s = new KeySlicer<int>(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1));
        Assert.Null(s.Key(t0, 1));
        Assert.Null(s.Key(t0.AddMilliseconds(100), 1));
        Assert.Null(s.Tick(t0.AddMilliseconds(300)));
        var a = s.Tick(t0.AddMilliseconds(700));                  // idle 600 ms
        Assert.Equal((t0, 2, 1), (a!.Start, a.Count, a.Target));

        for (int i = 0; i < 10; i++) Assert.Null(s.Key(t0.AddSeconds(2).AddMilliseconds(i * 100), 1));
        var b = s.Key(t0.AddSeconds(3), 1);                       // the slice is 1 s old: closed, a new one starts
        Assert.Equal((10, t0.AddSeconds(2)), (b!.Count, b.Start));
        var c = s.Key(t0.AddSeconds(3).AddMilliseconds(50), 2);   // another window
        Assert.Equal((1, 1), (c!.Count, c.Target));               // the key at 3.0 s, in window 1
        var d = s.Interrupt();                                     // a click: report the typing first
        Assert.Equal((1, 2), (d!.Count, d.Target));
        Assert.Null(s.Interrupt());
    }

    [Fact]
    public void ClicksDoubleClicksAndRightClicks()
    {
        var t0 = DateTimeOffset.UnixEpoch;
        var c = new ClickClassifier(TimeSpan.FromMilliseconds(500), 4, 4);
        var L = ClickClassifier.Button.Left;
        Assert.Equal("click", c.Classify(L, t0, 100, 100));
        Assert.Equal("double_click", c.Classify(L, t0.AddMilliseconds(200), 101, 99));
        Assert.Equal("click", c.Classify(L, t0.AddMilliseconds(350), 101, 99));       // a third press is a click again
        Assert.Equal("click", c.Classify(L, t0.AddMilliseconds(2000), 100, 100));
        Assert.Equal("click", c.Classify(L, t0.AddMilliseconds(2100), 140, 100));     // too far away
        Assert.Equal("click", c.Classify(L, t0.AddMilliseconds(3000), 140, 100));     // too late
        Assert.Equal("right_click", c.Classify(ClickClassifier.Button.Right, t0.AddMilliseconds(3100), 140, 100));
        Assert.Equal("click", c.Classify(L, t0.AddMilliseconds(3200), 140, 100));     // right click breaks a double click
        Assert.Null(c.Classify(ClickClassifier.Button.Middle, t0.AddMilliseconds(3300), 140, 100));
    }
}

/// <summary>Key names must be System.Windows.Forms.Keys member names (checked against the real enum on Windows).</summary>
public class KeyNamesWindowsTests
{
    [WindowsFact]
    public void EveryNamedKeyIsAKeysMember()
    {
        var dir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;            // …\Microsoft.NETCore.App\10.0.x
        var desktop = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(dir)!)!, "Microsoft.WindowsDesktop.App");
        var forms = Directory.Exists(desktop)
            ? Directory.GetFiles(desktop, "System.Windows.Forms.dll", SearchOption.AllDirectories).OrderDescending().FirstOrDefault()
            : null;
        if (forms == null) return; // Windows Desktop runtime not installed: nothing to compare with
        var keys = System.Reflection.Assembly.LoadFrom(forms!).GetType("System.Windows.Forms.Keys", throwOnError: true)!;
        for (int vk = 1; vk < 0xFF; vk++)
        {
            var name = KeyNames.Of(vk);
            if (name.StartsWith("VK", StringComparison.Ordinal)) continue;
            Assert.True(Enum.TryParse(keys, name, out var v), $"{name} is not a Keys member");
            Assert.Equal(vk, Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}

/// <summary>B1 / review 2: modifiers come from the key state captured in the hook at key time. A key-up on the secure
/// desktop (Win+L) is never seen by the hook, but the next keys carry the real state, so typing stays typing.</summary>
public class StuckModifierTests
{
    private static List<KeyFact> Type(KeyClassifier k, string text, Modifiers held) =>
        text.Select(c => { var f = k.OnKey(c, true, held); k.OnKey(c, false, held); return f; }).ToList();

    [Fact]
    public void WinLThenTypingIsAContentFreeBurst()
    {
        var k = new KeyClassifier();
        Assert.Equal(KeyKind.None, k.OnKey(KeyClassifier.VK_LWIN, true, Modifiers.None).Kind);
        Assert.Equal("Win+L", k.OnKey('L', true, Modifiers.LWin).Keys);
        // the session locks: L-up and LWin-up happen on the secure desktop; the hook captures LWin as up afterwards
        Assert.All(Type(k, "SECRET", Modifiers.None), f => Assert.Equal((KeyKind.Typing, (string?)null), (f.Kind, f.Keys)));
        Assert.Equal(Modifiers.None, k.Held);
    }

    [Fact]
    public void NothingIsTrackedAcrossKeysSoAMissedKeyUpCannotLeak()
    {
        var k = new KeyClassifier();
        k.OnKey(KeyClassifier.VK_LWIN, true, Modifiers.None);            // its key-up is never delivered
        Assert.All(Type(k, "SECRET", Modifiers.None), f => Assert.Equal(KeyKind.Typing, f.Kind)); // immediately, not after 1 s
        k.Reset();                                                     // still done on lock / desktop switch
    }

    [Fact]
    public void ShortcutsUseTheStateAtKeyTime()
    {
        var k = new KeyClassifier();
        Assert.Equal("Ctrl+S", k.OnKey('S', true, Modifiers.LCtrl).Keys);
        Assert.Equal(KeyKind.None, k.OnKey('S', true, Modifiers.LCtrl).Kind);   // auto-repeat of a held shortcut
        k.OnKey('S', false, Modifiers.LCtrl);
        Assert.Equal(KeyKind.Typing, k.OnKey('S', true, Modifiers.None).Kind);
    }

    /// <summary>Review 2, minor 2: left Ctrl+Alt used as AltGr (German Ctrl+Alt+Q = @) was recorded as "Ctrl+Alt+Q".</summary>
    [Fact]
    public void CtrlAltIsTypingWhenTheLayoutMakesACharacterOfIt()
    {
        static bool German(int vk, Modifiers m) => vk == 'Q' || vk == 'E';           // @, €
        static bool Us(int vk, Modifiers m) => false;
        var ctrlAlt = Modifiers.LCtrl | Modifiers.LAlt;
        Assert.Equal(KeyKind.Typing, KeyClassifier.Classify('Q', ctrlAlt, producesCharacter: German).Kind);
        Assert.Equal("Ctrl+Alt+Q", KeyClassifier.Classify('Q', ctrlAlt, producesCharacter: Us).Keys);
        Assert.Equal("Ctrl+Alt+Delete", KeyClassifier.Classify(0x2E, ctrlAlt, producesCharacter: German).Keys);
        Assert.Equal("Ctrl+Alt+F5", KeyClassifier.Classify(0x74, ctrlAlt, producesCharacter: (_, _) => true).Keys); // F-keys never type
        Assert.Equal("Ctrl+S", KeyClassifier.Classify('S', Modifiers.LCtrl, producesCharacter: (_, _) => true).Keys); // only asked for Ctrl+Alt
        var k = new KeyClassifier();
        Assert.Equal(KeyKind.Typing, k.OnKey('E', true, ctrlAlt, producesCharacter: German).Kind);
    }

    [Theory]
    [InlineData(0x60, true)]   // Alt+NumPad0 (Alt+0169 = ©)
    [InlineData(0x69, true)]   // Alt+NumPad9
    [InlineData(0x2D, false)]  // NumLock off: NumPad0 = Insert without the extended flag
    [InlineData(0x23, false)]  // NumPad1 = End
    public void AltCodesAreTyping(int vk, bool extended)
    {
        Assert.Equal(KeyKind.Typing, KeyClassifier.Classify(vk, Modifiers.LAlt, extended).Kind);
        var k = new KeyClassifier();
        Assert.Equal(KeyKind.Typing, k.OnKey(vk, true, Modifiers.LAlt, extended).Kind);
    }

    [Fact]
    public void AltWithTheRealNavigationKeysIsStillAShortcut()
    {
        Assert.Equal("Alt+Left", KeyClassifier.Classify(0x25, Modifiers.LAlt, extended: true).Keys);   // browser back
        Assert.Equal("Alt+Down", KeyClassifier.Classify(0x28, Modifiers.LAlt, extended: true).Keys);   // open a combo box
        Assert.Equal("Ctrl+Alt+NumPad1", KeyClassifier.Classify(0x61, Modifiers.LAlt | Modifiers.LCtrl).Keys);
    }
}

/// <summary>Review 3, minor 1: AltGr dead keys (ToUnicodeEx returns a negative count) were recorded as "Ctrl+Alt+2".</summary>
public class DeadKeyTests
{
    [Theory]
    [InlineData(-1, '~', true)]       // French AltGr+2: dead tilde
    [InlineData(-1, '`', true)]       // Czech AltGr+7: dead grave
    [InlineData(1, '@', true)]        // German AltGr+Q
    [InlineData(2, '´', true)]        // a dead key that combined with a stored one
    [InlineData(0, '\0', false)]      // nothing on this layout: a shortcut
    [InlineData(1, '\u0011', false)]  // Ctrl+Q control character: a shortcut
    public void ToUnicodeResultsAreReadCorrectly(int n, char first, bool typed) =>
        Assert.Equal(typed, KeyClassifier.TypesCharacter(n, first));
}
