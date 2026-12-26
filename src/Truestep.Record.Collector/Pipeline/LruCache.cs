namespace Truestep.Record.Collector.Pipeline;

/// <summary>A dictionary that keeps at most <see cref="Capacity"/> entries, evicting the least recently used (a get or
/// a set counts as a use). Not thread-safe: callers lock.</summary>
internal sealed class LruCache<TKey, TValue>(int capacity) where TKey : notnull
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map = [];
    private readonly LinkedList<(TKey Key, TValue Value)> _order = new(); // most recently used first

    public int Capacity { get; } = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    public int Count => _map.Count;
    /// <summary>Entries evicted so far.</summary>
    public long Evicted { get; private set; }

    public bool TryGetValue(TKey key, out TValue value)
    {
        if (_map.TryGetValue(key, out var node))
        {
            Touch(node);
            value = node.Value.Value;
            return true;
        }
        value = default!;
        return false;
    }

    public TValue? GetValueOrDefault(TKey key) => TryGetValue(key, out var v) ? v : default;

    /// <summary>Adds or replaces an entry; returns the key evicted to make room, if any.</summary>
    public bool Set(TKey key, TValue value, out TKey evicted)
    {
        evicted = default!;
        if (_map.TryGetValue(key, out var node))
        {
            node.Value = (key, value);
            Touch(node);
            return false;
        }
        _map[key] = _order.AddFirst((key, value));
        if (_map.Count <= Capacity) return false;
        var last = _order.Last!;
        _order.RemoveLast();
        _map.Remove(last.Value.Key);
        Evicted++;
        evicted = last.Value.Key;
        return true;
    }

    private void Touch(LinkedListNode<(TKey Key, TValue Value)> node)
    {
        if (node == _order.First) return;
        _order.Remove(node);
        _order.AddFirst(node);
    }
}
