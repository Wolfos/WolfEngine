using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// Builds the mip chain that screen-space tracing samples for rough reflections. The chain is
/// persistent across frames so reflections can read last frame's shaded color while they run
/// ahead of deferred lighting.
/// </summary>
internal sealed class ColorPyramidPass
{
	public enum Stage { Copy, Downsample }

	private readonly ComputeKernel[] _kernels;
	private readonly BindlessResourceRegistry _bindlessRegistry;
	private DescriptorHandle _linearSampler = DescriptorHandle.Invalid;

	public ColorPyramidPass(ShaderSource shaderSource, BindlessResourceRegistry bindlessRegistry)
	{
		ArgumentNullException.ThrowIfNull(shaderSource);

		_kernels =
		[
			new ComputeKernel(shaderSource, EngineShaderPrograms.ColorPyramid, "ColorPyramidCopyCS"),
			new ComputeKernel(shaderSource, EngineShaderPrograms.ColorPyramid, "ColorPyramidDownsampleCS")
		];
		_bindlessRegistry = bindlessRegistry ?? throw new ArgumentNullException(nameof(bindlessRegistry));
	}

	/// <summary>
	/// Adds a node per pyramid level: level 0 copies the finished HDR scene colour, and each later level
	/// downsamples the one before. Next frame's reflections sample the result as shaded, pre-filtered radiance.
	/// </summary>
	internal void AddNodes(RenderGraph graph, in RenderViewResources resources)
	{
		var levels = resources.ColorPyramidLevels ?? [];
		for (var level = 0; level < levels.Length; level++)
		{
			var stage = level == 0 ? Stage.Copy : Stage.Downsample;
			var source = level == 0
				? resources.LightingBuffer
				: levels[level - 1];
			var output = levels[level];
			graph.AddPass(CachedNames.Numbered("Color Pyramid", level), PassKind.Compute)
				.ReadTexture(source, ResourceState.ShaderResource)
				.WriteTexture(output, ResourceState.UnorderedAccess)
				.SetExecute(context => Execute(context, stage, source, output));
		}
	}

	private void Execute(
		RenderGraphContext context,
		Stage stage,
		RenderGraphResourceHandle source,
		RenderGraphResourceHandle output)
	{
		var config = BuildConfig(context, context.Device, stage, source, output);
		Record(context, stage, in config);
	}

	private ColorPyramidPassConfig BuildConfig(
		RenderGraphContext context,
		IGfxDevice device,
		Stage stage,
		RenderGraphResourceHandle sourceHandle,
		RenderGraphResourceHandle outputHandle)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(device);

		var pipeline = _kernels[(int)stage].GetPipeline(device);
		_bindlessRegistry.EnsureInitialized(device);
		if (_linearSampler.IsValid == false)
		{
			_linearSampler = _bindlessRegistry.GetSamplerHandle(new SamplerDescriptor(
				FilterMode.Bilinear, AddressMode.Clamp, AddressMode.Clamp, AddressMode.Clamp));
		}

		var source = context.GetTexture(sourceHandle);
		var output = context.GetTexture(outputHandle);
		return new ColorPyramidPassConfig
		{
			Pipeline = pipeline,
			SourceHandle = _bindlessRegistry.GetTextureHandle(source),
			OutputHandle = _bindlessRegistry.RegisterRwTexture(output),
			LinearSampler = _linearSampler,
			SourceSize = new Int2(source.Descriptor.Width, source.Descriptor.Height),
			OutputSize = new Int2(output.Descriptor.Width, output.Descriptor.Height)
		};
	}

	private void Record(RenderGraphContext context, Stage stage, in ColorPyramidPassConfig config)
	{
		ArgumentNullException.ThrowIfNull(context);

		var index = (int)stage;
		var commandList = context.CommandList;
		commandList.BindPipeline(config.Pipeline);

		var bindlessWriter = _kernels[index].Writer("BindlessHandles");
		bindlessWriter.Clear();
		bindlessWriter.SetUInt("sourceHandle", config.SourceHandle.Value);
		bindlessWriter.SetUInt("outputHandle", config.OutputHandle.Value);
		bindlessWriter.SetUInt("samplerHandle", config.LinearSampler.Value);
		commandList.SetComputeConstants(bindlessWriter.RegisterIndex, bindlessWriter.AsBytes());

		var settingsWriter = _kernels[index].Writer("ColorPyramidSettings");
		settingsWriter.Clear();
		settingsWriter.SetUInt("sourceSizeX", (uint)Math.Max(config.SourceSize.X, 1));
		settingsWriter.SetUInt("sourceSizeY", (uint)Math.Max(config.SourceSize.Y, 1));
		settingsWriter.SetUInt("outputSizeX", (uint)Math.Max(config.OutputSize.X, 1));
		settingsWriter.SetUInt("outputSizeY", (uint)Math.Max(config.OutputSize.Y, 1));
		commandList.SetComputeConstants(settingsWriter.RegisterIndex, settingsWriter.AsBytes());

		var threadGroupSize = _kernels[index].ThreadGroupSize;
		var (dispatchX, dispatchY, dispatchZ) = threadGroupSize.GetDispatchGroupCount(
			(uint)Math.Max(config.OutputSize.X, 1),
			(uint)Math.Max(config.OutputSize.Y, 1));
		commandList.Dispatch(dispatchX, dispatchY, dispatchZ);
	}
}
