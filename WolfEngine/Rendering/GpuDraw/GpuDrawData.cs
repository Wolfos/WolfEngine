using System.Numerics;
using System.Runtime.InteropServices;

namespace WolfEngine.Rendering;

internal enum GpuDrawKind : uint
{
	Mesh = 0,
	DebugPrimitive = 1,
	Terrain = 2
}

/// <summary>
/// Layout of <c>GpuDrawCommand.flags</c>. Mirrored by the <c>DRAW_FLAG_*</c> constants in
/// <c>gpu_draw_cull.compute.slang</c>; change them together.
/// </summary>
internal static class GpuDrawFlags
{
	public const uint Active = 1u << 0;

	// Execution lane (bucket). Five bits: the cull's participation mask caps lanes at 32.
	public const int BucketShift = 1;
	public const uint BucketMask = 0x1Fu;

	// Slot of the render view whose world owns the draw. Every view's draws live in one shared command table,
	// and each view's cull skips commands owned by another view. Seven bits cover the 64 view slots.
	public const int OwnerViewShift = 6;
	public const uint OwnerViewMask = 0x7Fu;

	public static uint Create(int bucketIndex, RenderViewId ownerView)
	{
		if ((uint)bucketIndex > BucketMask)
		{
			throw new ArgumentOutOfRangeException(nameof(bucketIndex), bucketIndex, $"Buckets must be below {BucketMask + 1}.");
		}

		if (ownerView.IsValid == false || (uint)ownerView.Index > OwnerViewMask)
		{
			throw new ArgumentOutOfRangeException(nameof(ownerView), ownerView, "Draw owner must be a valid view slot.");
		}

		return Active | ((uint)bucketIndex << BucketShift) | ((uint)ownerView.Index << OwnerViewShift);
	}

	public static RenderViewId GetOwnerView(uint flags) =>
		RenderViewId.FromIndex((int)((flags >> OwnerViewShift) & OwnerViewMask));

	public static int GetBucket(uint flags) => (int)((flags >> BucketShift) & BucketMask);
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuInstanceData
{
	public GpuInstanceData(
		Matrix4x4 previousWorld,
		Matrix4x4 world,
		Vector4 boundsCenterRadius,
		Vector4 terrainChunkOriginSize,
		Vector4 terrainHeightmapUvScaleOffset,
		uint materialHandle,
		uint meshHandle,
		uint drawKind,
		uint flags)
	{
		PreviousWorld = previousWorld;
		World = world;
		BoundsCenterRadius = boundsCenterRadius;
		TerrainChunkOriginSize = terrainChunkOriginSize;
		TerrainHeightmapUvScaleOffset = terrainHeightmapUvScaleOffset;
		MaterialHandle = materialHandle;
		MeshHandle = meshHandle;
		DrawKind = drawKind;
		Flags = flags;
	}

	public readonly Matrix4x4 PreviousWorld;
	public readonly Matrix4x4 World;
	public readonly Vector4 BoundsCenterRadius;
	public readonly Vector4 TerrainChunkOriginSize;
	public readonly Vector4 TerrainHeightmapUvScaleOffset;
	public readonly uint MaterialHandle;
	public readonly uint MeshHandle;
	public readonly uint DrawKind;
	public readonly uint Flags;

	/// <summary>A <see cref="LodGroup"/>'s bounds in world space, which a grouped instance's level is measured on.</summary>
	public readonly Vector4 LodSphere;

	/// <summary>Packed by <see cref="GpuDrawLodParams"/>; zero for an instance outside any group.</summary>
	public readonly uint LodParams;
	private readonly uint _lodPad0;
	private readonly uint _lodPad1;
	private readonly uint _lodPad2;
}

/// <summary>
/// Packs a grouped instance's level of detail parameters into one word. Mirrors the LOD_PARAMS_ constants in
/// draw_data.slang.
/// </summary>
internal static class GpuDrawLodParams
{
	public const uint GroupedBit = 1u;
	public const int FirstLevelShift = 1;
	public const int LastLevelShift = 4;
	public const int ThresholdSetShift = 7;
	public const uint LevelMask = 0x7u;

	/// <summary>Threshold sets a frame can name; the level table reserves this many entries for them.</summary>
	public const int MaxThresholdSetCount = 4096;

	public static uint Pack(int thresholdSetIndex, int firstLevel, int lastLevel)
	{
		return GroupedBit |
		       ((uint)Math.Clamp(firstLevel, 0, GpuDrawLod.MaxLevel) << FirstLevelShift) |
		       ((uint)Math.Clamp(lastLevel, 0, GpuDrawLod.MaxLevel) << LastLevelShift) |
		       ((uint)thresholdSetIndex << ThresholdSetShift);
	}
}

/// <summary>
/// Bits of <see cref="GpuMaterialData.MaterialFlags"/>. Mirrors the GPU_MATERIAL_FLAG_ constants in draw_data.slang.
/// </summary>
internal static class GpuMaterialFlags
{
	/// <summary>
	/// The material renders both faces. Ray-traced hits on its back face are shaded as front faces, the way
	/// rasterisation flips the normal, rather than being treated as the inside of a closed surface.
	/// </summary>
	public const uint DoubleSided = 1u << 0;

