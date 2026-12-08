using Draw9;

namespace Draw9.Tests;

public sealed class MemoryTargetTests
{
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

    [Fact]
    public void FillAndClip()
    {
        var m = Draw9MemoryTarget.Create(16, 16);
        var b = new Draw9Buffer();
        Alloc1(b, 1, 0x00FF00FF);
        Draw9Codec.EncodeDraw(b, 0, 1, 0, R(2, 3, 5, 6), P(0, 0), P(0, 0));
        Apply(m, b);
        Assert.Equal(0x00FF00FFu, m.Pixel(0, 2, 3));
        Assert.Equal(0x00FF00FFu, m.Pixel(0, 4, 5));
        Assert.Equal(0u, m.Pixel(0, 5, 5));

        b = new Draw9Buffer();
        Alloc1(b, 1, 0xFF0000FFu);
        Draw9Codec.EncodeClip(b, 0, 0, R(0, 0, 2, 2));
        Draw9Codec.EncodeDraw(b, 0, 1, 0, R(0, 0, 4, 4), P(0, 0), P(0, 0));
        Apply(m, b);
        Assert.Equal(0xFF0000FFu, m.Pixel(0, 1, 1));
        Assert.Equal(0u, m.Pixel(0, 2, 2));
    }

    [Fact]
    public void AlphaAndMask()
    {
        var m = Draw9MemoryTarget.Create(16, 16);
        var b = new Draw9Buffer();
        Alloc1(b, 1, 0xFF0000FFu);
        Draw9Codec.EncodeDraw(b, 0, 1, 0, R(0, 0, 8, 8), P(0, 0), P(0, 0));
        Alloc1(b, 2, 0x00FF0080u);
        Draw9Codec.EncodeDraw(b, 0, 2, 0, R(1, 1, 2, 2), P(0, 0), P(0, 0));
        Apply(m, b);
        Assert.Equal(0x7F8000FFu, m.Pixel(0, 1, 1));

        m = Draw9MemoryTarget.Create(16, 16);
        b = new Draw9Buffer();
        Alloc1(b, 1, 0x0000FFFFu);
        Alloc1(b, 2, 0xFFFFFF80u);
        Draw9Codec.EncodeDraw(b, 0, 1, 2, R(0, 0, 1, 1), P(0, 0), P(0, 0));
        Apply(m, b);
        Assert.Equal(0x0000FF80u, m.Pixel(0, 0, 0));
    }

    [Fact]
    public void LineAndPolygon()
    {
        var m = Draw9MemoryTarget.Create(16, 16);
        var b = new Draw9Buffer();
        Alloc1(b, 1, 0xFF0000FFu);
        Draw9Codec.EncodeLine(b, 0, P(0, 0), P(5, 0),
            Draw9Constants.EndSquare, Draw9Constants.EndSquare, 0, 1, P(0, 0));
        Apply(m, b);
        Assert.Equal(0xFF0000FFu, m.Pixel(0, 0, 0));
        Assert.Equal(0xFF0000FFu, m.Pixel(0, 3, 0));
        Assert.Equal(0xFF0000FFu, m.Pixel(0, 5, 0));
        Assert.Equal(0u, m.Pixel(0, 6, 0));

        m = Draw9MemoryTarget.Create(16, 16);
        b = new Draw9Buffer();
        Alloc1(b, 1, 0x00FF00FFu);
        var tri = new[] { P(1, 1), P(8, 1), P(1, 8) };
        Draw9Codec.EncodeFillPoly(b, 0, tri, 1, 1, P(0, 0));
        Apply(m, b);
        Assert.Equal(0x00FF00FFu, m.Pixel(0, 2, 2));
        Assert.Equal(0u, m.Pixel(0, 7, 7));
    }

    [Fact]
    public void Ellipse()
    {
        var m = Draw9MemoryTarget.Create(24, 24);
        var b = new Draw9Buffer();
        Alloc1(b, 1, 0xFFFF00FFu);
        Draw9Codec.EncodeEllipse(b, 0, 1, P(12, 12), 5, 4, 0, P(0, 0), 0, 0);
        Apply(m, b);
        Assert.Equal(0xFFFF00FFu, m.Pixel(0, 12, 12));
        Assert.Equal(0u, m.Pixel(0, 0, 0));
    }

