using System.Diagnostics;
using System.Net.Sockets;
using Draw9;
using Draw9.Present9;

namespace Draw9.Vulkan.Tests;

// docs/PRESENT.md, slice 4: the present9 program (P1 to P5).
public sealed class Present9ProgramTests : IDisposable
{
    private const int W = 32;
    private const int H = 24;

    private readonly string _dir = Directory.CreateTempSubdirectory("p9").FullName;

    private readonly List<Process> _started = [];

    // A failed test leaves no present9 running.
    public void Dispose()
    {
        foreach (var p in _started)
        {
            try
            {
                if (!p.HasExited)
                {
                    p.Kill();
                    p.WaitForExit(5000);
                }
            }
            catch (InvalidOperationException)
            {
            }
            p.Dispose();
        }
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Sock => Path.Combine(_dir, "present9");

    private static bool Required => Environment.GetEnvironmentVariable("DRAW9_REQUIRE_VULKAN") == "1";

    private static Draw9Rect R(int a, int b, int c, int d) => new(a, b, c, d);

    private static Draw9Point P(int x, int y) => new(x, y);

    // ---------- options ----------

    [Fact]
    public void Options_DefaultsAreHarveys()
    {
        var o = Present9Options.Parse([], out var error)!;
        Assert.Null(error);
        Assert.EndsWith(Path.Combine("draw9", "present9"), o.Socket);
        Assert.Equal((1024, 768, 0, false, (string?)null, "/dev/shm"), (o.Width, o.Height, o.Rot, o.Mock, o.Output, o.SegmentDir));
    }

    [Fact]
    public void Options_EveryFlag()
    {
        var o = Present9Options.Parse(["-m", "32x24", "-r", "3", "-s", "/x/s", "-o", "/x/o", "-d", "/x/d"], out var error)!;
        Assert.Null(error);
        Assert.Equal(new Present9Options("/x/s", 32, 24, 3, true, "/x/o", "/x/d"), o);
    }

    [Theory]
    [InlineData("-m")]
    [InlineData("-m", "32")]
    [InlineData("-m", "0x5")]
    [InlineData("-m", "5x-1")]
    [InlineData("-r", "4")]
    [InlineData("-r", "x")]
    [InlineData("-o", "file")]
    [InlineData("-s")]
    [InlineData("-q")]
    [InlineData("extra")]
    public void Options_UsageErrors(params string[] args)
    {
        Assert.Null(Present9Options.Parse(args, out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    // ---------- the program, run as a process ----------

    private Process Start(params string[] args)
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "present9.dll");
        var psi = new ProcessStartInfo("dotnet", [dll, .. args])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment.Remove("DRAW9_WINDOW_TESTS");
        var p = Process.Start(psi)!;
        _started.Add(p);
        return p;
    }

    // Waits for the listening line; skips when the program found no Vulkan device.
    private static string Listening(Process p)
    {
        var line = p.StandardOutput.ReadLine();
        if (line is null)
        {
            p.WaitForExit(10000);
            var err = p.StandardError.ReadToEnd();
            if (p.ExitCode == 2 && err.Contains("no Vulkan") && !Required)
                Skip.If(true, err.Trim());
            Assert.Fail($"present9 exited {p.ExitCode}: {err}");
        }
        return line!;
    }

    private static void Terminate(Process p)
    {
        using var kill = Process.Start("kill", ["-TERM", p.Id.ToString()])!;
        kill.WaitForExit();
        Assert.True(p.WaitForExit(10000), "present9 did not stop on SIGTERM");
    }

    private static Draw9Session Session(IDraw9Presenter presenter)
    {
        var s = new Draw9Server(W, H).NewSession("s", sharedScreen: false);
        s.AttachPresenter(presenter);
        return s;
    }

    private static void Draw(Draw9Session s)
    {
        void Run(Action<Draw9Buffer> e)
        {
            var b = new Draw9Buffer();
            e(b);
            Assert.Equal(0, s.Execute(b.ToArray(), out var err));
            Assert.Null(err);
        }

        Run(b =>
        {
            Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 1, R(0, 0, 1, 1), R(0, 0, 1, 1), 0x204080FFu);
            Draw9Codec.EncodeAlloc(b, 2, 0, 0, Draw9Constants.RGBA32, 1, R(0, 0, 1, 1), R(0, 0, 1, 1), 0xF0C010FFu);
            Draw9Codec.EncodeDraw(b, 0, 1, 0, R(0, 0, W, H), P(0, 0), P(0, 0));
        });
        Run(b => Draw9Codec.EncodeDraw(b, 0, 2, 0, R(3, 2, 14, 9), P(0, 0), P(0, 0)));
        Run(b => Draw9Codec.EncodeLine(b, 0, P(1, 22), P(30, 1), 0, 0, 1, 2, P(0, 0)));
        Run(b => Draw9Codec.EncodeEllipse(b, 0, 2, P(22, 14), 6, 5, 1, P(0, 0), 0, 0));
    }

    // Image 0 turned r quarter turns clockwise, as R, G, B, A bytes.
    private static byte[] Turned(Draw9Session s, int rot)
    {
        var px = ((Draw9MemoryTarget)s.Target).Pixels(0, out int w, out int h)!;
        int dw = rot % 2 == 1 ? h : w, dh = rot % 2 == 1 ? w : h;
        var shown = new byte[dw * dh * 4];
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            var (dx, dy) = rot switch { 1 => (h - 1 - y, x), 2 => (w - 1 - x, h - 1 - y), 3 => (y, w - 1 - x), _ => (x, y) };
            uint v = px[y * w + x];
            int o = (dy * dw + dx) * 4;
            (shown[o], shown[o + 1], shown[o + 2], shown[o + 3]) = ((byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v);
        }
        return shown;
    }

    [SkippableTheory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void P2_P3_P5_MockPresent9ShowsWhatASessionPresents(int rot)
    {
        var output = Path.Combine(_dir, "shown.rgba");
        var p = Start("-m", $"{W}x{H}", "-r", rot.ToString(), "-s", Sock, "-d", _dir, "-o", output);
        Assert.Equal($"present9: listening on {Sock} ({W}x{H} rot={rot} mock)", Listening(p));

        using (var c = Draw9Present9.Connect(Sock))
        {
            Draw9Ring.Write(c, Draw9Ring.TInfo, 1, []);
            Assert.True(Draw9Ring.Read(c, out var t, out _, out var info));
            Assert.Equal(Draw9Ring.RInfo, t);
            Assert.True(Draw9Ring.SurfDesc.TryDecode(info, out var d));
            Assert.Equal(rot % 2 == 1 ? ((uint)H, (uint)W) : ((uint)W, (uint)H), (d.W, d.H));
            Assert.Equal((uint)rot, d.Rot);
        }

        var p9 = new Draw9Present9Presenter(() => Draw9Present9.Connect(Sock), new Draw9ShmSegments(_dir));
        var s = Session(p9);
        Draw(s);
        Assert.Equal(0, p9.Errors);
        p9.Dispose();

        Terminate(p);
        Assert.Equal(0, p.ExitCode);
        Assert.False(File.Exists(Sock));
        Assert.Equal(Turned(s, rot), File.ReadAllBytes(output));
    }

    [SkippableFact]
    public void P5_ALiveSocketIsNotTakenOverAndAStaleOneIsReplaced()
    {
        // a stale socket: a present9 killed outright leaves its socket behind
        {
            var dead = Start("-m", "8x8", "-s", Sock, "-d", _dir);
            Assert.StartsWith("present9: listening on", Listening(dead));
            using var kill = Process.Start("kill", ["-KILL", dead.Id.ToString()])!;
            kill.WaitForExit();
            Assert.True(dead.WaitForExit(10000));
        }
        Assert.True(File.Exists(Sock));

        var first = Start("-m", "8x8", "-s", Sock, "-d", _dir);
        Assert.StartsWith("present9: listening on", Listening(first));

        var second = Start("-m", "8x8", "-s", Sock, "-d", _dir);
        Assert.True(second.WaitForExit(10000));
        Assert.Equal(2, second.ExitCode);
        Assert.Contains("already listening", second.StandardError.ReadToEnd());

        using (var c = Draw9Present9.Connect(Sock)) // the first still serves
        {
            Draw9Ring.Write(c, Draw9Ring.TInfo, 1, []);
            Assert.True(Draw9Ring.Read(c, out var t, out _, out _));
            Assert.Equal(Draw9Ring.RInfo, t);
        }
        Terminate(first);
        Assert.Equal(0, first.ExitCode);
    }

    [Fact]
    public void P5_ARegularFileAtTheSocketPathIsLeftAlone()
    {
        File.WriteAllText(Sock, "not a socket");
        var p = Start("-m", "8x8", "-s", Sock, "-d", _dir);
        Assert.True(p.WaitForExit(10000));
        Assert.Equal(2, p.ExitCode);
        Assert.Equal("not a socket", File.ReadAllText(Sock));
    }

    [Fact]
    public void P5_UsageErrorsExitOne()
    {
        var p = Start("-r", "9");
        Assert.True(p.WaitForExit(10000));
        Assert.Equal(1, p.ExitCode);
        Assert.Contains("usage: present9", p.StandardError.ReadToEnd());
    }

    [SkippableFact]
    public void P1_WindowedPresent9ShowsASession()
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("DRAW9_WINDOW_TESTS") == "1", "window tests run only with DRAW9_WINDOW_TESTS=1");
        Skip.If(Environment.GetEnvironmentVariable("DISPLAY") is null && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is null, "no display");
        var p = Start("-s", Sock, "-d", _dir);
        Assert.Equal($"present9: listening on {Sock} (1024x768 rot=0)", Listening(p));
        var p9 = new Draw9Present9Presenter(() => Draw9Present9.Connect(Sock), new Draw9ShmSegments(_dir));
        var s = Session(p9);
        Draw(s);
        p9.Control(Draw9PresentControl.Orient, 1);
        Assert.Equal(0, p9.Errors);
        p9.Dispose();
        Terminate(p);
        Assert.Equal(0, p.ExitCode);
    }
}
