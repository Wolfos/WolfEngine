using System.Numerics;
using System.Text.Json;
using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Impostors;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.Editor.UnityImport;
using WolfEngine.Importing;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Tests;

[TestFixture]
[NonParallelizable]
public sealed class ImpostorBakeServiceTests
{
	private const string PrefabPath = "Assets/Trees/Tree.prefab.json";
	private string _root = null!;
	private IEditorProjectService _project = null!;
	private AssetDatabase _database = null!;
	private MaterialAssetStore _materials = null!;
	private ImpostorBakeService _service = null!;
	private Guid _meshId;
	private Guid _materialId;

	[SetUp]
	public void SetUp()
	{
		_root = Path.Combine(Path.GetTempPath(), "WolfImpostorBake-" + Guid.NewGuid());
		Directory.CreateDirectory(Path.Combine(_root, "Assets", "Trees"));
		Directory.CreateDirectory(Path.Combine(_root, "Library"));
		_database = new AssetDatabase();
		_project = Substitute.For<IEditorProjectService>();
		_project.HasOpenProject.Returns(true);
		_project.ProjectRootPath.Returns(_root);
		_project.GetAbsolutePath(Arg.Any<string>()).Returns(call => Path.Combine(_root, call.Arg<string>()));
		_project.GetAbsoluteAssetPath(Arg.Any<Guid>(), Arg.Any<string>()).Returns(call => Path.Combine(_root, call.ArgAt<string>(1)));
		_project.TryGetAsset(Arg.Any<Guid>(), out Arg.Any<AssetDatabaseEntry>())
			.Returns(call =>
			{
				var found = _database.Assets.FirstOrDefault(asset => asset.Id == call.ArgAt<Guid>(0));
				call[1] = found!;
				return found is not null;
			});
		_materials = new MaterialAssetStore();
		_service = new ImpostorBakeService(_project, new AssetMetadataStore(), _materials);

		_meshId = Guid.NewGuid();
		var meshEntry = new AssetDatabaseEntry { Id = _meshId, Type = AssetType.Mesh, Name = "Crown" };
		meshEntry.SetSummary(new MeshAssetSummary { RelativeImportedMeshPath = "Library/crown.mesh.bin" });
		_database.Assets.Add(meshEntry);
		ImportedMeshSerializer.Write(Path.Combine(_root, "Library/crown.mesh.bin"), CreateBox(new Vector3(1.0f, 2.0f, 1.0f)));

		_materialId = Guid.NewGuid();
		_database.Assets.Add(new AssetDatabaseEntry
		{
			Id = _materialId,
			Type = AssetType.Material,
			Name = "Crown",
			RelativeSourcePath = "Assets/Trees/Crown.mat.json",
			RelativeAssetPath = "Assets/Trees/Crown.mat.json"
		});
		_materials.SaveAsset(Path.Combine(_root, "Assets/Trees/Crown.mat.json"), new MaterialAsset
		{
			MaterialType = MaterialAssetType.Opaque,
			BaseColor = new ColorRGBA(0.2f, 0.5f, 0.1f, 1.0f),
			MetallicFactor = 0.0f,
			RoughnessFactor = 0.8f
		});
	}

	[TearDown]
	public void TearDown()
	{
		Directory.Delete(_root, true);
	}

