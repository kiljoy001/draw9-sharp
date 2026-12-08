using System.Text;
using DisVM;
using Draw9;
using Draw9.NineP;
using NinePSharp.Client;

namespace Draw9.Tests;

/// <summary>
/// The real Vaultfall .dis modules, unchanged, against the 9P draw
/// device and the /data table mount.
/// </summary>
public sealed class VaultfallIntegrationTests
{
    private static string[] ModuleFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*.dis")
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string[] TableFiles(string directory) =>
        Directory.EnumerateFiles(directory, "*.tab")
            .Select(path => Path.GetFileName(path))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "dungeon_crawler")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new InvalidOperationException("repository root not found");
    }

    [Fact(Skip = "Vaultfall is being changed by another instance and now uses IALT; SceneDriverTests covers the draw9/9P scene path.")]
    public async Task VaultfallDrawsThroughDevDrawAndReadsData()
    {
        string root = RepositoryRoot();
        string dis = Path.Combine(root, "dungeon_crawler", "build", "root", "dis");
        string data = Path.Combine(root, "dungeon_crawler", "data");

        var device = new Draw9Device(640, 480);
        var writer = new StringWriter();
        var vm = new DisVm(WordSize.Bits64, writer);
        vm.RegisterNativeModule(SysNative.Create(writer, "/", new MemoryStream()));

        var (devClientStream, devServerStream) = DuplexPipeStream.CreatePair();
        var devServer = new NinePFileServer(devServerStream, device.Root);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var devTask = devServer.RunAsync(cancellation.Token);
        var devClient = new NinePClient(devClientStream);
        await vm.Mount9PAsync("/dev", devClient);

        var files = new List<NinePNode>();
        uint qid = 0x9000;
        foreach (string table in TableFiles(data))
            files.Add(new NinePMemoryFile(table, qid++,
                await File.ReadAllBytesAsync(Path.Combine(data, table))));
        var (dataClientStream, dataServerStream) = DuplexPipeStream.CreatePair();
        var dataServer = new NinePFileServer(dataServerStream,
            new NinePDirectory("data", 0x8FFF, files.ToArray()));
        var dataTask = dataServer.RunAsync(cancellation.Token);
        var dataClient = new NinePClient(dataClientStream);
        await vm.Mount9PAsync("/data", dataClient);

        foreach (string name in ModuleFiles(Path.Combine(dis, "lib", "vault")))
        {
            var bytes = await File.ReadAllBytesAsync(
                Path.Combine(dis, "lib", "vault", name + ".dis"));
            vm.RegisterModule($"/dis/lib/vault/{name}.dis",
                DisModule.Load(bytes, WordSize.Bits64, name + ".dis"));
        }

        var vault = DisModule.Load(
            await File.ReadAllBytesAsync(Path.Combine(dis, "vault", "vaultfall.dis")),
            WordSize.Bits64, "vaultfall.dis");
        vm.RegisterModule(vault);

        var run = vm.RunAsync(vault, 200_000_000, ["vaultfall"]);
        await WaitForAsync(() => run.IsCompleted ||
            device.Sessions.Values.Any(s => s.Commands > 0), TimeSpan.FromSeconds(5),
            () => writer.ToString() + $"\ncommands=" +
                string.Join(',', device.Sessions.Values.Select(s => s.Commands)));
        if (run.IsCompletedSuccessfully)
        {
            var result = await run;
            Assert.Fail($"Vaultfall exited before drawing: {result.ExitCode} {result.ExitMessage}\n{writer}");
        }

        if (run.IsFaulted)
        {
            var error = await Assert.ThrowsAnyAsync<Exception>(() => run);
            Assert.Fail($"Vaultfall faulted: {error}\n{writer}");
        }

        Assert.DoesNotContain("cannot load", writer.ToString());
        Assert.NotEmpty(device.Sessions);
        var session = device.Sessions.Values.First();
        var pixels = session.Snapshot(out int width, out int height);
        Assert.NotNull(pixels);
        Assert.Equal(640, width);
        Assert.Equal(480, height);
        bool painted = pixels!.Any(pixel => (pixel & 0xFF) != 0);
        Assert.True(painted, "Vaultfall drew nothing to image 0");

        long before = session.Commands;
        device.Mouse.Post("down 120 120");
        device.Mouse.Post("up 120 120");
        await WaitForAsync(() => session.Commands > before, TimeSpan.FromSeconds(5),
            () => writer.ToString());
        Assert.True(session.Commands > before, "Vaultfall did not redraw after a tap");

        await cancellation.CancelAsync();
        await Task.WhenAny(run, Task.Delay(1000));
        await Task.WhenAny(devTask, Task.Delay(1000));
        await Task.WhenAny(dataTask, Task.Delay(1000));
    }

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan timeout,
        Func<string> message)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("condition not met\n" + message());
    }
}
