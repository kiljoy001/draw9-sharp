using System.Diagnostics.CodeAnalysis;
using Silk.NET.Core.Native;
using Silk.NET.Maths;
using Silk.NET.Vulkan;
using Silk.NET.Windowing;
using Silk.NET.Windowing.Glfw;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace Draw9.Vulkan;

/// <summary>
/// A GLFW window with a Vulkan swapchain for a <see cref="Draw9VulkanPresenter"/> to draw into.
/// The window follows the shown size; the swapchain is recreated when it is out of date.
/// </summary>
public sealed unsafe class Draw9VulkanWindow : IDraw9VulkanTarget
{
    private readonly IWindow _window;
    private readonly VulkanContext _c;
    private readonly SurfaceKHR _surface;
    private readonly SurfaceFormatKHR _format;
    private readonly VkSemaphore _acquired;
    private SwapchainKHR _swapchain;
    private Image[] _images = [];
    private ImageView[] _views = [];
    private VkSemaphore[] _rendered = [];
    private Extent2D _extent;
    private uint _wantWidth, _wantHeight;
    private bool _stale = true;
    private bool _disposed;

    private Draw9VulkanWindow(IWindow window, VulkanContext context, SurfaceKHR surface, int width, int height)
    {
        _window = window;
        _c = context;
        _surface = surface;
        (_wantWidth, _wantHeight) = ((uint)width, (uint)height);
        _format = ChooseFormat();
        var info = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        VkSemaphore acquired;
        VulkanContext.Check(_c.Vk.CreateSemaphore(_c.Device, &info, null, &acquired), "vkCreateSemaphore");
        _acquired = acquired;
    }

    public static bool TryCreate(string title, int width, int height,
        [NotNullWhen(true)] out Draw9VulkanWindow? window, out string reason)
    {
        window = null;
        IWindow? glfw = null;
        try
        {
            GlfwWindowing.RegisterPlatform();
            var options = WindowOptions.DefaultVulkan with
            {
                Title = title,
                Size = new Vector2D<int>(width, height),
            };
            glfw = Window.Create(options);
            glfw.Initialize();
            if (glfw.VkSurface is not { } vkSurface)
            {
                reason = "the window has no Vulkan surface";
                glfw.Dispose();
                return false;
            }
            uint count;
            byte** names = vkSurface.GetRequiredExtensions(out count);
            string[] extensions = SilkMarshal.PtrToStringArray((nint)names, (int)count);
            if (!VulkanContext.TryCreate(extensions,
                    instance => vkSurface.Create<AllocationCallbacks>(instance.ToHandle(), null).ToSurface(),
                    out var context, out var surface, out reason))
            {
                glfw.Dispose();
                return false;
            }
            window = new Draw9VulkanWindow(glfw, context!, surface, width, height);
            return true;
        }
        catch (Exception e)
        {
            glfw?.Dispose();
            reason = e.Message;
            return false;
        }
    }

    /// <summary>Frames the swapchain accepted for presentation (V5).</summary>
    public long Presented { get; private set; }

    /// <summary>The device the window's swapchain is on.</summary>
    public string DeviceName => _c.DeviceName;

    /// <summary>Handles the window's events; false once the window is closing.</summary>
    public bool PumpEvents()
    {
        _window.DoEvents();
        return !_window.IsClosing;
    }

    VulkanContext IDraw9VulkanTarget.Context => _c;

    Format IDraw9VulkanTarget.Format => _format.Format;

    (ImageLayout Layout, AccessFlags Access, PipelineStageFlags Stage) IDraw9VulkanTarget.Final =>
        (ImageLayout.PresentSrcKhr, 0, PipelineStageFlags.BottomOfPipeBit);

    void IDraw9VulkanTarget.Size(uint width, uint height)
    {
        if (width == _wantWidth && height == _wantHeight)
            return;
        (_wantWidth, _wantHeight) = (width, height);
        _window.Size = new Vector2D<int>((int)width, (int)height);
        _window.DoEvents();
        _stale = true;
    }