	[Test]
	public void BakePrefabWithoutGroup_AddsAnImpostorLevelAndAGroup()
	{
		var rootId = WritePrefab(withBillboard: false);

		var report = _service.BakePrefab(PrefabPath, SmallOptions());

		var prefab = PrefabAssetFile.Load(Path.Combine(_root, PrefabPath));
		var root = prefab.Entities.Single(entity => entity.EntityId == rootId);
		var group = ReadComponent<LodGroup>(root, "WolfEngine.LodGroup");
		var crown = prefab.Entities.Single(entity => entity.Name == "Crown");
		var impostor = prefab.Entities.Single(entity => entity.EntityId == Guid.Parse(report.ImpostorEntityId));
		var renderer = ReadComponent<JsonElement>(impostor, "WolfEngine.MeshRenderer");
		var material = _materials.LoadAsset(Path.Combine(_root, report.MaterialPath));
		Assert.Multiple(() =>
		{
			Assert.That(report.AddedLevel, Is.True);
			Assert.That(report.Level, Is.EqualTo(1));
			Assert.That(group.ScreenSizes, Is.EqualTo(new[] { 0.5f }));
			Assert.That(ReadComponent<LodGroupMember>(crown, "WolfEngine.LodGroupMember").LastLevel, Is.EqualTo(0));
			Assert.That(ReadComponent<LodGroupMember>(impostor, "WolfEngine.LodGroupMember").FirstLevel, Is.EqualTo(1));
			Assert.That(
				renderer.GetProperty("MeshAsset").GetProperty("NodeId").GetGuid(),
				Is.EqualTo(BuiltInEngineAssets.ImpostorCardMesh.NodeId));
			Assert.That(impostor.LocalTransform!.Value.M11, Is.EqualTo(report.Radius).Within(1e-4f));
			Assert.That(material.MaterialType, Is.EqualTo(MaterialAssetType.Impostor));
			Assert.That(material.GetImpostorShading()?.FramesPerSide, Is.EqualTo(5));
			Assert.That(File.Exists(Path.Combine(_root, "Assets/Trees/Impostors/Tree_Impostor_Albedo.png")), Is.True);
		});
	}

	[Test]
	public void BakeAgain_KeepsEveryIdAndWritesTheSameBytes()
	{
		WritePrefab(withBillboard: false);
		var first = _service.BakePrefab(PrefabPath, SmallOptions());
		var firstFiles = SnapshotFiles();

		var second = _service.BakePrefab(PrefabPath, SmallOptions());

		Assert.That(
			Guid.Parse(first.MaterialId),
			Is.EqualTo(UnityImportIds.Derive("Assets/Trees/Impostors/Tree_Impostor.mat.json", "main")),
			"A new impostor asset's ids derive from its path, as the Unity import's do.");
		Assert.That(second.ImpostorEntityId, Is.EqualTo(first.ImpostorEntityId));
		Assert.That(second.MaterialId, Is.EqualTo(first.MaterialId));
		Assert.That(second.AddedLevel, Is.False, "The second bake should reuse the impostor level, not add another.");
		Assert.That(SnapshotFiles(), Is.EqualTo(firstFiles));
	}

	[Test]
	public void BakeOverAReadOnlyAtlas_FailsWithoutWritingAnything()
	{
		WritePrefab(withBillboard: false);
		_service.BakePrefab(PrefabPath, SmallOptions());
		var albedoPath = Path.Combine(_root, "Assets/Trees/Impostors/Tree_Impostor_Albedo.png");
		File.SetAttributes(albedoPath, File.GetAttributes(albedoPath) | FileAttributes.ReadOnly);
		var before = SnapshotFiles();

		try
		{
			var exception = Assert.Throws<InvalidOperationException>(() => _service.BakePrefab(PrefabPath, new ImpostorBakeOptions
			{
				FramesPerSide = 6,
				AtlasResolution = 128,
				Supersampling = 1
			}));

			Assert.That(exception!.Message, Does.Contain("Tree_Impostor_Albedo.png"));
			Assert.That(SnapshotFiles(), Is.EqualTo(before), "A bake that can't write every file should write none.");
		}
		finally
		{
			File.SetAttributes(albedoPath, File.GetAttributes(albedoPath) & ~FileAttributes.ReadOnly);
		}
	}

