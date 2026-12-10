using System.Numerics;
using JoltPhysicsSharp;
using WolfEngine.ECS;
using WolfEngine.Profiling;

namespace WolfEngine.Physics;

/// <summary>
/// Creates static bodies for placed foliage near <see cref="PhysicsObserver"/>s and removes them as the observers move
/// away. Bodies are kept per foliage cell: a cell gets its bodies when an observer comes within its radius of the cell's
/// instances, and loses them once every observer is further than that radius plus <see cref="RemovalMarginMeters"/>.
/// See docs/foliage.md.
/// </summary>
/// <remarks>
/// A cell's instances become one static compound body per collision layer, with a sub-shape per collider of each
/// instance, so a cell costs one broad-phase entry however many trees it holds. A body is listed under its terrain's
/// entity, so queries and contacts report the terrain for a foliage hit. An edited cell, a changed type list or a moved
/// terrain rebuilds the bodies affected on the next step.
/// </remarks>
internal static class FoliageCollisionStreaming
{
	/// <summary>How much further than its radius every observer must be before a cell loses its bodies.</summary>
	public const float RemovalMarginMeters = 8.0f;

	/// <summary>Brings the foliage bodies up to date with the observers. Runs once per physics step, before the step.</summary>
	public static void Update(World world, PhysicsWorldState state)
	{
		if (state.FoliageCollision is null && world.GetEnabledComponentCount<PhysicsObserver>() == 0)
		{
			return;
		}

		using (FrameProfiler.Instance.Measure("Physics.FoliageCollision"))
		{
			state.FoliageCollision ??= new FoliageCollisionWorldState();
			state.FoliageCollision.Update(world, state);
		}
	}
}

/// <summary>A physics world's foliage bodies, per terrain and cell.</summary>
internal sealed class FoliageCollisionWorldState
{
	private readonly Dictionary<Entity, TerrainFoliageBodies> _terrains = new();
	private readonly List<(Vector3 Position, float Radius)> _observers = new();
	private readonly List<(Vector2 Position, float Radius)> _localObservers = new();
	private readonly HashSet<Entity> _seenTerrains = new();
	private readonly List<Entity> _terrainScratch = new();
	private readonly Dictionary<TerrainFoliageCellKey, TerrainFoliageCell> _wantedCells = new();
	private readonly List<(TerrainFoliageCellKey Key, TerrainFoliageCell Cell)> _regionCells = new();
	private readonly List<TerrainFoliageCellKey> _cellScratch = new();
	private readonly List<BodyGroup> _groups = new();

	public void Update(World world, PhysicsWorldState state)
	{
		CollectObservers(world);

		_seenTerrains.Clear();
		foreach (var entry in world.View<WorldTransform, TerrainComponent>())
		{
			var entity = entry.Entity;
			TerrainFoliageMigration.TryMigrate(entry.Second);
			if (entry.Second.TerrainAsset.Asset is not { } terrainAsset ||
			    terrainAsset.Foliage.Types.Count == 0 ||
			    entry.Second.TryResolveTileLayout(out var layout) == false)
			{
				continue;
			}

			_seenTerrains.Add(entity);
			if (_terrains.TryGetValue(entity, out var bodies) == false)
			{
				bodies = new TerrainFoliageBodies();
				_terrains.Add(entity, bodies);
			}

			var localToWorld = entry.First.LocalToWorld;
			var foliage = terrainAsset.Foliage;
			if (ReferenceEquals(bodies.Asset, terrainAsset) == false ||
			    bodies.HeaderRevision != foliage.HeaderRevision ||
			    bodies.Layout.Equals(layout) == false ||
			    bodies.LocalToWorld != localToWorld)
			{
				RemoveAllCells(state, bodies);
				bodies.Asset = terrainAsset;
				bodies.HeaderRevision = foliage.HeaderRevision;
				bodies.Layout = layout;
				bodies.LocalToWorld = localToWorld;
				bodies.Types = FoliageCollision.ResolveTypes(foliage);
				bodies.HasCollision = bodies.Types.Any(type => type is { HasCollision: true });
			}

			if (bodies.HasCollision)
			{
				UpdateTerrain(state, entity, bodies, foliage);
			}
		}

		_terrainScratch.Clear();
		foreach (var entity in _terrains.Keys)
		{
			if (_seenTerrains.Contains(entity) == false)
			{
				_terrainScratch.Add(entity);
			}
		}

		for (var i = 0; i < _terrainScratch.Count; i++)
		{
			var entity = _terrainScratch[i];
			RemoveAllCells(state, _terrains[entity]);
			_terrains.Remove(entity);
		}
	}

