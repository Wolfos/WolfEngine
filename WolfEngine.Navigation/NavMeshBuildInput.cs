using System.Numerics;
using DotRecast.Recast.Geom;
using WolfEngine.ECS;
using WolfEngine.Physics;

namespace WolfEngine.Navigation;

/// <summary>
/// The scene geometry a navmesh bake rasterises, copied out of a world so the bake itself can run on worker threads:
/// terrain heightfields, static colliders and placed-foliage collision shapes, all in world space.
/// </summary>
/// <remarks>
/// Colliders count when they are static: no <see cref="Rigidbody"/>, or a static, non-sensor one. Characters, entities
/// with a <see cref="NavMeshObstacle"/>, disabled entities and colliders on layers outside
/// <see cref="NavMeshBuildSettings.CollisionLayers"/> are left out. Triangles are walkable from either side when they are
/// flatter than <see cref="NavMeshBuildSettings.AgentMaxSlope"/>, so a mesh's winding doesn't matter.
/// </remarks>
public sealed class NavMeshBuildInput
{
	private const int CylinderSegments = 8;

	private readonly List<InputMesh> _meshes = new();
	private readonly List<TerrainSource> _terrains = new();

	private NavMeshBuildInput(NavMeshBuildSettings settings)
	{
		Settings = settings;
	}

	/// <summary>The sanitized settings the bake uses.</summary>
	public NavMeshBuildSettings Settings { get; }

	/// <summary>The world-space box that is baked.</summary>
	public Vector3 BoundsMin { get; private set; }

	public Vector3 BoundsMax { get; private set; }

	public int TerrainCount => _terrains.Count;

	public int ColliderCount { get; private set; }

	public int FoliageShapeCount { get; private set; }

	/// <summary>Collider and foliage triangles, not counting terrain, which is triangulated per tile.</summary>
	public int TriangleCount { get; private set; }

	/// <summary>Whether anything was found to bake.</summary>
	public bool IsEmpty => _meshes.Count == 0 && _terrains.Count == 0;

	internal IReadOnlyList<InputMesh> Meshes => _meshes;

	internal IReadOnlyList<TerrainSource> Terrains => _terrains;

	/// <summary>
	/// Copies the geometry of <paramref name="world"/> that <paramref name="settings"/> selects. Call it on the thread that
	/// updates the world; the result can be built on any thread.
	/// </summary>
	public static NavMeshBuildInput Collect(World world, NavMeshBuildSettings settings)
	{
		ArgumentNullException.ThrowIfNull(world);

		var input = new NavMeshBuildInput(settings.Sanitized());
		var builders = new Dictionary<byte, MeshAccumulator>();
		var regionMin = settings.UseBounds ? Vector3.Min(settings.BoundsMin, settings.BoundsMax) : new Vector3(float.MinValue);
		var regionMax = settings.UseBounds ? Vector3.Max(settings.BoundsMin, settings.BoundsMax) : new Vector3(float.MaxValue);

		input.CollectColliders(world, builders, regionMin, regionMax);
		if (input.Settings.IncludeTerrain)
		{
			input.CollectTerrains(world, regionMin, regionMax);
		}

		var geometryMin = new Vector3(float.MaxValue);
		var geometryMax = new Vector3(float.MinValue);
		foreach (var accumulator in builders.Values)
		{
			if (accumulator.TriangleCount == 0)
			{
				continue;
			}

			geometryMin = Vector3.Min(geometryMin, accumulator.Min);
			geometryMax = Vector3.Max(geometryMax, accumulator.Max);
		}

		foreach (var terrain in input._terrains)
		{
			geometryMin = Vector3.Min(geometryMin, terrain.WorldMin);
			geometryMax = Vector3.Max(geometryMax, terrain.WorldMax);
		}

		if (settings.UseBounds)
		{
			input.BoundsMin = regionMin;
			input.BoundsMax = regionMax;
		}
		else
		{
			input.BoundsMin = geometryMin;
			input.BoundsMax = geometryMax;
		}

		if (input.Settings.IncludeFoliage && geometryMin.X <= geometryMax.X)
		{
			var foliageMin = Vector3.Max(input.BoundsMin, geometryMin);
			var foliageMax = Vector3.Min(input.BoundsMax, geometryMax);
			if (foliageMin.X <= foliageMax.X && foliageMin.Z <= foliageMax.Z)
			{
				input.CollectFoliage(world, builders, foliageMin - Vector3.UnitY * 1000.0f, foliageMax + Vector3.UnitY * 1000.0f);
			}
		}

		foreach (var (area, accumulator) in builders)
		{
			if (accumulator.TriangleCount == 0)
			{
				continue;
			}

			input._meshes.Add(accumulator.Build(area));
			input.TriangleCount += accumulator.TriangleCount;
		}

		return input;
	}

