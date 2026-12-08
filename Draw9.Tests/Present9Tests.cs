using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Draw9;

namespace Draw9.Tests;

// docs/PRESENT.md, slice 4: present9 over 9ring. Each test names the rules it holds the code to.
public sealed class Present9Tests : IDisposable
{
    private const int W = 32;
    private const int H = 24;

    private readonly string _dir = Directory.CreateTempSubdirectory("d9r").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Sock(string name = "present9") => Path.Combine(_dir, name);

    private static Draw9Rect R(int a, int b, int c, int d) => new(a, b, c, d);

    private static Draw9Point P(int x, int y) => new(x, y);

    // ---------- the wire (W1 to W3) ----------

    [Fact]
    public void W1_EnvelopeIsLengthTypeTagPayload_LittleEndian()
    {
        var ms = new MemoryStream();
        Draw9Ring.Write(ms, Draw9Ring.TCtl, 0x0102, [9, 8, 7]);
        Assert.Equal(new byte[] { 10, 0, 0, 0, 148, 0x02, 0x01, 9, 8, 7 }, ms.ToArray());
        ms.Position = 0;
        Assert.True(Draw9Ring.Read(ms, out var type, out var tag, out var payload));
        Assert.Equal((Draw9Ring.TCtl, (ushort)0x0102), (type, tag));
        Assert.Equal(new byte[] { 9, 8, 7 }, payload);
        Assert.False(Draw9Ring.Read(ms, out _, out _, out _)); // end of stream
    }

    [Theory]
    [InlineData(6)]
    [InlineData(32769)]
    public void W1_LengthOutsideBoundsIsRefused(int len)
    {
        var b = new byte[16];
        BitConverter.TryWriteBytes(b, len);
        Assert.False(Draw9Ring.Read(new MemoryStream(b), out _, out _, out _));
        Assert.Throws<ArgumentException>(() =>
            Draw9Ring.Write(new MemoryStream(), Draw9Ring.TDraw, 1, new byte[32768 - 6]));
    }

    [Fact]
    public void W2_SurfDescIsSixtyBytes_AsHarveyLaysItOut()
    {
        var d = new Draw9Ring.SurfDesc(2, 5, 32, 24, 128, Draw9Constants.RGBA32, 1, "d9scr");
        var b = d.Encode();
        Assert.Equal(60, b.Length);
        uint[] words = [2, 5, 32, 24, 128, Draw9Constants.RGBA32, 1];
        for (int i = 0; i < words.Length; i++)
            Assert.Equal(words[i], BitConverter.ToUInt32(b, i * 4));
        Assert.Equal("d9scr"u8.ToArray(), b[28..33]);
        Assert.All(b[33..], x => Assert.Equal(0, x));
        Assert.True(Draw9Ring.SurfDesc.TryDecode(b, out var back));
        Assert.Equal(d, back);
        Assert.False(Draw9Ring.SurfDesc.TryDecode(b.AsSpan(0, 59), out _));
        Assert.Throws<ArgumentException>(() => new Draw9Ring.SurfDesc(1, 0, 1, 1, 4, 0, 0, new string('x', 32)).Encode());
    }

    [Fact]
    public void W2_PresentAndCtlMessages()
    {
        var p = new Draw9Ring.PresentMsg(7, 0, -1, 2, 30, 24, 3);
        var b = p.Encode();
        Assert.Equal(28, b.Length);
        Assert.Equal(-1, BitConverter.ToInt32(b, 8));
        Assert.Equal(3u, BitConverter.ToUInt32(b, 24));
        Assert.True(Draw9Ring.PresentMsg.TryDecode(b, out var pb));
        Assert.Equal(p, pb);
        Assert.False(Draw9Ring.PresentMsg.TryDecode(b.AsSpan(0, 27), out _));

        var c = new Draw9Ring.CtlMsg(2, 3);
        Assert.Equal(new byte[] { 2, 0, 0, 0, 3, 0, 0, 0 }, c.Encode());
        Assert.True(Draw9Ring.CtlMsg.TryDecode(c.Encode(), out var cb));
        Assert.Equal(c, cb);
        Assert.False(Draw9Ring.CtlMsg.TryDecode(new byte[9], out _));
    }

    [Fact]
    public void W3_TypesAreHarveys()
    {
        Assert.Equal(
            new byte[] { 140, 141, 144, 145, 146, 147, 148, 149, 157 },
            new[] { Draw9Ring.TInfo, Draw9Ring.RInfo, Draw9Ring.TPresent, Draw9Ring.RPresent,
                Draw9Ring.TResize, Draw9Ring.RResize, Draw9Ring.TCtl, Draw9Ring.RCtl, Draw9Ring.RError });
    }

