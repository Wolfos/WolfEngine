using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.TileCache;
using DotRecast.Detour.TileCache.Io.Compress;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

/// <summary>An off-mesh link as the runtime places it into tiles.</summary>
internal readonly record struct NavMeshLinkPlacement(Vector3 Start, Vector3 End, float Radius, bool Bidirectional, byte Area);

/// <summary>An obstacle as it was last cut into the navmesh.</summary>
internal readonly record struct NavMeshObstaclePlacement(NavMeshObstacleShape Shape, Vector3 Center, Vector3 HalfExtents, float Yaw, float Radius, float Height);

/// <summary>
/// One world's loaded navmesh: a DotRecast tile cache holding the baked layers, the Detour navmesh built from them, a
/// query, and the crowd that moves agents. Tiles are rebuilt from their layers when obstacles or off-mesh links change.
/// </summary>
internal sealed class NavMeshRuntime : IDtTileCacheMeshProcess
{
	internal const int MaximumPathPolygons = 4096;
	internal const int MaximumCorners = 512;

	private readonly DtTileCache _tileCache;
	private readonly Dictionary<Entity, NavMeshLinkPlacement> _links = new();
	private readonly Dictionary<Entity, (long Reference, NavMeshObstaclePlacement Placement)> _obstacles = new();
	private readonly HashSet<(int X, int Z)> _dirtyTiles = new();
	private readonly long[] _pathScratch = new long[MaximumPathPolygons];
	private readonly DtStraightPath[] _cornerScratch = new DtStraightPath[MaximumCorners];

	public NavMeshRuntime(NavMeshData data, float[]? areaCosts, int maxObstacles)
	{
		Data = data ?? throw new ArgumentNullException(nameof(data));
		Settings = data.Settings.Sanitized();
		var tileSize = Settings.TileSizeCells * Settings.CellSize;
		var maxTiles = Math.Max(1, NextPowerOfTwo(data.Layers.Count + 1));
		var origin = NavMeshBuilder.ToRc(data.Origin);

		var navMeshParams = new DtNavMeshParams
		{
			orig = origin,
			tileWidth = tileSize,
			tileHeight = tileSize,
			maxTiles = maxTiles,
			maxPolys = 1 << 14
		};
		NavMesh = new DtNavMesh();
		NavMesh.Init(navMeshParams, 6);

		var tileCacheParams = new DtTileCacheParams
		{
			orig = origin,
			cs = Settings.CellSize,
			ch = Settings.CellHeight,
			width = Settings.TileSizeCells,
			height = Settings.TileSizeCells,
			walkableHeight = Settings.AgentHeight,
			walkableRadius = Settings.AgentRadius,
			walkableClimb = Settings.AgentMaxClimb,
			maxSimplificationError = Settings.EdgeMaxError,
			maxTiles = maxTiles,
			maxObstacles = Math.Max(1, maxObstacles)
		};
		_tileCache = new DtTileCache(
			tileCacheParams,
			NavMeshBuilder.StorageParams,
			NavMesh,
			DtTileCacheCompressorFactory.Shared.Create(0),
			this);

		foreach (var layer in data.Layers)
		{
			var reference = _tileCache.AddTile(layer.Data, 0);
			if (reference != 0)
			{
				_tileCache.BuildNavMeshTile(reference);
			}
		}

		Query = new DtNavMeshQuery(NavMesh);
		Filter = CreateFilter(areaCosts);
	}

	public NavMeshData Data { get; }

	public NavMeshBuildSettings Settings { get; }

	public DtNavMesh NavMesh { get; }

	public DtNavMeshQuery Query { get; }

	public DtQueryDefaultFilter Filter { get; private set; }

	public NavMeshCrowd? Crowd { get; set; }

	public int ObstacleCount => _obstacles.Count;

	public int LinkCount => _links.Count;

	/// <summary>Whether every obstacle change has been cut into the navmesh.</summary>
	public bool IsUpToDate { get; private set; } = true;

	public float TileSizeMeters => Settings.TileSizeCells * Settings.CellSize;

	public void SetAreaCosts(float[]? areaCosts)
	{
		Filter = CreateFilter(areaCosts);
	}

	public bool TryGetLink(Entity entity, out NavMeshLinkPlacement link)
	{
		return _links.TryGetValue(entity, out link);
	}

	public IEnumerable<KeyValuePair<Entity, NavMeshLinkPlacement>> Links => _links;

	public IEnumerable<NavMeshObstaclePlacement> Obstacles => _obstacles.Values.Select(entry => entry.Placement);

