using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using Interop.UIAutomationClient;

namespace Wintrail.Collector.Sources.Desktop.Os;

/// <summary>
/// Runs UI Automation (and MSAA) calls on a dedicated MTA thread with a per-call timeout. When a call does not return in
/// time, the caller gets "uia_timeout" and the thread is abandoned (it may finish or hang in the background) and a fresh
/// one takes over, so one stuck provider cannot stall the collector. Only plain data (<see cref="ElementInfo"/>) leaves
/// the worker. Planned: a separate worker process (a hung thread cannot be reclaimed).
/// </summary>
internal sealed class UiaWorker : IDisposable
{
    internal sealed class Ctx
    {
        public required IUIAutomation Auto;
        /// <summary>Element-scope cache request with a live reference (for the gated value read and parent navigation).</summary>
        public required IUIAutomationCacheRequest Cache;
        /// <summary>Name + control type only, no live reference.</summary>
        public required IUIAutomationCacheRequest NamesOnly;
        /// <summary>Name + control type with a live reference (dialog containers are queried further).</summary>
        public required IUIAutomationCacheRequest NamesLive;
        /// <summary>RuntimeId only, with a live reference (uniqueness counting walks into the matches).</summary>
        public required IUIAutomationCacheRequest Ids;
    }

    private sealed class Item(Func<Ctx, object?> work)
    {
        public readonly Func<Ctx, object?> Work = work;
        public readonly TaskCompletionSource<object?> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Instance
    {
        public readonly BlockingCollection<Item> Queue = [];
        public volatile bool Abandoned;
    }

    private readonly string _name;
    private readonly TimeSpan _timeout;
    private readonly Lock _lock = new();
    private Instance _cur;
    private long _calls, _timeouts, _errors, _restarts, _totalMs;

    public long Calls => Interlocked.Read(ref _calls);
    public long Timeouts => Interlocked.Read(ref _timeouts);
    public long Errors => Interlocked.Read(ref _errors);
    public long Restarts => Interlocked.Read(ref _restarts);
    public double AverageMs => Calls == 0 ? 0 : (double)Interlocked.Read(ref _totalMs) / Calls;
    public string? InitError { get; private set; }

    public UiaWorker(string name, TimeSpan timeout)
    {
        _name = name;
        _timeout = timeout;
        _cur = StartInstance();
    }

    private Instance StartInstance()
    {
        var inst = new Instance();
        var t = new Thread(() => Loop(inst)) { IsBackground = true, Name = "wintrail-uia-" + _name };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
        return inst;
    }

    private void Loop(Instance inst)
    {
        Ctx? ctx = null;
        try
        {
            lock (Uia.InitLock)
            {
                var auto = Uia.Automation();
                ctx = new Ctx { Auto = auto, Cache = Uia.ElementCache(auto, live: true), NamesOnly = Uia.NamesCache(auto), NamesLive = Uia.NamesCache(auto, live: true), Ids = Uia.IdsCache(auto) };
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or ArgumentException)
        {
            InitError = $"UI Automation unavailable: 0x{ex.HResult:X8} {ex.Message}";
        }
        foreach (var item in inst.Queue.GetConsumingEnumerable())
        {
            if (inst.Abandoned || ctx == null) { item.Tcs.TrySetCanceled(); continue; }
            try { item.Tcs.TrySetResult(item.Work(ctx)); }
            catch (Exception ex) { item.Tcs.TrySetException(ex); }
        }
    }

    /// <summary>Runs <paramref name="work"/> on the UIA thread. False on timeout (the worker is replaced) or error.</summary>
    public bool TryRun<T>(Func<Ctx, T> work, out T? result, out string? error, TimeSpan? timeout = null)
    {
        result = default;
        error = null;
        Instance inst;
        lock (_lock) inst = _cur;
        var item = new Item(c => work(c));
        long t0 = Environment.TickCount64;
        Interlocked.Increment(ref _calls);
        try { inst.Queue.Add(item); }
        catch (InvalidOperationException) { error = "uia_stopped"; return false; }
        bool done;
        try { done = item.Tcs.Task.Wait(timeout ?? _timeout); }
        catch (AggregateException ae)
        {
            Interlocked.Increment(ref _errors);
            Interlocked.Add(ref _totalMs, Environment.TickCount64 - t0);
            error = ae.InnerException switch
            {
                COMException ce => $"uia_0x{ce.HResult:x8}",
                TaskCanceledException => "uia_unavailable",
                { } e => "uia_" + e.GetType().Name,
                null => "uia_error",
            };
            return false;
        }
        Interlocked.Add(ref _totalMs, Environment.TickCount64 - t0);
        if (!done)
        {
            Interlocked.Increment(ref _timeouts);
            error = "uia_timeout";
            lock (_lock)
            {
                if (ReferenceEquals(_cur, inst))
                {
                    inst.Abandoned = true;
                    inst.Queue.CompleteAdding();
                    _cur = StartInstance();
                    Interlocked.Increment(ref _restarts);
                }
            }
            return false;
        }
        result = (T?)item.Tcs.Task.Result;
        return true;
    }

    public string Stats() => $"calls={Calls} timeouts={Timeouts} errors={Errors} restarts={Restarts} avgMs={AverageMs:F1}";

    public void Dispose()
    {
        lock (_lock) _cur.Queue.CompleteAdding();
    }
}

/// <summary>UIA client helpers shared by the enrichment workers and the event hub. All run on MTA threads.</summary>
internal static class Uia
{
    /// <summary>Held during UIA client initialisation: creating / initialising two clients at once failed on Windows
    /// Server 2022 ("Unexpected HRESULT", prototype run 2026-11-21).</summary>
    public static readonly Lock InitLock = new();
    private static CUIAutomation8? _shared;