	/// <summary>The material uses the foliage shading model; <see cref="GpuFoliageMaterial"/> holds its parameters.</summary>
	public const uint Foliage = 1u << 1;

	/// <summary>The <see cref="FoliageNormalMode"/> of a foliage material, in two bits from here.</summary>
	public const int FoliageNormalModeShift = 2;
	public const uint FoliageNormalModeMask = 0x3u;

	/// <summary>The material uses the water shading model; <see cref="GpuWaterMaterial"/> holds its parameters.</summary>
	public const uint Water = 1u << 4;

	/// <summary>A transparent material whose reflections are traced; see <see cref="Material.TracedReflections"/>.</summary>
	public const uint TracedReflections = 1u << 5;

	/// <summary>The material uses the impostor shading model; <see cref="GpuImpostorMaterial"/> holds its parameters.</summary>
	public const uint Impostor = 1u << 6;

	/// <summary>The material has a clear coat; <see cref="GpuClearCoatMaterial"/> holds its parameters.</summary>
	public const uint ClearCoat = 1u << 7;

	/// <summary>The material has glints; <see cref="GpuGlints"/> packs their parameters.</summary>
	public const uint Glints = 1u << 8;

	public static uint FromMaterial(Material material)
	{
		var flags = 0u;
		if (material.DoubleSided)
		{
			flags |= DoubleSided;
		}

		if (material.Foliage is { } foliage)
		{
			flags |= Foliage;
			flags |= ((uint)foliage.NormalMode & FoliageNormalModeMask) << FoliageNormalModeShift;
		}

		if (material.Water is not null)
		{
			flags |= Water;
		}

		if (material.Impostor is not null)
		{
			flags |= Impostor;
		}

		if (GpuClearCoatMaterial.IsUsedBy(material))
		{
			flags |= ClearCoat;
		}

		if (GpuGlints.IsUsedBy(material))
		{
			flags |= Glints;
		}

		if (material.TracedReflections && material.AlphaMode == AlphaMode.AlphaBlend)
		{
			flags |= TracedReflections;
		}

		return flags;
	}
}

/// <summary>
/// The parameters of a material's shading model, in the material table's shading words. Each model reads them its own
/// way: <see cref="GpuFoliageMaterial"/>, <see cref="GpuWaterMaterial"/> and <see cref="GpuImpostorMaterial"/>. The
/// standard surface model keeps its <see cref="GpuGlints"/> in the first word and its <see cref="GpuClearCoatMaterial"/>
/// in the parameters, and is all zero without either.
/// </summary>
internal readonly struct GpuShadingModelBlock
{
	public GpuShadingModelBlock(uint word0, uint word1, Vector4 parameters)
	{
		Word0 = word0;
		Word1 = word1;
		Parameters = parameters;
	}

	public uint Word0 { get; }

	public uint Word1 { get; }

	public Vector4 Parameters { get; }

	public static GpuShadingModelBlock FromMaterial(Material material)
	{
		if (material.Foliage is not null)
		{
			return GpuFoliageMaterial.FromMaterial(material);
		}

		if (material.Water is not null)
		{
			return GpuWaterMaterial.FromMaterial(material);
		}

		if (material.Impostor is not null)
		{
			return GpuImpostorMaterial.FromMaterial(material);
		}

		return new GpuShadingModelBlock(
			GpuGlints.FromMaterial(material),
			0u,
			GpuClearCoatMaterial.FromMaterial(material));
	}
}

/// <summary>
/// A foliage material's shading block: the healthy and dry tints as RGBA8 unorm, red in the low byte, and translucency,
/// normal blend, tint variation and zero. Mirrors foliage_shading.slang.
/// </summary>
internal static class GpuFoliageMaterial
{
	public static GpuShadingModelBlock FromMaterial(Material material)
	{
		if (material.Foliage is not { } foliage)
		{
			return default;
		}

		var parameters = new Vector4(
			foliage.Translucency,
			foliage.NormalBlend,
			foliage.TintVariation,
			0.0f);

		return new GpuShadingModelBlock(
			PackUnorm4x8(foliage.HealthyTint),
			PackUnorm4x8(foliage.DryTint),
			parameters);
	}

	public static uint PackUnorm4x8(ColorRGBA color)
	{
		return PackUnorm8(color.R) |
		       (PackUnorm8(color.G) << 8) |
		       (PackUnorm8(color.B) << 16) |
		       (PackUnorm8(color.A) << 24);
	}

