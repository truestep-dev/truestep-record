using System.Collections;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Truestep.Record.Com;
using ComApi = Truestep.Record.Com.Com;

namespace Truestep.Record.Collector.Sources.Excel;

/// <summary>
/// Excel.AppEvents DISPIDs (dispinterface {00024413-0000-0000-C000-000000000046}).
/// Taken from the DispIdAttribute values in Microsoft.Office.Interop.Excel 15.0.4795.1001 (AppEvents interface);
/// at attach time they are cross-checked against Excel's own type library (see ExcelAttachment.CheckTypeLib).
/// </summary>
internal static class AppEventIds
{
    public const int WindowResize = 0x0612;          // (Wb, Wn)
    public const int WindowActivate = 0x0614;        // (Wb, Wn)
    public const int WindowDeactivate = 0x0615;      // (Wb, Wn)
    public const int SheetSelectionChange = 0x0616;  // (Sh, Target)
    public const int SheetBeforeDoubleClick = 0x0617;// (Sh, Target, ref Cancel)
    public const int SheetBeforeRightClick = 0x0618; // (Sh, Target, ref Cancel)
    public const int SheetActivate = 0x0619;         // (Sh)
    public const int SheetDeactivate = 0x061A;       // (Sh)
    public const int SheetCalculate = 0x061B;        // (Sh)
    public const int SheetChange = 0x061C;           // (Sh, Target)
    public const int NewWorkbook = 0x061D;           // (Wb)
    public const int WorkbookOpen = 0x061F;          // (Wb)
    public const int WorkbookActivate = 0x0620;      // (Wb)
    public const int WorkbookDeactivate = 0x0621;    // (Wb)
    public const int WorkbookBeforeClose = 0x0622;   // (Wb, ref Cancel)
    public const int WorkbookBeforeSave = 0x0623;    // (Wb, SaveAsUI, ref Cancel)
    public const int WorkbookBeforePrint = 0x0624;   // (Wb, ref Cancel)
    public const int WorkbookNewSheet = 0x0625;      // (Wb, Sh)
    public const int SheetFollowHyperlink = 0x073E;  // (Sh, Target)
    public const int AfterCalculate = 0x0A34;        // ()
    public const int ProtectedViewWindowOpen = 0x0B57;// (Pvw)
    public const int WorkbookAfterSave = 0x0B5F;     // (Wb, Success)   Excel 2010+
    public const int WorkbookNewChart = 0x0B60;      // (Wb, Ch)

    public static readonly Dictionary<int, string> Names = new()
    {
        [WindowResize] = "WindowResize", [WindowActivate] = "WindowActivate", [WindowDeactivate] = "WindowDeactivate",
        [SheetSelectionChange] = "SheetSelectionChange", [SheetBeforeDoubleClick] = "SheetBeforeDoubleClick",
        [SheetBeforeRightClick] = "SheetBeforeRightClick", [SheetActivate] = "SheetActivate",
        [SheetDeactivate] = "SheetDeactivate", [SheetCalculate] = "SheetCalculate", [SheetChange] = "SheetChange",
        [NewWorkbook] = "NewWorkbook", [WorkbookOpen] = "WorkbookOpen", [WorkbookActivate] = "WorkbookActivate",
        [WorkbookDeactivate] = "WorkbookDeactivate", [WorkbookBeforeClose] = "WorkbookBeforeClose",
        [WorkbookBeforeSave] = "WorkbookBeforeSave", [WorkbookBeforePrint] = "WorkbookBeforePrint",
        [WorkbookNewSheet] = "WorkbookNewSheet", [SheetFollowHyperlink] = "SheetFollowHyperlink",
        [AfterCalculate] = "AfterCalculate", [ProtectedViewWindowOpen] = "ProtectedViewWindowOpen",
        [WorkbookAfterSave] = "WorkbookAfterSave", [WorkbookNewChart] = "WorkbookNewChart",
    };

    /// <summary>
    /// Fail-fast contract check: every SUBSCRIBED event must exist in Excel's AppEvents type library under the same DISPID.
    /// Returns the problems (empty = OK). A non-empty result means we must not Advise: with a wrong DISPID we would silently
    /// mislabel events (e.g. treat SheetSelectionChange as SheetChange) or never see them.
    /// </summary>
    public static List<string> VerifySubscribed(IReadOnlyDictionary<int, string> typelib, IEnumerable<int> subscribed)
    {
        var problems = new List<string>();
        foreach (var id in subscribed.OrderBy(i => i))
        {
            if (!Names.TryGetValue(id, out var ours)) { problems.Add($"0x{id:X}: not in our DISPID table"); continue; }
            var byName = typelib.Where(kv => kv.Value == ours).Select(kv => (int?)kv.Key).FirstOrDefault();
            if (byName == null) problems.Add($"{ours}: missing in typelib");
            else if (byName != id) problems.Add($"{ours}: ours=0x{id:X} typelib=0x{byName:X}");
        }
        return problems;
    }
}

