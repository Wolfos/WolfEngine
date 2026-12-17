using System.Numerics;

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

/// <summary>A path found by <see cref="INavigationService.FindPath"/>. Reuse one per caller to avoid allocating.</summary>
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

/// <summary>A point on the navmesh, from <see cref="INavigationService.TryGetNearest"/>.</summary>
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
