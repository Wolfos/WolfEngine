using System.Numerics;
using System.Runtime.CompilerServices;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

/// <summary>Holds each world's loaded navmesh, reloading it when the world's surface points at a different bake.</summary>
internal static class NavigationWorldRegistry
{
	private static readonly Lock SyncRoot = new();
	private static readonly ConditionalWeakTable<World, Entry> Entries = new();

	public static NavMeshRuntime? GetOrLoad(World world)
	{
		if (TryFindSurface(world, out var surface) == false ||
		    surface.NavMesh.Asset is not { } data ||
		    data.Layers is null)
		{
			Remove(world);
			return null;
		}

		lock (SyncRoot)
		{
			if (Entries.TryGetValue(world, out var entry) &&
			    ReferenceEquals(entry.Runtime.Data, data) &&
			    entry.Runtime.Data.BuildId == data.BuildId)
			{
				if (ReferenceEquals(entry.AreaCosts, surface.AreaCosts) == false)
				{
					entry.AreaCosts = surface.AreaCosts;
					entry.Runtime.SetAreaCosts(surface.AreaCosts);
				}

				return entry.Runtime;
			}

			var runtime = new NavMeshRuntime(data, surface.AreaCosts, surface.MaxObstacles);
			Entries.AddOrUpdate(world, new Entry(runtime, surface.AreaCosts));

			return runtime;
		}
	}

	public static NavMeshRuntime? TryGetLoaded(World world)
	{
		lock (SyncRoot)
		{
			return Entries.TryGetValue(world, out var entry) ? entry.Runtime : null;
		}
	}

	public static void Remove(World world)
	{
		lock (SyncRoot)
		{
			Entries.Remove(world);
		}
	}

	/// <summary>Reads the world's off-mesh links and obstacles and hands them to the runtime, which rebuilds what changed.</summary>
	public static void SynchronizeLinksAndObstacles(World world, NavMeshRuntime runtime)
	{
		var links = new Dictionary<Entity, NavMeshLinkPlacement>();
		var entities = new List<Entity>();
		foreach (var entry in world.View<NavMeshOffMeshLink>())
		{
			entities.Add(entry.Entity);
		}

		foreach (var entity in entities)
		{
			if (world.IsEnabled(entity) == false ||
			    world.TryGetCurrentWorldMatrix(entity, out var matrix) == false)
			{
				continue;
			}

			var link = world.GetComponent<NavMeshOffMeshLink>(entity);
			var start = matrix.Translation;
			var end = start + link.EndOffset;
			if (link.End.IsValid &&
			    world.IsAlive(link.End) &&
			    world.TryGetCurrentWorldMatrix(link.End, out var endMatrix))
			{
				end = endMatrix.Translation;
			}

			links.Add(entity, new NavMeshLinkPlacement(
				start,
				end,
				link.Radius > 0.0f ? link.Radius : 0.5f,
				link.Bidirectional,
				link.Area == NavMeshAreas.NotWalkable ? NavMeshAreas.Walkable : link.Area));
		}

		runtime.SetLinks(links);

		var obstacles = new Dictionary<Entity, NavMeshObstaclePlacement>();
		var thresholds = new Dictionary<Entity, float>();
		entities.Clear();
		foreach (var entry in world.View<NavMeshObstacle>())
		{
			entities.Add(entry.Entity);
		}

		foreach (var entity in entities)
		{
			if (world.IsEnabled(entity) == false ||
			    world.TryGetCurrentWorldMatrix(entity, out var matrix) == false)
			{
				continue;
			}

			var obstacle = world.GetComponent<NavMeshObstacle>(entity);
			obstacles.Add(entity, CreatePlacement(obstacle, matrix));
			thresholds.Add(entity, obstacle.MoveThreshold);
		}

		runtime.SetObstacles(
			obstacles,
			(entity, previous, current) => HasMoved(previous, current, MathF.Max(0.001f, thresholds[entity])));
	}

	internal static NavMeshObstaclePlacement CreatePlacement(in NavMeshObstacle obstacle, Matrix4x4 matrix)
	{
		var center = Vector3.Transform(obstacle.Center, matrix);
		if (Matrix4x4.Decompose(matrix, out var scale, out var rotation, out _) == false)
		{
			scale = Vector3.One;
			rotation = Quaternion.Identity;
		}

		scale = Vector3.Abs(scale);
		var axisX = Vector3.Transform(Vector3.UnitX, rotation);
		var yaw = MathF.Atan2(-axisX.Z, axisX.X);
		var halfExtents = Vector3.Abs(obstacle.Size) * scale * 0.5f;
		var radius = MathF.Abs(obstacle.Radius) * MathF.Max(scale.X, scale.Z);
		var height = MathF.Abs(obstacle.Height) * scale.Y;

		return new NavMeshObstaclePlacement(obstacle.Shape, center, halfExtents, yaw, radius, height);
	}

	internal static bool HasMoved(in NavMeshObstaclePlacement previous, in NavMeshObstaclePlacement current, float threshold)
	{
		if (previous.Shape != current.Shape ||
		    Vector3.Distance(previous.HalfExtents, current.HalfExtents) > threshold ||
		    MathF.Abs(previous.Radius - current.Radius) > threshold ||
		    MathF.Abs(previous.Height - current.Height) > threshold ||
		    Vector3.Distance(previous.Center, current.Center) > threshold)
		{
			return true;
		}

		if (current.Shape == NavMeshObstacleShape.Cylinder)
		{
			return false;
		}

		var turn = MathF.Abs(MathF.IEEERemainder(previous.Yaw - current.Yaw, MathF.Tau));
		var reach = new Vector2(current.HalfExtents.X, current.HalfExtents.Z).Length();

		return turn * reach > threshold;
	}

	internal static bool TryFindSurface(World world, out NavMeshSurface surface)
	{
		foreach (var entry in world.View<NavMeshSurface>())
		{
			if (world.IsEnabled(entry.Entity) && entry.First.NavMesh.IsValid)
			{
				surface = entry.First;
				return true;
			}
		}

		surface = default;
		return false;
	}

	private sealed class Entry
	{
		public Entry(NavMeshRuntime runtime, float[]? areaCosts)
		{
			Runtime = runtime;
			AreaCosts = areaCosts;
		}

		public NavMeshRuntime Runtime { get; }

		public float[]? AreaCosts { get; set; }
	}
}
