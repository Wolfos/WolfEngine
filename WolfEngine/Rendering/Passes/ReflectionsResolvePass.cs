using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// Resolves stochastically sampled ray traced reflections at full resolution. Each pixel reuses the GGX-drawn rays of
/// the trace pixels around it, weighted by its own lobe over the density each ray was drawn with, and writes
/// lobe-weighted incident radiance with the roughness fade for deferred lighting. Takes the place of
/// <see cref="ReflectionsUpsamplePass"/> when <see cref="RayTracedReflectionSampling.Stochastic"/> is selected, at
/// any trace resolution. See reflections_resolve.compute.slang.
/// </summary>
internal sealed class ReflectionsResolvePass
{
	private readonly ComputeKernel _kernel;
	private readonly BindlessResourceRegistry _bindlessRegistry;
	private readonly Action<RenderGraphContext> _execute;
	private uint _frameIndex;

	public ReflectionsResolvePass(ShaderSource shaderSource, BindlessResourceRegistry bindlessRegistry)
	{
		ArgumentNullException.ThrowIfNull(shaderSource);

		_kernel = new ComputeKernel(shaderSource, EngineShaderPrograms.ReflectionsResolve, "ReflectionsResolveCS");
		_bindlessRegistry = bindlessRegistry ?? throw new ArgumentNullException(nameof(bindlessRegistry));
		_execute = Execute;
	}

	/// <summary>Adds the Reflections Resolve node: the trace's rays and radiance to full-resolution radiance.</summary>
	internal void AddNodes(RenderGraph graph, in RenderViewResources resources)
	{
		graph.AddPass("Reflections Resolve", PassKind.Compute)
			.ReadTexture(resources.GBufferDepth, ResourceState.ShaderResource)
			.ReadTexture(resources.GBufferNormal, ResourceState.ShaderResource)
			.ReadTexture(resources.GBufferMaterial, ResourceState.ShaderResource)
			.ReadTexture(resources.ReflectionsTrace, ResourceState.ShaderResource)
			.ReadTexture(resources.ReflectionsRayData, ResourceState.ShaderResource)
			.WriteTexture(OutputHandle(resources), ResourceState.UnorderedAccess)
			.SetExecute(_execute);
	}

	/// <summary>The accumulation's input when it runs, else the radiance deferred lighting reads.</summary>
	private static RenderGraphResourceHandle OutputHandle(in RenderViewResources resources)
	{
		return resources.ReflectionsResolved.IsValid
			? resources.ReflectionsResolved
			: resources.ReflectionsRadiance;
	}

	private void Execute(RenderGraphContext context)
	{
		var config = BuildConfig(context, context.ViewState.FrameResources, context.Device);
		Record(context, in config, context.SceneData);
		_frameIndex++;
	}

	private ReflectionsResolvePassConfig BuildConfig(
		RenderGraphContext context,
		RenderViewResources resources,
		IGfxDevice device)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(device);

		var pipeline = _kernel.GetPipeline(device);
		_bindlessRegistry.EnsureInitialized(device);
		var trace = context.GetTexture(resources.ReflectionsTrace);
		var settings = resources.Config.Reflections.RayTracedSettings;
		return new ReflectionsResolvePassConfig
		{
			Pipeline = pipeline,
			Depth = _bindlessRegistry.RegisterDepthTexture(context.GetTexture(resources.GBufferDepth)),
			Normal = _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.GBufferNormal)),
			Material = _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.GBufferMaterial)),
			TraceRadiance = _bindlessRegistry.GetTextureHandle(trace),
			RayData = _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.ReflectionsRayData)),
			Output = _bindlessRegistry.RegisterRwTexture(context.GetTexture(OutputHandle(resources))),
			OutputHitDistance = resources.ReflectionsResolved.IsValid,
			FullResolution = resources.SceneFramebufferSize,
			TraceResolution = new Int2(trace.Descriptor.Width, trace.Descriptor.Height),
			MaxRoughness = Math.Clamp(settings.MaxRoughness, 0.001f, 1.0f),
			Sharpness = Math.Max(settings.UpsampleSharpness, 0.001f),
			FrameIndex = _frameIndex
		};
	}

	private void Record(RenderGraphContext context, in ReflectionsResolvePassConfig config, SceneDrawData sceneData)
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
		bindlessWriter.SetUInt("traceRadianceHandle", config.TraceRadiance.Value);
		bindlessWriter.SetUInt("rayDataHandle", config.RayData.Value);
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

		var settingsWriter = _kernel.Writer("ResolveSettings");
		settingsWriter.Clear();
		settingsWriter.SetUInt("fullResolutionX", (uint)Math.Max(config.FullResolution.X, 1));
		settingsWriter.SetUInt("fullResolutionY", (uint)Math.Max(config.FullResolution.Y, 1));
		settingsWriter.SetUInt("traceResolutionX", (uint)Math.Max(config.TraceResolution.X, 1));
		settingsWriter.SetUInt("traceResolutionY", (uint)Math.Max(config.TraceResolution.Y, 1));
		settingsWriter.SetFloat("maxRoughness", config.MaxRoughness);
		settingsWriter.SetFloat("sharpness", config.Sharpness);
		settingsWriter.SetUInt("frameIndex", config.FrameIndex);
		settingsWriter.SetUInt("outputHitDistance", config.OutputHitDistance ? 1u : 0u);
		commandList.SetComputeConstants(settingsWriter.RegisterIndex, settingsWriter.AsBytes());

		var (dispatchX, dispatchY, dispatchZ) = _kernel.ThreadGroupSize.GetDispatchGroupCount(
			(uint)Math.Max(config.FullResolution.X, 1),
			(uint)Math.Max(config.FullResolution.Y, 1));
		commandList.Dispatch(dispatchX, dispatchY, dispatchZ);
	}
}
