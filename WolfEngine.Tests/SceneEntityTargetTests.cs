using System.Numerics;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Gameplay;
using WolfEngine.Serialization;

namespace WolfEngine.Tests;

/// <summary>
/// Cross-scene entity references as a standalone game sees them: cooked cells register their targets, references
/// resolve only while the target is loaded, and the cooked target table describes every target without loading it.
/// </summary>
[TestFixture]
public sealed class SceneEntityTargetTests
{
	private static readonly string TargetTypeId = typeof(SceneEntityTarget).AssemblyQualifiedName!;
	private static readonly string DoorTypeId = "test:door";

	[OneTimeSetUp]
	public void RegisterSerializers()
	{
		SerializedTypeRegistry.EnsureRegistered(typeof(World).Assembly);
		SerializedTypeRegistry.EnsureRegistered(typeof(Camera).Assembly);
		SerializedTypeRegistry.EnsureRegistered(typeof(SceneEntityTargetTests).Assembly);
	}

	[Test]
	public void Target_ResolvesAfterItsCellLoads_AndReportsNotLoadedAfterTheCellUnloads()
	{
		var sceneId = Guid.NewGuid();
		var cellId = Guid.NewGuid();
		var targetId = Guid.NewGuid();
		var cooker = CreateCooker();
		var cell = cooker.CookSceneCell(cellId, new SceneCellDocument
		{
			Entities = [CreateTarget(targetId, "Exit", Matrix4x4.Identity)]
		});
		var reference = new SceneEntityRef(sceneId, targetId);
		var world = new World(WorldTag.Game);

		Assert.That(reference.TryResolve(world, out _), Is.False, "Nothing is loaded yet.");

		CookedSceneCell.Instantiate(world, [CookedSceneCell.Read(cell, cellId)], sceneId);

		Assert.That(reference.TryResolve(world, out var exit), Is.True);
		Assert.That(world.GetComponent<NameComponent>(exit).Name, Is.EqualTo("Exit"));
		Assert.That(world.GetComponent<SceneEntityTarget>(exit).Id, Is.EqualTo(targetId));

		// Unloading a cell destroys its entities and forgets its targets.
		world.DestroyEntity(exit);
		Assert.That(world.SceneTargets.RemoveCell(cellId), Is.EqualTo(1));

		Assert.That(reference.TryResolve(world, out _), Is.False);
		Assert.That(world.SceneTargets.Count, Is.Zero);
	}

	[Test]
	public void Target_FromAnotherScene_DoesNotResolve()
	{
		var sceneId = Guid.NewGuid();
		var targetId = Guid.NewGuid();
		var world = new World(WorldTag.Game);
		CookedSceneCell.Instantiate(
			world,
			[CookedSceneCell.Read(CreateCooker().CookSceneCell(Guid.NewGuid(), new SceneCellDocument
			{
				Entities = [CreateTarget(targetId, "Exit", Matrix4x4.Identity)]
			}))],
			sceneId);

		Assert.That(new SceneEntityRef(Guid.NewGuid(), targetId).TryResolve(world, out _), Is.False);
		Assert.That(new SceneEntityRef(sceneId, targetId).TryResolve(world, out _), Is.True);
	}

	[Test]
	public void DestroyedTarget_StopsResolving()
	{
		var (world, reference, target) = LoadSingleTarget();

		world.DestroyEntity(target);

		Assert.That(reference.TryResolve(world, out _), Is.False);
		Assert.That(world.SceneTargets.Count, Is.Zero, "The lookup drops the stale entry.");
	}

	[Test]
	public void TargetThatLosesItsComponent_StopsResolving()
	{
		var (world, reference, target) = LoadSingleTarget();

		world.RemoveComponent<SceneEntityTarget>(target);

		Assert.That(reference.TryResolve(world, out _), Is.False);
	}

	[Test]
	public void Index_RefusesASecondLiveTargetWithTheSameId()
	{
		var (world, reference, _) = LoadSingleTarget();
		var copy = world.CreateEntity("Copy");
		world.AddComponent(copy, new SceneEntityTarget
		{
			Id = reference.Target
		});

		Assert.Throws<InvalidOperationException>(() => world.SceneTargets.Add(reference.Target, copy, Guid.Empty, Guid.Empty));
	}

