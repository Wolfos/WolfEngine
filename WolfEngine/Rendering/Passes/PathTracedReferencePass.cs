using System.Numerics;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// Path traces the indirect diffuse light that the DDGI probes and the final gather approximate, one path per pixel per
/// frame, and averages it while the view stands still. Deferred lighting uses it in place of the final gather, so the
/// result is the ordinary image with correct indirect diffuse light, to compare the real one with. Runs only while the
/// path traced reference debug view is selected. See docs/path-traced-reference.md.
/// </summary>
internal sealed class PathTracedReferencePass
{
	private const RayTracingSceneRebuildReason SceneChangeReasons =
		RayTracingSceneRebuildReason.Bootstrap |
		RayTracingSceneRebuildReason.Add |
		RayTracingSceneRebuildReason.Remove |
		RayTracingSceneRebuildReason.Transform |
		RayTracingSceneRebuildReason.Mesh;

	private readonly ComputeKernel _kernel;
	private readonly BindlessResourceRegistry _bindlessRegistry;
	private readonly IRenderer _renderer;
	private readonly GpuDrawResources _gpuDrawResources;
	private readonly RayTracingScene _rayTracingScene;
	private readonly Action<RenderGraphContext> _execute;
	private DescriptorHandle _linearSampler = DescriptorHandle.Invalid;

	internal PathTracedReferencePass(
		ShaderSource shaderSource,
		BindlessResourceRegistry bindlessRegistry,
		IRenderer renderer,
		GpuDrawResources gpuDrawResources,
		RayTracingScene rayTracingScene)
	{
		ArgumentNullException.ThrowIfNull(shaderSource);

		_kernel = new ComputeKernel(shaderSource, EngineShaderPrograms.PathTracedReference, "PathTracedReferenceCS");
		_bindlessRegistry = bindlessRegistry ?? throw new ArgumentNullException(nameof(bindlessRegistry));
		_renderer = renderer ?? throw new ArgumentNullException(nameof(renderer));
		_gpuDrawResources = gpuDrawResources ?? throw new ArgumentNullException(nameof(gpuDrawResources));
		_rayTracingScene = rayTracingScene ?? throw new ArgumentNullException(nameof(rayTracingScene));
		_execute = Execute;
	}

	/// <summary>What the average is only valid for. A change of any of it restarts the average.</summary>
	internal readonly record struct AccumulationKey(
		Matrix4x4 UnjitteredViewProjection,
		Vector3 CameraOrigin,
		Vector3 LightDirection,
		Vector3 LightColorIntensity);

	private sealed class ViewAccumulation
	{
		public AccumulationKey? Key;
	}

	/// <summary>Whether this frame may add to the average instead of restarting it.</summary>
	internal static bool CanAccumulate(
		bool historyValid,
		AccumulationKey? previousKey,
		AccumulationKey key,
		RayTracingSceneRebuildReason topLevelRebuildReason)
	{
		return historyValid &&
		       previousKey == key &&
		       (topLevelRebuildReason & SceneChangeReasons) == RayTracingSceneRebuildReason.None;
	}

	/// <summary>
	/// The average so far, in full 32-bit precision so that thousands of samples still add up: red and green in the
	/// first slot, blue and the sample count in the second.
	/// </summary>
	internal static class HistorySlot
	{
		public const int RedGreen = 0;
		public const int BlueCount = 1;
		public const int Count = 2;
	}

	internal static TextureDescriptor DescribeHistory(Int2 size, int slot)
	{
		return new TextureDescriptor(
			size.X,
			size.Y,
			TextureFormat.Rg32Float,
			TextureUsage.ShaderResource | TextureUsage.UnorderedAccess,
			new ColorRGBA(0.0f, 0.0f, 0.0f, 0.0f));
	}

	internal void AddNodes(
		RenderGraph graph,
		in RenderViewResources resources,
		in RenderFrameSharedResources sharedResources,
		ViewHistory<Int2> history)
	{
		graph.AddPass("Path Traced Reference", PassKind.Compute)
			.ReadTexture(resources.GBufferDepth, ResourceState.ShaderResource)
			.ReadTexture(resources.GBufferNormal, ResourceState.ShaderResource)
			.ReadTexture(history.Previous(HistorySlot.RedGreen), ResourceState.ShaderResource)
			.ReadTexture(history.Previous(HistorySlot.BlueCount), ResourceState.ShaderResource)
			.WriteTexture(history.Current(HistorySlot.RedGreen), ResourceState.UnorderedAccess)
			.WriteTexture(history.Current(HistorySlot.BlueCount), ResourceState.UnorderedAccess)
			.WriteTexture(resources.DdgiFinalGatherIrradiance, ResourceState.UnorderedAccess)
			.ReadSkyLighting(resources, sharedResources)
			.SetExecute(_execute);
	}

