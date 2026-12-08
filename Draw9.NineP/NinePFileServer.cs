using System.Buffers.Binary;
using System.Collections.Concurrent;
using NinePSharp.Constants;
using NinePSharp.Interfaces;
using NinePSharp.Messages;

namespace Draw9.NineP;

/// <summary>
/// A small 9P2000 file server for devices.  Unlike a static snapshot tree,
/// nodes may block in ReadAsync (mouse) and act on WriteAsync (draw batches).
/// </summary>
public sealed class NinePFileServer
{
    private readonly Stream _stream;
    private readonly NinePNode _root;
    private readonly ConcurrentDictionary<uint, NinePFid> _fids = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly uint _maximumMessageSize;
    private readonly Action<byte[]>? _observeRequest;
    private readonly Action<byte[]>? _observeReply;
    private uint _messageSize = 8192;
    private bool _negotiated;

    public NinePFileServer(Stream stream, NinePNode root,
        uint maximumMessageSize = 1 << 20,
        Action<byte[]>? observeRequest = null,
        Action<byte[]>? observeReply = null)
    {
        _stream = stream;
        _root = root;
        _maximumMessageSize = maximumMessageSize;
        _observeRequest = observeRequest;
        _observeReply = observeReply;
    }

    public uint MessageSize => _messageSize;

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var frame = await ReadFrameAsync(cancellationToken);
                if (frame is null) return;
                // A read on /dev/mouse may block until the user acts.  Do
                // not let that starve draw-batch writes on the same mount.
                if ((MessageTypes)frame[4] == MessageTypes.Tread)
                    _ = DispatchReadAsync(frame, cancellationToken);
                else
                    await DispatchAsync(frame, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task DispatchAsync(byte[] frame, CancellationToken cancellationToken)
    {
        var type = (MessageTypes)frame[4];
        var tag = BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(5, 2));

        switch (type)
        {
            case MessageTypes.Tversion:
            {
                var request = new Tversion(frame);
                _messageSize = Math.Min(request.MSize, _maximumMessageSize);
                _negotiated = true;
                await WriteAsync(new Rversion(tag, _messageSize, "9P2000"),
                    cancellationToken);
                return;
            }

            case MessageTypes.Tauth:
                await ErrorAsync(tag, "authentication not required", cancellationToken);
                return;

            case MessageTypes.Tattach:
            {
                if (!_negotiated)
                {
                    await ErrorAsync(tag, "9P2000 has not been negotiated", cancellationToken);
                    return;
                }

                var request = new Tattach(frame);
                _fids[request.Fid] = new NinePFid(request.Fid, _root);
                await WriteAsync(new Rattach(tag, QidFor(_root)), cancellationToken);
                return;
            }

            case MessageTypes.Twalk:
            {
                var request = new Twalk(frame);
                if (!_fids.TryGetValue(request.Fid, out var source))
                {
                    await ErrorAsync(tag, "unknown fid", cancellationToken);
                    return;
                }

                var current = source.Node;
                var qids = new List<Qid>();
                foreach (var name in request.Wname)
                {
                    if (!current.IsDirectory) break;
                    var child = current.Walk(name);
                    if (child is null) break;
                    current = child;
                    qids.Add(QidFor(current));
                }

                if (qids.Count == request.Wname.Length)
                {
                    if (request.NewFid == request.Fid)
                    {
                        source.Node = current;
                        source.DirectoryData = null;
                    }
                    else
                    {
                        _fids[request.NewFid] = new NinePFid(request.NewFid, current);
                    }
                }

                await WriteAsync(new Rwalk(tag, qids.ToArray()), cancellationToken);
                return;
            }

            case MessageTypes.Topen:
            {
                var request = new Topen(frame);
                if (!_fids.TryGetValue(request.Fid, out var fid))
                {
                    await ErrorAsync(tag, "unknown fid", cancellationToken);
                    return;
                }

                await fid.Node.OpenAsync(fid, request.Mode, cancellationToken);
                fid.Open = true;
                fid.Mode = request.Mode;
                if (fid.Node.IsDirectory)
                    fid.DirectoryData = NinePFid.DirectoryBytes(fid.Node);
                await WriteAsync(new Ropen(tag, QidFor(fid.Node),
                    _messageSize - NinePConstants.HeaderSize - 4), cancellationToken);
                return;
            }

            case MessageTypes.Tcreate:
            {
                var request = new Tcreate(frame);
                if (!_fids.TryGetValue(request.Fid, out var fid))
                {
                    await ErrorAsync(tag, "unknown fid", cancellationToken);
                    return;
                }

                var child = fid.Node.IsDirectory ? fid.Node.Walk(request.Name) : null;
                if (child is null)
                {
                    await ErrorAsync(tag, "permission denied", cancellationToken);
                    return;
                }

                fid.Node = child;
                await fid.Node.OpenAsync(fid, request.Mode, cancellationToken);
                fid.Open = true;
                fid.Mode = request.Mode;
                await WriteAsync(new Rcreate(tag, QidFor(child), 0), cancellationToken);
                return;
            }

            case MessageTypes.Tread:
            {
                var request = new Tread(frame);
                if (!_fids.TryGetValue(request.Fid, out var fid) || !fid.Open)
                {
                    await ErrorAsync(tag, "fid is not open", cancellationToken);
                    return;
                }

                if (fid.Node.IsDirectory)
                {
                    var data = fid.DirectoryData ??= NinePFid.DirectoryBytes(fid.Node);
                    int offset = request.Offset > (ulong)data.Length ? data.Length : (int)request.Offset;
                    int count = Math.Min((int)request.Count, data.Length - offset);
                    await WriteAsync(new Rread(tag, data.AsMemory(offset, count)), cancellationToken);
                    return;
                }

                var read = await fid.Node.ReadAsync(fid, request.Offset, request.Count,
                    cancellationToken);
                int n = (int)Math.Min((uint)read.Length, request.Count);
                await WriteAsync(new Rread(tag, read[..n]), cancellationToken);
                return;
            }

            case MessageTypes.Twrite:
            {
                var request = new Twrite(frame);
                if (!_fids.TryGetValue(request.Fid, out var fid) || !fid.Open)
                {
                    await ErrorAsync(tag, "fid is not open", cancellationToken);
                    return;
                }

                uint written = await fid.Node.WriteAsync(fid, request.Offset,
                    request.Data, cancellationToken);
                await WriteAsync(new Rwrite(tag, written), cancellationToken);
                return;
            }

            case MessageTypes.Tstat:
            {
                var request = new Tstat(frame);
                if (!_fids.TryGetValue(request.Fid, out var fid))
                {
                    await ErrorAsync(tag, "unknown fid", cancellationToken);
                    return;
                }

                await WriteAsync(new Rstat(tag, StatFor(fid.Node)), cancellationToken);
                return;
            }

            case MessageTypes.Tclunk:
            {
                var request = new Tclunk(frame);
                if (_fids.Remove(request.Fid, out var fid)) fid.Node.Clunk(fid);
                await WriteAsync(new Rclunk(tag), cancellationToken);
                return;
            }

            case MessageTypes.Tflush:
            {
                var request = new Tflush(frame);
                await WriteAsync(new Rflush(tag), cancellationToken);
                return;
            }

            case MessageTypes.Tremove:
                await ErrorAsync(tag, "permission denied", cancellationToken);
                return;

            default:
                await ErrorAsync(tag, "unsupported message", cancellationToken);
                return;
        }
    }