	private void CollectColliders(World world, Dictionary<byte, MeshAccumulator> builders, Vector3 regionMin, Vector3 regionMax)
	{
		var entities = new List<Entity>();
		foreach (var entry in world.View<BoxCollider>())
		{
			entities.Add(entry.Entity);
		}

		foreach (var entity in entities)
		{
			if (TryGetStaticColliderTransform(world, entity, out var matrix, out var area) == false)
			{
				continue;
			}

			var box = world.GetComponent<BoxCollider>(entity);
			var accumulator = GetAccumulator(builders, area);
			if (accumulator.AddBox(box.Center, box.HalfExtents, matrix, regionMin, regionMax))
			{
				ColliderCount++;
			}
		}

		entities.Clear();
		foreach (var entry in world.View<SphereCollider>())
		{
			entities.Add(entry.Entity);
		}

		foreach (var entity in entities)
		{
			if (TryGetStaticColliderTransform(world, entity, out var matrix, out var area) == false)
			{
				continue;
			}

			var sphere = world.GetComponent<SphereCollider>(entity);
			var accumulator = GetAccumulator(builders, area);
			if (accumulator.AddCylinder(sphere.Center, sphere.Radius, sphere.Radius, matrix, regionMin, regionMax))
			{
				ColliderCount++;
			}
		}

		entities.Clear();
		foreach (var entry in world.View<CapsuleCollider>())
		{
			entities.Add(entry.Entity);
		}

		foreach (var entity in entities)
		{
			if (TryGetStaticColliderTransform(world, entity, out var matrix, out var area) == false)
			{
				continue;
			}

			var capsule = world.GetComponent<CapsuleCollider>(entity);
			var accumulator = GetAccumulator(builders, area);
			if (accumulator.AddCylinder(capsule.Center, capsule.Radius, capsule.HalfHeight + capsule.Radius, matrix, regionMin, regionMax))
			{
				ColliderCount++;
			}
		}

		entities.Clear();
		foreach (var entry in world.View<MeshCollider>())
		{
			entities.Add(entry.Entity);
		}

		foreach (var entity in entities)
		{
			if (TryGetStaticColliderTransform(world, entity, out var matrix, out var area) == false)
			{
				continue;
			}

			ref var collider = ref world.GetComponent<MeshCollider>(entity);
			var mesh = collider.Mesh ?? (collider.MeshAsset.IsValid ? collider.MeshAsset.Asset : null);
			if (mesh is null)
			{
				continue;
			}

			var accumulator = GetAccumulator(builders, area);
			if (accumulator.AddMesh(mesh, matrix, regionMin, regionMax))
			{
				ColliderCount++;
			}
		}
	}

	private bool TryGetStaticColliderTransform(World world, Entity entity, out Matrix4x4 matrix, out byte area)
	{
		matrix = Matrix4x4.Identity;
		area = NavMeshAreas.Walkable;
		if (world.IsAlive(entity) == false ||
		    world.IsEnabled(entity) == false ||
		    world.HasComponent<CharacterController>(entity) ||
		    world.HasComponent<NavMeshObstacle>(entity))
		{
			return false;
		}

		if (world.HasComponent<Rigidbody>(entity))
		{
			var rigidbody = world.GetComponent<Rigidbody>(entity);
			if (rigidbody.BodyType != RigidbodyBodyType.Static || rigidbody.IsSensor)
			{
				return false;
			}
		}

		var layer = world.HasComponent<CollisionFilter>(entity)
			? world.GetComponent<CollisionFilter>(entity).Layer
			: CollisionFilter.DefaultLayer;
		if (layer > CollisionFilter.MaxLayer || (Settings.CollisionLayers & (1u << (int)layer)) == 0)
		{
			return false;
		}

		if (world.HasComponent<NavMeshArea>(entity))
		{
			area = world.GetComponent<NavMeshArea>(entity).Area;
			if (area > NavMeshAreas.Walkable)
			{
				area = NavMeshAreas.Walkable;
			}
		}

		return world.TryGetCurrentWorldMatrix(entity, out matrix);
	}