/// <summary>
/// One event invocation captured inside IDispatch::Invoke; processed later on the same STA thread.
/// It OWNS the COM arguments (one <see cref="IComOwner{T}"/> per VT_DISPATCH/VT_UNKNOWN argument, created by
/// ComApi.CreateFromIUnknown = one RCW count each). Handlers only get <see cref="ComBorrowed{T}"/> views, which cannot be released
/// or kept, so a handler can no longer kill an RCW that the next queued event shares (otherwise one handler could release an RCW that a later queued event shares).
/// </summary>
internal sealed class QueuedEvent : IDisposable
{
    public int DispId;
    public DateTimeOffset T;
    public long Ticks;
    public long HandlerTicks;       // time spent inside Invoke (must stay tiny)
    public string ArgVts = "";      // raw VARTYPEs of rgvarg[0..n-1] (diagnostics)
    private readonly object?[] _args; // IComOwner<object> (COM args) or bool/int scalars; in declaration order

    public QueuedEvent(object?[] args) { _args = args; }

    public int ArgCount => _args.Length;

    /// <summary>Borrow COM argument <paramref name="i"/> (null borrow if absent or not an object).</summary>
    public ComBorrowed<object> Obj(int i) => i < _args.Length && _args[i] is IComOwner<object> o ? o.Borrow() : default;

    /// <summary>Scalar argument <paramref name="i"/> (bool / int / diagnostic string); null for COM objects.</summary>
    public object? Scalar(int i) => i < _args.Length && _args[i] is not IComOwner<object> ? _args[i] : null;

    public void Dispose()
    {
        for (int i = 0; i < _args.Length; i++)
        {
            if (_args[i] is IDisposable d) d.Dispose();
            _args[i] = null;
        }
    }
}

/// <summary>
/// The managed event sink. Its COM identity is produced by <see cref="SinkComWrappers"/>: a hand-made IDispatch
/// vtable that answers QueryInterface for IID_IDispatch and DIID_AppEvents. This avoids depending on the
/// built-in CCW's reflection-based IDispatch (which needs type info) and on Office PIAs.
/// Invoke only converts arguments and enqueues; all calls back into Excel happen after Invoke has returned.
/// </summary>
internal sealed class ExcelEventSink
{
    private readonly Queue<QueuedEvent> _queue = new();
    private readonly HashSet<int> _wanted;
    private readonly uint _ownerThreadId;
    public long Invocations;
    public long Ignored;
    public readonly Dictionary<int, long> CountsByDispId = new();

    /// <summary>Diagnostics hook for exceptions caught at the COM boundary (never rethrown into Excel).</summary>
    public Action<string>? OnSinkError { get; init; }

    public ExcelEventSink(HashSet<int> wanted, uint ownerThreadId)
    {
        _wanted = wanted; _ownerThreadId = ownerThreadId;
    }

    /// <summary>Next queued event or null. The caller owns it (dispose after processing).</summary>
    public QueuedEvent? Dequeue() => _queue.TryDequeue(out var ev) ? ev : null;
    public int QueueLength => _queue.Count;

    /// <summary>Releases the arguments of events that will never be processed (detach). Returns how many were dropped.</summary>
    public int DrainAndDispose()
    {
        int n = 0;
        while (true)
        {
            using var ev = Dequeue();
            if (ev == null) return n;
            n++;
        }
    }

    internal unsafe void OnInvoke(int dispId, DISPPARAMS* dp)
    {
        long start = Stopwatch.GetTimestamp();
        Invocations++;
        CountsByDispId[dispId] = CountsByDispId.GetValueOrDefault(dispId) + 1;
        if (!_wanted.Contains(dispId)) { Ignored++; return; }

        int n = dp == null ? 0 : dp->cArgs;
        int named = dp == null ? 0 : dp->cNamedArgs;
        var args = new object?[n];
        var vts = new System.Text.StringBuilder();
        for (int i = 0; i < n; i++)
        {
            IntPtr v = dp->rgvarg + i * 24;
            // Positional args are stored in reverse order after the named ones. Excel (seen on 16.0) raises events
            // with ALL args named (rgdispidNamedArgs = parameter index), i.e. rgvarg in declaration order.
            // Positional params (the first n-named) sit at rgvarg[named..n-1] in reverse: rgvarg[n-1] is param 0.
            int param = i < named ? ((int*)dp->rgdispidNamedArgs)[i] : n - 1 - i;
            vts.Append(i == 0 ? "" : ",").Append(*(ushort*)v);
            if (i < named) vts.Append('@').Append(param);
            if (param >= 0 && param < n && args[param] == null) args[param] = ReadVariant(v);
        }
        QueuedEvent? ev = new QueuedEvent(args) { DispId = dispId, T = DateTimeOffset.Now, Ticks = start, ArgVts = $"named={named} " + vts };
        try
        {
            ev.HandlerTicks = Stopwatch.GetTimestamp() - start;
            _queue.Enqueue(ev);
            ev = null; // ownership moved to the queue (released by the STA loop after processing, or by DrainAndDispose)
        }
        finally { ev?.Dispose(); }
        // Wake the STA loop so the queue is processed right after Invoke returns to Excel.
        Win32.PostThreadMessage(_ownerThreadId, Win32.WM_APP);
    }