    private async Task<byte[]?> ReadFrameAsync(CancellationToken cancellationToken)
    {
        var header = new byte[NinePConstants.HeaderSize];
        try
        {
            await _stream.ReadExactlyAsync(header, cancellationToken);
        }
        catch (EndOfStreamException)
        {
            return null;
        }

        uint size = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (size < NinePConstants.HeaderSize || size > _maximumMessageSize)
            throw new InvalidDataException($"Invalid 9P frame size: {size}");

        var frame = new byte[(int)size];
        header.CopyTo(frame, 0);
        if (size > NinePConstants.HeaderSize)
            await _stream.ReadExactlyAsync(frame.AsMemory(NinePConstants.HeaderSize),
                cancellationToken);
        _observeRequest?.Invoke(frame);
        return frame;
    }

    private async Task DispatchReadAsync(byte[] frame, CancellationToken cancellationToken)
    {
        try
        {
            await DispatchAsync(frame, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"9P read: {error}");
        }
    }

    private async Task WriteAsync(ISerializable message, CancellationToken cancellationToken)
    {
        var bytes = new byte[message.Size];
        message.WriteTo(bytes);
        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await _stream.WriteAsync(bytes, cancellationToken);
            await _stream.FlushAsync(cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }
        _observeReply?.Invoke(bytes);
    }

    private Task ErrorAsync(ushort tag, string message, CancellationToken cancellationToken) =>
        WriteAsync(new Rerror(tag, message), cancellationToken);

    private static Qid QidFor(NinePNode node) =>
        new(node.QidTypeValue, 0, node.QidPath);

    private static Stat StatFor(NinePNode node)
    {
        uint now = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return new Stat(
            0, 0, 0,
            QidFor(node),
            node.Mode,
            now, now,
            0,
            node.Name,
            "draw9", "draw9", "draw9",
            NinePDialect.NineP2000);
    }
}
