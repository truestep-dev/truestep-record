namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>Raw WinEvent → schema verb (before enrichment). Pure; the hook callback calls it with cheap Win32 facts.</summary>
public static partial class WinEventMap
{
    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003, EVENT_SYSTEM_DIALOGSTART = 0x0010, EVENT_SYSTEM_DIALOGEND = 0x0011,
        EVENT_OBJECT_DESTROY = 0x8001, EVENT_OBJECT_SHOW = 0x8002, EVENT_OBJECT_HIDE = 0x8003, EVENT_OBJECT_FOCUS = 0x8005,
        EVENT_OBJECT_NAMECHANGE = 0x800C, EVENT_OBJECT_VALUECHANGE = 0x800E,
        EVENT_SYSTEM_DESKTOPSWITCH = 0x0020, EVENT_OBJECT_IME_SHOW = 0x8027, EVENT_OBJECT_IME_HIDE = 0x8028, EVENT_OBJECT_IME_CHANGE = 0x8029;

    public const int OBJID_WINDOW = 0, CHILDID_SELF = 0;

    /// <summary>The events the WinEvent source hooks.</summary>
    public static readonly uint[] Hooked =
    [
        EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_DIALOGSTART, EVENT_SYSTEM_DIALOGEND, EVENT_OBJECT_DESTROY, EVENT_OBJECT_SHOW,
        EVENT_OBJECT_HIDE, EVENT_OBJECT_FOCUS, EVENT_OBJECT_NAMECHANGE, EVENT_OBJECT_VALUECHANGE,
        EVENT_OBJECT_IME_SHOW, EVENT_OBJECT_IME_HIDE, EVENT_OBJECT_IME_CHANGE,
        EVENT_SYSTEM_DESKTOPSWITCH, // not recorded: resets the keyboard state (key-ups on the secure desktop are not seen)
    ];

    /// <summary>Top-level window classes that are not application windows (tooltips, menus, IME and shell plumbing).</summary>
    public static readonly HashSet<string> IgnoredWindowClasses = new(StringComparer.Ordinal)
    {
        "tooltips_class32", "#32768", "IME", "MSCTFIME UI", "SysShadow", "ForegroundStaging", "Shell_TrayWnd",
        "TaskListThumbnailWnd", "Xaml_WindowedPopupClass", "NotifyIconOverflowWindow", "MultitaskingViewFrame",
        // Office: the shadow windows around every Office dialog, and Excel's cell tooltips
        "MSO_BORDEREFFECT_WINDOW_CLASS", "XLToolTip",
    };

    /// <param name="ev">WinEvent id.</param>
    /// <param name="idObject">OBJID_* of the event.</param>
    /// <param name="idChild">child id.</param>
    /// <param name="isTopLevel">the hwnd is its own root (GA_ROOT).</param>
    /// <param name="isKnownTopLevel">the hwnd was seen shown / in the foreground before (hide and destroy are only reported for those).</param>
    /// <param name="rootIsForeground">the hwnd's root window is the foreground window (name changes elsewhere are noise).</param>
    public static string? Verb(uint ev, int idObject, int idChild, bool isTopLevel, bool isKnownTopLevel, bool rootIsForeground)
    {
        bool windowObject = idObject == OBJID_WINDOW && idChild == CHILDID_SELF;
        return ev switch
        {
            EVENT_SYSTEM_FOREGROUND => "foreground",
            EVENT_SYSTEM_DIALOGSTART => "dialog_open",
            EVENT_SYSTEM_DIALOGEND => "dialog_close",
            EVENT_OBJECT_SHOW when windowObject && isTopLevel => "window_show",
            EVENT_OBJECT_HIDE when windowObject && isKnownTopLevel => "window_hide",
            EVENT_OBJECT_DESTROY when windowObject && isKnownTopLevel => "window_destroy",
            EVENT_OBJECT_FOCUS => "focus",
            EVENT_OBJECT_VALUECHANGE => "value_change",
            EVENT_OBJECT_NAMECHANGE when windowObject && isTopLevel => "title_change",
            EVENT_OBJECT_NAMECHANGE when rootIsForeground => "name_change",
            EVENT_OBJECT_IME_SHOW => "ime_show",
            EVENT_OBJECT_IME_HIDE => "ime_hide",
            EVENT_OBJECT_IME_CHANGE => "ime_change",
            _ => null,
        };
    }

