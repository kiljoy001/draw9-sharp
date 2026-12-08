using System.Text;
using System.Threading.Channels;

namespace Draw9.NineP;

/// <summary>
/// draw9 exposed as the Plan 9 draw device: /dev/draw/new returns a
/// geometry line, /dev/draw/&lt;id&gt;/data accepts draw9 batches, and
/// /dev/mouse blocks until the host posts an input line.
/// </summary>
public sealed class Draw9Device
{
    public const int DefaultWidth = 640;
    public const int DefaultHeight = 480;

    private readonly Draw9Server _server;
    private readonly Dictionary<uint, Draw9Session> _sessions = [];
    private readonly Func<Draw9Target>? _targetFactory;
    private uint _nextId;

    public Draw9Device(int width = DefaultWidth, int height = DefaultHeight,
        Func<Draw9Target>? targetFactory = null)
    {
        if (width <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        Width = width;
        Height = height;
        _targetFactory = targetFactory;
        _server = new Draw9Server(width, height, targetFactory);
        Mouse = new LineDevice("mouse");
        Kbd = new LineDevice("kbd");
        Root = new DeviceRoot(this);
    }

    public int Width { get; }
    public int Height { get; }
    public NinePNode Root { get; }
    public LineDevice Mouse { get; }
    public LineDevice Kbd { get; }
    public IReadOnlyDictionary<uint, Draw9Session> Sessions => _sessions;

    /// <summary>Raised after a batch draws; the host turns this into a frame.</summary>
    public event Action<Draw9Session>? FrameReady;

    /// <summary>Raised when a client opens /dev/draw/new.</summary>
    public event Action<Draw9Session>? SessionOpened;

    /// <summary>Diagnostics for hosts that need to show device progress.</summary>
    public long DataWrites { get; private set; }
    public long DataBytes { get; private set; }
    public long ExecuteFailures { get; private set; }
    public string? LastDataError { get; private set; }
    public byte[]? LastBatch { get; internal set; }

    /// <summary>The scene supplied by a Dis client through /dev/draw/&lt;id&gt;/scene.</summary>
    public Draw9Scene Scene { get; } = new();

    /// <summary>Raised when a scene record changes the state.</summary>
    public event Action<Draw9Scene>? SceneChanged;

    internal void ApplyScene(string text)
    {
        if (Scene.Apply(text)) SceneChanged?.Invoke(Scene.Clone());
    }

    internal void NoteDataWrite(int bytes) { DataWrites++; DataBytes += bytes; }
    internal void NoteDataError(string? error) { ExecuteFailures++; LastDataError = error; }

    public Draw9Session NewSession()
    {
        uint id = _nextId++;
        var session = _server.NewSession($"draw{id}", false);
        _sessions[id] = session;
        SessionOpened?.Invoke(session);
        return session;
    }

    internal Draw9Session? Session(uint id) =>
        _sessions.TryGetValue(id, out var session) ? session : null;

    internal void Executed(Draw9Session session) => FrameReady?.Invoke(session);

    private sealed class DeviceRoot : NinePNode
    {
        private readonly Draw9Device _device;

        public DeviceRoot(Draw9Device device) : base("dev", 1, true)
        {
            _device = device;
        }

        public override IEnumerable<NinePNode> Children =>
        [
            new DrawDirectory(_device, 2),
            _device.Mouse.Node,
            _device.Kbd.Node,
        ];
    }

    private sealed class DrawDirectory : NinePNode
    {
        private readonly Draw9Device _device;

        public DrawDirectory(Draw9Device device, ulong qid) : base("draw", qid, true)
        {
            _device = device;
        }

        public override NinePNode? Walk(string name)
        {
            if (name == "new") return new NewDraw(_device, 3);
            if (uint.TryParse(name, out uint id) && _device.Session(id) is not null)
                return new SessionDirectory(_device, id, 0x100 + id);
            return null;
        }

        public override IEnumerable<NinePNode> Children
        {
            get
            {
                yield return new NewDraw(_device, 3);
                foreach (uint id in _device._sessions.Keys.Order())
                    yield return new SessionDirectory(_device, id, 0x100 + id);
            }
        }
    }

    private sealed class NewDraw : NinePNode
    {
        private readonly Draw9Device _device;

        public NewDraw(Draw9Device device, ulong qid) : base("new", qid)
        {
            _device = device;
        }

        public override uint Mode => 0x1B6u;

        public override Task OpenAsync(NinePFid fid, byte mode,
            CancellationToken cancellationToken)
        {
            var session = _device.NewSession();
            uint id = _device._sessions.First(pair => ReferenceEquals(pair.Value, session)).Key;
            fid.State = id;
            return Task.CompletedTask;
        }

        public override Task<ReadOnlyMemory<byte>> ReadAsync(NinePFid fid, ulong offset,
            uint count, CancellationToken cancellationToken)
        {
            uint id = fid.State is uint value ? value : 0;
            // Vaultfall's geometry() wants eight tokens:
            // id, three ignored fields, x0, y0, x1, y1.
            string text = $"{id} 0 0 0 0 0 {_device.Width} {_device.Height}\n";
            var bytes = Encoding.UTF8.GetBytes(text);
            if (offset >= (ulong)bytes.Length) return Task.FromResult(ReadOnlyMemory<byte>.Empty);
            int at = (int)offset;
            return Task.FromResult<ReadOnlyMemory<byte>>(
                bytes.AsMemory(at, Math.Min((int)count, bytes.Length - at)));
        }
    }

    private sealed class SessionDirectory : NinePNode
    {
        private readonly Draw9Device _device;
        private readonly uint _id;

        public SessionDirectory(Draw9Device device, uint id, ulong qid)
            : base(id.ToString(), qid, true)
        {
            _device = device;
            _id = id;
        }

        public override IEnumerable<NinePNode> Children =>
        [
            new DataFile(_device, _id, (0x200 + _id) * 16 + 1),
            new ControlFile(_device, _id, (0x200 + _id) * 16 + 2),
            new RefreshFile(_device, _id, (0x200 + _id) * 16 + 3),
            new SceneFile(_device, _id, (0x200 + _id) * 16 + 4),
        ];
    }

    private sealed class DataFile : NinePNode
    {
        private sealed class Pending
        {
            public byte[] Bytes = [];
            public int Consumed;
        }

        private readonly Draw9Device _device;
        private readonly uint _id;

        public DataFile(Draw9Device device, uint id, ulong qid) : base("data", qid)
        {
            _device = device;
            _id = id;
        }

        public override uint Mode => 0x1B6u;

        public override Task<uint> WriteAsync(NinePFid fid, ulong offset,
            ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            var session = _device.Session(_id);
            if (session is null) return Task.FromResult(0u);

            // A 9P client splits a large batch by iounit.  Keep the unconsumed
            // tail and run only the complete command prefix, so no command is
            // decoded twice.
            _device.NoteDataWrite(data.Length);
            var pending = fid.State as Pending ?? new Pending();
            var joined = new byte[pending.Bytes.Length + data.Length];
            pending.Bytes.CopyTo(joined, 0);
            data.Span.CopyTo(joined.AsSpan(pending.Bytes.Length));

            int rc = session.Execute(joined.AsSpan(pending.Consumed), out string? error);
            if (rc == 0)
            {
                _device.LastBatch = pending.Consumed == 0 ? joined : pending.Bytes;
                fid.State = null;
                _device.Executed(session);
                return Task.FromResult((uint)data.Length);
            }

            int failAt = -rc - 1;
            int absolute = pending.Consumed + failAt;
            _device.NoteDataError(error + (absolute < joined.Length
                ? $" at '{joined[absolute]}' offset {absolute}" : ""));
            if (error is null || !error.StartsWith("truncated", StringComparison.Ordinal))
            {
                // A real protocol error is not worth retrying.
                fid.State = null;
                return Task.FromResult((uint)data.Length);
            }

            pending.Consumed += failAt;
            pending.Bytes = joined;
            fid.State = pending;
            return Task.FromResult((uint)data.Length);
        }
    }

    private sealed class ControlFile : NinePNode
    {
        private readonly Draw9Device _device;
        private readonly uint _id;

        public ControlFile(Draw9Device device, uint id, ulong qid) : base("ctl", qid)
        {
            _device = device;
            _id = id;
        }

        public override uint Mode => 0x1B6u;

        public override Task<ReadOnlyMemory<byte>> ReadAsync(NinePFid fid, ulong offset,
            uint count, CancellationToken cancellationToken)
        {
            string text = $"0 0 0 0 0 0 {_device.Width} {_device.Height}\n";
            return Text(text, offset, count);
        }

        public override Task<uint> WriteAsync(NinePFid fid, ulong offset,
            ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
            Task.FromResult((uint)data.Length);
    }

    private sealed class RefreshFile : NinePNode
    {
        private readonly Draw9Device _device;
        private readonly uint _id;

        public RefreshFile(Draw9Device device, uint id, ulong qid) : base("refresh", qid)
        {
            _device = device;
            _id = id;
        }

        public override uint Mode => 0x1B6u;

        public override Task<uint> WriteAsync(NinePFid fid, ulong offset,
            ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            var session = _device.Session(_id);
            if (session is not null)
            {
                session.Target.Visible();
                _device.Executed(session);
            }
            return Task.FromResult((uint)data.Length);
        }
    }

    private sealed class SceneFile : NinePNode
    {
        private readonly Draw9Device _device;
        private readonly uint _id;

        public SceneFile(Draw9Device device, uint id, ulong qid) : base("scene", qid)
        {
            _device = device;
            _id = id;
        }

        public override uint Mode => 0x1B6u;

        public override Task<uint> WriteAsync(NinePFid fid, ulong offset,
            ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            _device.ApplyScene(Encoding.UTF8.GetString(data.Span));
            return Task.FromResult((uint)data.Length);
        }

        public override Task<ReadOnlyMemory<byte>> ReadAsync(NinePFid fid, ulong offset,
            uint count, CancellationToken cancellationToken) =>
            Text(_device.Scene.ToText(), offset, count);
    }

    private static Task<ReadOnlyMemory<byte>> Text(string text, ulong offset, uint count)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        if (offset >= (ulong)bytes.Length) return Task.FromResult(ReadOnlyMemory<byte>.Empty);
        int at = (int)offset;
        return Task.FromResult<ReadOnlyMemory<byte>>(
            bytes.AsMemory(at, Math.Min((int)count, bytes.Length - at)));
    }
}

/// <summary>A blocking line device (mouse or keyboard).</summary>
public sealed class LineDevice
{
    private readonly Channel<string> _lines = Channel.CreateUnbounded<string>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });

    internal LineDevice(string name) => Node = new LineNode(name, this);

    public NinePNode Node { get; }

    public void Post(string line)
    {
        if (!line.EndsWith('\n')) line += "\n";
        _lines.Writer.TryWrite(line);
    }

    internal bool TryTake(out string? line) => _lines.Reader.TryRead(out line);

    internal ValueTask<bool> WaitAsync(CancellationToken ct) => _lines.Reader.WaitToReadAsync(ct);

    private sealed class LineNode : NinePNode
    {
        private readonly LineDevice _device;

        public LineNode(string name, LineDevice device) : base(name, 0x40 + (ulong)name.GetHashCode(), false)
        {
            _device = device;
        }

        public override uint Mode => 0x1B6u;

        public override async Task<ReadOnlyMemory<byte>> ReadAsync(NinePFid fid, ulong offset,
            uint count, CancellationToken cancellationToken)
        {
            var pending = (byte[]?)fid.State ?? [];
            if (pending.Length == 0)
            {
                string? line = null;
                while (!_device.TryTake(out line))
                {
                    if (!await _device.WaitAsync(cancellationToken).ConfigureAwait(false))
                        return ReadOnlyMemory<byte>.Empty;
                }
                pending = Encoding.UTF8.GetBytes(line!);
            }

            int n = Math.Min((int)count, pending.Length);
            var take = pending.AsSpan(0, n).ToArray();
            fid.State = n == pending.Length ? null : pending[n..];
            return take;
        }
    }
}
