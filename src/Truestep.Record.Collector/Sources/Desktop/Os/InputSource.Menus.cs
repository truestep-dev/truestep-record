using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Collector.Sources.Lineage;

namespace Truestep.Record.Collector.Sources.Desktop.Os;

/// <summary>Clicks in popup menus (docs/lineage.md: paste / copy / cut commands): the menu's elements are read when it
/// comes to the front, and a press seen in it is resolved against them, because the menu is usually gone by the time
/// the element under the pointer could be looked up.</summary>
public sealed partial class InputSource
{
    private sealed record MenuSnapshot(long Hwnd, int Pid, string ClassName, CaptureRect? Bounds, IReadOnlyList<MenuBox> Boxes, DateTimeOffset At, bool Refreshed);

    /// <summary>The read of one menu: its own worker (never the click worker) and a short timeout; a read that times out
    /// is not retried for that menu.</summary>
    private static readonly TimeSpan MenuReadTimeout = TimeSpan.FromMilliseconds(400);

    /// <summary>A menu is forgotten this long after another window came to the front (a press queued while the menu was
    /// still in front is handled first).</summary>
    private static readonly TimeSpan MenuForgetAfter = TimeSpan.FromMilliseconds(500);

    private volatile MenuSnapshot? _menu;
    private long _menuChecked = -1;
    private DateTimeOffset? _menuLeftAt;
    private Task? _menuRead;
    private UiaWorker? _menuWorker;

    /// <summary>Per consumer tick (cheap: no UI Automation on this thread): when the foreground window becomes a popup
    /// menu of an allowed application that answers, its elements are read in the background, once, and once more
    /// shortly after (items the application adds after showing the menu). Forgotten on pause and shortly after the menu
    /// left the front.</summary>
    private void MenuTick()
    {
        nint fg = Win.Foreground();
        var now = context.Clock();
        if (context.IsPaused) { _menu = null; _menuLeftAt = null; _menuChecked = fg; return; }
        if (_menu is { } cur && cur.Hwnd != fg)
        {
            _menuLeftAt ??= now;
            if (now - _menuLeftAt.Value > MenuForgetAfter) { _menu = null; _menuLeftAt = null; }
        }
        else _menuLeftAt = null;
        if (fg == 0) return;
        if (fg != _menuChecked)
        {
            _menuChecked = fg;
            var cls = Win.ClassName(fg);
            if (!PopupMenus.IsMenuWindowClass(cls)) return;
            int pid = Win.Pid(fg);
            var exe = Processes.Exe(pid);
            if (!context.Observes(pid, exe) || context.Ping.IsSlow(pid, now)) return;
            if (!StartMenuRead(fg, pid, cls!, exe!, now, refreshed: false)) _menuChecked = -1; // a read in flight: next tick
            return;
        }
        if (_menu is { Refreshed: false } m && m.Hwnd == fg && now - m.At > TimeSpan.FromMilliseconds(600) && !context.Ping.IsSlow(m.Pid, now))
            StartMenuRead(fg, m.Pid, m.ClassName, Processes.Exe(m.Pid) ?? "", now, refreshed: true);
    }

    private bool StartMenuRead(nint hwnd, int pid, string cls, string exe, DateTimeOffset now, bool refreshed)
    {
        if (_menuRead is { IsCompleted: false }) return false; // one read at a time
        var worker = _menuWorker ??= new UiaWorker("menus", MenuReadTimeout);
        int cap = HeavyProviders.Contains(Path.GetFileName(exe)) ? PopupMenus.MaxVisitedHeavy : PopupMenus.MaxVisited;
        var bounds = CaptureOs.Bounds(hwnd);
        _menuRead = Task.Run(() =>
        {
            if (worker.TryRun(c => ReadMenu(c, hwnd, cap), out var boxes, out _) && boxes is { Count: > 0 })
                _menu = new MenuSnapshot(hwnd, pid, cls, bounds, boxes, now, refreshed);
            else if (_menu is { } m && m.Hwnd == hwnd)
                _menu = m with { Refreshed = true }; // timed out or empty: keep what was read, no further attempt
        });
        return true;
    }

