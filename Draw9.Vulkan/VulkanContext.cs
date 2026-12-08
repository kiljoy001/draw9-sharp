using Silk.NET.Core.Native;
using Silk.NET.Vulkan;
using Silk.NET.Vulkan.Extensions.KHR;

namespace Draw9.Vulkan;

internal sealed class VulkanException(string message) : Exception(message);

/// <summary>An instance, one device with one graphics queue, and a command pool.</summary>
internal sealed unsafe class VulkanContext : IDisposable
{
    public Vk Vk { get; }
    public Instance Instance { get; }
    public PhysicalDevice Physical { get; }
    public Device Device { get; }
    public Queue Queue { get; }
    public uint QueueFamily { get; }
    public CommandPool Pool { get; }
    public string DeviceName { get; }
    public KhrSurface? Surface { get; }
    public KhrSwapchain? Swapchain { get; }

    private VulkanContext(Vk vk, Instance instance, PhysicalDevice physical, Device device, Queue queue,
        uint family, CommandPool pool, string name, KhrSurface? surface, KhrSwapchain? swapchain)
    {
        (Vk, Instance, Physical, Device, Queue, QueueFamily, Pool, DeviceName, Surface, Swapchain) =
            (vk, instance, physical, device, queue, family, pool, name, surface, swapchain);
    }

    public static void Check(Result result, string what)
    {
        if (result != Result.Success)
            throw new VulkanException($"{what}: {result}");
    }

    /// <summary>
    /// Creates a context on a Vulkan 1.3 device with a graphics queue. With a surface maker, the
    /// queue must also present to that surface and the device gets the swapchain extension.
    /// DRAW9_VULKAN_DEVICE picks a device whose name contains it; otherwise the first hardware
    /// device is preferred to a software one.
    /// </summary>
    public static bool TryCreate(string[] instanceExtensions, Func<Instance, SurfaceKHR>? makeSurface,
        out VulkanContext? context, out SurfaceKHR surface, out string reason)
    {
        context = null;
        surface = default;
        Vk vk;
        try
        {
            vk = Vk.GetApi();
        }
        catch (Exception e)
        {
            reason = "no Vulkan loader: " + e.Message;
            return false;
        }

        var appName = (byte*)SilkMarshal.StringToPtr("draw9-sharp");
        var extensions = (byte**)SilkMarshal.StringArrayToPtr(instanceExtensions);
        Instance instance = default;
        try
        {
            var app = new ApplicationInfo
            {
                SType = StructureType.ApplicationInfo,
                PApplicationName = appName,
                PEngineName = appName,
                ApiVersion = Vk.Version13,
            };
            var info = new InstanceCreateInfo
            {
                SType = StructureType.InstanceCreateInfo,
                PApplicationInfo = &app,
                EnabledExtensionCount = (uint)instanceExtensions.Length,
                PpEnabledExtensionNames = extensions,
            };
            var result = vk.CreateInstance(&info, null, &instance);
            if (result != Result.Success)
            {
                reason = "vkCreateInstance: " + result;
                return false;
            }
        }
        finally
        {
            SilkMarshal.Free((nint)appName);
            SilkMarshal.FreeString((nint)extensions);
        }

        KhrSurface? khrSurface = null;
        if (makeSurface is not null)
        {
            if (!vk.TryGetInstanceExtension(instance, out khrSurface))
            {
                vk.DestroyInstance(instance, null);
                reason = "no VK_KHR_surface";
                return false;
            }
            surface = makeSurface(instance);
        }

        uint count = 0;
        vk.EnumeratePhysicalDevices(instance, &count, null);
        var devices = new PhysicalDevice[count];
        fixed (PhysicalDevice* p = devices)
            vk.EnumeratePhysicalDevices(instance, &count, p);

        string? wanted = Environment.GetEnvironmentVariable("DRAW9_VULKAN_DEVICE");
        if (string.IsNullOrEmpty(wanted))
            wanted = null;
        var candidates = new List<(PhysicalDevice Device, uint Family, string Name, bool Software)>();
        foreach (var pd in devices)
        {
            PhysicalDeviceProperties props;
            vk.GetPhysicalDeviceProperties(pd, &props);
            string name = SilkMarshal.PtrToString((nint)props.DeviceName) ?? "?";
            if (props.ApiVersion < Vk.Version13)
                continue;
            if (wanted is not null && !name.Contains(wanted, StringComparison.OrdinalIgnoreCase))
                continue;
            uint families = 0;
            vk.GetPhysicalDeviceQueueFamilyProperties(pd, &families, null);
            var qf = new QueueFamilyProperties[families];
            fixed (QueueFamilyProperties* q = qf)
                vk.GetPhysicalDeviceQueueFamilyProperties(pd, &families, q);
            for (uint i = 0; i < families; i++)
            {
                if ((qf[i].QueueFlags & QueueFlags.GraphicsBit) == 0)
                    continue;
                if (khrSurface is not null)
                {
                    Silk.NET.Core.Bool32 supported;
                    khrSurface.GetPhysicalDeviceSurfaceSupport(pd, i, surface, &supported);
                    if (!supported)
                        continue;
                }
                candidates.Add((pd, i, name, props.DeviceType == PhysicalDeviceType.Cpu));
                break;
            }
        }
        if (candidates.Count == 0)
        {
            if (khrSurface is not null)
                khrSurface.DestroySurface(instance, surface, null);
            vk.DestroyInstance(instance, null);
            reason = wanted is null
                ? "no Vulkan 1.3 device with a graphics queue" + (makeSurface is null ? "" : " that presents")
                : $"no Vulkan 1.3 device named like '{wanted}'";
            return false;
        }
        var chosen = candidates.FirstOrDefault(c => !c.Software);
        if (chosen.Name is null)
            chosen = candidates[0];

        float priority = 1f;
        var queueInfo = new DeviceQueueCreateInfo
        {
            SType = StructureType.DeviceQueueCreateInfo,
            QueueFamilyIndex = chosen.Family,
            QueueCount = 1,
            PQueuePriorities = &priority,
        };
        var features13 = new PhysicalDeviceVulkan13Features
        {
            SType = StructureType.PhysicalDeviceVulkan13Features,
            DynamicRendering = true,
        };
        string[] deviceExtensions = makeSurface is null ? [] : [KhrSwapchain.ExtensionName];
        var deviceExtensionNames = (byte**)SilkMarshal.StringArrayToPtr(deviceExtensions);
        Device device;
        try
        {
            var deviceInfo = new DeviceCreateInfo
            {
                SType = StructureType.DeviceCreateInfo,
                PNext = &features13,
                QueueCreateInfoCount = 1,
                PQueueCreateInfos = &queueInfo,
                EnabledExtensionCount = (uint)deviceExtensions.Length,
                PpEnabledExtensionNames = deviceExtensionNames,
            };
            var result = vk.CreateDevice(chosen.Device, &deviceInfo, null, &device);
            if (result != Result.Success)
            {
                if (khrSurface is not null)
                    khrSurface.DestroySurface(instance, surface, null);
                vk.DestroyInstance(instance, null);
                reason = $"vkCreateDevice on {chosen.Name}: {result}";
                return false;
            }
        }
        finally
        {
            SilkMarshal.FreeString((nint)deviceExtensionNames);
        }

        KhrSwapchain? khrSwapchain = null;
        if (makeSurface is not null && !vk.TryGetDeviceExtension(instance, device, out khrSwapchain))
        {
            vk.DestroyDevice(device, null);
            khrSurface!.DestroySurface(instance, surface, null);
            vk.DestroyInstance(instance, null);
            reason = "no VK_KHR_swapchain";
            return false;
        }

        Queue queue;
        vk.GetDeviceQueue(device, chosen.Family, 0, &queue);
        var poolInfo = new CommandPoolCreateInfo
        {
            SType = StructureType.CommandPoolCreateInfo,
            Flags = CommandPoolCreateFlags.ResetCommandBufferBit,
            QueueFamilyIndex = chosen.Family,
        };
        CommandPool pool;
        Check(vk.CreateCommandPool(device, &poolInfo, null, &pool), "vkCreateCommandPool");

        context = new VulkanContext(vk, instance, chosen.Device, device, queue, chosen.Family, pool,
            chosen.Name, khrSurface, khrSwapchain);
        reason = "";
        return true;
    }

