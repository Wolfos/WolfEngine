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

public sealed class SkeletonAssetSummary
{
	public string RelativeImportedSkeletonPath { get; set; } = string.Empty;
	public int BoneCount { get; set; }
	public string RootBoneName { get; set; } = string.Empty;

	/// <summary>Number of humanoid roles the skeleton maps; 0 when it is not a humanoid.</summary>
	public int HumanoidRoleCount { get; set; }

	/// <summary>Why the skeleton's humanoid mapping in its source's import settings was not applied; empty when it was or there is none.</summary>
	public string[] HumanoidErrors { get; set; } = [];
}

internal sealed class AnimationClipAssetSummary
{
	public string RelativeImportedClipPath { get; set; } = string.Empty;
	public float Duration { get; set; }
	public float FramesPerSecond { get; set; }
	public int TransformTrackCount { get; set; }
	public int PropertyTrackCount { get; set; }
}

public sealed class Model3DAssetSummary
{
	public string RelativeImportedModelPath { get; set; } = string.Empty;
	public int RootNodeCount { get; set; }
	public int SkeletonCount { get; set; }
	public int AnimationCount { get; set; }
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

internal sealed class TextureAsset
{
	public TextureImportSettings ImportSettings { get; set; } = new();
}

public sealed class TextureImportSettings
{
	/// <summary>
	/// What the texture holds, which picks its color space and compression. HDR sources are always linear;
	/// they compress to BC6H unless the semantic is <see cref="TextureSemantic.Unknown"/>, which keeps them as
	/// uncompressed half floats.
	/// </summary>
	public TextureSemantic TextureSemantic { get; set; } = TextureSemantic.BaseColor;
	public int MaxResolution { get; set; } = 8192;

	/// <summary>Whether the source is imported as a 2D texture or converted to a cube texture.</summary>
	public TextureShape Shape { get; set; } = TextureShape.Texture2D;

	/// <summary>
	/// Face size in texels of a <see cref="TextureShape.Cube"/> import, or zero to derive it from the source:
	/// a quarter of an equirectangular source's width, or the face size of a strip, rounded to a power of two.
	/// </summary>
	public int CubemapFaceSize { get; set; }

	/// <summary>
	/// Scales each generated mip's alpha so the same fraction of texels passes <see cref="AlphaCoverageCutoff"/> as at
	/// full size. Averaging thin leaves into the transparent background otherwise thins alpha-tested foliage out with
	/// distance. Only for 8-bit 2D textures whose alpha is alpha-tested.
	/// </summary>
	public bool PreserveAlphaCoverage { get; set; }

	/// <summary>The alpha cutoff coverage is preserved at; match it to the cutoff of the materials using the texture.</summary>
	public float AlphaCoverageCutoff { get; set; } = 0.5f;
}

public enum TextureShape
{
	Texture2D = 0,

	/// <summary>
	/// Six faces, read from an equirectangular (2:1) panorama, or from a horizontal (6:1) or vertical (1:6)
	/// strip of faces in +X, -X, +Y, -Y, +Z, -Z order.
	/// </summary>
	Cube = 1
}

/// <summary>An extra clip sub-asset compiled from a take in the same source file.</summary>
public sealed class AnimationClipImportVariant
{
	public string SourceClipKey { get; set; } = string.Empty;
	public string Name { get; set; } = string.Empty;
}

/// <summary>A skeleton's humanoid description as authored: which bone plays each role.</summary>
public sealed class HumanoidRigSettings
{
	/// <summary>
	/// Bone name by <see cref="HumanoidBone"/> role name, the names of Unity's <c>HumanBodyBones</c>. Kept as written,
	/// even while incomplete, so it can be edited role by role; it is only applied once it describes a humanoid.
	/// </summary>
	public Dictionary<string, string> Bones { get; set; } = new(StringComparer.Ordinal);

