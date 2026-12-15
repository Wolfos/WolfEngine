using System.Numerics;
using System.Text.Json;
using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.Gameplay;
using WolfEngine.Mathematics;
using WolfEngine.Serialization;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// Cross-scene entity references in the editor: Play mode registers targets the way a cooked game does, duplicates
/// get their own ids, the directory reads targets from authored scenes, and deleting a referenced target warns.
/// </summary>
[TestFixture]
public sealed class SceneEntityTargetEditorTests
{
	private string _projectRoot = null!;

	[OneTimeSetUp]
	public void RegisterSerializers()
	{
		SerializedTypeRegistry.EnsureRegistered(typeof(World).Assembly);
		SerializedTypeRegistry.EnsureRegistered(typeof(Camera).Assembly);
	}

	[SetUp]
	public void SetUp()
	{
		EditorGui.ClearEntitySelection();
		_projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineSceneTargets", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_projectRoot);
	}

	[TearDown]
	public void TearDown()
	{
		EditorGui.ClearEntitySelection();
		if (Directory.Exists(_projectRoot))
		{
			Directory.Delete(_projectRoot, true);
		}
	}

	[Test]
	public void DuplicatingAMarkedEntity_GivesTheCopyANewId()
	{
		var scene = new EditorScene
		{
			AssetId = Guid.NewGuid()
		};
		var exit = scene.World.CreateEntity("Exit", Vector3.Zero, Quaternion.Identity, Vector3.One);
		scene.World.AddComponent(exit, new SceneEntityTarget());
		var exitId = Guid.NewGuid();
		scene.EntityIds[exit] = exitId;
		var authoring = CreateAuthoringService(scene, Substitute.For<IEditorProjectService>());

		var copy = authoring.DuplicateEntity(scene, exit).Value;

		var copyId = scene.EntityIds[copy];
		Assert.That(copyId, Is.Not.EqualTo(exitId));

		var reload = new EditorSceneReloadService(CreateTypeResolver());
		var play = reload.Restore(reload.Capture(scene), WorldTag.Game);
		Assert.That(new SceneEntityRef(scene.AssetId, exitId).TryResolve(play.World, out var playExit), Is.True);
		Assert.That(new SceneEntityRef(scene.AssetId, copyId).TryResolve(play.World, out var playCopy), Is.True);
		Assert.That(playCopy, Is.Not.EqualTo(playExit));
		Assert.That(play.World.GetComponent<SceneEntityTarget>(playExit).Id, Is.EqualTo(exitId));
		Assert.That(play.World.GetComponent<SceneEntityTarget>(playCopy).Id, Is.EqualTo(copyId));
	}