    /// <summary>One CUIAutomation8 per process (an MTA object, usable from any MTA thread); creation is retried.</summary>
    public static IUIAutomation Automation()
    {
        lock (InitLock)
        {
            if (_shared != null) return _shared;
            for (int i = 0; ; i++)
            {
                try
                {
                    var a = new CUIAutomation8();
                    // UIA's own cross-process timeouts as a second line of defence
                    try { a.ConnectionTimeout = 2000; a.TransactionTimeout = 2000; } catch (COMException) { }
                    return _shared = a;
                }
                catch (COMException) when (i < 3) { Thread.Sleep(200); }
            }
        }
    }

    private static readonly int[] ElementProps =
    [
        UiaIds.RuntimeId, UiaIds.ProcessId, UiaIds.ControlType, UiaIds.Name, UiaIds.AutomationId, UiaIds.ClassName,
        UiaIds.IsPassword, UiaIds.NativeWindowHandle, UiaIds.FrameworkId, UiaIds.IsValuePatternAvailable,
        UiaIds.IsExpandCollapsePatternAvailable, UiaIds.ExpandCollapseState, UiaIds.ItemStatus,
        UiaIds.IsInvokePatternAvailable, UiaIds.IsTogglePatternAvailable, UiaIds.IsSelectionItemPatternAvailable,
        // replay facts (target): state and pattern availability as properties; patterns are never acquired
        UiaIds.IsEnabled, UiaIds.IsOffscreen, UiaIds.IsScrollItemPatternAvailable, UiaIds.ValueIsReadOnly,
    ];

    /// <summary>The event's own element only (TreeScope_Element): one round trip, no tree walk (screenpipe #4350).
    /// Value.Value is deliberately not cached: it is read separately, only when the value policy allows.</summary>
    public static IUIAutomationCacheRequest ElementCache(IUIAutomation auto, bool live)
    {
        var c = auto.CreateCacheRequest();
        foreach (var p in ElementProps) c.AddProperty(p);
        c.TreeScope = TreeScope.TreeScope_Element;
        c.AutomationElementMode = live ? AutomationElementMode.AutomationElementMode_Full : AutomationElementMode.AutomationElementMode_None;
        return c;
    }

    public static IUIAutomationCacheRequest NamesCache(IUIAutomation auto, bool live = false)
    {
        var c = auto.CreateCacheRequest();
        c.AddProperty(UiaIds.Name);
        c.AddProperty(UiaIds.ControlType);
        c.TreeScope = TreeScope.TreeScope_Element;
        c.AutomationElementMode = live ? AutomationElementMode.AutomationElementMode_Full : AutomationElementMode.AutomationElementMode_None;
        return c;
    }

    public static IUIAutomationCacheRequest IdsCache(IUIAutomation auto)
    {
        var c = auto.CreateCacheRequest();
        c.AddProperty(UiaIds.RuntimeId);
        c.TreeScope = TreeScope.TreeScope_Element;
        c.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full;
        return c;
    }