	/// <summary>Adds, moves or removes off-mesh links so they match <paramref name="links"/>, rebuilding the tiles they start in.</summary>
	public void SetLinks(IReadOnlyDictionary<Entity, NavMeshLinkPlacement> links)
	{
		var removed = new List<Entity>();
		foreach (var (entity, existing) in _links)
		{
			if (links.TryGetValue(entity, out var current) == false || current != existing)
			{
				removed.Add(entity);
				MarkTilesDirty(existing);
			}
		}

		foreach (var entity in removed)
		{
			_links.Remove(entity);
		}

		foreach (var (entity, link) in links)
		{
			if (_links.ContainsKey(entity))
			{
				continue;
			}

			_links.Add(entity, link);
			MarkTilesDirty(link);
		}

		if (_dirtyTiles.Count == 0)
		{
			return;
		}

		foreach (var (x, z) in _dirtyTiles)
		{
			foreach (var reference in _tileCache.GetTilesAt(x, z))
			{
				_tileCache.BuildNavMeshTile(reference);
			}
		}

		_dirtyTiles.Clear();
	}

	/// <summary>Cuts, moves or removes obstacles so they match <paramref name="obstacles"/>. The cuts land over the next updates.</summary>
	public void SetObstacles(IReadOnlyDictionary<Entity, NavMeshObstaclePlacement> obstacles, Func<Entity, NavMeshObstaclePlacement, NavMeshObstaclePlacement, bool> hasMoved)
	{
		var removed = new List<Entity>();
		foreach (var (entity, existing) in _obstacles)
		{
			if (obstacles.TryGetValue(entity, out var current) == false || hasMoved(entity, existing.Placement, current))
			{
				removed.Add(entity);
			}
		}

		foreach (var entity in removed)
		{
			_tileCache.RemoveObstacle(_obstacles[entity].Reference);
			_obstacles.Remove(entity);
			IsUpToDate = false;
		}

		foreach (var (entity, placement) in obstacles)
		{
			if (_obstacles.ContainsKey(entity))
			{
				continue;
			}

			var reference = placement.Shape == NavMeshObstacleShape.Cylinder
				? _tileCache.AddObstacle(
					NavMeshBuilder.ToRc(placement.Center - Vector3.UnitY * (placement.Height * 0.5f)),
					placement.Radius,
					placement.Height)
				: _tileCache.AddBoxObstacle(
					NavMeshBuilder.ToRc(placement.Center),
					NavMeshBuilder.ToRc(placement.HalfExtents),
					placement.Yaw);
			_obstacles.Add(entity, (reference, placement));
			IsUpToDate = false;
		}
	}

	/// <summary>Rebuilds at most <paramref name="maxTileRebuilds"/> tiles for pending obstacle changes.</summary>
	public void Update(int maxTileRebuilds)
	{
		if (IsUpToDate)
		{
			return;
		}

		for (var i = 0; i < maxTileRebuilds; i++)
		{
			if (_tileCache.Update())
			{
				IsUpToDate = true;
				return;
			}
		}
	}

	/// <summary>Finds the nearest navmesh point within <paramref name="halfExtents"/> of <paramref name="position"/>.</summary>
	public bool TryFindNearest(Vector3 position, Vector3 halfExtents, out long polygon, out Vector3 point)
	{
		var status = Query.FindNearestPoly(
			NavMeshBuilder.ToRc(position),
			NavMeshBuilder.ToRc(halfExtents),
			Filter,
			out polygon,
			out var nearest,
			out _);
		point = NavMeshBuilder.ToVector3(nearest);

		return status.Succeeded() && polygon != 0;
	}

	/// <summary>Finds a path and its corners, the funnel-smoothed straight path through the polygons.</summary>
	public NavMeshPathStatus FindPath(Vector3 start, Vector3 end, Vector3 searchExtents, List<Vector3> corners)
	{
		corners.Clear();
		if (TryFindNearest(start, searchExtents, out var startPolygon, out var startPoint) == false ||
		    TryFindNearest(end, searchExtents, out var endPolygon, out var endPoint) == false)
		{
			return NavMeshPathStatus.Invalid;
		}

		var status = Query.FindPath(
			startPolygon,
			endPolygon,
			NavMeshBuilder.ToRc(startPoint),
			NavMeshBuilder.ToRc(endPoint),
			Filter,
			_pathScratch,
			out var pathCount,
			_pathScratch.Length);
		if (status.Failed() || pathCount == 0)
		{
			return NavMeshPathStatus.Invalid;
		}

		var partial = _pathScratch[pathCount - 1] != endPolygon;
		var target = endPoint;
		if (partial)
		{
			Query.ClosestPointOnPoly(_pathScratch[pathCount - 1], NavMeshBuilder.ToRc(endPoint), out var closest, out _);
			target = NavMeshBuilder.ToVector3(closest);
		}

		var straightStatus = Query.FindStraightPath(
			NavMeshBuilder.ToRc(startPoint),
			NavMeshBuilder.ToRc(target),
			_pathScratch,
			pathCount,
			_cornerScratch,
			out var cornerCount,
			_cornerScratch.Length,
			0);
		if (straightStatus.Failed() || cornerCount == 0)
		{
			return NavMeshPathStatus.Invalid;
		}

		for (var i = 0; i < cornerCount; i++)
		{
			corners.Add(NavMeshBuilder.ToVector3(_cornerScratch[i].pos));
		}

		return partial || status.IsPartial() ? NavMeshPathStatus.Partial : NavMeshPathStatus.Complete;
	}