    /// <summary>The menu's elements breadth-first through children queries (element-scope cache requests: names, control
    /// types, rectangles, on-screen; no values, no patterns), at most <paramref name="cap"/> visited elements and 8
    /// levels.</summary>
    private static List<MenuBox> ReadMenu(UiaWorker.Ctx c, nint hwnd, int cap)
    {
        var boxes = new List<MenuBox>();
        var req = c.Auto.CreateCacheRequest();
        foreach (var p in Uia.ElementProps) req.AddProperty(p);
        req.AddProperty(UiaIds.BoundingRectangle);
        req.TreeScope = TreeScope.TreeScope_Element;
        req.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full; // children are queried from it
        var all = c.Auto.CreateTrueCondition();
        int visited = 0;
        try
        {
            var root = c.Auto.ElementFromHandleBuildCache(hwnd, req);
            if (root == null) return boxes;
            var level = new List<IUIAutomationElement> { root };
            for (int depth = 0; depth < 8 && level.Count > 0 && visited < cap; depth++)
            {
                var next = new List<IUIAutomationElement>();
                foreach (var e in level)
                {
                    if (visited >= cap) break;
                    var found = e.FindAllBuildCache(TreeScope.TreeScope_Children, all, req);
                    for (int i = 0; i < (found?.Length ?? 0) && visited < cap; i++, visited++)
                    {
                        var child = found!.GetElement(i);
                        if (child.GetCachedPropertyValue(UiaIds.BoundingRectangle) is double[] { Length: 4 } r && r[2] > 0 && r[3] > 0)
                            boxes.Add(new MenuBox(Uia.Extract(child), new CaptureRect((int)r[0], (int)r[1], (int)(r[0] + r[2]), (int)(r[1] + r[3]))));
                        next.Add(child);
                    }
                }
                level = next;
            }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException) { }
        return boxes;
    }

    /// <summary>A left press the hook saw while the read menu was in front, on one of its items: the click on that item,
    /// and the paste / copy / cut it gives (Office's paste variants included). The item keeps its name only when it is
    /// a known command (<see cref="PopupMenus.RecordedName"/>). Null: not a menu press.</summary>
    private List<RawEvent>? MenuClick(string verb, DateTimeOffset t, int x, int y, long clipSeq, long foregroundAtPress)
    {
        var m = _menu;
        if (verb != "click" || context.IsPaused || m == null || foregroundAtPress == 0 || m.Hwnd != foregroundAtPress) return null;
        if (PopupMenus.Hit(m.Boxes, x, y, m.Bounds) is not { } item) return null;
        var exe = Processes.Exe(m.Pid);
        if (!context.Observes(m.Pid, exe) || Processes.App(m.Pid, (nint)m.Hwnd) is not { } app) return null;
        var src = item.Info;
        var info = new ElementInfo
        {
            Name = PopupMenus.RecordedName(item, m.Boxes), ControlTypeId = src.ControlTypeId, ControlType = src.ControlType,
            AutomationId = src.AutomationId, ClassName = src.ClassName, FrameworkId = src.FrameworkId,
            Pid = src.Pid != 0 ? src.Pid : m.Pid, RuntimeId = src.RuntimeId, NativeHwnd = src.NativeHwnd,
            IsActionable = src.IsActionable, FromUia = true,
        };
        var topRef = context.Refs.TopLevel((nint)m.Hwnd, m.ClassName);
        var subject = DesktopEvents.ElementSubject(info, context.Refs, topRef, exe, m.ClassName, app.Title);
        var events = new List<RawEvent>
        {
            new(SourceNames.Input, t, verb, subject)
            {
                App = app with { Tech = AppTechMap.Classify(m.ClassName, info.FrameworkId) },
                AlsoFrom = [SourceNames.Uia],
                Payload = DesktopEvents.InputPayload(null),
            },
        };
        if (PopupMenus.Command(item, m.Boxes) is { } command)
        {
            if (command is "copy" or "cut") context.CopyInputSeen();
            events.Add(new RawEvent(SourceNames.Input, t + TimeSpan.FromTicks(1), command, subject)
            {
                App = app,
                AlsoFrom = [SourceNames.Uia],
                Payload = ClipboardInput(command, app, m.Hwnd, clipSeq, "command"),
            });
        }
        return events;
    }
}
