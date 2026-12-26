using System.Runtime.InteropServices;

namespace Truestep.Record.Com;

/// <summary>
/// Owner of exactly one reference count on a COM object (an RCW "marshal count"), modelled on
/// <see cref="System.Buffers.IMemoryOwner{T}"/>:
/// <list type="bullet">
/// <item>There is exactly one owner. The owner must <see cref="IDisposable.Dispose"/> it (once; extra calls are no-ops).</item>
/// <item>A method that RETURNS an <c>IComOwner&lt;T&gt;</c> hands ownership to the caller.</item>
/// <item>A method that TAKES an <c>IComOwner&lt;T&gt;</c> parameter consumes it (it must dispose it or pass it on).</item>
/// <item>Everyone else gets a <see cref="ComBorrowed{T}"/> (via <see cref="Borrow"/>), which cannot be released or stored.</item>
/// </list>
/// Dispose calls <c>Marshal.ReleaseComObject</c> once — never <c>FinalReleaseComObject</c> — because RCWs are shared per
/// COM identity: FinalRelease would also kill every other owner's reference; a shared RCW released "finally" by one owner breaks every other owner.
/// </summary>
public interface IComOwner<T> : IDisposable where T : class
{
    /// <summary>The object. Valid until Dispose; do not keep it beyond the owner's lifetime.</summary>
    T Value { get; }

    /// <summary>A non-owning view for callees (cannot be released, stored in fields, or captured).</summary>
    ComBorrowed<T> Borrow();
}

/// <summary>Owned COM reference (see <see cref="IComOwner{T}"/>). Created only by <see cref="Com"/>, <see cref="Dispatch"/> and <see cref="ComScope"/>.</summary>
public sealed class ComRef<T> : IComOwner<T>, IOwnerState where T : class
{
    private T? _value;
    private int _disposed;
    private readonly long _trackId;
    private readonly bool _countsAsRcw;

    internal ComRef(T value, string origin)
    {
        _value = value ?? throw new ArgumentNullException(nameof(value));
        _countsAsRcw = Marshal.IsComObject(value);
        _trackId = ComLeakTracker.Register("ComRef<" + typeof(T).Name + ">", origin);
    }

    public T Value => _value ?? throw new ObjectDisposedException(nameof(ComRef<T>), "COM reference already released");

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public ComBorrowed<T> Borrow() => new(Value, this);

    /// <summary>Borrow as <c>object</c> (for late-bound <see cref="Dispatch"/> calls).</summary>
    public ComBorrowed<object> BorrowObject() => new(Value, this);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return; // double-dispose safe
        var v = _value;
        _value = null;
        ComLeakTracker.Unregister(_trackId);
        if (v != null) ComRelease.ReleaseOnce(v, _countsAsRcw);
    }

    public override string ToString() => $"ComRef<{typeof(T).Name}>{(IsDisposed ? " (disposed)" : "")}";
}

/// <summary>
/// A borrowed COM reference, modelled on <see cref="Span{T}"/>: a <c>readonly ref struct</c>, so the COMPILER rejects
/// storing it in a field (CS8345), capturing it in a lambda / local function (CS8175 / CS8421), boxing it, or using it
/// across <c>await</c> (CS4013). It has no release API. Use it for event arguments and for objects owned by someone
/// else (a <see cref="ComScope"/>, an event queue, the attachment). To keep the object beyond the borrow, call the single
/// escape hatch <see cref="AddRefToOwner"/>, which returns a NEW owner with its own reference count.
/// </summary>
public readonly ref struct ComBorrowed<T> where T : class
{
    private readonly T? _value;
    private readonly IOwnerState? _owner;

    internal ComBorrowed(T? value, IOwnerState? owner) { _value = value; _owner = owner; }

    public bool IsNull => _value is null;

    /// <summary>
    /// The object, for passing to a COM method call. Do not store it. Throws <see cref="ObjectDisposedException"/> if the
    /// lender already released it (e.g. a borrow returned out of a disposed ComScope) — a deterministic error instead of
    /// "COM object that has been separated from its underlying RCW" later.
    /// </summary>
    public T Value
    {
        get
        {
            if (_owner is { IsDisposed: true }) throw new ObjectDisposedException(nameof(ComBorrowed<T>), "the owner of this borrowed COM reference has already released it");
            return _value ?? throw new InvalidOperationException("borrowed COM reference is null");
        }
    }

    /// <summary>Reinterpret the borrowed reference as <c>object</c> for late-bound calls (no AddRef, no QI).</summary>
    public ComBorrowed<object> AsObject() => new(_value, _owner);

    /// <summary>
    /// The ONLY way to make a borrowed reference outlive its lender. Returns a new owner holding its own count.
    /// <paramref name="independentRcw"/> = true creates a separate, uncached RCW (Marshal.GetUniqueObjectForIUnknown)
    /// whose lifetime is not shared with anyone — use it for objects handed to another thread/apartment.
    /// </summary>
    public IComOwner<T> AddRefToOwner(bool independentRcw = false) => Com.AddRef(Value, independentRcw);
}

/// <summary>Lets a borrow check that its lender is still alive.</summary>
internal interface IOwnerState
{
    bool IsDisposed { get; }
}

/// <summary>The one place that decrements RCW counts.</summary>
internal static class ComRelease
{
    /// <summary>Test hook: observes every release (order checks in unit tests). Null in production.</summary>
    internal static Action<object>? Observer;

    internal static void ReleaseOnce(object o, bool isRcw)
    {
        Observer?.Invoke(o);
        if (!isRcw) return;
        try
        {
            Marshal.ReleaseComObject(o);
        }
        catch (InvalidComObjectException ex)
        {
            // "COM object that has been separated from its underlying RCW": someone else FinalReleased a shared RCW.
            // With these types that should be impossible; count it so tests and Windows runs can assert zero.
            ComLeakTracker.RecordReleaseError(ex);
        }
    }
}
