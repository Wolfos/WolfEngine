using System.Numerics;
using System.Text.Json;

namespace WolfEngine.Editor.UnityImport;

/// <summary>
/// The skinned characters a Unity project exported with the WolfEngine exporter's <c>CharacterExporter</c>:
/// <c>characters.json</c>, with each character's glTF under <c>characters/</c>. Everything is in Unity's space; see
/// <see cref="UnitySpace"/>.
/// </summary>
internal sealed class UnityCharacterExport
{
	/// <summary>The format this editor writes and reads. Format 3 adds <see cref="UnityCharacterPrefabExport.ReferencePose"/>.</summary>
	public const int SupportedFormatVersion = 3;

	/// <summary>The oldest format this editor reads. Format 2 has no reference poses, so humanoids retarget from their bind poses.</summary>
	public const int MinimumFormatVersion = 2;
	public const string FileName = "characters.json";

	private static readonly JsonSerializerOptions SerializerOptions = new()
	{
		PropertyNameCaseInsensitive = true
	};

	public int FormatVersion { get; set; }
	public string UnityVersion { get; set; } = string.Empty;

	/// <summary>The Unity project the export was written from, which textures are read from unless the import names another.</summary>
	public string? UnityProjectPath { get; set; }
	public List<string> Warnings { get; set; } = [];
	public List<UnityCharacterPrefabExport> Characters { get; set; } = [];

	/// <summary>Every material the characters' renderers use, in the same form as <see cref="UnitySceneExport.Materials"/>.</summary>
	public List<UnityMaterialExport> Materials { get; set; } = [];

	/// <summary>The export folder, which the characters' glTF files are read from.</summary>
	public string FolderPath { get; private set; } = string.Empty;

	public static UnityCharacterExport Load(string folderPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

		var path = Path.Combine(folderPath, FileName);
		if (File.Exists(path) == false)
		{
			throw new FileNotFoundException($"'{folderPath}' holds no character export: it has no {FileName}.", path);
		}

		var export = JsonSerializer.Deserialize<UnityCharacterExport>(File.ReadAllText(path), SerializerOptions)
			?? throw new InvalidDataException($"'{path}' is empty.");
		if (export.FormatVersion < MinimumFormatVersion || export.FormatVersion > SupportedFormatVersion)
		{
			throw new InvalidDataException(
				$"'{path}' has export format {export.FormatVersion}; this editor reads formats {MinimumFormatVersion} to {SupportedFormatVersion}.");
		}

		export.FolderPath = Path.GetFullPath(folderPath);

		return export;
	}

	/// <summary>
	/// The character whose skeleton <paramref name="character"/> shares: the first in the export with the same rig, which
	/// may be <paramref name="character"/> itself. Rigs are the same when their bones have the same names, hierarchy and
	/// rest pose (<see cref="HasSameRig"/>), as two prefabs of one model have.
	/// </summary>
	public UnityCharacterPrefabExport FindRigOwner(UnityCharacterPrefabExport character)
	{
		ArgumentNullException.ThrowIfNull(character);

		foreach (var candidate in Characters)
		{
			if (ReferenceEquals(candidate, character) || HasSameRig(candidate, character))
			{
				return candidate;
			}
		}

		return character;
	}

	/// <summary>
	/// Whether two characters' rigs are the same: the same bones, in the same order, with the same names and parents,
	/// resting within a tolerance of each other. A character without bones has no rig to share.
	/// </summary>
	public static bool HasSameRig(UnityCharacterPrefabExport first, UnityCharacterPrefabExport second)
	{
		ArgumentNullException.ThrowIfNull(first);
		ArgumentNullException.ThrowIfNull(second);

		if (first.Bones.Count == 0 || first.Bones.Count != second.Bones.Count)
		{
			return false;
		}

		for (var i = 0; i < first.Bones.Count; i++)
		{
			var a = first.Bones[i];
			var b = second.Bones[i];
			if (string.Equals(a.Name, b.Name, StringComparison.Ordinal) == false || a.Parent != b.Parent)
			{
				return false;
			}

			if (RestsAlike(a, b) == false)
			{
				return false;
			}
		}

		return true;
	}

	private static bool RestsAlike(UnityCharacterBoneExport a, UnityCharacterBoneExport b)
	{
		const float relativeTolerance = 1e-4f;
		const float rotationTolerance = 1e-6f;

		var positionA = UnitySpace.ToVector3(a.Position);
		var positionB = UnitySpace.ToVector3(b.Position);
		var positionScale = MathF.Max(1.0f, MathF.Max(positionA.Length(), positionB.Length()));
		if (Vector3.Distance(positionA, positionB) > relativeTolerance * positionScale)
		{
			return false;
		}

		var scaleA = UnitySpace.ToVector3(a.Scale);
		var scaleB = UnitySpace.ToVector3(b.Scale);
		var scaleScale = MathF.Max(1.0f, MathF.Max(scaleA.Length(), scaleB.Length()));
		if (Vector3.Distance(scaleA, scaleB) > relativeTolerance * scaleScale)
		{
			return false;
		}

		var dot = MathF.Abs(Quaternion.Dot(UnitySpace.ToQuaternion(a.Rotation), UnitySpace.ToQuaternion(b.Rotation)));

		return 1.0f - dot <= rotationTolerance;
	}
}

/// <summary>
/// One character prefab: its rig, its skinned renderers and its whole hierarchy. Its glTF holds every renderer under a
/// single skin in the rig's space (<see cref="RigSpace"/>), whose joint 0 is that space, placed at the origin, and whose
/// vertices are in that space as they were bound.
/// </summary>
internal sealed class UnityCharacterPrefabExport
{
	/// <summary>The character key: the prefab's name, asset GUID and file id, made file-safe.</summary>
	public string Key { get; set; } = string.Empty;
	public string Name { get; set; } = string.Empty;
	public string PrefabPath { get; set; } = string.Empty;

