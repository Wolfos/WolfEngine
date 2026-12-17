using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Editor.UI;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Tests;

/// <summary>Selecting and editing one placed foliage instance.</summary>
public sealed partial class FoliageAuthoringServiceTests
{
	[Test]
	public void InstanceEdit_IsOneUndoStepAndLeavesTheNeighboursWhereTheyWere()
	{
		using var fixture = new Fixture();
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.SetInstances(fixture.Layout, [Placed(2.0f, 3.0f, 0), Placed(12.3f, 7.7f, 0), Placed(20.1f, 25.9f, 0)]);
		var before = Pack(foliage);
		var selection = Select(fixture, new Vector2(12.3f, 7.7f));

		var edit = fixture.Authoring.BeginInstanceEdit(selection, "Transform Foliage")!;
		for (var step = 1; step <= 500; step++)
		{
			Assert.That(edit.Apply(selection.Instance with { Position = new Vector3(12.3f + (step * 0.01f), 1.5f, 7.7f) }), Is.True);
		}

		Assert.That(fixture.History.CanUndo, Is.False, "nothing is recorded while the drag runs");
		Assert.That(edit.Commit(), Is.True);

		AssertInstances(foliage, [Placed(2.0f, 3.0f, 0), At(17.3f, 1.5f, 7.7f), Placed(20.1f, 25.9f, 0)]);
		var after = Pack(foliage);
		Assert.That(fixture.FoliageAssets.IsDirty(fixture.TerrainAssetId), Is.True);
		Assert.That(fixture.History.Undo(), Is.True);
		Assert.That(Pack(foliage), Is.EqualTo(before));
		Assert.That(fixture.History.CanUndo, Is.False);
		Assert.That(fixture.History.Redo(), Is.True);
		Assert.That(Pack(foliage), Is.EqualTo(after));
	}

	[Test]
	public void InstanceEdit_AcrossTilesMovesTheInstanceAndTheSelectionFollowsThroughUndo()
	{
		using var fixture = new Fixture(new TerrainTileCoordinate(0, 0), new TerrainTileCoordinate(1, 0));
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.SetInstances(fixture.Layout, [Placed(5.0f, 0.0f, 0), Placed(20.0f, 0.0f, 0), Placed(60.0f, 0.0f, 0)]);
		var before = Pack(foliage);
		var selection = Select(fixture, new Vector2(5.0f, 0.0f));
		var target = new FoliageInstanceGizmoTarget(selection, fixture.Authoring);

		target.BeginEdit();
		target.SetWorldPosition(0, new Vector3(25.0f, 0.0f, 10.0f));
		target.OnTransformsChanged();
		target.SetWorldPosition(0, new Vector3(50.0f, 0.0f, 10.0f));
		target.OnTransformsChanged();
		target.EndEdit(commit: true);

		Assert.That(foliage.InstanceCount, Is.EqualTo(3));
		AssertInstances(foliage, [Placed(20.0f, 0.0f, 0), Placed(50.0f, 10.0f, 0), Placed(60.0f, 0.0f, 0)]);
		AssertSelectedAt(fixture, new Vector2(50.0f, 10.0f), new TerrainTileCoordinate(1, 0));

		Assert.That(fixture.History.Undo(), Is.True);
		Assert.That(Pack(foliage), Is.EqualTo(before));
		AssertSelectedAt(fixture, new Vector2(5.0f, 0.0f), new TerrainTileCoordinate(0, 0));

		Assert.That(fixture.History.Redo(), Is.True);
		AssertSelectedAt(fixture, new Vector2(50.0f, 10.0f), new TerrainTileCoordinate(1, 0));
	}

