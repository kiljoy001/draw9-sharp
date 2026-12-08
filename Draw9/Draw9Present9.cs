using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

namespace Draw9;

/// <summary>
/// draw9d's side of present9 (docs/PRESENT.md, slice 4): keeps the surface in a shared segment
/// and sends present9 the surface descriptor, the damage and the controls over 9ring.
/// </summary>
public sealed class Draw9Present9Presenter : IDraw9Presenter, IDisposable
{
    private readonly Func<Stream> _connect;
    private readonly IDraw9SegmentStore _segments;
    private readonly string _segmentName;
    private Stream? _conn;
    private ushort _tag;
    private IDraw9Segment? _segment;
    private Draw9Surface? _surface;
    private int _blank;
    private int _orient;
    private int _bright = 255;
    private byte[] _row = [];

    public Draw9Present9Presenter(Func<Stream> connect, IDraw9SegmentStore segments, string segmentName = "d9scr")
    {
        _connect = connect;
        _segments = segments;
        _segmentName = segmentName;
    }

    /// <summary>Replies that were errors, of the wrong tag or type, and failed connections (C4, C5).</summary>
    public int Errors { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>Connections made, the first included.</summary>
    public int Connects { get; private set; }

    /// <summary>How long to wait for a reply, in milliseconds, where the stream can time out.</summary>
    public int ReplyTimeout { get; init; } = 5000;

    public void Resize(Draw9Surface surface)
    {
        _segment?.Dispose();
        _segment = _segments.Create(_segmentName, surface.Stride * surface.Height);
        _surface = surface;
        if (Connected(replaySurface: false))
            SendResize();
    }

    public void Present(Draw9Surface surface, ReadOnlySpan<uint> pixels, Draw9Rect damage)
    {
        if (_segment is null || _surface is not { } current || current.Gen != surface.Gen)
            return;
        int w = damage.Width;
        if (_row.Length < w * 4)
            _row = new byte[w * 4];
        var row = _row.AsSpan(0, w * 4);
        for (int y = damage.MinY; y < damage.MaxY; y++)
        {
            var src = pixels.Slice(y * surface.Width + damage.MinX, w);
            for (int x = 0; x < w; x++)
                BinaryPrimitives.WriteUInt32BigEndian(row[(x * 4)..], src[x]); // R, G, B, A
            _segment.Write(y * surface.Stride + damage.MinX * 4, row);
        }
        if (Connected(replaySurface: true))
            SendPresent(damage);
    }

    public void Control(Draw9PresentControl control, int arg)
    {
        switch (control)
        {
            case Draw9PresentControl.Blank: _blank = arg; break;
            case Draw9PresentControl.Orient: _orient = arg & 3; break;
            case Draw9PresentControl.Bright: _bright = arg; break;
        }
        if (Connected(replaySurface: true))
            SendControl(control, arg);
    }

    public void Dispose()
    {
        Drop();
        _segment?.Dispose();
        _segment = null;
    }

    private bool SendResize()
    {
        var s = _surface!.Value;
        var d = new Draw9Ring.SurfDesc(s.Gen, 0, (uint)s.Width, (uint)s.Height, (uint)s.Stride, s.Chan, (uint)s.Rot, _segmentName);
        return Rpc(Draw9Ring.TResize, d.Encode(), Draw9Ring.RResize);
    }

    private bool SendPresent(Draw9Rect r) =>
        Rpc(Draw9Ring.TPresent,
            new Draw9Ring.PresentMsg(_surface!.Value.Gen, 0, r.MinX, r.MinY, r.MaxX, r.MaxY, (uint)_orient).Encode(),
            Draw9Ring.RPresent);

    private bool SendControl(Draw9PresentControl c, int arg) =>
        Rpc(Draw9Ring.TCtl, new Draw9Ring.CtlMsg((uint)c, (uint)arg).Encode(), Draw9Ring.RCtl);

    // Connects when there is no connection; after a reconnection brings present9 up to date (C5).
    private bool Connected(bool replaySurface)
    {
        if (_conn is not null)
            return true;
        try
        {
            _conn = _connect();
            if (_conn.CanTimeout)
                _conn.ReadTimeout = ReplyTimeout;
        }
        catch (Exception e) when (e is IOException or SocketException or UnauthorizedAccessException)
        {
            Error("connect: " + e.Message);
            return false;
        }
        if (Connects++ == 0)
            return true;
        if (replaySurface && _surface is { } s)
        {
            if (!SendResize() || _conn is null)
                return false;
            if (!SendPresent(new Draw9Rect(0, 0, s.Width, s.Height)) || _conn is null)
                return false;
        }
        return SendControl(Draw9PresentControl.Blank, _blank)
            && SendControl(Draw9PresentControl.Orient, _orient)
            && SendControl(Draw9PresentControl.Bright, _bright)
            && _conn is not null;
    }

    private bool Rpc(byte type, ReadOnlySpan<byte> payload, byte want)
    {
        if (_conn is null)
            return false;
        ushort tag = ++_tag;
        try
        {
            Draw9Ring.Write(_conn, type, tag, payload);
            if (!Draw9Ring.Read(_conn, out var rtype, out var rtag, out var reply))
            {
                Error("present9 hung up");
                Drop();
                return false;
            }
            if (rtype == Draw9Ring.RError)
            {
                Error(Encoding.Latin1.GetString(reply));
                return false;
            }
            if (rtype != want || rtag != tag)
            {
                Error($"reply type {rtype} tag {rtag} to type {type} tag {tag}");
                return false;
            }
            return true;
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
            Error(e.Message);
            Drop();
            return false;
        }
    }

    private void Error(string what)
    {
        Errors++;
        LastError = what;
    }

    private void Drop()
    {
        _conn?.Dispose();
        _conn = null;
    }
}

/// <summary>
/// present9's side (docs/PRESENT.md, slice 4): serves 9ring connections and shows the surfaces
/// they attach on any presenter.
/// </summary>
public sealed class Draw9Present9Server
{
    private const long MaxPixels = 1 << 26;

