using System.Reflection;
using System.Runtime.InteropServices;
using Silk.NET.Vulkan;
using VkBuffer = Silk.NET.Vulkan.Buffer;
using VkSemaphore = Silk.NET.Vulkan.Semaphore;

namespace Draw9.Vulkan;

/// <summary>An image the presenter draws one frame into, and how the target wants it handed back.</summary>
internal readonly record struct TargetFrame(Image Image, ImageView View, Extent2D Extent,
    VkSemaphore Wait, VkSemaphore Signal, uint Index);

/// <summary>Where a <see cref="Draw9VulkanPresenter"/> draws: <see cref="Draw9VulkanOffscreen"/> or <see cref="Draw9VulkanWindow"/>.</summary>
public interface IDraw9VulkanTarget : IDisposable
{
    internal VulkanContext Context { get; }

    internal Format Format { get; }

    /// <summary>The layout a drawn frame is left in, and the access and stage that follow.</summary>
    internal (ImageLayout Layout, AccessFlags Access, PipelineStageFlags Stage) Final { get; }

    /// <summary>The size the surface is shown at.</summary>
    internal void Size(uint width, uint height);

    /// <summary>An image to draw the next frame into; false when there is none to draw (a minimised window).</summary>
    internal bool Acquire(out TargetFrame frame);

    /// <summary>Submits the frame's commands, signalling the fence, and shows the frame.</summary>
    internal void Submit(CommandBuffer cb, Fence fence, in TargetFrame frame);
}