	[Test]
	public void BakeOverABillboard_KeepsItsEntityAndLevelAndMovesItToTheBounds()
	{
		WritePrefab(withBillboard: true);
		var billboardId = Guid.Parse("00000000-0000-0000-0000-00000000b111");

		var report = _service.BakePrefab(PrefabPath, new ImpostorBakeOptions
		{
			FramesPerSide = 5,
			AtlasResolution = 80,
			ReplaceEntityId = billboardId
		});

		var prefab = PrefabAssetFile.Load(Path.Combine(_root, PrefabPath));
		var billboard = prefab.Entities.Single(entity => entity.EntityId == billboardId);
		Assert.Multiple(() =>
		{
			Assert.That(report.ImpostorEntityId, Is.EqualTo(billboardId.ToString("D")));
			Assert.That(report.AddedLevel, Is.False);
			Assert.That(report.RendererCount, Is.EqualTo(1), "The billboard itself must not be baked.");
			Assert.That(prefab.Entities, Has.Count.EqualTo(3));
			Assert.That(ReadComponent<LodGroupMember>(billboard, "WolfEngine.LodGroupMember").FirstLevel, Is.EqualTo(1));
			Assert.That(billboard.LocalTransform!.Value.Translation.Y, Is.EqualTo(report.Center[1]).Within(1e-4f));
		});
	}

	[Test]
	public void BakeWithATextureNotYetIndexed_ReadsItFromItsMetadata()
	{
		// A headless import writes textures it defers until an editor compresses them, then bakes in the same run.
		var textureId = Guid.NewGuid();
		var red = new RgbaImage(4, 4, new RgbaPixel(255, 0, 0));
		red.SavePng(Path.Combine(_root, "Assets/Trees/Red.png"));
		var metadata = new AssetSourceMetaFile
		{
			SourceId = Guid.NewGuid(),
			ImporterId = AssetImporterIds.Texture,
			ImporterVersion = AssetImporterVersions.Texture,
			SubAssets =
			[
				new AssetSubAssetManifestEntry
				{
					Key = "main",
					NodeId = textureId,
					Type = AssetType.Texture2D,
					Name = "Red"
				}
			]
		};
		metadata.SetImportSettings(new TextureImportSettings { TextureSemantic = TextureSemantic.BaseColorTransparent });
		new AssetMetadataStore().Save(Path.Combine(_root, "Assets/Trees/Red.png.meta"), metadata);
		var material = _materials.LoadAsset(Path.Combine(_root, "Assets/Trees/Crown.mat.json"));
		material.BaseColor = new ColorRGBA(1.0f, 1.0f, 1.0f, 1.0f);
		material.Textures.Albedo = new AssetRef<Texture> { NodeId = textureId };
		_materials.SaveAsset(Path.Combine(_root, "Assets/Trees/Crown.mat.json"), material);
		WritePrefab(withBillboard: false);

		var report = _service.BakePrefab(PrefabPath, SmallOptions());

		var albedo = RgbaImage.Load(Path.Combine(_root, "Assets/Trees/Impostors/Tree_Impostor_Albedo.png"));
		var covered = Enumerable.Range(0, albedo.Width * albedo.Height)
			.Select(index => albedo[index % albedo.Width, index / albedo.Width])
			.Where(pixel => pixel.A > 128)
			.ToList();
		Assert.Multiple(() =>
		{
			Assert.That(report.Warnings, Is.Empty);
			Assert.That(covered, Is.Not.Empty);
			Assert.That(covered.All(pixel => pixel.R > 200 && pixel.G < 40), Is.True, "The crown should bake red, not the default white.");
		});
	}

	private static ImpostorBakeOptions SmallOptions()
	{
		return new ImpostorBakeOptions
		{
			FramesPerSide = 5,
			AtlasResolution = 80
		};
	}

