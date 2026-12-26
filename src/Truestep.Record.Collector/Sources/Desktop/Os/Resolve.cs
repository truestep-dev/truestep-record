using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Windows.Win32;
using Windows.Win32.Foundation;
using Truestep.Record.Collector.Pipeline;

namespace Truestep.Record.Collector.Sources.Desktop.Os;

/// <summary>An element resolved on the UIA worker: plain data, its ref, the value (if read) and the reason it was not.</summary>
internal sealed record Resolved(ElementInfo Info, string Ref, string? Value, string? ValueSkip)
{
    /// <summary>Refs of the elements between the one under the pointer and <see cref="Info"/> (click retargeting).</summary>
    public IReadOnlyList<string> Inner { get; init; } = [];
    /// <summary>Refs of ancestors above <see cref="Info"/> that were fetched anyway (an effect on them is the same press).</summary>
    public IReadOnlyList<string> Ancestors { get; init; } = [];
    /// <summary>Found as the focused element, not through the event's own window: the event's window says nothing
    /// about where the element lives (a focus WinEvent can still name a dialog that is closing).</summary>
    public bool ViaFocused { get; init; }
    /// <summary>Root window of the element's nearest ancestor (or itself) with a window handle, 0 = unknown.</summary>
    public long OwnRoot { get; init; }
    /// <summary>The live UIA element of <see cref="Info"/> (clicks only): the uniqueness count that follows on the same
    /// worker starts from it. Never leaves the UIA workers.</summary>
    public object? Live { get; init; }
}

/// <summary>
/// Resolving the element behind a WinEvent or a click, on a <see cref="UiaWorker"/> thread: UIA first (focused element,
/// then ElementFromIAccessible, then ElementFromHandle), MSAA as the fallback (legacy Win32 / VB6 / Delphi, or a UIA
/// element without a name). Element-scope cache requests only; values only through the <see cref="ValuePolicy"/>.
/// </summary>
internal static class Resolve
{
    public sealed record Request(nint Hwnd, int IdObject, int IdChild, int Pid, bool PreferFocused, bool ReadValue, nint TopLevel);

    public static Resolved? FromEvent(UiaWorker.Ctx c, Request r, DesktopContext dc)
    {
        var exe = Processes.Exe(r.Pid);
        if (r.PreferFocused)
        {
            try
            {
                var f = c.Auto.GetFocusedElementBuildCache(c.Cache);
                if (f != null)
                {
                    var info = Uia.Extract(f);
                    if (info.Pid == r.Pid)
                    {
                        // the path is relative to the element's own top level, not the event's window (which can be a
                        // closing dialog while the focus is already back in the main window)
                        long known = dc.Refs.KnownTopLevel(dc.Refs.Element(info));
                        // Office reports focus inside its dialogs on the main window: the element's own window decides.
                        // Windowless elements (NetUI, WPF) take the nearest ancestor with a handle (a few parent calls,
                        // element-scope cache), only while the element's window is not known yet
                        long nativeAncestor = info.NativeHwnd != 0 ? info.NativeHwnd : known == 0 ? Uia.NativeAncestor(c, f) : 0;
                        long own = nativeAncestor != 0 ? Win.Root((nint)nativeAncestor) : 0;
                        long top = PathTopLevel(true, r.TopLevel, own, known);
                        return Finish(c, f, info, r with { TopLevel = (nint)top }, dc, exe) with { ViaFocused = true, OwnRoot = own };
                    }
                }
            }
            catch (Exception ex) when (ex is COMException or ArgumentException) { /* fall through */ }
        }

        var acc = AccessibleFromEvent(r.Hwnd, r.IdObject, r.IdChild, out var child);
        if (acc != null)
        {
            try
            {
                var e = c.Auto.ElementFromIAccessibleBuildCache(acc, child is int ci ? ci : 0, c.Cache);
                if (e != null)
                {
                    var info = Uia.Extract(e);
                    if (info.Pid == 0) info.Pid = r.Pid;
                    var res = Finish(c, e, info, r, dc, exe);
                    if (string.IsNullOrEmpty(info.Name) || (r.ReadValue && res.Value == null && res.ValueSkip is null or "no-value"))
                        return FillFromMsaa(res, acc, child, r, dc, exe);
                    return res;
                }
            }
            // E_INVALIDARG surfaces as ArgumentException (WPF name/value WinEvents through the UIA→MSAA bridge)
            catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException) { }
            var m = new ElementInfo { Pid = r.Pid, NativeHwnd = r.Hwnd };
            return FillFromMsaa(new Resolved(m, "", null, r.ReadValue ? null : "off"), acc, child, r, dc, exe);
        }