	[Test]
	public void Cooker_WritesTheEntityIdIntoTheTarget_WhateverTheAuthoredDataSays()
	{
		var targetId = Guid.NewGuid();
		var stale = Guid.NewGuid();
		var document = CreateTarget(targetId, "Exit", Matrix4x4.Identity);
		document.Components[0].Data = JsonSerializer.SerializeToElement(new Dictionary<string, string>
		{
			[nameof(SceneEntityTarget.Id)] = stale.ToString("D")
		});
		var cell = CookedSceneCell.Read(CreateCooker().CookSceneCell(Guid.NewGuid(), new SceneCellDocument
		{
			Entities = [document]
		}));

		var component = cell.Entities[0].Components[0];
		var reader = new BinaryAssetReader(component.Data.Span);
		var value = (SceneEntityTarget)component.Type.ReadBoxed(ref reader);

		Assert.That(value.Id, Is.EqualTo(targetId));
	}

	[Test]
	public void SceneEntityRefField_SurvivesCooking()
	{
		var sceneId = Guid.NewGuid();
		var targetId = Guid.NewGuid();
		var cell = CreateCooker().CookSceneCell(Guid.NewGuid(), new SceneCellDocument
		{
			Entities =
			[
				new EntityDocument
				{
					EntityId = Guid.NewGuid(),
					HasName = true,
					Name = "Door",
					Components =
					[
						new ComponentDocument
						{
							TypeId = DoorTypeId,
							Data = JsonSerializer.SerializeToElement(
								new SceneEntityRefTestDoor
								{
									Exit = new SceneEntityRef(sceneId, targetId)
								},
								AssetJson.SerializerOptions)
						}
					]
				}
			]
		});
		var world = new World(WorldTag.Game);

		CookedSceneCell.Instantiate(world, [CookedSceneCell.Read(cell)]);

		var door = FindByName(world, "Door");
		Assert.That(world.GetComponent<SceneEntityRefTestDoor>(door).Exit, Is.EqualTo(new SceneEntityRef(sceneId, targetId)));
	}

	[Test]
	public void CookedTargetTable_ListsEveryMarkedEntityWithItsCellAndWorldTransform()
	{
		var sceneId = Guid.NewGuid();
		var globalCellId = Guid.NewGuid();
		var spatialCellId = Guid.NewGuid();
		var parentId = Guid.NewGuid();
		var nestedTargetId = Guid.NewGuid();
		var rootTargetId = Guid.NewGuid();
		var turn = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2.0f);
		var global = new List<EntityDocument>
		{
			new()
			{
				EntityId = parentId,
				HasName = true,
				Name = "Gatehouse",
				LocalTransform = Matrix4x4.CreateFromQuaternion(turn) * Matrix4x4.CreateTranslation(10.0f, 0.0f, 0.0f)
			},
			CreateTarget(rootTargetId, "Overworld Exit", Matrix4x4.CreateTranslation(1.0f, 2.0f, 3.0f)),
			new()
			{
				EntityId = Guid.NewGuid(),
				HasName = true,
				Name = "Unmarked"
			}
		};
		var nested = CreateTarget(nestedTargetId, "Gate Marker", Matrix4x4.CreateTranslation(0.0f, 0.0f, 5.0f));
		nested.ParentEntityId = parentId;
		var manifest = new SceneManifestDocument
		{
			GlobalCellId = globalCellId,
			SpatialCellSizeMeters = 200.0f,
			SpatialCells =
			[
				new SceneSpatialCellDocument
				{
					X = 2,
					Y = -1,
					CellId = spatialCellId
				}
			]
		};

		var cooked = ContentCooker.CookSceneManifest(
			sceneId,
			manifest,
			[
				new SceneCellEntities(globalCellId, global),
				new SceneCellEntities(spatialCellId, [nested])
			]);
		var directory = new CookedSceneEntityTargetDirectory(id => id == sceneId ? cooked : null);
		var scene = new AssetRef<SceneAsset>
		{
			NodeId = sceneId
		};

