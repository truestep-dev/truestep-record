using System.Runtime.InteropServices;
using Interop.UIAutomationClient;
using Wintrail.Collector.Pipeline;
using Wintrail.Collector.Sources.Lineage;

namespace Wintrail.Collector.Sources.Desktop.Os;

/// <summary>Clicks in popup menus (docs/lineage.md: paste / copy / cut commands): the menu's elements are read when it
/// comes to the front, and a press seen in it is resolved against them, because the menu is usually gone by the time
/// the element under the pointer could be looked up.</summary>
public sealed partial class InputSource
{
    private sealed record MenuSnapshot(long Hwnd, int Pid, string ClassName, IReadOnlyList<MenuBox> Boxes, DateTimeOffset At, bool Refreshed);

    private MenuSnapshot? _menu;
    private long _menuChecked = -1;

    /// <summary>Per consumer tick: when the foreground window is a popup menu of an allowed application, read its elements
    /// once (and once more shortly after, for items the application adds after showing the menu). Forgotten when another
    /// window comes to the front — but not before a press seen in the menu was handled (the press is queued first).</summary>
    private void MenuTick(UiaWorker worker)
    {
        nint fg = Win.Foreground();
        var now = context.Clock();
        if (fg == 0 || context.IsPaused) { _menuChecked = fg; return; }
        if (fg != _menuChecked)
        {
            _menuChecked = fg;
            var cls = Win.ClassName(fg);
            if (!PopupMenus.IsMenuWindowClass(cls)) return; // keep the last menu until a press elsewhere replaces the need
            int pid = Win.Pid(fg);
            if (!context.Allowed(Processes.Exe(pid))) return;
            _menu = Snapshot(worker, fg, pid, cls!, now, refreshed: false);
            return;
        }
        if (_menu is { Refreshed: false } m && m.Hwnd == fg && now - m.At > TimeSpan.FromMilliseconds(600))
            _menu = Snapshot(worker, fg, m.Pid, m.ClassName, now, refreshed: true) ?? m with { Refreshed = true };
    }

    private MenuSnapshot? Snapshot(UiaWorker worker, nint hwnd, int pid, string cls, DateTimeOffset now, bool refreshed) =>
        worker.TryRun(c => ReadMenu(c, hwnd), out var boxes, out _) && boxes is { Count: > 0 }
            ? new MenuSnapshot(hwnd, pid, cls, boxes, now, refreshed) : null;

    /// <summary>The menu's elements breadth-first through children queries (element-scope cache requests: names, control
    /// types, rectangles; no values, no patterns), at most <see cref="PopupMenus.MaxBoxes"/> and 8 levels.</summary>
    private static List<MenuBox> ReadMenu(UiaWorker.Ctx c, nint hwnd)
    {
        var boxes = new List<MenuBox>();
        var req = c.Auto.CreateCacheRequest();
        foreach (var p in Uia.ElementProps) req.AddProperty(p);
        req.AddProperty(UiaIds.BoundingRectangle);
        req.TreeScope = TreeScope.TreeScope_Element;
        req.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full; // children are queried from it
        var all = c.Auto.CreateTrueCondition();
        try
        {
            var root = c.Auto.ElementFromHandleBuildCache(hwnd, req);
            if (root == null) return boxes;
            var level = new List<IUIAutomationElement> { root };
            for (int depth = 0; depth < 8 && level.Count > 0 && boxes.Count < PopupMenus.MaxBoxes; depth++)
            {
                var next = new List<IUIAutomationElement>();
                foreach (var e in level)
                {
                    var found = e.FindAllBuildCache(TreeScope.TreeScope_Children, all, req);
                    for (int i = 0; i < (found?.Length ?? 0) && boxes.Count < PopupMenus.MaxBoxes; i++)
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

    /// <summary>A left press the hook saw while the snapshotted menu was in front, on one of its items: the click on that
    /// item, and the paste / copy / cut it gives (Office's paste variants included). Null: not a menu press.</summary>
    private List<RawEvent>? MenuClick(string verb, DateTimeOffset t, int x, int y, long clipSeq, long foregroundAtPress)
    {
        if (verb != "click" || context.IsPaused || _menu is not { } m || foregroundAtPress == 0 || m.Hwnd != foregroundAtPress) return null;
        if (PopupMenus.Hit(m.Boxes, x, y) is not { } item) return null;
        var exe = Processes.Exe(m.Pid);
        if (!context.Allowed(exe) || Processes.App(m.Pid, (nint)m.Hwnd) is not { } app) return null;
        var info = item.Info;
        if (info.Pid == 0) info.Pid = m.Pid;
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
