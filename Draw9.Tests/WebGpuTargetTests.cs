using Draw9;

namespace Draw9.Tests;

public sealed class WebGpuTargetTests
{
    private static Draw9Rect R(int a, int b, int c, int d) => new(a, b, c, d);

    private static Draw9Point P(int x, int y) => new(x, y);

    private static void Apply(Draw9Target t, Draw9Buffer b)
    {
        Assert.Equal(0, Draw9Codec.Execute(new Draw9Connection(t), b.ToArray(), out var error));
        Assert.Null(error);
    }

    [Fact]
    public void RectDrawIsQueuedAndMatchesTheCpuReference()
    {
        var gpu = new Draw9WebGpuTarget(16, 16);
        var b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), 0x00FF00FF);
        Draw9Codec.EncodeDraw(b, 0, 1, 0, R(2, 2, 6, 6), P(0, 0), P(0, 0));
        Draw9Codec.EncodeVisible(b);
        Apply(gpu, b);

        var frame = gpu.Drain();
        Assert.True(frame.Visible);
        Assert.False(frame.ScreenFallback);
        var draw = Assert.Single(frame.Draws);
        Assert.Equal(0u, draw.Dst);
        Assert.Equal(1u, draw.Src);
        Assert.Equal(2, draw.DstX);
        Assert.Equal(4, draw.DstW);
        Assert.Equal(Draw9Op.SoverD, draw.Op);
        Assert.Equal(0x00FF00FFu, gpu.Pixel(0, 2, 2));
        Assert.Equal(0x00FF00FFu, gpu.Pixel(0, 5, 5));
        Assert.Empty(gpu.Drain().Draws);
    }

    [Fact]
    public void LineAndTextFallBackToUploadingTheCpuResult()
    {
        var gpu = new Draw9WebGpuTarget(32, 32);
        var b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), 0xFF0000FF);
        Draw9Codec.EncodeLine(b, 0, P(0, 0), P(8, 0),
            Draw9Constants.EndSquare, Draw9Constants.EndSquare, 0, 1, P(0, 0));
        Apply(gpu, b);
        var frame = gpu.Drain();
        Assert.True(frame.ScreenFallback);
        Assert.Contains(frame.Uploads, u => u.Id == 0 && u.Width == 32);
        Assert.Equal(0xFF0000FFu, gpu.Pixel(0, 4, 0));

        b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 4, 0, 0, Draw9Constants.RGBA32, 0,
            R(0, 0, 8, 8), R(0, 0, 8, 8), 0);
        Draw9Codec.EncodeAlloc(b, 5, 0, 0, Draw9Constants.RGBA32, 0,
            R(0, 0, 2, 2), R(0, 0, 2, 2), 0xFFFFFFFF);
        Draw9Codec.EncodeAlloc(b, 6, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), 0xFFFFFFFF);
        Draw9Codec.EncodeFont(b, 4, 1, 2);
        Draw9Codec.EncodeFontChar(b, 4, 5, 0, R(0, 0, 2, 2), P(0, 0), 0, 2);
        Draw9Codec.EncodeString(b, 0, 6, 4, P(10, 10), R(0, 0, 32, 32),
            P(0, 0), new ushort[] { 0 });
        Apply(gpu, b);
        frame = gpu.Drain();
        Assert.True(frame.ScreenFallback);
        Assert.Equal(0xFFFFFFFFu, gpu.Pixel(0, 10, 8));
    }

    [Fact]
    public void ScreenRepaintUploadsOnlyChangedTiles()
    {
        var gpu = new Draw9WebGpuTarget(64, 64);
        var b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), 0x102030FF);
        Draw9Codec.EncodeDraw(b, 0, 1, 0, R(0, 0, 64, 64), P(0, 0), P(0, 0));
        Apply(gpu, b);
        var first = gpu.Drain();
        var full = Assert.Single(first.Uploads, u => u.Id == 0);
        Assert.Equal(64, full.W);
        Assert.Equal(64, full.H);

        b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), 0xFFFFFFFF);
        Draw9Codec.EncodeLine(b, 0, P(40, 40), P(48, 40),
            Draw9Constants.EndSquare, Draw9Constants.EndSquare, 0, 1, P(0, 0));
        Apply(gpu, b);
        var frame = gpu.Drain();
        Assert.True(frame.ScreenFallback);
        var uploads = frame.Uploads.Where(u => u.Id == 0).ToArray();
        Assert.NotEmpty(uploads);
        Assert.All(uploads, u =>
        {
            Assert.True(u.W < 64, $"upload width {u.W} covers the screen");
            Assert.True(u.H <= 16, $"upload height {u.H} exceeds one tile row");
            Assert.True(u.X >= 32, $"upload x {u.X} is outside the changed area");
        });
    }

    [Fact]
    public void UnsupportedDrawOpFallsBackInsteadOfDrawingWrongPixels()
    {
        var gpu = new Draw9WebGpuTarget(8, 8);
        var b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), 0x00FF00FF);
        Draw9Codec.EncodeOp(b, Draw9Op.D);
        Draw9Codec.EncodeDraw(b, 0, 1, 0, R(0, 0, 8, 8), P(0, 0), P(0, 0));
        Apply(gpu, b);
        var frame = gpu.Drain();
        Assert.True(frame.ScreenFallback);
        Assert.Empty(frame.Draws);
        Assert.Equal(0u, gpu.Pixel(0, 1, 1));
    }

    [Fact]
    public void ImageWriteBecomesAnUploadWithRgbaBytes()
    {
        var gpu = new Draw9WebGpuTarget(4, 4);
        var b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 0,
            R(0, 0, 2, 2), R(0, 0, 2, 2), 0);
        Draw9Codec.EncodeWrite(b, 1, R(0, 0, 2, 2),
            new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 });
        Apply(gpu, b);
        var frame = gpu.Drain();
        var upload = Assert.Single(frame.Uploads, u => u.Id == 1);
        Assert.Equal(1u, upload.Id);
        Assert.Equal(2, upload.Width);
        Assert.Equal(16, upload.Rgba.Length);
        Assert.Equal(0x01020304u, gpu.Pixel(1, 0, 0));
        Assert.Equal(0x0D0E0F10u, gpu.Pixel(1, 1, 1));
    }
}