    private readonly IDraw9Presenter _presenter;
    private readonly IDraw9SegmentStore _segments;
    private readonly int _panelWidth;
    private readonly int _panelHeight;
    private readonly object _lock = new();
    private IDraw9Segment? _segment;
    private Draw9Surface _surface;
    private uint[] _words = [];
    private byte[] _row = [];
    private uint _rot;

    public Draw9Present9Server(IDraw9Presenter presenter, IDraw9SegmentStore segments, int panelWidth, int panelHeight,
        int orientation = 0)
    {
        _presenter = presenter;
        _segments = segments;
        _panelWidth = panelWidth;
        _panelHeight = panelHeight;
        _rot = (uint)orientation & 3;
    }

    /// <summary>Presents made (RPRESENT's count).</summary>
    public uint Presents { get; private set; }

    /// <summary>Serves one connection until it ends or sends a length outside 9ring's bounds (S5).</summary>
    public void Serve(Stream conn) => Draw9Present9.Serve(conn, (t, p) => Handle(t, p));

    /// <summary>One request's reply (S1 to S5); never throws (S7).</summary>
    public (byte Type, byte[] Payload) Handle(byte type, ReadOnlySpan<byte> payload)
    {
        lock (_lock)
        {
            try
            {
                return type switch
                {
                    Draw9Ring.TInfo => (Draw9Ring.RInfo, Info().Encode()),
                    Draw9Ring.TResize => Resize(payload),
                    Draw9Ring.TPresent => Present(payload),
                    Draw9Ring.TCtl => Control(payload),
                    _ => Refuse("unknown op"),
                };
            }
            catch (Exception e)
            {
                return Refuse(e.Message);
            }
        }
    }

    private static (byte, byte[]) Refuse(string why)
    {
        var b = Encoding.ASCII.GetBytes(why);
        return (Draw9Ring.RError, b.Length > 256 ? b[..256] : b);
    }

    private static byte[] Word(uint v)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(b, v);
        return b;
    }