	private static uint PackUnorm8(float value)
	{
		var clamped = float.IsFinite(value) ? Math.Clamp(value, 0.0f, 1.0f) : 0.0f;

		return (uint)MathF.Round(clamped * 255.0f);
	}
}

/// <summary>
/// A water material's shading block: absorption red and green as two halves, absorption blue and foam amount as two
/// halves, and normal tiling, refraction strength, shore fade distance and flow normal strength. Mirrors
/// water_surface.slang.
/// </summary>
internal static class GpuWaterMaterial
{
	public static GpuShadingModelBlock FromMaterial(Material material)
	{
		if (material.Water is not { } water)
		{
			return default;
		}

		var absorption = Vector3.Max(water.AbsorptionPerMeter, Vector3.Zero);
		var parameters = new Vector4(
			Math.Max(0.01f, water.NormalTilingMeters),
			Math.Max(0.0f, water.RefractionStrength),
			Math.Max(0.001f, water.ShoreFadeMeters),
			Math.Max(0.0f, water.FlowNormalStrength));

		return new GpuShadingModelBlock(
			PackHalf2(absorption.X, absorption.Y),
			PackHalf2(absorption.Z, Math.Max(0.0f, water.FoamAmount)),
			parameters);
	}

	private static uint PackHalf2(float low, float high)
	{
		var lowBits = BitConverter.HalfToUInt16Bits((Half)low);
		var highBits = BitConverter.HalfToUInt16Bits((Half)high);

		return lowBits | ((uint)highBits << 16);
	}
}

/// <summary>
/// An impostor material's shading block: frames per side, the <see cref="ImpostorProjection"/>, and the atlas
/// coverage followed by zeros. Mirrors impostor_common.slang.
/// </summary>
internal static class GpuImpostorMaterial
{
	public static GpuShadingModelBlock FromMaterial(Material material)
	{
		if (material.Impostor is not { } impostor)
		{
			return default;
		}

		return new GpuShadingModelBlock(
			(uint)impostor.FramesPerSide,
			(uint)impostor.Projection,
			new Vector4(impostor.AtlasCoverage, 0.0f, 0.0f, 0.0f));
	}
}

/// <summary>
/// A clear coat's shading parameters: strength and roughness followed by zeros. The coat shares them with the shading
/// models, so only a standard surface can have one. Mirrors clear_coat.slang.
/// </summary>
internal static class GpuClearCoatMaterial
{
	public static bool IsUsedBy(Material material)
	{
		return material.ClearCoat is { Strength: > 0.0f } &&
		       material.Foliage is null &&
		       material.Water is null &&
		       material.Impostor is null;
	}

	public static Vector4 FromMaterial(Material material)
	{
		if (IsUsedBy(material) == false || material.ClearCoat is not { } clearCoat)
		{
			return Vector4.Zero;
		}

		return new Vector4(
			Math.Clamp(clearCoat.Strength, 0.0f, 1.0f),
			Math.Clamp(clearCoat.Roughness, 0.0f, 1.0f),
			0.0f,
			0.0f);
	}
}

/// <summary>
/// Glints packed in one word: half floats of the flake size in millimetres and, in the high half, the brightness. Zero for
/// none. Mirrors UnpackGlints in glints.slang.
/// </summary>
internal static class GpuGlints
{
	public const float MinFlakeSize = 0.01f;
	public const float MaxFlakeSize = 1000.0f;
	public const float MinBrightness = 1.0f;
	public const float MaxBrightness = 1000.0f;

	/// <summary>
	/// Whether a material draws with glints. They are written with the G-buffer, so a transparent material has none, and
	/// they share their word with the shading models, so only a standard surface has them.
	/// </summary>
	public static bool IsUsedBy(Material material)
	{
		return material.Glints is not null &&
		       material.AlphaMode != AlphaMode.AlphaBlend &&
		       material.Foliage is null &&
		       material.Water is null &&
		       material.Impostor is null;
	}

	public static uint FromMaterial(Material material)
	{
		return IsUsedBy(material)
			? Pack(material.Glints)
			: 0u;
	}

	public static uint Pack(GlintShading? glints)
	{
		if (glints is not { } value)
		{
			return 0u;
		}

		var flakeSize = (Half)Math.Clamp(value.FlakeSize, MinFlakeSize, MaxFlakeSize);
		var brightness = (Half)Math.Clamp(value.Brightness, MinBrightness, MaxBrightness);

		return BitConverter.HalfToUInt16Bits(flakeSize) |
		       (uint)BitConverter.HalfToUInt16Bits(brightness) << 16;
	}
}

/// <summary>
/// Packs a material's <see cref="MaterialWind"/> into <see cref="GpuMaterialData.WindMode"/> and
/// <see cref="GpuMaterialData.WindScales"/>. Mirrors GetMaterialWindMode and GetMaterialWindScales in wind.slang.
/// </summary>
internal static class GpuMaterialWind
{
	public static uint PackMode(Material material)
	{
		return (uint)material.Wind.Mode;
	}

