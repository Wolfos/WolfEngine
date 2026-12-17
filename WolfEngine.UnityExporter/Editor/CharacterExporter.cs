using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace WolfEngine.UnityExporter
{
	/// <summary>What <see cref="CharacterExporter.Export"/> wrote.</summary>
	public sealed class CharacterExportResult
	{
		public CharacterExportResult(IReadOnlyDictionary<GameObject, string> keys, List<string> warnings)
		{
			Keys = keys;
			Warnings = warnings;
		}

		/// <summary>The character key of each prefab exported. Prefabs that could not be exported are left out.</summary>
		public IReadOnlyDictionary<GameObject, string> Keys { get; }

		public List<string> Warnings { get; }
	}

	/// <summary>
	/// The rig of a character prefab as the export names it: the transform the rig is placed in, its top bones, and every
	/// bone below them in depth-first order, each with a name unique within the rig.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The rig is placed in the transform of the prefab's <see cref="Animator"/>, or the prefab root without one, since
	/// Unity's clips animate bones relative to the Animator. That transform is not a bone: the transforms from the prefab
	/// root down to it are the prefab's own hierarchy, which gameplay moves, such as a child turned to face the way the
	/// character walks.
	/// </para>
	/// <para>
	/// Its top bone is the child of that transform holding every bone the skinned renderers use, or, when the bones are
	/// spread over several of its children, each child holding one. Every transform below a top bone is a bone, so
	/// unweighted ones still carry sockets and attachments, except a transform holding a skinned renderer no renderer
	/// uses as a bone. A bone keeps its own name unless another bone of the rig has the same one; then both are named by
	/// their path from the prefab root.
	/// </para>
	/// </remarks>
	public sealed class CharacterRig
	{
		private readonly Dictionary<Transform, int> _indices;

		private CharacterRig(
			Transform root,
			Animator animator,
			Transform space,
			IReadOnlyList<Transform> bones,
			IReadOnlyList<int> parents,
			IReadOnlyList<string> names,
			IReadOnlyList<SkinnedMeshRenderer> renderers,
			IReadOnlyList<MeshRenderer> rigidRenderers)
		{
			Root = root;
			Animator = animator;
			Space = space;
			Bones = bones;
			BoneParents = parents;
			BoneNames = names;
			Renderers = renderers;
			RigidRenderers = rigidRenderers;
			_indices = new Dictionary<Transform, int>();
			for (var i = 0; i < bones.Count; i++)
			{
				_indices.Add(bones[i], i);
			}
		}

		/// <summary>The prefab root.</summary>
		public Transform Root { get; }

		/// <summary>The prefab's Animator, or null without one.</summary>
		public Animator Animator { get; }

		/// <summary>
		/// The transform the rig is placed in, which is not a bone: the Animator's, or the prefab root without one or when
		/// the bones are not all under it.
		/// </summary>
		public Transform Space { get; }

		/// <summary>Every bone, depth first from each top bone, so a parent always comes before its children.</summary>
		public IReadOnlyList<Transform> Bones { get; }

		/// <summary>Each bone's parent in <see cref="Bones"/>, or -1 for a top bone, whose parent is <see cref="Space"/>.</summary>
		public IReadOnlyList<int> BoneParents { get; }

		/// <summary>Each bone's name in the export, unique within the rig.</summary>
		public IReadOnlyList<string> BoneNames { get; }

		/// <summary>The prefab's skinned renderers that have a mesh, active or not.</summary>
		public IReadOnlyList<SkinnedMeshRenderer> Renderers { get; }

		/// <summary>The unskinned renderers with a mesh that a bone carries, active or not, such as a head's eyes.</summary>
		public IReadOnlyList<MeshRenderer> RigidRenderers { get; }

		/// <summary>The first top bone, or null for a prefab whose renderers use no bones.</summary>
		public Transform RigRoot => Bones.Count > 0 ? Bones[0] : null;

		/// <summary>Describes the rig of <paramref name="character"/>, a character prefab or an instance of one.</summary>
		public static CharacterRig Describe(GameObject character, List<string> warnings)
		{
			if (character == null)
			{
				throw new ArgumentNullException(nameof(character));
			}

			var root = character.transform;
			var renderers = character.GetComponentsInChildren<SkinnedMeshRenderer>(true)
				.Where(renderer => renderer.sharedMesh != null)
				.ToList();
			var animator = character.GetComponentInChildren<Animator>(true);
			var space = animator != null ? animator.transform : root;

			var referenced = new HashSet<Transform>();
			foreach (var renderer in renderers)
			{
				foreach (var bone in renderer.bones)
				{
					if (bone != null && bone.IsChildOf(root))
					{
						referenced.Add(bone);
					}
				}

				if (renderer.rootBone != null && renderer.rootBone.IsChildOf(root))
				{
					referenced.Add(renderer.rootBone);
				}
			}

			if (referenced.Count == 0)
			{
				return new CharacterRig(root, animator, space, new Transform[0], new int[0], new string[0], renderers, new MeshRenderer[0]);
			}

			var common = FindCommonAncestor(referenced);
			if (common != space && common.IsChildOf(space) == false)
			{
				warnings.Add($"'{character.name}': its bones are not all under its Animator '{space.name}'; the rig is placed in the prefab root instead.");
				space = root;
			}

			// A renderer that uses the rig's space itself as a bone moves with it, so the space stays out of the bones.
			var tops = new List<Transform>();
			if (common == space)
			{
				foreach (Transform child in space)
				{
					if (referenced.Any(bone => bone.IsChildOf(child)))
					{
						tops.Add(child);
					}
				}
			}
			else
			{
				var top = common;
				while (top.parent != space)
				{
					top = top.parent;
				}

				tops.Add(top);
			}

			var bones = new List<Transform>();
			var parents = new List<int>();
			foreach (var top in tops)
			{
				CollectBones(top, -1, referenced, bones, parents);
			}

			var names = NameBones(character.name, root, bones, warnings);

			var rigidRenderers = bones
				.Select(bone => bone.GetComponent<MeshRenderer>())
				.Where(renderer => renderer != null && GetMesh(renderer) != null)
				.ToList();

			return new CharacterRig(root, animator, space, bones, parents, names, renderers, rigidRenderers);
		}

		/// <summary>Finds <paramref name="bone"/> in <see cref="Bones"/>.</summary>
		public bool TryGetIndex(Transform bone, out int index)
		{
			if (bone == null)
			{
				index = -1;
				return false;
			}

			return _indices.TryGetValue(bone, out index);
		}

		/// <summary>The path of <paramref name="transform"/> from the prefab root, such as <c>Graphic/Body</c>; empty for the root.</summary>
		public string GetPath(Transform transform)
		{
			return GetPath(Root, transform);
		}

		/// <summary>The path of <paramref name="transform"/> from <paramref name="root"/>; empty for the root itself.</summary>
		public static string GetPath(Transform root, Transform transform)
		{
			var names = new List<string>();
			for (var current = transform; current != null && current != root; current = current.parent)
			{
				names.Add(current.name);
			}

			names.Reverse();

			return string.Join("/", names);
		}

		/// <summary>The mesh <paramref name="renderer"/> draws, or null without one.</summary>
		public static Mesh GetMesh(Renderer renderer)
		{
			if (renderer is SkinnedMeshRenderer skinned)
			{
				return skinned.sharedMesh;
			}

			var filter = renderer.GetComponent<MeshFilter>();

			return filter != null ? filter.sharedMesh : null;
		}

		private static Transform FindCommonAncestor(IEnumerable<Transform> transforms)
		{
			Transform common = null;
			foreach (var transform in transforms)
			{
				if (common == null)
				{
					common = transform;
					continue;
				}

				while (transform.IsChildOf(common) == false)
				{
					common = common.parent;
				}
			}

			return common;
		}

		private static void CollectBones(Transform transform, int parent, HashSet<Transform> referenced, List<Transform> bones, List<int> parents)
		{
			var isRenderer = transform.GetComponent<SkinnedMeshRenderer>() != null;
			if (parent >= 0 && isRenderer && referenced.Contains(transform) == false)
			{
				return;
			}

			var index = bones.Count;
			bones.Add(transform);
			parents.Add(parent);
			foreach (Transform child in transform)
			{
				CollectBones(child, index, referenced, bones, parents);
			}
		}

		private static string[] NameBones(string characterName, Transform root, List<Transform> bones, List<string> warnings)
		{
			var names = new string[bones.Count];
			var counts = new Dictionary<string, int>();
			foreach (var bone in bones)
			{
				counts.TryGetValue(bone.name, out var count);
				counts[bone.name] = count + 1;
			}

			foreach (var entry in counts.Where(entry => entry.Value > 1).OrderBy(entry => entry.Key, StringComparer.Ordinal))
			{
				warnings.Add($"'{characterName}': {entry.Value} bones are named '{entry.Key}'; they are named by their path from the prefab root instead.");
			}

			var used = new HashSet<string>();
			for (var i = 0; i < bones.Count; i++)
			{
				var name = counts[bones[i].name] > 1 ? GetPath(root, bones[i]) : bones[i].name;
				var candidate = name;
				var suffix = 2;
				while (used.Add(candidate) == false)
				{
					candidate = $"{name}#{suffix}";
					suffix++;
				}

				names[i] = candidate;
			}

			return names;
		}
	}

	/// <summary>
	/// Exports skinned character prefabs: <c>characters.json</c>, describing each one's rig, renderers, materials and
	/// hierarchy, and one glTF file per character under <c>characters/</c> holding all of its skinned renderers and the
	/// rigid ones its bones carry.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A character's glTF has a single skin, in the rig's space (<see cref="CharacterRig.Space"/>). Node 0 is that space,
	/// placed at the origin, and is joint 0 with an identity inverse bind matrix; below it come the bones with their
	/// local transforms from the prefab, as Unity has them. Each skinned renderer is a mesh node under node 0 named after
	/// its GameObject, with one primitive per submesh. The transforms from the prefab root down to the rig's space are
	/// written in <c>characters.json</c>'s <c>nodes</c>, for the importer to make the prefab's own hierarchy of.
	/// </para>
	/// <para>
	/// Unity skins a vertex with each bone's transform times its bind pose (<see cref="Mesh.bindposes"/>), which
	/// measures the vertex from where the renderer was at bind time; the renderer's own transform has no effect. One
	/// skin shared by every renderer needs one inverse bind matrix per bone, so each renderer's vertices are moved into
	/// the rig's space first, by where the renderer was when it was bound, and the inverse bind matrices are measured
	/// from there. That placement is the one under which the most of its weighted bones get the binds earlier renderers
	/// recorded, and then the most of the others are bound where they rest: usually the renderer's own, but not for a
	/// model whose meshes are in other units than its rig, such as a rig scaled from centimetres to metres over unscaled
	/// centimetre meshes, nor for a renderer moved since it was bound. Bones no renderer weights get the inverse of their
	/// place in the prefab.
	/// </para>
	/// <para>
	/// A rigid renderer a bone carries (<see cref="CharacterRig.RigidRenderers"/>), such as an eye, is written as a skinned
	/// one whose vertices are all bound to that bone, so it needs no entity following the bone.
	/// </para>
	/// </remarks>
	public static class CharacterExporter
	{
		/// <summary>Format 3 adds each humanoid character's <c>referencePose</c>.</summary>
		public const int FormatVersion = 3;
		public const string FileName = "characters.json";
		public const string FolderName = "characters";

		private const float BindPoseTolerance = 1e-3f;

		/// <summary>The first bone's joint: joint 0 is the rig's space.</summary>
		private const int FirstBoneJoint = 1;

		/// <summary>Exports <paramref name="characterPrefabs"/> into <paramref name="outputFolder"/>.</summary>
		/// <param name="extraMaterials">
		/// Materials to write besides the ones the prefabs' renderers have, such as those a game swaps in at runtime.
		/// </param>
		public static CharacterExportResult Export(
			IReadOnlyList<GameObject> characterPrefabs,
			string outputFolder,
			IEnumerable<Material> extraMaterials = null)
		{
			if (characterPrefabs == null)
			{
				throw new ArgumentNullException(nameof(characterPrefabs));
			}

			if (string.IsNullOrEmpty(outputFolder))
			{
				throw new ArgumentException("An output folder is required.", nameof(outputFolder));
			}

			Directory.CreateDirectory(Path.Combine(outputFolder, FolderName));
			var warnings = new List<string>();
			var keys = new Dictionary<GameObject, string>();
			var materials = new PrefabAssetExporter();
			var characters = new List<ExportedCharacter>();
			foreach (var prefab in characterPrefabs)
			{
				if (prefab == null)
				{
					warnings.Add("A character prefab in the list is missing.");
					continue;
				}

				if (keys.ContainsKey(prefab))
				{
					continue;
				}

				var character = ExportCharacter(prefab, outputFolder, materials, warnings);
				if (character == null)
				{
					continue;
				}

				keys.Add(prefab, character.Key);
				characters.Add(character);
			}

			if (extraMaterials != null)
			{
				foreach (var material in extraMaterials)
				{
					materials.RegisterMaterial(material);
				}
			}

			warnings.AddRange(materials.Warnings);

			var json = new ExportJsonWriter();
			json.BeginObject();
			json.Write("formatVersion", FormatVersion);
			json.Write("unityVersion", Application.unityVersion);
			json.Write("unityProjectPath", Path.GetDirectoryName(Application.dataPath));
			json.WriteStrings("warnings", warnings);
			json.BeginArray("characters");
			foreach (var character in characters)
			{
				WriteCharacter(json, character);
			}

			json.EndArray();
			materials.WriteMaterials(json);
			json.EndObject();
			json.Save(Path.Combine(outputFolder, FileName));

			Debug.Log($"WolfEngine export: {characters.Count} characters, {materials.MaterialCount} materials, {warnings.Count} warnings, to '{outputFolder}'.");

			return new CharacterExportResult(keys, warnings);
		}

		private static ExportedCharacter ExportCharacter(GameObject prefab, string outputFolder, PrefabAssetExporter materials, List<string> warnings)
		{
			var rig = CharacterRig.Describe(prefab, warnings);
			if (rig.Renderers.Count == 0)
			{
				warnings.Add($"'{prefab.name}' has no skinned mesh renderer with a mesh; it was not exported.");
				return null;
			}

			var key = ExportKeys.ForAsset(prefab, prefab.name);
			var character = new ExportedCharacter
			{
				Key = key,
				Prefab = prefab,
				Rig = rig,
				File = $"{FolderName}/{key}.gltf"
			};

			var skin = BuildSkin(rig, prefab.name, warnings);
			GltfSkinnedMeshWriter.Write(skin, Path.Combine(outputFolder, character.File), prefab.name, warnings);

			var renderers = rig.Renderers.Concat<Renderer>(rig.RigidRenderers).ToList();
			for (var i = 0; i < renderers.Count; i++)
			{
				var renderer = renderers[i];
				var written = skin.Renderers[i];
				if (written.WrittenSubmeshes.Count == 0)
				{
					continue;
				}

				var materialKeys = renderer.sharedMaterials.Select(materials.RegisterMaterial).ToArray();
				if (materialKeys.Length > CharacterRig.GetMesh(renderer).subMeshCount)
				{
					warnings.Add($"'{prefab.name}': '{renderer.name}' has more materials than submeshes; Unity draws the last submesh again with each extra one, which the export leaves out.");
				}

				character.Renderers.Add(new ExportedRenderer
				{
					Renderer = renderer,
					GltfNode = written.Name,
					Materials = materialKeys,
					Submeshes = written.WrittenSubmeshes.ToArray()
				});
			}

			character.Humanoid = MapHumanoid(prefab, rig, warnings);
			if (character.Humanoid != null)
			{
				character.ReferencePose = DescribeReferencePose(prefab, rig, character.Humanoid, warnings);
			}

			return character;
		}

		/// <summary>The glTF nodes, joints, inverse bind matrices and renderers of a character; see the class remarks.</summary>
		private static GltfSkin BuildSkin(CharacterRig rig, string context, List<string> warnings)
		{
			var skin = new GltfSkin();
			var used = new HashSet<string>(rig.BoneNames);

			// Node 0 is the rig's space and joint 0, with an identity bind, so the skin is measured from it.
			skin.Nodes.Add(new GltfSkinNode
			{
				Name = Reserve(used, rig.Space.name),
				Parent = -1
			});
			skin.Joints.Add(0);

			for (var i = 0; i < rig.Bones.Count; i++)
			{
				var bone = rig.Bones[i];
				var parent = rig.BoneParents[i];
				skin.Nodes.Add(new GltfSkinNode
				{
					Name = rig.BoneNames[i],
					Parent = parent >= 0 ? FirstBoneJoint + parent : 0,
					Position = bone.localPosition,
					Rotation = bone.localRotation,
					Scale = bone.localScale
				});
				skin.Joints.Add(FirstBoneJoint + i);
			}

			// Where each joint rests in the rig's space.
			var rigFromWorld = rig.Space.worldToLocalMatrix;
			var rest = new Matrix4x4[skin.Joints.Count];
			rest[0] = Matrix4x4.identity;
			for (var i = 0; i < rig.Bones.Count; i++)
			{
				rest[FirstBoneJoint + i] = rigFromWorld * rig.Bones[i].localToWorldMatrix;
			}

			var bound = new Dictionary<int, Matrix4x4>();
			foreach (var renderer in rig.Renderers)
			{
				skin.Renderers.Add(DescribeRenderer(rig, renderer, used, rest, rigFromWorld, bound, context, warnings));
			}

			for (var joint = 0; joint < skin.Joints.Count; joint++)
			{
				if (bound.TryGetValue(joint, out var inverseBind))
				{
					skin.InverseBindMatrices.Add(inverseBind);
					continue;
				}

				skin.InverseBindMatrices.Add(rest[joint].inverse);
			}

			foreach (var renderer in rig.RigidRenderers)
			{
				skin.Renderers.Add(DescribeRigidRenderer(rig, renderer, used, rest, skin.InverseBindMatrices, rigFromWorld));
			}

			return skin;
		}

		/// <summary>
		/// Binds every vertex of a rigid renderer to the bone carrying it. Its vertices are placed as they would be when that
		/// bone was bound, which may not be where the bone rests.
		/// </summary>
		private static GltfSkinnedRenderer DescribeRigidRenderer(
			CharacterRig rig,
			MeshRenderer renderer,
			HashSet<string> used,
			Matrix4x4[] rest,
			IReadOnlyList<Matrix4x4> inverseBinds,
			Matrix4x4 rigFromWorld)
		{
			var joint = GetJoint(rig, renderer.transform);
			var placement = rigFromWorld * renderer.transform.localToWorldMatrix;

			return new GltfSkinnedRenderer
			{
				Name = Reserve(used, renderer.name),
				Mesh = CharacterRig.GetMesh(renderer),
				FallbackJoint = joint,
				IsRigid = true,
				MeshToRig = inverseBinds[joint].inverse * rest[joint].inverse * placement,
				FlipWinding = placement.determinant < 0.0f
			};
		}

		/// <summary>
		/// Maps a renderer's bones to joints and finds where it was bound in the rig's space, recording the inverse bind
		/// matrix of each bone it weights that no earlier renderer has.
		/// </summary>
		/// <param name="rest">Where each joint rests in the rig's space.</param>
		private static GltfSkinnedRenderer DescribeRenderer(
			CharacterRig rig,
			SkinnedMeshRenderer renderer,
			HashSet<string> used,
			Matrix4x4[] rest,
			Matrix4x4 rigFromWorld,
			Dictionary<int, Matrix4x4> bound,
			string context,
			List<string> warnings)
		{
			var mesh = renderer.sharedMesh;
			var bones = renderer.bones;
			var jointOfBone = new int[bones.Length];
			for (var i = 0; i < bones.Length; i++)
			{
				jointOfBone[i] = GetJoint(rig, bones[i]);
			}

			var described = new GltfSkinnedRenderer
			{
				Name = Reserve(used, renderer.name),
				Mesh = mesh,
				JointOfBone = jointOfBone,
				FallbackJoint = 0,
				MeshToRig = rigFromWorld * renderer.transform.localToWorldMatrix
			};

			var bindPoses = mesh.bindposes;
			if (bones.Length == 0)
			{
				return described;
			}

			if (bindPoses.Length != bones.Length)
			{
				warnings.Add($"'{context}': '{renderer.name}' has {bones.Length} bones but its mesh has {bindPoses.Length} bind poses; the bones without one keep their place in the prefab as their bind.");
			}

			var weighted = GltfSkinnedMeshWriter.FindWeightedBones(mesh, bones.Length);
			var count = Math.Min(bones.Length, bindPoses.Length);

			// The inverse bind each weighted bone should get: the one an earlier renderer recorded, which this renderer
			// shares, or else the inverse of where the bone rests.
			var expected = new Matrix4x4?[count];
			var recorded = new bool[count];
			for (var i = 0; i < count; i++)
			{
				var joint = jointOfBone[i];
				if (weighted[i] == false || joint < 0)
				{
					continue;
				}

				if (bound.TryGetValue(joint, out var known))
				{
					expected[i] = known;
					recorded[i] = true;
					continue;
				}

				expected[i] = rest[joint].inverse;
			}

			described.MeshToRig = FindBindPlacement(described.MeshToRig, bindPoses, jointOfBone, expected, recorded);

			var meshFromRig = described.MeshToRig.inverse;
			var disagreements = 0;
			for (var i = 0; i < count; i++)
			{
				if (recorded[i] && Agrees(expected[i].Value, bindPoses[i] * meshFromRig) == false)
				{
					disagreements++;
				}
			}

			if (disagreements > 0)
			{
				warnings.Add($"'{context}': '{renderer.name}' was bound to a different pose of {disagreements} bones than an earlier renderer; it deforms from the earlier renderer's bind.");
			}

			for (var i = 0; i < count; i++)
			{
				if (expected[i].HasValue && bound.ContainsKey(jointOfBone[i]) == false)
				{
					bound.Add(jointOfBone[i], bindPoses[i] * meshFromRig);
				}
			}

			return described;
		}

		/// <summary>
		/// Where a renderer's mesh was when it was bound, in the rig's space: of the renderer's own placement and the one
		/// each weighted bone's bind pose implies, the placement that gives the most bones the inverse bind they are
		/// expected to have. Agreeing with the binds earlier renderers recorded comes first, since every renderer shares
		/// one inverse bind per joint and one that differs deforms from the wrong bind; agreeing with where the remaining
		/// bones rest only decides between placements that agree with those alike, since a prefab may rest some bones away
		/// from their bind, as one with posed hands does. Ties keep the renderer's own placement, then the bone nearest the
		/// top of the rig.
		/// </summary>
		/// <param name="expected">The inverse bind each weighted bone should get, by the renderer's bone index; null for the rest.</param>
		/// <param name="recorded">Whether an earlier renderer recorded the bone's expected inverse bind.</param>
		private static Matrix4x4 FindBindPlacement(
			Matrix4x4 placement,
			Matrix4x4[] bindPoses,
			int[] jointOfBone,
			Matrix4x4?[] expected,
			bool[] recorded)
		{
			var best = placement;
			var bestScore = ScorePlacement(placement, bindPoses, expected, recorded);
			var tried = new List<Matrix4x4>
			{
				placement
			};

			var order = Enumerable.Range(0, expected.Length)
				.Where(index => expected[index].HasValue)
				.OrderBy(index => jointOfBone[index]);
			foreach (var index in order)
			{
				var candidate = expected[index].Value.inverse * bindPoses[index];
				if (tried.Any(previous => Agrees(previous, candidate)))
				{
					continue;
				}

				tried.Add(candidate);
				var score = ScorePlacement(candidate, bindPoses, expected, recorded);
				if (score > bestScore)
				{
					best = candidate;
					bestScore = score;
				}
			}

			return best;
		}

		/// <summary>
		/// How well placing the mesh by <paramref name="meshToRig"/> gives the weighted bones the inverse bind they are
		/// expected to have: bones whose bind an earlier renderer recorded outrank all the others.
		/// </summary>
		private static int ScorePlacement(Matrix4x4 meshToRig, Matrix4x4[] bindPoses, Matrix4x4?[] expected, bool[] recorded)
		{
			var meshFromRig = meshToRig.inverse;
			var recordedAgreements = 0;
			var restAgreements = 0;
			for (var i = 0; i < expected.Length; i++)
			{
				if (expected[i].HasValue == false || Agrees(expected[i].Value, bindPoses[i] * meshFromRig) == false)
				{
					continue;
				}

				if (recorded[i])
				{
					recordedAgreements++;
				}
				else
				{
					restAgreements++;
				}
			}

			return (recordedAgreements * (expected.Length + 1)) + restAgreements;
		}

		/// <summary>The joint a renderer's bone is: joint 0 for the rig's space, or -1 for a transform outside the rig.</summary>
		private static int GetJoint(CharacterRig rig, Transform bone)
		{
			if (bone == null)
			{
				return -1;
			}

			if (bone == rig.Space)
			{
				return 0;
			}

			return rig.TryGetIndex(bone, out var index) ? FirstBoneJoint + index : -1;
		}

		private static bool Agrees(Matrix4x4 a, Matrix4x4 b)
		{
			var scale = 1.0f;
			var difference = 0.0f;
			for (var i = 0; i < 16; i++)
			{
				scale = Mathf.Max(scale, Mathf.Abs(a[i]));
				difference = Mathf.Max(difference, Mathf.Abs(a[i] - b[i]));
			}

			return difference <= BindPoseTolerance * scale;
		}

		/// <summary>Each humanoid bone the avatar maps, by <see cref="HumanBodyBones"/> name, to its bone name in the rig.</summary>
		private static Dictionary<string, string> MapHumanoid(GameObject prefab, CharacterRig rig, List<string> warnings)
		{
			var animator = rig.Animator;
			if (animator == null || animator.avatar == null || animator.avatar.isHuman == false)
			{
				return null;
			}

			var bonesByName = new Dictionary<string, List<int>>();
			for (var i = 0; i < rig.Bones.Count; i++)
			{
				if (bonesByName.TryGetValue(rig.Bones[i].name, out var list) == false)
				{
					list = new List<int>();
					bonesByName.Add(rig.Bones[i].name, list);
				}

				list.Add(i);
			}

			var boneByHumanName = new Dictionary<string, string>();
			foreach (var human in animator.avatar.humanDescription.human)
			{
				boneByHumanName[human.humanName] = human.boneName;
			}

			var map = new Dictionary<string, string>();
			var humanNames = HumanTrait.BoneName;
			for (var i = 0; i < HumanTrait.BoneCount && i < (int)HumanBodyBones.LastBone; i++)
			{
				if (boneByHumanName.TryGetValue(humanNames[i], out var boneName) == false)
				{
					continue;
				}

				if (bonesByName.TryGetValue(boneName, out var candidates) == false)
				{
					warnings.Add($"'{prefab.name}': its avatar maps {(HumanBodyBones)i} to '{boneName}', which is not a bone of its rig.");
					continue;
				}

				if (candidates.Count > 1)
				{
					warnings.Add($"'{prefab.name}': its avatar maps {(HumanBodyBones)i} to '{boneName}', which {candidates.Count} bones are named; the first is used.");
				}

				map[((HumanBodyBones)i).ToString()] = rig.BoneNames[candidates[0]];
			}

			return map;
		}

		/// <summary>
		/// The pose Unity measures the avatar's humanoid animation from: the local transform of each rig bone in the pose
		/// the avatar was configured in (<see cref="HumanDescription.skeleton"/>), normally a T-pose, which Unity enforces
		/// when it maps an avatar automatically. It is often not the prefab's pose: a model bound in an A-pose, or a prefab
		/// saved mid-animation, rests elsewhere. The avatar Unity built is read rather than the model's import settings,
		/// which hold no description for an automatically mapped avatar. Bones the avatar's skeleton does not name are
		/// left out, and keep their place in the prefab.
		/// </summary>
		private static List<KeyValuePair<string, SkeletonBone>> DescribeReferencePose(
			GameObject prefab,
			CharacterRig rig,
			Dictionary<string, string> humanoid,
			List<string> warnings)
		{
			var skeleton = rig.Animator.avatar.humanDescription.skeleton;
			if (skeleton == null || skeleton.Length == 0)
			{
				warnings.Add($"'{prefab.name}': its avatar describes no pose, so WolfEngine retargets its animation from the prefab's pose.");
				return null;
			}

			var bonesByName = new Dictionary<string, SkeletonBone>();
			foreach (var bone in skeleton)
			{
				if (string.IsNullOrEmpty(bone.name) || bonesByName.ContainsKey(bone.name))
				{
					continue;
				}

				bonesByName.Add(bone.name, bone);
			}

			var exportNames = new Dictionary<string, string>();
			var pose = new List<KeyValuePair<string, SkeletonBone>>();
			for (var i = 0; i < rig.Bones.Count; i++)
			{
				exportNames[rig.BoneNames[i]] = rig.Bones[i].name;
				if (bonesByName.TryGetValue(rig.Bones[i].name, out var bone))
				{
					pose.Add(new KeyValuePair<string, SkeletonBone>(rig.BoneNames[i], bone));
				}
			}

			var unposed = humanoid.Values
				.Where(boneName => exportNames.TryGetValue(boneName, out var transformName) == false || bonesByName.ContainsKey(transformName) == false)
				.OrderBy(boneName => boneName, StringComparer.Ordinal)
				.ToList();
			if (unposed.Count > 0)
			{
				warnings.Add($"'{prefab.name}': its avatar's pose leaves out {unposed.Count} humanoid bones, which keep their place in the prefab: {string.Join(", ", unposed)}.");
			}

			return pose;
		}

		private static void WriteCharacter(ExportJsonWriter json, ExportedCharacter character)
		{
			var rig = character.Rig;
			json.BeginObject();
			json.Write("key", character.Key);
			json.Write("name", character.Prefab.name);
			json.Write("prefabPath", AssetDatabase.GetAssetPath(character.Prefab));
			json.Write("file", character.File);
			WriteAnimator(json, rig);
			json.Write("rigSpace", rig.GetPath(rig.Space));
			json.Write("rigRoot", rig.RigRoot != null ? rig.BoneNames[0] : null);

			json.BeginArray("bones");
			for (var i = 0; i < rig.Bones.Count; i++)
			{
				var bone = rig.Bones[i];
				json.BeginObject();
				json.Write("name", rig.BoneNames[i]);
				json.Write("path", rig.GetPath(bone));
				json.Write("parent", rig.BoneParents[i]);
				json.Write("position", bone.localPosition);
				json.Write("rotation", bone.localRotation);
				json.Write("scale", bone.localScale);
				json.EndObject();
			}

			json.EndArray();

			if (character.Humanoid != null)
			{
				json.BeginObject("humanoid");
				foreach (var entry in character.Humanoid)
				{
					json.Write(entry.Key, entry.Value);
				}

				json.EndObject();
			}
			else
			{
				json.Write("humanoid", (string)null);
			}

			if (character.ReferencePose != null)
			{
				json.BeginObject("referencePose");
				foreach (var entry in character.ReferencePose)
				{
					json.BeginObject(entry.Key);
					json.Write("position", entry.Value.position);
					json.Write("rotation", entry.Value.rotation);
					json.Write("scale", entry.Value.scale);
					json.EndObject();
				}

				json.EndObject();
			}
			else
			{
				json.Write("referencePose", (string)null);
			}

			json.BeginArray("renderers");
			foreach (var exported in character.Renderers)
			{
				WriteRenderer(json, rig, exported);
			}

			json.EndArray();

			WriteNodes(json, rig);
			json.EndObject();
		}

		private static void WriteAnimator(ExportJsonWriter json, CharacterRig rig)
		{
			var animator = rig.Animator;
			if (animator == null)
			{
				json.Write("animator", (string)null);
				return;
			}

			var controller = animator.runtimeAnimatorController;
			var avatar = animator.avatar;
			json.BeginObject("animator");
			json.Write("node", rig.GetPath(animator.transform));
			json.Write("controller", controller != null ? ExportKeys.ForAsset(controller, controller.name) : null);
			json.Write("avatar", avatar != null ? avatar.name : null);
			json.Write("isHuman", avatar != null && avatar.isHuman);
			json.Write("applyRootMotion", animator.applyRootMotion);
			json.EndObject();
		}

		private static void WriteRenderer(ExportJsonWriter json, CharacterRig rig, ExportedRenderer exported)
		{
			var renderer = exported.Renderer;
			var mesh = CharacterRig.GetMesh(renderer);
			var skinned = renderer as SkinnedMeshRenderer;
			var rootBone = skinned != null ? skinned.rootBone : renderer.transform;
			var bones = skinned != null ? skinned.bones : new[] { renderer.transform };
			json.BeginObject();
			json.Write("node", rig.GetPath(renderer.transform));
			json.Write("gltfNode", exported.GltfNode);
			json.Write("mesh", ExportKeys.ForAsset(mesh, mesh.name));
			json.WriteStrings("materials", exported.Materials);
			json.WriteInts("submeshes", exported.Submeshes);
			json.Write("rootBone", GetBoneName(rig, rootBone));
			json.WriteStrings("bones", bones.Select(bone => GetBoneName(rig, bone)).ToArray());
			json.Write("enabled", renderer.enabled);
			json.Write("active", IsActive(rig.Root, renderer.transform));
			json.Write("castShadows", renderer.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off);
			json.Write("blendShapeCount", mesh.blendShapeCount);
			json.Write("vertexCount", mesh.vertexCount);
			json.EndObject();
		}

		private static void WriteNodes(ExportJsonWriter json, CharacterRig rig)
		{
			var transforms = new List<Transform>();
			Collect(rig.Root, transforms);
			var indices = new Dictionary<Transform, int>();
			for (var i = 0; i < transforms.Count; i++)
			{
				indices.Add(transforms[i], i);
			}

			json.BeginArray("nodes");
			foreach (var transform in transforms)
			{
				var components = transform.GetComponents<Component>()
					.Where(component => (component is Transform) == false)
					.Select(component => component != null ? component.GetType().FullName : "MissingScript")
					.ToArray();

				json.BeginObject();
				json.Write("name", transform.name);
				json.Write("path", rig.GetPath(transform));
				json.Write("parent", transform != rig.Root && indices.TryGetValue(transform.parent, out var parent) ? parent : -1);
				json.Write("active", transform.gameObject.activeSelf);
				json.Write("position", transform.localPosition);
				json.Write("rotation", transform.localRotation);
				json.Write("scale", transform.localScale);
				json.WriteStrings("components", components);
				json.EndObject();
			}

			json.EndArray();
		}

		private static void Collect(Transform transform, List<Transform> transforms)
		{
			transforms.Add(transform);
			foreach (Transform child in transform)
			{
				Collect(child, transforms);
			}
		}

		private static string GetBoneName(CharacterRig rig, Transform bone)
		{
			if (bone == null)
			{
				return null;
			}

			return rig.TryGetIndex(bone, out var index) ? rig.BoneNames[index] : bone.name;
		}

		/// <summary>Whether the transform and every ancestor up to the prefab root are active.</summary>
		private static bool IsActive(Transform root, Transform transform)
		{
			for (var current = transform; current != null; current = current.parent)
			{
				if (current.gameObject.activeSelf == false)
				{
					return false;
				}

				if (current == root)
				{
					break;
				}
			}

			return true;
		}

		/// <summary>Returns <paramref name="name"/>, numbered when the file already uses it, and marks it used.</summary>
		private static string Reserve(HashSet<string> used, string name)
		{
			var candidate = name;
			var index = 2;
			while (used.Add(candidate) == false)
			{
				candidate = $"{name} ({index})";
				index++;
			}

			return candidate;
		}

		private sealed class ExportedCharacter
		{
			public string Key;

			public GameObject Prefab;

			public CharacterRig Rig;

			public string File;

			public Dictionary<string, string> Humanoid;

			/// <summary>Each posed bone's local transform in the avatar's reference pose, by bone name, in rig order; null without one.</summary>
			public List<KeyValuePair<string, SkeletonBone>> ReferencePose;

			public readonly List<ExportedRenderer> Renderers = new List<ExportedRenderer>();
		}

		private sealed class ExportedRenderer
		{
			public Renderer Renderer;

			public string GltfNode;

			public string[] Materials;

			public int[] Submeshes;
		}
	}
}
