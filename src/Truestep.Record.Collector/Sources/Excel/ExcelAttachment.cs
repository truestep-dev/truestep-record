using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text.Json.Nodes;
using Truestep.Record.Collector.Pipeline;
using Truestep.Record.Com;
using ComApi = Truestep.Record.Com.Com;

namespace Truestep.Record.Collector.Sources.Excel;

/// <summary>
/// One Excel instance (one XLMAIN window / EXCEL.EXE process) = one STA thread with its own message loop, so one busy
/// Excel cannot stall another one or the rest of the collector.
/// The thread: obtains Excel.Application, Advise()s the AppEvents sink, pumps messages, and processes queued events
/// right after each Invoke returns. It exits when Excel exits / hides its main window, or on Ctrl+C.
/// </summary>
internal sealed class ExcelAttachment
{
    public readonly IntPtr XlMainHwnd;
    public readonly uint Pid;
    private readonly ExcelSourceOptions _opt;
    private readonly Action<RawEvent> _emit;
    private readonly SourceHealth _health;
    private readonly ManualResetEvent _stop;
    private Thread? _thread;
    private uint _tid;
    public volatile bool Finished;
    public string? AttachError;
    /// <summary>Set when retrying cannot help (DISPID contract mismatch): the collector stops retrying this window.</summary>
    public volatile bool Fatal;
    public long Processed, ProcessErrors, ComTotalMs;

    private readonly Func<int> _attachedCount;
    private long _pausedSkipped;

    public ExcelAttachment(IntPtr xlMain, ExcelSourceOptions opt, Action<RawEvent> emit, SourceHealth health, ManualResetEvent stop, Func<int> attachedCount)
    {
        _attachedCount = attachedCount;
        XlMainHwnd = xlMain; _opt = opt; _emit = emit; _health = health; _stop = stop;
        Pid = Win32.ProcessIdOf(xlMain);
    }

    public void Start()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = $"excel-sta-{Pid}" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void Join(TimeSpan t) => _thread?.Join(t);