	public static uint PackScales(Material material)
	{
		var wind = material.Wind;
		var strength = BitConverter.HalfToUInt16Bits((Half)Math.Max(0.0f, wind.StrengthScale));
		var flutter = BitConverter.HalfToUInt16Bits((Half)Math.Max(0.0f, wind.FlutterScale));

		return strength | ((uint)flutter << 16);
	}
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuMaterialData
{
	public GpuMaterialData(
		ColorRGBA baseColor,
		Vector4 metallicRoughness,
		Vector4 emissiveFactorIntensity,
		Vector4 uvOffsetScale,
		uint albedoHandle,
		uint ormHandle,
		uint normalHandle,
		uint emissiveHandle,
		uint samplerHandle,
		uint materialFlags = 0u,
		GpuShadingModelBlock shading = default,
		uint windMode = 0u,
		uint windScales = 0u)
	{
		BaseColor = baseColor;
		MetallicRoughness = metallicRoughness;
		EmissiveFactorIntensity = emissiveFactorIntensity;
		UvOffsetScale = uvOffsetScale;
		AlbedoHandle = albedoHandle;
		OrmHandle = ormHandle;
		NormalHandle = normalHandle;
		EmissiveHandle = emissiveHandle;
		SamplerHandle = samplerHandle;
		MaterialFlags = materialFlags;
		ShadingWord0 = shading.Word0;
		ShadingWord1 = shading.Word1;
		ShadingParameters = shading.Parameters;
		WindMode = windMode;
		WindScales = windScales;
	}

	public readonly ColorRGBA BaseColor;
	public readonly Vector4 MetallicRoughness;
	public readonly Vector4 EmissiveFactorIntensity;
	public readonly Vector4 UvOffsetScale;
	public readonly uint AlbedoHandle;
	public readonly uint OrmHandle;
	public readonly uint NormalHandle;
	public readonly uint EmissiveHandle;
	public readonly uint SamplerHandle;

	/// <summary>Bits from <see cref="GpuMaterialFlags"/>.</summary>
	public readonly uint MaterialFlags;

	/// <summary>See <see cref="GpuShadingModelBlock"/>; zero for the standard surface model.</summary>
	public readonly uint ShadingWord0;
	public readonly uint ShadingWord1;
	public readonly Vector4 ShadingParameters;

	/// <summary>A <see cref="WindMode"/> value; see <see cref="GpuMaterialWind"/>.</summary>
	public readonly uint WindMode;

	/// <summary>Strength and flutter scale as two halves; see <see cref="GpuMaterialWind"/>.</summary>
	public readonly uint WindScales;

	/// <summary>Keeps the wind row 16 bytes, as Slang lays it out.</summary>
	public readonly uint WindPad0;
	public readonly uint WindPad1;
}

/// <summary>
/// A terrain's entry in the terrain material table. Mirrors GpuTerrainMaterialData in draw_data.slang. The terrain's
/// tiles are found through its indirection table: <see cref="TileGridWidth"/> by <see cref="TileGridHeight"/> rows of
/// the terrain layer table from <see cref="TileTableStart"/>, one per grid cell of the bounding rectangle from
/// <see cref="TileGridMinX"/>, <see cref="TileGridMinY"/>; see <see cref="GpuTerrainLayerUpdateData.ForTile"/>.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuTerrainMaterialData
{
	public GpuTerrainMaterialData(
		uint tileTableStart,
		uint tileGridWidth,
		uint tileGridHeight,
		uint hasLayerMaps,
		uint heightmapSamplerHandle,
		uint layerSamplerHandle,
		uint layerMapSamplerHandle,
		uint layerStart,
		uint layerCount,
		float heightBlendSharpness,
		float heightScale,
		float autoMaterialBlendDegrees,
		int tileGridMinX,
		int tileGridMinY,
		float tileSizeX,
		float tileSizeZ,
		uint heightmapWidth,
		uint heightmapHeight,
		uint layerMapWidth,
		uint layerMapHeight)
	{
		TileTableStart = tileTableStart;
		TileGridWidth = tileGridWidth;
		TileGridHeight = tileGridHeight;
		HasLayerMaps = hasLayerMaps;
		HeightmapSamplerHandle = heightmapSamplerHandle;
		LayerSamplerHandle = layerSamplerHandle;
		LayerMapSamplerHandle = layerMapSamplerHandle;
		LayerStart = layerStart;
		LayerCount = layerCount;
		HeightBlendSharpness = heightBlendSharpness;
		HeightScale = heightScale;
		AutoMaterialBlendDegrees = autoMaterialBlendDegrees;
		TileGridMinX = tileGridMinX;
		TileGridMinY = tileGridMinY;
		TileSizeX = tileSizeX;
		TileSizeZ = tileSizeZ;
		HeightmapWidth = heightmapWidth;
		HeightmapHeight = heightmapHeight;
		LayerMapWidth = layerMapWidth;
		LayerMapHeight = layerMapHeight;
	}

	public readonly uint TileTableStart;
	public readonly uint TileGridWidth;
	public readonly uint TileGridHeight;
	public readonly uint HasLayerMaps;
	public readonly uint HeightmapSamplerHandle;
	public readonly uint LayerSamplerHandle;
	public readonly uint LayerMapSamplerHandle;
	public readonly uint LayerStart;
	public readonly uint LayerCount;
	public readonly float HeightBlendSharpness;
	public readonly float HeightScale;
	public readonly float AutoMaterialBlendDegrees;
	public readonly int TileGridMinX;
	public readonly int TileGridMinY;
	public readonly float TileSizeX;
	public readonly float TileSizeZ;
	public readonly uint HeightmapWidth;
	public readonly uint HeightmapHeight;
	public readonly uint LayerMapWidth;
	public readonly uint LayerMapHeight;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuTerrainLayerData
{
	public GpuTerrainLayerData(
		uint albedoHandle,
		uint normalHandle,
		uint ormHandle,
		uint heightHandle,
		uint hasHeight,
		float scale,
		uint autoMaterial,
		uint useMinimumSlope,
		float minimumSlopeDegrees,
		uint hasNormal,
		uint hasOrm,
		uint glints = 0u)
	{
		AlbedoHandle = albedoHandle;
		NormalHandle = normalHandle;
		OrmHandle = ormHandle;
		HeightHandle = heightHandle;
		HasHeight = hasHeight;
		Scale = scale;
		AutoMaterial = autoMaterial;
		UseMinimumSlope = useMinimumSlope;
		MinimumSlopeDegrees = minimumSlopeDegrees;
		HasNormal = hasNormal;
		HasOrm = hasOrm;
		Glints = glints;
	}

	public readonly uint AlbedoHandle;
	public readonly uint NormalHandle;
	public readonly uint OrmHandle;
	public readonly uint HeightHandle;
	public readonly uint HasHeight;
	public readonly float Scale;
	public readonly uint AutoMaterial;
	public readonly uint UseMinimumSlope;
	public readonly float MinimumSlopeDegrees;
	public readonly uint HasNormal;
	public readonly uint HasOrm;

	/// <summary>The layer's glints, packed by <see cref="GpuGlints"/>.</summary>
	public readonly uint Glints;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuMeshData
{
	public GpuMeshData(uint vertexBufferHandle, uint indexBufferHandle, uint indexCount, uint indexFormat, uint baseVertex, uint startIndex)
	{
		VertexBufferHandle = vertexBufferHandle;
		IndexBufferHandle = indexBufferHandle;
		IndexCount = indexCount;
		IndexFormat = indexFormat;
		BaseVertex = baseVertex;
		StartIndex = startIndex;
		_pad1 = 0;
		_pad2 = 0;
	}

	public readonly uint VertexBufferHandle;
	public readonly uint IndexBufferHandle;
	public readonly uint IndexCount;
	public readonly uint IndexFormat;
	public readonly uint BaseVertex;
	public readonly uint StartIndex;
	private readonly uint _pad1;
	private readonly uint _pad2;
}

/// <summary>
/// One instance's entry in the command table, which is indexed by instance index. Culling reads it to find the
/// batch whose visible list the instance is appended to.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuDrawCommand
{
	public readonly uint InstanceHandle;
	public readonly uint BatchIndex;
	public readonly uint Flags;

	/// <summary>The level of detail the camera cull last picked, which the next cull starts from for hysteresis.</summary>
	public readonly uint LodLevel;
}

/// <summary>
/// One batch's entry in the batch table, indexed by batch index (the draw index of its draw records). Its visible
/// instances are written from <see cref="VisibleOffset"/> into each view's slice of the visible instance list, and
/// never more than <see cref="Capacity"/> of them. A batch with no members has a capacity of zero.
/// </summary>
/// <summary>
/// How the cull picks a level of detail for the instances of one batch: the batch drawing each level, and the
/// screen sizes it switches at. Indexed like the batch table, by the instances' level 0 batch. A batch whose mesh has
/// no coarser levels has a level count of one. Mirrors GpuDrawBatchLodData in draw_data.slang; see docs/mesh-lod.md.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal struct GpuDrawBatchLodData
{
	/// <summary>Levels a batch can switch between, level 0 included.</summary>
	public const int MaxLevelCount = 8;

	public uint LevelCount;
	private uint _pad0;
	private uint _pad1;
	private uint _pad2;

	/// <summary>Batch drawing each level, level 0 first. Entry 0 is the batch this entry is indexed by.</summary>
	public LevelBatchIndices LevelBatches;

	/// <summary>Screen size each coarser level starts below: entry n is the threshold into level n + 1.</summary>
	public LevelScreenSizes ScreenSizes;

	[System.Runtime.CompilerServices.InlineArray(MaxLevelCount)]
	public struct LevelBatchIndices
	{
		private uint _element;
	}

	[System.Runtime.CompilerServices.InlineArray(MaxLevelCount)]
	public struct LevelScreenSizes
	{
		private float _element;
	}
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuDrawBatchData
{
	public GpuDrawBatchData(uint visibleOffset, uint capacity, uint laneIndex)
	{
		VisibleOffset = visibleOffset;
		Capacity = capacity;
		LaneIndex = laneIndex;
		_pad0 = 0;
	}

	public readonly uint VisibleOffset;
	public readonly uint Capacity;
	public readonly uint LaneIndex;
	private readonly uint _pad0;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuDrawArgs
{
	public readonly uint IndexCount;
	public readonly uint InstanceCount;
	public readonly uint StartIndex;
	public readonly int BaseVertex;
	public readonly uint StartInstance;
	private readonly uint _pad0;
	private readonly uint _pad1;
	private readonly uint _pad2;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuDrawInstanceUpdateData
{
	public GpuDrawInstanceUpdateData(
		Matrix4x4 previousWorld,
		Matrix4x4 world,
		Vector4 boundsCenterRadius,
		Vector4 terrainChunkOriginSize,
		Vector4 terrainHeightmapUvScaleOffset,
		uint type,
		uint batchIndex,
		uint instanceHandle,
		uint drawKind,
		uint meshHandle,
		uint materialHandle,
		uint drawFlags,
		Vector4 lodSphere,
		uint lodParams)
	{
		PreviousWorld = previousWorld;
		World = world;
		BoundsCenterRadius = boundsCenterRadius;
		TerrainChunkOriginSize = terrainChunkOriginSize;
		TerrainHeightmapUvScaleOffset = terrainHeightmapUvScaleOffset;
		Type = type;
		BatchIndex = batchIndex;
		InstanceHandle = instanceHandle;
		DrawKind = drawKind;
		MeshHandle = meshHandle;
		MaterialHandle = materialHandle;
		DrawFlags = drawFlags;
		_pad0 = 0;
		LodSphere = lodSphere;
		LodParams = lodParams;
		_lodPad0 = 0;
		_lodPad1 = 0;
		_lodPad2 = 0;
	}

	public readonly Matrix4x4 PreviousWorld;
	public readonly Matrix4x4 World;
	public readonly Vector4 BoundsCenterRadius;
	public readonly Vector4 TerrainChunkOriginSize;
	public readonly Vector4 TerrainHeightmapUvScaleOffset;
	public readonly uint Type;
	public readonly uint BatchIndex;
	public readonly uint InstanceHandle;
	public readonly uint DrawKind;
	public readonly uint MeshHandle;
	public readonly uint MaterialHandle;
	public readonly uint DrawFlags;
	private readonly uint _pad0;

	public readonly Vector4 LodSphere;
	public readonly uint LodParams;
	private readonly uint _lodPad0;
	private readonly uint _lodPad1;
	private readonly uint _lodPad2;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuDrawMeshUpdateData
{
	public GpuDrawMeshUpdateData(
		uint meshHandle,
		uint vertexBufferHandle,
		uint indexBufferHandle,
		uint indexCount,
		uint indexFormat,
		int baseVertex,
		uint startIndex)
	{
		MeshHandle = meshHandle;
		VertexBufferHandle = vertexBufferHandle;
		IndexBufferHandle = indexBufferHandle;
		IndexCount = indexCount;
		IndexFormat = indexFormat;
		BaseVertex = baseVertex;
		StartIndex = startIndex;
		_pad1 = 0;
	}

	public readonly uint MeshHandle;
	public readonly uint VertexBufferHandle;
	public readonly uint IndexBufferHandle;
	public readonly uint IndexCount;
	public readonly uint IndexFormat;
	public readonly int BaseVertex;
	public readonly uint StartIndex;
	private readonly uint _pad1;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuDrawMaterialUpdateData
{
	public GpuDrawMaterialUpdateData(
		uint materialHandle,
		ColorRGBA baseColor,
		Vector4 metallicRoughness,
		Vector4 emissiveFactorIntensity,
		Vector4 uvOffsetScale,
		uint albedoHandle,
		uint ormHandle,
		uint normalHandle,
		uint emissiveHandle,
		uint samplerHandle,
		uint materialFlags,
		GpuShadingModelBlock shading = default,
		uint windMode = 0u,
		uint windScales = 0u)
	{
		MaterialHandle = materialHandle;
		_pad0 = 0;
		_pad1 = 0;
		_pad2 = 0;
		BaseColor = baseColor;
		MetallicRoughness = metallicRoughness;
		EmissiveFactorIntensity = emissiveFactorIntensity;
		UvOffsetScale = uvOffsetScale;
		AlbedoHandle = albedoHandle;
		OrmHandle = ormHandle;
		NormalHandle = normalHandle;
		EmissiveHandle = emissiveHandle;
		SamplerHandle = samplerHandle;
		MaterialFlags = materialFlags;
		ShadingWord0 = shading.Word0;
		ShadingWord1 = shading.Word1;
		ShadingParameters = shading.Parameters;
		WindMode = windMode;
		WindScales = windScales;
	}

	public readonly uint MaterialHandle;
	private readonly uint _pad0;
	private readonly uint _pad1;
	private readonly uint _pad2;
	public readonly ColorRGBA BaseColor;
	public readonly Vector4 MetallicRoughness;
	public readonly Vector4 EmissiveFactorIntensity;
	public readonly Vector4 UvOffsetScale;
	public readonly uint AlbedoHandle;
	public readonly uint OrmHandle;
	public readonly uint NormalHandle;
	public readonly uint EmissiveHandle;
	public readonly uint SamplerHandle;

	/// <summary>Bits from <see cref="GpuMaterialFlags"/>.</summary>
	public readonly uint MaterialFlags;
	public readonly uint ShadingWord0;
	public readonly uint ShadingWord1;
	public readonly Vector4 ShadingParameters;

	/// <summary>A <see cref="WindMode"/> value; see <see cref="GpuMaterialWind"/>.</summary>
	public readonly uint WindMode;

	/// <summary>Strength and flutter scale as two halves; see <see cref="GpuMaterialWind"/>.</summary>
	public readonly uint WindScales;

	/// <summary>Keeps the wind row 16 bytes, as Slang lays it out.</summary>
	public readonly uint WindPad0;
	public readonly uint WindPad1;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuDecalProjectorData
{
	public GpuDecalProjectorData(
		Matrix4x4 localToWorld,
		Matrix4x4 worldToLocal,
		Vector4 uvScaleOffset,
		ColorRGBA tint,
		Vector4 opacities,
		Vector4 materialFactorsEmissive,
		uint channelMask,
		uint albedoHandle,
		uint normalHandle,
		uint materialHandle,
		uint emissiveHandle,
		uint samplerHandle)
	{
		LocalToWorld = localToWorld;
		WorldToLocal = worldToLocal;
		UvScaleOffset = uvScaleOffset;
		Tint = tint;
		Opacities = opacities;
		MaterialFactorsEmissive = materialFactorsEmissive;
		ChannelMask = channelMask;
		AlbedoHandle = albedoHandle;
		NormalHandle = normalHandle;
		MaterialHandle = materialHandle;
		EmissiveHandle = emissiveHandle;
		SamplerHandle = samplerHandle;
		_pad0 = 0;
		_pad1 = 0;
		_pad2 = 0;
	}

	public readonly Matrix4x4 LocalToWorld;
	public readonly Matrix4x4 WorldToLocal;
	public readonly Vector4 UvScaleOffset;
	public readonly ColorRGBA Tint;
	public readonly Vector4 Opacities;
	public readonly Vector4 MaterialFactorsEmissive;
	public readonly uint ChannelMask;
	public readonly uint AlbedoHandle;
	public readonly uint NormalHandle;
	public readonly uint MaterialHandle;
	public readonly uint EmissiveHandle;
	public readonly uint SamplerHandle;
	private readonly uint _pad0;
	private readonly uint _pad1;
	private readonly uint _pad2;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuFogVolumeData
{
	public GpuFogVolumeData(Matrix4x4 worldToLocal, Vector4 albedoExtinction, Vector4 parameters)
	{
		WorldToLocal = worldToLocal;
		AlbedoExtinction = albedoExtinction;
		Parameters = parameters;
	}

	public readonly Matrix4x4 WorldToLocal;
	public readonly Vector4 AlbedoExtinction;
	/// <summary>x anisotropy, y blend distance in normalized local space, z shape.</summary>
	public readonly Vector4 Parameters;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuFogCellHeader
{
	public GpuFogCellHeader(uint offset, uint count)
	{
		Offset = offset;
		Count = count;
	}

	public readonly uint Offset;
	public readonly uint Count;
}

/// <summary>One terrain material table write. Mirrors GpuTerrainMaterialUpdateData in draw_data.slang.</summary>
[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuTerrainMaterialUpdateData
{
	public GpuTerrainMaterialUpdateData(uint materialHandle, in GpuTerrainMaterialData data)
	{
		MaterialHandle = materialHandle;
		TileTableStart = data.TileTableStart;
		TileGridWidth = data.TileGridWidth;
		TileGridHeight = data.TileGridHeight;
		HasLayerMaps = data.HasLayerMaps;
		HeightmapSamplerHandle = data.HeightmapSamplerHandle;
		LayerSamplerHandle = data.LayerSamplerHandle;
		LayerMapSamplerHandle = data.LayerMapSamplerHandle;
		LayerStart = data.LayerStart;
		LayerCount = data.LayerCount;
		HeightBlendSharpness = data.HeightBlendSharpness;
		HeightScale = data.HeightScale;
		AutoMaterialBlendDegrees = data.AutoMaterialBlendDegrees;
		TileGridMinX = data.TileGridMinX;
		TileGridMinY = data.TileGridMinY;
		TileSizeX = data.TileSizeX;
		TileSizeZ = data.TileSizeZ;
		HeightmapWidth = data.HeightmapWidth;
		HeightmapHeight = data.HeightmapHeight;
		LayerMapWidth = data.LayerMapWidth;
		LayerMapHeight = data.LayerMapHeight;
		_pad0 = 0;
		_pad1 = 0;
		_pad2 = 0;
	}

	public readonly uint MaterialHandle;
	public readonly uint TileTableStart;
	public readonly uint TileGridWidth;
	public readonly uint TileGridHeight;
	public readonly uint HasLayerMaps;
	public readonly uint HeightmapSamplerHandle;
	public readonly uint LayerSamplerHandle;
	public readonly uint LayerMapSamplerHandle;
	public readonly uint LayerStart;
	public readonly uint LayerCount;
	public readonly float HeightBlendSharpness;
	public readonly float HeightScale;
	public readonly float AutoMaterialBlendDegrees;
	public readonly int TileGridMinX;
	public readonly int TileGridMinY;
	public readonly float TileSizeX;
	public readonly float TileSizeZ;
	public readonly uint HeightmapWidth;
	public readonly uint HeightmapHeight;
	public readonly uint LayerMapWidth;
	public readonly uint LayerMapHeight;
	private readonly uint _pad0;
	private readonly uint _pad1;
	private readonly uint _pad2;
}

[StructLayout(LayoutKind.Sequential, Pack = 4)]
internal readonly struct GpuTerrainLayerUpdateData
{
	public GpuTerrainLayerUpdateData(
		uint materialHandle,
		uint layerStart,
		uint layerIndex,
		uint albedoHandle,
		uint normalHandle,
		uint ormHandle,
		uint heightHandle,
		uint hasHeight,
		float scale,
		uint autoMaterial,
		uint useMinimumSlope,
		float minimumSlopeDegrees,
		uint hasNormal,
		uint hasOrm,
		uint glints = 0u)
	{
		MaterialHandle = materialHandle;
		LayerStart = layerStart;
		LayerIndex = layerIndex;
		AlbedoHandle = albedoHandle;
		NormalHandle = normalHandle;
		OrmHandle = ormHandle;
		HeightHandle = heightHandle;
		HasHeight = hasHeight;
		Scale = scale;
		AutoMaterial = autoMaterial;
		UseMinimumSlope = useMinimumSlope;
		MinimumSlopeDegrees = minimumSlopeDegrees;
		HasNormal = hasNormal;
		HasOrm = hasOrm;
		Glints = glints;
	}

	public readonly uint MaterialHandle;
	public readonly uint LayerStart;
	public readonly uint LayerIndex;
	public readonly uint AlbedoHandle;
	public readonly uint NormalHandle;
	public readonly uint OrmHandle;
	public readonly uint HeightHandle;
	public readonly uint HasHeight;
	public readonly float Scale;
	public readonly uint AutoMaterial;
	public readonly uint UseMinimumSlope;
	public readonly float MinimumSlopeDegrees;
	public readonly uint HasNormal;
	public readonly uint HasOrm;
	public readonly uint Glints;
	private readonly uint _pad3;

	/// <summary>
	/// A row of a terrain's indirection table, which shares the terrain layer table with the layers: row
	/// <paramref name="rowIndex"/> after <paramref name="tableStart"/>. The layer row's first fields carry the tile's
	/// heightmap, layer index map and layer weight map handles, its resident mip and whether it exists, and its hole
	/// mask's handle and whether it has holes, and its normal map's handle and whether it has one (see
	/// TerrainNormalMapCache); see LoadTerrainTileEntry in terrain_height_sampling.slang.
	/// </summary>
	public static GpuTerrainLayerUpdateData ForTile(
		uint materialHandle,
		uint tableStart,
		uint rowIndex,
		uint heightmapHandle,
		uint layerIndexMapHandle,
		uint layerWeightMapHandle,
		uint residentMip,
		bool present,
		uint holeMaskHandle = 0,
		bool hasHoles = false,
		uint normalMapHandle = 0,
		bool hasNormalMap = false)
	{
		return new GpuTerrainLayerUpdateData(
			materialHandle,
			tableStart,
			rowIndex,
			heightmapHandle,
			layerIndexMapHandle,
			layerWeightMapHandle,
			residentMip,
			present ? 1u : 0u,
			0.0f,
			holeMaskHandle,
			hasHoles ? 1u : 0u,
			0.0f,
			normalMapHandle,
			hasNormalMap ? 1u : 0u);
	}
}