    private Draw9Ring.SurfDesc Info()
    {
        bool turned = (_rot & 1) != 0;
        uint w = (uint)(turned ? _panelHeight : _panelWidth), h = (uint)(turned ? _panelWidth : _panelHeight);
        return new Draw9Ring.SurfDesc(_surface.Gen, 0, w, h, w * 4, Draw9Constants.RGBA32, _rot, "");
    }

    private (byte, byte[]) Resize(ReadOnlySpan<byte> payload)
    {
        if (!Draw9Ring.SurfDesc.TryDecode(payload, out var d))
            return Refuse("bad surf");
        if (d.W == 0 || d.H == 0 || (long)d.W * d.H > MaxPixels)
            return Refuse("bad size");
        if (d.Stride < (long)d.W * 4)
            return Refuse("bad stride");
        if (d.Chan != Draw9Constants.RGBA32)
            return Refuse("bad chan");
        long need = (long)d.Stride * d.H;
        IDraw9Segment? seg;
        try
        {
            seg = _segments.Attach(d.SegName);
        }
        catch (ArgumentException)
        {
            seg = null;
        }
        if (seg is null)
            return Refuse("no segment");
        if (seg.Length < need)
        {
            seg.Dispose();
            return Refuse("segment too small");
        }
        _segment?.Dispose();
        _segment = seg;
        _surface = new Draw9Surface(d.Gen, (int)d.W, (int)d.H, (int)d.Stride, d.Chan, (int)d.Rot);
        _words = new uint[d.W * d.H];
        _presenter.Resize(_surface);
        return (Draw9Ring.RResize, payload.ToArray());
    }

    private (byte, byte[]) Present(ReadOnlySpan<byte> payload)
    {
        if (!Draw9Ring.PresentMsg.TryDecode(payload, out var m))
            return Refuse("bad present");
        if (_segment is null || m.Gen != _surface.Gen)
            return (Draw9Ring.RPresent, Word(Presents));
        var s = _surface;
        var r = new Draw9Rect(Math.Clamp(m.MinX, 0, s.Width), Math.Clamp(m.MinY, 0, s.Height),
            Math.Clamp(m.MaxX, 0, s.Width), Math.Clamp(m.MaxY, 0, s.Height));
        if (r.Width <= 0 || r.Height <= 0)
            return (Draw9Ring.RPresent, Word(Presents));
        if (_row.Length < r.Width * 4)
            _row = new byte[r.Width * 4];
        var row = _row.AsSpan(0, r.Width * 4);
        for (int y = r.MinY; y < r.MaxY; y++)
        {
            _segment.Read(y * s.Stride + r.MinX * 4, row);
            var dst = _words.AsSpan(y * s.Width + r.MinX, r.Width);
            for (int x = 0; x < dst.Length; x++)
                dst[x] = BinaryPrimitives.ReadUInt32BigEndian(row[(x * 4)..]);
        }
        _presenter.Present(s, _words, r);
        Presents++;
        return (Draw9Ring.RPresent, Word(Presents));
    }

    private (byte, byte[]) Control(ReadOnlySpan<byte> payload)
    {
        if (!Draw9Ring.CtlMsg.TryDecode(payload, out var c))
            return Refuse("bad ctl");
        switch (c.Op)
        {
            case (uint)Draw9PresentControl.Blank:
                _presenter.Control(Draw9PresentControl.Blank, c.Arg != 0 ? 1 : 0);
                break;
            case (uint)Draw9PresentControl.Orient:
                _rot = c.Arg & 3;
                _presenter.Control(Draw9PresentControl.Orient, (int)_rot);
                break;
            case (uint)Draw9PresentControl.Bright:
                _presenter.Control(Draw9PresentControl.Bright, (int)Math.Min(c.Arg, 255u));
                break;
            default:
                return Refuse("bad op");
        }
        return (Draw9Ring.RCtl, Word(_rot));
    }
}

