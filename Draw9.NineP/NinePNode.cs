using NinePSharp.Constants;
using NinePSharp.Messages;

namespace Draw9.NineP;

/// <summary>One file in the served namespace.  Directories synthesize children.</summary>
public abstract class NinePNode
{
    protected NinePNode(string name, ulong qidPath, bool directory = false)
    {
        Name = name;
        QidPath = qidPath;
        IsDirectory = directory;
    }

    public string Name { get; }
    public ulong QidPath { get; }
    public bool IsDirectory { get; }

    /// <summary>Plan 9 permission bits.  Devices are 0666, directories 0777.</summary>
    public virtual uint Mode => IsDirectory ? 0x1FFu : 0x1B6u;

    public virtual QidType QidTypeValue => IsDirectory ? QidType.QTDIR : QidType.QTFILE;

    public virtual IEnumerable<NinePNode> Children => [];

    /// <summary>Resolve one path component.  Return null when it does not exist.</summary>
    public virtual NinePNode? Walk(string name) =>
        Children.FirstOrDefault(child => child.Name == name);

    /// <summary>Called after Topen succeeds; fid.State is per-open storage.</summary>
    public virtual Task OpenAsync(NinePFid fid, byte mode, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <summary>Called on Tclunk, even when the fid was never opened.</summary>
    public virtual void Clunk(NinePFid fid)
    {
    }

    /// <summary>Read at offset.  Blocking devices wait on their own event source.</summary>
    public virtual Task<ReadOnlyMemory<byte>> ReadAsync(NinePFid fid, ulong offset,
        uint count, CancellationToken cancellationToken) =>
        Task.FromResult<ReadOnlyMemory<byte>>(ReadOnlyMemory<byte>.Empty);

    /// <summary>Write at offset.  Returns the count accepted.</summary>
    public virtual Task<uint> WriteAsync(NinePFid fid, ulong offset,
        ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
        Task.FromResult(0u);
}

/// <summary>A read-only in-memory file, used for static data tables.</summary>
public sealed class NinePMemoryFile : NinePNode
{
    private readonly byte[] _data;
    private readonly uint _mode;

    public NinePMemoryFile(string name, ulong qidPath, byte[] data, uint mode = 0x1B6u)
        : base(name, qidPath)
    {
        _data = data;
        _mode = mode;
    }

    public override uint Mode => _mode;

    public override Task<ReadOnlyMemory<byte>> ReadAsync(NinePFid fid, ulong offset,
        uint count, CancellationToken cancellationToken)
    {
        if (offset >= (ulong)_data.Length) return Task.FromResult(ReadOnlyMemory<byte>.Empty);
        int at = (int)offset;
        int n = (int)Math.Min(count, (uint)(_data.Length - at));
        return Task.FromResult<ReadOnlyMemory<byte>>(_data.AsMemory(at, n));
    }
}


/// <summary>A writable in-memory file for the demo save slot.</summary>
public sealed class NinePMemoryWritable : NinePNode
{
    private byte[] _data = [];
    private readonly uint _mode;

    public NinePMemoryWritable(string name, ulong qidPath, uint mode = 0x1B6u)
        : base(name, qidPath)
    {
        _data = [];
        _mode = mode;
    }

    public override uint Mode => _mode;

    public override Task OpenAsync(NinePFid fid, byte mode,
        CancellationToken cancellationToken)
    {
        if ((mode & 3) != 0)
            _data = [];
        return Task.CompletedTask;
    }

    public override Task<ReadOnlyMemory<byte>> ReadAsync(NinePFid fid, ulong offset,
        uint count, CancellationToken cancellationToken)
    {
        if (offset >= (ulong)_data.Length)
            return Task.FromResult(ReadOnlyMemory<byte>.Empty);
        int at = (int)offset;
        int n = (int)Math.Min(count, (uint)(_data.Length - at));
        return Task.FromResult<ReadOnlyMemory<byte>>(_data.AsMemory(at, n));
    }

    public override Task<uint> WriteAsync(NinePFid fid, ulong offset,
        ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        int at = (int)Math.Min(offset, int.MaxValue);
        int end = at + data.Length;
        if (end > _data.Length)
            Array.Resize(ref _data, end);
        data.CopyTo(_data.AsMemory(at, data.Length));
        return Task.FromResult((uint)data.Length);
    }
}

/// <summary>A directory whose children are fixed at construction.</summary>
public sealed class NinePDirectory : NinePNode
{
    private readonly NinePNode[] _children;

    public NinePDirectory(string name, ulong qidPath, params NinePNode[] children)
        : base(name, qidPath, true)
    {
        _children = children;
    }

    public override IEnumerable<NinePNode> Children => _children;
}

/// <summary>Per-open fid state shared with the server and device nodes.</summary>
public sealed class NinePFid
{
    public NinePFid(uint number, NinePNode node)
    {
        Number = number;
        Node = node;
    }

    public uint Number { get; }
    public NinePNode Node { get; internal set; }
    public bool Open { get; internal set; }
    public byte Mode { get; internal set; }
    public object? State { get; set; }

    internal byte[]? DirectoryData { get; set; }

    internal static byte[] StatBytes(NinePNode node, int length = 0)
    {
        var stat = new Stat(
            0, 0, 0,
            new Qid(node.QidTypeValue, 0, node.QidPath),
            node.Mode,
            Now(), Now(),
            (ulong)length,
            node.Name,
            "draw9", "draw9", "draw9",
            NinePDialect.NineP2000);
        var bytes = new byte[stat.Size];
        int offset = 0;
        stat.WriteTo(bytes, ref offset);
        return bytes;
    }

    private static uint Now() => (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    internal static byte[] DirectoryBytes(NinePNode directory)
    {
        using var buffer = new MemoryStream();
        foreach (var child in directory.Children)
        {
            var bytes = StatBytes(child);
            buffer.Write(bytes);
        }
        return buffer.ToArray();
    }
}
