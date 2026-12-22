using System.Numerics;
using System.Text.Json;
using WolfEngine.Animation;
using WolfEngine.Importing;
using WolfEngine.Rendering;

namespace WolfEngine.AssetPipeline;

public enum AssetType
{
	Texture2D,
	Material,
	DataAsset,
	Terrain,
	Mesh,
	Model3D,
	Scene,
	SceneCell,
	Prefab,
	AudioClip,
	// Persisted as integers in the SQLite index, so new members are appended rather than inserted.
	Skeleton,
	AnimationClip,
	ColorLookupTable,
	AnimationGraph,
	AnimationSet,
	AnimationSequence, // Reserved for legacy source migration; sequences are no longer runtime assets.
	BoneMask,
	Font,
	ComputeShader,
	YarnProject,
	YarnScript
}

public enum MaterialAssetType
{
	Opaque,
	AlphaTest,
	AlphaBlend,

	/// <summary>
	/// Alpha-tested, two-sided leaves and grass that let light through from behind. See <see cref="FoliageMaterialSettings"/>.
	/// </summary>
	Foliage,

	/// <summary>
	/// The surface of a river or lake, drawn by a <see cref="WolfEngine.WaterBody"/>. Transparent and two-sided, so it is
	/// seen from under water too. See <see cref="WaterMaterialSettings"/>.
	/// </summary>
	Water,

	/// <summary>An octahedral impostor baked from a prefab. See <see cref="ImpostorMaterialSettings"/> and docs/impostors.md.</summary>
	Impostor
}

public sealed class AssetDatabase
{
	private static IAssetInstanceRegistry? _instanceRegistry;

	public List<AssetDatabaseEntry> Assets { get; set; } = new();

	public static void SetInstanceRegistry(IAssetInstanceRegistry? instanceRegistry)
	{
		_instanceRegistry = instanceRegistry;
	}

	public static void ClearInstanceRegistry()
	{
		_instanceRegistry = null;
	}

	public static T? GetInstance<T>(Guid nodeId)
	{
		if (nodeId == Guid.Empty)
		{
			return default;
		}

		var instanceRegistry = _instanceRegistry
		                       ?? throw new InvalidOperationException(
			                       "No asset instance registry has been configured.");
		var instance = instanceRegistry.GetInstance(nodeId, typeof(T));
		if (instance is null)
		{
			return default;
		}

		if (instance is T typedInstance)
		{
			return typedInstance;
		}

		throw new InvalidOperationException(
			$"Asset node '{nodeId}' resolved to '{instance.GetType().FullName}', which cannot be assigned to '{typeof(T).FullName}'.");
	}
}

public sealed class AssetDatabaseEntry
{
	public Guid Id { get; set; }
	public Guid SourceId { get; set; }
	public AssetType Type { get; set; }
	public string Name { get; set; } = string.Empty;
	public string NodeKey { get; set; } = string.Empty;
	public bool IsGenerated { get; set; }
	public string RelativeSourcePath { get; set; } = string.Empty;
	public string RelativeAssetPath { get; set; } = string.Empty;
	public string RelativeStatePath { get; set; } = string.Empty;
	public string RelativeMetaPath { get; set; } = string.Empty;
	internal List<AssetArtifactRecord> Artifacts { get; set; } = new();
	public string SummaryJson { get; set; } = "{}";

	public string GetEffectiveRelativeStatePath()
	{
		return string.IsNullOrWhiteSpace(RelativeStatePath) ? RelativeMetaPath : RelativeStatePath;
	}

	public bool TryGetSummary<T>(out T summary)
	{
		if (string.IsNullOrWhiteSpace(SummaryJson) || string.Equals(SummaryJson, "{}", StringComparison.Ordinal))
		{
			summary = default!;
			return false;
		}

		try
		{
			summary = AssetPipelineSerialization.Deserialize<T>(SummaryJson);
			return summary is not null;
		}
		catch (JsonException)
		{
			summary = default!;
			return false;
		}
	}

	public T GetRequiredSummary<T>()
	{
		if (TryGetSummary<T>(out var summary))
		{
			return summary;
		}

		throw new InvalidOperationException($"Asset node '{Id}' is missing a '{typeof(T).FullName}' summary.");
	}