	/// <summary>
	/// The pose retargeting measures the skeleton's animation from, normally its T-pose, as a local transform by bone
	/// name. Bones it leaves out keep their bind transform, and an empty pose makes the bind pose the reference pose. See
	/// <see cref="HumanoidRig.ReferencePoseLocal"/>.
	/// </summary>
	public Dictionary<string, HumanoidReferenceBone> ReferencePose { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>A bone's local transform in a humanoid rig's reference pose.</summary>
public sealed class HumanoidReferenceBone
{
	public float[] Position { get; set; } = [0.0f, 0.0f, 0.0f];

	/// <summary>x, y, z, w.</summary>
	public float[] Rotation { get; set; } = [0.0f, 0.0f, 0.0f, 1.0f];
	public float[] Scale { get; set; } = [1.0f, 1.0f, 1.0f];
}

public sealed class ModelImportSettings
{
	/// <summary>Explicit rig for animation-only sources. No retargeting is performed.</summary>
	public Guid AnimationSkeletonId { get; set; }

	/// <summary>
	/// Level of detail switch thresholds for the model's meshes and its generated <see cref="WolfEngine.LodGroup"/>,
	/// as fractions of the screen height, one per transition, decreasing. Empty uses the defaults. See docs/mesh-lod.md.
	/// </summary>
	public float[] LodScreenSizes { get; set; } = [];
	public List<string> IgnoredAnimationChannels { get; set; } = [];

	/// <summary>Editor-authored timeline metadata, keyed by the persistent animation sub-asset key.</summary>
	public Dictionary<string, AnimationClipMetadata> AnimationClips { get; set; } = new(StringComparer.Ordinal);

	/// <summary>Additional clips sharing an imported take's motion while owning a different timeline.</summary>
	public Dictionary<string, AnimationClipImportVariant> AnimationClipVariants { get; set; } = new(StringComparer.Ordinal);

	/// <summary>
	/// Humanoid descriptions of the model's skeletons, keyed by the skeleton sub-asset key (<c>skeleton:0</c>). Each maps
	/// <see cref="HumanoidBone"/> role names to bone names; a skeleton whose mapping is valid is imported with a
	/// <see cref="Skeleton.Humanoid"/> rig, so animation made for another humanoid skeleton plays on it.
	/// </summary>
	public Dictionary<string, HumanoidRigSettings> HumanoidRigs { get; set; } = new(StringComparer.Ordinal);

	/// <summary>
	/// Uniform scale applied while the source file is parsed. Assimp's global-scale step bakes it
	/// into mesh vertices, bone offset matrices, animation position keys and node translations, so
	/// no scale is left on the imported hierarchy for the runtime to carry.
	/// </summary>
	public float ScaleFactor { get; set; } = 1.0f;

	/// <summary>
	/// Meta files are hand-editable, and a zero, negative or NaN factor would collapse a model to a
	/// point rather than fail loudly, so the import falls back to the identity scale instead.
	/// </summary>
	public float GetEffectiveScaleFactor()
	{
		return float.IsFinite(ScaleFactor) && ScaleFactor > 0.0f ? ScaleFactor : 1.0f;
	}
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
	/// humanoid, which is every skeleton written before version 2. Compiled from <see cref="ModelImportSettings.HumanoidRigs"/>.
	/// </summary>
	public int[] HumanoidBoneIndices { get; set; } = [];

	/// <summary>
	/// The humanoid rig's reference pose, a local transform per bone (<see cref="HumanoidRig.ReferencePoseLocal"/>), or
	/// empty when the bind pose is the reference pose, which is every skeleton written before version 3. Compiled from
	/// <see cref="HumanoidRigSettings.ReferencePose"/>.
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

public sealed class ImportedModelAssetFile
{
	public const int CurrentVersion = 3;

	public int Version { get; set; } = CurrentVersion;
	public string Name { get; set; } = string.Empty;
	public List<ImportedModelAssetNode> Nodes { get; set; } = new();

	/// <summary>Skeleton sub-assets produced by this source, in the order the importer discovered them.</summary>
	public List<Guid> SkeletonNodeIds { get; set; } = new();

	/// <summary>Animation clip sub-assets produced by this source.</summary>
	public List<Guid> AnimationNodeIds { get; set; } = new();

	/// <summary>
	/// The <see cref="WolfEngine.LodGroup"/> placing the model adds to its root, or null. Generated when two or more of
	/// the model's renderers have levels of detail, so they switch together. See docs/mesh-lod.md.
	/// </summary>
	public ImportedModelLodGroup? LodGroup { get; set; }
}

/// <summary>A generated <see cref="WolfEngine.LodGroup"/>, with its bounds in the model's space: the space of the root's parent.</summary>
public sealed class ImportedModelLodGroup
{
	public float[] ScreenSizes { get; set; } = [];
	public Vector3 BoundsCenter { get; set; }
	public float BoundsRadius { get; set; }
}

public sealed class ImportedModelAssetNode
{
	public string? BoneParentName { get; set; }
	public Matrix4x4? SkinBindToRig { get; set; }
	public string Name { get; set; } = string.Empty;
	public Matrix4x4 LocalTransform { get; set; } = Matrix4x4.Identity;
	public List<ImportedModelAssetMeshInstance> Meshes { get; set; } = new();
	public int ParentIndex { get; set; } = -1;
}

public sealed class ImportedModelAssetMeshInstance
{
	public string Name { get; set; } = string.Empty;
	public Guid MeshNodeId { get; set; }
	public Guid MaterialNodeId { get; set; }

	/// <summary>Skeleton this mesh is skinned to, or <see cref="Guid.Empty"/> for static geometry.</summary>
	public Guid SkeletonNodeId { get; set; }
}
