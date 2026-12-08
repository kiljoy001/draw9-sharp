using Draw9;

namespace Draw9.Tests;

public sealed class ServerTests
{
    private static Draw9Rect R(int a, int b, int c, int d) => new(a, b, c, d);

    [Fact]
    public void PrivateSessionKeepsItsOwnImageNamespace()
    {
        var server = new Draw9Server(32, 24);
        var a = server.NewSession("a", false);
        var b = server.NewSession("b", false);

        var batch = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(batch, 1, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), 0xFF0000FFu);
        Draw9Codec.EncodeDraw(batch, 0, 1, 0, R(0, 0, 4, 4), new Draw9Point(0, 0),
            new Draw9Point(0, 0));
        Assert.Equal(0, a.Execute(batch.ToArray(), out var error));
        Assert.Null(error);
        Assert.Equal(0xFF0000FFu, a.Snapshot(out _, out _)![0]);
        Assert.Equal(0u, b.Snapshot(out _, out _)![0]);
    }

    [Fact]
    public void SharedSessionDrawsOnTheScreen()
    {
        var server = new Draw9Server(16, 16);
        var client = server.NewSession("wm", true);
        var batch = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(batch, 1, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), 0x00FF00FFu);
        Draw9Codec.EncodeDraw(batch, 0, 1, 0, R(2, 2, 5, 5), new Draw9Point(0, 0),
            new Draw9Point(0, 0));
        Assert.Equal(0, client.Execute(batch.ToArray(), out _));
        Assert.Equal(0x00FF00FFu, server.Screen.Pixel(0, 2, 2));
        Assert.Equal(0x00FF00FFu, server.Screen.Pixel(0, 4, 4));
    }

    [Fact]
    public void ReadReplyAndMouseAreQueued()
    {
        var server = new Draw9Server(8, 8);
        var client = server.NewSession("p", false);
        var batch = new Draw9Buffer();
        Draw9Codec.EncodeRead(batch, 0, R(0, 0, 1, 1));
        Assert.Equal(0, client.Execute(batch.ToArray(), out _));
        Assert.True(client.TryTakeReply(out var reply));
        Assert.NotNull(reply);
        Assert.Equal((byte)Draw9Command.ReadReply, reply![0]);
        client.PostMouse("down 1 2\n");
        Assert.True(client.TryTakeMouse(out var line));
        Assert.Equal("down 1 2\n", line);
    }
}
