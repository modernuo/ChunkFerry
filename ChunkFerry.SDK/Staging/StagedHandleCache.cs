using Microsoft.Win32.SafeHandles;

namespace ChunkFerry.SDK.Staging;

/// <summary>
/// Read/write handles to <c>.part</c> files, shared by concurrent writers. Holds at most <c>capacity</c> idle
/// handles (least recently used are closed first). A leased handle is never closed: when every open handle is
/// leased, <see cref="Rent"/> opens one more and the cache is temporarily over capacity.
/// </summary>
/// <remarks>
/// Handles are opened with <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/> so verification,
/// read-only snapshots and commit moves are not blocked by a cached handle. Closing a handle does not flush it
/// to disk; durability comes from <see cref="RandomAccess.FlushToDisk"/>, which may use any handle to the file.
/// </remarks>
internal sealed class StagedHandleCache(int capacity = 256) : IDisposable
{
    private readonly int _capacity = capacity > 0 ? capacity : throw new ArgumentOutOfRangeException(nameof(capacity));
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private long _clock;
    private bool _disposed;

    /// <summary>Handles currently open, leased or idle (for tests).</summary>
    internal int OpenCount
    {
        get { lock (_gate) return _entries.Count; }
    }

    /// <summary>Leases a handle to an existing file. Dispose the lease to return it.</summary>
    public Lease Rent(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_entries.TryGetValue(path, out var entry))
            {
                EvictIdle(_capacity - 1);
                var handle = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
                entry = new Entry(path, handle);
                _entries[path] = entry;
            }
            entry.Leases++;
            entry.LastUse = ++_clock;
            return new Lease(this, entry);
        }
    }

    /// <summary>Closes the handle to <paramref name="path"/>; a leased handle is closed when its last lease returns.</summary>
    public void Close(string path)
    {
        lock (_gate)
        {
            if (!_entries.Remove(path, out var entry)) return;
            Retire(entry);
        }
    }

    /// <summary>Closes every handle (leased ones when their last lease returns).</summary>
    public void CloseAll()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Values) Retire(entry);
            _entries.Clear();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
        }
        CloseAll();
    }

    private void Return(Entry entry)
    {
        lock (_gate)
        {
            entry.Leases--;
            if (entry.Retired)
            {
                if (entry.Leases == 0) entry.Handle.Dispose();
            }
            else if (_entries.Count > _capacity)
            {
                EvictIdle(_capacity);
            }
        }
    }

    private static void Retire(Entry entry)
    {
        entry.Retired = true;
        if (entry.Leases == 0) entry.Handle.Dispose();
    }

    /// <summary>Closes idle handles, least recently used first, until at most <paramref name="target"/> remain.</summary>
    private void EvictIdle(int target)
    {
        while (_entries.Count > target)
        {
            Entry? victim = null;
            foreach (var e in _entries.Values)
            {
                if (e.Leases == 0 && (victim is null || e.LastUse < victim.LastUse)) victim = e;
            }
            if (victim is null) return; // everything is leased
            _entries.Remove(victim.Path);
            Retire(victim);
        }
    }

    internal sealed class Entry(string path, SafeFileHandle handle)
    {
        public string Path { get; } = path;
        public SafeFileHandle Handle { get; } = handle;
        public int Leases;
        public long LastUse;
        public bool Retired;
    }

    /// <summary>A leased handle. Do not use <see cref="Handle"/> after disposing the lease.</summary>
    public sealed class Lease : IDisposable
    {
        private StagedHandleCache? _owner;
        private readonly Entry _entry;

        internal Lease(StagedHandleCache owner, Entry entry)
        {
            _owner = owner;
            _entry = entry;
        }

        public SafeFileHandle Handle => _entry.Handle;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Return(_entry);
    }
}