	public void SetSummary<T>(T summary)
	{
		ArgumentNullException.ThrowIfNull(summary);
		SummaryJson = AssetPipelineSerialization.Serialize(summary);
	}
}

internal sealed class TextureAssetSummary
{
	public string RelativeSourceAssetPath { get; set; } = string.Empty;
	public string RelativeImportedPath { get; set; } = string.Empty;
	public string RelativeRuntimeArtifactPath { get; set; } = string.Empty;
	public int Width { get; set; }
	public int Height { get; set; }
	public int Channels { get; set; }
	public TextureSemantic Semantic { get; set; }
	public string SourceExtension { get; set; } = string.Empty;

	/// <summary>Shape of the imported texture. For a cube, <see cref="Width"/> and <see cref="Height"/> are its face size.</summary>
	public TextureDimension Dimension { get; set; } = TextureDimension.Texture2D;

	/// <summary>Whether the source held HDR (half-float) content rather than 8-bit color.</summary>
	public bool IsHdr { get; set; }
}

internal sealed class ComputeShaderAssetSummary
{
	/// <summary>The functions marked <c>[shader("compute")]</c>, in source order.</summary>
	public string[] EntryPoints { get; set; } = [];
}

internal sealed class ColorLookupTableAssetSummary
{
	public string Title { get; set; } = string.Empty;
	public int Size { get; set; }
}

internal sealed class MaterialAssetSummary
{
	public MaterialAssetType MaterialType { get; set; }
}

internal sealed class DataAssetSummary
{
	public string DataAssetType { get; set; } = string.Empty;
	public string DataAssetTypeId { get; set; } = string.Empty;
	public string DisplayName { get; set; } = string.Empty;
}

internal sealed class TerrainAssetSummary
{
	/// <summary>Height samples per tile along X.</summary>
	public int HeightmapWidth { get; set; }
	public int HeightmapHeight { get; set; }

	/// <summary>Layer-map texels per tile along X.</summary>
	public int LayerMapWidth { get; set; }
	public int LayerMapHeight { get; set; }
	public int LayerMipCount { get; set; }

	/// <summary>How many tiles the terrain has; one for a terrain migrated from the one-heightmap format.</summary>
	public int TileCount { get; set; } = 1;

	/// <summary>The tile size along X, or zero when the terrain component supplies it.</summary>
	public float TileSizeX { get; set; }
	public float TileSizeZ { get; set; }
}

internal sealed class MeshAssetSummary
{
	/// <summary>Legacy instance GUIDs resolve through this mesh; empty for the canonical asset.</summary>
	public Guid CanonicalMeshNodeId { get; set; }
	public string RelativeImportedMeshPath { get; set; } = string.Empty;
	public int VertexCount { get; set; }
	public int IndexCount { get; set; }
	public bool IsSkinned { get; set; }

	/// <summary>Number of levels of detail including this mesh, so 1 for a mesh without coarser levels.</summary>
	public int LodLevelCount { get; set; } = 1;
}

internal sealed class AnimationClipAssetSummary
{
	public string RelativeImportedClipPath { get; set; } = string.Empty;
	public float Duration { get; set; }
	public float FramesPerSecond { get; set; }
	public int TransformTrackCount { get; set; }
	public int PropertyTrackCount { get; set; }
}

internal sealed class SceneAssetSummary
{
	public Guid GlobalCellId { get; set; }
	public int SpatialCellCount { get; set; }
}

internal sealed class SceneCellAssetSummary
{
	public string RelativeCellPath { get; set; } = string.Empty;
	public bool IsGlobal { get; set; }
	public int X { get; set; }
	public int Y { get; set; }
}

internal sealed class PrefabAssetSummary
{
	public Guid RootEntityId { get; set; }
	public int EntityCount { get; set; }
}

/// <summary>
/// The authoring type <see cref="Texture"/> is declared with. Textures are imported from image files, whose settings are
/// in their <c>.meta</c>, so it holds nothing.
/// </summary>
internal sealed class TextureAsset
{
}

public sealed class MaterialAsset : MaterialSurfaceProperties
{
	public const int CurrentVersion = 2;
	public const string FileExtension = ".mat.json";