    /// <summary>A shown top-level window of class <c>#32770</c> is a dialog: report <c>dialog_open</c> (fused with
    /// EVENT_SYSTEM_DIALOGSTART for the same window).</summary>
    public static bool IsDialogClass(string? className) => className is "#32770" or "NUIDialog";

    /// <summary>
    /// A top-level window is a dialog when its class is a dialog class (<c>#32770</c>, Office's <c>NUIDialog</c>), or
    /// when it has an owner and is modal: the owner is disabled (MessageBox, Office's "Save your changes?", a WPF
    /// <c>ShowDialog</c> window) or it has the WS_EX_DLGMODALFRAME style. Owned windows that leave their owner enabled
    /// (tool windows, auto-complete lists) are not dialogs.
    /// </summary>
    public static bool IsDialogWindow(string? className, bool hasOwner, bool? ownerDisabled, bool dlgModalFrame) =>
        IsDialogClass(className) || (hasOwner && (ownerDisabled == true || dlgModalFrame));

    public const int WS_EX_DLGMODALFRAME = 0x0001;

    /// <summary>
    /// Application chrome whose value and name changes reflect state the application displays, not something the user
    /// changed there: Office command bars (Ribbon, status bar, quick-access toolbar; windows below <c>MsoCommandBar</c> —
    /// Ctrl+N in Excel raised ten of them), status bars (Win32 <c>msctls_statusbar32</c>: Notepad's "Ln 1, Col 2" on
    /// every keystroke) and the shell's taskbar and notification area (explorer.exe: "Action Center, 2 new
    /// notifications"; File Explorer windows, <c>CabinetWClass</c>, are not chrome). Checked on the event window's class
    /// chain before any UIA call.
    /// </summary>
    public static bool IsChrome(IEnumerable<string> ancestorClasses) => ancestorClasses.Any(ChromeClasses.Contains);

    public static readonly HashSet<string> ChromeClasses = new(StringComparer.Ordinal)
    {
        "MsoCommandBar", "msctls_statusbar32",
        "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow", "TrayNotifyWnd",
    };

    /// <summary>The same rule on an element: a StatusBar control type on the element or in its path, or an Office
    /// Ribbon / status bar pane in its path (English and Japanese Office).</summary>
    public static bool IsChromeElement(string? controlType, string? path) =>
        controlType == "StatusBar"
        || (path != null && (StatusBarStep().IsMatch(path)
            || path.Contains("Pane[@Name='Ribbon']", StringComparison.Ordinal) || path.Contains("Pane[@Name='Status Bar']", StringComparison.Ordinal)
            || path.Contains("Pane[@Name='リボン']", StringComparison.Ordinal) || path.Contains("Pane[@Name='ステータス バー']", StringComparison.Ordinal)));

    [System.Text.RegularExpressions.GeneratedRegex(@"/StatusBar(\[|/|$)")]
    private static partial System.Text.RegularExpressions.Regex StatusBarStep();
}

/// <summary>WTS session notifications and power broadcasts → schema session verbs.</summary>
public static class SessionMap
{
    public const uint WM_WTSSESSION_CHANGE = 0x02B1, WM_POWERBROADCAST = 0x0218;

    public static string? Wts(int code) => code switch
    {
        1 => "console_connect",     // WTS_CONSOLE_CONNECT
        2 => "console_disconnect",  // WTS_CONSOLE_DISCONNECT
        3 => "remote_connect",      // WTS_REMOTE_CONNECT
        4 => "remote_disconnect",   // WTS_REMOTE_DISCONNECT
        6 => "logoff",              // WTS_SESSION_LOGOFF
        7 => "session_lock",        // WTS_SESSION_LOCK
        8 => "session_unlock",      // WTS_SESSION_UNLOCK
        _ => null,                  // logon, remote control, create, terminate: not schema verbs
    };

