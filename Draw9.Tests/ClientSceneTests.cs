using Draw9;

namespace Draw9.Tests;

/// <summary>Port of hellatablet/tests/draw9c_test.c: a Wada-like scene
/// built through the client, executed on the memory target, then a second
/// batch that only changes the tile.</summary>
public sealed class ClientSceneTests
{
    private static Draw9Rect R(int a, int b, int c, int d) => new(a, b, c, d);

    private static Draw9Point P(int x, int y) => new(x, y);

    [Fact]
    public void WadaSceneAndSecondBatch()
    {
        var sink = new List<byte>();
        var client = new Draw9Client(d => { sink.AddRange(d.ToArray()); return 0; });
        var m = Draw9MemoryTarget.Create(64, 64);

        Assert.Equal(0, client.Alloc(1, R(0, 0, 1, 1), 1, 0xE9D9B8FF));
        Assert.Equal(0, client.Draw(0, 1, 0, R(0, 0, 64, 64), P(0, 0), P(0, 0)));
        Assert.Equal(0, client.Alloc(2, R(0, 0, 1, 1), 1, 0xB0623AFF));
        Assert.Equal(0, client.Draw(0, 2, 0, R(8, 8, 56, 56), P(0, 0), P(0, 0)));

        Assert.Equal(0, client.Alloc(4, R(0, 0, 8, 8), 0, 0));
        Assert.Equal(0, client.Alloc(5, R(0, 0, 2, 2), 0, 0xFFFFFFFF));
        Assert.Equal(0, client.Alloc(6, R(0, 0, 1, 1), 1, 0xFFFFFFFF));
        Assert.Equal(0, client.FontInit(4, 2, 128));
        Assert.Equal(0, client.FontChar(4, 5, 65, R(0, 0, 2, 2), P(0, 0), 0, 2));
        Assert.Equal(0, client.String(0, 6, 4, P(10, 10), R(0, 0, 64, 64),
            P(0, 0), "A"));
        Assert.Equal(0, client.Flush());
        Run(sink, m);

        Assert.Equal(0xE9D9B8FFu, m.Pixel(0, 0, 0));
        Assert.Equal(0xB0623AFFu, m.Pixel(0, 20, 20));
        Assert.Equal(0xFFFFFFFFu, m.Pixel(0, 10, 8));
        Assert.Equal(0xB0623AFFu, m.Pixel(0, 12, 8));
        Assert.Equal(2, client.TextWidth(4, "A"));

        sink.Clear();
        Assert.Equal(0, client.Alloc(3, R(0, 0, 1, 1), 1, 0x4A6B8AFF));
        Assert.Equal(0, client.Draw(0, 3, 0, R(8, 8, 56, 56), P(0, 0), P(0, 0)));
        Assert.Equal(0, client.String(0, 6, 4, P(10, 10), R(0, 0, 64, 64),
            P(0, 0), "A"));
        Assert.Equal(0, client.Flush());
        Run(sink, m);
        Assert.Equal(0x4A6B8AFFu, m.Pixel(0, 20, 20));
        Assert.Equal(0xFFFFFFFFu, m.Pixel(0, 10, 8));
    }

    private static void Run(List<byte> bytes, Draw9MemoryTarget m)
    {
        Assert.Equal(0, Draw9Codec.Execute(new Draw9Connection(m),
            bytes.ToArray(), out var error));
        Assert.Null(error);
    }
}