    /// <summary>Counts of <c>uniqueness</c> and, when siblings were enumerated, the path with sibling indexes.</summary>
    public sealed record UniquenessCounts(int? AutomationId, int? Name, int? Path, IReadOnlyList<Pipeline.PathStepInfo>? IndexedPath);

    /// <summary>
    /// W1 <c>uniqueness</c> of a clicked element (docs/event-schema.md#replay-facts): within its scope — the top-level
    /// window, or for web content the page (the innermost Document above it) — the elements with the same control type
    /// and the same AutomationId, the same Name (one <c>FindAll</c> over descendants each, with an id-only cache), and
    /// those its path matches (<see cref="UniquenessCounter.CountPath"/>, children-only queries). Reads only; the caller
    /// bounds it with a short timeout.
    /// </summary>
    public static UniquenessCounts Uniqueness(UiaWorker.Ctx c, IUIAutomationElement target, ElementInfo info, string? name,
        long topLevelHwnd, bool webContent, IReadOnlyList<Pipeline.PathStepInfo>? path)
    {
        var walker = c.Auto.ControlViewWalker;
        var chain = new List<(IUIAutomationElement el, string? id)>();
        IUIAutomationElement? root = null;
        var cur = walker.GetParentElementBuildCache(target, c.Cache);
        chain.Add((target, info.RuntimeId));
        for (int i = 0; cur != null && i < 24; i++)
        {
            var ci = Extract(cur);
            chain.Add((cur, ci.RuntimeId));
            if ((webContent && ci.ControlTypeId == UiaIds.DocumentType) || (!webContent && ci.NativeHwnd == topLevelHwnd)) { root = cur; break; }
            cur = walker.GetParentElementBuildCache(cur, c.Cache);
        }
        if (root == null)
        {
            if (webContent || topLevelHwnd == 0) return new UniquenessCounts(null, null, null, null);
            root = c.Auto.ElementFromHandle((nint)topLevelHwnd);
            chain.Clear();
            if (root == null) return new UniquenessCounts(null, null, null, null);
        }
        var type = c.Auto.CreatePropertyCondition(UiaIds.ControlType, info.ControlTypeId);
        int? Count(int property, string? value)
        {
            if (string.IsNullOrEmpty(value) || info.ControlTypeId == 0) return null;
            var found = root.FindAllBuildCache(TreeScope.TreeScope_Descendants,
                c.Auto.CreateAndCondition(type, c.Auto.CreatePropertyCondition(property, value)), c.Ids);
            return found?.Length ?? 0;
        }
        int? byId = Count(UiaIds.AutomationId, info.AutomationId);
        int? byName = Count(UiaIds.Name, name);
        int? byPath = null;
        IReadOnlyList<Pipeline.PathStepInfo>? indexed = null;
        if (path != null && chain.Count > 0)
        {
            // the element's own node at each step, outermost first (chain: target … root)
            var own = chain.Take(chain.Count - 1).Reverse().Select(x => x.id).ToList();
            var r = UniquenessCounter.CountPath(root, path, (node, step) =>
            {
                IUIAutomationCondition cond = c.Auto.CreatePropertyCondition(UiaIds.ControlType, UiaIds.ControlTypeId(step.ControlType));
                if (!string.IsNullOrEmpty(step.AutomationId)) cond = c.Auto.CreateAndCondition(cond, c.Auto.CreatePropertyCondition(UiaIds.AutomationId, step.AutomationId));
                else if (!string.IsNullOrEmpty(step.Name)) cond = c.Auto.CreateAndCondition(cond, c.Auto.CreatePropertyCondition(UiaIds.Name, step.Name));
                var found = node.FindAllBuildCache(TreeScope.TreeScope_Children, cond, c.Ids);
                int n = Math.Min(found?.Length ?? 0, UniquenessCounter.MaxLevelNodes + 1);
                var list = new List<IUIAutomationElement>(n);
                for (int k = 0; k < n; k++) list.Add(found!.GetElement(k));
                return list;
            }, node => node.GetCachedPropertyValue(UiaIds.RuntimeId) is int[] rid ? string.Join('.', rid) : null, own);
            byPath = r.Count;
            if (r.Steps.Zip(path).Any(p => p.First.Index != p.Second.Index)) indexed = r.Steps;
        }
        return new UniquenessCounts(byId, byName, byPath, indexed);
    }

