namespace Truestep.Record.Collector.Sources.Desktop;

/// <summary>Plain data about one UI element, extracted from a UIA cache request or MSAA. No COM object leaves the
/// thread that produced it.</summary>
public sealed class ElementInfo
{
    public string? Name { get; set; }
    public int ControlTypeId { get; set; }
    public string? ControlType { get; set; }
    public string? AutomationId { get; set; }
    public string? ClassName { get; set; }
    public string? FrameworkId { get; set; }
    public bool IsPassword { get; set; }
    public int Pid { get; set; }
    /// <summary>UIA RuntimeId joined with '.', the strongest identity within a recording.</summary>
    public string? RuntimeId { get; set; }
    public long NativeHwnd { get; set; }
    public bool HasValue { get; set; }
    /// <summary>UIA ExpandCollapseState when the pattern is available (0 collapsed, 1 expanded, 2 partial, 3 leaf).</summary>
    public int? ExpandState { get; set; }
    public string? ItemStatus { get; set; }
    /// <summary>Supports Invoke, Toggle, SelectionItem or ExpandCollapse: something a click acts on.</summary>
    public bool IsActionable { get; set; }
    /// <summary>Cached IsEnabled / IsOffscreen / Value.IsReadOnly (null = not read); the <c>Is…PatternAvailable</c>
    /// properties (never the patterns themselves). For <c>target</c> on input facts.</summary>
    public bool? IsEnabled { get; set; }
    public bool? IsOffscreen { get; set; }
    public bool? IsReadOnly { get; set; }
    public bool HasInvoke { get; set; }
    public bool HasToggle { get; set; }
    public bool HasSelectionItem { get; set; }
    public bool? IsSelected { get; set; }
    public bool HasExpandCollapse { get; set; }
    public bool HasScrollItem { get; set; }
    /// <summary>MSAA role text when MSAA filled in.</summary>
    public string? MsaaRole { get; set; }
    /// <summary>MSAA contributed (name / role / state / value).</summary>
    public bool FromMsaa { get; set; }
    /// <summary>Only UIA was used.</summary>
    public bool FromUia { get; set; }

    /// <summary>Identity for refs: process + RuntimeId, else the descriptive fields (legacy elements without a runtime id).</summary>
    public string Identity => RuntimeId != null
        ? $"{Pid}:rid:{RuntimeId}"
        : $"{Pid}:h{NativeHwnd:X}|{ControlTypeId}|{AutomationId}|{Name}|{MsaaRole}";
}

/// <summary>UI Automation ids (UIAutomationClient.h) used by the desktop sources.</summary>
public static class UiaIds
{
    public const int RuntimeId = 30000, ProcessId = 30002, ControlType = 30003, Name = 30005, IsEnabled = 30010,
        AutomationId = 30011, ClassName = 30012, IsInvokePatternAvailable = 30031, IsSelectionItemPatternAvailable = 30036,
        IsTogglePatternAvailable = 30041, HelpText = 30013, ItemStatus = 30026, IsPassword = 30019,
        NativeWindowHandle = 30020, FrameworkId = 30024, IsExpandCollapsePatternAvailable = 30028,
        IsValuePatternAvailable = 30043, ValueValue = 30045, ExpandCollapseState = 30070,
        SelectionItemIsSelected = 30079, ToggleState = 30086, LabeledBy = 30018, IsOffscreen = 30022,
        IsScrollItemPatternAvailable = 30035, ValueIsReadOnly = 30046, BoundingRectangle = 30001;

    public const int InvokeInvokedEvent = 20009, WindowOpenedEvent = 20016;

    public const int ButtonType = 50000, ComboBoxType = 50003, EditType = 50004, TextType = 50020, DocumentType = 50030,
        WindowType = 50032, PaneType = 50033;

    /// <summary>The control type id of a <see cref="ControlTypeName"/> (0 when unknown).</summary>
    public static int ControlTypeId(string? name)
    {
        for (int id = 50000; id <= 50040; id++)
            if (ControlTypeName(id) == name) return id;
        return 0;
    }

    public static string ControlTypeName(int id) => id switch
    {
        50000 => "Button", 50001 => "Calendar", 50002 => "CheckBox", 50003 => "ComboBox", 50004 => "Edit",
        50005 => "Hyperlink", 50006 => "Image", 50007 => "ListItem", 50008 => "List", 50009 => "Menu",
        50010 => "MenuBar", 50011 => "MenuItem", 50012 => "ProgressBar", 50013 => "RadioButton",
        50014 => "ScrollBar", 50015 => "Slider", 50016 => "Spinner", 50017 => "StatusBar", 50018 => "Tab",
        50019 => "TabItem", 50020 => "Text", 50021 => "ToolBar", 50022 => "ToolTip", 50023 => "Tree",
        50024 => "TreeItem", 50025 => "Custom", 50026 => "Group", 50027 => "Thumb", 50028 => "DataGrid",
        50029 => "DataItem", 50030 => "Document", 50031 => "SplitButton", 50032 => "Window", 50033 => "Pane",
        50034 => "Header", 50035 => "HeaderItem", 50036 => "Table", 50037 => "TitleBar", 50038 => "Separator",
        50039 => "SemanticZoom", 50040 => "AppBar",
        _ => "Custom",
    };
}
