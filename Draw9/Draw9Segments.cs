using System.IO.MemoryMappedFiles;

namespace Draw9;

/// <summary>A named shared memory segment, as Harvey's <c>#g/&lt;name&gt;</c>.</summary>
public interface IDraw9Segment : IDisposable
{
    string Name { get; }
    int Length { get; }
    void Write(int offset, ReadOnlySpan<byte> data);
    void Read(int offset, Span<byte> data);
}

/// <summary>Creates, attaches and removes segments by name (d9r_seg_create, _attach, _remove).</summary>
public interface IDraw9SegmentStore
{
    /// <summary>A new segment of <paramref name="size"/> zero bytes, replacing any of that name.</summary>
    IDraw9Segment Create(string name, int size);

    /// <summary>The segment of that name, or null.</summary>
    IDraw9Segment? Attach(string name);

    bool Remove(string name);
}

internal static class Draw9SegmentName
{
    public static void Check(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 31 || name is "." or ".."
            || name.Any(c => c is '/' or '\\' or '\0' || c > 0x7E || c < 0x20))
            throw new ArgumentException($"bad segment name '{name}'", nameof(name));
    }

    public static void Range(int offset, int count, int length)
    {
        if (offset < 0 || count < 0 || (long)offset + count > length)
            throw new ArgumentOutOfRangeException(nameof(offset), $"{count} bytes at {offset} outside a segment of {length}");
    }
}

/// <summary>Segments in this process, as Harvey's host stubs keep them.</summary>
public sealed class Draw9MemorySegments : IDraw9SegmentStore
{
    private sealed class Holder
    {
        public byte[] Bytes = [];
    }

    private sealed class Segment(string name, Holder holder) : IDraw9Segment
    {
        public string Name => name;
        public int Length => holder.Bytes.Length;

        public void Write(int offset, ReadOnlySpan<byte> data)
        {
            var b = holder.Bytes;
            Draw9SegmentName.Range(offset, data.Length, b.Length);
            data.CopyTo(b.AsSpan(offset));
        }

        public void Read(int offset, Span<byte> data)
        {
            var b = holder.Bytes;
            Draw9SegmentName.Range(offset, data.Length, b.Length);
            b.AsSpan(offset, data.Length).CopyTo(data);
        }

        public void Dispose()
        {
        }
    }

    private readonly Dictionary<string, Holder> _segs = [];

    public IDraw9Segment Create(string name, int size)
    {
        Draw9SegmentName.Check(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        lock (_segs)
        {
            if (!_segs.TryGetValue(name, out var h))
                _segs[name] = h = new Holder();
            h.Bytes = new byte[size];
            return new Segment(name, h);
        }
    }

    public IDraw9Segment? Attach(string name)
    {
        lock (_segs)
            return _segs.TryGetValue(name, out var h) ? new Segment(name, h) : null;
    }

    public bool Remove(string name)
    {
        lock (_segs)
            return _segs.Remove(name);
    }
}

/// <summary>
/// Segments as files of a directory (<c>/dev/shm</c> by default) mapped into each process that
/// attaches them, so two processes share the pixels without a copy. Segment <c>n</c> is the file
/// <c>draw9.n</c>.
/// </summary>
public sealed class Draw9ShmSegments(string directory = "/dev/shm", string prefix = "draw9.") : IDraw9SegmentStore
{
    private sealed class Segment : IDraw9Segment
    {
        private readonly MemoryMappedFile _file;
        private readonly MemoryMappedViewAccessor _view;

        public Segment(string name, FileStream fs, int length)
        {
            Name = name;
            Length = length;
            _file = MemoryMappedFile.CreateFromFile(fs, null, length, MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None, leaveOpen: false);
            _view = _file.CreateViewAccessor(0, length);
        }

        public string Name { get; }
        public int Length { get; }

        public void Write(int offset, ReadOnlySpan<byte> data)
        {
            Draw9SegmentName.Range(offset, data.Length, Length);
            _view.SafeMemoryMappedViewHandle.WriteSpan((ulong)(_view.PointerOffset + offset), data);
        }

        public void Read(int offset, Span<byte> data)
        {
            Draw9SegmentName.Range(offset, data.Length, Length);
            _view.SafeMemoryMappedViewHandle.ReadSpan((ulong)(_view.PointerOffset + offset), data);
        }

        public void Dispose()
        {
            _view.Dispose();
            _file.Dispose();
        }
    }

    private string PathOf(string name)
    {
        Draw9SegmentName.Check(name);
        return Path.Combine(directory, prefix + name);
    }

    public IDraw9Segment Create(string name, int size)
    {
        var path = PathOf(name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        // A new file, never a truncated one: a process still mapping the old surface keeps it.
        File.Delete(path);
        var fs = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        fs.SetLength(size);
        return new Segment(name, fs, size);
    }

    public IDraw9Segment? Attach(string name)
    {
        var path = PathOf(name);
        FileStream fs;
        try
        {
            fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        if (fs.Length is <= 0 or > int.MaxValue)
        {
            fs.Dispose();
            return null;
        }
        return new Segment(name, fs, (int)fs.Length);
    }

    public bool Remove(string name)
    {
        var path = PathOf(name);
        if (!File.Exists(path))
            return false;
        File.Delete(path);
        return true;
    }
}