	private void CollectTerrains(World world, Vector3 regionMin, Vector3 regionMax)
	{
		var entities = new List<Entity>();
		foreach (var entry in world.View<TerrainComponent>())
		{
			entities.Add(entry.Entity);
		}

		foreach (var entity in entities)
		{
			if (world.IsEnabled(entity) == false ||
			    world.TryGetCurrentWorldMatrix(entity, out var localToWorld) == false ||
			    Matrix4x4.Invert(localToWorld, out var worldToLocal) == false)
			{
				continue;
			}

			var component = world.GetComponent<TerrainComponent>(entity);
			var runtime = new TerrainRuntimeData();
			if (runtime.EnsureSampling(component) == false)
			{
				continue;
			}

			var source = new TerrainSource(localToWorld, worldToLocal, runtime.ResolvedHeightScale, runtime.SampleSpacing);
			foreach (var tile in runtime.Tiles)
			{
				if (tile.HeightSamples.IsEmpty)
				{
					continue;
				}

				var minCorner = runtime.TileLayout.GetTileMinCorner(tile.Coordinate);
				var tileSource = new TerrainTileSource(minCorner, tile.HeightSamples.ToArray(), tile.SampleWidth, tile.SampleHeight);
				TransformBounds(
					new Vector3(minCorner.X, tile.LocalBoundsMin.Y, minCorner.Y),
					new Vector3(
						minCorner.X + (tile.SampleWidth - 1) * runtime.SampleSpacing.X,
						tile.LocalBoundsMax.Y,
						minCorner.Y + (tile.SampleHeight - 1) * runtime.SampleSpacing.Y),
					localToWorld,
					out var tileMin,
					out var tileMax);
				if (Overlaps(tileMin, tileMax, regionMin, regionMax) == false)
				{
					continue;
				}

				source.Tiles.Add(tileSource);
				source.WorldMin = Vector3.Min(source.WorldMin, tileMin);
				source.WorldMax = Vector3.Max(source.WorldMax, tileMax);
			}

			if (source.Tiles.Count > 0)
			{
				_terrains.Add(source);
			}
		}
	}

	private void CollectFoliage(World world, Dictionary<byte, MeshAccumulator> builders, Vector3 regionMin, Vector3 regionMax)
	{
		var shapes = new List<FoliageCollisionShape>();
		FoliageCollision.GetShapesInRegion(world, regionMin, regionMax, shapes);
		var accumulator = GetAccumulator(builders, NavMeshAreas.Walkable);
		foreach (var shape in shapes)
		{
			if (shape.Layer > CollisionFilter.MaxLayer || (Settings.CollisionLayers & (1u << (int)shape.Layer)) == 0)
			{
				continue;
			}

			var placed = Matrix4x4.CreateFromQuaternion(shape.Rotation) * Matrix4x4.CreateTranslation(shape.Position);
			var added = shape.Kind switch
			{
				FoliageCollisionShapeKind.Box => accumulator.AddBox(Vector3.Zero, shape.BoxHalfExtents, placed, regionMin, regionMax),
				FoliageCollisionShapeKind.Sphere => accumulator.AddCylinder(Vector3.Zero, shape.Radius, shape.Radius, placed, regionMin, regionMax),
				FoliageCollisionShapeKind.Capsule => accumulator.AddCylinder(Vector3.Zero, shape.Radius, shape.HalfHeight + shape.Radius, placed, regionMin, regionMax),
				FoliageCollisionShapeKind.Mesh => shape.Mesh is not null && accumulator.AddMesh(shape.Mesh, shape.MeshToWorld, regionMin, regionMax),
				_ => false
			};
			if (added)
			{
				FoliageShapeCount++;
			}
		}
	}

