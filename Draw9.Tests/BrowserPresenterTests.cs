using System.Text.Json;
using Draw9;

namespace Draw9.Tests;

// docs/PRESENT.md, slice 2, the .NET half.
public sealed class BrowserPresenterTests
{
    private static Draw9Rect R(int a, int b, int c, int d) => new(a, b, c, d);

    private static Draw9Point P(int x, int y) => new(x, y);

    private sealed class Sink : IDraw9BrowserSink
    {
        public List<object> Calls { get; } = [];

        public void Resize(uint gen, int width, int height) =>
            Calls.Add(new { op = "resize", gen, w = width, h = height });

        public void Band(uint gen, int x, int y, int width, int height, byte[] rgba) =>
            Calls.Add(new { op = "band", gen, x, y, w = width, h = height, rgba = Convert.ToBase64String(rgba) });

        public void Control(int control, int arg) =>
            Calls.Add(new { op = "control", c = control, arg });
    }

    private sealed class Raw : IDraw9BrowserSink
    {
        public (uint Gen, int W, int H)? Resized;
        public (uint Gen, int X, int Y, int W, int H, byte[] Rgba)? Banded;
        public (int C, int Arg)? Controlled;

        public void Resize(uint gen, int width, int height) => Resized = (gen, width, height);

        public void Band(uint gen, int x, int y, int width, int height, byte[] rgba) =>
            Banded = (gen, x, y, width, height, rgba);

        public void Control(int control, int arg) => Controlled = (control, arg);
    }

    [Fact]
    public void B1_ResizeForwardsTheGenerationAndSize()
    {
        var raw = new Raw();
        new Draw9BrowserPresenter(raw).Resize(new Draw9Surface(3, 40, 30, 160, Draw9Constants.RGBA32, 0));
        Assert.Equal((3u, 40, 30), raw.Resized);
    }

    [Fact]
    public void B2_PresentSendsOnlyTheDamageAsPackedRgbaBytes()
    {
        var raw = new Raw();
        var surface = new Draw9Surface(1, 4, 3, 16, Draw9Constants.RGBA32, 0);
        var pixels = new uint[12];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = 0x10203040u + (uint)i;
        new Draw9BrowserPresenter(raw).Present(surface, pixels, R(1, 1, 3, 3));

        var (gen, x, y, w, h, rgba) = raw.Banded!.Value;
        Assert.Equal((1u, 1, 1, 2, 2), (gen, x, y, w, h));
        Assert.Equal(new byte[]
        {
            0x10, 0x20, 0x30, 0x45, 0x10, 0x20, 0x30, 0x46,
            0x10, 0x20, 0x30, 0x49, 0x10, 0x20, 0x30, 0x4A,
        }, rgba);
    }

    [Fact]
    public void B3_ControlIsForwarded()
    {
        var raw = new Raw();
        new Draw9BrowserPresenter(raw).Control(Draw9PresentControl.Bright, 128);
        Assert.Equal((3, 128), raw.Controlled);
    }

    // The bands a real session sends, and the surface they must build, for js/test (J3). Set
    // UPDATE_FIXTURES=1 to rewrite the fixture after an intended change.
    [Fact]
    public void Fixture_RecordsARealSessionsBandsAndIsCurrent()
    {
        var server = new Draw9Server(24, 16);
        var session = server.NewSession("s", sharedScreen: false);
        var sink = new Sink();
        session.AttachPresenter(new Draw9BrowserPresenter(sink));

        void Run(Action<Draw9Buffer> encode)
        {
            var b = new Draw9Buffer();
            encode(b);
            Assert.Equal(0, session.Execute(b.ToArray(), out var error));
            Assert.Null(error);
        }

        Run(b =>
        {
            Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 1, R(0, 0, 1, 1), R(0, 0, 1, 1), 0x204080FFu);
            Draw9Codec.EncodeAlloc(b, 2, 0, 0, Draw9Constants.RGBA32, 1, R(0, 0, 1, 1), R(0, 0, 1, 1), 0xF0C01080u);
            Draw9Codec.EncodeDraw(b, 0, 1, 0, R(0, 0, 24, 16), P(0, 0), P(0, 0));
        });
        Run(b => Draw9Codec.EncodeDraw(b, 0, 2, 0, R(3, 2, 11, 9), P(0, 0), P(0, 0)));
        Run(b => Draw9Codec.EncodeLine(b, 0, P(1, 14), P(22, 1), 0, 0, 1, 2, P(0, 0)));
        Run(b => Draw9Codec.EncodeEllipse(b, 0, 2, P(17, 10), 4, 3, 0, P(0, 0), 0, 0));
        // a resize: image 0 again, at a new size, so the next band belongs to a new generation
        Run(b =>
        {
            Draw9Codec.EncodeAlloc(b, 0, 0, 0, Draw9Constants.RGBA32, 0, R(0, 0, 20, 12), R(0, 0, 20, 12), 0x000000FFu);
            Draw9Codec.EncodeDraw(b, 0, 2, 0, R(5, 5, 15, 10), P(0, 0), P(0, 0));
        });
        Run(b => Draw9Codec.EncodeFillPoly(b, 0, new[] { P(2, 2), P(18, 3), P(9, 11) }, 0, 1, P(0, 0)));

        var screen = ((Draw9MemoryTarget)session.Target).Pixels(0, out int w, out int h)!;
        var expect = new byte[w * h * 4];
        for (int i = 0; i < screen.Length; i++)
        {
            expect[i * 4] = (byte)(screen[i] >> 24);
            expect[i * 4 + 1] = (byte)(screen[i] >> 16);
            expect[i * 4 + 2] = (byte)(screen[i] >> 8);
            expect[i * 4 + 3] = (byte)screen[i];
        }
        string json = JsonSerializer.Serialize(new
        {
            calls = sink.Calls,
            expect = new { w, h, rgba = Convert.ToBase64String(expect) },
        }, new JsonSerializerOptions { WriteIndented = true }) + "\n";

        string path = Path.Combine(RepositoryRoot(), "js", "test", "fixtures", "bands.json");
        if (Environment.GetEnvironmentVariable("UPDATE_FIXTURES") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, json);
        }
        Assert.True(File.Exists(path), $"{path} is missing; run with UPDATE_FIXTURES=1");
        Assert.Equal(json, File.ReadAllText(path));
        Assert.Contains(sink.Calls, c => c.ToString()!.Contains("gen = 2"));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Draw9.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