    private void Run()
    {
        _tid = Win32.GetCurrentThreadId();
        using var messageFilter = Ole.OpenRetryMessageFilter();
        using var hProcess = Win32.OpenProcessForWait(Pid);
        IComOwner<object>? app = null;        // owned by this thread for the whole attachment
        NativeComPtr? sinkPtr = null;         // our ComWrappers CCW (one native ref)
        EventConnection? connection = null;   // Advise cookie + IConnectionPoint
        ExcelEventSink? sink = null;
        int dropped = 0;
        var sw = Stopwatch.StartNew();
        try
        {
            string via;
            (app, via) = AcquireApplication();
            if (app == null) { AttachError = via; return; }
            var attachMs = sw.ElapsedMilliseconds;

            var wanted = new HashSet<int>
            {
                AppEventIds.SheetChange, AppEventIds.SheetActivate, AppEventIds.WorkbookOpen, AppEventIds.NewWorkbook,
                AppEventIds.WorkbookBeforeSave, AppEventIds.WorkbookAfterSave, AppEventIds.WorkbookBeforeClose,
                AppEventIds.WorkbookActivate,
            };
            // always: the selection is kept (book, sheet, address only) so copies and pastes in Excel know their range
            // (docs/lineage.md); written as events only with --selection
            wanted.Add(AppEventIds.SheetSelectionChange);
            if (_opt.AllEvents) foreach (var k in AppEventIds.Names.Keys) wanted.Add(k);

            // Fail fast: verify our DISPIDs against Excel's own type library BEFORE subscribing.
            var dispidCheck = CheckTypeLib(app.Borrow(), wanted, out var problems);
            if (problems.Count > 0)
            {
                Fatal = true;
                AttachError = "DISPID contract mismatch with Excel's typelib (not subscribing): " + string.Join("; ", problems);
                _health.RecordError(AttachError);
                return;
            }

            sink = new ExcelEventSink(wanted, _tid) { OnSinkError = msg => _health.RecordError("sink: " + msg) };
            sinkPtr = ComApi.CreateNativePtr(new SinkComWrappers().GetOrCreateComInterfaceForObject(sink, CreateComInterfaceFlags.None), "sink-ccw");
            try { connection = EventConnection.Open(app.Borrow(), Iids.DIID_ExcelAppEvents, sinkPtr); }
            catch (COMException ce) { AttachError = $"Advise(AppEvents) hr=0x{ce.HResult:X8} {ce.Message}"; return; }

            _opt.Log($"attached to Excel pid={Pid} via {via} in {attachMs} ms; DISPID check: {Describe(dispidCheck)}");
            _health.State = HealthState.Healthy;
            _health.Detail = $"attached to {AttachedCount()} Excel instance(s)";

            Loop(hProcess, sink);
        }
        catch (Exception ex)
        {
            AttachError ??= $"{ex.GetType().Name}: {ex.Message}";
        }
        finally
        {
            // Order: stop the event flow, release what the queue still owns, then our own references (reverse of acquisition).
            connection?.Dispose();                     // Unadvise (may pump: late events can still be queued here)
            if (sink != null) dropped = sink.DrainAndDispose();
            sinkPtr?.Dispose();
            app?.Dispose();
            int liveOnThread = ComLeakTracker.Snapshot().Count(e => e.ThreadId == Environment.CurrentManagedThreadId);
            // Belt and braces: let finalizable RCWs we never saw (none expected) go before EXCEL.EXE is asked to exit.
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
            if (sink != null)
                _opt.Log($"detached from Excel pid={Pid}: invocations={sink.Invocations} (ignored={sink.Ignored}: not subscribed) " +
                    $"processed={Processed} errors={ProcessErrors} pausedSkipped={Interlocked.Read(ref _pausedSkipped)} byEvent={{{DescribeCounts(sink.CountsByDispId)}}} " +
                    $"droppedQueued={dropped} comLiveOnThread={liveOnThread} comReleaseErrors={ComLeakTracker.ReleaseErrors}" +
                    (AttachError != null ? $" error={AttachError}" : ""));
            Finished = true;
        }
    }

    /// <summary>Selection changes are coalesced: the latest one is read at most this often (lineage only needs the
    /// selection at the moment of a copy or paste).</summary>
    private static readonly TimeSpan SelectionInterval = TimeSpan.FromMilliseconds(250);
    private QueuedEvent? _pendingSelection;
    private long _lastSelection;

    /// <summary>Message loop that also wakes on Excel process exit and on Ctrl+C.</summary>
    private void Loop(Microsoft.Win32.SafeHandles.SafeFileHandle? hProcess, ExcelEventSink sink)
    {
        var handles = hProcess != null
            ? new[] { _stop.SafeWaitHandle.DangerousGetHandle(), hProcess.DangerousGetHandle() }
            : new[] { _stop.SafeWaitHandle.DangerousGetHandle() };
        long hiddenSince = 0;
        try
        {
            while (true)
            {
                uint r = Win32.WaitForMessageOr(handles, _pendingSelection != null ? (uint)SelectionInterval.TotalMilliseconds : 1000);
                if (r == Win32.WAIT_OBJECT_0) return;                     // Ctrl+C
                if (handles.Length > 1 && r == Win32.WAIT_OBJECT_0 + 1) return; // Excel process exited
                if (!Win32.PumpPending()) return;   // Excel's event calls arrive here and land in sink.OnInvoke
                while (true)
                {
                    var next = sink.Dequeue();  // the event owns its COM args; released right after processing
                    if (next == null) break;
                    if (next.DispId == AppEventIds.SheetSelectionChange && !_opt.Selection)
                    {
                        // the selection is only kept for lineage: the latest one, at most every SelectionInterval
                        _pendingSelection?.Dispose();
                        _pendingSelection = next;
                        continue;
                    }
                    using var ev = next;
                    Process(ev);
                }
                if (_pendingSelection != null && Stopwatch.GetElapsedTime(_lastSelection) >= SelectionInterval)
                {
                    using var sel = _pendingSelection;
                    _pendingSelection = null;
                    _lastSelection = Stopwatch.GetTimestamp();
                    Process(sel);
                }

                // The user closed Excel but our references keep it alive (hidden). Detach so it can exit.
                if (!Win32.IsWindow(XlMainHwnd) || !Win32.IsWindowVisible(XlMainHwnd))
                {
                    if (hiddenSince == 0) hiddenSince = Stopwatch.GetTimestamp();
                    else if (Stopwatch.GetElapsedTime(hiddenSince).TotalSeconds > 2) return;
                }
                else hiddenSince = 0;
            }
        }
        finally
        {
            _pendingSelection?.Dispose();
            _pendingSelection = null;
        }
    }

