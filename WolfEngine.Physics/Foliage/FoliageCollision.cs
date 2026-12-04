using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Physics;

public enum FoliageCollisionShapeKind
{
	Box,
	Sphere,
	Capsule,
	Mesh
}

/// <summary>One collision shape of a placed foliage instance, in world space.</summary>
/// <param name="Terrain">The terrain entity the instance belongs to, which physics queries report for foliage hits.</param>
/// <param name="Instance">The placed instance the shape belongs to.</param>
/// <param name="Position">The shape's centre. For a mesh, the instance's root.</param>
/// <param name="Rotation">The shape's rotation. A capsule stands along its local Y axis. For a mesh, the instance's.</param>
/// <param name="BoxHalfExtents">For a box, its half size along its local axes.</param>
/// <param name="Radius">For a sphere or capsule, its radius.</param>
/// <param name="HalfHeight">For a capsule, half the length of its cylinder, without the caps.</param>
/// <param name="Mesh">For a mesh, the collider's mesh.</param>
/// <param name="MeshToWorld">For a mesh, from the mesh's vertices to world space.</param>
public readonly record struct FoliageCollisionShape(
	Entity Terrain,
	FoliageInstanceId Instance,
	FoliageCollisionShapeKind Kind,
	Vector3 Position,
	Quaternion Rotation,
	Vector3 BoxHalfExtents,
	float Radius,
	float HalfHeight,
	Mesh? Mesh,
	Matrix4x4 MeshToWorld,
	uint Layer,
	uint CollidesWith);

/// <summary>A physics world's foliage collision as of its last step.</summary>
/// <param name="ActiveCellCount">Foliage cells with bodies, across terrains.</param>
/// <param name="BodyCount">Static bodies: one per cell and collision layer.</param>
/// <param name="ShapeCount">Collision shapes in those bodies, one per collider of each instance.</param>
public readonly record struct FoliageCollisionStats(
	int ObserverCount,
	int TerrainCount,
	int ActiveCellCount,
	int BodyCount,
	int ShapeCount);

/// <summary>
/// Collision for placed foliage. Each foliage type takes its collision shapes from the colliders on its prefab; detail
/// foliage never collides. Bodies exist only near <see cref="PhysicsObserver"/>s, but the shapes of any region can be read
/// here at any time, for example to rasterise trees into a navmesh as obstacles. See docs/foliage.md.
/// </summary>
public static class FoliageCollision
{
	/// <summary>
	/// How much an instance's collision may reach past its cell's instance bounds, as a multiple of its type's
	/// collision radius, when choosing the cells a region touches. Instances scaled up further than this at a cell's
	/// edge can be missed by a region that only grazes them.
	/// </summary>
	private const float CellReachScale = 4.0f;

	/// <summary>
	/// Appends the collision shapes of every placed foliage instance whose collision may reach into a world-space box,
	/// across every enabled terrain of the world, whether or not bodies exist for them.
	/// </summary>
	/// <returns>How many shapes were appended.</returns>
	public static int GetShapesInRegion(World world, Vector3 worldMin, Vector3 worldMax, List<FoliageCollisionShape> results)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(results);

		var added = 0;
		foreach (var entry in world.View<WorldTransform, TerrainComponent>())
		{
			if (world.IsEnabled(entry.Entity) == false)
			{
				continue;
			}

			TerrainFoliageMigration.TryMigrate(entry.Second);
			if (entry.Second.TerrainAsset.Asset is not { } terrainAsset ||
			    entry.Second.TryResolveTileLayout(out var layout) == false)
			{
				continue;
			}

			added += GetShapesInRegion(
				entry.Entity,
				terrainAsset,
				layout,
				entry.First.LocalToWorld,
				worldMin,
				worldMax,
				results);
		}

