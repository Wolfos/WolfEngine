using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using NSubstitute;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UnityImport;
using WolfEngine.Importing;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// Imports a synthetic Unity character export through the real model import (Assimp), so the skeleton, the skin and
/// the prefab are checked against what Unity itself would draw. The fixture's glTF is written the way the exporter's
/// CharacterExporter writes one; see <see cref="CharacterFixture"/>.
/// </summary>
[TestFixture]
public sealed class UnityCharacterImportTests
{
	private const string TargetFolder = "Assets/Imported";

	private string _parent = "";
	private string _exportFolder = "";
	private AssetMetadataStore _metadataStore = null!;
	private EditorProjectService _projectService = null!;
	private UnityCharacterImporter _importer = null!;

	[SetUp]
	public void SetUp()
	{
		_parent = Path.Combine(Path.GetTempPath(), "unity-character-import-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_parent);
		_metadataStore = new AssetMetadataStore();
		var pipeline = new ProjectAssetPipelineService(
			new AssetPipelineIndex(),
			_metadataStore,
			Substitute.For<IImageLoader>(),
			new DataAssetStore(),
			new MaterialAssetStore(),
			new ThreeDFileImporter(Substitute.For<IImageLoader>()),
			Substitute.For<ITextureGpuCompressionService>());
		_projectService = new EditorProjectService(pipeline, Substitute.For<IAssetInstanceRegistry>());
		if (_projectService.CreateProject(_parent, "Project", out var errorMessage) == false)
		{
			throw new AssertionException(errorMessage);
		}

		_importer = new UnityCharacterImporter(_projectService, _metadataStore, new MaterialAssetStore());
		_exportFolder = Path.Combine(_parent, "Export");
		CharacterFixture.Write(_exportFolder);
	}

	[TearDown]
	public void TearDown()
	{
		_projectService.CloseProject();
		SqliteConnection.ClearAllPools();
		Directory.Delete(_parent, recursive: true);
	}

	[TestCase(0, "Cape")]
	[TestCase(1, "Head_Female/Left eye")]
	[TestCase(2, "Head_Male/Left eye")]
	public void RendererNames_AreQualifiedOnlyWhereTheyClash(int renderer, string expected)
	{
		var character = new UnityCharacterPrefabExport();
		foreach (var node in new[] { "Model/Cape", "Model/Head_Female/Left eye", "Model/Head_Male/Left eye" })
		{
			character.Renderers.Add(new UnitySkinnedRendererExport { Node = node });
		}

		Assert.That(UnityCharacterImporter.GetRendererName(character, character.Renderers[renderer]), Is.EqualTo(expected));
	}

	[Test]
	public void Skeleton_IsTheRigInTheAnimatorsSpaceWithUnitysRestPose()
	{
		var imported = Import();

		var skeleton = ReadSkeleton(imported.SkeletonAsset);

		// Bone 0 is the Animator's space, which the model import names after the file.
		Assert.That(skeleton.BoneNames.Skip(1), Is.EqualTo(new[] { "Root", "Upper", "Lower" }));
		Assert.That(skeleton.ParentIndices, Is.EqualTo(new[] { -1, 0, 1, 2 }));
		AssertRestsAt(skeleton.BindPoseLocal[0], new CharacterFixture.UnityNode("space", -1, Vector3.Zero, Quaternion.Identity, Vector3.One));
		for (var i = 1; i < skeleton.BoneNames.Length; i++)
		{
			AssertRestsAt(skeleton.BindPoseLocal[i], CharacterFixture.Nodes.Single(node => node.Name == skeleton.BoneNames[i]));
		}
	}

	[Test]
	public void Skin_IsInMetresAndDeformsTheMeshAsUnityDoes()
	{
		var imported = Import();
		var skeleton = ReadSkeleton(imported.SkeletonAsset).ToSkeleton();
		var body = ReadModel(imported.ModelAsset).Nodes.Single(node => node.Name == "Body");

		Assert.That(body.SkinBindToRig, Is.Not.Null);
		Assert.That(IsIdentity(body.SkinBindToRig!.Value), Is.True, "the inverse bind matrices place the skin by themselves");

		// At rest, and in a pose that bends both weighted bones and moves the topmost one.
		var poses = new Dictionary<string, Func<CharacterFixture.UnityNode, CharacterFixture.UnityNode>>
		{
			["rest"] = node => node,
			["posed"] = node => node.Name switch
			{
				"Root" => node with { Position = node.Position + new Vector3(0.3f, 0.0f, 0.0f) },
				"Upper" => node with { Rotation = node.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.5f) },
				"Lower" => node with { Rotation = node.Rotation * Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.8f) },
				_ => node
			}
		};

