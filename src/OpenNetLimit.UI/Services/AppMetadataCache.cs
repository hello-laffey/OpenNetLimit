namespace OpenNetLimit.UI.Services;

/// <summary>One serial reader per kind of metadata. Only misses schedule work, never on the UI thread.</summary>
internal sealed class AppMetadataCache<T>(int capacity, Func<string, T?> read, Func<long>? tickMs = null) where T : class
{
    private readonly Func<long> _tickMs = tickMs ?? (() => Environment.TickCount64);
    private readonly Lock _gate = new();
    private readonly ProgramPathCache<(Task<T?> Result, long Expires)> _ready = new(capacity);
    private readonly Dictionary<string, Task<T?>> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<(string Path, TaskCompletionSource<T?> Source)> _queue = new();

    public Task<T?> Of(string path)
    {
        lock (_gate)
        {
            if (_ready.TryGet(path, out var cached))
            {
                if (_tickMs() < cached.Expires)
                    return cached.Result;
                _ready.Remove(path);
            }
            if (_pending.TryGetValue(path, out var pending))
                return pending;

            // A blocked share must not retain an unlimited backlog of rows. Use the normal row
            // fallback when saturated, without caching the failure or blocking the dispatcher.
            if (_queue.Count == _ready.Capacity)
                return Task.FromResult<T?>(null);

            var source = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending.Add(path, source.Task);
            _queue.Enqueue((path, source));
            if (_queue.Count == 1)
                ThreadPool.UnsafeQueueUserWorkItem(static cache => cache.Drain(), this, preferLocal: false);
            return source.Task;
        }
    }

    private void Drain()
    {
        (string Path, TaskCompletionSource<T?> Source) item;
        lock (_gate)
            item = _queue.Peek();

        while (true)
        {
            var result = read(item.Path);
            // Retry inaccessible files sooner. Even a frequently used path may be replaced by an update.
            long expires = _tickMs() + (result is null ? 30_000 : 15 * 60_000);
            var source = item.Source;
            bool more;
            lock (_gate)
            {
                _pending.Remove(item.Path);
                _ready.Add(item.Path, (source.Task, expires));
                _queue.Dequeue();
                more = _queue.TryPeek(out item);
            }
            source.SetResult(result);
            if (!more)
                return;
        }
    }
}

/// <summary>Case-insensitive LRU shared by the live and history readers. Callers serialize access.</summary>
internal sealed class ProgramPathCache<T>(int capacity) where T : struct
{
    private readonly Dictionary<string, LinkedListNode<(string Path, T Value)>> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Path, T Value)> _recent = new();

    public int Capacity { get; } = capacity;

    public bool TryGet(string path, out T value)
    {
        if (!_entries.TryGetValue(path, out var node))
        {
            value = default;
            return false;
        }
        if (node != _recent.Last)
        {
            _recent.Remove(node);
            _recent.AddLast(node);
        }
        value = node.Value.Value;
        return true;
    }

    public void Add(string path, T value)
    {
        if (_entries.Count == Capacity)
        {
            var oldest = _recent.First!;
            _entries.Remove(oldest.Value.Path);
            _recent.RemoveFirst();
            oldest.Value = (path, value);
            _recent.AddLast(oldest);
            _entries.Add(path, oldest);
        }
        else
        {
            _entries.Add(path, _recent.AddLast((path, value)));
        }
    }

    public void Remove(string path)
    {
        if (_entries.Remove(path, out var node))
            _recent.Remove(node);
    }
}
