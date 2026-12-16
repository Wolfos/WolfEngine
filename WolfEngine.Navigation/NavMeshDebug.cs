using System.Numerics;
using DotRecast.Detour;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

internal enum NavMeshDebugLineKind
{
	/// <summary>An edge between two polygons.</summary>
	PolygonEdge,

	/// <summary>An edge of the walkable area, along a wall or drop.</summary>
	Boundary,

	/// <summary>An off-mesh link, as an arc from start to end.</summary>
	OffMeshLink,

	/// <summary>The outline of an obstacle cut into the navmesh.</summary>
	Obstacle,

	/// <summary>A segment of an agent's path ahead.</summary>
	AgentPath
}

internal readonly record struct NavMeshDebugLine(Vector3 Start, Vector3 End, NavMeshDebugLineKind Kind);

/// <summary>Lines to draw a world's loaded navmesh with, for the editor's debug view and tests.</summary>
internal static class NavMeshDebug
{
	private const float LiftMeters = 0.05f;

	/// <summary>
	/// Appends the navmesh's polygon edges, boundaries, off-mesh links, obstacles and agent paths within
	/// <paramref name="radius"/> metres of <paramref name="center"/>, stopping at <paramref name="maxLines"/>.
	/// </summary>
	/// <returns>How many lines were appended.</returns>
	public static int CollectLines(World world, Vector3 center, float radius, int maxLines, List<NavMeshDebugLine> lines)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(lines);

		if (NavigationWorldRegistry.GetOrLoad(world) is not { } runtime)
		{
			return 0;
		}

		var start = lines.Count;
		var radiusSquared = radius * radius;
		var lift = Vector3.UnitY * LiftMeters;
		var navMesh = runtime.NavMesh;
		runtime.EnsureTiles(center - new Vector3(radius), center + new Vector3(radius));
		for (var tileIndex = 0; tileIndex < navMesh.GetMaxTiles() && lines.Count - start < maxLines; tileIndex++)
		{
			var tile = navMesh.GetTile(tileIndex);
			if (tile?.data?.header is not { } header ||
			    DistanceSquaredToBox(center, header.bmin.X, header.bmin.Z, header.bmax.X, header.bmax.Z) > radiusSquared)
			{
				continue;
			}

			var vertices = tile.data.verts;
			for (var polygonIndex = 0; polygonIndex < header.polyCount; polygonIndex++)
			{
				var polygon = tile.data.polys[polygonIndex];
				if (polygon.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION)
				{
					continue;
				}

				for (var edge = 0; edge < polygon.vertCount; edge++)
				{
					var next = (edge + 1) % polygon.vertCount;
					var a = ReadVertex(vertices, polygon.verts[edge]) + lift;
					var b = ReadVertex(vertices, polygon.verts[next]) + lift;
					var neighbour = polygon.neis[edge];
					if (neighbour != 0 && (neighbour & DtDetour.DT_EXT_LINK) == 0 && neighbour - 1 < polygonIndex)
					{
						continue;
					}

					var kind = neighbour == 0 ? NavMeshDebugLineKind.Boundary : NavMeshDebugLineKind.PolygonEdge;
					lines.Add(new NavMeshDebugLine(a, b, kind));
				}
			}
		}

		foreach (var (_, link) in runtime.Links)
		{
			if (Vector3.DistanceSquared(link.Start, center) > radiusSquared)
			{
				continue;
			}

			AddArc(lines, link.Start + lift, link.End + lift);
		}

		foreach (var obstacle in runtime.Obstacles)
		{
			if (Vector3.DistanceSquared(obstacle.Center, center) > radiusSquared)
			{
				continue;
			}

			AddObstacle(lines, obstacle);
		}

		if (runtime.Crowd is { } crowd)
		{
			foreach (var (_, state) in crowd.Agents)
			{
				var agent = state.Agent;
				var previous = NavMeshBuilder.ToVector3(agent.npos) + lift;
				for (var i = 0; i < agent.ncorners; i++)
				{
					var corner = NavMeshBuilder.ToVector3(agent.corners[i].pos) + lift;
					lines.Add(new NavMeshDebugLine(previous, corner, NavMeshDebugLineKind.AgentPath));
					previous = corner;
				}
			}
		}

		return lines.Count - start;
	}

	private static void AddArc(List<NavMeshDebugLine> lines, Vector3 start, Vector3 end)
	{
		const int segments = 8;
		var height = MathF.Max(0.5f, Vector3.Distance(start, end) * 0.25f);
		var previous = start;
		for (var i = 1; i <= segments; i++)
		{
			var t = i / (float)segments;
			var point = Vector3.Lerp(start, end, t) + Vector3.UnitY * (height * 4.0f * t * (1.0f - t));
			lines.Add(new NavMeshDebugLine(previous, point, NavMeshDebugLineKind.OffMeshLink));
			previous = point;
		}
	}

	private static void AddObstacle(List<NavMeshDebugLine> lines, in NavMeshObstaclePlacement obstacle)
	{
		Span<Vector3> corners = stackalloc Vector3[8];
		if (obstacle.Shape == NavMeshObstacleShape.Cylinder)
		{
			var bottom = obstacle.Center - Vector3.UnitY * (obstacle.Height * 0.5f);
			for (var i = 0; i < corners.Length; i++)
			{
				var angle = i / (float)corners.Length * MathF.Tau;
				corners[i] = bottom + new Vector3(MathF.Cos(angle), 0.0f, MathF.Sin(angle)) * obstacle.Radius;
			}

			for (var i = 0; i < corners.Length; i++)
			{
				var next = corners[(i + 1) % corners.Length];
				lines.Add(new NavMeshDebugLine(corners[i], next, NavMeshDebugLineKind.Obstacle));
				lines.Add(new NavMeshDebugLine(corners[i], corners[i] + Vector3.UnitY * obstacle.Height, NavMeshDebugLineKind.Obstacle));
			}

			return;
		}

		var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, obstacle.Yaw);
		for (var i = 0; i < 8; i++)
		{
			var local = new Vector3(
				(i & 1) == 0 ? -obstacle.HalfExtents.X : obstacle.HalfExtents.X,
				(i & 2) == 0 ? -obstacle.HalfExtents.Y : obstacle.HalfExtents.Y,
				(i & 4) == 0 ? -obstacle.HalfExtents.Z : obstacle.HalfExtents.Z);
			corners[i] = obstacle.Center + Vector3.Transform(local, rotation);
		}

		ReadOnlySpan<int> edges = [0, 1, 1, 5, 5, 4, 4, 0, 2, 3, 3, 7, 7, 6, 6, 2, 0, 2, 1, 3, 5, 7, 4, 6];
		for (var i = 0; i < edges.Length; i += 2)
		{
			lines.Add(new NavMeshDebugLine(corners[edges[i]], corners[edges[i + 1]], NavMeshDebugLineKind.Obstacle));
		}
	}

	private static Vector3 ReadVertex(float[] vertices, int index)
	{
		return new Vector3(vertices[index * 3], vertices[index * 3 + 1], vertices[index * 3 + 2]);
	}

	private static float DistanceSquaredToBox(Vector3 point, float minX, float minZ, float maxX, float maxZ)
	{
		var dx = MathF.Max(0.0f, MathF.Max(minX - point.X, point.X - maxX));
		var dz = MathF.Max(0.0f, MathF.Max(minZ - point.Z, point.Z - maxZ));

		return dx * dx + dz * dz;
	}
}