	public FoliageCollisionStats GetStats()
	{
		var cellCount = 0;
		var bodyCount = 0;
		var shapeCount = 0;
		foreach (var terrain in _terrains.Values)
		{
			cellCount += terrain.Cells.Count;
			foreach (var cell in terrain.Cells.Values)
			{
				bodyCount += cell.Bodies.Count;
				shapeCount += cell.ShapeCount;
			}
		}

		return new FoliageCollisionStats(_observers.Count, _terrains.Count, cellCount, bodyCount, shapeCount);
	}

	public IReadOnlyList<(Entity Terrain, TerrainFoliageCellKey Cell)> GetActiveCells()
	{
		var cells = new List<(Entity Terrain, TerrainFoliageCellKey Cell)>();
		foreach (var (terrain, bodies) in _terrains)
		{
			foreach (var key in bodies.Cells.Keys)
			{
				cells.Add((terrain, key));
			}
		}

		return cells;
	}

	/// <summary>Removes every foliage body. Called while the physics system still exists.</summary>
	public void Dispose(PhysicsWorldState state)
	{
		foreach (var bodies in _terrains.Values)
		{
			RemoveAllCells(state, bodies);
		}

		_terrains.Clear();
	}

	private void CollectObservers(World world)
	{
		_observers.Clear();
		foreach (var entry in world.View<WorldTransform, PhysicsObserver>())
		{
			if (entry.Second.Radius <= 0.0f ||
			    float.IsFinite(entry.Second.Radius) == false)
			{
				continue;
			}

			_observers.Add((entry.First.LocalToWorld.Translation, entry.Second.Radius));
		}
	}

	private void UpdateTerrain(PhysicsWorldState state, Entity entity, TerrainFoliageBodies bodies, TerrainFoliageData foliage)
	{
		if (Matrix4x4.Invert(bodies.LocalToWorld, out var worldToLocal) == false)
		{
			RemoveAllCells(state, bodies);

			return;
		}

		var placement = new FoliageTerrainPlacement(bodies.LocalToWorld);
		_localObservers.Clear();
		for (var i = 0; i < _observers.Count; i++)
		{
			var local = Vector3.Transform(_observers[i].Position, worldToLocal);
			_localObservers.Add((new Vector2(local.X, local.Z), _observers[i].Radius / placement.UniformScale));
		}

		_wantedCells.Clear();
		for (var i = 0; i < _localObservers.Count; i++)
		{
			var (position, radius) = _localObservers[i];
			var reach = new Vector2(radius);
			_regionCells.Clear();
			foliage.CollectCellsInRegion(bodies.Layout, position - reach, position + reach, _regionCells);
			foreach (var (key, cell) in _regionCells)
			{
				if (cell.InstanceCount > 0 && GetDistanceToCell(position, cell) <= radius)
				{
					_wantedCells[key] = cell;
				}
			}
		}

		var margin = FoliageCollisionStreaming.RemovalMarginMeters / placement.UniformScale;
		_cellScratch.Clear();
		foreach (var (key, active) in bodies.Cells)
		{
			if (_wantedCells.TryGetValue(key, out var wanted))
			{
				if (ReferenceEquals(wanted, active.Cell) == false)
				{
					_cellScratch.Add(key);
				}

				continue;
			}

			if (ReferenceEquals(foliage.GetCell(key), active.Cell) == false ||
			    IsNearAnyObserver(active.Cell, margin) == false)
			{
				_cellScratch.Add(key);
			}
		}

		for (var i = 0; i < _cellScratch.Count; i++)
		{
			var key = _cellScratch[i];
			RemoveBodies(state, bodies.Cells[key]);
			bodies.Cells.Remove(key);
		}

		foreach (var (key, cell) in _wantedCells)
		{
			if (bodies.Cells.ContainsKey(key) == false)
			{
				bodies.Cells.Add(key, CreateCellBodies(state, entity, bodies, placement, cell));
			}
		}
	}

