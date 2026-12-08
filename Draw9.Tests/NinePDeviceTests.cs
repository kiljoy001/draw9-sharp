using System.Text;
using Draw9;
using Draw9.NineP;
using NinePSharp.Client;

namespace Draw9.Tests;

public sealed class NinePDeviceTests
{
    private static Draw9Rect R(int a, int b, int c, int d) => new(a, b, c, d);

    private static Draw9Point P(int x, int y) => new(x, y);

    private static async Task<uint> AttachAsync(NinePClient client)
    {
        await client.VersionAsync(65536, "9P2000");
        uint root = client.GetNextFid();
        await client.AttachAsync(root, NinePSharp.Constants.NinePConstants.NoFid,
            "glenda", "/");
        return root;
    }

    private static async Task<byte[]> ReadFileAsync(NinePClient client, uint root, string path)
    {
        uint fid = client.GetNextFid();
        var comps = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var walk = await client.WalkAsync(root, fid, comps);
        Assert.Equal(comps.Length, walk.Wqid.Length);
        await client.OpenAsync(fid, 0);
        using var data = new MemoryStream();
        ulong offset = 0;
        while (true)
        {
            var read = await client.ReadAsync(fid, offset, 8192);
            if (read.Count == 0) break;
            data.Write(read.Data.Span);
            offset += read.Count;
        }
        await client.ClunkAsync(fid);
        return data.ToArray();
    }

    private static async Task<byte[]> ReadHandleAsync(NinePClient client, uint fid, uint count)
    {
        var read = await client.ReadAsync(fid, 0, count);
        return read.Data.ToArray();
    }

    private static async Task<uint> OpenPathAsync(NinePClient client, uint root, string path, byte mode)
    {
        uint fid = client.GetNextFid();
        var comps = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var walk = await client.WalkAsync(root, fid, comps);
        Assert.Equal(comps.Length, walk.Wqid.Length);
        await client.OpenAsync(fid, mode);
        return fid;
    }

    [Fact]
    public async Task NewReturnsGeometryAndDataAcceptsDrawBatch()
    {
        var device = new Draw9Device(64, 48);
        var (clientStream, serverStream) = DuplexPipeStream.CreatePair();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = new NinePFileServer(serverStream, device.Root);
        var serverTask = server.RunAsync(cancellation.Token);

        var client = new NinePClient(clientStream);
        uint root = await AttachAsync(client);

        uint newFid = await OpenPathAsync(client, root, "/draw/new", 0);
        var geometry = Encoding.UTF8.GetString(await ReadHandleAsync(client, newFid, 128));
        var tokens = geometry.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(8, tokens.Length);
        Assert.Equal("64", tokens[6]);
        Assert.Equal("48", tokens[7]);
        uint id = uint.Parse(tokens[0]);

        var batch = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(batch, 1, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), 0xFF0000FFu);
        Draw9Codec.EncodeDraw(batch, 0, 1, 0, R(2, 3, 5, 6), P(0, 0), P(0, 0));

        uint dataFid = await OpenPathAsync(client, root, $"/draw/{id}/data", 1);
        var write = await client.WriteAsync(dataFid, 0, batch.ToArray());
        Assert.Equal((uint)batch.Length, write.Count);

        var session = device.Sessions[id];
        Assert.Equal(0xFF0000FFu, session.Snapshot(out _, out _)![3 * 64 + 2]);

