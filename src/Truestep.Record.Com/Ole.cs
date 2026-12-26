using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using ComTypes = System.Runtime.InteropServices.ComTypes;
using CsMessageFilter = Windows.Win32.Media.Audio.IMessageFilter; // (sic) Windows metadata files IMessageFilter under Media.Audio

namespace Truestep.Record.Com;

/// <summary>Well-known GUIDs. Checked by the unit test against its IID manifest (and ComTypes / CsWin32 where they exist).</summary>
public static class Iids
{
    public static readonly Guid IID_IDispatch = new("00020400-0000-0000-C000-000000000046");
    /// <summary>Same IID the runtime uses for <see cref="ComTypes.IConnectionPointContainer"/>.</summary>
    public static readonly Guid IID_IConnectionPointContainer = typeof(ComTypes.IConnectionPointContainer).GUID;
    /// <summary>Excel.AppEvents dispinterface (source interface of Excel.Application). Office is not in Windows metadata:
    /// verified at runtime against Excel's own type library instead.</summary>
    public static readonly Guid DIID_ExcelAppEvents = new("00024413-0000-0000-C000-000000000046");
    /// <summary>CLSID of Excel.Application (registered in the ROT as "!{00024500-...}").</summary>
    public static readonly Guid CLSID_ExcelApplication = new("00024500-0000-0000-C000-000000000046");
}

/// <summary>OLE entry points, each returning owners. ROT / bind context use ComTypes interfaces (built into .NET).</summary>
public static class Ole
{
    public const int RPC_E_CALL_REJECTED = unchecked((int)0x80010001);
    public const int RPC_E_DISCONNECTED = unchecked((int)0x80010108);

    // Hand-written because the CsWin32 projection returns its own IRunningObjectTable / IBindCtx types, while the ROT code
    // uses ComTypes (string display names, no PWSTR freeing). These are P/Invokes, not interface declarations.
    [DllImport("ole32.dll")] private static extern int GetRunningObjectTable(int reserved, out IntPtr prot);
    [DllImport("ole32.dll")] private static extern int CreateBindCtx(int reserved, out ComTypes.IBindCtx ppbc);

    /// <summary>
    /// The ROT with an INDEPENDENT RCW. The ROT is a per-process singleton, so the cached RCW is shared by every thread;
    /// when an STA thread that used it exits, the runtime cleans it up under the feet of the other threads.
    /// </summary>
    public static IComOwner<ComTypes.IRunningObjectTable>? OpenRunningObjectTable()
    {
        if (GetRunningObjectTable(0, out var p) < 0 || p == IntPtr.Zero) return null;
        try { return Com.CreateUniqueFromIUnknown<ComTypes.IRunningObjectTable>(p, "GetRunningObjectTable(unique)"); }
        finally { Marshal.Release(p); }
    }

    public static IComOwner<ComTypes.IBindCtx> CreateBindContext()
    {
        Marshal.ThrowExceptionForHR(CreateBindCtx(0, out var ctx));
        return Com.CreateOwner(ctx, "CreateBindCtx")!;
    }

    /// <summary>oleaut32 GetActiveObject (what Marshal.GetActiveObject wrapped in .NET Framework). Declared by CsWin32.</summary>
    public static IComOwner<object>? OpenActiveObject(Guid clsid, out int hr)
    {
        unsafe
        {
            hr = PInvoke.GetActiveObject(in clsid, null, out var unk).Value;
            return hr < 0 ? null : Com.CreateOwner(unk, "GetActiveObject");
        }
    }

    /// <summary>oleacc AccessibleObjectFromWindow (e.g. OBJID_NATIVEOM on Excel's EXCEL7 window). Declared by CsWin32.</summary>
    public static IComOwner<object>? OpenAccessibleObjectFromWindow(IntPtr hwnd, uint objectId, Guid iid, out int hr)
    {
        unsafe
        {
            hr = PInvoke.AccessibleObjectFromWindow(new HWND(hwnd), objectId, &iid, out var obj).Value;
            return hr < 0 ? null : Com.CreateOwner(obj, "AccessibleObjectFromWindow");
        }
    }

    /// <summary>Registers <see cref="RetryMessageFilter"/> on the current STA thread; Dispose restores the previous filter.</summary>
    public static IDisposable OpenRetryMessageFilter() => new MessageFilterRegistration();

