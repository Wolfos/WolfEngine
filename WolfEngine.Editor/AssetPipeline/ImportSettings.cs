using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.Importing;

namespace WolfEngine.AssetPipeline;

/// <summary>A texture source's import settings, kept in its <c>.meta</c>.</summary>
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

/// <summary>Whether a texture source is imported as a 2D texture or converted to a cube texture.</summary>
public enum TextureShape
{
	Texture2D = 0,

	/// <summary>
	/// Six faces, read from an equirectangular (2:1) panorama, or from a horizontal (6:1) or vertical (1:6)
	/// strip of faces in +X, -X, +Y, -Y, +Z, -Z order.
	/// </summary>
	Cube = 1
}

/// <summary>A 3D model source's import settings, kept in its <c>.meta</c>.</summary>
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