/// <summary>
/// Presents a draw9 surface with Vulkan (docs/PRESENT.md, slice 3): the surface lives in one
/// device image, a present uploads only its damage, and every frame is one full-screen draw
/// that reads the surface exactly, turned, blanked and dimmed as present9's controls say.
/// </summary>
public sealed unsafe class Draw9VulkanPresenter : IDraw9Presenter, IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Controls
    {
        public int Rot, Blank, Bright, Width, Height;
    }

    private readonly IDraw9VulkanTarget _target;
    private readonly VulkanContext _c;
    private readonly DescriptorSetLayout _setLayout;
    private readonly PipelineLayout _layout;
    private readonly Pipeline _pipeline;
    private readonly Sampler _sampler;
    private readonly DescriptorPool _descriptorPool;
    private readonly DescriptorSet _set;
    private readonly CommandBuffer _cb;
    private readonly Fence _fence;

    private uint _gen;
    private uint _width, _height;
    private Image _surface;
    private DeviceMemory _surfaceMemory;
    private ImageView _surfaceView;
    private VkBuffer _staging;
    private DeviceMemory _stagingMemory;
    private nint _stagingMapped;
    private ulong _stagingSize;
    private int _rot, _bright = 255;
    private bool _blank;
    private bool _disposed;

    public Draw9VulkanPresenter(IDraw9VulkanTarget target)
    {
        _target = target;
        _c = target.Context;
        var vk = _c.Vk;
        var device = _c.Device;

        var binding = new DescriptorSetLayoutBinding
        {
            Binding = 0,
            DescriptorType = DescriptorType.CombinedImageSampler,
            DescriptorCount = 1,
            StageFlags = ShaderStageFlags.FragmentBit,
        };
        var setInfo = new DescriptorSetLayoutCreateInfo
        {
            SType = StructureType.DescriptorSetLayoutCreateInfo,
            BindingCount = 1,
            PBindings = &binding,
        };
        DescriptorSetLayout setLayout;
        VulkanContext.Check(vk.CreateDescriptorSetLayout(device, &setInfo, null, &setLayout), "vkCreateDescriptorSetLayout");
        _setLayout = setLayout;

        var push = new PushConstantRange(ShaderStageFlags.FragmentBit, 0, (uint)sizeof(Controls));
        var layoutInfo = new PipelineLayoutCreateInfo
        {
            SType = StructureType.PipelineLayoutCreateInfo,
            SetLayoutCount = 1,
            PSetLayouts = &setLayout,
            PushConstantRangeCount = 1,
            PPushConstantRanges = &push,
        };
        PipelineLayout layout;
        VulkanContext.Check(vk.CreatePipelineLayout(device, &layoutInfo, null, &layout), "vkCreatePipelineLayout");
        _layout = layout;
        _pipeline = CreatePipeline(target.Format);

        var samplerInfo = new SamplerCreateInfo
        {
            SType = StructureType.SamplerCreateInfo,
            MagFilter = Filter.Nearest,
            MinFilter = Filter.Nearest,
            AddressModeU = SamplerAddressMode.ClampToEdge,
            AddressModeV = SamplerAddressMode.ClampToEdge,
            AddressModeW = SamplerAddressMode.ClampToEdge,
        };
        Sampler sampler;
        VulkanContext.Check(vk.CreateSampler(device, &samplerInfo, null, &sampler), "vkCreateSampler");
        _sampler = sampler;

        var size = new DescriptorPoolSize(DescriptorType.CombinedImageSampler, 1);
        var poolInfo = new DescriptorPoolCreateInfo
        {
            SType = StructureType.DescriptorPoolCreateInfo,
            MaxSets = 1,
            PoolSizeCount = 1,
            PPoolSizes = &size,
        };
        DescriptorPool pool;
        VulkanContext.Check(vk.CreateDescriptorPool(device, &poolInfo, null, &pool), "vkCreateDescriptorPool");
        _descriptorPool = pool;
        var allocSet = new DescriptorSetAllocateInfo
        {
            SType = StructureType.DescriptorSetAllocateInfo,
            DescriptorPool = pool,
            DescriptorSetCount = 1,
            PSetLayouts = &setLayout,
        };
        DescriptorSet set;
        VulkanContext.Check(vk.AllocateDescriptorSets(device, &allocSet, &set), "vkAllocateDescriptorSets");
        _set = set;

        var cbInfo = new CommandBufferAllocateInfo
        {
            SType = StructureType.CommandBufferAllocateInfo,
            CommandPool = _c.Pool,
            Level = CommandBufferLevel.Primary,
            CommandBufferCount = 1,
        };
        CommandBuffer cb;
        VulkanContext.Check(vk.AllocateCommandBuffers(device, &cbInfo, &cb), "vkAllocateCommandBuffers");
        _cb = cb;
        var fenceInfo = new FenceCreateInfo { SType = StructureType.FenceCreateInfo };
        Fence fence;
        VulkanContext.Check(vk.CreateFence(device, &fenceInfo, null, &fence), "vkCreateFence");
        _fence = fence;
    }

    /// <summary>Bytes copied to the device by presents: the damage only (V2).</summary>
    public long UploadedBytes { get; private set; }

    /// <summary>Frames drawn: one per resize, present and control (V5).</summary>
    public long Frames { get; private set; }

    /// <summary>The device the presenter runs on.</summary>
    public string DeviceName => _c.DeviceName;

    public void Resize(Draw9Surface surface)
    {
        _c.WaitIdle();
        _c.FreeImage(_surface, _surfaceMemory, _surfaceView);
        _gen = surface.Gen;
        _width = (uint)surface.Width;
        _height = (uint)surface.Height;
        (_surface, _surfaceMemory, _surfaceView) = _c.DeviceImage(_width, _height, Format.R8G8B8A8Unorm,
            ImageUsageFlags.SampledBit | ImageUsageFlags.TransferDstBit);

        var imageInfo = new DescriptorImageInfo(_sampler, _surfaceView, ImageLayout.ShaderReadOnlyOptimal);
        var write = new WriteDescriptorSet
        {
            SType = StructureType.WriteDescriptorSet,
            DstSet = _set,
            DstBinding = 0,
            DescriptorCount = 1,
            DescriptorType = DescriptorType.CombinedImageSampler,
            PImageInfo = &imageInfo,
        };
        _c.Vk.UpdateDescriptorSets(_c.Device, 1, &write, 0, null);

        ShowSize();
        Frame(cb =>
        {
            _c.Barrier(cb, _surface, ImageLayout.Undefined, ImageLayout.TransferDstOptimal,
                0, AccessFlags.TransferWriteBit, PipelineStageFlags.TopOfPipeBit, PipelineStageFlags.TransferBit);
            var zero = new ClearColorValue(0f, 0f, 0f, 0f);
            var range = new ImageSubresourceRange(ImageAspectFlags.ColorBit, 0, 1, 0, 1);
            _c.Vk.CmdClearColorImage(cb, _surface, ImageLayout.TransferDstOptimal, &zero, 1, &range);
            _c.Barrier(cb, _surface, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal,
                AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit);
        });
    }

    public void Present(Draw9Surface surface, ReadOnlySpan<uint> pixels, Draw9Rect damage)
    {
        if (_surface.Handle == 0 || surface.Gen != _gen || damage.Width <= 0 || damage.Height <= 0)
            return;
        ulong bytes = (ulong)damage.Width * (ulong)damage.Height * 4;
        Staging(bytes);
        var band = new Span<byte>((void*)_stagingMapped, (int)bytes);
        int o = 0;
        for (int y = damage.MinY; y < damage.MaxY; y++)
        foreach (uint px in pixels.Slice(y * surface.Width + damage.MinX, damage.Width))
        {
            band[o++] = (byte)(px >> 24);
            band[o++] = (byte)(px >> 16);
            band[o++] = (byte)(px >> 8);
            band[o++] = (byte)px;
        }
        UploadedBytes += (long)bytes;

        Frame(cb =>
        {
            _c.Barrier(cb, _surface, ImageLayout.ShaderReadOnlyOptimal, ImageLayout.TransferDstOptimal,
                AccessFlags.ShaderReadBit, AccessFlags.TransferWriteBit,
                PipelineStageFlags.FragmentShaderBit, PipelineStageFlags.TransferBit);
            var region = new BufferImageCopy
            {
                BufferOffset = 0,
                ImageSubresource = new ImageSubresourceLayers(ImageAspectFlags.ColorBit, 0, 0, 1),
                ImageOffset = new Offset3D(damage.MinX, damage.MinY, 0),
                ImageExtent = new Extent3D((uint)damage.Width, (uint)damage.Height, 1),
            };
            _c.Vk.CmdCopyBufferToImage(cb, _staging, _surface, ImageLayout.TransferDstOptimal, 1, &region);
            _c.Barrier(cb, _surface, ImageLayout.TransferDstOptimal, ImageLayout.ShaderReadOnlyOptimal,
                AccessFlags.TransferWriteBit, AccessFlags.ShaderReadBit,
                PipelineStageFlags.TransferBit, PipelineStageFlags.FragmentShaderBit);
        });
    }

    public void Control(Draw9PresentControl control, int arg)
    {
        switch (control)
        {
            case Draw9PresentControl.Blank:
                _blank = arg != 0;
                break;
            case Draw9PresentControl.Orient:
                _rot = ((arg % 4) + 4) % 4;
                if (_surface.Handle != 0)
                    ShowSize();
                break;
            case Draw9PresentControl.Bright:
                _bright = Math.Clamp(arg, 0, 255);
                break;
        }
        if (_surface.Handle != 0)
            Frame(null);
    }

    private void ShowSize()
    {
        if (_rot % 2 == 1)
            _target.Size(_height, _width);
        else
            _target.Size(_width, _height);
    }

    private void Staging(ulong bytes)
    {
        if (bytes <= _stagingSize)
            return;
        _c.FreeBuffer(_staging, _stagingMemory);
        ulong size = Math.Max(bytes, 64 * 1024);
        (_staging, _stagingMemory, _stagingMapped) = _c.HostBuffer(size, BufferUsageFlags.TransferSrcBit);
        _stagingSize = size;
    }

    // One frame: the prelude (an upload or a clear), then the full-screen draw into the target.
    private void Frame(Action<CommandBuffer>? prelude)
    {
        var vk = _c.Vk;
        if (!_target.Acquire(out var frame))
        {
            // Nothing to draw into, but the prelude still has to reach the surface.
            if (prelude is not null)
                _c.Now(prelude);
            return;
        }
        var cb = _cb;
        VulkanContext.Check(vk.ResetCommandBuffer(cb, 0), "vkResetCommandBuffer");
        var begin = new CommandBufferBeginInfo
        {
            SType = StructureType.CommandBufferBeginInfo,
            Flags = CommandBufferUsageFlags.OneTimeSubmitBit,
        };
        VulkanContext.Check(vk.BeginCommandBuffer(cb, &begin), "vkBeginCommandBuffer");
        prelude?.Invoke(cb);

        _c.Barrier(cb, frame.Image, ImageLayout.Undefined, ImageLayout.ColorAttachmentOptimal,
            0, AccessFlags.ColorAttachmentWriteBit,
            PipelineStageFlags.ColorAttachmentOutputBit, PipelineStageFlags.ColorAttachmentOutputBit);
        var attachment = new RenderingAttachmentInfo
        {
            SType = StructureType.RenderingAttachmentInfo,
            ImageView = frame.View,
            ImageLayout = ImageLayout.ColorAttachmentOptimal,
            LoadOp = AttachmentLoadOp.Clear,
            StoreOp = AttachmentStoreOp.Store,
            ClearValue = new ClearValue(new ClearColorValue(0f, 0f, 0f, 1f)),
        };
        var rendering = new RenderingInfo
        {
            SType = StructureType.RenderingInfo,
            RenderArea = new Rect2D(new Offset2D(0, 0), frame.Extent),
            LayerCount = 1,
            ColorAttachmentCount = 1,
            PColorAttachments = &attachment,
        };
        vk.CmdBeginRendering(cb, &rendering);
        var viewport = new Viewport(0, 0, frame.Extent.Width, frame.Extent.Height, 0, 1);
        var scissor = new Rect2D(new Offset2D(0, 0), frame.Extent);
        vk.CmdSetViewport(cb, 0, 1, &viewport);
        vk.CmdSetScissor(cb, 0, 1, &scissor);
        vk.CmdBindPipeline(cb, PipelineBindPoint.Graphics, _pipeline);
        var set = _set;
        vk.CmdBindDescriptorSets(cb, PipelineBindPoint.Graphics, _layout, 0, 1, &set, 0, null);
        var controls = new Controls
        {
            Rot = _rot,
            Blank = _blank ? 1 : 0,
            Bright = _bright,
            Width = (int)_width,
            Height = (int)_height,
        };
        vk.CmdPushConstants(cb, _layout, ShaderStageFlags.FragmentBit, 0, (uint)sizeof(Controls), &controls);
        vk.CmdDraw(cb, 3, 1, 0, 0);
        vk.CmdEndRendering(cb);
        var final = _target.Final;
        _c.Barrier(cb, frame.Image, ImageLayout.ColorAttachmentOptimal, final.Layout,
            AccessFlags.ColorAttachmentWriteBit, final.Access,
            PipelineStageFlags.ColorAttachmentOutputBit, final.Stage);
        VulkanContext.Check(vk.EndCommandBuffer(cb), "vkEndCommandBuffer");

        var fence = _fence;
        VulkanContext.Check(vk.ResetFences(_c.Device, 1, &fence), "vkResetFences");
        _target.Submit(cb, fence, frame);
        VulkanContext.Check(vk.WaitForFences(_c.Device, 1, &fence, true, ulong.MaxValue), "vkWaitForFences");
        Frames++;
    }

    private Pipeline CreatePipeline(Format format)
    {
        var vk = _c.Vk;
        var vert = Module("screen.vert.spv");
        var frag = Module("screen.frag.spv");
        var main = (byte*)Marshal.StringToHGlobalAnsi("main");
        try
        {
            var stages = stackalloc PipelineShaderStageCreateInfo[2];
            stages[0] = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.VertexBit,
                Module = vert,
                PName = main,
            };
            stages[1] = new PipelineShaderStageCreateInfo
            {
                SType = StructureType.PipelineShaderStageCreateInfo,
                Stage = ShaderStageFlags.FragmentBit,
                Module = frag,
                PName = main,
            };
            var vertexInput = new PipelineVertexInputStateCreateInfo { SType = StructureType.PipelineVertexInputStateCreateInfo };
            var assembly = new PipelineInputAssemblyStateCreateInfo
            {
                SType = StructureType.PipelineInputAssemblyStateCreateInfo,
                Topology = PrimitiveTopology.TriangleList,
            };
            var viewportState = new PipelineViewportStateCreateInfo
            {
                SType = StructureType.PipelineViewportStateCreateInfo,
                ViewportCount = 1,
                ScissorCount = 1,
            };
            var raster = new PipelineRasterizationStateCreateInfo
            {
                SType = StructureType.PipelineRasterizationStateCreateInfo,
                PolygonMode = PolygonMode.Fill,
                CullMode = CullModeFlags.None,
                FrontFace = FrontFace.CounterClockwise,
                LineWidth = 1f,
            };
            var multisample = new PipelineMultisampleStateCreateInfo
            {
                SType = StructureType.PipelineMultisampleStateCreateInfo,
                RasterizationSamples = SampleCountFlags.Count1Bit,
            };
            var blendAttachment = new PipelineColorBlendAttachmentState
            {
                BlendEnable = false,
                ColorWriteMask = ColorComponentFlags.RBit | ColorComponentFlags.GBit
                    | ColorComponentFlags.BBit | ColorComponentFlags.ABit,
            };
            var blend = new PipelineColorBlendStateCreateInfo
            {
                SType = StructureType.PipelineColorBlendStateCreateInfo,
                AttachmentCount = 1,
                PAttachments = &blendAttachment,
            };
            var dynamics = stackalloc DynamicState[] { DynamicState.Viewport, DynamicState.Scissor };
            var dynamic = new PipelineDynamicStateCreateInfo
            {
                SType = StructureType.PipelineDynamicStateCreateInfo,
                DynamicStateCount = 2,
                PDynamicStates = dynamics,
            };
            var rendering = new PipelineRenderingCreateInfo
            {
                SType = StructureType.PipelineRenderingCreateInfo,
                ColorAttachmentCount = 1,
                PColorAttachmentFormats = &format,
            };
            var info = new GraphicsPipelineCreateInfo
            {
                SType = StructureType.GraphicsPipelineCreateInfo,
                PNext = &rendering,
                StageCount = 2,
                PStages = stages,
                PVertexInputState = &vertexInput,
                PInputAssemblyState = &assembly,
                PViewportState = &viewportState,
                PRasterizationState = &raster,
                PMultisampleState = &multisample,
                PColorBlendState = &blend,
                PDynamicState = &dynamic,
                Layout = _layout,
            };
            Pipeline pipeline;
            VulkanContext.Check(vk.CreateGraphicsPipelines(_c.Device, default, 1, &info, null, &pipeline),
                "vkCreateGraphicsPipelines");
            return pipeline;
        }
        finally
        {
            Marshal.FreeHGlobal((nint)main);
            vk.DestroyShaderModule(_c.Device, vert, null);
            vk.DestroyShaderModule(_c.Device, frag, null);
        }
    }

    private ShaderModule Module(string resource)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource)
            ?? throw new VulkanException("missing shader " + resource);
        var code = new byte[stream.Length];
        stream.ReadExactly(code);
        fixed (byte* p = code)
        {
            var info = new ShaderModuleCreateInfo
            {
                SType = StructureType.ShaderModuleCreateInfo,
                CodeSize = (nuint)code.Length,
                PCode = (uint*)p,
            };
            ShaderModule module;
            VulkanContext.Check(_c.Vk.CreateShaderModule(_c.Device, &info, null, &module), "vkCreateShaderModule");
            return module;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        var vk = _c.Vk;
        _c.WaitIdle();
        _c.FreeImage(_surface, _surfaceMemory, _surfaceView);
        _c.FreeBuffer(_staging, _stagingMemory);
        vk.DestroyFence(_c.Device, _fence, null);
        var cb = _cb;
        vk.FreeCommandBuffers(_c.Device, _c.Pool, 1, &cb);
        vk.DestroyDescriptorPool(_c.Device, _descriptorPool, null);
        vk.DestroySampler(_c.Device, _sampler, null);
        vk.DestroyPipeline(_c.Device, _pipeline, null);
        vk.DestroyPipelineLayout(_c.Device, _layout, null);
        vk.DestroyDescriptorSetLayout(_c.Device, _setLayout, null);
    }
}