        if (r.Hwnd != 0)
        {
            try
            {
                var e = c.Auto.ElementFromHandleBuildCache(r.Hwnd, c.Cache);
                if (e != null) return Finish(c, e, Uia.Extract(e), r, dc, exe);
            }
            catch (Exception ex) when (ex is COMException or ArgumentException) { }
        }
        return null;
    }

    /// <summary>
    /// The top-level window an element path is computed against: the element's own root window (Win32 controls such as
    /// the buttons of a #32770 dialog have one), else — for an element found as "the focused element" — the window it
    /// was last reliably seen in, else the event's window. 0 = no path.
    /// </summary>
    internal static long PathTopLevel(bool viaFocused, long eventRoot, long elementOwnRoot, long knownTopLevel) =>
        elementOwnRoot != 0 ? elementOwnRoot : viaFocused ? knownTopLevel : eventRoot;

    /// <summary>
    /// The element a click is about (never reads values): the element under the pointer, retargeted to the nearest
    /// ancestor that supports Invoke / Toggle / SelectionItem / ExpandCollapse (at most <see cref="ClickTarget.MaxUp"/>
    /// parents, element-scope cache requests). The other fetched elements' refs are kept, so an effect on any of them is
    /// attributed as <c>sameElement</c>.
    /// </summary>
    public static Resolved? FromPoint(UiaWorker.Ctx c, int x, int y, nint topLevel, DesktopContext dc)
    {
        var e = c.Auto.ElementFromPointBuildCache(new tagPOINT { x = x, y = y }, c.Cache);
        if (e == null) return null;
        var chain = new List<(IUIAutomationElement el, ElementInfo info)> { (e, Uia.Extract(e)) };
        if (!chain[0].info.IsActionable)
        {
            try
            {
                var walker = c.Auto.ControlViewWalker;
                for (int i = 0; i < ClickTarget.MaxUp; i++)
                {
                    var last = chain[^1];
                    if (last.info.IsActionable || (topLevel != 0 && last.info.NativeHwnd == topLevel)) break;
                    var parent = walker.GetParentElementBuildCache(last.el, c.Cache);
                    if (parent == null) break;
                    chain.Add((parent, Uia.Extract(parent)));
                }
            }
            catch (Exception ex) when (ex is COMException or ArgumentException) { }
        }
        int pick = ClickTarget.Pick(chain.Select(x => (x.info.IsActionable, topLevel != 0 && x.info.NativeHwnd == topLevel)).ToList());
        var (el, info) = chain[pick];
        if (info.Pid == 0) info.Pid = chain[0].info.Pid;
        var exe = Processes.Exe(info.Pid);
        var r = new Request(0, 0, 0, info.Pid, false, false, topLevel);
        var refs = chain.Select((x, i) => i == pick ? null : dc.Refs.Element(x.info, Describe(x.info, exe, topLevel))).ToList();
        return Finish(c, el, info, r, dc, exe) with
        {
            Live = el,
            Inner = refs.Take(pick).OfType<string>().ToList(),
            Ancestors = refs.Skip(pick + 1).OfType<string>().ToList(),
        };
    }

    private static Resolved Finish(UiaWorker.Ctx c, IUIAutomationElement e, ElementInfo info, Request r, DesktopContext dc, string? exe)
    {
        string? value = null, skip = null;
        if (r.ReadValue) (value, skip) = Uia.ReadValue(e, info, dc.Values, exe);
        var elementRef = dc.Refs.Element(info);
        if (dc.Options.ElementPaths && r.TopLevel != 0 && !dc.Refs.HasPath(elementRef))
        {
            try
            {
                if (Uia.Path(c, e, r.TopLevel, ValuePolicy.IsBrowser(exe), out var web) is { } path)
                {
                    dc.Refs.Element(info, Describe(info, exe, r.TopLevel));
                    dc.Refs.SetPath(elementRef, path, web);
                }
            }
            catch (Exception ex) when (ex is COMException or ArgumentException) { }
        }
        return new Resolved(info, elementRef, value, skip);
    }

    internal static ElementDescription? Describe(ElementInfo info, string? exe, nint topLevel) => exe == null ? null
        : new ElementDescription(info.AutomationId, ValuePolicy.LabelName(info), info.ControlTypeId != 0 ? UiaIds.ControlTypeName(info.ControlTypeId) : null,
            info.ClassName, info.FrameworkId, null, exe, Win.ClassName(topLevel), Win.Text(topLevel), TopLevelPid: Win.Pid(topLevel));

    private static Resolved FillFromMsaa(Resolved res, IAccessible acc, object? child, Request r, DesktopContext dc, string? exe)
    {
        var info = res.Info;
        var v = child ?? 0;
        bool used = false;
        try
        {
            var n = acc.get_accName(v);
            if (!string.IsNullOrEmpty(n) && string.IsNullOrEmpty(info.Name)) { info.Name = n; used = true; }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException) { }
        try
        {
            if (acc.get_accRole(v) is int role)
            {
                info.MsaaRole = RoleText((uint)role);
                if (role == 0x2E && info.ControlTypeId == 0) info.ControlTypeId = UiaIds.ComboBoxType; // ROLE_SYSTEM_COMBOBOX
                if (role == 0x2A && info.ControlTypeId == 0) info.ControlTypeId = UiaIds.EditType;     // ROLE_SYSTEM_TEXT
                if (role == 0x2B && info.ControlTypeId == 0) info.ControlTypeId = UiaIds.ButtonType;   // ROLE_SYSTEM_PUSHBUTTON
                used = true;
            }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException) { }
        try
        {
            if (acc.get_accState(v) is int st && (st & 0x20000000) != 0) info.IsPassword = true; // STATE_SYSTEM_PROTECTED
        }
        catch (Exception ex) when (ex is COMException or ArgumentException) { }
        string? value = res.Value, skip = res.ValueSkip;
        if (value == null && r.ReadValue)
        {
            // accValue has the same side-effect risk as ValuePattern: same policy
            skip = dc.Values.DenyReason(info, exe);
            if (skip == null)
            {
                try { value = acc.get_accValue(v); }
                catch (Exception ex) when (ex is COMException or ArgumentException) { skip = "read-error"; }
                used |= value != null;
            }
        }
        info.FromMsaa = used;
        if (used) dc.MsaaUsed();
        // the ref may change now that MSAA filled in the identity of a legacy element
        var elementRef = info.RuntimeId != null && res.Ref.Length > 0 ? res.Ref : dc.Refs.Element(info);
        return new Resolved(info, elementRef, value, skip);
    }

    private static IAccessible? AccessibleFromEvent(nint hwnd, int idObject, int idChild, out object? child)
    {
        child = null;
        if (hwnd == 0) return null;
        try
        {
            var hr = PInvoke.AccessibleObjectFromEvent((HWND)hwnd, unchecked((uint)idObject), unchecked((uint)idChild), out var acc, out var c);
            if (hr.Failed || acc == null) return null;
            child = c;
            // same COM interface (IID 618736E0-…) as the UIA interop's IAccessible: the cast is a QueryInterface
            return (object)acc as IAccessible;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException) { return null; }
    }

    private static string RoleText(uint role)
    {
        Span<char> b = stackalloc char[128];
        uint n = PInvoke.GetRoleText(role, b);
        return n > 0 ? new string(b[..(int)n]) : role.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
