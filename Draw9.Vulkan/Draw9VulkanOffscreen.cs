using System.Diagnostics.CodeAnalysis;
using Silk.NET.Vulkan;

namespace Draw9.Vulkan;

/// <summary>
/// An offscreen image a <see cref="Draw9VulkanPresenter"/> draws into, which can be read back.
/// Runs on any Vulkan 1.3 device, a software one included.
/// </summary>
public sealed unsafe class Draw9VulkanOffscreen : IDraw9VulkanTarget
{
    private const Format Rgba = Format.R8G8B8A8Unorm;

    private readonly VulkanContext _c;
    private uint _width, _height;
    private Image _image;
    private DeviceMemory _memory;
    private ImageView _view;
    private bool _drawn;
    private bool _disposed;

    private Draw9VulkanOffscreen(VulkanContext context) => _c = context;

    public static bool TryCreate([NotNullWhen(true)] out Draw9VulkanOffscreen? target, out string reason)
    {
        target = null;
        try
        {
            if (!VulkanContext.TryCreate([], null, out var context, out _, out reason))
                return false;
            target = new Draw9VulkanOffscreen(context!);
            return true;
        }
        catch (Exception e)
        {
            reason = e.Message;
            return false;
        }
    }

    /// <summary>The device the image lives on.</summary>
    public string DeviceName => _c.DeviceName;

    VulkanContext IDraw9VulkanTarget.Context => _c;

    Format IDraw9VulkanTarget.Format => Rgba;

    (ImageLayout Layout, AccessFlags Access, PipelineStageFlags Stage) IDraw9VulkanTarget.Final =>
        (ImageLayout.TransferSrcOptimal, AccessFlags.TransferReadBit, PipelineStageFlags.TransferBit);

    void IDraw9VulkanTarget.Size(uint width, uint height)
    {
        if (width == _width && height == _height && _image.Handle != 0)
            return;
        _c.WaitIdle();
        _c.FreeImage(_image, _memory, _view);
        (_width, _height) = (width, height);
        (_image, _memory, _view) = _c.DeviceImage(width, height, Rgba,
            ImageUsageFlags.ColorAttachmentBit | ImageUsageFlags.TransferSrcBit);
        _drawn = false;
    }

    bool IDraw9VulkanTarget.Acquire(out TargetFrame frame)
    {
        frame = new TargetFrame(_image, _view, new Extent2D(_width, _height), default, default, 0);
        return _image.Handle != 0;
    }

    void IDraw9VulkanTarget.Submit(CommandBuffer cb, Fence fence, in TargetFrame frame)
    {
        var submit = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            CommandBufferCount = 1,
            PCommandBuffers = &cb,
        };
        VulkanContext.Check(_c.Vk.QueueSubmit(_c.Queue, 1, &submit, fence), "vkQueueSubmit");
        _drawn = true;
    }

    /// <summary>What is shown, R, G, B, A per pixel, rows packed; zeros before the first frame.</summary>
    public byte[] ReadBack(out int width, out int height)
    {
        width = (int)_width;
        height = (int)_height;
        var shown = new byte[width * height * 4];
        if (!_drawn || shown.Length == 0)
            return shown;
        var (buffer, memory, mapped) = _c.HostBuffer((ulong)shown.Length, BufferUsageFlags.TransferDstBit);
        try
        {
            var image = _image;
            uint w = _width, h = _height;
            _c.Now(cb =>
            {
                var region = new BufferImageCopy
                {
                    ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                    ImageExtent = new Extent3D(w, h, 1),
                };
                _c.Vk.CmdCopyImageToBuffer(cb, image, ImageLayout.TransferSrcOptimal, buffer, 1, &region);
            });
            new ReadOnlySpan<byte>((void*)mapped, shown.Length).CopyTo(shown);
        }
        finally
        {
            _c.FreeBuffer(buffer, memory);
        }
        return shown;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _c.WaitIdle();
        _c.FreeImage(_image, _memory, _view);
        _c.Dispose();
    }
}