	/// <summary>Walks a straight line along the navmesh surface from a point to a target, stopping at the first wall.</summary>
	public bool Raycast(Vector3 start, Vector3 end, Vector3 searchExtents, out Vector3 hitPoint, out Vector3 hitNormal)
	{
		hitPoint = end;
		hitNormal = Vector3.Zero;
		if (TryFindNearest(start, searchExtents, out var startPolygon, out var startPoint) == false)
		{
			hitPoint = start;
			return true;
		}

		var status = Query.Raycast(
			startPolygon,
			NavMeshBuilder.ToRc(startPoint),
			NavMeshBuilder.ToRc(end),
			Filter,
			out var t,
			out var normal,
			_pathScratch,
			out _,
			_pathScratch.Length);
		if (status.Failed())
		{
			hitPoint = startPoint;
			return true;
		}

		if (t >= 1.0f || t == float.MaxValue)
		{
			return false;
		}

		hitPoint = Vector3.Lerp(startPoint, end, t);
		hitNormal = NavMeshBuilder.ToVector3(normal);

		return true;
	}

	/// <summary>Called by the tile cache as it builds each tile: flags polygons and adds the off-mesh links starting in the tile.</summary>
	void IDtTileCacheMeshProcess.Process(DtNavMeshCreateParams option)
	{
		for (var i = 0; i < option.polyCount; i++)
		{
			option.polyFlags[i] = (int)NavMeshPolygonFlags.Walk;
		}

		var inTile = new List<NavMeshLinkPlacement>();
		foreach (var link in _links.Values)
		{
			if (link.Start.X >= option.bmin.X &&
			    link.Start.X < option.bmax.X &&
			    link.Start.Z >= option.bmin.Z &&
			    link.Start.Z < option.bmax.Z)
			{
				inTile.Add(link);
			}
		}

		if (inTile.Count == 0)
		{
			return;
		}

		option.offMeshConCount = inTile.Count;
		option.offMeshConVerts = new float[inTile.Count * 6];
		option.offMeshConRad = new float[inTile.Count];
		option.offMeshConDir = new int[inTile.Count];
		option.offMeshConAreas = new int[inTile.Count];
		option.offMeshConFlags = new int[inTile.Count];
		option.offMeshConUserID = new int[inTile.Count];
		for (var i = 0; i < inTile.Count; i++)
		{
			var link = inTile[i];
			option.offMeshConVerts[i * 6] = link.Start.X;
			option.offMeshConVerts[i * 6 + 1] = link.Start.Y;
			option.offMeshConVerts[i * 6 + 2] = link.Start.Z;
			option.offMeshConVerts[i * 6 + 3] = link.End.X;
			option.offMeshConVerts[i * 6 + 4] = link.End.Y;
			option.offMeshConVerts[i * 6 + 5] = link.End.Z;
			option.offMeshConRad[i] = link.Radius;
			option.offMeshConDir[i] = link.Bidirectional ? DtDetour.DT_OFFMESH_CON_BIDIR : 0;
			option.offMeshConAreas[i] = Math.Clamp((int)link.Area, 1, NavMeshAreas.Walkable);
			option.offMeshConFlags[i] = (int)NavMeshPolygonFlags.OffMeshLink;
			option.offMeshConUserID[i] = i + 1;
		}
	}

	private void MarkTilesDirty(NavMeshLinkPlacement link)
	{
		var (startX, startZ) = GetTileCoordinate(link.Start);
		var (endX, endZ) = GetTileCoordinate(link.End);
		_dirtyTiles.Add((startX, startZ));

		// Rebuilding the end tile makes Detour reconnect the link's landing after the start tile changed.
		_dirtyTiles.Add((endX, endZ));
	}

	public (int X, int Z) GetTileCoordinate(Vector3 position)
	{
		var tileSize = TileSizeMeters;
		var x = (int)MathF.Floor((position.X - Data.Origin.X) / tileSize);
		var z = (int)MathF.Floor((position.Z - Data.Origin.Z) / tileSize);

		return (x, z);
	}

	private static DtQueryDefaultFilter CreateFilter(float[]? areaCosts)
	{
		var costs = new float[NavMeshAreas.Count];
		for (var i = 0; i < costs.Length; i++)
		{
			var cost = areaCosts is not null && i < areaCosts.Length ? areaCosts[i] : 1.0f;
			costs[i] = float.IsFinite(cost) && cost > 0.0f ? cost : 1.0f;
		}

		return new DtQueryDefaultFilter((int)NavMeshPolygonFlags.All, 0, costs);
	}

	private static int NextPowerOfTwo(int value)
	{
		var result = 1;
		while (result < value)
		{
			result <<= 1;
		}

		return result;
	}
}
