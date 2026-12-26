using System.Runtime.InteropServices;

namespace Truestep.Record.Com;

/// <summary>
/// Factories that turn "a COM reference just arrived" into an owner. Every place a COM interface pointer becomes an RCW
/// (out parameter, return value, VARIANT, raw IUnknown*) adds exactly one RCW count; the matching owner releases exactly one.
/// </summary>
public static class Com
{
    /// <summary>
    /// Take ownership of an RCW that the runtime has JUST marshaled for you (an <c>out</c> parameter or return value of a
    /// ComImport / ComTypes method). Do NOT call this on an object you got by casting or from someone else — that would
    /// release a count you do not own. Null in, null out.
    /// </summary>
    public static ComRef<T>? CreateOwner<T>(T? justMarshaled, string origin = "") where T : class
        => justMarshaled == null ? null : new ComRef<T>(justMarshaled, origin.Length > 0 ? origin : "CreateOwner<" + typeof(T).Name + ">");

    /// <summary>
    /// RCW for a raw IUnknown* (e.g. a VT_DISPATCH in an event's DISPPARAMS). The RCW is shared per COM identity (+1 count);
    /// the caller keeps its own native reference on <paramref name="punk"/>.
    /// </summary>
    public static ComRef<object>? CreateFromIUnknown(IntPtr punk, string origin = "FromIUnknown")
        => punk == IntPtr.Zero ? null : new ComRef<object>(Marshal.GetObjectForIUnknown(punk), origin);

    /// <summary>
    /// Independent RCW (not cached, not shared with any other caller/thread) for a raw IUnknown*. Use it for objects whose
    /// lifetime must not be tied to other users — e.g. process singletons such as the ROT used from several threads.
    /// </summary>
    public static ComRef<T>? CreateUniqueFromIUnknown<T>(IntPtr punk, string origin = "UniqueFromIUnknown") where T : class
        => punk == IntPtr.Zero ? null : new ComRef<T>((T)Marshal.GetUniqueObjectForIUnknown(punk), origin);

    /// <summary>Implementation of <see cref="ComBorrowed{T}.AddRefToOwner"/>: a new owner with its own count.</summary>
    internal static IComOwner<T> AddRef<T>(T obj, bool independentRcw) where T : class
    {
        if (!Marshal.IsComObject(obj)) return new ComRef<T>(obj, "AddRefToOwner(managed)");
        IntPtr p = Marshal.GetIUnknownForObject(obj);
        try
        {
            var rcw = independentRcw ? Marshal.GetUniqueObjectForIUnknown(p) : Marshal.GetObjectForIUnknown(p);
            return new ComRef<T>((T)rcw, independentRcw ? "AddRefToOwner(unique)" : "AddRefToOwner");
        }
        finally { Marshal.Release(p); }
    }

    /// <summary>QueryInterface probe without keeping the interface (e.g. "does this proxy expose IConnectionPointContainer?").</summary>
    public static bool Supports(ComBorrowed<object> obj, Guid iid)
    {
        IntPtr unk = IntPtr.Zero, itf = IntPtr.Zero;
        try
        {
            unk = Marshal.GetIUnknownForObject(obj.Value);
            return Marshal.QueryInterface(unk, in iid, out itf) >= 0;
        }
        catch { return false; }
        finally
        {
            if (itf != IntPtr.Zero) Marshal.Release(itf);
            if (unk != IntPtr.Zero) Marshal.Release(unk);
        }
    }

    /// <summary>Owns one native reference on a raw interface pointer we created (e.g. a ComWrappers CCW for an event sink).</summary>
    public static NativeComPtr CreateNativePtr(IntPtr p, string origin) => new(p, origin);
}

/// <summary>Owned raw interface pointer (one native AddRef). Dispose calls IUnknown::Release once.</summary>
public sealed class NativeComPtr : IDisposable
{
    private IntPtr _p;
    private readonly long _trackId;

    internal NativeComPtr(IntPtr p, string origin)
    {
        if (p == IntPtr.Zero) throw new ArgumentNullException(nameof(p));
        _p = p;
        _trackId = ComLeakTracker.Register("NativeComPtr", origin);
    }

    /// <summary>The pointer, for passing to a call (the callee AddRefs if it keeps it).</summary>
    public IntPtr Pointer => _p != IntPtr.Zero ? _p : throw new ObjectDisposedException(nameof(NativeComPtr));

    public void Dispose()
    {
        var p = Interlocked.Exchange(ref _p, IntPtr.Zero);
        if (p == IntPtr.Zero) return;
        ComLeakTracker.Unregister(_trackId);
        Marshal.Release(p);
    }
}