	[Test]
	public void CookedSceneAndPlayMode_ResolveTheSameReferenceToTheSameEntity()
	{
		var sceneId = Guid.NewGuid();
		var globalCellId = Guid.NewGuid();
		var spatialCellId = Guid.NewGuid();
		var coordinates = new Int2(1, 1);
		var scene = new EditorScene
		{
			AssetId = sceneId,
			GlobalCellId = globalCellId
		};
		scene.SpatialCells[coordinates] = new Cell();
		scene.SpatialCellIds[coordinates] = spatialCellId;
		var world = scene.World;
		var gatehouse = world.CreateEntity("Gatehouse", new Vector3(10.0f, 0.0f, 0.0f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f), Vector3.One);
		var marker = world.CreateEntity("Gate Marker", new Vector3(0.0f, 0.0f, 5.0f), Quaternion.Identity, Vector3.One);
		world.SetParent(marker, gatehouse);
		world.AddComponent(marker, new SceneEntityTarget());
		var exit = world.CreateEntity("Overworld Exit", new Vector3(-3.0f, 1.0f, 7.0f), Quaternion.Identity, Vector3.One);
		world.AddComponent(exit, new SceneEntityTarget());
		scene.EntityCellKeys[exit] = SceneCellKey.Spatial(coordinates);
		foreach (var entity in new[] { gatehouse, marker, exit })
		{
			scene.EntityIds[entity] = Guid.NewGuid();
		}

		var reload = new EditorSceneReloadService(CreateTypeResolver());
		var snapshot = reload.Capture(scene);
		var play = reload.Restore(snapshot, WorldTag.Game);
		Assert.That(play.World.SceneId, Is.EqualTo(sceneId), "Play mode's world knows which scene it holds.");
		var cookedCells = new List<SceneCellEntities>
		{
			new(globalCellId, ToDocument(snapshot.GlobalCell).Entities),
			new(spatialCellId, ToDocument(snapshot.SpatialCells[coordinates]).Entities)
		};
		var cooker = new ContentCooker((typeId, _) => Type.GetType(typeId));
		var cookedWorld = new World(WorldTag.Game);
		CookedSceneCell.Instantiate(
			cookedWorld,
			cookedCells
				.Select(cell => CookedSceneCell.Read(
					cooker.CookSceneCell(cell.CellId, new SceneCellDocument { Entities = cell.Entities.ToList() }),
					cell.CellId))
				.ToList(),
			sceneId);

		foreach (var target in new[] { marker, exit })
		{
			var reference = new SceneEntityRef(sceneId, scene.EntityIds[target]);
			Assert.That(reference.TryResolve(cookedWorld, out var cooked), Is.True);
			Assert.That(reference.TryResolve(play.World, out var played), Is.True);
			Assert.That(
				cookedWorld.GetComponent<NameComponent>(cooked).Name,
				Is.EqualTo(play.World.GetComponent<NameComponent>(played).Name));
			Assert.That(cookedWorld.TryGetCurrentWorldMatrix(cooked, out var cookedMatrix), Is.True);
			Assert.That(play.World.TryGetCurrentWorldMatrix(played, out var playedMatrix), Is.True);
			Assert.That(Vector3.Distance(cookedMatrix.Translation, playedMatrix.Translation), Is.LessThan(1e-4f));
			Assert.That(cookedWorld.SceneTargets.TryGetEntry(reference.Target, out var cookedEntry), Is.True);
			Assert.That(play.World.SceneTargets.TryGetEntry(reference.Target, out var playedEntry), Is.True);
			Assert.That(playedEntry.CellId, Is.EqualTo(cookedEntry.CellId));
		}

		// The editor's live table and the cooked table describe the targets the same way.
		var liveTable = EditorSceneEntityTargets.BuildTable(scene);
		var cookedTable = SceneEntityTargetTable.Build(cookedCells);
		Assert.That(liveTable.Select(row => (row.EntityId, row.CellId, row.Name)), Is.EqualTo(cookedTable.Select(row => (row.EntityId, row.CellId, row.Name))));
		for (var i = 0; i < liveTable.Count; i++)
		{
			Assert.That(Vector3.Distance(liveTable[i].Position, cookedTable[i].Position), Is.LessThan(1e-4f));
		}

		Assert.That(cookedTable.Single(row => row.Name == "Overworld Exit").CellId, Is.EqualTo(spatialCellId));
	}

	[Test]
	public void Directory_ReadsTargetsFromAuthoredScenes_AndValidationListsMissingTargets()
	{
		var project = CreateProject(out var town, out var gateId, out _);
		var directory = new EditorSceneEntityTargetDirectory(project);

		var targets = directory.GetTargets(new AssetRef<SceneAsset> { NodeId = town.SceneId });

		Assert.That(targets, Has.Count.EqualTo(1));
		Assert.That(targets[0].EntityId, Is.EqualTo(gateId));
		Assert.That(targets[0].Name, Is.EqualTo("Town Gate"));
		Assert.That(targets[0].CellId, Is.EqualTo(town.CellId));
		Assert.That(targets[0].Position, Is.EqualTo(new Vector3(4.0f, 0.0f, 2.0f)));
		Assert.That(directory.GetAllTargets().Select(entry => entry.Scene.Name), Is.EqualTo(new[] { "Town" }));

		var references = SceneEntityReferenceScanner.FindAll(project);
		Assert.That(references.Select(reference => reference.Path), Is.EquivalentTo(new[] { "SceneEntityRefEditorTestDoor.Exit", "SceneEntityRefEditorTestDoor.Broken" }));

		var missing = SceneEntityReferenceScanner.FindMissingTargets(project, directory);
		Assert.That(missing, Has.Count.EqualTo(1));
		Assert.That(missing[0].Reference.Path, Is.EqualTo("SceneEntityRefEditorTestDoor.Broken"));
		Assert.That(missing[0].Reference.OwnerName, Is.EqualTo("Door"));
	}