	private static MeshAccumulator GetAccumulator(Dictionary<byte, MeshAccumulator> builders, byte area)
	{
		if (builders.TryGetValue(area, out var accumulator) == false)
		{
			accumulator = new MeshAccumulator();
			builders.Add(area, accumulator);
		}

		return accumulator;
	}

	internal static bool Overlaps(Vector3 aMin, Vector3 aMax, Vector3 bMin, Vector3 bMax)
	{
		return aMin.X <= bMax.X &&
		       aMax.X >= bMin.X &&
		       aMin.Y <= bMax.Y &&
		       aMax.Y >= bMin.Y &&
		       aMin.Z <= bMax.Z &&
		       aMax.Z >= bMin.Z;
	}

	internal static void TransformBounds(Vector3 min, Vector3 max, in Matrix4x4 transform, out Vector3 transformedMin, out Vector3 transformedMax)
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

	/// <summary>World-space triangles of one area, with DotRecast's chunked index for tile lookups.</summary>
	internal sealed class InputMesh
	{
		public InputMesh(RcTriMesh mesh, byte area, Vector3 min, Vector3 max)
		{
			Mesh = mesh;
			Area = area;
			Min = min;
			Max = max;
		}

		public RcTriMesh Mesh { get; }

		public byte Area { get; }

		public Vector3 Min { get; }

		public Vector3 Max { get; }
	}

	/// <summary>A terrain's heights, triangulated tile by tile during the bake.</summary>
	internal sealed class TerrainSource
	{
		public TerrainSource(Matrix4x4 localToWorld, Matrix4x4 worldToLocal, float heightScale, Vector2 sampleSpacing)
		{
			LocalToWorld = localToWorld;
			WorldToLocal = worldToLocal;
			HeightScale = heightScale;
			SampleSpacing = sampleSpacing;
		}

		public Matrix4x4 LocalToWorld { get; }

		public Matrix4x4 WorldToLocal { get; }

		public float HeightScale { get; }

		public Vector2 SampleSpacing { get; }

		public List<TerrainTileSource> Tiles { get; } = new();

		public Vector3 WorldMin { get; set; } = new(float.MaxValue);

		public Vector3 WorldMax { get; set; } = new(float.MinValue);
	}

	/// <param name="MinCorner">The tile's first sample in the terrain's local X and Z.</param>
	/// <param name="Heights">Heights from 0 to 1, row by row along Z.</param>
	internal sealed record TerrainTileSource(Vector2 MinCorner, float[] Heights, int SampleWidth, int SampleHeight);

	private sealed class MeshAccumulator
	{
		private readonly List<float> _vertices = new();
		private readonly List<int> _triangles = new();

		public Vector3 Min { get; private set; } = new(float.MaxValue);

		public Vector3 Max { get; private set; } = new(float.MinValue);

		public int TriangleCount => _triangles.Count / 3;

		public bool AddBox(Vector3 center, Vector3 halfExtents, Matrix4x4 matrix, Vector3 regionMin, Vector3 regionMax)
		{
			Span<Vector3> corners = stackalloc Vector3[8];
			var extents = Vector3.Abs(halfExtents);
			for (var i = 0; i < 8; i++)
			{
				var local = center + new Vector3(
					(i & 1) == 0 ? -extents.X : extents.X,
					(i & 2) == 0 ? -extents.Y : extents.Y,
					(i & 4) == 0 ? -extents.Z : extents.Z);
				corners[i] = Vector3.Transform(local, matrix);
			}

			if (OverlapsRegion(corners, regionMin, regionMax) == false)
			{
				return false;
			}

			var first = AddVertices(corners);
			ReadOnlySpan<int> faces =
			[
				0, 2, 3, 0, 3, 1,
				4, 5, 7, 4, 7, 6,
				0, 1, 5, 0, 5, 4,
				2, 6, 7, 2, 7, 3,
				0, 4, 6, 0, 6, 2,
				1, 3, 7, 1, 7, 5
			];
			AddTriangles(first, faces);

			return true;
		}

