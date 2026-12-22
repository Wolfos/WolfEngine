using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.Rendering;

namespace WolfEngine.Importing;

public enum TextureSemantic
{
	Unknown = 0,
	BaseColor,
	Normal,
	MetallicRoughness,
	Occlusion,
	Emissive,
	BaseColorTransparent
}

internal record ImportedScene(
	string Name,
	List<ImportedMaterial> Materials,
	List<ImportedTexture> Textures,
	List<ImportedNode> Nodes,
	List<ImportedSkeleton> Skeletons,
	List<ImportedAnimation> Animations
);

internal record struct ImportedMaterial(
	ColorRGBA BaseColor,
	float MetallicFactor,
	float RoughnessFactor,
	float NormalScale,
	Vector3 EmissiveFactor,
	float EmissiveIntensity,
	int? BaseColorTextureIndex,
	int? NormalTextureIndex,
	int? MetallicRoughnessTextureIndex,
	int? OcclusionTextureIndex,
	int? EmissiveTextureIndex,
	AlphaMode AlphaMode,
	float AlphaCutoff,
	bool DoubleSided,
	float ClearCoatFactor = 0.0f,
	float ClearCoatRoughnessFactor = 0.0f,
	int? ClearCoatTextureIndex = null
);

/// <summary>
/// Decoded texture content before it is compiled for a backend.
/// </summary>
/// <param name="Format">
/// Pixel layout of <see cref="MipLevels"/>: <see cref="TextureFormat.Rgba8Unorm"/> for 8-bit sources, or
/// <see cref="TextureFormat.Rgba16Float"/> for HDR sources, whose linear values are kept as half floats.
/// </param>
/// <param name="AlphaCoverageCutoff">
/// When above zero, the alpha cutoff whose coverage generated mips preserve; see
/// <c>TextureImportSettings.PreserveAlphaCoverage</c>.
/// </param>
/// <param name="Dimension">
/// <see cref="TextureDimension.Cube"/> once a source has been converted to six faces; <see cref="Width"/> and
/// <see cref="Height"/> are then the face size and each mip holds the faces back to back.
/// </param>
internal record struct ImportedTexture(
	string NameOrPath,
	int Width,
	int Height,
	bool IsSrgb,
	TextureSemantic Semantic,
	TextureMipData[] MipLevels,
	TextureFormat Format = TextureFormat.Rgba8Unorm,
	TextureDimension Dimension = TextureDimension.Texture2D,
	float AlphaCoverageCutoff = 0.0f)
{
	public int Channels => 4;
	public int MipCount => MipLevels?.Length ?? 0;
	public byte[] PixelData => MipLevels is { Length: > 0 } ? MipLevels[0].Data : [];
	public bool IsHdr => Format == TextureFormat.Rgba16Float;
	public int Depth => Dimension == TextureDimension.Cube
		? TextureDescriptor.CubeFaceCount
		: 1;
}

internal record ImportedNode(
	string Name,
	Matrix4x4 LocalTransform,
	List<ImportedNodeMesh> Meshes,
	int ParentIndex,
	string? BoneParentName = null,
	Matrix4x4? SkinBindToRig = null
);

internal record struct ImportedNodeMesh(
	string Name,
	Mesh Mesh,
	int MaterialIndex,
	int SkeletonIndex = -1
);

/// <summary>
/// A bone hierarchy lifted out of the source node graph. Bones deliberately do not appear in
/// <see cref="ImportedScene.Nodes"/>, so they never become entities.
/// </summary>
internal record ImportedSkeleton(
	string Name,
	string[] BoneNames,
	int[] ParentIndices,
	BoneTransform[] BindPoseLocal,
	Matrix4x4[] InverseBindMatrices
);

internal record ImportedAnimation(
	string Name,
	float Duration,
	float FramesPerSecond,
	int SkeletonIndex,
	TransformTrack[] TransformTracks,
	PropertyTrack[] PropertyTracks
);
