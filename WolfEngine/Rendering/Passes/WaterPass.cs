using System.Numerics;
using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// The water passes around the transparent pass: uploading the view's water map window, copying the lit scene and its
/// depth for the water lane to refract and absorb, and fogging what is seen under water once transparents are drawn.
/// The water surfaces themselves draw in the transparent pass's water lane. See docs/water.md.
/// </summary>
internal sealed class WaterPass
{
	private readonly ComputeKernel _copyKernel;
	private readonly ComputeKernel _underwaterKernel;
	private readonly BindlessResourceRegistry _bindlessRegistry;
	private readonly Action<RenderGraphContext> _uploadHeight;
	private readonly Action<RenderGraphContext> _uploadSurface;
	private readonly Action<RenderGraphContext> _copy;
	private readonly Action<RenderGraphContext> _underwater;

	public WaterPass(ShaderSource shaderSource, BindlessResourceRegistry bindlessRegistry)
	{
		ArgumentNullException.ThrowIfNull(shaderSource);

		_copyKernel = new ComputeKernel(shaderSource, EngineShaderPrograms.WaterScreen, "CSCopyRefraction");
		_underwaterKernel = new ComputeKernel(shaderSource, EngineShaderPrograms.WaterScreen, "CSUnderwater");
		_bindlessRegistry = bindlessRegistry ?? throw new ArgumentNullException(nameof(bindlessRegistry));
		_uploadHeight = context => UploadWindow(context, height: true);
		_uploadSurface = context => UploadWindow(context, height: false);
		_copy = ExecuteCopy;
		_underwater = ExecuteUnderwater;
	}

	/// <summary>
	/// The transient copies the water lane reads, sized to the scene: the lit colour and a linear view depth.
	/// </summary>
	internal static TextureDescriptor CreateRefractionColorDescriptor(Int2 size) => new(
		Math.Max(1, size.X),
		Math.Max(1, size.Y),
		TextureFormat.Rgba16Float,
		TextureUsage.ShaderResource | TextureUsage.UnorderedAccess);

	internal static TextureDescriptor CreateRefractionDepthDescriptor(Int2 size) => new(
		Math.Max(1, size.X),
		Math.Max(1, size.Y),
		TextureFormat.R32Float,
		TextureUsage.ShaderResource | TextureUsage.UnorderedAccess);

	/// <summary>Uploads the window if it moved or the maps changed. Runs early, since the reflection prepass reads it.</summary>
	internal void AddUploadNodes(RenderGraph graph, WaterViewState water)
	{
		if (water.UploadPending == false)
		{
			return;
		}

		graph.AddPass("Water Map Upload (Height)", PassKind.Compute)
			.WriteTexture(water.HeightHandle, ResourceState.CopyDestination)
			.SetExecute(_uploadHeight);
		graph.AddPass("Water Map Upload (Surface)", PassKind.Compute)
			.WriteTexture(water.SurfaceHandle, ResourceState.CopyDestination)
			.SetExecute(_uploadSurface);
	}

	/// <summary>Copies the lit scene and its depth for the water lane.</summary>
	internal void AddBeforeTransparentNodes(RenderGraph graph, RenderViewResources resources, WaterViewState water)
	{
		graph.AddPass("Water Refraction Copy", PassKind.Compute)
			.ReadTexture(resources.LightingBuffer, ResourceState.ShaderResource)
			.ReadTexture(resources.GBufferDepth, ResourceState.ShaderResource)
			.WriteTexture(water.RefractionColor, ResourceState.UnorderedAccess)
			.WriteTexture(water.RefractionDepth, ResourceState.UnorderedAccess)
			.SetExecute(_copy);
	}

	/// <summary>Fogs the pixels seen through water from under its surface.</summary>
	internal void AddUnderwaterNodes(RenderGraph graph, RenderViewResources resources, WaterViewState water)
	{
		graph.AddPass("Underwater", PassKind.Compute)
			.ReadTexture(resources.GBufferDepth, ResourceState.ShaderResource)
			.ReadTexture(water.HeightHandle, ResourceState.ShaderResource)
			.ReadTexture(water.SurfaceHandle, ResourceState.ShaderResource)
			.WriteTexture(resources.LightingBuffer, ResourceState.UnorderedAccess)
			.SetExecute(_underwater);
	}

	/// <summary>The window's parameters as water_common.slang's WaterMapWindowParams, for any pass that reads it.</summary>
	internal void WriteWindow(ShaderPropertyWriter writer, string path, RenderGraphContext context, WaterViewState water)
	{
		writer.SetVector4(path + ".originTexelSize", water.WindowParams);
		writer.SetUInt(path + ".heightHandle", _bindlessRegistry.GetTextureHandle(context.GetTexture(water.HeightHandle)).Value);
		writer.SetUInt(path + ".surfaceHandle", _bindlessRegistry.GetTextureHandle(context.GetTexture(water.SurfaceHandle)).Value);
		writer.SetUInt(path + ".enabled", 1u);
	}

	private static void UploadWindow(RenderGraphContext context, bool height)
	{
		var water = context.ViewState.Water;
		var texture = height ? water.HeightTexture : water.SurfaceTexture;
		if (texture is null)
		{
			return;
		}

		context.CommandList.UploadTexture(texture, height ? water.HeightTexels.Span : water.SurfaceTexels.Span);
	}