	[Test]
	public void DeletingOrUnmarkingAReferencedTarget_Warns()
	{
		var project = CreateProject(out var town, out var gateId, out _);
		var guard = new SceneEntityTargetGuard(project);
		var scene = new EditorScene
		{
			AssetId = town.SceneId
		};
		var gate = scene.World.CreateEntity("Town Gate", Vector3.Zero, Quaternion.Identity, Vector3.One);
		scene.World.AddComponent(gate, new SceneEntityTarget());
		scene.EntityIds[gate] = gateId;
		var unreferenced = scene.World.CreateEntity("Well", Vector3.Zero, Quaternion.Identity, Vector3.One);
		scene.World.AddComponent(unreferenced, new SceneEntityTarget());
		scene.EntityIds[unreferenced] = Guid.NewGuid();

		guard.CheckRemoveComponent(scene, gate, typeof(SceneEntityTarget));
		Assert.That(guard.LastWarnings, Has.Count.EqualTo(1));
		Assert.That(guard.LastWarnings[0], Does.Contain("Door"));

		guard.CheckRemoveComponent(scene, gate, typeof(Camera));
		Assert.That(guard.LastWarnings, Is.Empty, "Only removing the target component breaks references.");

		guard.CheckDelete(scene, [unreferenced]);
		Assert.That(guard.LastWarnings, Is.Empty);

		var authoring = CreateAuthoringService(scene, project, guard);
		Assert.That(authoring.DeleteEntities(scene, [gate]).Succeeded, Is.True, "The warning doesn't block the delete.");
		Assert.That(guard.LastWarnings, Has.Count.EqualTo(1));
		Assert.That(guard.LastWarnings[0], Does.Contain("Town Gate").And.Contain("Door"));
	}

	private IEditorProjectService CreateProject(out (Guid SceneId, Guid CellId) town, out Guid gateId, out (Guid SceneId, Guid CellId) dungeon)
	{
		town = (Guid.NewGuid(), Guid.NewGuid());
		dungeon = (Guid.NewGuid(), Guid.NewGuid());
		gateId = Guid.NewGuid();
		var entries = new List<AssetDatabaseEntry>();
		var targetTypeId = typeof(SceneEntityTarget).AssemblyQualifiedName!;
		var doorTypeId = typeof(SceneEntityRefEditorTestDoor).AssemblyQualifiedName!;
		WriteScene(entries, "Town", town.SceneId, town.CellId, new SavedEntity
		{
			EntityId = gateId,
			HasName = true,
			Name = "Town Gate",
			LocalTransform = Matrix4x4.CreateTranslation(4.0f, 0.0f, 2.0f),
			Components =
			[
				new SavedComponent
				{
					Type = targetTypeId,
					TypeId = targetTypeId,
					Data = JsonSerializer.SerializeToElement(new SceneEntityTarget(), AssetJson.SerializerOptions)
				}
			]
		});
		WriteScene(entries, "Dungeon", dungeon.SceneId, dungeon.CellId, new SavedEntity
		{
			EntityId = Guid.NewGuid(),
			HasName = true,
			Name = "Door",
			Components =
			[
				new SavedComponent
				{
					Type = doorTypeId,
					TypeId = doorTypeId,
					Data = JsonSerializer.SerializeToElement(
						new SceneEntityRefEditorTestDoor
						{
							Exit = new SceneEntityRef(town.SceneId, gateId),
							Broken = new SceneEntityRef(town.SceneId, Guid.NewGuid())
						},
						AssetJson.SerializerOptions)
				}
			]
		});

		var database = new AssetDatabase
		{
			Assets = entries
		};
		var root = _projectRoot;
		var project = Substitute.For<IEditorProjectService>();
		project.HasOpenProject.Returns(true);
		project.ProjectRootPath.Returns(root);
		project.CurrentAssetCatalog.Returns(_ => new AssetCatalog([new DirectoryAssetMount("project", "Project", root, false, database)]));
		project.TryGetAsset(Arg.Any<Guid>(), out Arg.Any<AssetDatabaseEntry>())
			.Returns(call =>
			{
				var entry = entries.FirstOrDefault(candidate => candidate.Id == call.ArgAt<Guid>(0));
				call[1] = entry;
				return entry is not null;
			});
		project.GetAbsoluteAssetPath(Arg.Any<Guid>(), Arg.Any<string>())
			.Returns(call => Path.Combine(root, call.ArgAt<string>(1)));

		return project;
	}

