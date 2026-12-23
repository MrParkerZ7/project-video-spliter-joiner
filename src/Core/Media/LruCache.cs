using System.Diagnostics.CodeAnalysis;

namespace VideoSplitJoiner.Core.Media;

/// <summary>
/// A thread-safe map of at most <c>capacity</c> entries, dropping the least recently used one past that (T-200): what keeps
/// <see cref="MediaProbe"/>'s per-file results from growing for as long as the app runs. A hit counts as a use. Keys are
/// compared exactly.
/// </summary>
internal sealed class LruCache<TValue>
{
    private readonly int _capacity;
    private readonly object _gate = new();
    private readonly LinkedList<KeyValuePair<string, TValue>> _order = new(); // newest first
    private readonly Dictionary<string, LinkedListNode<KeyValuePair<string, TValue>>> _index = new(StringComparer.Ordinal);

    public LruCache(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _capacity = capacity;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _index.Count;
            }
        }
    }

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out TValue value)
    {
        lock (_gate)
        {
            if (!_index.TryGetValue(key, out var node))
            {
                value = default;
                return false;
            }

            _order.Remove(node);
            _order.AddFirst(node);
            value = node.Value.Value;
            return true;
        }
    }

    public void Set(string key, TValue value)
    {
        lock (_gate)
        {
            if (_index.Remove(key, out var old))
            {
                _order.Remove(old);
            }

            _index[key] = _order.AddFirst(new KeyValuePair<string, TValue>(key, value));
            if (_index.Count > _capacity)
            {
                _index.Remove(_order.Last!.Value.Key);
                _order.RemoveLast();
            }
        }
    }
}
