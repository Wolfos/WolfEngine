using System.Numerics;

namespace WolfEngine.AssetPipeline;

/// <summary>
/// An imported 3D model's hierarchy, which the editor places as entities: its nodes with their meshes and materials,
/// and the skeletons and clips it produced. Written to the project's <c>Library</c> by the import; the runtime never
/// loads it.
/// </summary>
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

/// <summary>A node of an <see cref="ImportedModelAssetFile"/>, with its transform relative to its parent.</summary>
public sealed class ImportedModelAssetNode
{
	public string? BoneParentName { get; set; }
	public Matrix4x4? SkinBindToRig { get; set; }
	public string Name { get; set; } = string.Empty;
	public Matrix4x4 LocalTransform { get; set; } = Matrix4x4.Identity;
	public List<ImportedModelAssetMeshInstance> Meshes { get; set; } = new();
	public int ParentIndex { get; set; } = -1;
}

/// <summary>A mesh an <see cref="ImportedModelAssetNode"/> draws, with the material and skeleton it is imported with.</summary>
public sealed class ImportedModelAssetMeshInstance
{
	public string Name { get; set; } = string.Empty;
	public Guid MeshNodeId { get; set; }
	public Guid MaterialNodeId { get; set; }

	/// <summary>Skeleton this mesh is skinned to, or <see cref="Guid.Empty"/> for static geometry.</summary>
	public Guid SkeletonNodeId { get; set; }
}