	private bool IsNearAnyObserver(TerrainFoliageCell cell, float margin)
	{
		for (var i = 0; i < _localObservers.Count; i++)
		{
			var (position, radius) = _localObservers[i];
			if (GetDistanceToCell(position, cell) <= radius + margin)
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>Horizontal distance from a local position to the rectangle around a cell's instance roots.</summary>
	private static float GetDistanceToCell(Vector2 position, TerrainFoliageCell cell)
	{
		var min = new Vector2(cell.BoundsMin.X, cell.BoundsMin.Z);
		var max = new Vector2(cell.BoundsMax.X, cell.BoundsMax.Z);

		return Vector2.Distance(position, Vector2.Clamp(position, min, max));
	}

	private FoliageCellBodies CreateCellBodies(
		PhysicsWorldState state,
		Entity terrainEntity,
		TerrainFoliageBodies bodies,
		in FoliageTerrainPlacement placement,
		TerrainFoliageCell cell)
	{
		var cellBodies = new FoliageCellBodies(cell);
		var bodyPosition = Vector3.Transform((cell.BoundsMin + cell.BoundsMax) * 0.5f, placement.LocalToWorld);
		_groups.Clear();
		var types = bodies.Types;
		for (var index = 0; index < cell.InstanceCount; index++)
		{
			var instance = cell.GetInstance(index);
			if ((uint)instance.TypeIndex >= (uint)types.Length ||
			    types[instance.TypeIndex] is not { HasCollision: true } type)
			{
				continue;
			}

			for (var partIndex = 0; partIndex < type.Parts.Count; partIndex++)
			{
				var part = type.Parts[partIndex];
				var placed = placement.Place(instance, part);
				var group = GetGroup(part.Layer, part.CollidesWith);
				group.Shapes.Add(new SubShape(
					placed.Position - bodyPosition,
					placed.Rotation,
					CreatePartShape(type, partIndex, part, placed),
					(uint)index));
			}
		}

		for (var i = 0; i < _groups.Count; i++)
		{
			var group = _groups[i];
			if (group.Shapes.Count == 0)
			{
				continue;
			}

			cellBodies.Bodies.Add(CreateBody(state, terrainEntity, bodyPosition, group));
			cellBodies.ShapeCount += group.Shapes.Count;
		}

		return cellBodies;
	}

	private BodyGroup GetGroup(uint layer, uint collidesWith)
	{
		for (var i = 0; i < _groups.Count; i++)
		{
			if (_groups[i].Layer == layer && _groups[i].CollidesWith == collidesWith)
			{
				return _groups[i];
			}
		}

		var group = new BodyGroup(layer, collidesWith);
		_groups.Add(group);

		return group;
	}

	private static Shape CreatePartShape(
		FoliageTypeCollision type,
		int partIndex,
		in FoliageColliderPart part,
		in FoliagePartPlacement placed)
	{
		return part.Kind switch
		{
			FoliageCollisionShapeKind.Box => new BoxShape(placed.BoxHalfExtents, MathF.Min(0.05f, MinComponent(placed.BoxHalfExtents) * 0.5f)),
			FoliageCollisionShapeKind.Sphere => new SphereShape(placed.Radius),
			FoliageCollisionShapeKind.Capsule => new CapsuleShape(placed.HalfHeight, placed.Radius),
			FoliageCollisionShapeKind.Mesh => new ScaledShape(type.GetMeshShape(partIndex), placed.MeshScale),
			_ => throw new InvalidOperationException($"Unsupported foliage collider kind '{part.Kind}'.")
		};
	}

	private static float MinComponent(Vector3 value)
	{
		return MathF.Min(value.X, MathF.Min(value.Y, value.Z));
	}

	/// <summary>
	/// One static body holding a group's shapes. Jolt compounds need two shapes or more, so a lone shape is placed with
	/// a rotated, translated shape instead. The body keeps the shapes alive, so their handles are released here.
	/// </summary>
	private static PhysicsBodyState CreateBody(
		PhysicsWorldState state,
		Entity terrainEntity,
		Vector3 bodyPosition,
		BodyGroup group)
	{
		Shape bodyShape;
		try
		{
			if (group.Shapes.Count == 1)
			{
				var single = group.Shapes[0];
				bodyShape = new RotatedTranslatedShape(single.Position, single.Rotation, single.Shape);
			}
			else
			{
				using var settings = new StaticCompoundShapeSettings();
				for (var i = 0; i < group.Shapes.Count; i++)
				{
					var subShape = group.Shapes[i];
					settings.AddShape(subShape.Position, subShape.Rotation, subShape.Shape, subShape.InstanceIndex);
				}

				bodyShape = new StaticCompoundShape(settings);
			}
		}
		finally
		{
			for (var i = 0; i < group.Shapes.Count; i++)
			{
				group.Shapes[i].Shape.Dispose();
			}
		}

		using var bodySettings = new BodyCreationSettings(
			bodyShape,
			bodyPosition,
			Quaternion.Identity,
			MotionType.Static,
			new ObjectLayer(group.Layer));
		var bodyId = state.BodyInterface.CreateAndAddBody(bodySettings, Activation.DontActivate);
		var definition = new PhysicsBodyDefinition(
			default,
			bodyPosition,
			Quaternion.Identity,
			Vector3.Zero,
			Vector3.Zero,
			0.0f,
			0.0f,
			false,
			true,
			true,
			false,
			group.Layer,
			group.CollidesWith,
			MotionType.Static);
		var bodyState = new PhysicsBodyState(terrainEntity, bodyId, definition, bodyShape, null, PhysicsBodyOwner.Foliage);
		state.BodiesByBodyId.Add(bodyId, bodyState);

		return bodyState;
	}

	private static void RemoveAllCells(PhysicsWorldState state, TerrainFoliageBodies bodies)
	{
		foreach (var cell in bodies.Cells.Values)
		{
			RemoveBodies(state, cell);
		}

		bodies.Cells.Clear();
	}

	private static void RemoveBodies(PhysicsWorldState state, FoliageCellBodies cell)
	{
		for (var i = 0; i < cell.Bodies.Count; i++)
		{
			var bodyState = cell.Bodies[i];
			state.BodiesByBodyId.Remove(bodyState.BodyId);
			state.BodyInterface.RemoveAndDestroyBody(bodyState.BodyId);
			bodyState.Dispose();
		}

		cell.Bodies.Clear();
		cell.ShapeCount = 0;
	}

	private sealed class TerrainFoliageBodies
	{
		public TerrainAsset? Asset;
		public int HeaderRevision;
		public TerrainTileLayout Layout;
		public Matrix4x4 LocalToWorld;
		public FoliageTypeCollision?[] Types = [];
		public bool HasCollision;
		public readonly Dictionary<TerrainFoliageCellKey, FoliageCellBodies> Cells = new();
	}

	private sealed class FoliageCellBodies(TerrainFoliageCell cell)
	{
		/// <summary>The cell the bodies were built from. Cells are replaced, never changed, when edited.</summary>
		public TerrainFoliageCell Cell { get; } = cell;

		public List<PhysicsBodyState> Bodies { get; } = new();

		public int ShapeCount;
	}

	private sealed class BodyGroup(uint layer, uint collidesWith)
	{
		public uint Layer { get; } = layer;

		public uint CollidesWith { get; } = collidesWith;

		public List<SubShape> Shapes { get; } = new();
	}

	private readonly record struct SubShape(Vector3 Position, Quaternion Rotation, Shape Shape, uint InstanceIndex);
}