		var targets = directory.GetTargets(scene);
		Assert.That(targets.Select(target => target.EntityId), Is.EquivalentTo(new[] { rootTargetId, nestedTargetId }));
		Assert.That(directory.TryGetTarget(new SceneEntityRef(sceneId, nestedTargetId), out var gate), Is.True);
		Assert.That(directory.TryGetTarget(new SceneEntityRef(sceneId, rootTargetId), out var exit), Is.True);
		Assert.Multiple(() =>
		{
			Assert.That(exit.Name, Is.EqualTo("Overworld Exit"));
			Assert.That(exit.CellId, Is.EqualTo(globalCellId));
			Assert.That(exit.Position, Is.EqualTo(new Vector3(1.0f, 2.0f, 3.0f)));
			Assert.That(gate.Name, Is.EqualTo("Gate Marker"));
			Assert.That(gate.CellId, Is.EqualTo(spatialCellId), "A target in a spatial cell names that cell.");
			Assert.That(Vector3.Distance(gate.Position, new Vector3(15.0f, 0.0f, 0.0f)), Is.LessThan(1e-4f), "The parent in another cell moves it.");
			Assert.That(MathF.Abs(Quaternion.Dot(gate.Rotation, turn)), Is.GreaterThan(0.9999f));
			Assert.That(gate.SceneId, Is.EqualTo(sceneId));
		});

		var roundTripped = JsonSerializer.Deserialize(cooked, EngineJsonContext.Default.SceneManifestDocument)!;
		Assert.That(roundTripped.SpatialCells[0].X, Is.EqualTo(2), "Cooking keeps the cell coordinates.");
		Assert.That(roundTripped.SpatialCells[0].Y, Is.EqualTo(-1));
		Assert.That(roundTripped.SpatialCellSizeMeters, Is.EqualTo(200.0f), "Cooking keeps the cell grid.");
		Assert.That(directory.GetTargets(new AssetRef<SceneAsset> { NodeId = Guid.NewGuid() }), Is.Empty);
	}

	[Test]
	public void SpatialCellBounds_SpanOneCellSizeFromTheCoordinatesTimesTheSize()
	{
		var (min, max) = SceneManifestDocument.GetSpatialCellBounds(2, -1, 200.0f);

		Assert.Multiple(() =>
		{
			Assert.That(min, Is.EqualTo(new Vector2(400.0f, -200.0f)));
			Assert.That(max, Is.EqualTo(new Vector2(600.0f, 0.0f)));
		});
	}

	[Test]
	public void TargetTable_RecognisesTheComponentByTypeName_InAnyVersionOfTheAssembly()
	{
		Assert.That(SceneEntityTargetTable.IsTargetComponent(new ComponentDocument
		{
			TypeId = "WolfEngine.ECS.SceneEntityTarget, WolfEngine.ECS, Version=2.0.0.0, Culture=neutral, PublicKeyToken=null"
		}), Is.True);
		Assert.That(SceneEntityTargetTable.IsTargetComponent(new ComponentDocument
		{
			TypeId = "WolfEngine.ECS.SceneEntityTargetIndex, WolfEngine.ECS"
		}), Is.False);
	}

	private static (World World, SceneEntityRef Reference, Entity Target) LoadSingleTarget()
	{
		var sceneId = Guid.NewGuid();
		var targetId = Guid.NewGuid();
		var world = new World(WorldTag.Game);
		CookedSceneCell.Instantiate(
			world,
			[CookedSceneCell.Read(CreateCooker().CookSceneCell(Guid.NewGuid(), new SceneCellDocument
			{
				Entities = [CreateTarget(targetId, "Exit", Matrix4x4.Identity)]
			}))],
			sceneId);
		var reference = new SceneEntityRef(sceneId, targetId);
		Assert.That(reference.TryResolve(world, out var target), Is.True);

		return (world, reference, target);
	}

	private static ContentCooker CreateCooker()
	{
		return new ContentCooker((typeId, _) =>
		{
			if (typeId == TargetTypeId)
			{
				return typeof(SceneEntityTarget);
			}

			return typeId == DoorTypeId ? typeof(SceneEntityRefTestDoor) : null;
		});
	}

	private static EntityDocument CreateTarget(Guid id, string name, Matrix4x4 transform)
	{
		return new EntityDocument
		{
			EntityId = id,
			HasName = true,
			Name = name,
			LocalTransform = transform,
			Components =
			[
				new ComponentDocument
				{
					TypeId = TargetTypeId,
					Type = TargetTypeId
				}
			]
		};
	}

	private static Entity FindByName(World world, string name)
	{
		var entities = new List<Entity>();
		world.GetAllEntities(entities);

		return entities.Single(entity =>
			world.HasComponent<NameComponent>(entity) &&
			world.GetComponent<NameComponent>(entity).Name == name);
	}
}

public struct SceneEntityRefTestDoor : IEntityComponent
{
	public SceneEntityRef Exit;
}
