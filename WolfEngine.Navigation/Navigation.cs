using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

public enum NavMeshPathStatus
{
	/// <summary>No path: the world has no navmesh, or an end is not near it.</summary>
	Invalid,

	/// <summary>The path reaches the destination.</summary>
	Complete,

	/// <summary>The destination can't be reached; the path ends at the closest point it can get to.</summary>
	Partial
}

/// <summary>A path found by <see cref="Navigation.FindPath"/>. Reuse one per caller to avoid allocating.</summary>
public sealed class NavMeshPath
{
	/// <summary>The corners to walk through, from the start to the end, both snapped onto the navmesh.</summary>
	public List<Vector3> Corners { get; } = new();

	public NavMeshPathStatus Status { get; internal set; }

	/// <summary>The length of the path in metres.</summary>
	public float Length
	{
		get
		{
			var length = 0.0f;
			for (var i = 1; i < Corners.Count; i++)
			{
				length += Vector3.Distance(Corners[i - 1], Corners[i]);
			}

			return length;
		}
	}
}

/// <summary>A point on the navmesh, from <see cref="Navigation.TryGetNearest"/>.</summary>
/// <param name="Position">The closest navmesh point.</param>
/// <param name="Distance">How far it is from the point asked about.</param>
public readonly record struct NavMeshHit(Vector3 Position, float Distance);

/// <summary>A world's loaded navmesh as of its last navigation update.</summary>
public readonly record struct NavMeshState(
	bool IsLoaded,
	Guid BuildId,
	int TileLayerCount,
	int TileCount,
	int PolygonCount,
	int ObstacleCount,
	int LinkCount,
	int AgentCount,
	bool ObstaclesUpToDate);

/// <summary>
/// Path queries on a world's navmesh, the one its <see cref="NavMeshSurface"/> holds. Use them from the thread that
/// updates the world. The navmesh loads on first use. See docs/navigation.md.
/// </summary>
/// <example>
/// <code>
/// if (Navigation.TryGetNearest(world, clickPoint, 5.0f, out var hit))
/// {
/// 	Navigation.FindPath(world, npcPosition, hit.Position, _path);
/// }
/// </code>
/// </example>
public static class Navigation
{
	/// <summary>How far above and below a point the navmesh is searched for it, in metres, when no range is given.</summary>
	public const float DefaultVerticalSearch = 4.0f;

	/// <summary>
	/// Finds the shortest path between two points, as corners pulled tight around walls (the funnel algorithm), so it
	/// needs no further smoothing to walk. Both points are first snapped to the navmesh within
	/// <paramref name="searchRange"/> metres.
	/// </summary>
	/// <returns>The path's status, also in <see cref="NavMeshPath.Status"/>.</returns>
	public static NavMeshPathStatus FindPath(World world, Vector3 start, Vector3 end, NavMeshPath path, float searchRange = 2.0f)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(path);

		path.Corners.Clear();
		if (NavigationWorldRegistry.GetOrLoad(world) is not { } runtime)
		{
			path.Status = NavMeshPathStatus.Invalid;
			return path.Status;
		}

		path.Status = runtime.FindPath(start, end, SearchExtents(searchRange), path.Corners);

		return path.Status;
	}

	/// <summary>
	/// The closest navmesh point to <paramref name="position"/> within <paramref name="maxDistance"/> metres horizontally
	/// and <see cref="DefaultVerticalSearch"/> vertically, like A* Pathfinding's <c>AstarPath.GetNearest</c>.
	/// </summary>
	public static bool TryGetNearest(World world, Vector3 position, float maxDistance, out NavMeshHit hit)
	{
		ArgumentNullException.ThrowIfNull(world);

		hit = default;
		if (NavigationWorldRegistry.GetOrLoad(world) is not { } runtime)
		{
			return false;
		}

		var extents = new Vector3(maxDistance, MathF.Max(maxDistance, DefaultVerticalSearch), maxDistance);
		if (runtime.TryFindNearest(position, extents, out _, out var point) == false)
		{
			return false;
		}

		hit = new NavMeshHit(point, Vector3.Distance(point, position));
		var horizontal = new Vector2(point.X - position.X, point.Z - position.Z).Length();

		// Detour picks the nearest polygon among those whose bounds touch the search box, so its point can lie outside it.
		return horizontal <= maxDistance && MathF.Abs(point.Y - position.Y) <= extents.Y;
	}

	/// <summary>
	/// Walks a straight line along the navmesh from <paramref name="start"/> towards <paramref name="end"/> and reports
	/// whether a wall or the navmesh's edge is in the way, and where.
	/// </summary>
	public static bool Raycast(World world, Vector3 start, Vector3 end, out Vector3 hitPoint, out Vector3 hitNormal)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (NavigationWorldRegistry.GetOrLoad(world) is not { } runtime)
		{
			hitPoint = start;
			hitNormal = Vector3.Zero;
			return true;
		}

		return runtime.Raycast(start, end, SearchExtents(2.0f), out hitPoint, out hitNormal);
	}

	/// <summary>The world's navmesh, loading it from its <see cref="NavMeshSurface"/> if it isn't yet.</summary>
	public static NavMeshState GetState(World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (NavigationWorldRegistry.GetOrLoad(world) is not { } runtime)
		{
			return default;
		}

		var tiles = 0;
		var polygons = 0;
		for (var i = 0; i < runtime.NavMesh.GetMaxTiles(); i++)
		{
			var tile = runtime.NavMesh.GetTile(i);
			if (tile?.data?.header is null)
			{
				continue;
			}

			tiles++;
			polygons += tile.data.header.polyCount;
		}

		return new NavMeshState(
			true,
			runtime.Data.BuildId,
			runtime.Data.Layers.Count,
			tiles,
			polygons,
			runtime.ObstacleCount,
			runtime.LinkCount,
			runtime.Crowd?.AgentCount ?? 0,
			runtime.IsUpToDate);
	}

	/// <summary>
	/// Loads the world's navmesh and brings its off-mesh links and obstacles up to date at once, cutting every pending
	/// obstacle. <see cref="NavigationSystem"/> does this each frame in Play mode; call it after changing them outside
	/// it, such as in a tool or a test.
	/// </summary>
	public static void Synchronize(World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (NavigationWorldRegistry.GetOrLoad(world) is not { } runtime)
		{
			return;
		}

		NavigationWorldRegistry.SynchronizeLinksAndObstacles(world, runtime);
		runtime.Update(int.MaxValue);
	}

	/// <summary>Forgets the world's loaded navmesh, such as when the world is destroyed.</summary>
	public static void Unload(World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		NavigationWorldRegistry.Remove(world);
	}

	private static Vector3 SearchExtents(float range)
	{
		var horizontal = float.IsFinite(range) && range > 0.0f ? range : 2.0f;

		return new Vector3(horizontal, MathF.Max(horizontal, DefaultVerticalSearch), horizontal);
	}
}