	private void Execute(RenderGraphContext context)
	{
		var view = context.ViewState;
		var resources = view.FrameResources;
		var history = view.PathTracedReferenceHistory;
		var sceneData = context.SceneData;
		var rayTracing = _rayTracingScene.Resources;
		var light = DdgiPass.GetPrimaryDirectionalLight(sceneData);

		var accumulation = view.GetPassState<ViewAccumulation>();
		var key = new AccumulationKey(
			sceneData.UnjitteredViewProjection,
			sceneData.CameraOrigin,
			light.Direction,
			light.ColorIntensity);
		var accumulates = CanAccumulate(
			history.IsValid,
			accumulation.Key,
			key,
			rayTracing.LastStats.TopLevelRebuildReason);
		accumulation.Key = key;

		var device = context.Device;
		var pipeline = _kernel.GetPipeline(device);
		_bindlessRegistry.EnsureInitialized(device);
		if (_linearSampler.IsValid == false)
		{
			_linearSampler = _bindlessRegistry.GetSamplerHandle(
				new SamplerDescriptor(FilterMode.Bilinear, AddressMode.Clamp, AddressMode.Clamp, AddressMode.Clamp));
		}

		var commandList = context.CommandList;
		commandList.BindPipeline(pipeline);

		var bindlessWriter = _kernel.Writer("BindlessHandles");
		bindlessWriter.Clear();
		bindlessWriter.SetUInt(
			"depthHandle",
			_bindlessRegistry.RegisterDepthTexture(context.GetTexture(resources.GBufferDepth)).Value);
		bindlessWriter.SetUInt("normalHandle", ReadHandle(context, resources.GBufferNormal));
		bindlessWriter.SetUInt("outputHandle", WriteHandle(context, resources.DdgiFinalGatherIrradiance));
		resources.SkyEnvironment.Resolve(context, _bindlessRegistry).Write(bindlessWriter);
		bindlessWriter.SetUInt("samplerHandle", _linearSampler.Value);
		bindlessWriter.SetUInt("errorTextureHandle", _bindlessRegistry.ErrorTextureHandle.Value);
		bindlessWriter.SetUInt(
			"accumulationRedGreenReadHandle",
			ReadHandle(context, history.Previous(HistorySlot.RedGreen)));
		bindlessWriter.SetUInt(
			"accumulationBlueCountReadHandle",
			ReadHandle(context, history.Previous(HistorySlot.BlueCount)));
		bindlessWriter.SetUInt(
			"accumulationRedGreenWriteHandle",
			WriteHandle(context, history.Current(HistorySlot.RedGreen)));
		bindlessWriter.SetUInt(
			"accumulationBlueCountWriteHandle",
			WriteHandle(context, history.Current(HistorySlot.BlueCount)));
		commandList.SetComputeConstants(bindlessWriter.RegisterIndex, bindlessWriter.AsBytes());

		var cameraWriter = _kernel.Writer("CameraParams");
		cameraWriter.Clear();
		cameraWriter.SetMatrix4x4("camera.invViewProjection", sceneData.InverseViewProjection);
		cameraWriter.SetVector3("camera.cameraOrigin", sceneData.CameraOrigin);
		commandList.SetComputeConstants(cameraWriter.RegisterIndex, cameraWriter.AsBytes());

		var size = resources.SceneFramebufferSize;
		var settingsWriter = _kernel.Writer("ReferenceSettings");
		settingsWriter.Clear();
		settingsWriter.SetUInt("framebufferSizeX", (uint)Math.Max(size.X, 1));
		settingsWriter.SetUInt("framebufferSizeY", (uint)Math.Max(size.Y, 1));
		settingsWriter.SetUInt("accumulationValid", accumulates ? 1u : 0u);
		settingsWriter.SetVector4("directLightDirection", new Vector4(light.Direction, 0.0f));
		settingsWriter.SetVector4("directLightColorIntensity", new Vector4(light.ColorIntensity, 0.0f));
		commandList.SetComputeConstants(settingsWriter.RegisterIndex, settingsWriter.AsBytes());

		BindScene(commandList, rayTracing);

		var (dispatchX, dispatchY, dispatchZ) = _kernel.ThreadGroupSize.GetDispatchGroupCount(
			(uint)Math.Max(size.X, 1),
			(uint)Math.Max(size.Y, 1));
		commandList.Dispatch(dispatchX, dispatchY, dispatchZ);
	}

	private void BindScene(IGfxCommandList commandList, IRayTracingSceneResources rayTracing)
	{
		var accelerationStructure = Require(rayTracing.TopLevelAccelerationStructure, "top-level acceleration structure");
		commandList.SynchronizeAccelerationStructureBuildForComputeRead(accelerationStructure);
		commandList.SetComputeAccelerationStructure(3, accelerationStructure);
		commandList.SetComputeReadOnlyBuffer(4, Require(_gpuDrawResources.InstanceBuffer, "instance buffer"));
		commandList.SetComputeReadOnlyBuffer(5, Require(_gpuDrawResources.MaterialBuffer, "material buffer"));
		commandList.SetComputeReadOnlyBuffer(
			6,
			Require(rayTracing.InstanceIndexToInstanceHandleBuffer, "ray tracing instance table"));
		commandList.SetComputeReadOnlyBuffer(7, Require(_gpuDrawResources.MeshBuffer, "mesh buffer"));
		commandList.SetComputeReadOnlyBuffer(8, Require(_renderer.GetPackedMeshVertexBuffer(), "packed vertex buffer"));
		commandList.SetComputeReadOnlyBuffer(9, Require(_renderer.GetPackedMeshIndexBuffer(), "packed index buffer"));
		commandList.SetComputeReadOnlyBuffer(10, Require(_gpuDrawResources.TerrainMaterialBuffer, "terrain material buffer"));
		commandList.SetComputeReadOnlyBuffer(11, Require(_gpuDrawResources.TerrainLayerBuffer, "terrain layer buffer"));
		commandList.SetComputeReadOnlyBuffer(
			12,
			Require(rayTracing.InstanceIndexToTerrainRayTracingResolutionBuffer, "ray tracing terrain table"));
	}

	private static T Require<T>(T? resource, string name) where T : class
	{
		return resource ?? throw new InvalidOperationException($"The path traced reference requires the {name}.");
	}

	private uint ReadHandle(RenderGraphContext context, RenderGraphResourceHandle handle)
	{
		return _bindlessRegistry.GetTextureHandle(context.GetTexture(handle)).Value;
	}

	private uint WriteHandle(RenderGraphContext context, RenderGraphResourceHandle handle)
	{
		return _bindlessRegistry.RegisterRwTexture(context.GetTexture(handle)).Value;
	}
}