	[Test]
	public void InstanceEdit_OfACellsOnlyInstanceMovesItOutAndBack()
	{
		using var fixture = new Fixture(new TerrainTileCoordinate(0, 0), new TerrainTileCoordinate(1, 0));
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.SetInstances(fixture.Layout, [Placed(5.0f, 0.0f, 0)]);
		var before = Pack(foliage);
		var selection = Select(fixture, new Vector2(5.0f, 0.0f));

		var edit = fixture.Authoring.BeginInstanceEdit(selection, "Transform Foliage")!;
		edit.Apply(At(50.0f, 0.0f, 0.0f));
		Assert.That(foliage.Tiles.Select(tile => tile.Coordinate), Is.EqualTo(new[] { new TerrainTileCoordinate(1, 0) }));
		edit.Apply(At(5.0f, 0.0f, 0.0f));

		Assert.That(edit.Commit(), Is.False, "a drag that ends where it began changes nothing");
		Assert.That(fixture.History.CanUndo, Is.False);
		Assert.That(Pack(foliage), Is.EqualTo(before));
		AssertSelectedAt(fixture, new Vector2(5.0f, 0.0f), new TerrainTileCoordinate(0, 0));
	}

	[Test]
	public void InstanceEdit_EndsWithoutATraceWhenSomethingElseEditsTheFoliage()
	{
		using var fixture = new Fixture(new TerrainTileCoordinate(0, 0), new TerrainTileCoordinate(1, 0));
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.SetInstances(fixture.Layout, [Placed(5.0f, 0.0f, 0), Placed(60.0f, 0.0f, 0)]);
		var before = Pack(foliage);
		var edit = fixture.Authoring.BeginInstanceEdit(Select(fixture, new Vector2(5.0f, 0.0f)), "Transform Foliage")!;
		edit.Apply(At(50.0f, 0.0f, 0.0f));

		foliage.MarkChanged();

		Assert.That(edit.Apply(At(51.0f, 0.0f, 0.0f)), Is.False);
		Assert.That(edit.HasEnded, Is.True);
		Assert.That(edit.Commit(), Is.False);
		Assert.That(Pack(foliage), Is.EqualTo(before), "the instance is neither lost nor doubled");
	}

	[Test]
	public void InstanceEdit_RefusesValuesThatAreNotFiniteAndKeepsScalesInRange()
	{
		using var fixture = new Fixture();
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.SetInstances(fixture.Layout, [Placed(5.0f, 0.0f, 0)]);
		var selection = Select(fixture, new Vector2(5.0f, 0.0f));
		var edit = fixture.Authoring.BeginInstanceEdit(selection, "Transform Foliage")!;

		Assert.That(edit.Apply(selection.Instance with { Position = new Vector3(float.NaN, 0.0f, 0.0f) }), Is.False);
		Assert.That(edit.Apply(selection.Instance with { Rotation = default }), Is.False);
		Assert.That(edit.Apply(selection.Instance with { WidthScale = 0.0f, HeightScale = 2.0f }), Is.True);
		edit.Commit();

		var instance = Instances(foliage).Single();
		Assert.That(instance.WidthScale, Is.EqualTo(0.01f).Within(1e-4f), "zero would read back as the height");
		Assert.That(instance.HeightScale, Is.EqualTo(2.0f));
	}

	[Test]
	public void GizmoTarget_WorksInWorldSpaceOnATurnedTerrainAndScalesWidthFromEitherAxis()
	{
		using var fixture = new Fixture();
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.SetInstances(fixture.Layout, [Placed(5.0f, 0.0f, 0)]);
		var terrainRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.7f);
		var terrainToWorld = Matrix4x4.CreateFromQuaternion(terrainRotation) * Matrix4x4.CreateTranslation(100.0f, 10.0f, -50.0f);
		fixture.Scene.World.GetComponent<WorldTransform>(fixture.TerrainEntity).LocalToWorld = terrainToWorld;
		var target = new FoliageInstanceGizmoTarget(Select(fixture, new Vector2(5.0f, 0.0f)), fixture.Authoring);

		var state = target.GetState(0);
		Assert.That(Vector3.Distance(state.WorldPosition, Vector3.Transform(new Vector3(5.0f, 0.0f, 0.0f), terrainToWorld)), Is.LessThan(1e-3f));
		Assert.That(MathF.Abs(Quaternion.Dot(state.WorldRotation, terrainRotation)), Is.EqualTo(1.0f).Within(1e-4f));