    [Fact]
    public void FontString()
    {
        var m = Draw9MemoryTarget.Create(32, 32);
        var b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 4, 0, 0, Draw9Constants.RGBA32, 0,
            R(0, 0, 8, 8), R(0, 0, 8, 8), 0);
        Draw9Codec.EncodeAlloc(b, 5, 0, 0, Draw9Constants.RGBA32, 0,
            R(0, 0, 4, 4), R(0, 0, 4, 4), 0xFFFFFFFFu);
        Alloc1(b, 6, 0xFFFFFFFFu);
        Draw9Codec.EncodeFont(b, 4, 1, 2);
        Draw9Codec.EncodeFontChar(b, 4, 5, 0, R(0, 0, 2, 2), P(0, 0), 0, 2);
        Draw9Codec.EncodeString(b, 0, 6, 4, P(10, 10), R(0, 0, 32, 32), P(0, 0),
            new ushort[] { 0 });
        Apply(m, b);
        Assert.Equal(0xFFFFFFFFu, m.Pixel(0, 10, 8));
        Assert.Equal(0xFFFFFFFFu, m.Pixel(0, 11, 9));
        Assert.Equal(0u, m.Pixel(0, 12, 8));
    }

    [Fact]
    public void ImageWriteAndSelfCopy()
    {
        var m = Draw9MemoryTarget.Create(8, 8);
        var b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 0,
            R(0, 0, 2, 2), R(0, 0, 2, 2), 0);
        Draw9Codec.EncodeWrite(b, 1, R(0, 0, 2, 2),
            new byte[] { 255, 0, 0, 255, 0, 255, 0, 255,
                0, 0, 255, 255, 255, 255, 255, 255 });
        Apply(m, b);
        Assert.Equal(0xFF0000FFu, m.Pixel(1, 0, 0));
        Assert.Equal(0x00FF00FFu, m.Pixel(1, 1, 0));
        Assert.Equal(0x0000FFFFu, m.Pixel(1, 0, 1));
        Assert.Equal(0xFFFFFFFFu, m.Pixel(1, 1, 1));

        m = Draw9MemoryTarget.Create(16, 16);
        b = new Draw9Buffer();
        Alloc1(b, 1, 0x112233FFu);
        Draw9Codec.EncodeDraw(b, 0, 1, 0, R(0, 0, 4, 1), P(0, 0), P(0, 0));
        Draw9Codec.EncodeDraw(b, 0, 0, 0, R(4, 0, 8, 1), P(0, 0), P(0, 0));
        Apply(m, b);
        Assert.Equal(0x112233FFu, m.Pixel(0, 4, 0));
        Assert.Equal(0x112233FFu, m.Pixel(0, 7, 0));
    }

    [Fact]
    public void TopVisibleAndImageRead()
    {
        var m = Draw9MemoryTarget.Create(4, 4);
        var b = new Draw9Buffer();
        Draw9Codec.EncodeTop(b, 1, new uint[] { 0 });
        Draw9Codec.EncodeVisible(b);
        Apply(m, b);

        m = Draw9MemoryTarget.Create(8, 8);
        b = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(b, 1, 0, 0, Draw9Constants.RGBA32, 0,
            R(0, 0, 2, 2), R(0, 0, 2, 2), 0);
        Draw9Codec.EncodeWrite(b, 1, R(0, 0, 2, 2),
            new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16 });
        Apply(m, b);
        var c = new Draw9Connection(m) { Reply = _ => 0 };
        Assert.Equal(0, Draw9Codec.Execute(c, EncodeRead(1, R(0, 0, 2, 2)), out _));
        Assert.Equal(0x01020304u, m.Pixel(1, 0, 0));
        Assert.Equal(0x0D0E0F10u, m.Pixel(1, 1, 1));

        static byte[] EncodeRead(uint id, Draw9Rect r)
        {
            var b = new Draw9Buffer();
            Draw9Codec.EncodeRead(b, id, r);
            return b.ToArray();
        }
    }
}