    // ---------- segments (G1 to G3) ----------

    [Fact]
    public void G1_MemorySegmentsAreSharedByName()
    {
        var s = new Draw9MemorySegments();
        using var a = s.Create("x", 8);
        a.Write(2, [1, 2, 3]);
        using var b = s.Attach("x")!;
        var got = new byte[8];
        b.Read(0, got);
        Assert.Equal(new byte[] { 0, 0, 1, 2, 3, 0, 0, 0 }, got);
        Assert.Null(s.Attach("y"));
        using var again = s.Create("x", 4); // create again clears and resizes, as #g does
        Assert.Equal(4, s.Attach("x")!.Length);
        Assert.True(s.Remove("x"));
        Assert.Null(s.Attach("x"));
        Assert.False(s.Remove("x"));
    }

    [Fact]
    public void G2_ShmSegmentsAreSharedAcrossStores()
    {
        var one = new Draw9ShmSegments(_dir);
        var two = new Draw9ShmSegments(_dir);
        using var a = one.Create("d9scr", 64);
        Assert.True(File.Exists(Path.Combine(_dir, "draw9.d9scr")));
        using var b = two.Attach("d9scr")!;
        Assert.Equal(64, b.Length);
        a.Write(60, [0xAA, 0xBB, 0xCC, 0xDD]);
        var got = new byte[4];
        b.Read(60, got);
        Assert.Equal(new byte[] { 0xAA, 0xBB, 0xCC, 0xDD }, got);
        Assert.Throws<ArgumentOutOfRangeException>(() => a.Write(62, [1, 2, 3]));
        Assert.Null(two.Attach("none"));
        Assert.Throws<ArgumentException>(() => one.Create("../x", 4));
        Assert.True(one.Remove("d9scr"));
    }

    // ---------- the oracle: through present9 equals presenting directly ----------

    private sealed class Running : IDisposable
    {
        public required Draw9Present9Server Server;
        public required RecordingPresenter Shown;
        public required CancellationTokenSource Stop;
        public required Task Loop;

        public void Dispose()
        {
            Stop.Cancel();
            try { Loop.Wait(5000); } catch (AggregateException) { }
        }
    }

    private static Running Serve(string path, IDraw9SegmentStore segs, int panelW = W, int panelH = H)
    {
        var shown = new RecordingPresenter();
        var server = new Draw9Present9Server(shown, segs, panelW, panelH);
        var stop = new CancellationTokenSource();
        var loop = Draw9Present9.Listen(path, server, stop.Token);
        return new Running { Server = server, Shown = shown, Stop = stop, Loop = loop };
    }

    private static Draw9Session Session(IDraw9Presenter p)
    {
        var s = new Draw9Server(W, H).NewSession("s", sharedScreen: false);
        s.AttachPresenter(p);
        return s;
    }

    private static void Run(Draw9Session s, Action<Draw9Buffer> e)
    {
        var b = new Draw9Buffer();
        e(b);
        Assert.Equal(0, s.Execute(b.ToArray(), out var err));
        Assert.Null(err);
    }