	private void ExecuteCopy(RenderGraphContext context)
	{
		var resources = context.ViewState.FrameResources;
		var water = context.ViewState.Water;
		var device = context.Device;
		_bindlessRegistry.EnsureInitialized(device);

		var size = GetSceneSize(context, resources);
		var commandList = context.CommandList;
		commandList.BindPipeline(_copyKernel.GetPipeline(device));
		var writer = _copyKernel.Writer("WaterScreenParams");
		writer.Clear();
		WriteCamera(writer, context.SceneData, size);
		writer.SetUInt("lightingHandle", _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.LightingBuffer)).Value);
		writer.SetUInt("depthHandle", _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.GBufferDepth)).Value);
		writer.SetUInt("colorCopyHandle", _bindlessRegistry.RegisterRwTexture(context.GetTexture(water.RefractionColor)).Value);
		writer.SetUInt("depthCopyHandle", _bindlessRegistry.RegisterRwTexture(context.GetTexture(water.RefractionDepth)).Value);
		commandList.SetComputeConstants(writer.RegisterIndex, writer.AsBytes());

		Dispatch(commandList, _copyKernel, size);
	}

	private void ExecuteUnderwater(RenderGraphContext context)
	{
		var resources = context.ViewState.FrameResources;
		var water = context.ViewState.Water;
		var device = context.Device;
		_bindlessRegistry.EnsureInitialized(device);

		var size = GetSceneSize(context, resources);
		var commandList = context.CommandList;
		commandList.BindPipeline(_underwaterKernel.GetPipeline(device));
		var writer = _underwaterKernel.Writer("WaterScreenParams");
		writer.Clear();
		WriteCamera(writer, context.SceneData, size);
		WriteWindow(writer, "waterMap", context, water);
		water.WriteOcean(writer);
		WriteLooks(writer, water.Looks, context.SceneData);
		writer.SetUInt("lightingHandle", _bindlessRegistry.RegisterRwTexture(context.GetTexture(resources.LightingBuffer)).Value);
		writer.SetUInt("depthHandle", _bindlessRegistry.GetTextureHandle(context.GetTexture(resources.GBufferDepth)).Value);
		commandList.SetComputeConstants(writer.RegisterIndex, writer.AsBytes());

		Dispatch(commandList, _underwaterKernel, size);
	}

	/// <summary>The size the scene is lit at, which the water passes cover pixel for pixel.</summary>
	private static Int2 GetSceneSize(RenderGraphContext context, RenderViewResources resources)
	{
		var descriptor = context.GetTexture(resources.LightingBuffer).Descriptor;

		return new Int2(descriptor.Width, descriptor.Height);
	}

	private static void WriteCamera(ShaderPropertyWriter writer, SceneDrawData sceneData, Int2 size)
	{
		writer.SetMatrix4x4("invProjection", sceneData.InverseProjection);
		writer.SetMatrix4x4("invViewProjection", sceneData.InverseViewProjection);
		writer.SetVector4("cameraPosition", new Vector4(sceneData.CameraOrigin, 0.0f));
		writer.SetUInt("width", (uint)Math.Max(size.X, 1));
		writer.SetUInt("height", (uint)Math.Max(size.Y, 1));
	}

	/// <summary>
	/// Each look's absorption, and the light it scatters toward the camera: its scatter colour lit by the sun from above
	/// and a share of sky light, as the surface shader lights the water body.
	/// </summary>
	private static void WriteLooks(ShaderPropertyWriter writer, IReadOnlyList<WaterLook> looks, SceneDrawData sceneData)
	{
		var incoming = EstimateIncomingLight(sceneData);
		var count = Math.Min(looks.Count, WaterRuntimeCache.MaxLooks);
		for (var i = 0; i < WaterRuntimeCache.MaxLooks; i++)
		{
			var look = i < count ? looks[i] : looks.Count > 0 ? looks[0] : new WaterLook(new Vector3(0.45f, 0.09f, 0.06f), new Vector3(0.02f));
			writer.SetVector4(CachedNames.Indexed("lookAbsorption", i), new Vector4(look.AbsorptionPerMeter, 0.0f));
			writer.SetVector4(CachedNames.Indexed("lookScatter", i), new Vector4(look.ScatterColor * incoming, 0.0f));
		}
	}

	/// <summary>
	/// The light reaching the water from the scene's directional lights and the sky, as a white diffuse surface facing up
	/// would reflect it: a cosine-weighted share of each light, plus a quarter of the sun for the sky.
	/// </summary>
	private static Vector3 EstimateIncomingLight(SceneDrawData sceneData)
	{
		var incoming = Vector3.Zero;
		for (var i = 0; i < sceneData.Lights.Count; i++)
		{
			var packet = sceneData.Lights[i];
			if (packet.Light.Type != LightType.Directional)
			{
				continue;
			}

			var forward = Vector3.TransformNormal(Vector3.UnitZ, packet.Transform);
			var lengthSquared = forward.LengthSquared();
			if (lengthSquared <= 1e-8f)
			{
				continue;
			}

			forward /= MathF.Sqrt(lengthSquared);
			var colorScale = sceneData.SunLightAttenuation.GetColorScale(packet.Light, forward);
			var color = new Vector3(packet.Light.Color.R, packet.Light.Color.G, packet.Light.Color.B) * colorScale * packet.Light.Intensity;
			incoming += color * ((Math.Max(0.0f, -forward.Y) + 0.25f) / MathF.PI);
		}

		return incoming;
	}

	private static void Dispatch(IGfxCommandList commandList, ComputeKernel kernel, Int2 size)
	{
		var (x, y, z) = kernel.ThreadGroupSize.GetDispatchGroupCount(
			(uint)Math.Max(size.X, 1),
			(uint)Math.Max(size.Y, 1));
		commandList.Dispatch(x, y, z);
	}
}