    public uint MemoryType(uint typeBits, MemoryPropertyFlags flags)
    {
        PhysicalDeviceMemoryProperties props;
        Vk.GetPhysicalDeviceMemoryProperties(Physical, &props);
        for (int i = 0; i < props.MemoryTypeCount; i++)
            if ((typeBits & (1u << i)) != 0 && (props.MemoryTypes[i].PropertyFlags & flags) == flags)
                return (uint)i;
        throw new VulkanException($"no memory type for {flags}");
    }

    public (Silk.NET.Vulkan.Buffer Buffer, DeviceMemory Memory, nint Mapped) HostBuffer(ulong size, BufferUsageFlags usage)
    {
        var info = new BufferCreateInfo
        {
            SType = StructureType.BufferCreateInfo,
            Size = size,
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
        };
        Silk.NET.Vulkan.Buffer buffer;
        Check(Vk.CreateBuffer(Device, &info, null, &buffer), "vkCreateBuffer");
        MemoryRequirements req;
        Vk.GetBufferMemoryRequirements(Device, buffer, &req);
        var alloc = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = req.Size,
            MemoryTypeIndex = MemoryType(req.MemoryTypeBits,
                MemoryPropertyFlags.HostVisibleBit | MemoryPropertyFlags.HostCoherentBit),
        };
        DeviceMemory memory;
        Check(Vk.AllocateMemory(Device, &alloc, null, &memory), "vkAllocateMemory");
        Check(Vk.BindBufferMemory(Device, buffer, memory, 0), "vkBindBufferMemory");
        void* mapped;
        Check(Vk.MapMemory(Device, memory, 0, size, 0, &mapped), "vkMapMemory");
        return (buffer, memory, (nint)mapped);
    }

    public void FreeBuffer(Silk.NET.Vulkan.Buffer buffer, DeviceMemory memory)
    {
        if (buffer.Handle != 0)
            Vk.DestroyBuffer(Device, buffer, null);
        if (memory.Handle != 0)
            Vk.FreeMemory(Device, memory, null);
    }

    public (Image Image, DeviceMemory Memory, ImageView View) DeviceImage(uint width, uint height, Format format,
        ImageUsageFlags usage)
    {
        var info = new ImageCreateInfo
        {
            SType = StructureType.ImageCreateInfo,
            ImageType = ImageType.Type2D,
            Format = format,
            Extent = new Extent3D(width, height, 1),
            MipLevels = 1,
            ArrayLayers = 1,
            Samples = SampleCountFlags.Count1Bit,
            Tiling = ImageTiling.Optimal,
            Usage = usage,
            SharingMode = SharingMode.Exclusive,
            InitialLayout = ImageLayout.Undefined,
        };
        Image image;
        Check(Vk.CreateImage(Device, &info, null, &image), "vkCreateImage");
        MemoryRequirements req;
        Vk.GetImageMemoryRequirements(Device, image, &req);
        var alloc = new MemoryAllocateInfo
        {
            SType = StructureType.MemoryAllocateInfo,
            AllocationSize = req.Size,
            MemoryTypeIndex = MemoryType(req.MemoryTypeBits, MemoryPropertyFlags.DeviceLocalBit),
        };
        DeviceMemory memory;
        Check(Vk.AllocateMemory(Device, &alloc, null, &memory), "vkAllocateMemory");
        Check(Vk.BindImageMemory(Device, image, memory, 0), "vkBindImageMemory");
        return (image, memory, View(image, format));
    }

    public ImageView View(Image image, Format format)
    {
        var info = new ImageViewCreateInfo
        {
            SType = StructureType.ImageViewCreateInfo,
            Image = image,
            ViewType = ImageViewType.Type2D,
            Format = format,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
        };
        ImageView view;
        Check(Vk.CreateImageView(Device, &info, null, &view), "vkCreateImageView");
        return view;
    }

    public void FreeImage(Image image, DeviceMemory memory, ImageView view)
    {
        if (view.Handle != 0)
            Vk.DestroyImageView(Device, view, null);
        if (image.Handle != 0)
            Vk.DestroyImage(Device, image, null);
        if (memory.Handle != 0)
            Vk.FreeMemory(Device, memory, null);
    }

    public void Barrier(CommandBuffer cb, Image image, ImageLayout from, ImageLayout to,
        AccessFlags srcAccess, AccessFlags dstAccess, PipelineStageFlags srcStage, PipelineStageFlags dstStage)
    {
        var barrier = new ImageMemoryBarrier
        {
            SType = StructureType.ImageMemoryBarrier,
            SrcAccessMask = srcAccess,
            DstAccessMask = dstAccess,
            OldLayout = from,
            NewLayout = to,
            SrcQueueFamilyIndex = Vk.QueueFamilyIgnored,
            DstQueueFamilyIndex = Vk.QueueFamilyIgnored,
            Image = image,
            SubresourceRange = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1),
        };
        Vk.CmdPipelineBarrier(cb, srcStage, dstStage, 0, 0, null, 0, null, 1, &barrier);
    }

    /// <summary>Records and runs commands to completion.</summary>
    public void Now(Action<CommandBuffer> record)
    {
        var info = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = Pool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1,
        };
        CommandBuffer cb;
        Check(Vk.AllocateCommandBuffers(Device, &info, &cb), "vkAllocateCommandBuffers");
        var begin = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
        };
        Check(Vk.BeginCommandBuffer(cb, &begin), "vkBeginCommandBuffer");
        record(cb);
        Check(Vk.EndCommandBuffer(cb), "vkEndCommandBuffer");
        var submit = new SubmitInfo
        {
            SType = StructureType.SubmitInfo,
            CommandBufferCount = 1,
            PCommandBuffers = &cb,
        };
        Check(Vk.QueueSubmit(Queue, 1, &submit, default), "vkQueueSubmit");
        Check(Vk.QueueWaitIdle(Queue), "vkQueueWaitIdle");
        Vk.FreeCommandBuffers(Device, Pool, 1, &cb);
    }

    public void WaitIdle() => Vk.DeviceWaitIdle(Device);

    public void DestroySurface(SurfaceKHR surface)
    {
        if (surface.Handle != 0)
            Surface?.DestroySurface(Instance, surface, null);
    }

    public void Dispose()
    {
        Vk.DeviceWaitIdle(Device);
        Vk.DestroyCommandPool(Device, Pool, null);
        Vk.DestroyDevice(Device, null);
        Vk.DestroyInstance(Instance, null);
        Vk.Dispose();
    }
}
