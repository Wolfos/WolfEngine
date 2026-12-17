using System.Diagnostics;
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
/// <remarks>
/// A navmesh of up to <see cref="MaximumEagerLayers"/> layers is built whole when it loads. In a larger one, such as an
/// open world's, a tile is built the first time something needs it: queries build the tiles they search at once
/// (<see cref="EnsureTiles"/>), agents ask for theirs (<see cref="RequestTiles"/>) and get them within a budget per frame
/// (<see cref="BuildRequestedTiles"/>).
/// </remarks>
internal sealed class NavMeshRuntime : IDtTileCacheMeshProcess
{
	internal const int MaximumPathPolygons = 4096;
	internal const int MaximumCorners = 512;

	/// <summary>The most layers a navmesh is built from at once when it loads.</summary>
	internal const int MaximumEagerLayers = 1024;

	/// <summary>How far around its ends a path may lead, in tiles, before it is looked for further afield.</summary>
	internal const int PathMarginTiles = 2;

	/// <summary>How far around its ends a path may lead at most, in tiles.</summary>
	private const int FarPathMarginTiles = 8;

	private readonly DtTileCache _tileCache;
	private readonly Dictionary<Entity, NavMeshLinkPlacement> _links = new();
	private readonly Dictionary<Entity, (long Reference, NavMeshObstaclePlacement Placement)> _obstacles = new();
	private readonly HashSet<(int X, int Z)> _dirtyTiles = new();
	private readonly HashSet<(int X, int Z)> _builtTiles = new();
	private readonly HashSet<(int X, int Z)> _requestedTiles = new();
	private readonly Queue<(int X, int Z)> _tileRequests = new();
	private readonly bool _isBuiltWhole;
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

		_isBuiltWhole = data.Layers.Count <= MaximumEagerLayers;
		foreach (var layer in data.Layers)
		{
			var reference = _tileCache.AddTile(layer.Data, 0);
			if (_isBuiltWhole && reference != 0)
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

	/// <summary>Builds the tiles that touch a world-space box now, so a query can search them.</summary>
	public void EnsureTiles(Vector3 min, Vector3 max)
	{
		if (_isBuiltWhole) return;

		var (minX, minZ, maxX, maxZ) = GetTileRange(min, max);
		for (var z = minZ; z <= maxZ; z++)
		{
			for (var x = minX; x <= maxX; x++)
			{
				BuildTile((x, z));
			}
		}
	}

	/// <summary>
	/// Asks for the tiles that touch a world-space box. Returns whether they are all built; the others follow in
	/// <see cref="BuildRequestedTiles"/>.
	/// </summary>
	public bool RequestTiles(Vector3 min, Vector3 max)
	{
		if (_isBuiltWhole) return true;

		var areBuilt = true;
		var (minX, minZ, maxX, maxZ) = GetTileRange(min, max);
		for (var z = minZ; z <= maxZ; z++)
		{
			for (var x = minX; x <= maxX; x++)
			{
				if (_builtTiles.Contains((x, z))) continue;

				areBuilt = false;
				if (_requestedTiles.Add((x, z)))
				{
					_tileRequests.Enqueue((x, z));
				}
			}
		}

		return areBuilt;
	}

	/// <summary>Builds requested tiles in the order they were asked for, at least one, until <paramref name="budget"/> has passed.</summary>
	public void BuildRequestedTiles(TimeSpan budget)
	{
		var start = Stopwatch.GetTimestamp();
		while (_tileRequests.TryDequeue(out var tile))
		{
			_requestedTiles.Remove(tile);
			BuildTile(tile);
			if (Stopwatch.GetElapsedTime(start) >= budget) return;
		}
	}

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

		foreach (var tile in _dirtyTiles)
		{
			// One that isn't built yet gets the links when it is.
			if (_isBuiltWhole || _builtTiles.Remove(tile))
			{
				BuildTile(tile);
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
		EnsureTiles(position - halfExtents, position + halfExtents);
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
	/// <remarks>
	/// Where tiles are built on demand, a path that needs to leave the box around its ends by more than
	/// <see cref="FarPathMarginTiles"/> tiles isn't found.
	/// </remarks>
	public NavMeshPathStatus FindPath(Vector3 start, Vector3 end, Vector3 searchExtents, List<Vector3> corners)
	{
		EnsureTilesForPath(start, end, PathMarginTiles);
		var status = FindPathInBuiltTiles(start, end, searchExtents, corners);
		if (status != NavMeshPathStatus.Partial || _isBuiltWhole) return status;

		// The way round may lead through tiles that aren't built yet.
		EnsureTilesForPath(start, end, FarPathMarginTiles);

		return FindPathInBuiltTiles(start, end, searchExtents, corners);
	}

	/// <summary>Asks for the tiles a path between two points may lead through. Returns whether they are all built.</summary>
	public bool RequestTilesForPath(Vector3 start, Vector3 end)
	{
		var margin = new Vector3(PathMarginTiles * TileSizeMeters);

		return RequestTiles(Vector3.Min(start, end) - margin, Vector3.Max(start, end) + margin);
	}

	private void EnsureTilesForPath(Vector3 start, Vector3 end, int marginTiles)
	{
		var margin = new Vector3(marginTiles * TileSizeMeters);
		EnsureTiles(Vector3.Min(start, end) - margin, Vector3.Max(start, end) + margin);
	}

	private NavMeshPathStatus FindPathInBuiltTiles(Vector3 start, Vector3 end, Vector3 searchExtents, List<Vector3> corners)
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

		EnsureTiles(Vector3.Min(start, end), Vector3.Max(start, end));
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

	private void BuildTile((int X, int Z) tile)
	{
		if (_isBuiltWhole == false && _builtTiles.Add(tile) == false) return;

		foreach (var reference in _tileCache.GetTilesAt(tile.X, tile.Z))
		{
			_tileCache.BuildNavMeshTile(reference);
		}
	}

	/// <summary>The tiles that touch a world-space box, within the navmesh.</summary>
	private (int MinX, int MinZ, int MaxX, int MaxZ) GetTileRange(Vector3 min, Vector3 max)
	{
		var (minX, minZ) = GetTileCoordinate(min);
		var (maxX, maxZ) = GetTileCoordinate(max);

		return (
			Math.Max(minX, 0),
			Math.Max(minZ, 0),
			Math.Min(maxX, Data.TileCountX - 1),
			Math.Min(maxZ, Data.TileCountZ - 1));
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