    private static string? Str(IUIAutomationElement e, int p) => e.GetCachedPropertyValue(p) is string s && s.Length > 0 ? s : null;

    /// <summary>Cached properties only: never a cross-process call.</summary>
    public static ElementInfo Extract(IUIAutomationElement e)
    {
        var info = new ElementInfo { FromUia = true };
        info.Name = Str(e, UiaIds.Name);
        if (e.GetCachedPropertyValue(UiaIds.ControlType) is int ct) { info.ControlTypeId = ct; info.ControlType = UiaIds.ControlTypeName(ct); }
        info.AutomationId = Str(e, UiaIds.AutomationId);
        info.ClassName = Str(e, UiaIds.ClassName);
        info.FrameworkId = Str(e, UiaIds.FrameworkId);
        info.IsPassword = e.GetCachedPropertyValue(UiaIds.IsPassword) is true;
        if (e.GetCachedPropertyValue(UiaIds.ProcessId) is int pid) info.Pid = pid;
        if (e.GetCachedPropertyValue(UiaIds.NativeWindowHandle) is int h) info.NativeHwnd = h;
        if (e.GetCachedPropertyValue(UiaIds.RuntimeId) is int[] rid) info.RuntimeId = string.Join('.', rid);
        info.HasValue = e.GetCachedPropertyValue(UiaIds.IsValuePatternAvailable) is true;
        if (e.GetCachedPropertyValue(UiaIds.IsExpandCollapsePatternAvailable) is true && e.GetCachedPropertyValue(UiaIds.ExpandCollapseState) is int es)
            info.ExpandState = es;
        info.ItemStatus = Str(e, UiaIds.ItemStatus);
        info.HasInvoke = e.GetCachedPropertyValue(UiaIds.IsInvokePatternAvailable) is true;
        info.HasToggle = e.GetCachedPropertyValue(UiaIds.IsTogglePatternAvailable) is true;
        info.HasSelectionItem = e.GetCachedPropertyValue(UiaIds.IsSelectionItemPatternAvailable) is true;
        info.HasExpandCollapse = e.GetCachedPropertyValue(UiaIds.IsExpandCollapsePatternAvailable) is true;
        info.HasScrollItem = e.GetCachedPropertyValue(UiaIds.IsScrollItemPatternAvailable) is true;
        info.IsActionable = info.HasInvoke || info.HasToggle || info.HasSelectionItem || info.HasExpandCollapse;
        if (e.GetCachedPropertyValue(UiaIds.IsEnabled) is bool enabled) info.IsEnabled = enabled;
        if (e.GetCachedPropertyValue(UiaIds.IsOffscreen) is bool offscreen) info.IsOffscreen = offscreen;
        if (info.HasValue && e.GetCachedPropertyValue(UiaIds.ValueIsReadOnly) is bool ro) info.IsReadOnly = ro;
        return info;
    }

    /// <summary>Reads ValuePattern.Value with a separate call, only when <paramref name="policy"/> allows it.</summary>
    public static (string? value, string? denyReason) ReadValue(IUIAutomationElement e, ElementInfo info, ValuePolicy policy, string? exe)
    {
        if (!info.HasValue) return (null, "no-value");
        var deny = policy.DenyReason(info, exe);
        if (deny != null) return (null, deny);
        try { return (e.GetCurrentPropertyValue(UiaIds.ValueValue) as string, null); }
        catch (COMException) { return (null, "read-error"); }
    }

    /// <summary>The window handle of the element's nearest ancestor that has one (parent navigation with an
    /// element-scope cache, at most <paramref name="maxDepth"/> steps); 0 if none was found.</summary>
    public static long NativeAncestor(UiaWorker.Ctx c, IUIAutomationElement e, int maxDepth = 8)
    {
        var walker = c.Auto.ControlViewWalker;
        var chain = new List<long>();
        var cur = e;
        for (int i = 0; cur != null && i <= maxDepth; i++)
        {
            long h = cur.GetCachedPropertyValue(UiaIds.NativeWindowHandle) is int n ? n : 0;
            chain.Add(h);
            if (h != 0) break;
            cur = walker.GetParentElementBuildCache(cur, c.Cache);
        }
        return PathBuilder.FirstWindowHandle(chain);
    }

