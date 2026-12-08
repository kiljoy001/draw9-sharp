using System.Diagnostics;
using Draw9;
using Draw9.Vulkan;

namespace Draw9.Vulkan.Tests;

// docs/PRESENT.md, slice 3.
public sealed class VulkanPresenterTests
{
    private static Draw9Rect R(int a, int b, int c, int d) => new(a, b, c, d);

    private static Draw9Point P(int x, int y) => new(x, y);

    private static bool Required => Environment.GetEnvironmentVariable("DRAW9_REQUIRE_VULKAN") == "1";

    private static Draw9VulkanOffscreen Offscreen()
    {
        if (Draw9VulkanOffscreen.TryCreate(out var target, out string reason))
            return target;
        if (Required)
            Assert.Fail("no Vulkan: " + reason);
        Skip.If(true, "no Vulkan: " + reason);
        throw new UnreachableException();
    }

    // Forwards to both, so a test can see the damage the Vulkan presenter was given.
    private sealed class Tee(IDraw9Presenter a, IDraw9Presenter b) : IDraw9Presenter
    {
        public void Resize(Draw9Surface surface)
        {
            a.Resize(surface);
            b.Resize(surface);
        }

        public void Present(Draw9Surface surface, ReadOnlySpan<uint> pixels, Draw9Rect damage)
        {
            a.Present(surface, pixels, damage);
            b.Present(surface, pixels, damage);
        }

        public void Control(Draw9PresentControl control, int arg)
        {
            a.Control(control, arg);
            b.Control(control, arg);
        }
    }