		/// <summary>An upright prism of <see cref="CylinderSegments"/> sides along the local Y axis, standing in for spheres and capsules.</summary>
		public bool AddCylinder(Vector3 center, float radius, float halfHeight, Matrix4x4 matrix, Vector3 regionMin, Vector3 regionMax)
		{
			if (radius <= 0.0f || halfHeight <= 0.0f)
			{
				return false;
			}

			Span<Vector3> points = stackalloc Vector3[CylinderSegments * 2];
			for (var i = 0; i < CylinderSegments; i++)
			{
				var angle = i / (float)CylinderSegments * MathF.Tau;
				var offset = new Vector3(MathF.Cos(angle) * radius, 0.0f, MathF.Sin(angle) * radius);
				points[i] = Vector3.Transform(center + offset - Vector3.UnitY * halfHeight, matrix);
				points[i + CylinderSegments] = Vector3.Transform(center + offset + Vector3.UnitY * halfHeight, matrix);
			}

			if (OverlapsRegion(points, regionMin, regionMax) == false)
			{
				return false;
			}

			var first = AddVertices(points);
			for (var i = 0; i < CylinderSegments; i++)
			{
				var next = (i + 1) % CylinderSegments;
				AddTriangle(first + i, first + next, first + next + CylinderSegments);
				AddTriangle(first + i, first + next + CylinderSegments, first + i + CylinderSegments);
			}

			for (var i = 1; i < CylinderSegments - 1; i++)
			{
				AddTriangle(first, first + i, first + i + 1);
				AddTriangle(first + CylinderSegments, first + CylinderSegments + i + 1, first + CylinderSegments + i);
			}

			return true;
		}

		public bool AddMesh(Mesh mesh, Matrix4x4 matrix, Vector3 regionMin, Vector3 regionMax)
		{
			var vertices = mesh.Vertices;
			var indices = mesh.Indices;
			if (vertices.Length == 0 || indices.Length < 3)
			{
				return false;
			}

			var transformed = new Vector3[vertices.Length];
			for (var i = 0; i < vertices.Length; i++)
			{
				var vertex = vertices[i];
				transformed[i] = Vector3.Transform(new Vector3(vertex.X, vertex.Y, vertex.Z), matrix);
			}

			if (OverlapsRegion(transformed, regionMin, regionMax) == false)
			{
				return false;
			}

			var first = AddVertices(transformed);
			var triangleCount = indices.Length / 3;
			for (var i = 0; i < triangleCount; i++)
			{
				AddTriangle(
					first + (int)indices[i * 3],
					first + (int)indices[i * 3 + 1],
					first + (int)indices[i * 3 + 2]);
			}

			return true;
		}

		public InputMesh Build(byte area)
		{
			return new InputMesh(new RcTriMesh(_vertices.ToArray(), _triangles.ToArray()), area, Min, Max);
		}

		private static bool OverlapsRegion(ReadOnlySpan<Vector3> points, Vector3 regionMin, Vector3 regionMax)
		{
			var min = new Vector3(float.MaxValue);
			var max = new Vector3(float.MinValue);
			foreach (var point in points)
			{
				min = Vector3.Min(min, point);
				max = Vector3.Max(max, point);
			}

			return Overlaps(min, max, regionMin, regionMax);
		}

		private int AddVertices(ReadOnlySpan<Vector3> points)
		{
			var first = _vertices.Count / 3;
			foreach (var point in points)
			{
				_vertices.Add(point.X);
				_vertices.Add(point.Y);
				_vertices.Add(point.Z);
				Min = Vector3.Min(Min, point);
				Max = Vector3.Max(Max, point);
			}

			return first;
		}

		private void AddTriangles(int first, ReadOnlySpan<int> faces)
		{
			for (var i = 0; i < faces.Length; i += 3)
			{
				AddTriangle(first + faces[i], first + faces[i + 1], first + faces[i + 2]);
			}
		}

		private void AddTriangle(int a, int b, int c)
		{
			_triangles.Add(a);
			_triangles.Add(b);
			_triangles.Add(c);
		}
	}
}
