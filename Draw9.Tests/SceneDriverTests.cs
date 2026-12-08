using System.Text;
using DisVM;
using Draw9;
using Draw9.NineP;
using NinePSharp.Client;

namespace Draw9.Tests;

/// <summary>
/// Runs the same Limbo driver the browser page uses: it opens
/// /dev/draw/new, then writes scene records to /dev/draw/&lt;id&gt;/scene.
/// This is the DisVM -> 9P -> scene path without WebGPU.
/// </summary>
public sealed class SceneDriverTests
{
    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, "Online_Resume")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new InvalidOperationException("repository root not found");
    }

    [Fact]
    public async Task SceneDriverWritesCameraAndLightThroughDevDraw()
    {
        string path = Path.Combine(RepositoryRoot(), "Online_Resume", "OnlineResume",
            "wwwroot", "dis", "scene", "scenedrive.dis");
        var module = DisModule.Load(await File.ReadAllBytesAsync(path),
            WordSize.Bits64, "scenedrive.dis");

        var device = new Draw9Device(640, 480);
        int events = 0;
        device.SceneChanged += _ => events++;

        var writer = new StringWriter();
        var vm = new DisVm(WordSize.Bits64, writer);
        vm.RegisterNativeModule(SysNative.Create(writer, "/", new MemoryStream()));

        var (clientStream, serverStream) = DuplexPipeStream.CreatePair();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var server = new NinePFileServer(serverStream, device.Root);
        var serverTask = server.RunAsync(cancellation.Token);
        var client = new NinePClient(clientStream);
        await vm.Mount9PAsync("/dev", client);

        var result = await vm.RunAsync(module, 20_000_000, ["scenedrive"]);
        Assert.Equal(0, result.ExitCode);
        Assert.True(events > 0);
        Assert.Equal(1, device.Scene.Room);
        Assert.InRange(device.Scene.Yaw, 0.46f, 0.48f);
        Assert.InRange(device.Scene.LightIntensity, 2.8f, 2.9f);

        await cancellation.CancelAsync();
        await Task.WhenAny(serverTask, Task.Delay(1000));
    }
}
