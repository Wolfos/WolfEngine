using System.Numerics;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// Accumulates resolved stochastic reflections over frames at full resolution. Each pixel reprojects last frame's
/// result both with its surface and with its reflected image, keeps whichever agrees with this frame's neighbourhood,
/// clamps it to that neighbourhood and blends this frame in. Runs after <see cref="ReflectionsResolvePass"/> and writes
/// accumulated radiance with its variance for <see cref="ReflectionsFilterPass"/>. See reflections_temporal.compute.slang.
/// </summary>
internal sealed class ReflectionsTemporalPass
{
	private readonly ComputeKernel _kernel;
	private readonly BindlessResourceRegistry _bindlessRegistry;
	private readonly Action<RenderGraphContext> _execute;

	public ReflectionsTemporalPass(ShaderSource shaderSource, BindlessResourceRegistry bindlessRegistry)
	{
		ArgumentNullException.ThrowIfNull(shaderSource);

		_kernel = new ComputeKernel(shaderSource, EngineShaderPrograms.ReflectionsTemporal, "ReflectionsTemporalCS");
		_bindlessRegistry = bindlessRegistry ?? throw new ArgumentNullException(nameof(bindlessRegistry));
		_execute = Execute;
	}

	/// <summary>Adds the Reflections Temporal node.</summary>
	internal void AddNodes(RenderGraph graph, in RenderViewResources resources)
	{
		var historyRead = resources.ReflectionHistoryRead
			?? throw new InvalidOperationException("Reflection accumulation requires its history.");
		var historyWrite = resources.ReflectionHistoryWrite
			?? throw new InvalidOperationException("Reflection accumulation requires its history.");
		graph.AddPass("Reflections Temporal", PassKind.Compute)
			.ReadTexture(resources.GBufferDepth, ResourceState.ShaderResource)
			.ReadTexture(resources.GBufferNormal, ResourceState.ShaderResource)
			.ReadTexture(resources.GBufferMaterial, ResourceState.ShaderResource)
			.ReadTexture(resources.GBufferVelocity, ResourceState.ShaderResource)
			.ReadTexture(resources.ReflectionsResolved, ResourceState.ShaderResource)
			.ReadTexture(historyRead[ReflectionHistorySlot.Color], ResourceState.ShaderResource)
			.ReadTexture(historyRead[ReflectionHistorySlot.Moments], ResourceState.ShaderResource)
			.ReadTexture(historyRead[ReflectionHistorySlot.Guide], ResourceState.ShaderResource)
			.WriteTexture(resources.ReflectionsAccumulated, ResourceState.UnorderedAccess)
			.WriteTexture(historyWrite[ReflectionHistorySlot.Color], ResourceState.UnorderedAccess)
			.WriteTexture(historyWrite[ReflectionHistorySlot.Moments], ResourceState.UnorderedAccess)
			.WriteTexture(historyWrite[ReflectionHistorySlot.Guide], ResourceState.UnorderedAccess)
			.SetExecute(_execute);
	}

	private void Execute(RenderGraphContext context)
	{
		var config = BuildConfig(context, context.ViewState.FrameResources, context.Device, context.SceneData);
		Record(context, in config, context.SceneData);
	}

	private ReflectionsTemporalPassConfig BuildConfig(
		RenderGraphContext context,
		RenderViewResources resources,
		IGfxDevice device,
		SceneDrawData sceneData)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(device);
		ArgumentNullException.ThrowIfNull(sceneData);