		return added;
	}

	/// <summary>
	/// Appends the collision shapes of one terrain's placed foliage whose collision may reach into a world-space box, for
	/// a terrain that is not in a world, such as one an offline tool loaded.
	/// </summary>
	/// <param name="terrainEntity">Reported as each shape's <see cref="FoliageCollisionShape.Terrain"/>; may be default.</param>
	/// <param name="layout">The terrain's tile layout, from <see cref="TerrainAsset.GetLayout"/> or the component.</param>
	/// <returns>How many shapes were appended.</returns>
	public static int GetShapesInRegion(
		Entity terrainEntity,
		TerrainAsset terrain,
		TerrainTileLayout layout,
		Matrix4x4 terrainLocalToWorld,
		Vector3 worldMin,
		Vector3 worldMax,
		List<FoliageCollisionShape> results)
	{
		ArgumentNullException.ThrowIfNull(terrain);
		ArgumentNullException.ThrowIfNull(results);

		var foliage = terrain.Foliage;
		if (foliage.Types.Count == 0 ||
		    Matrix4x4.Invert(terrainLocalToWorld, out var worldToLocal) == false)
		{
			return 0;
		}

		var types = ResolveTypes(foliage);
		var reach = 0.0f;
		for (var i = 0; i < types.Length; i++)
		{
			reach = MathF.Max(reach, types[i]?.BoundingRadius ?? 0.0f);
		}

		if (reach <= 0.0f)
		{
			return 0;
		}

		var placement = new FoliageTerrainPlacement(terrainLocalToWorld);
		var localPadding = reach * CellReachScale / placement.UniformScale;
		TransformBounds(worldMin, worldMax, worldToLocal, out var localMin, out var localMax);
		var regionMin = new Vector2(localMin.X, localMin.Z) - new Vector2(localPadding);
		var regionMax = new Vector2(localMax.X, localMax.Z) + new Vector2(localPadding);

		var added = 0;
		foreach (var (key, cell) in foliage.GetCellsInRegion(layout, regionMin, regionMax))
		{
			for (var index = 0; index < cell.InstanceCount; index++)
			{
				var instance = cell.GetInstance(index);
				if ((uint)instance.TypeIndex >= (uint)types.Length ||
				    types[instance.TypeIndex] is not { HasCollision: true } type)
				{
					continue;
				}

				var root = Vector3.Transform(instance.Position, terrainLocalToWorld);
				var radius = type.BoundingRadius * instance.MaxScale * placement.UniformScale;
				if (SphereIntersectsBox(root, radius, worldMin, worldMax) == false)
				{
					continue;
				}

				var id = new FoliageInstanceId(key.Tile, key.X, key.Z, index);
				for (var partIndex = 0; partIndex < type.Parts.Count; partIndex++)
				{
					var part = type.Parts[partIndex];
					var placed = placement.Place(instance, part);
					var meshToWorld = part.Kind == FoliageCollisionShapeKind.Mesh
						? part.MeshToType * placement.GetInstanceToWorld(instance)
						: Matrix4x4.Identity;
					results.Add(new FoliageCollisionShape(
						terrainEntity,
						id,
						part.Kind,
						placed.Position,
						placed.Rotation,
						placed.BoxHalfExtents,
						placed.Radius,
						placed.HalfHeight,
						part.Mesh,
						meshToWorld,
						part.Layer,
						part.CollidesWith));
					added++;
				}
			}
		}

		return added;
	}

	/// <summary>The world's foliage observers and bodies as of its last physics step.</summary>
	public static FoliageCollisionStats GetStats(World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (PhysicsWorldRegistry.TryGetWorldState(world, out var state) == false ||
		    state.FoliageCollision is not { } foliage)
		{
			return default;
		}

		return foliage.GetStats();
	}

	/// <summary>The foliage cells that have bodies, per terrain entity, as of the world's last physics step.</summary>
	public static IReadOnlyList<(Entity Terrain, TerrainFoliageCellKey Cell)> GetActiveCells(World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (PhysicsWorldRegistry.TryGetWorldState(world, out var state) == false ||
		    state.FoliageCollision is not { } foliage)
		{
			return [];
		}

		return foliage.GetActiveCells();
	}

	/// <summary>Each listed type's colliders, by type index; null for a type that cannot be resolved.</summary>
	internal static FoliageTypeCollision?[] ResolveTypes(TerrainFoliageData foliage)
	{
		var types = new FoliageTypeCollision?[foliage.Types.Count];
		for (var i = 0; i < types.Length; i++)
		{
			var reference = foliage.Types[i];
			if (reference.IsValid && reference.Asset is { } type)
			{
				types[i] = FoliageTypeCollision.Get(type);
			}
		}

		return types;
	}

	private static void TransformBounds(
		Vector3 min,
		Vector3 max,
		in Matrix4x4 transform,
		out Vector3 transformedMin,
		out Vector3 transformedMax)
	{
		transformedMin = new Vector3(float.MaxValue);
		transformedMax = new Vector3(float.MinValue);
		for (var corner = 0; corner < 8; corner++)
		{
			var point = new Vector3(
				(corner & 1) == 0 ? min.X : max.X,
				(corner & 2) == 0 ? min.Y : max.Y,
				(corner & 4) == 0 ? min.Z : max.Z);
			var transformed = Vector3.Transform(point, transform);
			transformedMin = Vector3.Min(transformedMin, transformed);
			transformedMax = Vector3.Max(transformedMax, transformed);
		}
	}

	private static bool SphereIntersectsBox(Vector3 center, float radius, Vector3 min, Vector3 max)
	{
		var closest = Vector3.Clamp(center, min, max);

		return Vector3.DistanceSquared(center, closest) <= radius * radius;
	}
}