        await client.ClunkAsync(dataFid);
        await client.ClunkAsync(newFid);
        await cancellation.CancelAsync();
        await serverTask;
    }

    // docs/PRESENT.md F3 and F4: a presenter attached when the session opens is flushed after a
    // batch written to /draw/<id>/data, and FrameReady still fires.
    [Fact]
    public async Task DataWritePresentsAndStillRaisesFrameReady()
    {
        var device = new Draw9Device(32, 32);
        var rec = new RecordingPresenter();
        device.SessionOpened += s => s.AttachPresenter(rec);
        int frames = 0;
        device.FrameReady += _ => frames++;
        var (clientStream, serverStream) = DuplexPipeStream.CreatePair();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = new NinePFileServer(serverStream, device.Root);
        var serverTask = server.RunAsync(cancellation.Token);

        var client = new NinePClient(clientStream);
        uint root = await AttachAsync(client);
        uint newFid = await OpenPathAsync(client, root, "/draw/new", 0);
        var geometry = Encoding.UTF8.GetString(await ReadHandleAsync(client, newFid, 128));
        uint id = uint.Parse(geometry.Split(' ')[0]);
        uint dataFid = await OpenPathAsync(client, root, $"/draw/{id}/data", 1);
        rec.Calls.Clear();

        var batch = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(batch, 1, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), 0x00FF00FFu);
        Draw9Codec.EncodeDraw(batch, 0, 1, 0, R(5, 6, 9, 10), P(0, 0), P(0, 0));
        await client.WriteAsync(dataFid, 0, batch.ToArray());

        Assert.Equal(1, frames);
        var present = Assert.Single(rec.Calls, c => c.What == RecordingPresenter.Kind.Present);
        Assert.True(present.Damage.MinX <= 5 && present.Damage.MinY <= 6 &&
            present.Damage.MaxX >= 9 && present.Damage.MaxY >= 10);

        await cancellation.CancelAsync();
        await Task.WhenAny(serverTask, Task.Delay(1000));
    }

    [Fact]
    public async Task LargeBatchSplitAcrossWritesExecutesOnce()
    {
        var device = new Draw9Device(32, 32);
        var (clientStream, serverStream) = DuplexPipeStream.CreatePair();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = new NinePFileServer(serverStream, device.Root);
        var serverTask = server.RunAsync(cancellation.Token);

        var client = new NinePClient(clientStream);
        uint root = await AttachAsync(client);
        uint newFid = await OpenPathAsync(client, root, "/draw/new", 0);
        var geometry = Encoding.UTF8.GetString(await ReadHandleAsync(client, newFid, 128));
        uint id = uint.Parse(geometry.Split(' ')[0]);
        uint dataFid = await OpenPathAsync(client, root, $"/draw/{id}/data", 1);

        var batch = new Draw9Buffer();
        Draw9Codec.EncodeAlloc(batch, 1, 0, 0, Draw9Constants.RGBA32, 1,
            R(0, 0, 1, 1), R(0, 0, 1, 1), 0x0000FFFFu);
        Draw9Codec.EncodeDraw(batch, 0, 1, 0, R(1, 1, 8, 8),
            P(0, 0), P(0, 0));
        var bytes = batch.ToArray();
        // Split in the middle of a command: the device must buffer the tail.
        int split = bytes.Length - 9;
        Assert.Equal((uint)split, (await client.WriteAsync(dataFid, 0,
            bytes[..split])).Count);
        Assert.Equal((uint)(bytes.Length - split), (await client.WriteAsync(dataFid,
            (ulong)split, bytes[split..])).Count);

        var session = device.Sessions[id];
        Assert.Equal(1, session.Commands);
        Assert.Equal(2, device.DataWrites);
        Assert.Equal((uint)bytes.Length, (uint)device.DataBytes);
        Assert.Equal(0x0000FFFFu, session.Snapshot(out _, out _)![4 * 32 + 3]);

        await cancellation.CancelAsync();
        await Task.WhenAny(serverTask, Task.Delay(1000));
    }

    [Fact]
    public async Task SceneFileUpdatesTheDeviceScene()
    {
        var device = new Draw9Device(64, 48);
        Draw9.NineP.Draw9Scene? seen = null;
        device.SceneChanged += scene => seen = scene;

        var (clientStream, serverStream) = DuplexPipeStream.CreatePair();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = new NinePFileServer(serverStream, device.Root);
        var serverTask = server.RunAsync(cancellation.Token);

        var client = new NinePClient(clientStream);
        uint root = await AttachAsync(client);
        uint newFid = await OpenPathAsync(client, root, "/draw/new", 0);
        var geometry = Encoding.UTF8.GetString(await ReadHandleAsync(client, newFid, 128));
        uint id = uint.Parse(geometry.Split(' ')[0]);
        uint sceneFid = await OpenPathAsync(client, root, $"/draw/{id}/scene", 1);

        var text = "room 1\ncamera 0 1600 1500 -500 0\nlight -1800 2300 -4000 1000 550 200 2900\n";
        await client.WriteAsync(sceneFid, 0, Encoding.UTF8.GetBytes(text));

        Assert.Equal(1, device.Scene.Room);
        Assert.Equal(1.6f, device.Scene.Y, 3);
        Assert.Equal(1.5f, device.Scene.Z, 3);
        Assert.Equal(-0.5f, device.Scene.Yaw, 3);
        Assert.Equal(1.0f, device.Scene.LightR, 3);
        Assert.Equal(2.9f, device.Scene.LightIntensity, 3);
        Assert.NotNull(seen);
        Assert.Equal(1, seen!.Room);

        await cancellation.CancelAsync();
        await Task.WhenAny(serverTask, Task.Delay(1000));
    }

    [Fact]
    public async Task MouseReadBlocksUntilAHostEvent()
    {
        var device = new Draw9Device(8, 8);
        var (clientStream, serverStream) = DuplexPipeStream.CreatePair();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = new NinePFileServer(serverStream, device.Root);
        var serverTask = server.RunAsync(cancellation.Token);

        var client = new NinePClient(clientStream);
        uint root = await AttachAsync(client);
        uint mouseFid = await OpenPathAsync(client, root, "/mouse", 0);

        var readTask = client.ReadAsync(mouseFid, 0, 1024);
        await Task.Delay(30);
        Assert.False(readTask.IsCompleted);
        device.Mouse.Post("down 12 34");
        var read = await readTask;
        Assert.Equal("down 12 34\n", Encoding.UTF8.GetString(read.Data.Span));

        await cancellation.CancelAsync();
        await serverTask;
    }

    [Fact]
    public async Task StaticDataFilesMountAndRead()
    {
        var table = Encoding.UTF8.GetBytes("id=test\n");
        var tree = new NinePDirectory("data", 1,
            new NinePMemoryFile("abilities.tab", 2, table));
        var (clientStream, serverStream) = DuplexPipeStream.CreatePair();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var server = new NinePFileServer(serverStream, tree);
        var serverTask = server.RunAsync(cancellation.Token);

        var client = new NinePClient(clientStream);
        uint root = await AttachAsync(client);

        Assert.Equal(table, await ReadFileAsync(client, root, "/abilities.tab"));
        await cancellation.CancelAsync();
        await serverTask;
    }
}