		var pipeline = _kernel.GetPipeline(device);
		_bindlessRegistry.EnsureInitialized(device);
		var historyRead = resources.ReflectionHistoryRead!;
		var historyWrite = resources.ReflectionHistoryWrite!;
		return new ReflectionsTemporalPassConfig
		{
			Pipeline = pipeline,
			Depth = _bindlessRegistry.RegisterDepthTexture(context.GetTexture(resources.GBufferDepth)),
			Normal = _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.GBufferNormal)),
			Material = _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.GBufferMaterial)),
			Velocity = _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.GBufferVelocity)),
			Resolved = _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.ReflectionsResolved)),
			ColorHistoryRead = _bindlessRegistry.GetTextureHandle(context.GetTexture(historyRead[ReflectionHistorySlot.Color])),
			MomentsHistoryRead = _bindlessRegistry.GetTextureHandle(context.GetTexture(historyRead[ReflectionHistorySlot.Moments])),
			GuideHistoryRead = _bindlessRegistry.GetTextureHandle(context.GetTexture(historyRead[ReflectionHistorySlot.Guide])),
			Output = _bindlessRegistry.RegisterRwTexture(context.GetTexture(resources.ReflectionsAccumulated)),
			ColorHistoryWrite = _bindlessRegistry.RegisterRwTexture(context.GetTexture(historyWrite[ReflectionHistorySlot.Color])),
			MomentsHistoryWrite = _bindlessRegistry.RegisterRwTexture(context.GetTexture(historyWrite[ReflectionHistorySlot.Moments])),
			GuideHistoryWrite = _bindlessRegistry.RegisterRwTexture(context.GetTexture(historyWrite[ReflectionHistorySlot.Guide])),
			FullResolution = resources.SceneFramebufferSize,
			MaxRoughness = Math.Clamp(resources.Config.Reflections.RayTracedSettings.MaxRoughness, 0.001f, 1.0f),
			HistoryValid = resources.ReflectionHistoryValid && sceneData.ResetHistory == false
		};
	}

	private void Record(RenderGraphContext context, in ReflectionsTemporalPassConfig config, SceneDrawData sceneData)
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
		bindlessWriter.SetUInt("velocityHandle", config.Velocity.Value);
		bindlessWriter.SetUInt("resolvedHandle", config.Resolved.Value);
		bindlessWriter.SetUInt("colorHistoryReadHandle", config.ColorHistoryRead.Value);
		bindlessWriter.SetUInt("momentsHistoryReadHandle", config.MomentsHistoryRead.Value);
		bindlessWriter.SetUInt("guideHistoryReadHandle", config.GuideHistoryRead.Value);
		bindlessWriter.SetUInt("outputHandle", config.Output.Value);
		bindlessWriter.SetUInt("colorHistoryWriteHandle", config.ColorHistoryWrite.Value);
		bindlessWriter.SetUInt("momentsHistoryWriteHandle", config.MomentsHistoryWrite.Value);
		bindlessWriter.SetUInt("guideHistoryWriteHandle", config.GuideHistoryWrite.Value);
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

		if (Matrix4x4.Invert(sceneData.InverseProjection, out var projection) == false)
		{
			throw new InvalidOperationException("Reflections temporal projection parameters could not be reconstructed.");
		}

		var settingsWriter = _kernel.Writer("TemporalSettings");
		settingsWriter.Clear();
		settingsWriter.SetMatrix4x4("previousViewProjection", sceneData.PreviousViewProjection);
		settingsWriter.SetFloat("previousCameraOriginX", sceneData.PreviousCameraOrigin.X);
		settingsWriter.SetFloat("previousCameraOriginY", sceneData.PreviousCameraOrigin.Y);
		settingsWriter.SetFloat("previousCameraOriginZ", sceneData.PreviousCameraOrigin.Z);
		settingsWriter.SetUInt("historyValid", config.HistoryValid ? 1u : 0u);
		settingsWriter.SetUInt("fullResolutionX", (uint)Math.Max(config.FullResolution.X, 1));
		settingsWriter.SetUInt("fullResolutionY", (uint)Math.Max(config.FullResolution.Y, 1));
		settingsWriter.SetFloat("projZBias", projection.M33);
		settingsWriter.SetFloat("projZScale", projection.M43);
		settingsWriter.SetFloat("maxRoughness", config.MaxRoughness);
		commandList.SetComputeConstants(settingsWriter.RegisterIndex, settingsWriter.AsBytes());

		var (dispatchX, dispatchY, dispatchZ) = _kernel.ThreadGroupSize.GetDispatchGroupCount(
			(uint)Math.Max(config.FullResolution.X, 1),
			(uint)Math.Max(config.FullResolution.Y, 1));
		commandList.Dispatch(dispatchX, dispatchY, dispatchZ);
	}
}