/// <summary>A collider part placed on one instance, in world space.</summary>
/// <param name="MeshScale">For a mesh, the scale of the shared type-space mesh shape, applied before the rotation.</param>
internal readonly record struct FoliagePartPlacement(
	Vector3 Position,
	Quaternion Rotation,
	Vector3 BoxHalfExtents,
	float Radius,
	float HalfHeight,
	Vector3 MeshScale);

/// <summary>
/// Places a foliage type's collider parts on an instance of a terrain. Instances keep their position and rotation in the
/// terrain's space and scale along the type's axes, as they are drawn.
/// </summary>
/// <remarks>
/// A part keeps its shape kind, so a non-uniformly scaled instance can only be matched exactly where the part's own
/// rotation keeps its axes on the type's: a capsule standing up, or a box turned about the vertical. Otherwise each of
/// the part's axes is scaled by how much the instance stretches that axis. The terrain's scale is taken as uniform, as
/// the foliage cull takes it.
/// </remarks>
internal readonly struct FoliageTerrainPlacement
{
	private readonly Matrix4x4 _localToWorld;
	private readonly Quaternion _rotation;

	public FoliageTerrainPlacement(Matrix4x4 localToWorld)
	{
		_localToWorld = localToWorld;
		if (Matrix4x4.Decompose(localToWorld, out var scale, out var rotation, out _))
		{
			_rotation = Quaternion.Normalize(rotation);
			UniformScale = MathF.Max(MathF.Abs(scale.X), MathF.Max(MathF.Abs(scale.Y), MathF.Abs(scale.Z)));
		}
		else
		{
			_rotation = Quaternion.Identity;
			UniformScale = 1.0f;
		}

		if (UniformScale <= 0.0f || float.IsFinite(UniformScale) == false)
		{
			UniformScale = 1.0f;
		}
	}

	public float UniformScale { get; }

	public Matrix4x4 LocalToWorld => _localToWorld;

	/// <summary>From the type's space to world space for one instance.</summary>
	public Matrix4x4 GetInstanceToWorld(in FoliageInstance instance)
	{
		return Matrix4x4.CreateScale(instance.Scale) *
		       Matrix4x4.CreateFromQuaternion(NormalizeRotation(instance.Rotation)) *
		       Matrix4x4.CreateTranslation(instance.Position) *
		       _localToWorld;
	}

	public FoliagePartPlacement Place(in FoliageInstance instance, in FoliageColliderPart part)
	{
		var root = Vector3.Transform(instance.Position, _localToWorld);
		var rotation = Quaternion.Normalize(_rotation * NormalizeRotation(instance.Rotation));
		var scale = Vector3.Abs(instance.Scale) * UniformScale;
		if (part.Kind == FoliageCollisionShapeKind.Mesh)
		{
			return new FoliagePartPlacement(root, rotation, Vector3.Zero, 0.0f, 0.0f, scale);
		}

		var position = root + Vector3.Transform(part.Position * scale, rotation);
		var axisScaleX = (Vector3.Transform(Vector3.UnitX, part.Rotation) * scale).Length();
		var axisScaleY = (Vector3.Transform(Vector3.UnitY, part.Rotation) * scale).Length();
		var axisScaleZ = (Vector3.Transform(Vector3.UnitZ, part.Rotation) * scale).Length();
		var partRotation = Quaternion.Normalize(rotation * part.Rotation);

		return part.Kind switch
		{
			FoliageCollisionShapeKind.Box => new FoliagePartPlacement(
				position,
				partRotation,
				part.BoxHalfExtents * new Vector3(axisScaleX, axisScaleY, axisScaleZ),
				0.0f,
				0.0f,
				Vector3.One),
			FoliageCollisionShapeKind.Capsule => new FoliagePartPlacement(
				position,
				partRotation,
				Vector3.Zero,
				part.Radius * MathF.Max(axisScaleX, axisScaleZ),
				part.HalfHeight * axisScaleY,
				Vector3.One),
			_ => new FoliagePartPlacement(
				position,
				partRotation,
				Vector3.Zero,
				part.Radius * MathF.Max(axisScaleX, MathF.Max(axisScaleY, axisScaleZ)),
				0.0f,
				Vector3.One)
		};
	}

	private static Quaternion NormalizeRotation(Quaternion rotation)
	{
		return rotation.LengthSquared() > 0.0f ? Quaternion.Normalize(rotation) : Quaternion.Identity;
	}
}