    // A session's batches: fills, a blend, a line, an ellipse, a resize, a polygon. Returns the
    // session so its screen can be compared with what was presented.
    private static Draw9Session Session(IDraw9Presenter presenter, Action<int>? between = null)
    {
        var server = new Draw9Server(24, 16);
        var session = server.NewSession("s", sharedScreen: false);
        session.AttachPresenter(presenter);
        var batches = new Action<Draw9Buffer>[]
        {
            b =>
            {
                Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 1, R(0, 0, 1, 1), R(0, 0, 1, 1), 0x204080FFu);
                Draw9Codec.EncodeAlloc(b, 2, 0, 0, Draw9Constants.RGBA32, 1, R(0, 0, 1, 1), R(0, 0, 1, 1), 0xF0C01080u);
                Draw9Codec.EncodeDraw(b, 0, 1, 0, R(0, 0, 24, 16), P(0, 0), P(0, 0));
            },
            b => Draw9Codec.EncodeDraw(b, 0, 2, 0, R(3, 2, 11, 9), P(0, 0), P(0, 0)),
            b => Draw9Codec.EncodeLine(b, 0, P(1, 14), P(22, 1), 0, 0, 1, 2, P(0, 0)),
            b => Draw9Codec.EncodeEllipse(b, 0, 2, P(17, 10), 4, 3, 0, P(0, 0), 0, 0),
            b =>
            {
                Draw9Codec.EncodeAlloc(b, 0, 0, 0, Draw9Constants.RGBA32, 0, R(0, 0, 20, 12), R(0, 0, 20, 12), 0x000000FFu);
                Draw9Codec.EncodeDraw(b, 0, 2, 0, R(5, 5, 15, 10), P(0, 0), P(0, 0));
            },
            b => Draw9Codec.EncodeFillPoly(b, 0, new[] { P(2, 2), P(18, 3), P(9, 11) }, 0, 1, P(0, 0)),
        };
        for (int i = 0; i < batches.Length; i++)
        {
            var b = new Draw9Buffer();
            batches[i](b);
            Assert.Equal(0, session.Execute(b.ToArray(), out var error));
            Assert.Null(error);
            between?.Invoke(i);
        }
        return session;
    }

    private static (int W, int H, byte[] Rgba) Screen(Draw9Session session)
    {
        var px = ((Draw9MemoryTarget)session.Target).Pixels(0, out int w, out int h)!;
        var rgba = new byte[w * h * 4];
        for (int i = 0; i < px.Length; i++)
        {
            rgba[i * 4] = (byte)(px[i] >> 24);
            rgba[i * 4 + 1] = (byte)(px[i] >> 16);
            rgba[i * 4 + 2] = (byte)(px[i] >> 8);
            rgba[i * 4 + 3] = (byte)px[i];
        }
        return (w, h, rgba);
    }

    // The reference turn, r quarter turns clockwise, as js/test has it.
    private static (int W, int H, byte[] Rgba) Turn((int W, int H, byte[] Rgba) s, int r)
    {
        int dw = r % 2 == 1 ? s.H : s.W, dh = r % 2 == 1 ? s.W : s.H;
        var o = new byte[dw * dh * 4];
        for (int y = 0; y < s.H; y++)
        for (int x = 0; x < s.W; x++)
        {
            var (dx, dy) = r switch
            {
                1 => (s.H - 1 - y, x),
                2 => (s.W - 1 - x, s.H - 1 - y),
                3 => (y, s.W - 1 - x),
                _ => (x, y),
            };
            Array.Copy(s.Rgba, (y * s.W + x) * 4, o, (dy * dw + dx) * 4, 4);
        }
        return (dw, dh, o);
    }

    [SkippableFact]
    public void V1_ResizeSizesTheTargetAndClearsTheSurface()
    {
        using var target = Offscreen();
        using var p = new Draw9VulkanPresenter(target);
        p.Resize(new Draw9Surface(1, 5, 3, 20, Draw9Constants.RGBA32, 0));
        var shown = target.ReadBack(out int w, out int h);
        Assert.Equal((5, 3), (w, h));
        Assert.All(shown, b => Assert.Equal(0, b));

        p.Control(Draw9PresentControl.Orient, 1);
        p.Resize(new Draw9Surface(2, 6, 4, 24, Draw9Constants.RGBA32, 0));
        target.ReadBack(out w, out h);
        Assert.Equal((4, 6), (w, h));
    }

    [SkippableFact]
    public void V2_APresentUploadsOnlyTheDamage()
    {
        using var target = Offscreen();
        using var p = new Draw9VulkanPresenter(target);
        var rec = new RecordingPresenter();
        Session(new Tee(p, rec));
        long damaged = rec.Calls.Where(c => c.What == RecordingPresenter.Kind.Present)
            .Sum(c => (long)c.Damage.Width * c.Damage.Height * 4);
        Assert.True(damaged > 0);
        Assert.Equal(damaged, p.UploadedBytes);
    }

    [SkippableFact]
    public void V2_APresentForAReplacedSurfaceIsIgnored()
    {
        using var target = Offscreen();
        using var p = new Draw9VulkanPresenter(target);
        p.Resize(new Draw9Surface(2, 4, 4, 16, Draw9Constants.RGBA32, 0));
        var old = new Draw9Surface(1, 4, 4, 16, Draw9Constants.RGBA32, 0);
        p.Present(old, Enumerable.Repeat(0xFFFFFFFFu, 16).ToArray(), R(0, 0, 4, 4));
        Assert.Equal(0, p.UploadedBytes);
        Assert.All(target.ReadBack(out _, out _), b => Assert.Equal(0, b));
    }

    [SkippableFact]
    public void V3_TheTargetShowsExactlyTheSessionsScreen()
    {
        using var target = Offscreen();
        using var p = new Draw9VulkanPresenter(target);
        var want = Screen(Session(p));
        var got = target.ReadBack(out int w, out int h);
        Assert.Equal((want.W, want.H), (w, h));
        Assert.Equal(want.Rgba, got);
    }

    [SkippableTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void V4_OrientationTurnsTheShownSurfaceClockwise(int r)
    {
        using var target = Offscreen();
        using var p = new Draw9VulkanPresenter(target);
        var session = Session(p);
        p.Control(Draw9PresentControl.Orient, r);
        var want = Turn(Screen(session), r);
        var got = target.ReadBack(out int w, out int h);
        Assert.Equal((want.W, want.H), (w, h));
        Assert.Equal(want.Rgba, got);
    }

    [SkippableFact]
    public void V4_BlankShowsBlackWhilePresentsContinue()
    {
        using var target = Offscreen();
        using var p = new Draw9VulkanPresenter(target);
        var session = Session(p, i =>
        {
            if (i == 2) p.Control(Draw9PresentControl.Blank, 1);
        });
        var got = target.ReadBack(out _, out _);
        for (int i = 0; i < got.Length; i += 4)
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, got[i..(i + 4)]);
        p.Control(Draw9PresentControl.Blank, 0);
        Assert.Equal(Screen(session).Rgba, target.ReadBack(out _, out _));
    }

    [SkippableFact]
    public void V4_BrightnessScalesColourAndKeepsAlpha()
    {
        using var target = Offscreen();
        using var p = new Draw9VulkanPresenter(target);
        var session = Session(p);
        p.Control(Draw9PresentControl.Bright, 51);
        var want = Screen(session).Rgba;
        var got = target.ReadBack(out _, out _);
        for (int i = 0; i < want.Length; i++)
        {
            int expect = i % 4 == 3 ? want[i] : (int)Math.Round(want[i] * 51 / 255.0);
            Assert.InRange(got[i], expect - 1, expect + 1);
        }
    }

    [SkippableFact]
    public void V5_EveryPresentAndControlRedrawsOnce()
    {
        using var target = Offscreen();
        using var p = new Draw9VulkanPresenter(target);
        var rec = new RecordingPresenter();
        Session(new Tee(p, rec));
        p.Control(Draw9PresentControl.Bright, 200);
        int expected = rec.Calls.Count(c => c.What != RecordingPresenter.Kind.Resize) + 1;
        // Resize redraws too (V1 shows its cleared surface).
        expected += rec.Calls.Count(c => c.What == RecordingPresenter.Kind.Resize);
        Assert.Equal(expected, p.Frames);
    }

    [SkippableFact]
    public void V5_AWindowPresentsASessionAndAResize()
    {
        // Opt-in: an ordinary run must not open windows on someone's desktop.
        Skip.IfNot(Environment.GetEnvironmentVariable("DRAW9_WINDOW_TESTS") == "1",
            "window tests run only with DRAW9_WINDOW_TESTS=1");
        bool display = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        Skip.IfNot(display, "no display");
        if (!Draw9VulkanWindow.TryCreate("draw9 V5", 24, 16, out var window, out string reason))
        {
            if (Required)
                Assert.Fail("no Vulkan window: " + reason);
            Skip.If(true, "no Vulkan window: " + reason);
        }
        using (window)
        {
            using var p = new Draw9VulkanPresenter(window!);
            Session(p, _ => window!.PumpEvents());
            p.Control(Draw9PresentControl.Orient, 1);
            window!.PumpEvents();
            Assert.True(p.Frames > 0);
            Assert.Equal(p.Frames, window.Presented);
        }
    }

    // The committed SPIR-V is what glslc makes of the committed GLSL.
    [SkippableFact]
    public void Shaders_SpirvIsCurrent()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Draw9.slnx")))
            root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("no repository root");
        string shaders = Path.Combine(root, "Draw9.Vulkan", "Shaders");
        string tmp = Directory.CreateTempSubdirectory("draw9spv").FullName;
        try
        {
            foreach (string source in Directory.GetFiles(shaders).Where(f => f.EndsWith(".vert") || f.EndsWith(".frag")))
            {
                string output = Path.Combine(tmp, Path.GetFileName(source) + ".spv");
                Process? glslc;
                try
                {
                    glslc = Process.Start(new ProcessStartInfo("glslc", ["-O", source, "-o", output])
                    {
                        RedirectStandardError = true,
                    });
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    Skip.If(true, "no glslc");
                    return;
                }
                glslc!.WaitForExit();
                Assert.True(glslc.ExitCode == 0, glslc.StandardError.ReadToEnd());
                Assert.Equal(File.ReadAllBytes(output), File.ReadAllBytes(source + ".spv"));
            }
        }
        finally
        {
            Directory.Delete(tmp, true);
        }
    }
}
