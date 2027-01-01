using System.Numerics;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Passes;

internal readonly struct ShadowMapExecutionBucket
{
	public ShadowMapExecutionBucket(
		GpuDrawKind drawKind,
		GpuDrawBucketId bucketId,
		int executionIndex,
		string debugName,
		SharedDrawGraphicsBufferBindings bufferBindings,
		IGfxPipeline pipeline,
		ReadOnlyMemory<DrawRecordPage> indirectCommandPages)
	{
		DrawKind = drawKind;
		BucketId = bucketId;
		ExecutionIndex = executionIndex;
		DebugName = debugName;
		BufferBindings = bufferBindings;
		Pipeline = pipeline;
		IndirectCommandPages = indirectCommandPages;
	}

	public GpuDrawKind DrawKind { get; }
	public GpuDrawBucketId BucketId { get; }
	public int ExecutionIndex { get; }
	public string DebugName { get; }
	public SharedDrawGraphicsBufferBindings BufferBindings { get; }
	public IGfxPipeline Pipeline { get; }
	public ReadOnlyMemory<DrawRecordPage> IndirectCommandPages { get; }
}

internal readonly struct ShadowFrameData
{
	public ShadowFrameData(
		bool enabled,
		int cascadeCount,
		Matrix4x4 cascadeViewProjection0,
		Matrix4x4 cascadeViewProjection1,
		Matrix4x4 cascadeViewProjection2,
		float cascadeSplit0,
		float cascadeSplit1,
		float cascadeSplit2,
		float cascadeBlendDistance,
		float maxDistance,
		int shadowedDirectionalLightIndex,
		Vector3 depthBiases,
		Vector3 normalOffsets,
		float strength,
		int mapResolution,
		Vector4 pcssParameters = default)
	{
		Enabled = enabled;
		CascadeCount = cascadeCount;
		CascadeViewProjection0 = cascadeViewProjection0;
		CascadeViewProjection1 = cascadeViewProjection1;
		CascadeViewProjection2 = cascadeViewProjection2;
		CascadeSplit0 = cascadeSplit0;
		CascadeSplit1 = cascadeSplit1;
		CascadeSplit2 = cascadeSplit2;
		CascadeBlendDistance = cascadeBlendDistance;
		MaxDistance = maxDistance;
		ShadowedDirectionalLightIndex = shadowedDirectionalLightIndex;
		DepthBiases = depthBiases;
		NormalOffsets = normalOffsets;
		Strength = strength;
		MapResolution = mapResolution;
		PcssParameters = pcssParameters;
	}

	public bool Enabled { get; }
	public int CascadeCount { get; }
	public Matrix4x4 CascadeViewProjection0 { get; }
	public Matrix4x4 CascadeViewProjection1 { get; }
	public Matrix4x4 CascadeViewProjection2 { get; }
	public float CascadeSplit0 { get; }
	public float CascadeSplit1 { get; }
	public float CascadeSplit2 { get; }
	public float CascadeBlendDistance { get; }
	public float MaxDistance { get; }
	public int ShadowedDirectionalLightIndex { get; }
	/// <summary>Per-cascade constant receiver depth bias, in shadow-map depth units.</summary>
	public Vector3 DepthBiases { get; }
	/// <summary>
	/// Per-cascade distance, in world units, a receiver is pushed along its normal before the shadow
	/// lookup. Scaled in the shader by how grazing the light is.
	/// </summary>
	public Vector3 NormalOffsets { get; }
	public float Strength { get; }
	public int MapResolution { get; }
	// XYZ convert depth separation to a radius in texels per cascade. W caps both search and filter.
	public Vector4 PcssParameters { get; }

	internal void WriteRayHitCascadeSettings(ShaderPropertyWriter writer, in Matrix4x4 cameraViewProjection)
	{
		// Caster culling uses the unjittered frustum.
		writer.SetMatrix4x4("sunShadowCascades.cameraViewProjection", cameraViewProjection);
		writer.SetMatrix4x4("sunShadowCascades.viewProjection0", CascadeViewProjection0);
		writer.SetMatrix4x4("sunShadowCascades.viewProjection1", CascadeViewProjection1);
		writer.SetMatrix4x4("sunShadowCascades.viewProjection2", CascadeViewProjection2);
		writer.SetVector4("sunShadowCascades.splitsEnabled",
			new Vector4(CascadeSplit0, CascadeSplit1, CascadeSplit2, Enabled ? 1.0f : 0.0f));
		writer.SetVector4("sunShadowCascades.depthBiases", new Vector4(DepthBiases, 0.0f));
		writer.SetVector4("sunShadowCascades.normalOffsets", new Vector4(NormalOffsets, 0.0f));
	}

	public Matrix4x4 GetCascadeViewProjection(int cascadeIndex) => cascadeIndex switch
	{
		0 => CascadeViewProjection0,
		1 => CascadeViewProjection1,
		2 => CascadeViewProjection2,
		_ => throw new ArgumentOutOfRangeException(nameof(cascadeIndex), cascadeIndex, "Cascade index is out of range.")
	};

	public float GetCascadeSplit(int cascadeIndex) => cascadeIndex switch
	{
		0 => CascadeSplit0,
		1 => CascadeSplit1,
		2 => CascadeSplit2,
		_ => throw new ArgumentOutOfRangeException(nameof(cascadeIndex), cascadeIndex, "Cascade index is out of range.")
	};
}

internal struct ShadowMapPassConfig
{
	public required int CascadeIndex { get; init; }
	public required int FramebufferWidth { get; init; }
	public required int FramebufferHeight { get; init; }
	public required IGfxTexture DepthTarget { get; init; }
	public required IGfxBuffer? InstanceBuffer { get; init; }
	public required IGfxBuffer? MaterialBuffer { get; init; }
	public required IGfxBuffer? TerrainMaterialBuffer { get; init; }
	public required IGfxBuffer? TerrainLayerBuffer { get; init; }
	public required IGfxBuffer? DrawArgsBuffer { get; init; }
	/// <summary>Bound whole: each cascade's draw args already point into that cascade's slice.</summary>
	public required IGfxBuffer? VisibleInstanceBuffer { get; init; }
	public required IGfxBuffer? CameraBuffer { get; init; }
	public required IGfxBuffer? MaterialGenerationBuffer { get; init; }
	public required IGfxBuffer? DrawExecutionRangePerBucketBuffer { get; init; }
	public required ulong DrawArgsBaseOffsetBytes { get; init; }
	public required ReadOnlyMemory<ShadowMapExecutionBucket> Buckets { get; init; }
	public required uint FallbackMaxCommandCount { get; init; }

	/// <summary>Indirect command slot the buckets' pages were taken from, needed to index the count table.</summary>
	public int IndirectCommandSlot { get; init; }

	/// <summary>Packed geometry shared by every shared draw, bound once for the whole pass.</summary>
	public IGfxBuffer? PackedVertexBuffer { get; init; }
	public IGfxBuffer? PackedIndexBuffer { get; init; }
	public uint PackedVertexStride { get; init; }

	/// <summary>
	/// Per-page compacted command counts when compaction ran for this cascade, otherwise null, which
	/// selects the full-range execution path.
	/// </summary>
	public IGfxBuffer? CompactedExecutionRangeBuffer { get; init; }
}