/// <summary>present9's transport on one machine: a Unix domain socket.</summary>
public static class Draw9Present9
{
    public static Stream Connect(string path)
    {
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            s.Connect(new UnixDomainSocketEndPoint(path));
        }
        catch
        {
            s.Dispose();
            throw;
        }
        return new NetworkStream(s, ownsSocket: true);
    }

    /// <summary>
    /// Binds <paramref name="path"/> now and serves its connections one at a time, as present9's
    /// listen loop does, until <paramref name="stop"/>; then closes the current connection and
    /// removes the socket.
    /// </summary>
    public static Task Listen(string path, Draw9Present9Server server, CancellationToken stop) =>
        Listen(path, (t, p) => server.Handle(t, p), stop);

    /// <summary>Serves one connection with <paramref name="handle"/> answering each request.</summary>
    public static void Serve(Stream conn, Func<byte, byte[], (byte Type, byte[] Payload)> handle)
    {
        try
        {
            while (Draw9Ring.Read(conn, out var type, out var tag, out var payload))
            {
                var (rtype, reply) = handle(type, payload);
                Draw9Ring.Write(conn, rtype, tag, reply);
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    /// <inheritdoc cref="Listen(string, Draw9Present9Server, CancellationToken)"/>
    public static Task Listen(string path, Func<byte, byte[], (byte Type, byte[] Payload)> handle, CancellationToken stop)
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(path));
            listener.Listen(8);
        }
        catch
        {
            listener.Dispose();
            throw;
        }
        return Task.Run(async () =>
        {
            Socket? current = null;
            using var reg = stop.Register(() =>
            {
                listener.Dispose();
                Volatile.Read(ref current)?.Dispose();
            });
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var c = await listener.AcceptAsync(stop);
                    Volatile.Write(ref current, c);
                    if (stop.IsCancellationRequested)
                        c.Dispose();
                    using var ns = new NetworkStream(c, ownsSocket: true);
                    Serve(ns, handle);
                    Volatile.Write(ref current, null);
                }
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
            }
            finally
            {
                listener.Dispose();
                File.Delete(path);
            }
        });
    }
}

/// <summary>
/// Runs 9ring requests on one thread (P4): the thread that owns a window posts nothing and runs
/// <see cref="RunPending"/>; connection threads <see cref="Post"/> and wait for the reply.
/// </summary>
public sealed class Draw9Present9Pump
{
    private sealed record Item(byte Type, byte[] Payload, TaskCompletionSource<(byte, byte[])> Done);

    private static readonly (byte, byte[]) Stopping = (Draw9Ring.RError, "present9 stopping"u8.ToArray());

    private readonly Func<byte, byte[], (byte Type, byte[] Payload)> _handle;
    private readonly System.Collections.Concurrent.BlockingCollection<Item> _queue = [];

    public Draw9Present9Pump(Func<byte, byte[], (byte Type, byte[] Payload)> handle) => _handle = handle;

    /// <summary>Requests posted and not yet run.</summary>
    public int Pending => _queue.Count;

    /// <summary>Hands a request to the owner thread and waits for its reply; after Close, RERROR.</summary>
    public (byte Type, byte[] Payload) Post(byte type, byte[] payload)
    {
        var item = new Item(type, payload, new TaskCompletionSource<(byte, byte[])>(TaskCreationOptions.RunContinuationsAsynchronously));
        try
        {
            _queue.Add(item);
        }
        catch (InvalidOperationException)
        {
            return Stopping;
        }
        return item.Done.Task.GetAwaiter().GetResult();
    }

    /// <summary>On the owner thread: waits up to <paramref name="wait"/> for a request, then runs all there are.</summary>
    public int RunPending(TimeSpan wait)
    {
        int n = 0;
        try
        {
            if (!_queue.TryTake(out var item, wait))
                return 0;
            do
            {
                try
                {
                    item.Done.TrySetResult(_handle(item.Type, item.Payload));
                }
                catch (Exception e)
                {
                    item.Done.TrySetResult((Draw9Ring.RError, Encoding.ASCII.GetBytes(e.Message)));
                }
                n++;
            }
            while (_queue.TryTake(out item));
        }
        catch (ObjectDisposedException)
        {
        }
        return n;
    }

    /// <summary>Stops taking requests; those still waiting are answered with RERROR.</summary>
    public void Close()
    {
        _queue.CompleteAdding();
        while (_queue.TryTake(out var item))
            item.Done.TrySetResult(Stopping);
    }
}