    /// <summary>Returns an <see cref="IComOwner{T}"/> for interface arguments (ownership goes to the QueuedEvent) or a scalar.</summary>
    private static unsafe object? ReadVariant(IntPtr v)
    {
        ushort vt = *(ushort*)v;
        IntPtr data = v + 8;
        const ushort VT_I4 = 3, VT_DISPATCH = 9, VT_BOOL = 11, VT_UNKNOWN = 13, VT_BYREF = 0x4000;
        switch (vt)
        {
            case VT_DISPATCH:
            case VT_UNKNOWN:
                return ComApi.CreateFromIUnknown(*(IntPtr*)data, "event-arg");
            case VT_BOOL: return *(short*)data != 0;
            case VT_BOOL | VT_BYREF: { var p = *(IntPtr*)data; return p != IntPtr.Zero && *(short*)p != 0; }
            case VT_I4: return *(int*)data;
            default: return $"vt={vt}";
        }
    }
}

/// <summary>ComWrappers producing a minimal IDispatch CCW for <see cref="ExcelEventSink"/>.</summary>
internal sealed unsafe class SinkComWrappers : ComWrappers
{
    private static readonly ComInterfaceEntry* Entries;
    private const int EntryCount = 2;

    static SinkComWrappers()
    {
        GetIUnknownImpl(out var qi, out var addRef, out var release);
        var vtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(SinkComWrappers), IntPtr.Size * 7);
        vtbl[0] = qi;
        vtbl[1] = addRef;
        vtbl[2] = release;
        vtbl[3] = (IntPtr)(delegate* unmanaged<IntPtr, uint*, int>)&GetTypeInfoCount;
        vtbl[4] = (IntPtr)(delegate* unmanaged<IntPtr, uint, int, IntPtr*, int>)&GetTypeInfo;
        vtbl[5] = (IntPtr)(delegate* unmanaged<IntPtr, Guid*, IntPtr*, uint, int, int*, int>)&GetIDsOfNames;
        vtbl[6] = (IntPtr)(delegate* unmanaged<IntPtr, int, Guid*, int, ushort, DISPPARAMS*, IntPtr, IntPtr, uint*, int>)&Invoke;

        Entries = (ComInterfaceEntry*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(SinkComWrappers), sizeof(ComInterfaceEntry) * EntryCount);
        Entries[0].IID = Iids.IID_IDispatch;
        Entries[0].Vtable = (IntPtr)vtbl;
        Entries[1].IID = Iids.DIID_ExcelAppEvents;   // Advise() QIs the sink for the source interface
        Entries[1].Vtable = (IntPtr)vtbl;
    }

    protected override ComInterfaceEntry* ComputeVtables(object obj, CreateComInterfaceFlags flags, out int count)
    {
        count = EntryCount;
        return Entries;
    }

    protected override object CreateObject(IntPtr externalComObject, CreateObjectFlags flags) => throw new NotSupportedException();
    protected override void ReleaseObjects(IEnumerable objects) => throw new NotSupportedException();

    private const int S_OK = 0, E_NOTIMPL = unchecked((int)0x80004001), DISP_E_UNKNOWNNAME = unchecked((int)0x80020006);

    [UnmanagedCallersOnly]
    private static int GetTypeInfoCount(IntPtr self, uint* pctinfo) { if (pctinfo != null) *pctinfo = 0; return S_OK; }

    [UnmanagedCallersOnly]
    private static int GetTypeInfo(IntPtr self, uint i, int lcid, IntPtr* pp) { if (pp != null) *pp = IntPtr.Zero; return E_NOTIMPL; }

    [UnmanagedCallersOnly]
    private static int GetIDsOfNames(IntPtr self, Guid* riid, IntPtr* names, uint c, int lcid, int* ids) => DISP_E_UNKNOWNNAME;

    [UnmanagedCallersOnly]
    private static int Invoke(IntPtr self, int dispId, Guid* riid, int lcid, ushort flags, DISPPARAMS* dp,
        IntPtr result, IntPtr excepInfo, uint* argErr)
    {
        ExcelEventSink? sink = null;
        try
        {
            sink = ComInterfaceDispatch.GetInstance<ExcelEventSink>((ComInterfaceDispatch*)self);
            sink.OnInvoke(dispId, dp);
        }
        catch (Exception ex)
        {
            // Never let an exception cross the COM boundary (it would crash / confuse Excel).
            try { sink?.OnSinkError?.Invoke($"{ex.GetType().Name}: {ex.Message}"); } catch { }
        }
        return S_OK;
    }
}
