namespace ChunkFerry.Common.Release;

/// <summary>
/// Appends independent zstd frames into numbered bundle files (<c>0000.cfb</c>, ...), rolling over to a new
/// bundle when adding a frame would push a non-empty bundle past the target size.
/// </summary>
public sealed class BundleWriter : IDisposable
{
    private readonly string _directory;
    private readonly long _target;
    private readonly List<BundleRef> _completed = [];
    private FileStream? _current;
    private int _index = -1;
    private long _length;

    public BundleWriter(string bundlesDirectory, long targetBundleSize)
    {
        ArgumentException.ThrowIfNullOrEmpty(bundlesDirectory);
        ArgumentOutOfRangeException.ThrowIfLessThan(targetBundleSize, 1);
        _directory = bundlesDirectory;
        _target = targetBundleSize;
        Directory.CreateDirectory(_directory);
    }

    public (int Bundle, long Offset) Append(ReadOnlySpan<byte> frame)
    {
        if (frame.IsEmpty) throw new ArgumentException("Frame must not be empty.", nameof(frame));
        if (_current is null || (_length > 0 && _length + frame.Length > _target))
            StartBundle();

        var position = (_index, _length);
        _current!.Write(frame);
        _length += frame.Length;
        return position;
    }

    /// <summary>Closes the last bundle and returns every bundle written, in index order.</summary>
    public IReadOnlyList<BundleRef> Complete()
    {
        FinishBundle();
        return _completed;
    }

    public void Dispose() => _current?.Dispose();

    private void StartBundle()
    {
        FinishBundle();
        _index++;
        var name = Path.GetFileName(ReleaseLayout.BundlePath(_index));
        _current = new FileStream(Path.Combine(_directory, name), FileMode.Create, FileAccess.Write, FileShare.Read);
        _length = 0;
    }

    private void FinishBundle()
    {
        if (_current is null) return;
        _current.Dispose();
        _current = null;
        _completed.Add(new BundleRef(ReleaseLayout.BundlePath(_index), _length));
    }
}