	private void WriteScene(List<AssetDatabaseEntry> entries, string name, Guid sceneId, Guid cellId, SavedEntity entity)
	{
		var folder = $"Assets/Scenes/{name}";
		Directory.CreateDirectory(Path.Combine(_projectRoot, folder));
		var scenePath = $"{folder}/{name}{EditorSceneAssetFile.FileExtension}";
		var cellPath = $"{folder}/global{Cell.FileExtension}";
		File.WriteAllText(
			Path.Combine(_projectRoot, scenePath),
			JsonSerializer.Serialize(new EditorSceneAssetFile { GlobalCellId = cellId }, AssetJson.SerializerOptions));
		File.WriteAllText(
			Path.Combine(_projectRoot, cellPath),
			JsonSerializer.Serialize(new Cell { Entities = [entity] }, AssetJson.SerializerOptions));
		entries.Add(new AssetDatabaseEntry
		{
			Id = sceneId,
			Type = AssetType.Scene,
			Name = name,
			RelativeSourcePath = scenePath,
			RelativeAssetPath = scenePath
		});
		entries.Add(new AssetDatabaseEntry
		{
			Id = cellId,
			Type = AssetType.SceneCell,
			Name = $"{name} Global Cell",
			RelativeSourcePath = cellPath,
			RelativeAssetPath = cellPath
		});
	}

	private static SceneCellDocument ToDocument(Cell cell)
	{
		var json = JsonSerializer.Serialize(cell, AssetJson.SerializerOptions);

		return JsonSerializer.Deserialize<SceneCellDocument>(json, AssetJson.SerializerOptions)!;
	}

	private static SceneAuthoringService CreateAuthoringService(
		EditorScene scene,
		IEditorProjectService project,
		ISceneEntityTargetGuard? guard = null)
	{
		var workspace = Substitute.For<IEditorSceneWorkspace>();
		workspace.CurrentScene.Returns(_ => scene);
		var snapshots = new EditorSceneSnapshotService(CreateTypeResolver());
		var interaction = new EditorInteractionState();
		var history = new EditorUndoRedoService(
			workspace,
			interaction,
			snapshots,
			Substitute.For<IEditorAssetSnapshotService>(),
			Substitute.For<ITerrainAssetPersistenceService>(),
			Substitute.For<IEditorPlaySession>());

		return new SceneAuthoringService(
			snapshots,
			history,
			interaction,
			project,
			Substitute.For<IProjectAssetPipelineService>(),
			guard);
	}

	private static IProjectTypeResolver CreateTypeResolver()
	{
		var resolver = Substitute.For<IProjectTypeResolver>();
		resolver.GetTypeName(Arg.Any<Type>()).Returns(call => call.Arg<Type>().AssemblyQualifiedName);
		resolver.GetStableTypeId(Arg.Any<Type>()).Returns(call => call.Arg<Type>().AssemblyQualifiedName);
		resolver.TryResolveType(Arg.Any<string>(), out Arg.Any<Type>())
			.Returns(call =>
			{
				var type = Type.GetType(call.ArgAt<string>(0));
				call[1] = type;
				return type is not null;
			});
		resolver.TryResolveStableTypeId(Arg.Any<string>(), out Arg.Any<Type>())
			.Returns(call =>
			{
				var type = Type.GetType(call.ArgAt<string>(0));
				call[1] = type;
				return type is not null;
			});

		return resolver;
	}
}

public struct SceneEntityRefEditorTestDoor : IEntityComponent
{
	public SceneEntityRef Exit;
	public SceneEntityRef Broken;
}