    // ------------------------------------------------------------------ event processing (STA, after Invoke returned)

    /// <summary>Handles one event. Only BORROWS the event's COM arguments (the QueuedEvent owns and releases them).</summary>
    private void Process(QueuedEvent ev)
    {
        if (_opt.IsPaused()) { Interlocked.Increment(ref _pausedSkipped); return; } // paused: no calls into Excel, nothing read
        if (ev.DispId == AppEventIds.SheetSelectionChange && !_opt.Selection)
        {
            KeepSelection(ev);
            return;
        }
        var sw = Stopwatch.StartNew();
        string name = AppEventIds.Names.GetValueOrDefault(ev.DispId, $"0x{ev.DispId:X}");
        var info = new ExcelInfo();
        string subjectKind = "Workbook";
        string? partial = null;
        try
        {
            switch (ev.DispId)
            {
                case AppEventIds.SheetChange:
                case AppEventIds.SheetSelectionChange:
                case AppEventIds.SheetBeforeDoubleClick:
                case AppEventIds.SheetBeforeRightClick:
                case AppEventIds.SheetFollowHyperlink:
                {
                    SheetAndBook(ev.Obj(0), info);
                    var target = ev.Obj(1);
                    if (!target.IsNull && ev.DispId != AppEventIds.SheetFollowHyperlink) RangeInfo(target, info, ev.DispId == AppEventIds.SheetChange);
                    subjectKind = "Range";
                    break;
                }
                case AppEventIds.SheetActivate:
                case AppEventIds.SheetDeactivate:
                case AppEventIds.SheetCalculate:
                    SheetAndBook(ev.Obj(0), info);
                    subjectKind = "Sheet";
                    break;
                case AppEventIds.WorkbookBeforeSave:
                    // set the by-value args first: during the Save As dialog Excel rejects calls (RPC_E_CALL_REJECTED)
                    info.SaveAsUI = ev.Scalar(1) as bool?;
                    BookInfo(ev.Obj(0), info);
                    break;
                case AppEventIds.WorkbookAfterSave:
                    info.Success = ev.Scalar(1) as bool?;
                    BookInfo(ev.Obj(0), info);
                    break;
                case AppEventIds.WorkbookNewSheet:
                    BookInfo(ev.Obj(0), info);
                    TryGet(ev.Obj(1), static sh => Dispatch.GetValue(sh, "Sheet", "Name"), out var newSheet);
                    info.Sheet = newSheet as string;
                    break;
                case AppEventIds.AfterCalculate:
                    subjectKind = "Process";
                    break;
                default:
                    // WorkbookOpen / NewWorkbook / WorkbookBeforeClose / WorkbookActivate / Window* / Print ...
                    BookInfo(ev.Obj(0), info);
                    break;
            }
            Processed++;
        }
        catch (COMException ce)
        {
            ProcessErrors++;
            partial = $"com_0x{ce.HResult:X8}";
            _opt.Log($"excel pid={Pid}: {name} could not be read: 0x{ce.HResult:X8} {ce.Message} (args {ev.ArgVts})");
            if (ExcelBusy.IsBusy(ce.HResult))
            {
                // Excel refuses calls while a modal dialog is open (BeforeSave / BeforeClose): normal, not a fault
                long busy = _health.RecordBusy();
                _health.Detail = $"attached to {AttachedCount()} Excel instance(s); busy={busy} (calls refused while Excel showed a dialog)";
            }
            else _health.RecordError($"{name}: 0x{ce.HResult:X8}");
        }
        catch (Exception ex)
        {
            ProcessErrors++;
            partial = ex.GetType().Name;
            _opt.Log($"excel pid={Pid}: {name} could not be read: {ex.GetType().Name}: {ex.Message} (args {ev.ArgVts})");
            _health.RecordError($"{name}: {ex.GetType().Name}");
        }
        ComTotalMs += sw.ElapsedMilliseconds;
        // Excel rejects calls while it is busy (RPC_E_CALL_REJECTED, e.g. "Save your changes?" during BeforeClose): keep
        // the event and name the workbook from the last one seen in this instance
        if (ev.DispId == AppEventIds.SheetSelectionChange && partial == null)
            Lineage.ExcelSelections.Set((int)Pid, new Lineage.ExcelRange(info.Book, info.Sheet, info.Address), ev.T);
        _books.Remember(info.Book, info.Path);
        if (partial != null && subjectKind is "Workbook" or "Sheet" or "Range") (info.Book, info.Path) = _books.Fill(info.Book, info.Path);

        var subject = subjectKind switch
        {
            "Range" => new RawSubject("Range") { Name = info.Address },
            "Sheet" => new RawSubject("Sheet") { Name = info.Sheet },
            "Process" => new RawSubject("Process") { Name = "EXCEL.EXE" },
            _ => new RawSubject("Workbook") { Name = info.Book, Path = info.Path },
        };
        _emit(new RawEvent(SourceNames.Com, ev.T, ToVerb(name), subject)
        {
            App = new RawApp((int)Pid, "EXCEL.EXE", Win32.Text(XlMainHwnd), "Office"),
            After = info.Value,
            PartialReason = partial,
            Payload = info.ToPayload(),
        });
    }