	/// <summary>The glTF file, relative to the export folder.</summary>
	public string File { get; set; } = string.Empty;

	/// <summary>The Animator the rig is placed in; null when the prefab has none and the rig is placed in its root.</summary>
	public UnityCharacterAnimatorExport? Animator { get; set; }

	/// <summary>
	/// The path from the prefab root of the transform the rig is placed in: the Animator's, or empty for the prefab root
	/// when it has none or its bones are not all under it. It is not a bone; the transforms down to it are
	/// <see cref="Nodes"/>, which the prefab keeps as entities.
	/// </summary>
	public string RigSpace { get; set; } = string.Empty;

	/// <summary>The name of the first top bone; null when the renderers use no bones.</summary>
	public string? RigRoot { get; set; }

	/// <summary>The bones, depth first from each top bone, with their rest pose in the prefab.</summary>
	public List<UnityCharacterBoneExport> Bones { get; set; } = [];

	/// <summary>Bone names by <c>HumanBodyBones</c> name, for a humanoid avatar; null otherwise.</summary>
	public Dictionary<string, string>? Humanoid { get; set; }

	/// <summary>
	/// For a humanoid avatar, the pose Unity measures humanoid animation from, normally a T-pose: the local transform of
	/// each bone in the avatar's configured pose (<c>Avatar.humanDescription.skeleton</c>), by bone name. Bones the avatar
	/// does not describe are left out and keep their rest pose. Null for other characters and in format 2 exports.
	/// </summary>
	public Dictionary<string, UnityCharacterReferenceBoneExport>? ReferencePose { get; set; }
	public List<UnitySkinnedRendererExport> Renderers { get; set; } = [];

	/// <summary>The prefab's whole hierarchy, depth first from its root.</summary>
	public List<UnityCharacterNodeExport> Nodes { get; set; } = [];
}

internal sealed class UnityCharacterAnimatorExport
{
	/// <summary>The Animator's path from the prefab root; empty for the root itself.</summary>
	public string Node { get; set; } = string.Empty;

	/// <summary>The key of its controller, as the controller export names it, or null.</summary>
	public string? Controller { get; set; }
	public string? Avatar { get; set; }
	public bool IsHuman { get; set; }
	public bool ApplyRootMotion { get; set; }
}

/// <summary>
/// A bone. Its name is its transform's name, unless another bone of the rig shares it; then it is its path from the
/// prefab root, so every bone name is unique within the rig. Its transform is local to its parent bone, or for a top
/// bone to the rig's space.
/// </summary>
internal sealed class UnityCharacterBoneExport
{
	public string Name { get; set; } = string.Empty;
	public string Path { get; set; } = string.Empty;

	/// <summary>Index of the parent bone, or -1 for a top bone.</summary>
	public int Parent { get; set; } = -1;
	public float[] Position { get; set; } = [0.0f, 0.0f, 0.0f];
	public float[] Rotation { get; set; } = [0.0f, 0.0f, 0.0f, 1.0f];
	public float[] Scale { get; set; } = [1.0f, 1.0f, 1.0f];
}

/// <summary>A bone's local transform in a humanoid avatar's reference pose.</summary>
internal sealed class UnityCharacterReferenceBoneExport
{
	public float[] Position { get; set; } = [0.0f, 0.0f, 0.0f];
	public float[] Rotation { get; set; } = [0.0f, 0.0f, 0.0f, 1.0f];
	public float[] Scale { get; set; } = [1.0f, 1.0f, 1.0f];
}

/// <summary>
/// A skinned renderer, or a rigid one a bone carries, written as skinned wholly to that bone: one glTF mesh node with one
/// primitive per submesh it draws.
/// </summary>
internal sealed class UnitySkinnedRendererExport
{
	/// <summary>The renderer's path from the prefab root.</summary>
	public string Node { get; set; } = string.Empty;

	/// <summary>The name of its mesh node in the glTF, unique within the file.</summary>
	public string GltfNode { get; set; } = string.Empty;

	/// <summary>The key of its Unity mesh.</summary>
	public string Mesh { get; set; } = string.Empty;

	/// <summary>Material keys by submesh; null where Unity has none.</summary>
	public List<string?> Materials { get; set; } = [];

	/// <summary>The submeshes written, in primitive order. Submeshes without triangles are left out.</summary>
	public List<int> Submeshes { get; set; } = [];
	public string? RootBone { get; set; }

	/// <summary>Its bones by name, in its own bone order; null for a missing bone.</summary>
	public List<string?> Bones { get; set; } = [];
	public bool Enabled { get; set; } = true;

	/// <summary>Whether its GameObject and every ancestor up to the prefab root are active.</summary>
	public bool Active { get; set; } = true;
	public bool CastShadows { get; set; } = true;
	public int BlendShapeCount { get; set; }
	public int VertexCount { get; set; }
}

/// <summary>A node of the prefab's hierarchy, with its local transform and the full type names of its components.</summary>
internal sealed class UnityCharacterNodeExport
{
	public string Name { get; set; } = string.Empty;
	public string Path { get; set; } = string.Empty;

	/// <summary>Index of the parent node, or -1 for the root.</summary>
	public int Parent { get; set; } = -1;
	public bool Active { get; set; } = true;
	public float[] Position { get; set; } = [0.0f, 0.0f, 0.0f];
	public float[] Rotation { get; set; } = [0.0f, 0.0f, 0.0f, 1.0f];
	public float[] Scale { get; set; } = [1.0f, 1.0f, 1.0f];
	public List<string> Components { get; set; } = [];
}