    private static void Sources(Draw9Buffer b)
    {
        Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 1, R(0, 0, 1, 1), R(0, 0, 1, 1), 0xFF2010FFu);
        Draw9Codec.EncodeAlloc(b, 2, 0, 0, Draw9Constants.RGBA32, 1, R(0, 0, 1, 1), R(0, 0, 1, 1), 0x30C04080u);
        Draw9Codec.EncodeAlloc(b, 3, 0, 0, Draw9Constants.RGBA32, 0, R(0, 0, 8, 8), R(0, 0, 8, 8), 0x0000FFFFu);
    }

    // One random step on a session and the presenters' controls; a property step for the oracle.
    private static void Step(Random rng, Draw9Session[] sessions, IDraw9Presenter[] presenters)
    {
        int k = rng.Next(10);
        if (k == 0)
        {
            var c = (Draw9PresentControl)rng.Next(1, 4);
            int arg = c switch { Draw9PresentControl.Blank => rng.Next(2), Draw9PresentControl.Orient => rng.Next(4), _ => rng.Next(256) };
            foreach (var p in presenters) p.Control(c, arg);
            return;
        }
        int x = rng.Next(-4, W), y = rng.Next(-4, H), w = rng.Next(1, 20), h = rng.Next(1, 16);
        uint src = (uint)rng.Next(1, 4);
        var b = new Draw9Buffer();
        switch (k)
        {
            case 1:
            case 2:
            case 3:
                Draw9Codec.EncodeDraw(b, 0, src, 0, R(x, y, x + w, y + h), P(0, 0), P(0, 0));
                break;
            case 4:
            case 5:
                Draw9Codec.EncodeLine(b, 0, P(x, y), P(rng.Next(W), rng.Next(H)), 0, 0, (uint)rng.Next(3), src, P(0, 0));
                break;
            case 6:
                Draw9Codec.EncodeEllipse(b, 0, src, P(x, y), (uint)w, (uint)h, (uint)rng.Next(3), P(0, 0), 0, 0);
                break;
            case 7:
                Draw9Codec.EncodeFillPoly(b, 0, [P(x, y), P(x + w, y + 2), P(x + 3, y + h)], 0, src, P(0, 0));
                break;
            default:
                Draw9Codec.EncodeDraw(b, 2, 1, 0, R(0, 0, 1, 1), P(0, 0), P(0, 0)); // no damage to image 0
                break;
        }
        foreach (var s in sessions)
        {
            Assert.Equal(0, s.Execute(b.ToArray(), out var err));
            Assert.Null(err);
        }
    }

    private static void SameCalls(RecordingPresenter want, RecordingPresenter got)
    {
        Assert.Equal(want.Calls.Count, got.Calls.Count);
        for (int i = 0; i < want.Calls.Count; i++)
        {
            var (a, b) = (want.Calls[i], got.Calls[i]);
            Assert.Equal((a.What, a.Surface, a.Damage, a.Control, a.Arg), (b.What, b.Surface, b.Damage, b.Control, b.Arg));
            Assert.Equal(a.Pixels, b.Pixels);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Oracle_ThroughPresent9EqualsPresentingDirectly(int seed)
    {
        // C1 to C4, S2 to S4, G1: any sequence of batches and controls.
        var segs = new Draw9MemorySegments();
        using var run = Serve(Sock(), segs);
        using var p9 = new Draw9Present9Presenter(() => Draw9Present9.Connect(Sock()), segs);
        var direct = new RecordingPresenter();
        var sessions = new[] { Session(direct), Session(p9) };
        foreach (var s in sessions) Run(s, Sources);
        var rng = new Random(seed);
        for (int i = 0; i < 150; i++)
            Step(rng, sessions, [direct, p9]);
        Assert.Equal(0, p9.Errors);
        SameCalls(direct, run.Shown);
    }

    [Fact]
    public void Oracle_OverShmSegmentsWithSeparateStores()
    {
        // G2: the renderer and the presenter each map the segment from its file.
        using var run = Serve(Sock(), new Draw9ShmSegments(_dir));
        using var p9 = new Draw9Present9Presenter(() => Draw9Present9.Connect(Sock()), new Draw9ShmSegments(_dir));
        var direct = new RecordingPresenter();
        var sessions = new[] { Session(direct), Session(p9) };
        foreach (var s in sessions) Run(s, Sources);
        var rng = new Random(42);
        for (int i = 0; i < 80; i++)
            Step(rng, sessions, [direct, p9]);
        Assert.Equal(0, p9.Errors);
        SameCalls(direct, run.Shown);
    }

    [Fact]
    public void C1_ResizeCreatesTheSegmentAndSendsTheSurface_G3()
    {
        var segs = new Draw9MemorySegments();
        using var run = Serve(Sock(), segs);
        using var p9 = new Draw9Present9Presenter(() => Draw9Present9.Connect(Sock()), segs, "scr7");
        var s = Session(p9);
        Run(s, b =>
        {
            Sources(b);
            Draw9Codec.EncodeDraw(b, 0, 1, 0, R(0, 0, 1, 1), P(0, 0), P(0, 0));
        });
        var seg = segs.Attach("scr7")!;
        Assert.Equal(W * 4 * H, seg.Length);
        var px = new byte[4];
        seg.Read(0, px);
        Assert.Equal(new byte[] { 0xFF, 0x20, 0x10, 0xFF }, px); // R, G, B, A
        var resize = run.Shown.Calls[0];
        Assert.Equal(RecordingPresenter.Kind.Resize, resize.What);
        Assert.Equal(new Draw9Surface(1, W, H, W * 4, Draw9Constants.RGBA32, 0), resize.Surface);
    }

    [Fact]
    public void C2_PresentWritesOnlyTheDamageIntoTheSegment()
    {
        var segs = new Draw9MemorySegments();
        using var run = Serve(Sock(), segs);
        using var p9 = new Draw9Present9Presenter(() => Draw9Present9.Connect(Sock()), segs);
        var s = Session(p9);
        Run(s, Sources);
        var seg = segs.Attach("d9scr")!;
        seg.Write(0, Enumerable.Repeat((byte)0x55, seg.Length).ToArray());
        Run(s, b => Draw9Codec.EncodeDraw(b, 0, 1, 0, R(4, 5, 6, 7), P(0, 0), P(0, 0)));
        var all = new byte[seg.Length];
        seg.Read(0, all);
        for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++)
        {
            bool inside = x >= 4 && x < 6 && y >= 5 && y < 7;
            var px = all.AsSpan((y * W + x) * 4, 4).ToArray();
            Assert.Equal(inside ? new byte[] { 0xFF, 0x20, 0x10, 0xFF } : [0x55, 0x55, 0x55, 0x55], px);
        }
    }

    [Fact]
    public async Task C2_PresentCarriesTheLastOrientation()
    {
        var segs = new Draw9MemorySegments();
        using var listener = RawServer(Sock(), out var accepted);
        using var p9 = new Draw9Present9Presenter(() => Draw9Present9.Connect(Sock()), segs);
        var s = Session(p9);
        var reader = Task.Run(() =>
        {
            using var conn = accepted.Result;
            var presents = new List<Draw9Ring.PresentMsg>();
            while (Draw9Ring.Read(conn, out var type, out var tag, out var payload))
            {
                if (type == Draw9Ring.TPresent && Draw9Ring.PresentMsg.TryDecode(payload, out var pm))
                    presents.Add(pm);
                Draw9Ring.Write(conn, (byte)(type + 1), tag, type == Draw9Ring.TResize ? payload : new byte[4]);
            }
            return presents;
        });
        p9.Control(Draw9PresentControl.Orient, 3);
        Run(s, Sources);
        p9.Dispose();
        var got = await reader;
        Assert.Single(got);
        Assert.Equal(3u, got[0].Rot);
    }

    private static Socket RawServer(string path, out Task<NetworkStream> accepted)
    {
        var l = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        l.Bind(new UnixDomainSocketEndPoint(path));
        l.Listen(1);
        accepted = Task.Run(() => new NetworkStream(l.Accept(), ownsSocket: true));
        return l;
    }

    [Fact]
    public async Task C4_ErrorRepliesAreCountedNotThrown()
    {
        var segs = new Draw9MemorySegments();
        using var listener = RawServer(Sock(), out var accepted);
        using var p9 = new Draw9Present9Presenter(() => Draw9Present9.Connect(Sock()), segs);
        var s = Session(p9);
        var peer = Task.Run(() =>
        {
            using var conn = accepted.Result;
            int n = 0;
            while (Draw9Ring.Read(conn, out _, out var tag, out _))
            {
                // first a reply with the wrong tag, then an error, then good replies
                if (n == 0) Draw9Ring.Write(conn, Draw9Ring.RResize, (ushort)(tag + 1), new byte[4]);
                else if (n == 1) Draw9Ring.Write(conn, Draw9Ring.RError, tag, "nope"u8);
                else Draw9Ring.Write(conn, Draw9Ring.RCtl, tag, new byte[4]);
                n++;
            }
        });
        Run(s, Sources); // TRESIZE gets a wrong tag, TPRESENT an RERROR
        Assert.Equal(2, p9.Errors);
        Assert.Equal("nope", p9.LastError);
        p9.Dispose();
        await peer.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void C5_ARestartedPresent9IsBroughtUpToDate()
    {
        var segs = new Draw9MemorySegments();
        var first = Serve(Sock(), segs);
        using var p9 = new Draw9Present9Presenter(() => Draw9Present9.Connect(Sock()), segs);
        var s = Session(p9);
        Run(s, Sources);
        p9.Control(Draw9PresentControl.Orient, 1);
        p9.Control(Draw9PresentControl.Bright, 128);
        first.Dispose();
        File.Delete(Sock());

        // present9 is gone: the call counts an error, the segment is still updated
        Run(s, b => Draw9Codec.EncodeDraw(b, 0, 1, 0, R(10, 10, 20, 20), P(0, 0), P(0, 0)));
        Assert.True(p9.Errors >= 1);

        using var second = Serve(Sock(), segs);
        Run(s, b => Draw9Codec.EncodeDraw(b, 0, 3, 0, R(0, 0, 2, 2), P(0, 0), P(0, 0)));
        var calls = second.Shown.Calls;
        Assert.Equal(RecordingPresenter.Kind.Resize, calls[0].What);
        Assert.Equal(RecordingPresenter.Kind.Present, calls[1].What);
        Assert.Equal(R(0, 0, W, H), calls[1].Damage);
        var target = (Draw9MemoryTarget)s.Target;
        var whole = target.Pixels(0, out _, out _)!;
        // the whole present shows the surface as it was before the last batch, the lost damage included
        Assert.Equal(0xFF2010FFu, calls[1].Pixels[15 * W + 15]);
        var controls = calls.Where(c => c.What == RecordingPresenter.Kind.Control).Select(c => (c.Control, c.Arg)).ToList();
        Assert.Contains((Draw9PresentControl.Orient, 1), controls);
        Assert.Contains((Draw9PresentControl.Bright, 128), controls);
        Assert.Contains((Draw9PresentControl.Blank, 0), controls);
        var last = calls[^1];
        Assert.Equal((RecordingPresenter.Kind.Present, R(0, 0, 2, 2)), (last.What, last.Damage));
        Assert.Equal(whole[0], last.Pixels[0]);
    }

    // ---------- the server (S1 to S7) ----------

    private static (byte type, byte[] payload) Rpc(Stream c, byte type, ReadOnlySpan<byte> payload, ushort tag = 9)
    {
        Draw9Ring.Write(c, type, tag, payload);
        Assert.True(Draw9Ring.Read(c, out var rtype, out var rtag, out var reply));
        Assert.Equal(tag, rtag);
        return (rtype, reply);
    }

    private static byte[] Desc(uint gen, uint w, uint h, uint stride, uint chan, string seg) =>
        new Draw9Ring.SurfDesc(gen, 0, w, h, stride, chan, 0, seg).Encode();

    [Fact]
    public void S1_InfoDescribesThePanel()
    {
        using var run = Serve(Sock(), new Draw9MemorySegments(), 640, 480);
        using var c = Draw9Present9.Connect(Sock());
        var (t, p) = Rpc(c, Draw9Ring.TInfo, []);
        Assert.Equal(Draw9Ring.RInfo, t);
        Assert.True(Draw9Ring.SurfDesc.TryDecode(p, out var d));
        Assert.Equal((0u, 640u, 480u, 2560u, Draw9Constants.RGBA32, 0u), (d.Gen, d.W, d.H, d.Stride, d.Chan, d.Rot));
        Rpc(c, Draw9Ring.TCtl, new Draw9Ring.CtlMsg(2, 5).Encode()); // masked to 1
        Assert.True(Draw9Ring.SurfDesc.TryDecode(Rpc(c, Draw9Ring.TInfo, []).payload, out d));
        Assert.Equal((480u, 640u, 1u), (d.W, d.H, d.Rot));
    }

    [Fact]
    public void S2_BadSurfacesAreRefusedAndTheCurrentOneKept()
    {
        var segs = new Draw9MemorySegments();
        segs.Create("ok", 4 * 4 * 2).Write(0, [1, 2, 3, 4]);
        segs.Create("small", 10);
        using var run = Serve(Sock(), segs);
        using var c = Draw9Present9.Connect(Sock());
        Assert.Equal(Draw9Ring.RResize, Rpc(c, Draw9Ring.TResize, Desc(1, 4, 2, 16, Draw9Constants.RGBA32, "ok")).type);
        foreach (var bad in new[]
                 {
                     Desc(2, 0, 2, 16, Draw9Constants.RGBA32, "ok"),
                     Desc(2, 4, 2, 15, Draw9Constants.RGBA32, "ok"),
                     Desc(2, 4, 2, 16, 0x68081828, "ok"),
                     Desc(2, 4, 2, 16, Draw9Constants.RGBA32, "none"),
                     Desc(2, 4, 2, 16, Draw9Constants.RGBA32, "small"),
                     Desc(2, 40000, 40000, 160000, Draw9Constants.RGBA32, "ok"),
                 })
            Assert.Equal(Draw9Ring.RError, Rpc(c, Draw9Ring.TResize, bad).type);
        var (t, p) = Rpc(c, Draw9Ring.TPresent, new Draw9Ring.PresentMsg(1, 0, 0, 0, 1, 1, 0).Encode());
        Assert.Equal((Draw9Ring.RPresent, 1u), (t, BitConverter.ToUInt32(p)));
        Assert.Single(run.Shown.Calls, k => k.What == RecordingPresenter.Kind.Resize);
        Assert.Equal(0x01020304u, run.Shown.Calls[^1].Pixels[0]);
    }

    [Fact]
    public void S3_PresentsClampedAndOnlyForTheCurrentGen()
    {
        var segs = new Draw9MemorySegments();
        segs.Create("s", 16 * 4);
        using var run = Serve(Sock(), segs);
        using var c = Draw9Present9.Connect(Sock());
        // before any surface: nothing
        Assert.Equal(0u, BitConverter.ToUInt32(Rpc(c, Draw9Ring.TPresent, new Draw9Ring.PresentMsg(1, 0, 0, 0, 4, 4, 0).Encode()).payload));
        Rpc(c, Draw9Ring.TResize, Desc(3, 4, 4, 16, Draw9Constants.RGBA32, "s"));
        uint Count(Draw9Ring.PresentMsg m) => BitConverter.ToUInt32(Rpc(c, Draw9Ring.TPresent, m.Encode()).payload);
        Assert.Equal(0u, Count(new(2, 0, 0, 0, 4, 4, 0)));      // another gen
        Assert.Equal(0u, Count(new(3, 0, 2, 2, 2, 4, 0)));      // empty
        Assert.Equal(0u, Count(new(3, 0, 9, 9, 12, 12, 0)));    // empty after clamping
        Assert.Equal(1u, Count(new(3, 0, -5, 1, 99, 3, 0)));    // clamped
        var last = run.Shown.Calls[^1];
        Assert.Equal((RecordingPresenter.Kind.Present, R(0, 1, 4, 3)), (last.What, last.Damage));
    }

    [Fact]
    public void S4_ControlsArePassedOnAndUnknownOpsRefused()
    {
        using var run = Serve(Sock(), new Draw9MemorySegments());
        using var c = Draw9Present9.Connect(Sock());
        Assert.Equal(Draw9Ring.RCtl, Rpc(c, Draw9Ring.TCtl, new Draw9Ring.CtlMsg(1, 1).Encode()).type);
        Assert.Equal(Draw9Ring.RCtl, Rpc(c, Draw9Ring.TCtl, new Draw9Ring.CtlMsg(3, 200).Encode()).type);
        var (t, p) = Rpc(c, Draw9Ring.TCtl, new Draw9Ring.CtlMsg(2, 6).Encode());
        Assert.Equal((Draw9Ring.RCtl, 2u), (t, BitConverter.ToUInt32(p)));
        Assert.Equal(Draw9Ring.RError, Rpc(c, Draw9Ring.TCtl, new Draw9Ring.CtlMsg(4, 0).Encode()).type);
        Assert.Equal(Draw9Ring.RError, Rpc(c, Draw9Ring.TCtl, new Draw9Ring.CtlMsg(0, 0).Encode()).type);
        Assert.Equal(
            [(Draw9PresentControl.Blank, 1), (Draw9PresentControl.Bright, 200), (Draw9PresentControl.Orient, 2)],
            run.Shown.Calls.Select(k => (k.Control, k.Arg)));
    }

    [Fact]
    public void S5_BadPayloadsAndTypesAreAnsweredAndBadLengthsEndTheConnection()
    {
        using var run = Serve(Sock(), new Draw9MemorySegments());
        using var c = Draw9Present9.Connect(Sock());
        Assert.Equal(Draw9Ring.RError, Rpc(c, Draw9Ring.TResize, new byte[59]).type);
        Assert.Equal(Draw9Ring.RError, Rpc(c, Draw9Ring.TPresent, new byte[29]).type);
        Assert.Equal(Draw9Ring.RError, Rpc(c, Draw9Ring.TCtl, new byte[7]).type);
        var (t, p) = Rpc(c, 99, []);
        Assert.Equal((Draw9Ring.RError, "unknown op"), (t, Encoding.ASCII.GetString(p)));
        Assert.Equal(Draw9Ring.RInfo, Rpc(c, Draw9Ring.TInfo, []).type); // still going
        c.Write([3, 0, 0, 0, 140, 0, 0]);
        c.ReadTimeout = 5000;
        Assert.Equal(0, c.Read(new byte[1])); // closed
    }

    [Fact]
    public void S6_TheSurfaceOutlivesConnections()
    {
        var segs = new Draw9MemorySegments();
        segs.Create("s", 16);
        using var run = Serve(Sock(), segs);
        using (var c = Draw9Present9.Connect(Sock()))
            Rpc(c, Draw9Ring.TResize, Desc(1, 2, 2, 8, Draw9Constants.RGBA32, "s"));
        using (var c = Draw9Present9.Connect(Sock()))
            Assert.Equal(1u, BitConverter.ToUInt32(Rpc(c, Draw9Ring.TPresent, new Draw9Ring.PresentMsg(1, 0, 0, 0, 2, 2, 0).Encode()).payload));
        Assert.Equal(2, run.Shown.Calls.Count);
    }

    // A stream that reads a fixed input and discards what is written.
    private sealed class Feed(byte[] input) : Stream
    {
        private readonly MemoryStream _in = new(input);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _in.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    [Fact]
    public void S7_NoInputMakesTheServerThrow()
    {
        var segs = new Draw9MemorySegments();
        segs.Create("d9scr", 8 * 8 * 4);
        var shown = new RecordingPresenter();
        var server = new Draw9Present9Server(shown, segs, 8, 8);
        var rng = new Random(7);
        byte[] types = [140, 144, 146, 148, 99, 0, 255];
        for (int i = 0; i < 3000; i++)
        {
            var ms = new MemoryStream();
            int n = rng.Next(1, 6);
            for (int j = 0; j < n; j++)
            {
                byte type = types[rng.Next(types.Length)];
                byte[] payload = rng.Next(3) switch
                {
                    0 => Desc((uint)rng.Next(3), (uint)rng.Next(-1, 10), (uint)rng.Next(-1, 10), (uint)rng.Next(-1, 40),
                        rng.Next(2) == 0 ? Draw9Constants.RGBA32 : (uint)rng.Next(), rng.Next(2) == 0 ? "d9scr" : "x"),
                    1 => new Draw9Ring.PresentMsg((uint)rng.Next(3), 0, rng.Next(int.MinValue, int.MaxValue), rng.Next(-9, 9),
                        rng.Next(int.MinValue, int.MaxValue), rng.Next(-9, 20), (uint)rng.Next()).Encode(),
                    _ => RandomBytes(rng, rng.Next(0, 70)),
                };
                Draw9Ring.Write(ms, type, (ushort)j, payload);
            }
            if (rng.Next(4) == 0) ms.Write(RandomBytes(rng, rng.Next(1, 30))); // raw garbage after
            server.Serve(new Feed(ms.ToArray()));
        }
        foreach (var call in shown.Calls.Where(k => k.What == RecordingPresenter.Kind.Present))
        {
            Assert.InRange(call.Damage.MinX, 0, call.Damage.MaxX - 1);
            Assert.InRange(call.Damage.MaxX, 1, call.Surface.Width);
            Assert.InRange(call.Damage.MinY, 0, call.Damage.MaxY - 1);
            Assert.InRange(call.Damage.MaxY, 1, call.Surface.Height);
        }
    }

    private static byte[] RandomBytes(Random rng, int n)
    {
        var b = new byte[n];
        rng.NextBytes(b);
        return b;
    }

    // ---------- the program's pump (P4) ----------

    [Fact]
    public async Task P4_ThePumpRunsEveryMessageOnTheOwnerThread()
    {
        var ran = new System.Collections.Concurrent.ConcurrentBag<int>();
        var pump = new Draw9Present9Pump((t, p) =>
        {
            ran.Add(Environment.CurrentManagedThreadId);
            return ((byte)(t + 1), p);
        });
        int owner = -1;
        using var stop = new CancellationTokenSource();
        var thread = new Thread(() =>
        {
            owner = Environment.CurrentManagedThreadId;
            while (!stop.IsCancellationRequested)
                pump.RunPending(TimeSpan.FromMilliseconds(5));
        });
        thread.Start();
        var posts = Enumerable.Range(0, 8).Select(i => Task.Run(() => pump.Post(140, [(byte)i]))).ToArray();
        var replies = await Task.WhenAll(posts);
        for (int i = 0; i < replies.Length; i++)
        {
            Assert.Equal(Draw9Ring.RInfo, replies[i].Type);
            Assert.Equal(new[] { (byte)i }, replies[i].Payload);
        }
        stop.Cancel();
        thread.Join();
        Assert.Equal(8, ran.Count);
        Assert.All(ran, id => Assert.Equal(owner, id));
        pump.Close();
        Assert.Equal(Draw9Ring.RError, pump.Post(140, []).Type);
    }

    [Fact]
    public async Task P4_AMessageWaitingAtCloseIsAnsweredWithAnError()
    {
        var pump = new Draw9Present9Pump((t, p) => throw new InvalidOperationException("never runs"));
        var waiting = Task.Run(() => pump.Post(144, new byte[28]));
        while (pump.Pending == 0)
            await Task.Delay(5);
        pump.Close();
        var (type, payload) = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((Draw9Ring.RError, "present9 stopping"), (type, Encoding.ASCII.GetString(payload)));
    }

    [Fact]
    public void S1_TheStartingOrientationIsReported()
    {
        var server = new Draw9Present9Server(new RecordingPresenter(), new Draw9MemorySegments(), 640, 480, orientation: 3);
        var (t, p) = server.Handle(Draw9Ring.TInfo, []);
        Assert.Equal(Draw9Ring.RInfo, t);
        Assert.True(Draw9Ring.SurfDesc.TryDecode(p, out var d));
        Assert.Equal((480u, 640u, 3u), (d.W, d.H, d.Rot));
    }

    // ---------- against Harvey's C (W1 to W3, G3, C2) ----------

    private static string? BuildPeer(string dir, [CallerFilePath] string here = "")
    {
        var harvey = Environment.GetEnvironmentVariable("HARVEY_SRC");
        if (string.IsNullOrEmpty(harvey)) return null;
        var lib = Path.Combine(harvey, "sys", "src", "libdraw9");
        if (!File.Exists(Path.Combine(lib, "draw9ring.c"))) return null;
        var src = Path.Combine(Path.GetDirectoryName(here)!, "Interop", "ring_peer.c");
        var exe = Path.Combine(dir, "ring_peer");
        var psi = new ProcessStartInfo("cc", ["-std=c99", "-D_DEFAULT_SOURCE", "-I", lib, "-o", exe, src,
            Path.Combine(lib, "draw9ring.c"), Path.Combine(lib, "draw9codec.c")]) { RedirectStandardError = true };
        try
        {
            using var cc = Process.Start(psi)!;
            var err = cc.StandardError.ReadToEnd();
            cc.WaitForExit();
            Assert.True(cc.ExitCode == 0, "cc: " + err);
        }
        catch (System.ComponentModel.Win32Exception) { return null; } // no cc
        return exe;
    }

    private static Process Peer(string exe, params string[] args)
    {
        var p = Process.Start(new ProcessStartInfo(exe, args) { RedirectStandardOutput = true })!;
        return p;
    }

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Harvey_Present9PeerShowsTheSurface(int rot)
    {
        var exe = BuildPeer(_dir);
        Skip.If(exe is null, "set HARVEY_SRC to a Harvey checkout, with cc installed");
        int fbw = rot % 2 == 1 ? H : W, fbh = rot % 2 == 1 ? W : H;
        var outFile = Path.Combine(_dir, "panel.bin");
        using var peer = Peer(exe!, "present9", Sock(), _dir, outFile, fbw.ToString(), fbh.ToString());
        Assert.Equal("listening", peer.StandardOutput.ReadLine());
        var p9 = new Draw9Present9Presenter(() => Draw9Present9.Connect(Sock()), new Draw9ShmSegments(_dir));
        var s = Session(p9);
        p9.Control(Draw9PresentControl.Orient, rot);
        Run(s, Sources);
        var rng = new Random(rot);
        for (int i = 0; i < 40; i++)
            Step(rng, [s], []);
        Assert.Equal(0, p9.Errors);
        p9.Dispose();
        Assert.True(peer.WaitForExit(10000));
        Assert.Equal(0, peer.ExitCode);

        var px = ((Draw9MemoryTarget)s.Target).Pixels(0, out _, out _)!;
        var panel = File.ReadAllBytes(outFile);
        for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++)
        {
            var (dx, dy) = rot switch { 1 => (fbw - 1 - y, x), 2 => (fbw - 1 - x, fbh - 1 - y), 3 => (y, fbh - 1 - x), _ => (x, y) };
            uint v = px[y * W + x];
            int o = (dy * fbw + dx) * 4;
            // XRGB32 in memory: B, G, R, X
            Assert.Equal(((byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24), (byte)0xFF),
                (panel[o], panel[o + 1], panel[o + 2], panel[o + 3]));
        }
    }

    [SkippableFact]
    public void Harvey_Draw9dPeerPresentsOnTheServer()
    {
        var exe = BuildPeer(_dir);
        Skip.If(exe is null, "set HARVEY_SRC to a Harvey checkout, with cc installed");
        using var run = Serve(Sock(), new Draw9ShmSegments(_dir), 640, 480);
        using var peer = Peer(exe!, "draw9d", Sock(), _dir);
        var output = peer.StandardOutput.ReadToEnd();
        Assert.True(peer.WaitForExit(10000));
        Assert.Equal(0, peer.ExitCode);
        Assert.Equal($"info 640 480 2560 {Draw9Constants.RGBA32} 0\npresents 1\nrot 2\n", output);
        var calls = run.Shown.Calls;
        Assert.Equal(new Draw9Surface(1, 16, 8, 64, Draw9Constants.RGBA32, 0), calls[0].Surface);
        Assert.Equal(R(0, 0, 16, 8), calls[1].Damage);
        for (int y = 0; y < 8; y++)
        for (int x = 0; x < 16; x++)
            Assert.Equal((uint)(x * 16) << 24 | (uint)(y * 32) << 16 | (uint)(x ^ y) << 8 | 0xFF, calls[1].Pixels[y * 16 + x]);
        Assert.Equal((Draw9PresentControl.Orient, 2), (calls[2].Control, calls[2].Arg));
    }
}