    private readonly LastWorkbook _books = new();

    internal static string DescribeCounts(IReadOnlyDictionary<int, long> counts) =>
        string.Join(' ', counts.OrderBy(kv => kv.Key).Select(kv => $"{AppEventIds.Names.GetValueOrDefault(kv.Key, $"0x{kv.Key:X}")}={kv.Value}"));

    /// <summary>The DISPID check result as text ("verified=True typelibFunctions=…  mismatches=[]").</summary>
    internal static string Describe(object? o) => o switch
    {
        null => "null",
        string s => s,
        IDictionary<string, object?> d => string.Join(' ', d.Select(kv => $"{kv.Key}={Describe(kv.Value)}")),
        System.Collections.IEnumerable e => "[" + string.Join(", ", e.Cast<object?>().Select(Describe)) + "]",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => o.ToString() ?? "",
    };

    /// <summary>What one Excel event says, in the schema's Excel payload terms.</summary>
    private sealed class ExcelInfo
    {
        public string? Book, Sheet, Address, Path;
        public long? Cells;
        public int? Areas;
        public bool? HasFormula, SaveAsUI, Success;
        public RawValue? Value;

        public JsonObject ToPayload()
        {
            var o = new JsonObject { ["kind"] = "Excel" };
            void Add(string k, JsonNode? v) { if (v != null) o[k] = v; }
            Add("book", Book); Add("sheet", Sheet); Add("address", Address); Add("cells", Cells); Add("areas", Areas);
            Add("hasFormula", HasFormula); Add("saveAsUI", SaveAsUI); Add("success", Success);
            return o;
        }
    }

