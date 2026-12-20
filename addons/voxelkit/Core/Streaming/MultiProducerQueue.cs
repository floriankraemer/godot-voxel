namespace VoxelKit;

/// <summary>Unbounded FIFO under a short lock whose storage is a reused ring: after warm-up an Enqueue and a TryDequeue
/// allocate nothing (a <see cref="System.Collections.Concurrent.ConcurrentQueue{T}"/> allocates a segment every 32 items).</summary>
internal sealed class MultiProducerQueue<T>
{
    private readonly object _lock = new();
    private T[] _a = new T[64];
    private int _head, _count;

    public bool IsEmpty { get { lock (_lock) return _count == 0; } }

    public void Enqueue(T item)
    {
        lock (_lock)
        {
            if (_count == _a.Length)
            {
                var b = new T[_a.Length * 2];
                for (int i = 0; i < _count; i++) b[i] = _a[(_head + i) & (_a.Length - 1)];
                _a = b;
                _head = 0;
            }
            _a[(_head + _count++) & (_a.Length - 1)] = item;
        }
    }

    public bool TryDequeue(out T item)
    {
        lock (_lock)
        {
            if (_count == 0) { item = default!; return false; }
            item = _a[_head];
            _a[_head] = default!;
            _head = (_head + 1) & (_a.Length - 1);
            _count--;
            return true;
        }
    }
}