    bool IDraw9VulkanTarget.Acquire(out TargetFrame frame)
    {
        frame = default;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (_stale)
                Recreate();
            if (_extent.Width == 0 || _extent.Height == 0)
                return false;
            uint index;
            var result = _c.Swapchain!.AcquireNextImage(_c.Device, _swapchain, ulong.MaxValue, _acquired, default, &index);
            if (result == Result.ErrorOutOfDateKhr)
            {
                _stale = true;
                continue;
            }
            if (result != Result.Success && result != Result.SuboptimalKhr)
                throw new VulkanException("vkAcquireNextImageKHR: " + result);
            frame = new TargetFrame(_images[index], _views[index], _extent, _acquired, _rendered[index], index);
            return true;
        }
        return false;
    }

    void IDraw9VulkanTarget.Submit(CommandBuffer cb, Fence fence, in TargetFrame frame)
    {
        var wait = frame.Wait;
        var signal = frame.Signal;
        var stage = PipelineStageFlags.ColorAttachmentOutputBit;
        var submit = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &wait,
            PWaitDstStageMask = &stage,
            CommandBufferCount = 1,
            PCommandBuffers = &cb,
            SignalSemaphoreCount = 1,
            PSignalSemaphores = &signal,
        };
        VulkanContext.Check(_c.Vk.QueueSubmit(_c.Queue, 1, &submit, fence), "vkQueueSubmit");

        var swapchain = _swapchain;
        uint index = frame.Index;
        var present = new PresentInfoKHR
        {
            SType = StructureType.PresentInfoKhr,
            WaitSemaphoreCount = 1,
            PWaitSemaphores = &signal,
            SwapchainCount = 1,
            PSwapchains = &swapchain,
            PImageIndices = &index,
        };
        var result = _c.Swapchain!.QueuePresent(_c.Queue, &present);
        if (result == Result.Success || result == Result.SuboptimalKhr)
            Presented++;
        else if (result != Result.ErrorOutOfDateKhr)
            throw new VulkanException("vkQueuePresentKHR: " + result);
        if (result != Result.Success)
            _stale = true;
    }

    private SurfaceFormatKHR ChooseFormat()
    {
        uint count = 0;
        _c.Surface!.GetPhysicalDeviceSurfaceFormats(_c.Physical, _surface, &count, null);
        var formats = new SurfaceFormatKHR[count];
        fixed (SurfaceFormatKHR* p = formats)
            _c.Surface.GetPhysicalDeviceSurfaceFormats(_c.Physical, _surface, &count, p);
        // A UNORM format: the surface's bytes are shown as they are, with no sRGB encoding.
        foreach (var want in new[] { Format.B8G8R8A8Unorm, Format.R8G8B8A8Unorm })
            foreach (var f in formats)
                if (f.Format == want && f.ColorSpace == ColorSpaceKHR.SpaceSrgbNonlinearKhr)
                    return f;
        return formats[0];
    }

    private void Recreate()
    {
        _c.WaitIdle();
        _stale = false;
        SurfaceCapabilitiesKHR caps;
        VulkanContext.Check(_c.Surface!.GetPhysicalDeviceSurfaceCapabilities(_c.Physical, _surface, &caps),
            "vkGetPhysicalDeviceSurfaceCapabilitiesKHR");
        _extent = caps.CurrentExtent.Width != uint.MaxValue
            ? caps.CurrentExtent
            : new Extent2D(
                Math.Clamp(_wantWidth, caps.MinImageExtent.Width, caps.MaxImageExtent.Width),
                Math.Clamp(_wantHeight, caps.MinImageExtent.Height, caps.MaxImageExtent.Height));
        var old = _swapchain;
        DestroyImages();
        if (_extent.Width == 0 || _extent.Height == 0)
        {
            if (old.Handle != 0)
                _c.Swapchain!.DestroySwapchain(_c.Device, old, null);
            _swapchain = default;
            return;
        }

        uint images = caps.MinImageCount + 1;
        if (caps.MaxImageCount > 0)
            images = Math.Min(images, caps.MaxImageCount);
        var alpha = (caps.SupportedCompositeAlpha & CompositeAlphaFlagsKHR.OpaqueBitKhr) != 0
            ? CompositeAlphaFlagsKHR.OpaqueBitKhr
            : (CompositeAlphaFlagsKHR)((uint)caps.SupportedCompositeAlpha & (uint)-(int)caps.SupportedCompositeAlpha);
        var info = new SwapchainCreateInfoKHR
        {
            SType = StructureType.SwapchainCreateInfoKhr,
            Surface = _surface,
            MinImageCount = images,
            ImageFormat = _format.Format,
            ImageColorSpace = _format.ColorSpace,
            ImageExtent = _extent,
            ImageArrayLayers = 1,
            ImageUsage = ImageUsageFlags.ColorAttachmentBit,
            ImageSharingMode = SharingMode.Exclusive,
            PreTransform = caps.CurrentTransform,
            CompositeAlpha = alpha,
            PresentMode = PresentModeKHR.FifoKhr,
            Clipped = true,
            OldSwapchain = old,
        };
        SwapchainKHR swapchain;
        VulkanContext.Check(_c.Swapchain!.CreateSwapchain(_c.Device, &info, null, &swapchain), "vkCreateSwapchainKHR");
        if (old.Handle != 0)
            _c.Swapchain.DestroySwapchain(_c.Device, old, null);
        _swapchain = swapchain;

        uint count = 0;
        _c.Swapchain.GetSwapchainImages(_c.Device, _swapchain, &count, null);
        _images = new Image[count];
        fixed (Image* p = _images)
            _c.Swapchain.GetSwapchainImages(_c.Device, _swapchain, &count, p);
        _views = new ImageView[count];
        _rendered = new VkSemaphore[count];
        var semaphoreInfo = new SemaphoreCreateInfo { SType = StructureType.SemaphoreCreateInfo };
        for (int i = 0; i < count; i++)
        {
            _views[i] = _c.View(_images[i], _format.Format);
            VkSemaphore s;
            VulkanContext.Check(_c.Vk.CreateSemaphore(_c.Device, &semaphoreInfo, null, &s), "vkCreateSemaphore");
            _rendered[i] = s;
        }
    }

    private void DestroyImages()
    {
        foreach (var view in _views)
            _c.Vk.DestroyImageView(_c.Device, view, null);
        foreach (var s in _rendered)
            _c.Vk.DestroySemaphore(_c.Device, s, null);
        _views = [];
        _rendered = [];
        _images = [];
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _c.WaitIdle();
        DestroyImages();
        if (_swapchain.Handle != 0)
            _c.Swapchain!.DestroySwapchain(_c.Device, _swapchain, null);
        _c.Vk.DestroySemaphore(_c.Device, _acquired, null);
        // The surface belongs to the instance, so it goes before the context.
        _c.DestroySurface(_surface);
        _c.Dispose();
        _window.Dispose();
    }
}
