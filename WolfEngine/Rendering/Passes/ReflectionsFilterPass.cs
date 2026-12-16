using System.Numerics;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// Spatially filters accumulated stochastic reflections with an edge-avoiding a-trous wavelet transform, one dispatch
/// per level with the tap spacing doubling. Each pixel blurs within its own GGX lobe's footprint on screen, so mirrors
/// stay sharp and rough reflections smooth out, and by how noisy accumulation says it still is. The last level writes
/// the radiance deferred lighting reads. See reflections_filter.compute.slang.
/// </summary>
internal sealed class ReflectionsFilterPass
{
	/// <summary>Levels per frame. With a 3x3 kernel, four reach 15 pixels to each side.</summary>
	public const int LevelCount = 4;

	private readonly ComputeKernel _kernel;
	private readonly BindlessResourceRegistry _bindlessRegistry;
	private readonly Action<RenderGraphContext>[] _levelExecutes;

	public ReflectionsFilterPass(ShaderSource shaderSource, BindlessResourceRegistry bindlessRegistry)
	{
		ArgumentNullException.ThrowIfNull(shaderSource);

		_kernel = new ComputeKernel(shaderSource, EngineShaderPrograms.ReflectionsFilter, "ReflectionsFilterCS");
		_bindlessRegistry = bindlessRegistry ?? throw new ArgumentNullException(nameof(bindlessRegistry));
		_levelExecutes = new Action<RenderGraphContext>[LevelCount];
		for (var level = 0; level < LevelCount; level++)
		{
			var capturedLevel = level;
			_levelExecutes[level] = context => Execute(context, capturedLevel);
		}
	}

	/// <summary>Adds one Reflections Filter node per level.</summary>
	internal void AddNodes(RenderGraph graph, in RenderViewResources resources)
	{
		for (var level = 0; level < LevelCount; level++)
		{
			graph.AddPass($"Reflections Filter {level}", PassKind.Compute)
				.ReadTexture(resources.GBufferDepth, ResourceState.ShaderResource)
				.ReadTexture(resources.GBufferNormal, ResourceState.ShaderResource)
				.ReadTexture(resources.GBufferMaterial, ResourceState.ShaderResource)
				.ReadTexture(resources.ReflectionsResolved, ResourceState.ShaderResource)
				.ReadTexture(SourceHandle(resources, level), ResourceState.ShaderResource)
				.WriteTexture(OutputHandle(resources, level), ResourceState.UnorderedAccess)
				.SetExecute(_levelExecutes[level]);
		}
	}

	/// <summary>Levels ping-pong between the accumulated target and the scratch target; the last writes the radiance.</summary>
	private static RenderGraphResourceHandle OutputHandle(in RenderViewResources resources, int level)
	{
		if (level == LevelCount - 1)
		{
			return resources.ReflectionsRadiance;
		}

		return level % 2 == 0
			? resources.ReflectionsFilterScratch
			: resources.ReflectionsAccumulated;
	}

	private static RenderGraphResourceHandle SourceHandle(in RenderViewResources resources, int level)
	{
		return level == 0
			? resources.ReflectionsAccumulated
			: OutputHandle(resources, level - 1);
	}

	private void Execute(RenderGraphContext context, int level)
	{
		var config = BuildConfig(context, context.ViewState.FrameResources, context.Device, context.SceneData, level);
		Record(context, in config, context.SceneData);
	}

	private ReflectionsFilterPassConfig BuildConfig(
		RenderGraphContext context,
		RenderViewResources resources,
		IGfxDevice device,
		SceneDrawData sceneData,
		int level)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(device);
		ArgumentNullException.ThrowIfNull(sceneData);

		if (Matrix4x4.Invert(sceneData.InverseProjection, out var projection) == false)
		{
			throw new InvalidOperationException("Reflections filter projection parameters could not be reconstructed.");
		}

