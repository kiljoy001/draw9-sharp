namespace Draw9;

/// <summary>
/// A browser-friendly draw9 session: no sockets or threads.  A private
/// session owns its memory target; a shared session draws on the
/// server's screen target.  The 9P adapter feeds batches to
/// <see cref="Execute"/> and reads <see cref="TryTakeReply"/>.
/// </summary>
public sealed class Draw9Session
{
    private readonly Queue<byte[]> _replies = new();
    private readonly Queue<string> _mouse = new();

    internal Draw9Session(string name, Draw9Target target)
    {
        Name = name;
        Target = target;
        Connection = new Draw9Connection(target) { Reply = Reply };
    }

    public string Name { get; }
    public Draw9Target Target { get; }
    public Draw9Connection Connection { get; }
    public bool IsScreen { get; internal set; }
    public long Commands { get; private set; }
    public long Snaps { get; private set; }
    /// <summary>Wall time of the most recent batch, for host diagnostics.</summary>
    public double LastExecuteMs { get; private set; }

    private int Reply(byte[] data)
    {
        _replies.Enqueue(data);
        return 0;
    }

    public int Execute(ReadOnlySpan<byte> batch, out string? error)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        int rc = Draw9Codec.Execute(Connection, batch, out error);
        LastExecuteMs = System.Diagnostics.Stopwatch.GetElapsedTime(started)
            .TotalMilliseconds;
        if (rc == 0)
        {
            Commands++;
            _presentation?.Flush();
        }
        return rc;
    }

    /// <summary>Presents this session's screen after every batch that executes without error.</summary>
    public void AttachPresenter(IDraw9Presenter presenter)
    {
        var screen = Target as Draw9MemoryTarget ?? (Target as Draw9WebGpuTarget)?.Cpu
            ?? throw new InvalidOperationException("the session's target has no memory surface to present");
        _presentation = new Draw9Presentation(screen, presenter);
    }

    private Draw9Presentation? _presentation;

    public bool TryTakeReply(out byte[]? data) => _replies.TryDequeue(out data);

    public void PostMouse(string line) => _mouse.Enqueue(line);

    public bool TryTakeMouse(out string? line) => _mouse.TryDequeue(out line);

    public uint[]? Snapshot(out int w, out int h)
    {
        if (Target is Draw9MemoryTarget mem)
        {
            var px = mem.Pixels(0, out w, out h);
            if (px is not null) Snaps++;
            return px;
        }

        if (Target is Draw9WebGpuTarget gpu)
        {
            var px = gpu.Pixels(0, out w, out h);
            if (px is not null) Snaps++;
            return px;
        }

        w = h = 0;
        return null;
    }
}

/// <summary>The display server's connection table and shared screen.</summary>
public sealed class Draw9Server
{
    private readonly List<Draw9Session> _sessions = [];
    private readonly Func<Draw9Target>? _targetFactory;

    public Draw9Server(int width, int height, Func<Draw9Target>? targetFactory = null)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width));
        Width = width;
        Height = height;
        Screen = Draw9MemoryTarget.Create(width, height);
        _targetFactory = targetFactory;
    }

    public int Width { get; }
    public int Height { get; }
    public Draw9MemoryTarget Screen { get; }
    public IReadOnlyList<Draw9Session> Sessions => _sessions;

    public Draw9Session NewSession(string name, bool sharedScreen)
    {
        name ??= "";
        var target = sharedScreen
            ? (Draw9Target)Screen
            : _targetFactory?.Invoke() ?? Draw9MemoryTarget.Create(Width, Height);
        var session = new Draw9Session(name, target) { IsScreen = sharedScreen };
        _sessions.Add(session);
        return session;
    }

    public Draw9Session? Find(string name) =>
        _sessions.Find(s => string.Equals(s.Name, name, StringComparison.Ordinal));

    public bool Remove(Draw9Session session) => _sessions.Remove(session);
}