		var renderer = CharacterFixture.Body;
		foreach (var (poseName, apply) in poses)
		{
			var posedNodes = CharacterFixture.Nodes.Select(apply).ToArray();
			var palette = ComputePalette(skeleton, posedNodes);
			for (var primitive = 0; primitive < renderer.Submeshes.Length; primitive++)
			{
				var mesh = ReadMesh(body.Meshes[primitive].MeshNodeId);
				Assert.That(mesh.Vertices, Has.Length.EqualTo(renderer.Submeshes[primitive].Distinct().Count()));
				for (var vertex = 0; vertex < mesh.Vertices.Length; vertex++)
				{
					var position = new Vector3(mesh.Vertices[vertex].X, mesh.Vertices[vertex].Y, mesh.Vertices[vertex].Z);

					// The Unity mesh is in centimetres; the rig's space, and so the imported mesh, in metres.
					Assert.That(position.Length(), Is.LessThan(5.0f), $"{poseName}: vertex {vertex} of submesh {primitive} is not in metres");

					var source = CharacterFixture.FindVertex(renderer, position);
					var actual = Vector3.Zero;
					for (var slot = 0; slot < 4; slot++)
					{
						var weight = mesh.BoneWeights[(vertex * 4) + slot];
						actual += weight * Vector3.Transform(position, palette[mesh.BoneIndices[(vertex * 4) + slot]]);
					}

					var expected = CharacterFixture.SkinAsUnity(renderer, source, posedNodes);
					Assert.That(Vector3.Distance(actual, expected), Is.LessThan(1e-4f), $"{poseName}: vertex {source} of submesh {primitive}");
				}
			}
		}
	}

	[Test]
	public void Prefab_MirrorsUnityDownToTheAnimatorWithASkinnedRendererPerSubmesh()
	{
		var imported = Import();

		var prefab = PrefabAssetFile.Load(_projectService.GetAbsolutePath(imported.PrefabPath));
		var model = ReadModel(imported.ModelAsset);
		var root = prefab.Entities.Single(entity => entity.EntityId == prefab.RootEntityId);
		var animatorEntity = prefab.Entities.Single(entity => entity.EntityId == imported.AnimatorEntity);
		var body = prefab.Entities.Single(entity => entity.EntityId == imported.RendererEntities["Model/Body"]);
		var cape = prefab.Entities.Single(entity => entity.EntityId == imported.RendererEntities["Model/Cape"]);
		var bodySubmeshes = prefab.Entities.Where(entity => entity.ParentEntityId == body.EntityId).ToList();
		var unityModel = CharacterFixture.Nodes.Single(node => node.Name == "Model");

		Assert.Multiple(() =>
		{
			Assert.That(imported.PrefabPath, Is.EqualTo($"{TargetFolder}/Characters/Hero.prefab.json"));
			Assert.That(imported.SkeletonOwner, Is.EqualTo(CharacterFixture.Key));
			Assert.That(root.EntityId, Is.EqualTo(imported.RootEntity));
			Assert.That(root.Name, Is.EqualTo("Hero"));

			// The root keeps Unity's scale, but not where the prefab was saved, since a character is placed where it spawns.
			Assert.That(AreClose(root.LocalTransform!.Value, Matrix4x4.CreateScale(1.5f)), Is.True, $"{root.LocalTransform}");
			Assert.That(root.Components.Any(component => component.TypeId == typeof(Animator).AssemblyQualifiedName), Is.False);

			// The Animator's GameObject is an entity of its own, as Unity has it, so gameplay can turn or scale it.
			Assert.That(animatorEntity.Name, Is.EqualTo("Model"));
			Assert.That(animatorEntity.ParentEntityId, Is.EqualTo(root.EntityId));
			Assert.That(
				AreClose(
					animatorEntity.LocalTransform!.Value,
					Matrix4x4.CreateScale(unityModel.Scale) *
					Matrix4x4.CreateFromQuaternion(unityModel.Rotation) *
					Matrix4x4.CreateTranslation(unityModel.Position)),
				Is.True,
				$"{animatorEntity.LocalTransform}");
			Assert.That(GetAssetRef(Component<Animator>(animatorEntity), "SkeletonAsset"), Is.EqualTo(imported.SkeletonAsset));

			Assert.That(body.ParentEntityId, Is.EqualTo(animatorEntity.EntityId));
			Assert.That(body.Enabled, Is.True);
			Assert.That(bodySubmeshes.Select(entity => entity.Name), Is.EqualTo(new[] { "Body_sub0", "Body_sub1" }));

			// Unity's disabled renderer imports as a disabled component on an active entity, rather than being left out,
			// so gameplay can enable it.
			Assert.That(cape.Enabled, Is.True);
			Assert.That(
				cape.Components.Single(component => component.TypeId == typeof(SkinnedMeshRenderer).AssemblyQualifiedName).Enabled,
				Is.False);
		});

		var modelBody = model.Nodes.Single(node => node.Name == "Body");
		var materials = new[] { "Skin", "Cloth" };
		for (var i = 0; i < bodySubmeshes.Count; i++)
		{
			var renderer = Component<SkinnedMeshRenderer>(bodySubmeshes[i]);
			Assert.Multiple(() =>
			{
				Assert.That(GetAssetRef(renderer, "MeshAsset"), Is.EqualTo(modelBody.Meshes[i].MeshNodeId));
				Assert.That(GetAssetRef(renderer, "MaterialAsset"), Is.EqualTo(GetMaterialId($"Materials/{materials[i]}")));
				Assert.That(GetAssetRef(renderer, "SkeletonAsset"), Is.EqualTo(imported.SkeletonAsset));
				Assert.That(renderer.GetProperty("AnimatorEntity").GetProperty("__entityRefId").GetGuid(), Is.EqualTo(animatorEntity.EntityId));
			});
		}

		// The cape's material is missing from the export, so it keeps the model's own rather than drawing nothing.
		var capeRenderer = Component<SkinnedMeshRenderer>(cape);
		var modelCape = model.Nodes.Single(node => node.Name == "Cape");
		Assert.That(GetAssetRef(capeRenderer, "MaterialAsset"), Is.EqualTo(modelCape.Meshes[0].MaterialNodeId));
		Assert.That(imported.Skipped, Has.Some.Contains("Missing.mat"));
		Assert.That(imported.Skipped, Has.Some.Contains("blend shapes"));
	}

	[Test]
	public void SameRig_SharesTheSkeletonOfTheFirstCharacterWithIt()
	{
		// The twin is imported first, so the hero's model is imported for its skeleton.
		var twin = Import(CharacterFixture.TwinKey);
		var hero = Import();
		var twinAgain = Import(CharacterFixture.TwinKey);

		var heroSkeleton = GetModelSkeleton("Characters/Hero");
		var twinPrefab = PrefabAssetFile.Load(_projectService.GetAbsolutePath(twin.PrefabPath));
		var twinAnimator = twinPrefab.Entities.Single(entity => entity.EntityId == twin.AnimatorEntity);
		var twinBody = twinPrefab.Entities.First(entity => entity.ParentEntityId == twin.RendererEntities["Model/Body"]);

		Assert.Multiple(() =>
		{
			Assert.That(twin.SkeletonAsset, Is.EqualTo(heroSkeleton));
			Assert.That(twin.SkeletonAsset, Is.Not.EqualTo(GetModelSkeleton("Characters/Twin")));
			Assert.That(twin.SkeletonOwner, Is.EqualTo(CharacterFixture.Key));
			Assert.That(hero.SkeletonAsset, Is.EqualTo(heroSkeleton));
			Assert.That(twinAgain.SkeletonAsset, Is.EqualTo(heroSkeleton));
			Assert.That(GetAssetRef(Component<Animator>(twinAnimator), "SkeletonAsset"), Is.EqualTo(heroSkeleton));
			Assert.That(GetAssetRef(Component<SkinnedMeshRenderer>(twinBody), "SkeletonAsset"), Is.EqualTo(heroSkeleton));
			Assert.That(twin.Warnings, Has.None.Contains("cannot use"));
		});
	}

	[Test]
	public void DifferentRig_KeepsItsOwnSkeleton()
	{
		Import();

		var other = Import(CharacterFixture.OtherKey);

		Assert.Multiple(() =>
		{
			Assert.That(other.SkeletonAsset, Is.EqualTo(GetModelSkeleton("Characters/Other")));
			Assert.That(other.SkeletonOwner, Is.EqualTo(CharacterFixture.OtherKey));
		});
	}

	[Test]
	public void SameRigBoundDifferently_KeepsItsOwnSkeleton()
	{
		// The export says the rigs are the same, but its meshes were bound in another pose, so their binds differ.
		var impostor = Import(CharacterFixture.ImpostorKey);

		Assert.Multiple(() =>
		{
			Assert.That(impostor.SkeletonAsset, Is.EqualTo(GetModelSkeleton("Characters/Impostor")));
			Assert.That(impostor.SkeletonOwner, Is.EqualTo(CharacterFixture.ImpostorKey));
			Assert.That(impostor.Warnings, Has.Some.Contains("cannot use the skeleton of 'Hero'"));
		});
	}

	[Test]
	public void NamedSkeleton_IsUsedWhenTheModelMatchesIt()
	{
		var hero = Import();

		// Other's rig differs in the export, but its model's skeleton matches the hero's, so it can be bound to it.
		var other = _importer.ImportCharacter(_exportFolder, CharacterFixture.OtherKey, TargetFolder, skeletonAsset: hero.SkeletonAsset);
		var impostor = _importer.ImportCharacter(_exportFolder, CharacterFixture.ImpostorKey, TargetFolder, skeletonAsset: hero.SkeletonAsset);

		Assert.Multiple(() =>
		{
			Assert.That(other.SkeletonAsset, Is.EqualTo(hero.SkeletonAsset));
			Assert.That(other.SkeletonOwner, Is.Null);
			Assert.That(impostor.SkeletonAsset, Is.EqualTo(GetModelSkeleton("Characters/Impostor")));
			Assert.That(impostor.Warnings, Has.Some.Contains("cannot use"));
		});
	}

	[Test]
	public void Materials_AreConvertedFromTheExport()
	{
		Import();

		var material = new MaterialAssetStore().LoadAsset(_projectService.GetAbsolutePath($"{TargetFolder}/Materials/Skin.mat.json"));

		Assert.Multiple(() =>
		{
			// sRGB (1, 0.5, 0.25) in linear.
			Assert.That(material.BaseColor.R, Is.EqualTo(1.0f).Within(1e-4f));
			Assert.That(material.BaseColor.G, Is.EqualTo(0.21404f).Within(1e-4f));
			Assert.That(material.BaseColor.B, Is.EqualTo(0.05088f).Within(1e-4f));
			Assert.That(material.RoughnessFactor, Is.EqualTo(0.5f).Within(1e-4f));
		});
	}

	[Test]
	public void ImportingAgain_KeepsEveryIdAndWhatWasAddedToThePrefab()
	{
		var first = Import();
		var materialId = GetMaterialId("Materials/Skin");
		var graphId = Guid.NewGuid();
		var socketId = Guid.NewGuid();

		// Later steps assign the Animator's graph and add entities, such as a weapon socket.
		var prefabPath = _projectService.GetAbsolutePath(first.PrefabPath);
		var edited = PrefabAssetFile.Load(prefabPath);
		var animatorEntity = edited.Entities.Single(entity => entity.EntityId == first.AnimatorEntity);
		var animator = animatorEntity.Components.Single(component => component.TypeId == typeof(Animator).AssemblyQualifiedName);
		var animatorData = JsonNode.Parse(animator.Data.GetRawText())!.AsObject();
		animatorData["GraphAsset"] = new JsonObject { ["NodeId"] = graphId };
		animator.Data = JsonSerializer.SerializeToElement(animatorData);
		edited.Entities.Add(new SavedEntity
		{
			EntityId = socketId,
			ParentEntityId = animatorEntity.EntityId,
			HasName = true,
			Name = "Socket",
			LocalTransform = Matrix4x4.Identity
		});
		File.WriteAllText(prefabPath, JsonSerializer.Serialize(edited, AssetJson.SerializerOptions));

		var second = Import();

		var prefab = PrefabAssetFile.Load(prefabPath);
		var secondAnimatorEntity = prefab.Entities.Single(entity => entity.EntityId == second.AnimatorEntity);
		Assert.Multiple(() =>
		{
			Assert.That(second.ModelAsset, Is.EqualTo(first.ModelAsset));
			Assert.That(second.SkeletonAsset, Is.EqualTo(first.SkeletonAsset));
			Assert.That(second.PrefabAsset, Is.EqualTo(first.PrefabAsset));
			Assert.That(second.RootEntity, Is.EqualTo(first.RootEntity));
			Assert.That(second.AnimatorEntity, Is.EqualTo(first.AnimatorEntity));
			Assert.That(second.RendererEntities, Is.EqualTo(first.RendererEntities));
			Assert.That(GetMaterialId("Materials/Skin"), Is.EqualTo(materialId));
			Assert.That(GetAssetRef(Component<Animator>(secondAnimatorEntity), "GraphAsset"), Is.EqualTo(graphId));
			Assert.That(prefab.Entities.Single(entity => entity.EntityId == socketId).ParentEntityId, Is.EqualTo(secondAnimatorEntity.EntityId));
			Assert.That(prefab.Entities.Count(entity => entity.EntityId == first.RendererEntities["Model/Body"]), Is.EqualTo(1));
		});
	}

	[Test]
	public void ImportingAgain_MovesAnAnimatorOnTheRootToItsGameObjectsEntity()
	{
		var first = Import();
		var graphId = Guid.NewGuid();

		// A prefab imported before the hierarchy above the Animator was kept has its Animator, with a graph, on its root.
		var prefabPath = _projectService.GetAbsolutePath(first.PrefabPath);
		var edited = PrefabAssetFile.Load(prefabPath);
		var animatorEntity = edited.Entities.Single(entity => entity.EntityId == first.AnimatorEntity);
		var animator = animatorEntity.Components.Single(component => component.TypeId == typeof(Animator).AssemblyQualifiedName);
		var animatorData = JsonNode.Parse(animator.Data.GetRawText())!.AsObject();
		animatorData["GraphAsset"] = new JsonObject { ["NodeId"] = graphId };
		animator.Data = JsonSerializer.SerializeToElement(animatorData);
		animatorEntity.Components.Remove(animator);
		edited.Entities.Single(entity => entity.EntityId == edited.RootEntityId).Components.Add(animator);
		File.WriteAllText(prefabPath, JsonSerializer.Serialize(edited, AssetJson.SerializerOptions));

		var second = Import();

		var prefab = PrefabAssetFile.Load(prefabPath);
		var root = prefab.Entities.Single(entity => entity.EntityId == prefab.RootEntityId);
		var secondAnimatorEntity = prefab.Entities.Single(entity => entity.EntityId == second.AnimatorEntity);
		Assert.Multiple(() =>
		{
			Assert.That(root.Components.Any(component => component.TypeId == typeof(Animator).AssemblyQualifiedName), Is.False);
			Assert.That(GetAssetRef(Component<Animator>(secondAnimatorEntity), "GraphAsset"), Is.EqualTo(graphId));
		});
	}

	[Test]
	public void MirroredPath_FollowsTheUnityAssetUnderTheTargetFolder()
	{
		Assert.Multiple(() =>
		{
			Assert.That(
				UnityCharacterImporter.GetMirroredPath("Assets/Imported", "Assets/Prefabs/NPCs/Goblin Male.prefab"),
				Is.EqualTo("Assets/Imported/Prefabs/NPCs/Goblin Male"));
			Assert.That(
				UnityCharacterImporter.GetMirroredPath("Assets/Imported", "builtin:Default-Material"),
				Is.EqualTo("Assets/Imported/Builtin/Default-Material"));
			Assert.That(
				UnityCharacterImporter.GetMirroredPath("Assets/Imported", "Packages/com.vendor.pack/Textures/Skin.png"),
				Is.EqualTo("Assets/Imported/Packages/com.vendor.pack/Textures/Skin"));
		});
	}

	[Test]
	public void Load_RefusesAnotherFormatVersion()
	{
		var path = Path.Combine(_exportFolder, UnityCharacterExport.FileName);
		File.WriteAllText(path, File.ReadAllText(path).Replace("\"formatVersion\": 2", "\"formatVersion\": 1"));

		Assert.Throws<InvalidDataException>(() => UnityCharacterExport.Load(_exportFolder));
	}

	private UnityImportedCharacter Import(string key = CharacterFixture.Key)
	{
		return _importer.ImportCharacter(_exportFolder, key, TargetFolder);
	}

	/// <summary>The skeleton of a character's own imported model, by its prefab's path under the target folder.</summary>
	private Guid GetModelSkeleton(string mirroredPath)
	{
		var metaPath = AssetFileExtensions.GetMetaPath(_projectService.GetAbsolutePath($"{TargetFolder}/{mirroredPath}.gltf"));

		return _metadataStore.Load(metaPath).SubAssets.Single(subAsset => subAsset.Type == AssetType.Skeleton).NodeId;
	}

	private Matrix4x4[] ComputePalette(Skeleton skeleton, CharacterFixture.UnityNode[] nodes)
	{
		// Bone 0 is the Animator's space, which the Animator's entity places, so it rests at the origin.
		var pose = new Pose(skeleton.BoneCount);
		pose.Bones[0] = BoneTransform.Identity;
		for (var i = 1; i < skeleton.BoneCount; i++)
		{
			var node = nodes.Single(candidate => candidate.Name == skeleton.BoneNames[i]);
			pose.Bones[i] = new BoneTransform(node.Position, node.Rotation, node.Scale);
		}

		var palette = new Matrix4x4[skeleton.BoneCount];
		pose.ComputeSkinningMatrices(skeleton, palette);

		return palette;
	}

	private static void AssertRestsAt(BoneTransform actual, CharacterFixture.UnityNode expected)
	{
		Assert.Multiple(() =>
		{
			Assert.That(Vector3.Distance(actual.Position, expected.Position), Is.LessThan(1e-5f), expected.Name);
			Assert.That(MathF.Abs(Quaternion.Dot(actual.Rotation, expected.Rotation)), Is.EqualTo(1.0f).Within(1e-5f), expected.Name);
			Assert.That(Vector3.Distance(actual.Scale, expected.Scale), Is.LessThan(1e-5f), expected.Name);
		});
	}

	private ImportedSkeletonAssetFile ReadSkeleton(Guid skeletonId)
	{
		Assert.That(_projectService.TryGetAsset(skeletonId, out var entry), Is.True);

		return SkeletonSerializer.Read(_projectService.GetAbsolutePath(entry.RelativeAssetPath));
	}

	private ImportedModelAssetFile ReadModel(Guid modelId)
	{
		Assert.That(_projectService.TryGetAsset(modelId, out var entry), Is.True);
		var summary = entry.GetRequiredSummary<Model3DAssetSummary>();

		return AssetPipelineSerialization.Deserialize<ImportedModelAssetFile>(
			File.ReadAllText(_projectService.GetAbsolutePath(summary.RelativeImportedModelPath)));
	}

	private ImportedMeshAssetFile ReadMesh(Guid meshId)
	{
		Assert.That(_projectService.TryGetAsset(meshId, out var entry), Is.True);

		return ImportedMeshSerializer.Read(_projectService.GetAbsolutePath(entry.RelativeAssetPath));
	}

	private Guid GetMaterialId(string mirroredPath)
	{
		var path = _projectService.GetAbsolutePath($"{TargetFolder}/{mirroredPath}.mat.json");

		return _metadataStore.Load(AssetFileExtensions.GetMetaPath(path)).SubAssets.Single().NodeId;
	}

	private static JsonElement Component<T>(SavedEntity entity)
	{
		return entity.Components.Single(component => component.TypeId == typeof(T).AssemblyQualifiedName).Data;
	}

	private static Guid GetAssetRef(JsonElement component, string field)
	{
		return component.GetProperty(field).GetProperty("NodeId").GetGuid();
	}

	private static bool IsIdentity(Matrix4x4 matrix)
	{
		return AreClose(matrix, Matrix4x4.Identity);
	}

	private static bool AreClose(Matrix4x4 actual, Matrix4x4 expected)
	{
		var difference = actual - expected;

		return new[]
		{
			difference.M11, difference.M12, difference.M13, difference.M14,
			difference.M21, difference.M22, difference.M23, difference.M24,
			difference.M31, difference.M32, difference.M33, difference.M34,
			difference.M41, difference.M42, difference.M43, difference.M44
		}.All(value => MathF.Abs(value) < 1e-5f);
	}

	/// <summary>
	/// A Unity character, Hero, scaled 1.5, with an Animator on a scaled and turned child, Model, and a rig in
	/// centimetres: Root scales by 0.01, with two weighted bones under it placed in centimetres. Two skinned renderers sit
	/// under Model, unscaled, with their meshes in centimetres too, but bound as if scaled by 0.01, as a model imported
	/// without unit conversion is: Body, moved off Model, with one submesh per quad, and Cape, disabled, with a material
	/// the export lacks and blend shapes. Lower was bound before its rest rotation was set, so its bind pose differs from
	/// its rest pose, as Unity allows.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Matrices are row-vector, as System.Numerics has them; each is the transpose of Unity's. The glTF is written as
	/// the exporter writes it: in the Animator's space, node 0, with vertices moved there by where the renderer was
	/// bound, which the bind poses show, inverse bind matrices measured from there, Z negated throughout and each
	/// triangle reversed.
	/// </para>
	/// <para>
	/// The export holds three more characters. Twin is a second prefab of the same model. Other's export says one of its
	/// bones rests differently, though its glTF is Hero's. Impostor's export says its rig is Hero's, but its meshes were
	/// bound in another pose, so its inverse bind matrices differ.
	/// </para>
	/// </remarks>
	public static class CharacterFixture
	{
		public const string Key = "Hero_0123abcd_100100000";
		public const string TwinKey = "Twin_4567cdef_100100000";
		public const string OtherKey = "Other_89ab0123_100100000";
		public const string ImpostorKey = "Impostor_cdef4567_100100000";

		private const float Centimetre = 0.01f;

		/// <summary>Index of Model, the Animator's GameObject, whose space the rig is in.</summary>
		private const int RigSpace = 1;

		public static readonly UnityNode[] Nodes =
		[
			new("Hero", -1, new Vector3(487.0f, 20.0f, 405.0f), Rotation(Vector3.UnitY, 180.0f), new Vector3(1.5f)),
			new("Model", 0, new Vector3(0.0f, 0.0f, 0.05f), Rotation(Vector3.UnitY, 90.0f), new Vector3(0.8f)),
			new("Root", 1, new Vector3(0.0f, 0.0f, 0.1f), Rotation(Vector3.UnitY, 30.0f), new Vector3(Centimetre)),
			new("Upper", 2, new Vector3(0.0f, 100.0f, 25.0f), Rotation(Vector3.UnitX, 10.0f), Vector3.One),
			new("Lower", 3, new Vector3(0.0f, 100.0f, 0.0f), Rotation(Vector3.UnitZ, 20.0f), Vector3.One)
		];

		public static readonly UnityRenderer Body = new(
			"Body",
			new Vector3(0.0f, 0.5f, 0.2f),
			[
				new(-50.0f, 50.0f, 0.0f),
				new(50.0f, 50.0f, 0.0f),
				new(50.0f, 150.0f, 0.0f),
				new(-50.0f, 150.0f, 0.0f),
				new(-50.0f, 250.0f, 0.0f),
				new(50.0f, 250.0f, 0.0f)
			],
			[
				[("Upper", 1.0f)],
				[("Upper", 1.0f)],
				[("Upper", 0.5f), ("Lower", 0.5f)],
				[("Lower", 0.75f), ("Upper", 0.25f)],
				[("Lower", 1.0f)],
				[("Lower", 1.0f)]
			],
			[
				[0, 3, 2, 0, 2, 1],
				[3, 4, 5, 3, 5, 2]
			]);

		public static readonly UnityRenderer Cape = new(
			"Cape",
			new Vector3(0.1f, 0.0f, -0.1f),
			[
				new(0.0f, 100.0f, -20.0f),
				new(30.0f, 100.0f, -20.0f),
				new(0.0f, 140.0f, -20.0f)
			],
			[
				[("Upper", 1.0f)],
				[("Upper", 1.0f)],
				[("Upper", 1.0f)]
			],
			[
				[0, 2, 1]
			]);

		public static void Write(string folder)
		{
			Directory.CreateDirectory(Path.Combine(folder, "characters"));
			File.WriteAllText(Path.Combine(folder, UnityCharacterExport.FileName), CharactersJson);
			WriteGltf(Path.Combine(folder, "characters", Key + ".gltf"), BindNodes);
			WriteGltf(Path.Combine(folder, "characters", TwinKey + ".gltf"), BindNodes);
			WriteGltf(Path.Combine(folder, "characters", OtherKey + ".gltf"), BindNodes);

			var otherBind = BindNodes
				.Select(node => node.Name == "Upper" ? node with { Rotation = Rotation(Vector3.UnitX, 40.0f) } : node)
				.ToArray();
			WriteGltf(Path.Combine(folder, "characters", ImpostorKey + ".gltf"), otherBind);
		}

		/// <summary>Finds the fixture vertex an imported vertex is, by its place in the rig's space.</summary>
		public static int FindVertex(UnityRenderer renderer, Vector3 rigPosition)
		{
			var meshToRig = GetBindPlacement(renderer);
			for (var i = 0; i < renderer.Vertices.Length; i++)
			{
				if (Vector3.Distance(Vector3.Transform(renderer.Vertices[i], meshToRig), rigPosition) < 1e-4f)
				{
					return i;
				}
			}

			throw new AssertionException($"No vertex of {renderer.Name} is at {rigPosition}.");
		}

		/// <summary>
		/// Where Unity draws a vertex: its bones' transforms times their bind poses, which measure the vertex from where
		/// the renderer was at bind time. Here in the rig's space.
		/// </summary>
		public static Vector3 SkinAsUnity(UnityRenderer renderer, int vertex, UnityNode[] posedNodes)
		{
			var result = Vector3.Zero;
			foreach (var (bone, weight) in renderer.Weights[vertex])
			{
				var bindPose = GetBindPlacement(renderer) * Invert(GetRigWorld(BindNodes, IndexOf(bone)));
				result += weight * Vector3.Transform(renderer.Vertices[vertex], bindPose * GetRigWorld(posedNodes, IndexOf(bone)));
			}

			return result;
		}

		private static UnityNode[] BindNodes => Nodes
			.Select(node => node.Name == "Lower" ? node with { Rotation = Quaternion.Identity } : node)
			.ToArray();

		private static string CharactersJson => $$"""
			{
				"formatVersion": 2,
				"unityVersion": "6000.0.69f1",
				"unityProjectPath": null,
				"warnings": [],
				"characters": [
					{{CharacterJson(Key, "Hero", "[0.08715574, 0, 0, 0.9961947]")}},
					{{CharacterJson(TwinKey, "Twin", "[0.08715574, 0, 0, 0.9961947]")}},
					{{CharacterJson(OtherKey, "Other", "[0.13052619, 0, 0, 0.9914449]")}},
					{{CharacterJson(ImpostorKey, "Impostor", "[0.08715574, 0, 0, 0.9961947]")}}
				],
				"materials": [
					{
						"key": "Assets/Materials/Skin.mat", "name": "Skin", "shader": "HDRP/Lit", "renderQueue": 2000, "keywords": [],
						"floats": {"_Metallic": 0, "_Smoothness": 0.5}, "colors": {"_BaseColor": [1, 0.5, 0.25, 1]}, "vectors": {}, "textures": {}
					},
					{
						"key": "Assets/Materials/Cloth.mat", "name": "Cloth", "shader": "HDRP/Lit", "renderQueue": 2000, "keywords": [],
						"floats": {"_Metallic": 0, "_Smoothness": 0.2}, "colors": {"_BaseColor": [0.2, 0.3, 0.8, 1]}, "vectors": {}, "textures": {}
					}
				]
			}
			""";

		/// <param name="upperRotation">Upper's rest rotation, which tells Other's rig apart.</param>
		private static string CharacterJson(string key, string name, string upperRotation) => $$"""
			{
				"key": "{{key}}",
				"name": "{{name}}",
				"prefabPath": "Assets/Characters/{{name}}.prefab",
				"file": "characters/{{key}}.gltf",
				"animator": {"node": "Model", "controller": null, "avatar": null, "isHuman": false, "applyRootMotion": false},
				"rigSpace": "Model",
				"rigRoot": "Root",
				"bones": [
					{"name": "Root", "path": "Model/Root", "parent": -1, "position": [0, 0, 0.1], "rotation": [0, 0.25881904, 0, 0.9659258], "scale": [0.01, 0.01, 0.01]},
					{"name": "Upper", "path": "Model/Root/Upper", "parent": 0, "position": [0, 100, 25], "rotation": {{upperRotation}}, "scale": [1, 1, 1]},
					{"name": "Lower", "path": "Model/Root/Upper/Lower", "parent": 1, "position": [0, 100, 0], "rotation": [0, 0, 0.17364818, 0.98480775], "scale": [1, 1, 1]}
				],
				"humanoid": null,
				"renderers": [
					{
						"node": "Model/Body", "gltfNode": "Body", "mesh": "Body_0123abcd_4300000",
						"materials": ["Assets/Materials/Skin.mat", "Assets/Materials/Cloth.mat"], "submeshes": [0, 1],
						"rootBone": "Root", "bones": ["Lower", "Upper"], "enabled": true, "active": true,
						"castShadows": true, "blendShapeCount": 0, "vertexCount": 6
					},
					{
						"node": "Model/Cape", "gltfNode": "Cape", "mesh": "Cape_0123abcd_4300002",
						"materials": ["Assets/Materials/Missing.mat"], "submeshes": [0],
						"rootBone": "Upper", "bones": ["Upper"], "enabled": false, "active": true,
						"castShadows": true, "blendShapeCount": 2, "vertexCount": 3
					}
				],
				"nodes": [
					{"name": "{{name}}", "path": "", "parent": -1, "active": true, "position": [487, 20, 405], "rotation": [0, 1, 0, 0], "scale": [1.5, 1.5, 1.5], "components": ["Game.Hero"]},
					{"name": "Model", "path": "Model", "parent": 0, "active": true, "position": [0, 0, 0.05], "rotation": [0, 0.70710677, 0, 0.70710677], "scale": [0.8, 0.8, 0.8], "components": ["UnityEngine.Animator"]},
					{"name": "Body", "path": "Model/Body", "parent": 1, "active": true, "position": [0, 0.5, 0.2], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "components": ["UnityEngine.SkinnedMeshRenderer"]},
					{"name": "Cape", "path": "Model/Cape", "parent": 1, "active": true, "position": [0.1, 0, -0.1], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "components": ["UnityEngine.SkinnedMeshRenderer"]}
				]
			}
			""";

		/// <param name="bindNodes">The pose the meshes were bound in.</param>
		private static void WriteGltf(string path, UnityNode[] bindNodes)
		{
			var buffer = new GltfBuffer();
			var renderers = new[] { Body, Cape };
			var meshes = new JsonArray();
			foreach (var renderer in renderers)
			{
				var primitives = new JsonArray();
				foreach (var submesh in renderer.Submeshes)
				{
					primitives.Add(WritePrimitive(buffer, renderer, submesh));
				}

				meshes.Add(new JsonObject
				{
					["name"] = renderer.Name,
					["primitives"] = primitives
				});
			}

			// Node 0 is the Animator's space, Model, at the origin; the bones follow, and then the renderers' mesh nodes.
			var nodes = new JsonArray();
			var rigNodes = Nodes.Skip(RigSpace).ToArray();
			for (var i = 0; i < rigNodes.Length; i++)
			{
				var node = rigNodes[i];
				var isSpace = i == 0;
				var children = Enumerable.Range(0, rigNodes.Length).Where(child => rigNodes[child].Parent - RigSpace == i).ToList();
				if (isSpace)
				{
					children.Add(rigNodes.Length);
					children.Add(rigNodes.Length + 1);
				}

				var gltfNode = new JsonObject
				{
					["name"] = node.Name,
					["translation"] = Floats(isSpace ? [0.0f, 0.0f, 0.0f] : [node.Position.X, node.Position.Y, -node.Position.Z]),
					["rotation"] = Floats(isSpace ? [0.0f, 0.0f, 0.0f, 1.0f] : [-node.Rotation.X, -node.Rotation.Y, node.Rotation.Z, node.Rotation.W]),
					["scale"] = Floats(isSpace ? [1.0f, 1.0f, 1.0f] : [node.Scale.X, node.Scale.Y, node.Scale.Z])
				};

				if (children.Count > 0)
				{
					gltfNode["children"] = new JsonArray(children.Select(child => (JsonNode)child).ToArray());
				}

				nodes.Add(gltfNode);
			}

			for (var i = 0; i < renderers.Length; i++)
			{
				nodes.Add(new JsonObject
				{
					["name"] = renderers[i].Name,
					["mesh"] = i,
					["skin"] = 0
				});
			}

			// Joint 0 is the Animator's space with an identity bind; unweighted Root is bound where it rests.
			var joints = new[] { 0, 1, 2, 3 };
			var inverseBinds = new List<float>();
			foreach (var joint in joints)
			{
				var bind = joint == 0 ? Matrix4x4.Identity : Invert(GetRigWorld(bindNodes, joint + RigSpace));
				inverseBinds.AddRange(MirrorMatrix(bind));
			}

			var inverseBindAccessor = buffer.Add(ToBytes(inverseBinds.ToArray()), 5126, joints.Length, "MAT4", 0);

			var gltf = new JsonObject
			{
				["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "WolfEngine.Editor.Tests" },
				["scene"] = 0,
				["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) }),
				["nodes"] = nodes,
				["meshes"] = meshes,
				["skins"] = new JsonArray(new JsonObject
				{
					["inverseBindMatrices"] = inverseBindAccessor,
					["joints"] = new JsonArray(joints.Select(joint => (JsonNode)joint).ToArray()),
					["skeleton"] = 0
				}),
				["accessors"] = buffer.Accessors,
				["bufferViews"] = buffer.Views,
				["buffers"] = new JsonArray(new JsonObject { ["uri"] = Path.GetFileNameWithoutExtension(path) + ".bin", ["byteLength"] = buffer.Bytes.Count })
			};

			File.WriteAllBytes(Path.ChangeExtension(path, ".bin"), buffer.Bytes.ToArray());
			File.WriteAllText(path, gltf.ToJsonString(), new UTF8Encoding(false));
		}

		private static JsonObject WritePrimitive(GltfBuffer buffer, UnityRenderer renderer, int[] triangles)
		{
			var used = triangles.Distinct().ToList();
			var meshToRig = GetBindPlacement(renderer);
			var positions = new List<float>();
			var joints = new List<ushort>();
			var weights = new List<float>();
			foreach (var vertex in used)
			{
				var position = Vector3.Transform(renderer.Vertices[vertex], meshToRig);
				positions.AddRange([position.X, position.Y, -position.Z]);
				var influences = renderer.Weights[vertex];
				for (var slot = 0; slot < 4; slot++)
				{
					joints.Add(slot < influences.Length ? (ushort)JointOf(influences[slot].Bone) : (ushort)0);
					weights.Add(slot < influences.Length ? influences[slot].Weight : 0.0f);
				}
			}

			var indices = new List<uint>();
			for (var i = 0; i + 2 < triangles.Length; i += 3)
			{
				indices.Add((uint)used.IndexOf(triangles[i]));
				indices.Add((uint)used.IndexOf(triangles[i + 2]));
				indices.Add((uint)used.IndexOf(triangles[i + 1]));
			}

			var bytes = new byte[joints.Count * 2];
			Buffer.BlockCopy(joints.ToArray(), 0, bytes, 0, bytes.Length);
			var indexBytes = new byte[indices.Count * 4];
			Buffer.BlockCopy(indices.ToArray(), 0, indexBytes, 0, indexBytes.Length);

			return new JsonObject
			{
				["attributes"] = new JsonObject
				{
					["POSITION"] = buffer.Add(ToBytes(positions.ToArray()), 5126, used.Count, "VEC3", 34962, Bounds(positions)),
					["JOINTS_0"] = buffer.Add(bytes, 5123, used.Count, "VEC4", 34962),
					["WEIGHTS_0"] = buffer.Add(ToBytes(weights.ToArray()), 5126, used.Count, "VEC4", 34962)
				},
				["indices"] = buffer.Add(indexBytes, 5125, indices.Count, "SCALAR", 34963),
				["mode"] = 4
			};
		}

		private static (float[] Min, float[] Max) Bounds(List<float> positions)
		{
			var min = new[] { float.MaxValue, float.MaxValue, float.MaxValue };
			var max = new[] { float.MinValue, float.MinValue, float.MinValue };
			for (var i = 0; i < positions.Count; i++)
			{
				min[i % 3] = MathF.Min(min[i % 3], positions[i]);
				max[i % 3] = MathF.Max(max[i % 3], positions[i]);
			}

			return (min, max);
		}

		/// <summary>The skin joint of a bone: joint 0 is the Animator's space, then Root, Upper and Lower.</summary>
		private static int JointOf(string bone)
		{
			return bone switch
			{
				"Root" => 1,
				"Upper" => 2,
				"Lower" => 3,
				_ => throw new ArgumentOutOfRangeException(nameof(bone), bone, null)
			};
		}

		/// <summary>S·M·S in glTF's column-major order, which for a row-vector matrix is its row-major order.</summary>
		private static float[] MirrorMatrix(Matrix4x4 matrix)
		{
			return
			[
				matrix.M11, matrix.M12, -matrix.M13, matrix.M14,
				matrix.M21, matrix.M22, -matrix.M23, matrix.M24,
				-matrix.M31, -matrix.M32, matrix.M33, -matrix.M34,
				matrix.M41, matrix.M42, -matrix.M43, matrix.M44
			];
		}

		/// <summary>
		/// Where the renderer was when it was bound, in the rig's space: at its place under Model, scaled from centimetres
		/// to metres, though its transform in the prefab is unscaled.
		/// </summary>
		private static Matrix4x4 GetBindPlacement(UnityRenderer renderer)
		{
			return Matrix4x4.CreateScale(Centimetre) * Matrix4x4.CreateTranslation(renderer.Position);
		}

		/// <summary>A node's transform in the rig's space, Model's.</summary>
		private static Matrix4x4 GetRigWorld(UnityNode[] nodes, int index)
		{
			if (index == RigSpace)
			{
				return Matrix4x4.Identity;
			}

			var node = nodes[index];
			var local = Matrix4x4.CreateScale(node.Scale) *
			            Matrix4x4.CreateFromQuaternion(node.Rotation) *
			            Matrix4x4.CreateTranslation(node.Position);

			return local * GetRigWorld(nodes, node.Parent);
		}

		private static int IndexOf(string name)
		{
			return Array.FindIndex(Nodes, node => node.Name == name);
		}

		private static Matrix4x4 Invert(Matrix4x4 matrix)
		{
			Assert.That(Matrix4x4.Invert(matrix, out var inverted), Is.True);

			return inverted;
		}

		private static Quaternion Rotation(Vector3 axis, float degrees)
		{
			return Quaternion.CreateFromAxisAngle(axis, degrees * MathF.PI / 180.0f);
		}

		private static JsonArray Floats(float[] values)
		{
			return new JsonArray(values.Select(value => (JsonNode)value).ToArray());
		}

		private static byte[] ToBytes(float[] values)
		{
			var bytes = new byte[values.Length * 4];
			Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);

			return bytes;
		}

		/// <summary>A node with its Unity local transform. Node 0 is the prefab root.</summary>
		public sealed record UnityNode(string Name, int Parent, Vector3 Position, Quaternion Rotation, Vector3 Scale);

		/// <summary>A skinned renderer under Model: its local position, mesh-space vertices in centimetres, weights and submesh triangles.</summary>
		public sealed record UnityRenderer(
			string Name,
			Vector3 Position,
			Vector3[] Vertices,
			(string Bone, float Weight)[][] Weights,
			int[][] Submeshes);

		private sealed class GltfBuffer
		{
			public List<byte> Bytes { get; } = [];
			public JsonArray Views { get; } = [];
			public JsonArray Accessors { get; } = [];

			public int Add(byte[] data, int componentType, int count, string type, int target, (float[] Min, float[] Max)? bounds = null)
			{
				while (Bytes.Count % 4 != 0)
				{
					Bytes.Add(0);
				}

				var view = new JsonObject
				{
					["buffer"] = 0,
					["byteOffset"] = Bytes.Count,
					["byteLength"] = data.Length
				};

				if (target != 0)
				{
					view["target"] = target;
				}

				Bytes.AddRange(data);
				Views.Add(view);

				var accessor = new JsonObject
				{
					["bufferView"] = Views.Count - 1,
					["componentType"] = componentType,
					["count"] = count,
					["type"] = type
				};

				if (bounds is { } range)
				{
					accessor["min"] = Floats(range.Min);
					accessor["max"] = Floats(range.Max);
				}

				Accessors.Add(accessor);

				return Accessors.Count - 1;
			}
		}
	}
}
