using System.Globalization;

namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>Held modifier keys (left and right tracked separately, from the hook's own key-down / key-up stream).</summary>
[Flags]
public enum Modifiers
{
    None = 0, LCtrl = 1, RCtrl = 2, LAlt = 4, RAlt = 8, LShift = 16, RShift = 32, LWin = 64, RWin = 128,
}

/// <summary>What one key press is, for recording. Never carries a character key's identity unless it is part of a
/// shortcut (a modifier other than Shift is held) or a function key.</summary>
public enum KeyKind
{
    /// <summary>A modifier key itself, or a repeat of a held shortcut key: nothing to record.</summary>
    None,
    /// <summary>Typing (characters, Backspace, arrows, Home/End/PageUp/PageDown …): coalesced <c>key</c>, no content.</summary>
    Typing,
    /// <summary>Enter, Escape, Delete, Tab or PrintScreen (optionally with Shift): its own <c>key</c> with <c>keys</c>.</summary>
    Command,
    /// <summary>A modifier combination (Ctrl / Alt / Win + key) or a function key: <c>shortcut</c> with <c>keys</c>.</summary>
    Shortcut,
    Copy, Cut, Paste,
}

public readonly record struct KeyFact(KeyKind Kind, string? Keys = null)
{
    /// <summary>The schema verb for this fact (null for <see cref="KeyKind.None"/>).</summary>
    public string? Verb => Kind switch
    {
        KeyKind.Typing or KeyKind.Command => "key",
        KeyKind.Shortcut => "shortcut",
        KeyKind.Copy => "copy",
        KeyKind.Cut => "cut",
        KeyKind.Paste => "paste",
        _ => null,
    };
}

/// <summary>
/// Classifies low-level keyboard hook events into recordable facts (on the input consumer thread). Privacy: a character
/// key is named only inside a shortcut (Ctrl / Alt / Win held, AltGr and Alt+numpad codes excluded); plain typing
/// (incl. Shift+letter) is reported as an anonymous count.
/// <para>Modifiers come from the system's key state captured in the hook callback at key time, not from tracking
/// key-downs and key-ups: the hook does not see key-ups on another desktop (Win+L, Ctrl+Alt+Del, UAC), and tracking
/// would turn later typing into "Win+S, Win+E …" shortcuts, i.e. record its content.</para>
/// </summary>
public sealed class KeyClassifier
{
    public const int VK_SHIFT = 0x10, VK_CONTROL = 0x11, VK_MENU = 0x12, VK_LWIN = 0x5B, VK_RWIN = 0x5C,
        VK_LSHIFT = 0xA0, VK_RSHIFT = 0xA1, VK_LCONTROL = 0xA2, VK_RCONTROL = 0xA3, VK_LMENU = 0xA4, VK_RMENU = 0xA5,
        VK_TAB = 0x09, VK_RETURN = 0x0D, VK_ESCAPE = 0x1B, VK_SNAPSHOT = 0x2C, VK_INSERT = 0x2D, VK_DELETE = 0x2E, VK_F1 = 0x70, VK_F24 = 0x87;

    private readonly HashSet<int> _down = [];
    public Modifiers Held { get; private set; }

    /// <summary>Feeds one hook event, tracking modifiers from the event stream itself (tests, tools).</summary>
    public KeyFact OnKey(int vk, bool down)
    {
        var m = ModifierOf(vk);
        if (m != Modifiers.None) { Held = down ? Held | m : Held & ~m; return default; }
        return OnKey(vk, down, Held);
    }

    /// <summary>
    /// Feeds one hook event with the modifier state the hook captured when the key was pressed (GetAsyncKeyState in the
    /// callback). Nothing is tracked across events, so a key-up the hook never saw (Win+L, Ctrl+Alt+Del and UAC switch to
    /// the secure desktop) cannot turn later typing into named shortcuts. <paramref name="producesCharacter"/> tells
    /// whether the current keyboard layout types a character for the key with Ctrl+Alt (AltGr), asked only for
    /// Ctrl+Alt combinations.
    /// </summary>
    public KeyFact OnKey(int vk, bool down, Modifiers heldAtKeyTime, bool extended = true, Func<int, Modifiers, bool>? producesCharacter = null)
    {
        if (ModifierOf(vk) != Modifiers.None) return default;
        if (!down) { _down.Remove(vk); return default; }
        Held = heldAtKeyTime;
        bool repeat = !_down.Add(vk);
        var fact = Classify(vk, heldAtKeyTime, extended, producesCharacter);
        // a held shortcut / command key auto-repeats: record it once; typing repeats are counted (they type)
        return repeat && fact.Kind is not KeyKind.Typing ? default : fact;
    }

    /// <summary>
    /// Reads a ToUnicodeEx result: a dead key (negative: French AltGr+2 = ~, Czech AltGr+7 = `) and a printable
    /// character are typing; nothing (0) or a control character (Ctrl+letter) is not.
    /// </summary>
    public static bool TypesCharacter(int toUnicodeResult, char first) =>
        toUnicodeResult < 0 || (toUnicodeResult > 0 && first >= 0x20);

    /// <summary>Resets the state (session lock / unlock, desktop switch: key-ups may have been missed).</summary>
    public void Reset() { _down.Clear(); Held = Modifiers.None; }

    public static int VkOf(Modifiers m) => m switch
    {
        Modifiers.LCtrl => VK_LCONTROL, Modifiers.RCtrl => VK_RCONTROL, Modifiers.LAlt => VK_LMENU, Modifiers.RAlt => VK_RMENU,
        Modifiers.LShift => VK_LSHIFT, Modifiers.RShift => VK_RSHIFT, Modifiers.LWin => VK_LWIN, Modifiers.RWin => VK_RWIN,
        _ => 0,
    };

    public static Modifiers ModifierOf(int vk) => vk switch
    {
        VK_LCONTROL or VK_CONTROL => Modifiers.LCtrl,
        VK_RCONTROL => Modifiers.RCtrl,
        VK_LMENU or VK_MENU => Modifiers.LAlt,
        VK_RMENU => Modifiers.RAlt,
        VK_LSHIFT or VK_SHIFT => Modifiers.LShift,
        VK_RSHIFT => Modifiers.RShift,
        VK_LWIN => Modifiers.LWin,
        VK_RWIN => Modifiers.RWin,
        _ => Modifiers.None,
    };

    /// <summary>Alt held alone + a numeric keypad key types a character by its code (Alt+0169): typing, not a
    /// shortcut. With NumLock off the keypad sends navigation keys without the extended flag.</summary>
    public static bool IsAltCode(int vk, Modifiers held, bool extended)
    {
        bool altOnly = (held & (Modifiers.LAlt | Modifiers.RAlt)) != 0 && (held & ~(Modifiers.LAlt | Modifiers.RAlt)) == 0;
        return altOnly && (vk is >= 0x60 and <= 0x69 || (!extended && vk is 0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2D or 0x0C));
    }

    public static KeyFact Classify(int vk, Modifiers held, bool extended = true, Func<int, Modifiers, bool>? producesCharacter = null)
    {
        if (IsAltCode(vk, held, extended)) return new(KeyKind.Typing);
        // left Ctrl+Alt is AltGr on many layouts (German Ctrl+Alt+Q = @): typing when the layout makes a character of it
        bool ctrlAlt = (held & (Modifiers.LCtrl | Modifiers.RCtrl)) != 0 && (held & (Modifiers.LAlt | Modifiers.RAlt)) != 0
                       && (held & (Modifiers.LWin | Modifiers.RWin)) == 0;
        if (ctrlAlt && vk is not (>= VK_F1 and <= VK_F24) && producesCharacter?.Invoke(vk, held) == true) return new(KeyKind.Typing);
        bool ctrl = (held & (Modifiers.LCtrl | Modifiers.RCtrl)) != 0;
        bool alt = (held & (Modifiers.LAlt | Modifiers.RAlt)) != 0;
        bool shift = (held & (Modifiers.LShift | Modifiers.RShift)) != 0;
        bool win = (held & (Modifiers.LWin | Modifiers.RWin)) != 0;
        // AltGr (right Alt, reported together with a synthetic left Ctrl) types characters on many layouts
        bool altGr = (held & Modifiers.RAlt) != 0 && ctrl && (held & Modifiers.LAlt) == 0 && !win;
        if (altGr) { ctrl = false; alt = false; }

        if (vk is >= VK_F1 and <= VK_F24) return new(KeyKind.Shortcut, ShortcutFormatter.Format(ctrl, alt, shift, win, vk));
        if (!ctrl && !alt && !win)
        {
            if (shift && vk == VK_INSERT) return new(KeyKind.Paste, "Shift+Insert");
            if (shift && vk == VK_DELETE) return new(KeyKind.Cut, "Shift+Delete");
            if (vk is VK_RETURN or VK_ESCAPE or VK_DELETE or VK_TAB or VK_SNAPSHOT) return new(KeyKind.Command, ShortcutFormatter.Format(false, false, shift, false, vk));
            return new(KeyKind.Typing);
        }
        var keys = ShortcutFormatter.Format(ctrl, alt, shift, win, vk);
        if (ctrl && !alt && !shift && !win)
        {
            switch (vk)
            {
                case 'C' or VK_INSERT: return new(KeyKind.Copy, keys);
                case 'X': return new(KeyKind.Cut, keys);
                case 'V': return new(KeyKind.Paste, keys);
            }
        }
        return new(KeyKind.Shortcut, keys);
    }
}

/// <summary>"Ctrl+Alt+Shift+Win+S": modifiers in this fixed order, then the key's name (<see cref="KeyNames"/>).</summary>
public static class ShortcutFormatter
{
    public static string Format(bool ctrl, bool alt, bool shift, bool win, int vk)
    {
        var parts = new List<string>(5);
        if (ctrl) parts.Add("Ctrl");
        if (alt) parts.Add("Alt");
        if (shift) parts.Add("Shift");
        if (win) parts.Add("Win");
        parts.Add(KeyNames.Of(vk));
        return string.Join('+', parts);
    }
}

/// <summary>
/// Key names: the <c>System.Windows.Forms.Keys</c> member name of a virtual-key code (letters "A", digits "D1",
/// "F5", "NumPad3", "OemPeriod" …). Where Keys has several names for one code, the descriptive one is used
/// (Enter, CapsLock, PageUp, PageDown, PrintScreen, OemSemicolon, OemQuestion, Oemtilde, OemOpenBrackets, OemPipe,
/// OemCloseBrackets, OemQuotes, OemBackslash, KanaMode, KanjiMode, IMEAccept). Unknown codes are "VK" + hex.
/// </summary>
public static class KeyNames
{
    private static readonly Dictionary<int, string> Names = new()
    {
        [0x03] = "Cancel", [0x08] = "Back", [0x09] = "Tab", [0x0C] = "Clear", [0x0D] = "Enter", [0x13] = "Pause",
        [0x14] = "CapsLock", [0x15] = "KanaMode", [0x17] = "JunjaMode", [0x18] = "FinalMode", [0x19] = "KanjiMode",
        [0x1B] = "Escape", [0x1C] = "IMEConvert", [0x1D] = "IMENonconvert", [0x1E] = "IMEAccept", [0x1F] = "IMEModeChange",
        [0x20] = "Space", [0x21] = "PageUp", [0x22] = "PageDown", [0x23] = "End", [0x24] = "Home", [0x25] = "Left",
        [0x26] = "Up", [0x27] = "Right", [0x28] = "Down", [0x29] = "Select", [0x2A] = "Print", [0x2B] = "Execute",
        [0x2C] = "PrintScreen", [0x2D] = "Insert", [0x2E] = "Delete", [0x2F] = "Help", [0x5D] = "Apps", [0x5F] = "Sleep",
        [0x6A] = "Multiply", [0x6B] = "Add", [0x6C] = "Separator", [0x6D] = "Subtract", [0x6E] = "Decimal", [0x6F] = "Divide",
        [0x90] = "NumLock", [0x91] = "Scroll",
        [0xA6] = "BrowserBack", [0xA7] = "BrowserForward", [0xA8] = "BrowserRefresh", [0xA9] = "BrowserStop",
        [0xAA] = "BrowserSearch", [0xAB] = "BrowserFavorites", [0xAC] = "BrowserHome", [0xAD] = "VolumeMute",
        [0xAE] = "VolumeDown", [0xAF] = "VolumeUp", [0xB0] = "MediaNextTrack", [0xB1] = "MediaPreviousTrack",
        [0xB2] = "MediaStop", [0xB3] = "MediaPlayPause", [0xB4] = "LaunchMail", [0xB5] = "SelectMedia",
        [0xB6] = "LaunchApplication1", [0xB7] = "LaunchApplication2",
        [0xBA] = "OemSemicolon", [0xBB] = "Oemplus", [0xBC] = "Oemcomma", [0xBD] = "OemMinus", [0xBE] = "OemPeriod",
        [0xBF] = "OemQuestion", [0xC0] = "Oemtilde", [0xDB] = "OemOpenBrackets", [0xDC] = "OemPipe", [0xDD] = "OemCloseBrackets",
        [0xDE] = "OemQuotes", [0xDF] = "Oem8", [0xE2] = "OemBackslash", [0xE5] = "ProcessKey", [0xE7] = "Packet",
        [0xF6] = "Attn", [0xF7] = "Crsel", [0xF8] = "Exsel", [0xF9] = "EraseEof", [0xFA] = "Play", [0xFB] = "Zoom",
        [0xFD] = "Pa1", [0xFE] = "OemClear",
    };

    public static string Of(int vk) => vk switch
    {
        >= 'A' and <= 'Z' => ((char)vk).ToString(),
        >= '0' and <= '9' => "D" + (char)vk,
        >= 0x60 and <= 0x69 => "NumPad" + (vk - 0x60).ToString(CultureInfo.InvariantCulture),
        >= KeyClassifier.VK_F1 and <= KeyClassifier.VK_F24 => "F" + (vk - KeyClassifier.VK_F1 + 1).ToString(CultureInfo.InvariantCulture),
        _ => Names.TryGetValue(vk, out var n) ? n : "VK" + vk.ToString("X2", CultureInfo.InvariantCulture),
    };
}

/// <summary>
/// Coalesces typing into slices: one <c>key</c> event per slice with a count and no content. A slice ends after
/// <c>idle</c> without typing, when it is <c>maxSlice</c> old, when the target (foreground window) changes, or when
/// another input happens (click, shortcut, command key) — so the slice is reported before that input. Single-threaded.
/// </summary>
public sealed class KeySlicer<TTarget>(TimeSpan? idle = null, TimeSpan? maxSlice = null)
{
    public TimeSpan Idle { get; } = idle ?? TimeSpan.FromMilliseconds(500);
    public TimeSpan MaxSlice { get; } = maxSlice ?? TimeSpan.FromSeconds(1);

    public sealed record Slice(DateTimeOffset Start, int Count, TTarget Target);

    private DateTimeOffset _start, _last;
    private int _count;
    private TTarget? _target;

    /// <summary>One typed key. Returns the slice it closed, if the key starts a new one.</summary>
    public Slice? Key(DateTimeOffset t, TTarget target)
    {
        Slice? closed = null;
        if (_count > 0 && (t - _last >= Idle || t - _start >= MaxSlice || !EqualityComparer<TTarget>.Default.Equals(target, _target)))
            closed = Close();
        if (_count == 0) { _start = t; _target = target; }
        _count++;
        _last = t;
        return closed;
    }

    /// <summary>Closes the current slice if it is due at <paramref name="now"/>.</summary>
    public Slice? Tick(DateTimeOffset now) =>
        _count > 0 && (now - _last >= Idle || now - _start >= MaxSlice) ? Close() : null;

    /// <summary>Closes the current slice now (another input is about to be reported).</summary>
    public Slice? Interrupt() => _count > 0 ? Close() : null;

    private Slice Close()
    {
        var s = new Slice(_start, _count, _target!);
        _count = 0;
        _target = default;
        return s;
    }
}

/// <summary>Mouse buttons → <c>click</c> / <c>double_click</c> / <c>right_click</c>. A second left press within the
/// double-click time and rectangle of the first is a <c>double_click</c> (a third one is a click again).</summary>
public sealed class ClickClassifier(TimeSpan doubleClickTime, int doubleClickWidth, int doubleClickHeight)
{
    public enum Button { Left, Right, Middle }

    private DateTimeOffset _lastT = DateTimeOffset.MinValue;
    private int _lastX, _lastY;
    private bool _lastWasDouble;

    public string? Classify(Button button, DateTimeOffset t, int x, int y)
    {
        if (button == Button.Right) { _lastT = DateTimeOffset.MinValue; return "right_click"; }
        if (button == Button.Middle) return null; // no schema verb; not recorded
        bool isDouble = !_lastWasDouble && _lastT != DateTimeOffset.MinValue && t - _lastT <= doubleClickTime
                        && Math.Abs(x - _lastX) <= doubleClickWidth / 2 && Math.Abs(y - _lastY) <= doubleClickHeight / 2;
        _lastT = t; _lastX = x; _lastY = y; _lastWasDouble = isDouble;
        return isDouble ? "double_click" : "click";
    }
}

/// <summary>
/// What the mouse hook saw under a button press in a standard dialog (<c>#32770</c>) that was in front: the dialog,
/// its process and title, and the child control under the point (its id, class, button style and text; 0 / null for
/// none). Read in the hook with window queries that send no message, because a message box closes on the button's
/// release, before the element under the point can be looked up.
/// </summary>
public sealed record DialogHit(long Dialog, int Pid, string? Title, long Control, int ControlId, string? ControlClass, int ControlStyle, string? ControlText);

/// <summary>Clicks in a dialog that closed before they were attributed (pure parts).</summary>
public static class DialogClicks
{
    /// <summary>The press went to the dialog: it was in front under the point at the press, and another window is under
    /// the point now — because the dialog is gone (or hidden), or because a dialog it owns (opened by the press) now
    /// covers the point.</summary>
    public static bool Applies(DialogHit? hit, long topNow, bool dialogStillShown, bool topOwnedByDialog = false) =>
        hit != null && hit.Dialog != 0 && topNow != hit.Dialog && (!dialogStillShown || topOwnedByDialog);

    /// <summary>
    /// The dialog is still the window under the point, but what UI Automation found there is not the button the hook
    /// saw under the press (<paramref name="found"/> null, another control type, or neither its name nor its id): the
    /// dialog was closing. A message box that plays a sound when it closes (Information, Warning, Error) is still a
    /// window under the point for a moment after its elements are gone, and the element lookup then reaches the window
    /// underneath. The hook's button wins. False when the hook saw no button (nothing to compare with).
    /// </summary>
    public static bool Contradicts(DialogHit? hit, long topNow, ElementInfo? found)
    {
        if (hit == null || hit.Dialog == 0 || topNow != hit.Dialog || Element(hit) is not { } button) return false;
        if (found == null || found.ControlTypeId != button.ControlTypeId) return true;
        bool sameName = !string.IsNullOrEmpty(button.Name) && found.Name == button.Name;
        bool sameId = !string.IsNullOrEmpty(button.AutomationId) && found.AutomationId == button.AutomationId;
        return !sameName && !sameId;
    }

    private const int BS_TYPEMASK = 0x0F;

    /// <summary>The control under the press as an element, when it is a button (push button, check box or radio
    /// button; its text is its name, mnemonic removed); null for anything else (the dialog itself is the subject). Edit
    /// controls are never named from their text (that is their content).</summary>
    public static ElementInfo? Element(DialogHit hit)
    {
        if (hit.Control == 0 || !string.Equals(hit.ControlClass, "Button", StringComparison.OrdinalIgnoreCase)) return null;
        int type = hit.ControlStyle & BS_TYPEMASK;
        int controlType = type switch
        {
            0 or 1 or 0xB => UiaIds.ButtonType,          // BS_PUSHBUTTON, BS_DEFPUSHBUTTON, BS_OWNERDRAW
            2 or 3 or 5 or 6 => 50002,                    // check boxes (incl. 3-state) → CheckBox
            4 or 9 => 50013,                              // radio buttons → RadioButton
            _ => 0,                                       // group box, split / command links: not attributed
        };
        if (controlType == 0) return null;
        return new ElementInfo
        {
            Name = DialogFacts.ButtonName(hit.ControlText),
            ControlTypeId = controlType,
            ControlType = UiaIds.ControlTypeName(controlType),
            AutomationId = hit.ControlId != 0 ? hit.ControlId.ToString(CultureInfo.InvariantCulture) : null,
            ClassName = hit.ControlClass,
            FrameworkId = "Win32",
            Pid = hit.Pid,
            NativeHwnd = hit.Control,
            IsActionable = true,
        };
    }
}
