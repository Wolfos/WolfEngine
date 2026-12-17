using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering;

namespace WolfEngine;

internal interface IRenderer : IFrameCaptureSource
{
	void SetWindowSize(Int2 size) => throw new PlatformNotSupportedException("Window configuration is not supported by this renderer.");

	/// <summary>The title the window is created with. Set before the renderer starts.</summary>
	void SetWindowTitle(string title) => throw new PlatformNotSupportedException("Window configuration is not supported by this renderer.");

	/// <summary>Whether <see cref="RequestWindowConfiguration"/> can change the window, which a host-owned view cannot.</summary>
	bool CanConfigureWindow => false;

	/// <summary>
	/// Asks for a window mode and size, from any thread. Before the renderer starts it sets the window the renderer
	/// opens; afterwards the render thread applies the latest request before its next frame.
	/// </summary>
	void RequestWindowConfiguration(WindowConfiguration configuration) =>
		throw new PlatformNotSupportedException("Window configuration is not supported by this renderer.");

	/// <summary>What the window is showing and the display it is on, published by the render thread each frame.</summary>
	DisplayInfo GetDisplayInfo() => DisplayInfo.Unknown;

	/// <summary>Whether frames wait for the display to refresh. Read by the render thread every frame; set from any thread.</summary>
	bool VSyncEnabled { get; set; }
	void Run(Action startup, Action<float> update, Action<float> render);

	/// <summary>
	/// Starts rendering without taking over the thread, for hosts that own their main loop, such as iOS apps driven
	/// by the display. Call <see cref="RunFrame"/> once per frame on the same thread, then <see cref="Stop"/>.
	/// </summary>
	void Start(Action startup, Action<float> update, Action<float> render) =>
		throw new PlatformNotSupportedException("This renderer can only run its own loop.");

	/// <summary>Renders one frame. Returns false once the renderer has been asked to stop.</summary>
	bool RunFrame() => throw new PlatformNotSupportedException("This renderer can only run its own loop.");

	void Stop() => throw new PlatformNotSupportedException("This renderer can only run its own loop.");
	IMaterialResources CreateMaterialResources(Material material);
	ITextureResources CreateTextureResources(Texture texture);
	bool TryUpdateTextureResources(Texture texture, ITextureResources resources) => false;
	IGfxDevice GetGfxDevice();
	Int2 GetFrameBufferSize();
	Int2 GetWindowSize();
	void BeginFrame();
	void Render(
		RenderGraphResourceRegistry resourceRegistry,
		RenderGraphResourceHandle finalColor);
	/// <summary>
	/// Reads back whichever target the pending capture asked for. Both handles are supplied because the
	/// renderer, not the render graph, knows which one the outstanding request wants.
	/// </summary>
	void CompletePendingFrameCapture(
		RenderGraphResourceRegistry resourceRegistry,
		RenderGraphResourceHandle sceneColor,
		RenderGraphResourceHandle windowColor) { }
	RenderGraphResourceHandle ImportBackbuffer(RenderGraphResourceRegistry registry, int width, int height);
	void EnsureMeshResources(Mesh mesh);
	void ReleaseMeshResources(Mesh mesh);
	/// <summary>Releases the GPU geometry of meshes that have been garbage collected.</summary>
	void ReleaseCollectedMeshes() { }
	/// <summary>Live private geometry allocations, excluding shared bind-pose meshes.</summary>
	SkinnedGeometryResourceStatistics? GetSkinnedGeometryResourceStatistics() => null;
	IGfxBuffer GetPackedMeshVertexBuffer();
	IGfxBuffer GetPackedMeshIndexBuffer();

	/// <summary>
	/// Increases each time a packed geometry buffer is replaced. Anything that captured the identity of the
	/// previous buffers, such as an encoded draw record or an uploaded bindless handle, is stale once it moves.
	/// </summary>
	ulong PackedGeometryGeneration { get; }

	/// <summary>
	/// Gives a skinned instance its own vertex range in the packed buffer, seeded with the source
	/// mesh's bind pose, while sharing the source's index range. The skinning pass overwrites the
	/// range each frame; sharing indices keeps a spawned character from duplicating index data it
	/// never modifies.
	/// </summary>
	void EnsureSkinnedInstanceResources(Mesh skinnedInstance)
		=> throw new PlatformNotSupportedException("Skinned instances are not supported by this renderer.");

	/// <summary>
	/// Stride of the packed mesh vertex stream. Every mesh shares one packed buffer at one stride,
	/// which is what lets the shared draw passes bind geometry once instead of per indirect command.
	/// </summary>
	uint GetPackedMeshVertexStride();
	bool SupportsGpuCapture { get; }
	bool IsGpuCaptureActive { get; }
	string LastGpuCapturePath { get; }
	bool TryStartGpuCapture(string outputPath, out string error);
	bool TryStopGpuCapture(out string error);
}

internal sealed record SkinnedGeometryResourceStatistics(int InstanceCount, ulong VertexBytes);
