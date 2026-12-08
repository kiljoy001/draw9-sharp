// present9: serves Harvey's present9 messages on a Unix socket and shows the surfaces they
// attach with the Vulkan presenter, in a window or, with -m, offscreen (docs/PRESENT.md, P1 to P5).
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Draw9;
using Draw9.Present9;
using Draw9.Vulkan;

var o = Present9Options.Parse(args, out var usage);
if (o is null)
{
    Console.Error.WriteLine("present9: " + usage);
    Console.Error.WriteLine(Present9Options.Usage);
    return 1;
}

if (!TakeSocket(o.Socket, out var why))
{
    Console.Error.WriteLine("present9: " + why);
    return 2;
}

Draw9VulkanOffscreen? offscreen = null;
Draw9VulkanWindow? window = null;
IDraw9VulkanTarget target;
string reason;
if (o.Mock)
{
    if (!Draw9VulkanOffscreen.TryCreate(out offscreen, out reason))
    {
        Console.Error.WriteLine("present9: no Vulkan: " + reason);
        return 2;
    }
    target = offscreen;
}
else
{
    if (!Draw9VulkanWindow.TryCreate("present9", o.Width, o.Height, out window, out reason))
    {
        Console.Error.WriteLine("present9: no window: " + reason);
        return 2;
    }
    target = window;
}

using var stop = new CancellationTokenSource();
void OnSignal(PosixSignalContext c)
{
    c.Cancel = true;
    stop.Cancel();
}
using var sigint = PosixSignalRegistration.Create(PosixSignal.SIGINT, OnSignal);
using var sigterm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, OnSignal);

try
{
    using var presenter = new Draw9VulkanPresenter(target);
    if (o.Rot != 0)
        presenter.Control(Draw9PresentControl.Orient, o.Rot);
    var server = new Draw9Present9Server(presenter, new Draw9ShmSegments(o.SegmentDir), o.Width, o.Height, o.Rot);
    var pump = new Draw9Present9Pump((t, p) => server.Handle(t, p));
    Task loop;
    try
    {
        loop = Draw9Present9.Listen(o.Socket, pump.Post, stop.Token);
    }
    catch (SocketException e)
    {
        Console.Error.WriteLine($"present9: {o.Socket}: {e.Message}");
        return 2;
    }
    Console.WriteLine($"present9: listening on {o.Socket} ({o.Width}x{o.Height} rot={o.Rot}{(o.Mock ? " mock" : "")})");

    while (!stop.IsCancellationRequested && !loop.IsCompleted)
    {
        if (window is not null && !window.PumpEvents())
            break;
        pump.RunPending(TimeSpan.FromMilliseconds(window is null ? 50 : 10));
    }
    stop.Cancel();
    pump.Close();
    loop.Wait(TimeSpan.FromSeconds(5));

    if (o.Output is not null && offscreen is not null)
        File.WriteAllBytes(o.Output, server.Presents > 0 ? offscreen.ReadBack(out _, out _) : []);
    return 0;
}
finally
{
    window?.Dispose();
    offscreen?.Dispose();
}

// P5: never take over a live present9's socket; replace a stale one, and nothing else.
static bool TakeSocket(string path, out string why)
{
    why = "";
    var dir = Path.GetDirectoryName(path);
    if (!string.IsNullOrEmpty(dir))
        Directory.CreateDirectory(dir);
    if (!File.Exists(path))
        return true;
    try
    {
        using var live = Draw9Present9.Connect(path);
        why = $"{path}: a present9 is already listening";
        return false;
    }
    catch (SocketException)
    {
    }
    if (new FileInfo(path).Length != 0)
    {
        why = $"{path} exists and is not a socket";
        return false;
    }
    File.Delete(path);
    return true;
}
