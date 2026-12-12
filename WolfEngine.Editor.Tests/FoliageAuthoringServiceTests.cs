using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.Importing;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed partial class FoliageAuthoringServiceTests
{
	[Test]
	public void Paint_ReachesTargetDensityInsideTheBrushOnTheTerrainSurface()
	{
		using var fixture = new Fixture();
		var foliage = fixture.Foliage;
		var center = new Vector2(16.0f, -12.0f);
		var settings = new FoliageBrushSettings
		{
			RadiusMeters = 10.0f,
			Density = 10.0f,
			MinimumSpacingMeters = 0.0f,
			MinScale = 1.5f,
			MaxScale = 1.5f,
			RandomYaw = false
		};

		var result = fixture.Stamp(center, settings, [new(fixture.Beech)]);
		var surface = TerrainRuntimeRegistry.GetOrCreateRuntime(fixture.Scene.World, fixture.TerrainEntity);

		Assert.That(result.Added, Is.InRange(31, 32));
		Assert.That(foliage.InstanceCount, Is.EqualTo(result.Added));
		Assert.That(result.Tiles, Is.EqualTo(new[] { TerrainTileCoordinate.Origin }));
		foreach (var instance in Instances(foliage))
		{
			var point = new Vector2(instance.Position.X, instance.Position.Z);
			Assert.That(Vector2.Distance(point, center), Is.LessThanOrEqualTo(settings.RadiusMeters + 0.001f));
			Assert.That(surface.TrySampleSurface(Matrix4x4.Identity, instance.Position, out var surfacePoint, out _), Is.True);
			Assert.That(instance.Position.Y, Is.EqualTo(surfacePoint.Y).Within(0.001f));
			Assert.That(instance.HeightScale, Is.EqualTo(1.5f));
			Assert.That(instance.WidthScale, Is.EqualTo(1.5f));
			Assert.That(instance.Rotation, Is.EqualTo(Quaternion.Identity));
		}
	}

	[Test]
	public void Paint_RespectsSpacingAcrossCellBoundariesAndBetweenNewInstances()
	{
		using var fixture = new Fixture();
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.CellSizeMeters = 4.0f;
		foliage.SetInstances(fixture.Layout, [Placed(-0.2f, 0.0f, 0), Placed(5.0f, 0.1f, 0)]);
		var settings = new FoliageBrushSettings { RadiusMeters = 10.0f, Density = 30.0f, MinimumSpacingMeters = 1.75f };

		var result = fixture.Stamp(Vector2.Zero, settings, [new(fixture.Fern)]);
		var positions = Instances(foliage).Select(instance => new Vector2(instance.Position.X, instance.Position.Z)).ToArray();

		Assert.That(result.Added, Is.GreaterThan(30));
		AssertSpacing(positions, settings.MinimumSpacingMeters);
	}

	[Test]
	public void Erase_UsesEnabledTypesInsideTheBrushAndErasesAllWithNoEnabledTypes()
	{
		using var fixture = new Fixture();
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.AddType(fixture.Fern);
		foliage.SetInstances(fixture.Layout, [Placed(-2.0f, 0.0f, 0), Placed(1.0f, 0.0f, 1), Placed(9.0f, 0.0f, 0)]);
		var settings = new FoliageBrushSettings { RadiusMeters = 4.0f };

		var filtered = fixture.Stamp(Vector2.Zero, settings, [new(fixture.Beech), new(fixture.Fern, Enabled: false)], erase: true);

		// The three share one cell, which is packed again across its new bounds, so survivors may move by a fraction of a millimetre.
		Assert.That(filtered.Removed, Is.EqualTo(1));
		AssertInstances(foliage, [Placed(1.0f, 0.0f, 1), Placed(9.0f, 0.0f, 0)]);

		var all = fixture.Stamp(Vector2.Zero, settings, [new(fixture.Beech, Enabled: false)], erase: true);

		Assert.That(all.Removed, Is.EqualTo(1));
		AssertInstances(foliage, [Placed(9.0f, 0.0f, 0)]);
	}

	[Test]
	public void UndoRedo_OneEntryRestoresPackedCellsAndTypeListAcrossMultipleStamps()
	{
		using var fixture = new Fixture();
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.SetInstances(fixture.Layout, [Placed(2.0f, 0.0f, 0), Placed(12.0f, 3.0f, 0), Placed(-24.0f, 0.0f, 0)]);
		var before = Pack(foliage);
		var settings = new FoliageBrushSettings { RadiusMeters = 6.0f, Density = 12.0f };

		Assert.That(fixture.Authoring.BeginStroke(fixture.Scene, fixture.TerrainEntity, settings, [new(fixture.Fern)], seed: 33), Is.True);
		fixture.Authoring.AppendStamp(Vector2.Zero, new(false));
		fixture.Authoring.AppendStamp(new Vector2(9.0f, 0.0f), new(false));
		Assert.That(fixture.Authoring.EndStroke(), Is.True);
		var after = Pack(foliage);

		Assert.That(foliage.Types, Is.EqualTo(new[] { fixture.Beech, fixture.Fern }));
		Assert.That(after, Is.Not.EqualTo(before));
		Assert.That(fixture.History.Undo(), Is.True);
		Assert.That(fixture.History.CanUndo, Is.False);
		Assert.That(Pack(foliage), Is.EqualTo(before));
		Assert.That(fixture.History.Redo(), Is.True);
		Assert.That(Pack(foliage), Is.EqualTo(after));
	}

	[Test]
	public void FirstPaint_SavesTheTilesFoliageFileAndTheTypeListAndUndoEmptiesThem()
	{
		using var fixture = new Fixture();
		var settings = new FoliageBrushSettings { RadiusMeters = 8.0f, Density = 10.0f };
		var foliagePath = TerrainFoliageSerializer.GetFoliagePath(fixture.TerrainPath, TerrainTileCoordinate.Origin);

		var empty = fixture.Stamp(Vector2.Zero, settings, [], erase: true);
		Assert.That(empty, Is.EqualTo(default(FoliageStampResult)));
		Assert.That(fixture.History.CanUndo, Is.False);

		var paint = fixture.Stamp(Vector2.Zero, settings, [new(fixture.Beech)]);
		var after = Pack(fixture.Foliage);

		Assert.That(paint.Added, Is.GreaterThan(0));
		Assert.That(fixture.InteractionState.IsSceneDirty, Is.True);
		Assert.That(File.Exists(foliagePath), Is.False, "nothing is written before the scene is saved");

		fixture.Workspace.SaveCurrentScene();
		Assert.That(File.Exists(foliagePath), Is.True);
		Assert.That(TerrainAssetSerializer.ReadHeader(fixture.TerrainPath).FoliageTypeIds, Is.EqualTo(new[] { fixture.Beech.NodeId }));
		Assert.That(Pack(TerrainAssetSerializer.Read(fixture.TerrainPath, "Hills").Foliage), Is.EqualTo(after));

		Assert.That(fixture.History.Undo(), Is.True);
		Assert.That(fixture.Foliage.IsEmpty, Is.True);
		fixture.Workspace.SaveCurrentScene();
		Assert.That(File.Exists(foliagePath), Is.False);
		Assert.That(TerrainAssetSerializer.ReadHeader(fixture.TerrainPath).FoliageTypeIds, Is.Empty);

		Assert.That(fixture.History.Redo(), Is.True);
		fixture.Workspace.SaveCurrentScene();
		Assert.That(Pack(TerrainAssetSerializer.Read(fixture.TerrainPath, "Hills").Foliage), Is.EqualTo(after));
	}

	[Test]
	public void Stroke_AcrossATileEdgeWritesBothTilesAndOneUndoRestoresBoth()
	{
		using var fixture = new Fixture(TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0));
		var foliage = fixture.Foliage;
		var settings = new FoliageBrushSettings { RadiusMeters = 8.0f, Density = 40.0f, MinimumSpacingMeters = 1.0f };
		var edge = new Vector2(32.0f, 4.0f);

		var result = fixture.Stamp(edge, settings, [new(fixture.Beech)]);

		Assert.That(result.Tiles, Is.EqualTo(new[] { TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0) }));
		Assert.That(foliage.Tiles.Select(tile => tile.Coordinate), Is.EqualTo(result.Tiles));
		foreach (var tile in foliage.Tiles)
		{
			foreach (var cell in tile.Cells)
			{
				for (var i = 0; i < cell.InstanceCount; i++)
				{
					var position = cell.GetInstance(i).Position;
					Assert.That(foliage.ResolveTile(fixture.Layout, new Vector2(position.X, position.Z)), Is.EqualTo(tile.Coordinate));
				}
			}
		}

		AssertSpacing(Instances(foliage).Select(instance => new Vector2(instance.Position.X, instance.Position.Z)).ToArray(), settings.MinimumSpacingMeters);

		fixture.Workspace.SaveCurrentScene();
		Assert.That(File.Exists(TerrainFoliageSerializer.GetFoliagePath(fixture.TerrainPath, TerrainTileCoordinate.Origin)), Is.True);
		Assert.That(File.Exists(TerrainFoliageSerializer.GetFoliagePath(fixture.TerrainPath, new TerrainTileCoordinate(1, 0))), Is.True);

		var erased = fixture.Stamp(edge, settings with { RadiusMeters = 3.0f }, [], erase: true);
		Assert.That(erased.Removed, Is.GreaterThan(0));
		Assert.That(erased.Tiles, Is.EqualTo(new[] { TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0) }));

		Assert.That(fixture.History.Undo(), Is.True);
		Assert.That(fixture.History.Undo(), Is.True);
		Assert.That(foliage.Tiles, Is.Empty);
		fixture.Workspace.SaveCurrentScene();
		Assert.That(Directory.GetFiles(TerrainAssetSerializer.GetTilesDirectory(fixture.TerrainPath), "*.foliage"), Is.Empty);
	}

	[Test]
	public void Stroke_AcrossTheEdgeOfAnAddedTileOnSlopedGroundPutsEveryInstanceOnTheSurface()
	{
		using var fixture = new Fixture(TerrainTileCoordinate.Origin);
		fixture.SetSlopedHeightmaps();

		// Paint once before the tile exists, so the surface was sampled before the tile tool added a neighbour to it.
		fixture.Stamp(new Vector2(-20.0f, 0.0f), new FoliageBrushSettings { RadiusMeters = 2.0f, Density = 40.0f }, [new(fixture.Beech)]);
		Assert.That(
			fixture.CreateTileAuthoring().AddTile(fixture.Scene, fixture.TerrainEntity, new TerrainTileCoordinate(1, 0)),
			Is.EqualTo(TerrainTileEditStatus.Done));
		var settings = new FoliageBrushSettings { RadiusMeters = 8.0f, Density = 40.0f, MinimumSpacingMeters = 1.0f };

		var result = fixture.Stamp(new Vector2(32.0f, 4.0f), settings, [new(fixture.Beech)]);

		Assert.That(result.Added, Is.GreaterThan(20));
		Assert.That(fixture.Authoring.SnapToTerrain(fixture.Scene, fixture.TerrainEntity), Is.Zero, "a painted instance stands on the surface");
	}

	[Test]
	public void RemoveTileFoliage_RemovesOnlyThatTileAndUndoPutsItBack()
	{
		using var fixture = new Fixture(TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0));
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.SetInstances(fixture.Layout, [Placed(0.0f, 0.0f, 0), Placed(40.0f, 0.0f, 0), Placed(50.0f, 3.0f, 0)]);
		var before = Pack(foliage);

		var edit = fixture.Authoring.RemoveTileFoliage(fixture.TerrainAssetId, new TerrainTileCoordinate(1, 0));

		Assert.That(edit, Is.Not.Null);
		Assert.That(foliage.Tiles.Select(tile => tile.Coordinate), Is.EqualTo(new[] { TerrainTileCoordinate.Origin }));
		Assert.That(fixture.Authoring.RemoveTileFoliage(fixture.TerrainAssetId, new TerrainTileCoordinate(1, 0)), Is.Null);

		fixture.History.BeginCapture(edit!.Description);
		fixture.History.CommitCapture(edit);
		Assert.That(fixture.History.Undo(), Is.True);
		Assert.That(Pack(foliage), Is.EqualTo(before));
	}

	[Test]
	public void RemoveTile_DeletesItsFoliageFileAndOneUndoBringsTileAndFoliageBack()
	{
		using var fixture = new Fixture(TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0));
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		var removed = new TerrainTileCoordinate(1, 0);
		foliage.SetInstances(fixture.Layout, [Placed(0.0f, 0.0f, 0), Placed(40.0f, 0.0f, 0), Placed(50.0f, 3.0f, 0)]);
		fixture.FoliageAssets.MarkAllDirty(fixture.TerrainAssetId, fixture.TerrainAsset);
		fixture.Workspace.SaveCurrentScene();
		var removedPath = TerrainFoliageSerializer.GetFoliagePath(fixture.TerrainPath, removed);
		Assert.That(File.Exists(removedPath), Is.True);
		var before = Pack(foliage);
		var tiles = fixture.CreateTileAuthoring();

		Assert.That(tiles.RemoveTile(fixture.Scene, fixture.TerrainEntity, removed), Is.EqualTo(TerrainTileEditStatus.Done));
		Assert.That(foliage.TryGetTile(removed, out _), Is.False);
		fixture.Workspace.SaveCurrentScene();
		Assert.That(File.Exists(removedPath), Is.False, "Removing a tile deletes its foliage file.");
		Assert.That(File.Exists(TerrainFoliageSerializer.GetFoliagePath(fixture.TerrainPath, TerrainTileCoordinate.Origin)), Is.True);

		Assert.That(fixture.History.Undo(), Is.True);
		Assert.That(fixture.TerrainAsset.ContainsTile(removed), Is.True);
		Assert.That(Pack(foliage), Is.EqualTo(before));
		Assert.That(fixture.History.CanUndo, Is.False, "The tile and its foliage are one undo step.");
		fixture.Workspace.SaveCurrentScene();
		var loaded = TerrainAssetSerializer.Read(fixture.TerrainPath, "Hills");
		Assert.That(loaded.Foliage.InstanceCount, Is.EqualTo(3));
		Assert.That(loaded.Foliage.TryGetTile(removed, out var loadedTile), Is.True);
		Assert.That(loadedTile.InstanceCount, Is.EqualTo(2));
	}

	[Test]
	public void Sculpt_AcrossATileEdgeMovesEachInstanceOnceInOneUndoStep()
	{
		using var fixture = new Fixture(TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0));
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);

		// Tiles are 64 m, so their shared edge is at X = 32: one instance on it, one each side of it.
		foliage.SetInstances(fixture.Layout, [Placed(31.0f, 0.5f, 0), Placed(32.0f, 0.0f, 0), Placed(33.0f, -0.5f, 0)]);
		Assert.That(
			foliage.Tiles.Select(tile => tile.InstanceCount),
			Is.EqualTo(new[] { 1, 2 }),
			"The instance on the edge belongs to the tile with the larger coordinate.");
		var before = Pack(foliage);
		var sculpt = fixture.CreateTerrainAuthoring();

		Assert.That(
			sculpt.BeginStroke(
				fixture.Scene,
				fixture.TerrainEntity,
				new TerrainBrushStrokeRequest(
					TerrainAuthoringSurfaceTarget.Heightmap,
					TerrainBrushOperation.RaiseLower,
					new TerrainBrushSettings(6.0f, 1.0f, 1.0f, 0, null))),
			Is.True);
		sculpt.AppendStamp(new Vector3(32.0f, 0.0f, 0.0f), 1.0f, new TerrainBrushModifierState(false));
		Assert.That(sculpt.EndStroke(), Is.True);

		ref var terrain = ref fixture.Scene.World.GetComponent<TerrainComponent>(fixture.TerrainEntity);
		var surface = TerrainRuntimeRegistry.GetOrCreateRuntime(fixture.Scene.World, fixture.TerrainEntity);
		Assert.That(surface.EnsureSampling(terrain), Is.True);
		foreach (var instance in Instances(foliage))
		{
			Assert.That(surface.TrySampleLocalSurface(instance.Position.X, instance.Position.Z, out var ground, out _), Is.True);
			Assert.That(ground.Y, Is.GreaterThan(0.1f));
			Assert.That(instance.Position.Y, Is.EqualTo(ground.Y).Within(0.001f), $"Instance at X = {instance.Position.X}.");
		}

		Assert.That(fixture.History.Undo(), Is.True);
		Assert.That(fixture.History.CanUndo, Is.False);
		Assert.That(Pack(foliage), Is.EqualTo(before));
	}

	[Test]
	public void SceneSave_MigratesAnOldFoliageAssetIntoTileFilesAndClearsTheReference()
	{
		using var fixture = new Fixture(TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0));
		var legacy = fixture.AttachLegacyFoliage();
		legacy.Types.AddRange([fixture.Beech, fixture.Fern]);
		legacy.CellSizeMeters = 32.0f;
		var random = new Random(4);
		var instances = new List<FoliageInstance>();
		for (var i = 0; i < 300; i++)
		{
			instances.Add(new FoliageInstance(
				new Vector3(random.NextSingle() * 128.0f - 32.0f, random.NextSingle() * 4.0f, random.NextSingle() * 64.0f - 32.0f),
				Quaternion.CreateFromAxisAngle(Vector3.UnitY, random.NextSingle() * MathF.Tau),
				0.5f + random.NextSingle(),
				random.Next(2)));
		}

		legacy.SetInstances(instances);
		var legacyCells = legacy.Cells.ToArray();

		fixture.Workspace.SaveCurrentScene();

		Assert.That(fixture.Scene.World.GetComponent<TerrainComponent>(fixture.TerrainEntity).Foliage.IsValid, Is.False);
		var loaded = TerrainAssetSerializer.Read(fixture.TerrainPath, "Hills");
		Assert.That(loaded.Foliage.Types, Is.EqualTo(new[] { fixture.Beech, fixture.Fern }));
		Assert.That(loaded.Foliage.InstanceCount, Is.EqualTo(300));
		Assert.That(loaded.Foliage.Tiles.Select(tile => tile.Coordinate), Is.EqualTo(new[] { TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0) }));
		foreach (var legacyCell in legacyCells)
		{
			// 32 m cells on 64 m tiles centred on the origin: every old cell is one tile cell, so its bytes move unchanged.
			var position = legacyCell.GetInstance(0).Position;
			var key = loaded.Foliage.ResolveCell(fixture.Layout, new Vector2(position.X, position.Z));
			Assert.That(loaded.Foliage.GetCell(key)!.Instances, Is.EqualTo(legacyCell.Instances), $"cell ({legacyCell.X}, {legacyCell.Z})");
		}
	}

	[Test]
	public void Sculpt_MovesFoliageUnderTheBrushWithTheGroundInOneUndoStep()
	{
		using var fixture = new Fixture();
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		var onGround = Placed(0.0f, 0.0f, 0);
		var sunk = Placed(0.1f, 0.05f, 0) with { Position = new Vector3(0.1f, -0.5f, 0.05f) };
		var outside = Placed(24.0f, 24.0f, 0);
		foliage.SetInstances(fixture.Layout, [onGround, sunk, outside]);
		var before = Pack(foliage);
		var terrainAsset = fixture.TerrainAsset;
		var heightsBefore = terrainAsset.GetTile(TerrainTileCoordinate.Origin).Heightmap.MipLevels[0].Data.ToArray();
		var sculpt = fixture.CreateTerrainAuthoring();

		Assert.That(
			sculpt.BeginStroke(
				fixture.Scene,
				fixture.TerrainEntity,
				new TerrainBrushStrokeRequest(
					TerrainAuthoringSurfaceTarget.Heightmap,
					TerrainBrushOperation.RaiseLower,
					new TerrainBrushSettings(4.0f, 1.0f, 1.0f, 0, null))),
			Is.True);
		sculpt.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));
		Assert.That(sculpt.EndStroke(), Is.True);

		ref var terrain = ref fixture.Scene.World.GetComponent<TerrainComponent>(fixture.TerrainEntity);
		var surface = TerrainRuntimeRegistry.GetOrCreateRuntime(fixture.Scene.World, fixture.TerrainEntity);
		Assert.That(surface.EnsureSampling(terrain), Is.True);
		var moved = Instances(foliage).OrderBy(instance => instance.Position.X).ToArray();
		Assert.That(surface.TrySampleLocalSurface(0.0f, 0.0f, out var centre, out _), Is.True);
		Assert.That(surface.TrySampleLocalSurface(0.1f, 0.05f, out var nearCentre, out _), Is.True);
		Assert.That(centre.Y, Is.GreaterThan(0.1f));
		Assert.That(moved[0].Position.Y, Is.EqualTo(centre.Y).Within(0.001f));
		Assert.That(moved[1].Position.Y, Is.EqualTo(nearCentre.Y - 0.5f).Within(0.001f));
		Assert.That(Vector3.Distance(moved[2].Position, outside.Position), Is.LessThan(0.0001f));

		Assert.That(fixture.History.Undo(), Is.True);
		Assert.That(fixture.History.CanUndo, Is.False);
		Assert.That(terrainAsset.GetTile(TerrainTileCoordinate.Origin).Heightmap.MipLevels[0].Data, Is.EqualTo(heightsBefore));
		Assert.That(Pack(foliage), Is.EqualTo(before));

		Assert.That(fixture.History.Redo(), Is.True);
		Assert.That(
			Instances(foliage).OrderBy(instance => instance.Position.X).Select(instance => instance.Position.Y),
			Is.EqualTo(moved.Select(instance => instance.Position.Y)));
	}

	[Test]
	public void SnapToTerrain_PutsInstancesOfEveryTileOnTheSurfaceAndUndoRestoresThem()
	{
		using var fixture = new Fixture(TerrainTileCoordinate.Origin, new TerrainTileCoordinate(1, 0));
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.SetInstances(fixture.Layout, [Placed(-20.0f, 3.0f, 0), Placed(5.0f, -11.0f, 0), Placed(32.0f, 22.0f, 0), Placed(60.0f, 0.0f, 0)]);
		var before = Pack(foliage);
		fixture.SetSlopedHeightmaps();

		var moved = fixture.Authoring.SnapToTerrain(fixture.Scene, fixture.TerrainEntity);

		ref var terrain = ref fixture.Scene.World.GetComponent<TerrainComponent>(fixture.TerrainEntity);
		var surface = TerrainRuntimeRegistry.GetOrCreateRuntime(fixture.Scene.World, fixture.TerrainEntity);
		Assert.That(surface.EnsureSampling(terrain), Is.True);
		Assert.That(moved, Is.EqualTo(4));
		foreach (var instance in Instances(foliage))
		{
			Assert.That(surface.TrySampleLocalSurface(instance.Position.X, instance.Position.Z, out var point, out _), Is.True);
			Assert.That(instance.Position.Y, Is.EqualTo(point.Y).Within(0.001f));
		}

		Assert.That(fixture.Authoring.SnapToTerrain(fixture.Scene, fixture.TerrainEntity), Is.Zero);
		Assert.That(fixture.History.Undo(), Is.True);
		Assert.That(Pack(foliage), Is.EqualTo(before));
	}

	private static void AssertInstances(TerrainFoliageData foliage, FoliageInstance[] expected)
	{
		var actual = Instances(foliage).OrderBy(instance => instance.Position.X).ToArray();
		Assert.That(actual, Has.Length.EqualTo(expected.Length));
		for (var i = 0; i < expected.Length; i++)
		{
			Assert.That(Vector3.Distance(actual[i].Position, expected[i].Position), Is.LessThan(0.001f));
			Assert.That(actual[i] with { Position = expected[i].Position }, Is.EqualTo(expected[i]));
		}
	}

	private static void AssertSpacing(Vector2[] positions, float spacing)
	{
		for (var i = 0; i < positions.Length; i++)
		{
			for (var j = i + 1; j < positions.Length; j++)
			{
				Assert.That(Vector2.Distance(positions[i], positions[j]), Is.GreaterThanOrEqualTo(spacing));
			}
		}
	}

	private static FoliageInstance Placed(float x, float z, int type) =>
		new(new Vector3(x, 0.0f, z), Quaternion.Identity, 1.0f, type);

	private static IEnumerable<FoliageInstance> Instances(TerrainFoliageData foliage) =>
		foliage.Tiles.SelectMany(tile => tile.Cells).SelectMany(cell => Enumerable.Range(0, cell.InstanceCount).Select(cell.GetInstance));

	/// <summary>The type list and every tile's foliage file, as bytes.</summary>
	private static byte[] Pack(TerrainFoliageData foliage)
	{
		using var stream = new MemoryStream();
		foreach (var type in foliage.Types)
		{
			stream.Write(type.NodeId.ToByteArray());
		}

		foreach (var tile in foliage.Tiles)
		{
			TerrainFoliageSerializer.Write(stream, tile.Coordinate, foliage.CellSizeMeters, tile.Cells);
		}

		return stream.ToArray();
	}

	private sealed class Fixture : IDisposable
	{
		private readonly string _parent = Path.Combine(Path.GetTempPath(), "WolfEngineFoliageTests", Guid.NewGuid().ToString("N"));
		private readonly ServiceProvider _services;
		private readonly IDataAssetCreator _creator;

		/// <param name="tiles">The terrain's 64 m tiles; one at the origin when none are given.</param>
		public Fixture(params TerrainTileCoordinate[] tiles)
		{
			Directory.CreateDirectory(_parent);
			var metadata = new AssetMetadataStore();
			var pipeline = new ProjectAssetPipelineService(
				new AssetPipelineIndex(),
				metadata,
				Substitute.For<Importing.IImageLoader>(),
				Store,
				new MaterialAssetStore(),
				Substitute.For<IThreeDFileImporter>(),
				Substitute.For<ITextureGpuCompressionService>());
			var services = new ServiceCollection()
				.AddSingleton<ITerrainAssetRuntimeResolver, TerrainAssetRuntimeResolver>();
			services.AddSingleton<IDataAssetRuntimeResolver>(_ => new DataAssetRuntimeResolver(Store));
			_services = services.BuildServiceProvider();
			var registry = new EditorAssetInstanceRegistry(_services);
			AssetDatabase.SetInstanceRegistry(registry);
			Project = new EditorProjectService(pipeline, registry);
			Assert.That(Project.CreateProject(_parent, "Project", out var error), Is.True, error);
			_creator = new DataAssetCreator(Project, Store, metadata, pipeline);

			FoliageAssets = new TerrainFoliageAssetService(Project);
			Persistence = new TerrainAssetPersistenceService(Project, FoliageAssets);
			Workspace = new EditorSceneWorkspace(
				Substitute.For<IEditorSceneFactory>(),
				Persistence,
				Substitute.For<IWorldManager>(),
				FoliageAssets);
			Workspace.Initialize(Scene);
			History = new EditorUndoRedoService(
				Workspace,
				InteractionState,
				Substitute.For<IEditorSceneSnapshotService>(),
				Substitute.For<IEditorAssetSnapshotService>(),
				Persistence,
				Substitute.For<IEditorPlaySession>());
			Authoring = new FoliageAuthoringService(FoliageAssets, History, InteractionState);

			TerrainPath = Project.GetAbsolutePath("Assets/Terrain/Hills.terrain");
			Directory.CreateDirectory(Path.GetDirectoryName(TerrainPath)!);
			var terrainAsset = new TerrainAsset("Hills", 257, 257, 256, 256);
			foreach (var tile in tiles.Length == 0 ? [TerrainTileCoordinate.Origin] : tiles)
			{
				terrainAsset.AddTile(tile);
			}

			TerrainAssetSerializer.Write(TerrainPath, terrainAsset);
			Project.RefreshAssetSource("Assets/Terrain/Hills.terrain");
			Assert.That(pipeline.TryGetPrimaryNodeIdForRelativeSourcePath(Project.ProjectRootPath!, "Assets/Terrain/Hills.terrain", out var terrainId), Is.True);
			TerrainAssetId = terrainId;

			TerrainEntity = Scene.World.CreateEntity("Terrain", Matrix4x4.Identity);
			new TransformSystem().PreRender(0.0f, Scene.World);
			Scene.EntityIds.Add(TerrainEntity, Guid.NewGuid());
			Scene.World.AddComponent(TerrainEntity, new TerrainComponent
			{
				TerrainAsset = new AssetRef<TerrainAsset> { NodeId = terrainId },
				WorldSizeMeters = new Vector2(64.0f),
				HeightScaleMeters = 8.0f
			});

			Beech = new AssetRef<FoliageType> { NodeId = CreateAsset(typeof(FoliageType), "Beech") };
			Fern = new AssetRef<FoliageType> { NodeId = CreateAsset(typeof(FoliageType), "Fern") };
		}

		public EditorProjectService Project { get; }
		public DataAssetStore Store { get; } = new();
		public EditorScene Scene { get; } = new();
		public EditorSceneWorkspace Workspace { get; }
		public EditorInteractionState InteractionState { get; } = new();
		public EditorUndoRedoService History { get; }
		public FoliageAuthoringService Authoring { get; }
		public TerrainFoliageAssetService FoliageAssets { get; }
		public TerrainAssetPersistenceService Persistence { get; }
		public string TerrainPath { get; }
		public Guid TerrainAssetId { get; }
		public Entity TerrainEntity { get; }
		public AssetRef<FoliageType> Beech { get; }
		public AssetRef<FoliageType> Fern { get; }
		public TerrainAsset TerrainAsset => Scene.World.GetComponent<TerrainComponent>(TerrainEntity).TerrainAsset.Asset!;
		public TerrainFoliageData Foliage => TerrainAsset.Foliage;

		public TerrainTileLayout Layout
		{
			get
			{
				Assert.That(Scene.World.GetComponent<TerrainComponent>(TerrainEntity).TryResolveTileLayout(out var layout), Is.True);
				return layout;
			}
		}

		public TerrainTileAuthoringService CreateTileAuthoring()
		{
			return new TerrainTileAuthoringService(
				History,
				InteractionState,
				Persistence,
				Authoring);
		}

		public TerrainAuthoringService CreateTerrainAuthoring()
		{
			return new TerrainAuthoringService(
				History,
				InteractionState,
				Persistence,
				Authoring);
		}

		/// <summary>
		/// Replaces every tile's heightmap with one ramp rising along X across the tiles, as if it had been sculpted. Tiles
		/// at X of 0 and 1 share their edge samples.
		/// </summary>
		public void SetSlopedHeightmaps()
		{
			foreach (var tile in TerrainAsset.Tiles)
			{
				var heightmap = tile.Heightmap;
				var data = new byte[heightmap.Width * heightmap.Height * 2];
				for (var y = 0; y < heightmap.Height; y++)
				{
					for (var x = 0; x < heightmap.Width; x++)
					{
						var globalX = (tile.Coordinate.X * (heightmap.Width - 1)) + x;
						var encoded = (ushort)(globalX * 16000 / (heightmap.Width - 1));
						var offset = ((y * heightmap.Width) + x) * 2;
						data[offset] = (byte)(encoded & 0xff);
						data[offset + 1] = (byte)(encoded >> 8);
					}
				}

				heightmap.ApplyTextureData(
					heightmap.Width,
					heightmap.Height,
					false,
					TextureFormat.R16Unorm,
					[new TextureMipData(heightmap.Width, heightmap.Height, data)]);
			}
		}

		/// <summary>Gives the terrain component a reference to a new old-style foliage asset, as scenes saved before tiles had.</summary>
		public TerrainFoliage AttachLegacyFoliage()
		{
			ref var terrain = ref Scene.World.GetComponent<TerrainComponent>(TerrainEntity);
			terrain.Foliage = new AssetRef<TerrainFoliage> { NodeId = CreateAsset(typeof(TerrainFoliage), "Old foliage") };
			return terrain.Foliage.Asset!;
		}

		public FoliageStampResult Stamp(Vector2 center, FoliageBrushSettings settings, FoliagePaletteEntry[] palette, bool erase = false)
		{
			Assert.That(Authoring.BeginStroke(Scene, TerrainEntity, settings, palette, seed: 42), Is.True);
			var stamp = Authoring.AppendStamp(center, new(erase));
			Authoring.EndStroke();
			return stamp;
		}

		public void Dispose()
		{
			EditorGui.ClearEntitySelection();
			TerrainRuntimeRegistry.RemoveWorld(Scene.World);
			Project.CloseProject();
			AssetDatabase.ClearInstanceRegistry();
			_services.Dispose();
			Directory.Delete(_parent, recursive: true);
		}

		private Guid CreateAsset(Type type, string name)
		{
			var result = _creator.CreateDataAsset(type, "Assets/Terrain", name);
			Assert.That(result.Success, Is.True, result.ErrorMessage);
			return result.AssetId!.Value;
		}
	}
}