    private static string ToVerb(string eventName)
    {
        // SheetChange -> sheet_change
        var sb = new System.Text.StringBuilder();
        foreach (var c in eventName)
        {
            if (char.IsUpper(c) && sb.Length > 0) sb.Append('_');
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>SheetSelectionChange without --selection: only the book, sheet and address of the new selection are
    /// kept in memory (<see cref="Lineage.ExcelSelections"/>); nothing is written, no value is read.</summary>
    private void KeepSelection(QueuedEvent ev)
    {
        try
        {
            var info = new ExcelInfo();
            SheetAndBook(ev.Obj(0), info);
            var target = ev.Obj(1);
            if (!target.IsNull) info.Address = Dispatch.GetValue(target, "Range", "Address") as string;
            Lineage.ExcelSelections.Set((int)Pid, new Lineage.ExcelRange(info.Book, info.Sheet, info.Address), ev.T);
        }
        catch (COMException) { Lineage.ExcelSelections.Forget((int)Pid); } // busy: better no range than a stale one
    }

    private static void SheetAndBook(ComBorrowed<object> sh, ExcelInfo info)
    {
        if (sh.IsNull) return;
        info.Sheet = Dispatch.GetValue(sh, "Sheet", "Name") as string;
        using var scope = new ComScope("SheetAndBook");
        info.Book = Dispatch.GetValue(scope.Get(sh, "Sheet", "Parent"), "Workbook", "Name") as string;
    }

    private void BookInfo(ComBorrowed<object> wb, ExcelInfo info)
    {
        if (wb.IsNull) return;
        info.Book = Dispatch.GetValue(wb, "Workbook", "Name") as string;
        if (_opt.RecordPaths && TryGet(wb, static w => Dispatch.GetValue(w, "Workbook", "FullName"), out var full)) info.Path = full as string;
    }

    private void RangeInfo(ComBorrowed<object> target, ExcelInfo info, bool isChange)
    {
        info.Address = Dispatch.GetValue(target, "Range", "Address") as string; // e.g. $A$1:$B$3 (no sheet)
        long cells;
        using (var scope = new ComScope("RangeInfo"))
        {
            cells = Convert.ToInt64(Dispatch.GetValue(scope.Get(target, "Range", "Cells"), "Range", "CountLarge"), CultureInfo.InvariantCulture);
            info.Areas = Convert.ToInt32(Dispatch.GetValue(scope.Get(target, "Range", "Areas"), "Areas", "Count"), CultureInfo.InvariantCulture);
        }
        info.Cells = cells;
        if (!isChange) return;
        if (TryGet(target, static t => Dispatch.GetValue(t, "Range", "HasFormula"), out var hf)) info.HasFormula = hf as bool?;
        // Values are NOT read by default. When enabled, a single cell's value is handed to the privacy filter, which masks
        // it (type + length + keyed hash) unless the user allowlisted Excel for values.
        info.Value = !(_opt.ReadValues || _opt.TemporaryValues()) || cells != 1 ? RawValue.NotReadValue : ToRawValue(Dispatch.GetValue(target, "Range", "Value2"));
    }

    internal static RawValue ToRawValue(object? v) => v switch
    {
        null => RawValue.EmptyValue,
        string s when s.Length == 0 => RawValue.EmptyValue,
        string s => new RawValue.Plain(s),
        double d => new RawValue.Plain(d.ToString("R", CultureInfo.InvariantCulture), "number"),
        bool b => new RawValue.Plain(b ? "TRUE" : "FALSE", "bool"),
        int e => new RawValue.Plain(e.ToString(CultureInfo.InvariantCulture), "error"), // VT_ERROR (#N/A, #DIV/0! ...)
        DateTime dt => new RawValue.Plain(dt.ToString("O", CultureInfo.InvariantCulture), "date"),
        _ => new RawValue.Plain(Convert.ToString(v, CultureInfo.InvariantCulture) ?? "", v.GetType().Name),
    };

    /// <summary>A getter over a borrowed object. A plain lambda could not CAPTURE a ComBorrowed (ref struct, CS8175),
    /// so the borrow is passed in as an argument and the lambda is static.</summary>
    private delegate object? BorrowedGetter(ComBorrowed<object> obj);

    private static bool TryGet(ComBorrowed<object> obj, BorrowedGetter f, out object? value)
    {
        try { value = f(obj); return true; }
        catch (COMException) { value = null; return false; }
        catch (InvalidCastException) { value = null; return false; }
    }

    // ------------------------------------------------------------------ acquiring Excel.Application

    /// <summary>
    /// 2) ROT: workbook file monikers / "!{CLSID}" -> .Application, matched by Application.Hwnd
    /// 3) GetActiveObject(CLSID Excel.Application) (= old Marshal.GetActiveObject; first registered instance only)
    /// 1) OBJID_NATIVEOM on the EXCEL7 child window -> Window object -> .Application (works per instance; needs a workbook window).
    ///    For an Excel the user started normally this is the path that works: such an instance registers in the ROT late.
    /// Every candidate lives in a ComScope; the winner is Detach()ed (ownership moves to the caller), the rest are released.
    /// </summary>
    private int AttachedCount() => _attachedCount();

    private (IComOwner<object>? app, string via) AcquireApplication()
    {
        var errors = new List<string>();
        IComOwner<object>? found = null;
        string foundVia = "";
        long hwnd = XlMainHwnd.ToInt64();

        // 2) ROT monikers
        try
        {
            Rot.ForEachObject(Rot.LooksLikeExcelItem, (display, obj) =>
            {
                try
                {
                    using var scope = new ComScope("acquire:rot");
                    var app = scope.Get(obj, "Workbook", "Application");
                    if (app.IsNull || Convert.ToInt64(Dispatch.GetValue(app, "Application", "Hwnd")) != hwnd) return false;
                    if (!ComApi.Supports(app, Iids.IID_IConnectionPointContainer)) { errors.Add($"rot {display}: no IConnectionPointContainer"); return false; }
                    found = scope.Detach(app);
                    foundVia = "rot:" + (display.StartsWith('!') ? "clsid" : "file-moniker");
                    return true;
                }
                catch (Exception ex) { errors.Add($"rot {display}: {ex.Message}"); return false; }
            });
            if (found != null) return (found, foundVia);
        }
        catch (Exception ex) { errors.Add($"rot: {ex.Message}"); }

        // 3) GetActiveObject
        try
        {
            using var scope = new ComScope("acquire:getactiveobject");
            var unk = scope.Own(Ole.OpenActiveObject(Iids.CLSID_ExcelApplication, out int hr));
            if (!unk.IsNull)
            {
                if (Convert.ToInt64(Dispatch.GetValue(unk, "Application", "Hwnd")) == hwnd)
                {
                    if (ComApi.Supports(unk, Iids.IID_IConnectionPointContainer)) return (scope.Detach(unk), "getactiveobject");
                    errors.Add("getactiveobject: no IConnectionPointContainer");
                }
                else errors.Add("getactiveobject: returned a different instance");
            }
            else errors.Add($"getactiveobject hr=0x{hr:X8} (MK_E_UNAVAILABLE=0x800401E3)");
        }
        catch (Exception ex) { errors.Add($"getactiveobject: {ex.Message}"); }

        // 1) NATIVEOM
        var desk = Win32.FindWindowEx(XlMainHwnd, IntPtr.Zero, "XLDESK", null);
        var excel7 = desk != IntPtr.Zero ? Win32.FindWindowEx(desk, IntPtr.Zero, "EXCEL7", null) : IntPtr.Zero;
        if (excel7 != IntPtr.Zero)
        {
            try
            {
                using var scope = new ComScope("acquire:nativeom");
                var window = scope.Own(Ole.OpenAccessibleObjectFromWindow(excel7, OBJID_NATIVEOM, Iids.IID_IDispatch, out int hr));
                if (!window.IsNull)
                {
                    var app = scope.Get(window, "Window", "Application");
                    if (!app.IsNull && ComApi.Supports(app, Iids.IID_IConnectionPointContainer)) return (scope.Detach(app), "nativeom");
                    if (!app.IsNull) errors.Add("nativeom: Application proxy has no IConnectionPointContainer (E_NOINTERFACE)");
                }
                else errors.Add($"nativeom hr=0x{hr:X8}");
            }
            catch (Exception ex) { errors.Add($"nativeom: {ex.Message}"); }
        }
        else errors.Add("nativeom: no EXCEL7 window (no workbook open?)");

        return (null, string.Join("; ", errors));
    }

    private const uint OBJID_NATIVEOM = 0xFFFFFFF0;

    /// <summary>
    /// Reads the AppEvents dispinterface from Excel's own type library and verifies every subscribed DISPID.
    /// <paramref name="problems"/> non-empty = do not Advise. If the typelib cannot be read at all, the check is reported
    /// as unverified (not a mismatch) and we proceed.
    /// </summary>
    private static object CheckTypeLib(ComBorrowed<object> app, IEnumerable<int> subscribed, out List<string> problems)
    {
        problems = new List<string>();
        Dictionary<int, string>? map;
        try { map = ExcelTypeLib.ReadAppEvents(app); }
        catch (Exception ex) { return new Dictionary<string, object?> { ["verified"] = false, ["error"] = ex.Message }; }
        if (map == null) return new Dictionary<string, object?> { ["verified"] = false, ["error"] = "no typeinfo" };

        // Test hook (manual demo of the fail-fast path): TRUESTEP_RECORD_TEST_CORRUPT_DISPID=SheetChange pretends Excel moved that DISPID.
        var corrupt = Environment.GetEnvironmentVariable("TRUESTEP_RECORD_TEST_CORRUPT_DISPID");
        if (!string.IsNullOrEmpty(corrupt))
            foreach (var k in map.Where(kv => kv.Value == corrupt).Select(kv => kv.Key).ToList()) { map.Remove(k); map[k + 0x1000] = corrupt; }

        problems = AppEventIds.VerifySubscribed(map, subscribed);
        var all = AppEventIds.VerifySubscribed(map, AppEventIds.Names.Keys);
        return new Dictionary<string, object?>
        {
            ["verified"] = true, ["typelibFunctions"] = map.Count, ["checked"] = AppEventIds.Names.Count,
            ["mismatches"] = all, ["subscribedMismatches"] = problems,
        };
    }
}

internal static class ExcelTypeLib
{
    /// <summary>DISPID → name of Excel.AppEvents from the type library behind Application's IDispatch (null if none).</summary>
    public static Dictionary<int, string>? ReadAppEvents(ComBorrowed<object> app)
    {
        using var scope = new ComScope("typelib");
        var ti = scope.Own(Dispatch.OpenTypeInfo(app));
        if (ti.IsNull) return null;
        ti.Value.GetContainingTypeLib(out var tlRaw, out _);
        var tl = scope.TakeOwnership(tlRaw, "GetContainingTypeLib");
        var diid = Iids.DIID_ExcelAppEvents;
        tl.Value.GetTypeInfoOfGuid(ref diid, out var evRaw);
        var evTi = scope.TakeOwnership(evRaw, "GetTypeInfoOfGuid(AppEvents)");
        return Functions(evTi.Value);
    }

    public static Dictionary<int, string> Functions(ITypeInfo ti)
    {
        var map = new Dictionary<int, string>();
        ti.GetTypeAttr(out var pAttr);
        try
        {
            var attr = Marshal.PtrToStructure<TYPEATTR>(pAttr);
            for (int i = 0; i < attr.cFuncs; i++)
            {
                ti.GetFuncDesc(i, out var pFd);
                try
                {
                    var fd = Marshal.PtrToStructure<FUNCDESC>(pFd);
                    ti.GetDocumentation(fd.memid, out var name, out _, out _, out _);
                    map[fd.memid] = name;
                }
                finally { ti.ReleaseFuncDesc(pFd); }
            }
        }
        finally { ti.ReleaseTypeAttr(pAttr); }
        return map;
    }
}

/// <summary>Running Object Table helpers. Every RCW is owned (unique ROT RCW, enumerator, monikers, bind context, objects).</summary>
internal static class Rot
{
    public delegate bool ObjectVisitor(string display, ComBorrowed<object> obj);

    public static bool LooksLikeExcelItem(string display)
    {
        var d = display.ToLowerInvariant();
        return d.StartsWith("!{00024500-0000-0000-c000-000000000046}")
            || d.EndsWith(".xlsx") || d.EndsWith(".xlsm") || d.EndsWith(".xls") || d.EndsWith(".xlsb") || d.EndsWith(".csv")
            || d.EndsWith(".xltx") || d.EndsWith(".xltm");
    }

    public static List<string> DisplayNames()
    {
        var list = new List<string>();
        Walk(_ => true, null, list);
        return list;
    }

    /// <summary>Calls <paramref name="visit"/> with a BORROWED object for each matching entry; return true to stop.
    /// The object is released after the callback, so the visitor must Detach/AddRefToOwner anything it keeps.</summary>
    public static void ForEachObject(Func<string, bool> filter, ObjectVisitor visit) => Walk(filter, visit, null);

    private static void Walk(Func<string, bool> filter, ObjectVisitor? visit, List<string>? names)
    {
        using var rotOwner = Ole.OpenRunningObjectTable(); // independent RCW (a shared, cached RCW would be cleaned up when another STA thread exits)
        if (rotOwner == null) return;
        var rot = rotOwner.Value;
        using var ctx = Ole.CreateBindContext();
        rot.EnumRunning(out var enRaw);
        using var en = ComApi.CreateOwner(enRaw, "ROT.EnumRunning");
        if (en == null) return;
        var arr = new IMoniker[1];
        while (en.Value.Next(1, arr, IntPtr.Zero) == 0)
        {
            using var moniker = ComApi.CreateOwner(arr[0], "IEnumMoniker.Next");
            arr[0] = null!;
            if (moniker == null) continue;
            string name;
            try { moniker.Value.GetDisplayName(ctx.Value, null, out name); }
            catch (Exception ex) { names?.Add($"<error {ex.Message}>"); continue; }
            names?.Add(name);
            if (visit == null || !filter(name)) continue;
            if (rot.GetObject(moniker.Value, out var objRaw) < 0) continue;
            using var obj = ComApi.CreateOwner(objRaw, "ROT.GetObject");
            if (obj != null && visit(name, obj.BorrowObject())) return;
        }
    }
}

/// <summary>The last workbook (name, path) an event of one Excel instance named: fills the book of an event whose COM
/// calls failed because Excel was busy. Best effort (with several workbooks open it may name the previous one).</summary>
internal sealed class LastWorkbook
{
    public string? Book { get; private set; }
    public string? Path { get; private set; }

    public void Remember(string? book, string? path)
    {
        if (string.IsNullOrEmpty(book)) return;
        if (book != Book) Path = null;
        Book = book;
        if (path != null) Path = path;
    }

    public (string? book, string? path) Fill(string? book, string? path) =>
        string.IsNullOrEmpty(book) ? (Book, path ?? Path) : (book, path);
}

/// <summary>HRESULTs with which a busy Excel refuses a call (a modal dialog is open, a cell is being edited).</summary>
internal static class ExcelBusy
{
    public const int RPC_E_CALL_REJECTED = unchecked((int)0x80010001), RPC_E_SERVERCALL_RETRYLATER = unchecked((int)0x8001010A),
        VBA_E_IGNORE = unchecked((int)0x800AC472);

    public static bool IsBusy(int hresult) => hresult is RPC_E_CALL_REJECTED or RPC_E_SERVERCALL_RETRYLATER or VBA_E_IGNORE;
}
