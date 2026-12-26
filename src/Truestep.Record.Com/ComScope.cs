namespace Truestep.Record.Com;

/// <summary>
/// Owns every COM reference obtained inside a block and releases them in reverse order on Dispose:
/// <code>
/// using var scope = new ComScope("SheetAndBook");
/// var parent = scope.Get(sheet, "Sheet", "Parent");       // ComBorrowed&lt;object&gt;, owned by the scope
/// var name   = Dispatch.GetValue(parent, "Workbook", "Name");
/// </code>
/// What the scope hands out is a <see cref="ComBorrowed{T}"/> (ref struct), so it cannot outlive the method by accident.
/// To return an object from the scope, <see cref="Detach{T}"/> it (ownership moves to the caller).
/// A scope is single-threaded (like the STA it runs on).
/// </summary>
public sealed class ComScope : IDisposable
{
    private readonly List<(object value, IDisposable owner)> _owned = new();
    private readonly long _trackId;
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private bool _disposed;

    public ComScope(string name = "")
    {
        _trackId = ComLeakTracker.Register("ComScope", name.Length > 0 ? name : "ComScope");
    }

    public int Count => _owned.Count;

    /// <summary>Consumes <paramref name="owner"/> (the scope now owns it) and returns a borrow. Null-safe.</summary>
    public ComBorrowed<T> Own<T>(IComOwner<T>? owner) where T : class
    {
        CheckUsable();
        if (owner == null) return default;
        _owned.Add((owner.Value, owner));
        return owner.Borrow();
    }

    /// <summary>Like <see cref="Com.CreateOwner{T}"/> but owned by the scope: for out-parameters of ComTypes calls.</summary>
    public ComBorrowed<T> TakeOwnership<T>(T? justMarshaled, string origin = "") where T : class
        => Own(Com.CreateOwner(justMarshaled, origin));

    /// <summary>Late-bound property get whose result (a COM object, or null) is owned by the scope.</summary>
    public ComBorrowed<object> Get(ComBorrowed<object> target, string kind, string name, params object?[] args)
        => Own(Dispatch.OpenObjectWithArgs(target, kind, name, args));

    /// <summary>
    /// Transfers ownership of an object obtained in this scope to the caller (it will not be released by the scope).
    /// Returns a null owner for a null borrow. Throws if the object is not owned by this scope.
    /// </summary>
    public IComOwner<T>? Detach<T>(ComBorrowed<T> borrowed) where T : class
    {
        CheckUsable();
        if (borrowed.IsNull) return null;
        var target = borrowed.Value;
        for (int i = _owned.Count - 1; i >= 0; i--)
        {
            if (!ReferenceEquals(_owned[i].value, target)) continue;
            if (_owned[i].owner is not IComOwner<T> typed)
                throw new InvalidOperationException($"object is owned as {_owned[i].owner.GetType().Name}, not IComOwner<{typeof(T).Name}>");
            _owned.RemoveAt(i);
            return typed;
        }
        throw new InvalidOperationException("Detach: object is not owned by this scope");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        List<Exception>? errors = null;
        for (int i = _owned.Count - 1; i >= 0; i--)
        {
            try { _owned[i].owner.Dispose(); }
            catch (Exception ex) { (errors ??= new()).Add(ex); }
        }
        _owned.Clear();
        ComLeakTracker.Unregister(_trackId);
        if (errors != null) throw new AggregateException("ComScope.Dispose", errors);
    }

    private void CheckUsable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (Environment.CurrentManagedThreadId != _threadId)
            throw new InvalidOperationException("ComScope used from a different thread than the one that created it");
    }
}