	public int Version { get; set; } = CurrentVersion;
	public AssetType AssetType { get; set; } = AssetType.Material;
	public MaterialAssetType MaterialType { get; set; } = MaterialAssetType.Opaque;
	public float AlphaCutoff { get; set; } = 0.5f;
	public bool DoubleSided { get; set; }

	/// <summary>The foliage shading settings. Read only when <see cref="MaterialType"/> is Foliage.</summary>
	public FoliageMaterialSettings Foliage { get; set; } = new();

	/// <summary>
	/// Traces reflections from the surface instead of reading them from the sky. Read only for AlphaBlend and Water
	/// materials; opaque surfaces always get them when the view traces reflections.
	/// </summary>
	public bool TracedReflections { get; set; }

	/// <summary>Whether the material traces its reflections: <see cref="TracedReflections"/> on a transparent type.</summary>
	public bool UsesTracedReflections()
	{
		return TracedReflections &&
		       (MaterialType == MaterialAssetType.AlphaBlend || MaterialType == MaterialAssetType.Water);
	}

	/// <summary>The water shading settings. Read only when <see cref="MaterialType"/> is Water.</summary>
	public WaterMaterialSettings Water { get; set; } = new();

	/// <summary>
	/// The impostor's frame layout, written by the impostor baker with the textures it describes. Null, and left out of
	/// the file, for every other material type, so adding it did not rewrite existing materials.
	/// </summary>
	[System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
	public ImpostorMaterialSettings? Impostor { get; set; }

	/// <summary>
	/// The clear coat over the surface, or null for none, which leaves it out of the file. Read only for Opaque, AlphaTest
	/// and AlphaBlend materials.
	/// </summary>
	[System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
	public ClearCoatMaterialSettings? ClearCoat { get; set; }

	/// <summary>
	/// Flakes that sparkle in the sun, or null for none, which leaves them out of the file. Read only for Opaque and
	/// AlphaTest materials.
	/// </summary>
	[System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
	public GlintSettings? Glints { get; set; }

	/// <summary>
	/// Whether the material renders both faces. Foliage always does, since it lights back faces, and so does water, which
	/// is seen from below when the camera is under it. An impostor's card faces the view however it is wound.
	/// </summary>
	public bool RendersDoubleSided()
	{
		return DoubleSided ||
		       MaterialType == MaterialAssetType.Foliage ||
		       MaterialType == MaterialAssetType.Water ||
		       MaterialType == MaterialAssetType.Impostor;
	}

	/// <summary>The runtime foliage shading model, or null when the material is not Foliage.</summary>
	public FoliageShading? GetFoliageShading()
	{
		if (MaterialType != MaterialAssetType.Foliage)
		{
			return null;
		}

		return Foliage.ToShading();
	}

	/// <summary>The runtime water shading model, or null when the material is not Water.</summary>
	public WaterShading? GetWaterShading()
	{
		if (MaterialType != MaterialAssetType.Water)
		{
			return null;
		}

		return Water.ToShading();
	}

	/// <summary>The runtime impostor shading model, or null when the material is not Impostor.</summary>
	public ImpostorShading? GetImpostorShading()
	{
		if (MaterialType != MaterialAssetType.Impostor)
		{
			return null;
		}

		return (Impostor ?? new ImpostorMaterialSettings()).ToShading();
	}

	/// <summary>The runtime clear coat, or null when the material has none or its type does not take one.</summary>
	public ClearCoatShading? GetClearCoatShading()
	{
		if (MaterialType is not (MaterialAssetType.Opaque or MaterialAssetType.AlphaTest or MaterialAssetType.AlphaBlend))
		{
			return null;
		}

		return ClearCoat?.ToShading();
	}

	/// <summary>The runtime glints, or null when the material has none or its type does not take them.</summary>
	public GlintShading? GetGlintShading()
	{
		if (MaterialType is not (MaterialAssetType.Opaque or MaterialAssetType.AlphaTest))
		{
			return null;
		}

		return Glints?.ToShading();
	}

	/// <summary>How the material moves in the scene's wind. Any material type can use it.</summary>
	public MaterialWind Wind { get; set; } = new();

	// Retained as a compatibility convenience for callers that operate on surface properties.
	public MaterialSurfaceProperties GetActiveProperties() => this;
}

public sealed class FoliageMaterialSettings
{
	public float Translucency { get; set; } = 0.5f;
	public FoliageNormalMode NormalMode { get; set; } = FoliageNormalMode.Mesh;
	public float NormalBlend { get; set; } = 0.5f;
	public float TintVariation { get; set; }
	public ColorRGBA HealthyTint { get; set; } = ColorRGBA.White;
	public ColorRGBA DryTint { get; set; } = new(1.0f, 0.8f, 0.45f, 1.0f);

	internal FoliageShading ToShading()
	{
		return new FoliageShading(
			Math.Clamp(Translucency, 0.0f, 1.0f),
			NormalMode,
			Math.Clamp(NormalBlend, 0.0f, 1.0f),
			Math.Clamp(TintVariation, 0.0f, 1.0f),
			HealthyTint,
			DryTint);
	}
}

/// <summary>A Water material's settings; see <see cref="WaterShading"/> for what each does.</summary>
public sealed class WaterMaterialSettings
{
	/// <summary>Clear river water: red goes first, so deep water turns blue-green.</summary>
	public Vector3 AbsorptionPerMeter { get; set; } = new(0.45f, 0.09f, 0.06f);
	public float FoamAmount { get; set; } = 1.0f;
	public float NormalTilingMeters { get; set; } = 4.0f;
	public float RefractionStrength { get; set; } = 0.03f;
	public float ShoreFadeMeters { get; set; } = 0.3f;
	public float FlowNormalStrength { get; set; } = 0.5f;

	internal WaterShading ToShading()
	{
		return new WaterShading(
			Vector3.Max(AbsorptionPerMeter, Vector3.Zero),
			Math.Max(0.0f, FoamAmount),
			Math.Max(0.01f, NormalTilingMeters),
			Math.Clamp(RefractionStrength, 0.0f, 0.25f),
			Math.Max(0.001f, ShoreFadeMeters),
			Math.Clamp(FlowNormalStrength, 0.0f, 1.0f));
	}
}

/// <summary>A material's clear coat; see <see cref="ClearCoatShading"/> for what each setting does.</summary>
public sealed class ClearCoatMaterialSettings
{
	public float Strength { get; set; } = 1.0f;
	public float Roughness { get; set; } = 0.05f;

	internal ClearCoatShading ToShading()
	{
		return new ClearCoatShading(
			Math.Clamp(Strength, 0.0f, 1.0f),
			Math.Clamp(Roughness, 0.0f, 1.0f));
	}
}

/// <summary>An Impostor material's frame layout; see <see cref="ImpostorShading"/>.</summary>
public sealed class ImpostorMaterialSettings
{
	public int FramesPerSide { get; set; } = 12;
	public ImpostorProjection Projection { get; set; } = ImpostorProjection.Hemisphere;

	/// <summary>See <see cref="ImpostorShading.AtlasCoverage"/>.</summary>
	public float AtlasCoverage { get; set; } = 1.0f;

	internal ImpostorShading ToShading()
	{
		return new ImpostorShading(FramesPerSide, Projection, AtlasCoverage);
	}
}

public sealed class DataAssetFile
{
	public const int CurrentVersion = 1;
	public const string FileExtension = ".data.json";

	public int Version { get; set; } = CurrentVersion;
	public AssetType AssetType { get; set; } = AssetType.DataAsset;
	public string DataAssetType { get; set; } = string.Empty;
	public string DataAssetTypeId { get; set; } = string.Empty;
	public System.Text.Json.JsonElement Data { get; set; }
}

public sealed class MaterialTextureAssignments
{
	public AssetRef<Texture> Albedo { get; set; }
	public AssetRef<Texture> Orm { get; set; }
	public AssetRef<Texture> Normal { get; set; }
	public AssetRef<Texture> Emissive { get; set; }
}

public abstract class MaterialSurfaceProperties
{
	public ColorRGBA BaseColor { get; set; } = ColorRGBA.White;
	// XY is UV offset; ZW is UV scale. Identity preserves older material assets.
	public Vector4 UvOffsetScale { get; set; } = new(0.0f, 0.0f, 1.0f, 1.0f);
	public float MetallicFactor { get; set; } = 1.0f;
	public float RoughnessFactor { get; set; } = 1.0f;
	public float NormalScale { get; set; } = 1.0f;
	public Vector3 EmissiveFactor { get; set; } = Vector3.Zero;
	public float EmissiveIntensity { get; set; } = 1.0f;
	public MaterialTextureAssignments Textures { get; set; } = new();
}

public sealed class ImportedMeshAssetFile
{
	public const int CurrentVersion = ImportedMeshSerializer.CurrentVersion;

	public int Version { get; set; } = CurrentVersion;
	public Vector4[] Vertices { get; set; } = [];
	public uint[] Indices { get; set; } = [];
	public uint[] ShadowOpaqueIndices { get; set; } = [];
	public uint[] ShadowAlphaTestIndices { get; set; } = [];
	public Vector3[] Normals { get; set; } = [];
	public Vector4[] Tangents { get; set; } = [];
	public Vector2[] UVs { get; set; } = [];

	/// <summary>
	/// Four bone influences per vertex, flattened. Empty for unskinned meshes, which is every mesh
	/// written before artifact version 2.
	/// </summary>
	public uint[] BoneIndices { get; set; } = [];

	public float[] BoneWeights { get; set; } = [];

	/// <summary>
	/// Mesh assets holding this mesh's coarser levels of detail, finest first, so entry 0 is level 1. This mesh is
	/// level 0. Empty for a mesh without levels, which is every mesh written before artifact version 4.
	/// </summary>
	public Guid[] LodLevelNodeIds { get; set; } = [];

	/// <summary>
	/// Authored switch thresholds, one per coarser level, decreasing. Empty keeps the defaults; see
	/// <see cref="Mesh.LodScreenSizes"/>. Written from version 5.
	/// </summary>
	public float[] LodScreenSizes { get; set; } = [];
}

public sealed class ImportedSkeletonAssetFile
{
	public const int CurrentVersion = 3;

	public int Version { get; set; } = CurrentVersion;
	public string Name { get; set; } = string.Empty;
	public string[] BoneNames { get; set; } = [];
	public int[] ParentIndices { get; set; } = [];
	public BoneTransform[] BindPoseLocal { get; set; } = [];
	public Matrix4x4[] InverseBindMatrices { get; set; } = [];

	/// <summary>
	/// The bone playing each <see cref="HumanoidBone"/> role, -1 where unmapped, or empty for a skeleton that is not a
	/// humanoid, which is every skeleton written before version 2. Compiled from the model import settings' <c>HumanoidRigs</c>.
	/// </summary>
	public int[] HumanoidBoneIndices { get; set; } = [];

	/// <summary>
	/// The humanoid rig's reference pose, a local transform per bone (<see cref="HumanoidRig.ReferencePoseLocal"/>), or
	/// empty when the bind pose is the reference pose, which is every skeleton written before version 3. Compiled from
	/// the humanoid rig settings' <c>ReferencePose</c>.
	/// </summary>
	public BoneTransform[] HumanoidReferencePose { get; set; } = [];

	public Skeleton ToSkeleton() =>
		new(Name, BoneNames, ParentIndices, BindPoseLocal, InverseBindMatrices, HumanoidBoneIndices, HumanoidReferencePose);
}

public sealed class ImportedAnimationClipAssetFile
{
	public const int CurrentVersion = 2;

	public int Version { get; set; } = CurrentVersion;
	public string Name { get; set; } = string.Empty;
	public float Duration { get; set; }
	public float FramesPerSecond { get; set; } = 30.0f;
	public bool Loop { get; set; } = true;
	public TransformTrack[] TransformTracks { get; set; } = [];
	public PropertyTrack[] PropertyTracks { get; set; } = [];
	public string SourceSkeletonName { get; set; } = string.Empty;
	public BoneTransform[] SourceBindPoseLocal { get; set; } = [];

	public AnimationCurve[] Curves { get; set; } = [];
	public AnimationMarker[] Markers { get; set; } = [];

	public AnimationClip ToClip() =>
		new(Name, Duration, FramesPerSecond, Loop, TransformTracks, PropertyTracks, SourceSkeletonName, SourceBindPoseLocal, Curves, Markers);
}
