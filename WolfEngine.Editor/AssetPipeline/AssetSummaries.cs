namespace WolfEngine.AssetPipeline;

/// <summary>What the asset database records about an imported skeleton: read it with <see cref="AssetDatabaseEntry.GetRequiredSummary{T}"/>.</summary>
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

/// <summary>
/// What the asset database records about an imported 3D model: read it with
/// <see cref="AssetDatabaseEntry.GetRequiredSummary{T}"/>. The model's hierarchy is in the
/// <see cref="ImportedModelAssetFile"/> at <see cref="RelativeImportedModelPath"/>.
/// </summary>
public sealed class Model3DAssetSummary
{
	public string RelativeImportedModelPath { get; set; } = string.Empty;
	public int RootNodeCount { get; set; }
	public int SkeletonCount { get; set; }
	public int AnimationCount { get; set; }
}
