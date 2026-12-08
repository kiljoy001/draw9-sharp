using Draw9;

namespace Draw9.Tests;

// docs/PRESENT.md, slice 1: each test names the requirement it holds the code to.
public sealed class PresentTests
{
    private const int W = 32;
    private const int H = 24;

    private static Draw9Rect R(int a, int b, int c, int d) => new(a, b, c, d);

    private static Draw9Point P(int x, int y) => new(x, y);

    private static void Apply(Draw9MemoryTarget m, Draw9Buffer b)
    {
        var c = new Draw9Connection(m);
        Assert.Equal(0, Draw9Codec.Execute(c, b.ToArray(), out var error));
        Assert.Null(error);
    }

    private static void Alloc1(Draw9Buffer b, uint id, uint color) =>
        Draw9Codec.EncodeAlloc(b, id, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), color);

    // A target with paint sources set up; with take, its construction damage is already taken.
    private static Draw9MemoryTarget Fresh(bool take = true)
    {
        var m = Draw9MemoryTarget.Create(W, H);
        var b = new Draw9Buffer();
        Alloc1(b, 1, 0xFF0000FFu);
        Alloc1(b, 2, 0x00FF0080u);
        Draw9Codec.EncodeAlloc(b, 3, 0, 0, Draw9Constants.RGBA32, 0,
            R(0, 0, 8, 8), R(0, 0, 8, 8), 0x0000FFFFu);
        Apply(m, b);
        if (take) m.TakeDamage(out _);
        return m;
    }

    private static bool Inside(Draw9Rect r, int x, int y) =>
        x >= r.MinX && x < r.MaxX && y >= r.MinY && y < r.MaxY;

    private static Draw9Buffer Command(string name)
    {
        var b = new Draw9Buffer();
        switch (name)
        {
            case "fill":
                Draw9Codec.EncodeDraw(b, 0, 1, 0, R(3, 4, 9, 10), P(0, 0), P(0, 0));
                break;
            case "blend":
                Draw9Codec.EncodeDraw(b, 0, 2, 0, R(5, 2, 12, 7), P(0, 0), P(0, 0));
                break;
            case "copy":
                Draw9Codec.EncodeDraw(b, 0, 3, 0, R(20, 10, 28, 18), P(0, 0), P(0, 0));
                break;
            case "masked":
                Draw9Codec.EncodeDraw(b, 0, 1, 3, R(1, 12, 7, 18), P(0, 0), P(0, 0));
                break;
            case "line":
                Draw9Codec.EncodeLine(b, 0, P(2, 2), P(25, 19), 0, 0, 1, 1, P(0, 0));
                break;
            case "poly":
                Draw9Codec.EncodePoly(b, 0, new[] { P(4, 20), P(14, 3), P(29, 21) },
                    0, 0, 0, 1, P(0, 0));
                break;
            case "fillpoly":
                Draw9Codec.EncodeFillPoly(b, 0, new[] { P(6, 6), P(26, 8), P(16, 22) },
                    0, 1, P(0, 0));
                break;
            case "ellipse":
                Draw9Codec.EncodeEllipse(b, 0, 1, P(16, 12), 9, 6, 1, P(0, 0), 0, 0);
                break;
            case "string":
                Draw9Codec.EncodeAlloc(b, 4, 0, 0, Draw9Constants.RGBA32, 0,
                    R(0, 0, 8, 8), R(0, 0, 8, 8), 0);
                Draw9Codec.EncodeAlloc(b, 5, 0, 0, Draw9Constants.RGBA32, 0,
                    R(0, 0, 4, 4), R(0, 0, 4, 4), 0xFFFFFFFFu);
                Alloc1(b, 6, 0xFFFFFFFFu);
                Draw9Codec.EncodeFont(b, 4, 1, 2);
                Draw9Codec.EncodeFontChar(b, 4, 5, 0, R(0, 0, 2, 2), P(0, 0), 0, 2);
                Draw9Codec.EncodeString(b, 0, 6, 4, P(18, 14), R(0, 0, W, H), P(0, 0),
                    new ushort[] { 0, 0, 0 });
                break;
            case "write":
                Draw9Codec.EncodeWrite(b, 0, R(11, 15, 14, 17),
                    Enumerable.Repeat((byte)0x7F, 3 * 2 * 4).ToArray());
                break;
            default:
                throw new ArgumentException(name);
        }
        return b;
    }

    public static TheoryData<string> Commands() =>
        new() { "fill", "blend", "copy", "masked", "line", "poly", "fillpoly", "ellipse", "string", "write" };

    [Fact]
    public void D1_FirstDamageIsTheWholeScreen()
    {
        var m = Draw9MemoryTarget.Create(W, H);
        Assert.True(m.TakeDamage(out var damage));
        Assert.Equal(R(0, 0, W, H), damage);
    }

    [Fact]
    public void D2_TakingDamageClearsIt()
    {
        var m = Draw9MemoryTarget.Create(W, H);
        Assert.True(m.TakeDamage(out _));
        Assert.False(m.TakeDamage(out _));
    }

    [Theory]
    [MemberData(nameof(Commands))]
    public void D3_EveryChangedPixelIsInsideTheDamage(string command)
    {
        var m = Fresh();
        uint[] before = (uint[])m.Pixels(0, out _, out _)!.Clone();
        Apply(m, Command(command));
        uint[] after = m.Pixels(0, out _, out _)!;

        int changed = 0;
        bool damaged = m.TakeDamage(out var damage);
        for (int y = 0; y < H; y++)
        for (int x = 0; x < W; x++)
        {
            if (before[y * W + x] == after[y * W + x]) continue;
            changed++;
            Assert.True(damaged, $"{command} changed ({x},{y}) but reported no damage");
            Assert.True(Inside(damage, x, y), $"{command} changed ({x},{y}) outside {damage}");
        }
        Assert.True(changed > 0, $"{command} changed nothing, so it tests nothing");
    }

    [Fact]
    public void D4_DrawingOnAnotherImageDoesNotDamageTheScreen()
    {
        var m = Fresh();
        var b = new Draw9Buffer();
        Draw9Codec.EncodeDraw(b, 3, 1, 0, R(0, 0, 8, 8), P(0, 0), P(0, 0));
        Apply(m, b);
        Assert.False(m.TakeDamage(out _));
    }

    [Fact]
    public void D4_TheDOperatorDoesNotDamageTheScreen()
    {
        var m = Fresh();
        var b = new Draw9Buffer();
        Draw9Codec.EncodeOp(b, Draw9Op.D);
        Draw9Codec.EncodeDraw(b, 0, 1, 0, R(0, 0, 8, 8), P(0, 0), P(0, 0));
        Apply(m, b);
        Assert.False(m.TakeDamage(out _));
    }

    // The solid-fill fast path returns before any pixel for D, so blit from an 8x8 image to reach
    // the per-pixel path, where a pixel composed to its old value must add no damage.
    [Fact]
    public void D4_TheDOperatorOnTheGeneralPathDoesNotDamageTheScreen()
    {
        var m = Fresh();
        var b = new Draw9Buffer();
        Draw9Codec.EncodeOp(b, Draw9Op.D);
        Draw9Codec.EncodeDraw(b, 0, 3, 0, R(0, 0, 8, 8), P(0, 0), P(0, 0));
        Apply(m, b);
        Assert.False(m.TakeDamage(out _));
    }

    [Fact]
    public void D4_RedrawingTheSamePixelsDoesNotDamageTheScreen()
    {
        var m = Fresh();
        Apply(m, Command("copy"));
        m.TakeDamage(out _);
        Apply(m, Command("copy"));
        Assert.False(m.TakeDamage(out _));
    }

    [Fact]
    public void D4_ADrawClippedAwayDoesNotDamageTheScreen()
    {
        var m = Fresh();
        var b = new Draw9Buffer();
        Draw9Codec.EncodeClip(b, 0, 0, R(0, 0, 4, 4));
        Draw9Codec.EncodeDraw(b, 0, 1, 0, R(10, 10, 20, 20), P(0, 0), P(0, 0));
        Apply(m, b);
        Assert.False(m.TakeDamage(out _));
    }

    [Fact]
    public void D5_ReallocatingTheScreenDamagesItAllAndAdvancesGen()
    {
        var m = Fresh();
        uint gen = m.Surface.Gen;
        var b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 0, 0, 0, Draw9Constants.RGBA32, 0,
            R(0, 0, 40, 30), R(0, 0, 40, 30), 0);
        Apply(m, b);
        Assert.Equal(gen + 1, m.Surface.Gen);
        Assert.Equal(40, m.Surface.Width);
        Assert.Equal(30, m.Surface.Height);
        Assert.True(m.TakeDamage(out var damage));
        Assert.Equal(R(0, 0, 40, 30), damage);
    }

    [Fact]
    public void D6_DamageNeverLeavesTheScreen()
    {
        var m = Fresh();
        var b = new Draw9Buffer();
        Draw9Codec.EncodeDraw(b, 0, 1, 0, R(-10, -10, W + 10, H + 10), P(0, 0), P(0, 0));
        Draw9Codec.EncodeLine(b, 0, P(-50, 5), P(W + 50, 5), 0, 0, 3, 1, P(0, 0));
        Apply(m, b);
        Assert.True(m.TakeDamage(out var damage));
        Assert.True(damage.MinX >= 0 && damage.MinY >= 0 && damage.MaxX <= W && damage.MaxY <= H,
            $"damage {damage} leaves the {W}x{H} screen");
    }

    [Fact]
    public void Surface_DescribesImageZero()
    {
        var m = Draw9MemoryTarget.Create(W, H);
        Assert.Equal(new Draw9Surface(1, W, H, W * 4, Draw9Constants.RGBA32, 0), m.Surface);
    }

    [Fact]
    public void F1_AFlushPresentsTheDamageOnceAndNothingWithoutDamage()
    {
        var m = Fresh(take: false);
        var rec = new RecordingPresenter();
        var presentation = new Draw9Presentation(m, rec);
        Assert.True(presentation.Flush());
        rec.Calls.Clear();

        Apply(m, Command("fill"));
        Assert.True(presentation.Flush());
        var present = Assert.Single(rec.Calls);
        Assert.Equal(RecordingPresenter.Kind.Present, present.What);
        Assert.True(Inside(present.Damage, 3, 4) && Inside(present.Damage, 8, 9));

        Assert.False(presentation.Flush());
        Assert.Single(rec.Calls);
    }

    [Fact]
    public void F2_TheFirstFlushOfASurfaceResizesBeforePresenting()
    {
        var m = Fresh(take: false);
        var rec = new RecordingPresenter();
        var presentation = new Draw9Presentation(m, rec);
        presentation.Flush();
        Assert.Equal(new[] { RecordingPresenter.Kind.Resize, RecordingPresenter.Kind.Present },
            rec.Calls.Select(c => c.What));
        Assert.Equal(m.Surface, rec.Calls[0].Surface);

        rec.Calls.Clear();
        Apply(m, Command("fill"));
        presentation.Flush();
        Assert.Equal(RecordingPresenter.Kind.Present, Assert.Single(rec.Calls).What);

        rec.Calls.Clear();
        var b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 0, 0, 0, Draw9Constants.RGBA32, 0,
            R(0, 0, 40, 30), R(0, 0, 40, 30), 0);
        Apply(m, b);
        presentation.Flush();
        Assert.Equal(new[] { RecordingPresenter.Kind.Resize, RecordingPresenter.Kind.Present },
            rec.Calls.Select(c => c.What));
        Assert.Equal(40, rec.Calls[0].Surface.Width);
    }

    [Fact]
    public void F3_TheServerFlushesASessionAfterEachGoodBatch()
    {
        var server = new Draw9Server(W, H);
        var session = server.NewSession("s", sharedScreen: false);
        var rec = new RecordingPresenter();
        session.AttachPresenter(rec);
        rec.Calls.Clear();

        var b = new Draw9Buffer();
        Alloc1(b, 1, 0xFF0000FFu);
        Draw9Codec.EncodeDraw(b, 0, 1, 0, R(1, 1, 4, 4), P(0, 0), P(0, 0));
        Assert.Equal(0, session.Execute(b.ToArray(), out _));
        Assert.Contains(rec.Calls, c => c.What == RecordingPresenter.Kind.Present);

        rec.Calls.Clear();
        Assert.NotEqual(0, session.Execute(new byte[] { (byte)'?' }, out var error));
        Assert.NotNull(error);
        Assert.Empty(rec.Calls);
    }

    [Fact]
    public void F5_TheRecordingKeepsACopyOfTheDamagedPixels()
    {
        var m = Fresh(take: false);
        var rec = new RecordingPresenter();
        var presentation = new Draw9Presentation(m, rec);
        presentation.Flush();
        rec.Calls.Clear();

        Apply(m, Command("fill"));
        presentation.Flush();
        var present = Assert.Single(rec.Calls);
        Apply(m, Command("copy"));

        var d = present.Damage;
        Assert.Equal(d.Width * d.Height, present.Pixels.Length);
        Assert.Equal(0xFF0000FFu, present.Pixels[(4 - d.MinY) * d.Width + (3 - d.MinX)]);
    }

    [Fact]
    public void Control_ReachesThePresenter()
    {
        var m = Fresh();
        var rec = new RecordingPresenter();
        var presentation = new Draw9Presentation(m, rec);
        presentation.Control(Draw9PresentControl.Orient, 1);
        var call = Assert.Single(rec.Calls);
        Assert.Equal(RecordingPresenter.Kind.Control, call.What);
        Assert.Equal(Draw9PresentControl.Orient, call.Control);
        Assert.Equal(1, call.Arg);
    }
}