		var pipeline = _kernel.GetPipeline(device);
		_bindlessRegistry.EnsureInitialized(device);
		return new ReflectionsFilterPassConfig
		{
			Pipeline = pipeline,
			Depth = _bindlessRegistry.RegisterDepthTexture(context.GetTexture(resources.GBufferDepth)),
			Normal = _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.GBufferNormal)),
			Material = _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.GBufferMaterial)),
			Resolved = _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.ReflectionsResolved)),
			Source = _bindlessRegistry.GetTextureHandle(context.GetTexture(SourceHandle(resources, level))),
			Output = _bindlessRegistry.RegisterRwTexture(context.GetTexture(OutputHandle(resources, level))),
			FullResolution = resources.SceneFramebufferSize,
			StepSize = 1 << level,
			FinalLevel = level == LevelCount - 1,
			MaxRoughness = Math.Clamp(resources.Config.Reflections.RayTracedSettings.MaxRoughness, 0.001f, 1.0f),
			PixelsPerUnitAtUnitDistance = 0.5f * Math.Max(resources.SceneFramebufferSize.Y, 1) * MathF.Abs(projection.M22)
		};
	}

	private void Record(RenderGraphContext context, in ReflectionsFilterPassConfig config, SceneDrawData sceneData)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(sceneData);

		var commandList = context.CommandList;
		commandList.BindPipeline(config.Pipeline);

		var bindlessWriter = _kernel.Writer("BindlessHandles");
		bindlessWriter.Clear();
		bindlessWriter.SetUInt("depthHandle", config.Depth.Value);
		bindlessWriter.SetUInt("normalHandle", config.Normal.Value);
		bindlessWriter.SetUInt("materialHandle", config.Material.Value);
		bindlessWriter.SetUInt("resolvedHandle", config.Resolved.Value);
		bindlessWriter.SetUInt("sourceHandle", config.Source.Value);
		bindlessWriter.SetUInt("outputHandle", config.Output.Value);
		commandList.SetComputeConstants(bindlessWriter.RegisterIndex, bindlessWriter.AsBytes());

		var cameraWriter = _kernel.Writer("CameraParams");
		cameraWriter.Clear();
		cameraWriter.SetMatrix4x4("camera.invProjection", sceneData.InverseProjection);
		cameraWriter.SetMatrix4x4("camera.invViewProjection", sceneData.InverseViewProjection);
		cameraWriter.SetVector3("camera.cameraOrigin", sceneData.CameraOrigin);
		cameraWriter.SetMatrix4x4("camera.viewMatrix", sceneData.ViewMatrix);
		cameraWriter.SetFloat("camera.nearPlane", sceneData.NearPlane);
		cameraWriter.SetFloat("camera.farPlane", sceneData.FarPlane);
		cameraWriter.SetUInt("camera.frameSizeX", (uint)Math.Max(sceneData.SceneFramebufferSize.X, 1));
		cameraWriter.SetUInt("camera.frameSizeY", (uint)Math.Max(sceneData.SceneFramebufferSize.Y, 1));
		commandList.SetComputeConstants(cameraWriter.RegisterIndex, cameraWriter.AsBytes());

		var settingsWriter = _kernel.Writer("FilterSettings");
		settingsWriter.Clear();
		settingsWriter.SetUInt("fullResolutionX", (uint)Math.Max(config.FullResolution.X, 1));
		settingsWriter.SetUInt("fullResolutionY", (uint)Math.Max(config.FullResolution.Y, 1));
		settingsWriter.SetUInt("stepSize", (uint)Math.Max(config.StepSize, 1));
		settingsWriter.SetUInt("finalLevel", config.FinalLevel ? 1u : 0u);
		settingsWriter.SetFloat("maxRoughness", config.MaxRoughness);
		settingsWriter.SetFloat("pixelsPerUnitAtUnitDistance", config.PixelsPerUnitAtUnitDistance);
		commandList.SetComputeConstants(settingsWriter.RegisterIndex, settingsWriter.AsBytes());

		var (dispatchX, dispatchY, dispatchZ) = _kernel.ThreadGroupSize.GetDispatchGroupCount(
			(uint)Math.Max(config.FullResolution.X, 1),
			(uint)Math.Max(config.FullResolution.Y, 1));
		commandList.Dispatch(dispatchX, dispatchY, dispatchZ);
	}
}