	private Dictionary<string, string> SnapshotFiles()
	{
		return Directory.EnumerateFiles(Path.Combine(_root, "Assets"), "*", SearchOption.AllDirectories)
			.ToDictionary(
				path => Path.GetRelativePath(_root, path),
				path => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))));
	}

	private Guid WritePrefab(bool withBillboard)
	{
		var rootId = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
		var root = new SavedEntity { EntityId = rootId, HasName = true, Name = "Tree" };
		var crown = new SavedEntity
		{
			EntityId = Guid.Parse("00000000-0000-0000-0000-0000000000c1"),
			ParentEntityId = rootId,
			HasName = true,
			Name = "Crown",
			LocalTransform = Matrix4x4.CreateTranslation(0.0f, 2.0f, 0.0f)
		};
		crown.Components.Add(Component("WolfEngine.MeshRenderer", new
		{
			MeshAsset = new { NodeId = _meshId },
			MaterialAsset = new { NodeId = _materialId }
		}));
		var prefab = new PrefabAssetFile { RootEntityId = rootId, Entities = [root, crown] };
		if (withBillboard)
		{
			root.Components.Add(Component("WolfEngine.LodGroup", new { ScreenSizes = new[] { 0.3f }, BoundsCenter = new { X = 0, Y = 2, Z = 0 }, BoundsRadius = 2.5f }));
			crown.Components.Add(Component("WolfEngine.LodGroupMember", new { FirstLevel = 0, LastLevel = 0 }));
			var billboard = new SavedEntity
			{
				EntityId = Guid.Parse("00000000-0000-0000-0000-00000000b111"),
				ParentEntityId = rootId,
				HasName = true,
				Name = "Impostor"
			};
			billboard.Components.Add(Component("WolfEngine.MeshRenderer", new
			{
				MeshAsset = new { NodeId = _meshId },
				MaterialAsset = new { NodeId = _materialId }
			}));
			billboard.Components.Add(Component("WolfEngine.LodGroupMember", new { FirstLevel = 1, LastLevel = 1 }));
			prefab.Entities.Add(billboard);
		}

		File.WriteAllText(Path.Combine(_root, PrefabPath), JsonSerializer.Serialize(prefab, AssetJson.SerializerOptions));

		return rootId;
	}

	private static SavedComponent Component(string typeName, object data)
	{
		var qualified = $"{typeName}, WolfEngine, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";

		return new SavedComponent
		{
			Type = qualified,
			TypeId = qualified,
			Data = JsonSerializer.SerializeToElement(data)
		};
	}

	private static T ReadComponent<T>(SavedEntity entity, string typeName)
	{
		var component = entity.Components.Single(candidate => candidate.Type.StartsWith(typeName + ",", StringComparison.Ordinal));

		return component.Data.Deserialize<T>(AssetJson.SerializerOptions)!;
	}

	private static ImportedMeshAssetFile CreateBox(Vector3 halfExtents)
	{
		var positions = new List<Vector4>();
		var normals = new List<Vector3>();
		var indices = new List<uint>();
		Vector3[] axes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
		foreach (var normal in axes)
		{
			var tangent = MathF.Abs(normal.Y) > 0.5f ? Vector3.UnitX : Vector3.UnitY;
			var bitangent = Vector3.Cross(normal, tangent);
			var start = (uint)positions.Count;
			foreach (var (u, v) in new[] { (-1.0f, -1.0f), (1.0f, -1.0f), (1.0f, 1.0f), (-1.0f, 1.0f) })
			{
				positions.Add(new Vector4((normal + tangent * u + bitangent * v) * halfExtents, 1.0f));
				normals.Add(normal);
			}

			indices.AddRange([start, start + 1, start + 2, start, start + 2, start + 3]);
		}

		return new ImportedMeshAssetFile
		{
			Vertices = positions.ToArray(),
			Normals = normals.ToArray(),
			Tangents = positions.Select(_ => new Vector4(1.0f, 0.0f, 0.0f, 1.0f)).ToArray(),
			UVs = positions.Select(_ => Vector2.Zero).ToArray(),
			Indices = indices.ToArray()
		};
	}
}