    private sealed class MessageFilterRegistration : IDisposable
    {
        private bool _done;
        public MessageFilterRegistration()
        {
            PInvoke.CoRegisterMessageFilter(new RetryMessageFilter(), out var previous);
            DisposePrevious(previous);
        }
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            PInvoke.CoRegisterMessageFilter(null, out var ours);
            DisposePrevious(ours);
        }
        // The returned "previous filter" is a marshaled reference we own; release it via an owner, not by hand.
        private static void DisposePrevious(CsMessageFilter? f)
        {
            if (f != null && Marshal.IsComObject(f)) Com.CreateOwner(f, "CoRegisterMessageFilter.previous")!.Dispose();
        }
    }
}

/// <summary>OLE message filter: retry calls Excel rejects while busy (RPC_E_CALL_REJECTED / SERVERCALL_RETRYLATER).</summary>
[ComVisible(true)]
public sealed class RetryMessageFilter : CsMessageFilter
{
    public static int RetryLimitMs = 3000;
    private static long _retries;
    public static long Retries => Interlocked.Read(ref _retries);

    unsafe uint CsMessageFilter.HandleInComingCall(uint dwCallType, HTASK htaskCaller, uint dwTickCount,
        Windows.Win32.System.Com.INTERFACEINFO_unmanaged* lpInterfaceInfo) => 0; // SERVERCALL_ISHANDLED

    uint CsMessageFilter.RetryRejectedCall(HTASK htaskCallee, uint dwTickCount, uint dwRejectType)
    {
        // SERVERCALL_RETRYLATER = 2 -> retry after 100 ms until the limit; SERVERCALL_REJECTED = 1 -> cancel.
        if (dwRejectType == 2 && dwTickCount < RetryLimitMs)
        {
            Interlocked.Increment(ref _retries);
            return 100;
        }
        return unchecked((uint)-1);
    }

    uint CsMessageFilter.MessagePending(HTASK htaskCallee, uint dwTickCount, uint dwPendingType) => 2; // PENDINGMSG_WAITDEFPROCESS
}

/// <summary>
/// An Advise()d connection: owns the IConnectionPoint and the cookie; Dispose = Unadvise + release.
/// Uses ComTypes.IConnectionPointContainer / IConnectionPoint (correct IIDs come from the runtime, not from us; a hand-typed IID with a wrong tail once made every Advise fail with E_NOINTERFACE).
/// </summary>
public sealed class EventConnection : IDisposable
{
    private IComOwner<ComTypes.IConnectionPoint>? _cp;
    public int Cookie { get; }

    private EventConnection(IComOwner<ComTypes.IConnectionPoint> cp, int cookie) { _cp = cp; Cookie = cookie; }

    /// <summary>FindConnectionPoint(<paramref name="sourceIid"/>) on <paramref name="source"/> and Advise the raw sink pointer.</summary>
    public static unsafe EventConnection Open(ComBorrowed<object> source, Guid sourceIid, NativeComPtr sink)
    {
        var cpc = (ComTypes.IConnectionPointContainer)source.Value; // QI with the runtime's own IID
        cpc.FindConnectionPoint(ref sourceIid, out var cpRaw);
        ComRef<ComTypes.IConnectionPoint>? cp = Com.CreateOwner(cpRaw, "FindConnectionPoint");
        try
        {
            if (cp == null) throw new COMException("FindConnectionPoint returned null");
            // ComTypes.IConnectionPoint.Advise takes `object` (the runtime would build its own CCW). Our sink is a
            // ComWrappers CCW pointer, so call the vtable slot directly: IUnknown(3) + GetConnectionInterface,
            // GetConnectionPointContainer -> Advise is slot 5.
            IntPtr pCp = Marshal.GetComInterfaceForObject(cp.Value, typeof(ComTypes.IConnectionPoint));
            int cookie;
            try
            {
                var advise = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int*, int>)(*(IntPtr**)pCp)[5];
                int hr = advise(pCp, sink.Pointer, &cookie);
                if (hr < 0) throw new COMException($"IConnectionPoint.Advise hr=0x{hr:X8}", hr);
            }
            finally { Marshal.Release(pCp); }
            var connection = new EventConnection(cp, cookie);
            cp = null; // ownership moved into the connection
            return connection;
        }
        finally { cp?.Dispose(); }
    }

    public void Dispose()
    {
        var cp = Interlocked.Exchange(ref _cp, null);
        if (cp == null) return;
        try { cp.Value.Unadvise(Cookie); } catch { /* Excel may already be gone */ }
        finally { cp.Dispose(); }
    }
}
