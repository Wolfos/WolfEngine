using WolfEngine.Mathematics;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// API-agnostic parameters for the reflection tracing pass. Both tracing modes read the
/// G-buffer plus the previous frame's color pyramid and write traced radiance with a
/// replacement weight that deferred lighting folds into its specular term.
/// </summary>
internal readonly struct ReflectionsPassConfig
{
	public required IGfxPipeline Pipeline { get; init; }
	public required ReflectionMode Mode { get; init; }
	public required DescriptorHandle Depth { get; init; }

	/// <summary>The opaque scene's depth, which screen reuse checks hits against; the same as <see cref="Depth"/> unless tracing from transparents.</summary>
	public required DescriptorHandle SceneDepth { get; init; }
	public required DescriptorHandle Normal { get; init; }
	public required DescriptorHandle Material { get; init; }
	public required DescriptorHandle Velocity { get; init; }
	public required DescriptorHandle Irradiance { get; init; }
	public required DescriptorHandle PrefilteredEnvironment { get; init; }
	public required DescriptorHandle BrdfLut { get; init; }
	public required DescriptorHandle Output { get; init; }
	public required DescriptorHandle LinearSampler { get; init; }
	/// <summary>Always <see cref="ReflectionsPass.MaxColorPyramidLevels"/> long; the tail repeats the coarsest level.</summary>
	public required DescriptorHandle[] ColorPyramidLevels { get; init; }
	public required int ColorPyramidLevelCount { get; init; }
	public required bool ColorPyramidValid { get; init; }
	public required Int2 FramebufferSize { get; init; }
	public required Int2 DispatchSize { get; init; }
	public required int MaxSteps { get; init; }
	public required int BinarySearchSteps { get; init; }
	public required float MaxRayDistance { get; init; }
	public required float Thickness { get; init; }
	public required float Bias { get; init; }
	public required float MaxRoughness { get; init; }
	public required float EdgeFade { get; init; }
	public required float ScreenReuseFalloff { get; init; }
	public required float ReprojectionStrength { get; init; }
	public required float Intensity { get; init; }

	/// <summary>
	/// Draws each ray from the GGX lobe and records it in <see cref="RayData"/> for the resolve, instead of tracing
	/// the mirror direction. Ray traced mode only.
	/// </summary>
	public required bool StochasticSampling { get; init; }

	/// <summary>Where stochastic sampling records each trace pixel's ray; invalid otherwise.</summary>
	public required DescriptorHandle RayData { get; init; }

	/// <summary>Advances the per-pixel sample sequence so successive frames draw different rays.</summary>
	public required uint FrameIndex { get; init; }

	/// <summary>Lights ray traced hits inside the probe volume; <see cref="DdgiProbeSamplingBinding.None"/> otherwise.</summary>
	public required DdgiProbeSamplingBinding DdgiProbes { get; init; }
	public IGfxTopLevelAccelerationStructure? TopLevelAccelerationStructure { get; init; }
	public IGfxBuffer? InstanceBuffer { get; init; }
	public IGfxBuffer? MaterialBuffer { get; init; }
	public IGfxBuffer? InstanceIndexToInstanceHandleBuffer { get; init; }
	public IGfxBuffer? MeshBuffer { get; init; }
	public IGfxBuffer? PackedMeshVertexBuffer { get; init; }
	public IGfxBuffer? PackedMeshIndexBuffer { get; init; }
	public IGfxBuffer? TerrainMaterialBuffer { get; init; }
	public IGfxBuffer? TerrainLayerBuffer { get; init; }
	public IGfxBuffer? InstanceIndexToTerrainRayTracingResolutionBuffer { get; init; }
	public DescriptorHandle ErrorTexture { get; init; }
}
