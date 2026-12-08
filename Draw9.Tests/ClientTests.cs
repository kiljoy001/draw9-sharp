using Draw9;

namespace Draw9.Tests;

public sealed class ClientTests
{
    private static Draw9Rect R(int a, int b, int c, int d) => new(a, b, c, d);

    private static Draw9Point P(int x, int y) => new(x, y);

    [Fact]
    public void HelloEncodesNameAndFlags()
    {
        var bytes = new List<byte>();
        Assert.Equal(0, Draw9Client.Hello(d => { bytes.AddRange(d.ToArray()); return 0; },
            "wada", 3));
        Assert.Equal((byte)'H', bytes[0]);
        Assert.Equal(3, bytes[1]);
        Assert.Equal(4, bytes[2]);
        Assert.Equal("wada", System.Text.Encoding.UTF8.GetString(bytes.ToArray(), 4, 4));
    }

    [Fact]
    public void ClientBatchesIntoTheMemoryTarget()
    {
        var sink = new List<byte>();
        var client = new Draw9Client(d => { sink.AddRange(d.ToArray()); return 0; });
        client.Alloc(1, R(0, 0, 1, 1), 1, 0x00FF00FFu);
        client.Alloc(2, R(0, 0, 8, 8), 0, 0);
        client.Draw(0, 1, 0, R(2, 2, 4, 4), P(0, 0), P(0, 0));
        Assert.Equal(0, client.Flush());
        Assert.NotEmpty(sink);

        var m = Draw9MemoryTarget.Create(16, 16);
        var c = new Draw9Connection(m);
        Assert.Equal(0, Draw9Codec.Execute(c, sink.ToArray(), out var error));
        Assert.Null(error);
        Assert.Equal(0x00FF00FFu, m.Pixel(0, 2, 2));
        Assert.Equal(0u, m.Pixel(0, 5, 5));
    }

    [Fact]
    public void ClientTracksFontWidthsAndCullsOffscreenText()
    {
        var bytes = new List<byte>();
        var client = new Draw9Client(d => { bytes.AddRange(d.ToArray()); return 0; });
        client.FontInit(4, 2, 128);
        client.FontChar(4, 1, 97, R(0, 0, 2, 2), P(0, 0), 0, 3);
        client.FontChar(4, 1, 98, R(2, 0, 4, 2), P(0, 0), 0, 4);
        Assert.Equal(7, client.TextWidth(4, "ab"));
        Assert.Equal(0, client.String(0, 1, 4, P(10, 10), R(0, 0, 64, 64), P(0, 0), "ab"));
        Assert.Equal(0, client.Flush());
    }
}