    /// <summary>
    /// The parent chain of <paramref name="e"/> up to the top-level window, with element-scope cache requests only
    /// (O(depth) calls, no subtree or sibling enumeration). Null if the top level was not reached within <paramref name="maxDepth"/>.
    /// </summary>
    public static IReadOnlyList<Pipeline.PathStepInfo>? Path(UiaWorker.Ctx c, IUIAutomationElement e, long topLevelHwnd, int maxDepth = 24) =>
        Path(c, e, topLevelHwnd, false, out _, maxDepth);

    /// <summary>As <see cref="Path(UiaWorker.Ctx, IUIAutomationElement, long, int)"/>; in a browser
    /// (<paramref name="browser"/>) web content gets a page-relative path (<see cref="PathBuilder.Build(IReadOnlyList{AncestorFact}, long, bool, out bool)"/>).</summary>
    public static IReadOnlyList<Pipeline.PathStepInfo>? Path(UiaWorker.Ctx c, IUIAutomationElement e, long topLevelHwnd, bool browser, out bool webContent, int maxDepth = 24)
    {
        var walker = c.Auto.ControlViewWalker;
        var chain = new List<AncestorFact>();
        var cur = e;
        for (int i = 0; cur != null && i < maxDepth; i++)
        {
            var info = Extract(cur);
            chain.Add(new AncestorFact(info.ControlTypeId, info.AutomationId, info.Name, info.ClassName, info.NativeHwnd, HasValue: info.HasValue));
            if (info.NativeHwnd == topLevelHwnd) break;
            cur = walker.GetParentElementBuildCache(cur, c.Cache);
        }
        return PathBuilder.Build(chain, topLevelHwnd, browser, out webContent);
    }

    /// <summary>Buttons below a dialog's containers (see <see cref="DialogContent.DeepButtons"/>).</summary>
    public static List<string> DeepDialogButtons(UiaWorker.Ctx c, nint hwnd)
    {
        var root = c.Auto.ElementFromHandle(hwnd);
        if (root == null) return [];
        var all = c.Auto.CreateTrueCondition();
        return DialogContent.DeepButtons(root, el =>
        {
            var found = el.FindAllBuildCache(TreeScope.TreeScope_Children, all, c.NamesLive);
            int n = Math.Min(found?.Length ?? 0, DialogContent.DeepMaxNodes);
            var list = new List<(IUIAutomationElement, DialogChild)>(n);
            for (int i = 0; i < n; i++)
            {
                var child = found!.GetElement(i);
                list.Add((child, new DialogChild(child.GetCachedPropertyValue(UiaIds.ControlType) is int ct ? ct : 0, child.GetCachedPropertyValue(UiaIds.Name) as string)));
            }
            return list;
        });
    }

    /// <summary>
    /// A dialog's buttons and texts: its direct children (one children-only FindAll with a names cache), stepping into a
    /// lone container pane at most <see cref="DialogContent.MaxDescent"/> times (Office's NUIDialog). Never a subtree
    /// search. Also returns the first named container (the title of Office dialogs whose window has no text).
    /// </summary>
    public static (List<DialogChild> children, string? containerName) DialogChildren(UiaWorker.Ctx c, nint hwnd)
    {
        var el = c.Auto.ElementFromHandle(hwnd);
        string? container = null;
        var all = c.Auto.CreateTrueCondition();
        for (int depth = 0; el != null && depth <= DialogContent.MaxDescent; depth++)
        {
            var found = el.FindAllBuildCache(TreeScope.TreeScope_Children, all, c.NamesLive);
            int n = Math.Min(found?.Length ?? 0, DesktopEvents.MaxDialogItems);
            var elements = new List<IUIAutomationElement>(n);
            var children = new List<DialogChild>(n);
            for (int i = 0; i < n; i++)
            {
                var child = found!.GetElement(i);
                elements.Add(child);
                children.Add(new DialogChild(child.GetCachedPropertyValue(UiaIds.ControlType) is int ct ? ct : 0, child.GetCachedPropertyValue(UiaIds.Name) as string));
            }
            int next = DialogContent.LoneContainer(children);
            if (next < 0) return (children, container);
            if (string.IsNullOrWhiteSpace(container)) container = children[next].Name;
            el = elements[next];
        }
        return ([], container);
    }
}
