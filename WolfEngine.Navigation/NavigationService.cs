using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

/// <summary>
/// Path queries on a world's navmesh, the one its <see cref="NavMeshSurface"/> holds. Use them from the thread that
/// updates the world. The navmesh loads on first use, so the queries also work outside Play mode. The engine registers
/// an implementation, and a gameplay module can register its own in its place. See docs/navigation.md.
/// </summary>
/// <example>
/// <code>
/// if (_navigation.TryGetNearest(world, clickPoint, 5.0f, out var hit))
/// {
/// 	_navigation.FindPath(world, npcPosition, hit.Position, _path);
/// }
/// </code>
/// </example>
public interface INavigationService
{
	/// <summary>
	/// Finds the shortest path between two points, as corners pulled tight around walls (the funnel algorithm), so it
	/// needs no further smoothing to walk. Both points are first snapped to the navmesh within
	/// <paramref name="searchRange"/> metres horizontally, and at least 4 metres vertically.
	/// </summary>
	/// <param name="path">Receives the corners and the status; its previous corners are cleared.</param>
	/// <returns>The path's status, also in <see cref="NavMeshPath.Status"/>.</returns>
	NavMeshPathStatus FindPath(World world, Vector3 start, Vector3 end, NavMeshPath path, float searchRange = 2.0f);

	/// <summary>
	/// The closest navmesh point to <paramref name="position"/> within <paramref name="maxDistance"/> metres horizontally
	/// and 4 metres, or <paramref name="maxDistance"/> if that is more, vertically, like A* Pathfinding's
	/// <c>AstarPath.GetNearest</c>.
	/// </summary>
	/// <returns>False when the world has no navmesh or no navmesh point is that close.</returns>
	bool TryGetNearest(World world, Vector3 position, float maxDistance, out NavMeshHit hit);

	/// <summary>
	/// Walks a straight line along the navmesh from <paramref name="start"/> towards <paramref name="end"/> and reports
	/// whether a wall or the navmesh's edge is in the way, and where.
	/// </summary>
	/// <returns>True when something is in the way, and also when the world has no navmesh.</returns>
	bool Raycast(World world, Vector3 start, Vector3 end, out Vector3 hitPoint, out Vector3 hitNormal);

	/// <summary>The world's navmesh, loading it from its <see cref="NavMeshSurface"/> if it isn't yet.</summary>
	/// <returns>The default state, with <see cref="NavMeshState.IsLoaded"/> false, when the world has no navmesh.</returns>
	NavMeshState GetState(World world);

	/// <summary>
	/// Loads the world's navmesh and brings its off-mesh links and obstacles up to date at once, cutting every pending
	/// obstacle. <see cref="NavigationSystem"/> does this each frame in Play mode, a few tiles at a time; call it after
	/// placing or moving obstacles when the next query has to see them, or outside Play mode, such as in a test.
	/// </summary>
	void Synchronize(World world);
}

/// <summary>The engine's <see cref="INavigationService"/>, over the navmeshes <see cref="NavigationWorldRegistry"/> keeps.</summary>
internal sealed class NavigationService : INavigationService
{
	/// <summary>How far above and below a point the navmesh is searched for it, in metres, when no range is given.</summary>
	internal const float DefaultVerticalSearch = 4.0f;

	public NavMeshPathStatus FindPath(World world, Vector3 start, Vector3 end, NavMeshPath path, float searchRange = 2.0f)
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

	public bool TryGetNearest(World world, Vector3 position, float maxDistance, out NavMeshHit hit)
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

	public bool Raycast(World world, Vector3 start, Vector3 end, out Vector3 hitPoint, out Vector3 hitNormal)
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

	public NavMeshState GetState(World world)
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

	public void Synchronize(World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (NavigationWorldRegistry.GetOrLoad(world) is not { } runtime)
		{
			return;
		}

		NavigationWorldRegistry.SynchronizeLinksAndObstacles(world, runtime);
		runtime.Update(int.MaxValue);
	}

	private static Vector3 SearchExtents(float range)
	{
		var horizontal = float.IsFinite(range) && range > 0.0f ? range : 2.0f;

		return new Vector3(horizontal, MathF.Max(horizontal, DefaultVerticalSearch), horizontal);
	}
}