    public static string? Power(int pbt) => pbt switch
    {
        0x4 => "power_suspend",     // PBT_APMSUSPEND
        0x12 => "power_resume",     // PBT_APMRESUMEAUTOMATIC (always sent; PBT_APMRESUMESUSPEND would duplicate it)
        _ => null,
    };
}

/// <summary>Application technology (schema <c>AppTech</c>) from the window class and the UIA FrameworkId.</summary>
public static class AppTechMap
{
    public static string Classify(string? className, string? frameworkId = null)
    {
        switch (frameworkId)
        {
            case "WPF": return "Wpf";
            case "WinForm": return "WinForms";
            case "XAML": return "Uwp";
            case "Chrome": return "Chromium";
            case "Java": return "Java";
        }
        var c = className ?? "";
        if (c.Length == 0) return "Unknown";
        if (c.StartsWith("HwndWrapper[", StringComparison.Ordinal)) return "Wpf";
        if (c.StartsWith("WindowsForms10.", StringComparison.Ordinal)) return "WinForms";
        if (c.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal) || c.StartsWith("Chrome_RenderWidgetHostHWND", StringComparison.Ordinal)) return "Chromium";
        if (c.StartsWith("Thunder", StringComparison.Ordinal)) return "Vb6";
        if (c.StartsWith("TForm", StringComparison.Ordinal) || c == "TApplication") return "Delphi";
        if (c.StartsWith("SunAwt", StringComparison.Ordinal) || c.StartsWith("GlassWndClass", StringComparison.Ordinal)) return "Java";
        if (c is "XLMAIN" or "OpusApp" or "PPTFrameClass" or "rctrl_renwnd32" or "OMain" or "Framework::CFrame") return "Office";
        if (c is "ApplicationFrameWindow" or "Windows.UI.Core.CoreWindow" || c.StartsWith("WinUIDesktopWin32WindowClass", StringComparison.Ordinal)) return "Uwp";
        if (c == "MozillaWindowClass") return "Unknown";
        return "Win32";
    }
}

/// <summary>UIA property-changed and automation events → schema element verbs and state labels.</summary>
public static class UiaEventMap
{
    /// <summary>(verb, schema property name) for a property id, or null when the property is not recorded.</summary>
    public static (string verb, string property)? Property(int propertyId) => propertyId switch
    {
        UiaIds.ValueValue => ("value_change", "Value"),
        UiaIds.Name => ("name_change", "Name"),
        UiaIds.ToggleState => ("toggle_change", "ToggleState"),
        UiaIds.SelectionItemIsSelected => ("selection_change", "IsSelected"),
        UiaIds.ExpandCollapseState => ("expand_change", "ExpandCollapseState"),
        UiaIds.IsEnabled => ("enabled_change", "IsEnabled"),
        UiaIds.ItemStatus => ("itemstatus_change", "ItemStatus"),
        _ => null,
    };

    /// <summary>The new value of a non-Value property as a label ("on", "expanded", "selected", "disabled", the name or
    /// status text). Null = unknown.</summary>
    public static string? StateLabel(int propertyId, object? value) => propertyId switch
    {
        UiaIds.ToggleState => value is int t ? t switch { 0 => "off", 1 => "on", 2 => "indeterminate", _ => null } : null,
        UiaIds.ExpandCollapseState => value is int e ? e switch { 0 => "collapsed", 1 => "expanded", 2 => "partial", 3 => "leaf", _ => null } : null,
        UiaIds.SelectionItemIsSelected => value is bool s ? (s ? "selected" : "unselected") : null,
        UiaIds.IsEnabled => value is bool b ? (b ? "enabled" : "disabled") : null,
        UiaIds.Name or UiaIds.ItemStatus => value as string,
        _ => null,
    };

    /// <summary>Is this the "nothing to report" default a provider sends when it (re)creates an element?</summary>
    public static bool IsDefault(int propertyId, string? label) =>
        string.IsNullOrEmpty(label)
        || (propertyId == UiaIds.IsEnabled && label == "enabled")
        || (propertyId == UiaIds.SelectionItemIsSelected && label == "unselected");

    public static string? Automation(int eventId) => eventId switch
    {
        UiaIds.InvokeInvokedEvent => "invoke",
        UiaIds.WindowOpenedEvent => "window_show",
        _ => null,
    };
}