		var worldPosition = Vector3.Transform(new Vector3(-8.0f, 2.0f, 6.0f), terrainToWorld);
		var worldRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.4f);
		target.BeginEdit();
		target.SetWorldPosition(0, worldPosition);
		target.SetWorldRotation(0, worldRotation);
		target.SetLocalScale(0, new Vector3(1.0f, 1.5f, 3.0f));
		target.OnTransformsChanged();
		target.EndEdit(commit: true);

		var instance = Instances(foliage).Single();
		var matrix = TerrainFoliageRuntime.GetInstanceTransform(instance) * terrainToWorld;
		Assert.That(Vector3.Distance(matrix.Translation, worldPosition), Is.LessThan(2e-3f));
		Assert.That(instance.WidthScale, Is.EqualTo(3.0f));
		Assert.That(instance.HeightScale, Is.EqualTo(1.5f));
		var up = Vector3.Normalize(Vector3.TransformNormal(Vector3.UnitY, matrix));
		Assert.That(Vector3.Distance(up, Vector3.Transform(Vector3.UnitY, worldRotation)), Is.LessThan(5e-3f));
	}

	[Test]
	public void Selection_FollowsItsInstanceThroughABrushStrokeAndEndsWhenItIsErased()
	{
		using var fixture = new Fixture();
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.SetInstances(fixture.Layout, [Placed(2.0f, 2.0f, 0), Placed(20.0f, 20.0f, 0)]);
		Select(fixture, new Vector2(20.0f, 20.0f));

		// Erasing the first instance renumbers the second.
		fixture.Stamp(new Vector2(2.0f, 2.0f), new FoliageBrushSettings { RadiusMeters = 2.0f }, [], erase: true);
		AssertSelectedAt(fixture, new Vector2(20.0f, 20.0f), TerrainTileCoordinate.Origin);

		fixture.Stamp(new Vector2(20.0f, 20.0f), new FoliageBrushSettings { RadiusMeters = 2.0f }, [], erase: true);
		Assert.That(EditorGui.TryGetSelectedFoliage(fixture.Scene, out _), Is.False);
	}

	[Test]
	public void Selection_IsEitherEntitiesOrAFoliageInstance()
	{
		using var fixture = new Fixture();
		fixture.Foliage.AddType(fixture.Beech);
		fixture.Foliage.SetInstances(fixture.Layout, [Placed(5.0f, 0.0f, 0)]);
		EditorGui.SelectEntity(fixture.TerrainEntity, fixture.Scene.World);

		Select(fixture, new Vector2(5.0f, 0.0f));
		Assert.That(EditorGui.HasSelectedEntity, Is.False);
		Assert.That(EditorGui.SelectedEntities, Is.Empty);

		EditorGui.RefreshSelectedEntity(fixture.Scene.World);
		Assert.That(EditorGui.TryGetSelectedFoliage(fixture.Scene, out _), Is.True, "refreshing no entities is not a selection");

		EditorGui.SelectEntity(fixture.TerrainEntity, fixture.Scene.World);
		Assert.That(EditorGui.TryGetSelectedFoliage(fixture.Scene, out _), Is.False);

		Select(fixture, new Vector2(5.0f, 0.0f));
		Assert.That(EditorGui.TryGetSelectedFoliage(new EditorScene(), out _), Is.False, "another scene has another selection");
	}

	[Test]
	public void Picker_FindsTheNearestDrawnInstanceOnATransformedTerrain()
	{
		using var fixture = new Fixture();
		var foliage = fixture.Foliage;
		foliage.AddType(fixture.Beech);
		foliage.SetInstances(fixture.Layout, [Placed(0.0f, -20.0f, 0), Placed(0.0f, 20.0f, 0), Placed(6.0f, -25.0f, 0)]);
		var types = new[] { CreateCubeType(cullDistance: 60.0f) };
		var terrainToWorld = Matrix4x4.CreateScale(2.0f) * Matrix4x4.CreateTranslation(0.0f, 5.0f, 0.0f);
		var ray = new Ray(new Vector3(0.0f, 5.0f, -100.0f), Vector3.UnitZ);

		Assert.That(Pick(ray, 1000.0f, out var id, out var distance), Is.True);
		Assert.That(foliage.GetInstance(id).Position.Z, Is.EqualTo(-20.0f).Within(1e-2f));
		Assert.That(distance, Is.EqualTo(59.0f).Within(1e-2f));

		Assert.That(Pick(ray, 50.0f, out _, out _), Is.False, "an entity or the ground is nearer");
		Assert.That(Pick(new Ray(ray.Origin - (Vector3.UnitZ * 10.0f), ray.Direction), 1000.0f, out _, out _), Is.False, "past its cull distance nothing is drawn");
		Assert.That(Pick(new Ray(new Vector3(3.0f, 5.0f, -100.0f), Vector3.UnitZ), 1000.0f, out _, out _), Is.False, "between two instances");

		bool Pick(Ray from, float maxDistance, out FoliageInstanceId hit, out float hitDistance) =>
			FoliageViewportPicker.TryPickTerrain(fixture.TerrainAsset, terrainToWorld, from, maxDistance, types, out hit, out hitDistance);
	}

	private static FoliageInstance At(float x, float y, float z) =>
		new(new Vector3(x, y, z), Quaternion.Identity, 1.0f, 0);

	private static FoliageInstanceSelection Select(Fixture fixture, Vector2 position)
	{
		foreach (var tile in fixture.Foliage.Tiles)
		{
			foreach (var cell in tile.Cells)
			{
				for (var i = 0; i < cell.InstanceCount; i++)
				{
					var instance = cell.GetInstance(i).Position;
					if (Vector2.Distance(new Vector2(instance.X, instance.Z), position) > 0.01f) continue;

					var id = new FoliageInstanceId(tile.Coordinate, cell.X, cell.Z, i);
					Assert.That(FoliageInstanceSelection.TryCreate(fixture.Scene, fixture.TerrainEntity, id, out var selection), Is.True);
					EditorGui.SelectFoliageInstance(selection!);

					return selection!;
				}
			}
		}

		throw new AssertionException($"No instance at {position}.");
	}

	private static void AssertSelectedAt(Fixture fixture, Vector2 position, TerrainTileCoordinate tile)
	{
		Assert.That(EditorGui.TryGetSelectedFoliage(fixture.Scene, out var selection), Is.True);
		var instance = selection!.Instance.Position;
		Assert.That(Vector2.Distance(new Vector2(instance.X, instance.Z), position), Is.LessThan(0.01f));
		Assert.That(selection.Id.Tile, Is.EqualTo(tile));
		Assert.That(fixture.Foliage.GetInstance(selection.Id), Is.EqualTo(selection.Instance));
	}

	/// <summary>A type drawn as a cube of 1 m, with only its most detailed level.</summary>
	private static FoliageTypeRuntime CreateCubeType(float cullDistance)
	{
		var vertices = new Vector4[8];
		for (var i = 0; i < vertices.Length; i++)
		{
			vertices[i] = new Vector4((i & 1) - 0.5f, ((i >> 1) & 1) - 0.5f, ((i >> 2) & 1) - 0.5f, 1.0f);
		}

		uint[] indices =
		[
			0, 1, 3, 0, 3, 2,
			4, 5, 7, 4, 7, 6,
			0, 1, 5, 0, 5, 4,
			2, 3, 7, 2, 7, 6,
			0, 2, 6, 0, 6, 4,
			1, 3, 7, 1, 7, 5
		];

		return new FoliageTypeRuntime(
			new FoliageType { CullDistance = cullDistance },
			prefab: null!,
			renderers: [new FoliageRendererRuntime(new Mesh(vertices, indices), new Material("cube"), Matrix4x4.Identity, 0, 0)],
			screenSizes: [],
			bounds: new BoundingSphere(Vector3.Zero, 0.87f));
	}
}
