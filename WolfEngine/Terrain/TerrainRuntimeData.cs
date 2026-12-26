using System.Numerics;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;

namespace WolfEngine;

/// <summary>
/// A terrain entity's runtime state: CPU heights and normals for surface queries and physics, the chunk grid the
/// renderer draws, and the textures each tile draws with. One instance covers every tile of the terrain; see
/// docs/terrain.md.
/// </summary>
/// <remarks>
/// Chunks are laid out per tile, so no chunk straddles a tile edge, but their coordinates are global to the terrain:
/// chunk (cx, cy) of tile (x, y) is chunk <c>(x * n + cx, y * n + cy)</c>, with n chunks per tile side. Level-of-detail
/// stitching therefore treats a tile edge like any other chunk edge.
/// </remarks>
internal sealed class TerrainRuntimeData
{
	private const int MaxChunkCount = 10_000;
	private readonly Dictionary<TerrainTileCoordinate, TerrainTileRuntime> _tiles = new();
	private readonly List<TerrainChunkRuntime> _chunks = new();
	private readonly List<TerrainRayTracingChunkRuntime> _rayTracingChunks = new();
	private int[] _selectedLods = Array.Empty<int>();
	private int[] _chunkNeighbors = Array.Empty<int>();
	private TerrainDrawTile[] _drawTileScratch = Array.Empty<TerrainDrawTile>();
	private TerrainResolvedLayer[]? _lastResolvedLayers;
	private readonly List<Mesh> _pendingReleasedMeshes = new();
	private readonly Dictionary<TerrainTileCoordinate, TerrainHeightmapDirtyRegion> _pendingRayTracingDirtyRegions = new();
	private TerrainTileRuntime[] _orderedTiles = [];
	private IRenderResourceScheduler? _resourceScheduler;
	private Mesh[] _sharedLodMeshes = Array.Empty<Mesh>();
	private TerrainAsset? _resolvedTerrainAsset;
	private TerrainLayerSet? _resolvedLayerSet;
	private TerrainTileLayout _resolvedLayout;
	private float _resolvedHeightScale;
	private float _resolvedChunkSizeMeters;
	private int _resolvedLodCount;
	private int _resolvedLod0Resolution;
	private int _resolvedRayTracingResolution;
	private float[] _resolvedLodDistances = Array.Empty<float>();
	private Guid _terrainAssetNodeId;
	private IReadOnlyDictionary<TerrainTileCoordinate, Texture>? _previewHeightmaps;
	private TerrainDrawTileSet? _drawTileSet;
	private bool _hasSampleState;
	private Guid _sampledAssetNodeId;
	private TerrainAsset? _sampledAsset;
	private int _sampledAssetRevision;
	private TerrainTileLayout _sampledLayout;
	private float _sampledHeightScale;
	private bool _hasLayoutState;
	private TerrainAsset? _layoutAsset;
	private int _layoutAssetRevision;
	private TerrainTileLayout _layoutLayout;
	private float _layoutHeightScale;
	private float _layoutChunkSizeMeters;
	private int _layoutLodCount;
	private int _layoutLod0Resolution;
	private int _layoutRayTracingResolution;
	private float[] _layoutLodDistances = Array.Empty<float>();
	private bool _built;
	private bool _chunkHolesStale = true;

	public IReadOnlyList<TerrainChunkRuntime> Chunks => _chunks;
	public IReadOnlyList<TerrainRayTracingChunkRuntime> RayTracingChunks => _rayTracingChunks;
	public IReadOnlyList<Mesh> SharedLodMeshes => _sharedLodMeshes;

	/// <summary>The tiles with sampled heights, row by row.</summary>
	public IReadOnlyList<TerrainTileRuntime> Tiles => _orderedTiles;

	/// <summary>Where the tiles and their samples sit in the entity's local space.</summary>
	public TerrainTileLayout TileLayout => _resolvedLayout;

	/// <summary>The size of one tile along local X and Z.</summary>
	public Vector2 ResolvedTileSize => _resolvedLayout.TileSizeMeters;
	public float ResolvedHeightScale => _resolvedHeightScale;

	/// <summary>The layers the terrain's layer maps index, from its asset or its component.</summary>
	public TerrainLayerSet? ResolvedLayerSet => _resolvedLayerSet;

	/// <summary>Height samples per tile along X, edge samples included, or zero without tiles.</summary>
	public int HeightSampleWidth => _orderedTiles.Length > 0 ? _resolvedLayout.HeightmapWidth : 0;

	/// <summary>Height samples per tile along Z, edge samples included, or zero without tiles.</summary>
	public int HeightSampleHeight => _orderedTiles.Length > 0 ? _resolvedLayout.HeightmapHeight : 0;
	public Vector2 SampleSpacing { get; private set; }

	/// <summary>The local bounds of every tile together, from the base to the height scale.</summary>
	public Box LocalBounds { get; private set; }

	/// <summary>The smallest local XZ position any tile covers.</summary>
	public Vector2 LocalAreaMin { get; private set; }

	/// <summary>The largest local XZ position any tile covers.</summary>
	public Vector2 LocalAreaMax { get; private set; }

	/// <summary>Changes whenever any tile's sampled heights do.</summary>
	public int RuntimeVersion { get; private set; }

	public bool TryGetTile(TerrainTileCoordinate coordinate, out TerrainTileRuntime tile)
	{
		return _tiles.TryGetValue(coordinate, out tile!);
	}

	/// <summary>Refreshes CPU surface queries without creating terrain render geometry.</summary>
	public bool EnsureSampling(TerrainComponent component)
	{
		Resolve(component);
		return EnsureSamplingState();
	}

	public bool EnsureBuilt(TerrainComponent component)
	{
		Resolve(component);
		if (EnsureSamplingState() == false)
		{
			ClearRenderLayout();
			_built = false;
			return false;
		}

		if (NeedsRenderLayoutRebuild())
		{
			RebuildRenderLayout();
		}

		RefreshChunkHeightRanges();
		RefreshChunkHoles();
		ApplyPendingRayTracingDirtyRegions();
		_built = _sharedLodMeshes.Length > 0 && _chunks.Count > 0;
		return _built;
	}

	/// <summary>
	/// Records that a rectangle of one tile's heightmap changed, so the ray-tracing geometry of every chunk sampling it,
	/// including chunks of neighbouring tiles whose edge samples reach into it, is rebuilt.
	/// </summary>
	public void MarkHeightmapEdited(TerrainTileCoordinate tile, in TerrainHeightmapDirtyRegion dirtyRegion)
	{
		if (dirtyRegion.IsEmpty)
		{
			return;
		}

		_pendingRayTracingDirtyRegions[tile] = _pendingRayTracingDirtyRegions.TryGetValue(tile, out var pending)
			? TerrainHeightmapDirtyRegion.Union(pending, dirtyRegion)
			: dirtyRegion;
	}

	internal void ReleaseRenderResources()
	{
		ClearRenderLayout();
		if (_resourceScheduler is { } scheduler)
		{
			ReleasePendingMeshResources(scheduler);
		}
		else
		{
			// A CPU-only terrain has never requested GPU geometry.
			_pendingReleasedMeshes.Clear();
		}

		_resourceScheduler = null;
		_built = false;
	}

	public void ReleasePendingMeshResources(IRenderResourceScheduler resourceScheduler)
	{
		ArgumentNullException.ThrowIfNull(resourceScheduler);
		_resourceScheduler = resourceScheduler;
		if (_pendingReleasedMeshes.Count == 0)
		{
			return;
		}

		for (var i = 0; i < _pendingReleasedMeshes.Count; i++)
		{
			resourceScheduler.ReleaseMeshResources(_pendingReleasedMeshes[i]);
		}

		_pendingReleasedMeshes.Clear();
	}

	public void CollectChunkDrawRecords(
		IRenderResourceScheduler resourceScheduler,
		Material material,
		Vector3 cameraOrigin,
		Matrix4x4 worldTransform,
		List<TerrainChunkDrawRecord> destination)
	{
		ArgumentNullException.ThrowIfNull(resourceScheduler);
		_resourceScheduler = resourceScheduler;
		ArgumentNullException.ThrowIfNull(material);
		ArgumentNullException.ThrowIfNull(destination);
		if (_built == false || _chunks.Count == 0 || _sharedLodMeshes.Length == 0)
		{
			return;
		}

		var tileSet = EnsureDrawTileSet();
		EnsureTerrainResources(resourceScheduler, tileSet);
		var selectedLods = SelectChunkLods(worldTransform, cameraOrigin);

		var layerSet = _resolvedLayerSet;
		var layerCount = layerSet?.ResolvedLayerCount ?? 1;
		var heightBlendSharpness = layerSet?.HeightBlendSharpness ?? 4.0f;
		var autoMaterialBlendDegrees = layerSet?.AutoMaterialBlendDegrees ?? 12.0f;
		var layers = ResolveLayersReusingUnchanged(layerSet);
		var surface = new TerrainDrawSurface(
			tileSet,
			_resolvedHeightScale,
			layerCount,
			heightBlendSharpness,
			autoMaterialBlendDegrees,
			layers);
		for (var i = 0; i < _chunks.Count; i++)
		{
			var chunk = _chunks[i];
			var lodIndex = Math.Clamp(selectedLods[i], 0, _sharedLodMeshes.Length - 1);
			var mesh = _sharedLodMeshes[lodIndex];
			resourceScheduler.EnsureMeshResources(mesh);
			destination.Add(new TerrainChunkDrawRecord(
				i,
				mesh,
				material,
				worldTransform,
				chunk.LocalBounds,
				chunk.InstanceData,
				surface,
				_rayTracingChunks[i].CreateData(i)));
		}
	}

	/// <summary>
	/// The level of detail each chunk draws at from a camera, by distance to the nearest point of the chunk's ground,
	/// with neighbours then limited to one level apart, across tile edges as within a tile.
	/// </summary>
	/// <remarks>The array is reused, so it holds this answer only until the next call.</remarks>
	internal int[] SelectChunkLods(Matrix4x4 worldTransform, Vector3 cameraOrigin)
	{
		if (_selectedLods.Length != _chunks.Count)
		{
			_selectedLods = new int[_chunks.Count];
		}

		if (_chunkNeighbors.Length != _chunks.Count * ChunkNeighborCount)
		{
			_chunkNeighbors = FindChunkNeighbors(_chunks);
		}

		var selectedLods = _selectedLods;
		if (Matrix4x4.Invert(worldTransform, out var worldToLocal) == false)
		{
			// A terrain scaled to nothing has no surface to be near.
			Array.Fill(selectedLods, Math.Max(_resolvedLodCount - 1, 0));
			return selectedLods;
		}

		var localCamera = Vector3.Transform(cameraOrigin, worldToLocal);
		for (var i = 0; i < _chunks.Count; i++)
		{
			selectedLods[i] = SelectLod(_chunks[i], worldTransform, cameraOrigin, localCamera);
		}

		EnforceNeighborLodDelta(_chunkNeighbors, selectedLods);

		return selectedLods;
	}

	public bool TrySampleHeight(Matrix4x4 localToWorld, Vector3 worldPosition, out float height)
	{
		if (TrySampleSurface(localToWorld, worldPosition, out var surfacePoint, out _))
		{
			height = surfacePoint.Y;
			return true;
		}

		height = 0.0f;
		return false;
	}

	public bool TrySampleNormal(Matrix4x4 localToWorld, Vector3 worldPosition, out Vector3 normal)
	{
		if (TrySampleSurface(localToWorld, worldPosition, out _, out normal))
		{
			return true;
		}

		normal = Vector3.UnitY;
		return false;
	}

	public bool TrySampleSurface(Matrix4x4 localToWorld, Vector3 worldPosition, out Vector3 surfacePoint, out Vector3 surfaceNormal)
	{
		surfacePoint = Vector3.Zero;
		surfaceNormal = Vector3.UnitY;
		if (TryGetInverseTransform(localToWorld, out var worldToLocal) == false)
		{
			return false;
		}

		var localPosition = Vector3.Transform(worldPosition, worldToLocal);
		if (TrySampleLocalSurface(localPosition.X, localPosition.Z, out var localSurfacePoint, out var localSurfaceNormal) == false)
		{
			return false;
		}

		surfacePoint = Vector3.Transform(localSurfacePoint, localToWorld);
		surfaceNormal = TransformNormal(localSurfaceNormal, worldToLocal);
		return true;
	}

	public bool TryRaycast(Matrix4x4 localToWorld, Vector3 origin, Vector3 direction, out TerrainRaycastHit hit)
	{
		hit = default;
		if (_orderedTiles.Length == 0 ||
		    direction.LengthSquared() <= 1e-8f ||
		    TryGetInverseTransform(localToWorld, out var worldToLocal) == false)
		{
			return false;
		}

		var localOrigin = Vector3.Transform(origin, worldToLocal);
		var localEnd = Vector3.Transform(origin + direction, worldToLocal);
		var localDirection = localEnd - localOrigin;
		if (localDirection.LengthSquared() <= 1e-8f)
		{
			return false;
		}

		var bestFraction = float.MaxValue;
		var bestPoint = Vector3.Zero;
		var bestNormal = Vector3.UnitY;
		var foundHit = false;
		for (var tileIndex = 0; tileIndex < _orderedTiles.Length; tileIndex++)
		{
			var tile = _orderedTiles[tileIndex];
			if (SegmentIntersectsBox(localOrigin, localDirection, tile.LocalBoundsMin, tile.LocalBoundsMax, bestFraction) == false)
			{
				continue;
			}

			var source = tile.Source;
			for (var y = 0; y < tile.SampleHeight - 1; y++)
			{
				for (var x = 0; x < tile.SampleWidth - 1; x++)
				{
					if (source.IsHole(x, y))
					{
						continue;
					}

					var p00 = GetLocalVertexPosition(tile, x, y);
					var p10 = GetLocalVertexPosition(tile, x + 1, y);
					var p01 = GetLocalVertexPosition(tile, x, y + 1);
					var p11 = GetLocalVertexPosition(tile, x + 1, y + 1);

					TryUpdateClosestHit(p00, p01, p10);
					TryUpdateClosestHit(p10, p01, p11);
				}
			}
		}

		if (foundHit == false)
		{
			return false;
		}

		var worldPoint = Vector3.Transform(bestPoint, localToWorld);
		var worldNormal = TransformNormal(bestNormal, worldToLocal);
		hit = new TerrainRaycastHit(worldPoint, worldNormal, bestFraction);
		return true;

		void TryUpdateClosestHit(Vector3 a, Vector3 b, Vector3 c)
		{
			if (TryIntersectSegmentTriangle(localOrigin, localDirection, a, b, c, out var fraction, out var point, out var normal) == false ||
			    fraction >= bestFraction)
			{
				return;
			}

			bestFraction = fraction;
			bestPoint = point;
			bestNormal = normal;
			foundHit = true;
		}
	}

	internal bool TrySampleLocalSurface(float localX, float localZ, out Vector3 surfacePoint, out Vector3 surfaceNormal)
	{
		surfacePoint = Vector3.Zero;
		surfaceNormal = Vector3.UnitY;
		if (TryFindTileAt(new Vector2(localX, localZ), out var tile) == false)
		{
			return false;
		}

		var samplePosition = _resolvedLayout.GetTileSamplePosition(tile.Coordinate, new Vector2(localX, localZ));
		var sampleX = Math.Clamp(samplePosition.X, 0.0f, tile.SampleWidth - 1);
		var sampleZ = Math.Clamp(samplePosition.Y, 0.0f, tile.SampleHeight - 1);
		var cellX = Math.Min((int)MathF.Floor(sampleX), tile.SampleWidth - 2);
		var cellZ = Math.Min((int)MathF.Floor(sampleZ), tile.SampleHeight - 2);
		if (tile.Source.IsHole(cellX, cellZ))
		{
			// A hole has no surface.
			return false;
		}

		var tx = Math.Clamp(sampleX - cellX, 0.0f, 1.0f);
		var tz = Math.Clamp(sampleZ - cellZ, 0.0f, 1.0f);
		var heights = tile.Heights;
		var normals = tile.Normals;
		var width = tile.SampleWidth;

		var h00 = heights[cellZ * width + cellX] * _resolvedHeightScale;
		var h10 = heights[cellZ * width + cellX + 1] * _resolvedHeightScale;
		var h01 = heights[(cellZ + 1) * width + cellX] * _resolvedHeightScale;
		var h11 = heights[(cellZ + 1) * width + cellX + 1] * _resolvedHeightScale;
		var n00 = normals[cellZ * width + cellX];
		var n10 = normals[cellZ * width + cellX + 1];
		var n01 = normals[(cellZ + 1) * width + cellX];
		var n11 = normals[(cellZ + 1) * width + cellX + 1];

		if (tx + tz <= 1.0f)
		{
			var w00 = 1.0f - tx - tz;
			var w01 = tz;
			var w10 = tx;
			surfacePoint = new Vector3(localX, h00 * w00 + h01 * w01 + h10 * w10, localZ);
			surfaceNormal = NormalizeDirection(n00 * w00 + n01 * w01 + n10 * w10);
			return true;
		}

		var w10b = 1.0f - tz;
		var w01b = 1.0f - tx;
		var w11 = tx + tz - 1.0f;
		surfacePoint = new Vector3(localX, h10 * w10b + h01 * w01b + h11 * w11, localZ);
		surfaceNormal = NormalizeDirection(n10 * w10b + n01 * w01b + n11 * w11);
		return true;
	}

	/// <summary>The tile whose area contains a local XZ position; on an edge between tiles, any tile on it.</summary>
	internal bool TryFindTileAt(Vector2 localPosition, out TerrainTileRuntime tile)
	{
		tile = null!;
		if (_orderedTiles.Length == 0)
		{
			return false;
		}

		Span<TerrainTileCoordinate> candidates = stackalloc TerrainTileCoordinate[4];
		var count = _resolvedLayout.GetTileCandidatesAt(localPosition, candidates, 0.0f);
		for (var i = 0; i < count; i++)
		{
			if (_tiles.TryGetValue(candidates[i], out tile!))
			{
				return true;
			}
		}

		tile = null!;
		return false;
	}

	private void Resolve(TerrainComponent component)
	{
		_terrainAssetNodeId = component.TerrainAsset.NodeId;
		_resolvedTerrainAsset = component.TerrainAsset.Asset;
		_resolvedLayerSet = component.ResolveLayerSet().Asset;
		_resolvedLayout = _resolvedTerrainAsset?.GetLayout(component.GetResolvedTileSize()) ?? default;
		_resolvedHeightScale = component.GetResolvedHeightScale();
		_resolvedLodCount = component.GetResolvedLodCount();
		_resolvedLod0Resolution = component.GetResolvedLod0ResolutionInQuads();
		_resolvedRayTracingResolution = component.GetResolvedRayTracingResolutionInQuads();
		_resolvedLodDistances = component.GetResolvedLodDistancesMeters();
		_resolvedChunkSizeMeters = ResolveChunkSizeMeters(component);
		_previewHeightmaps = component.AuthoringPreviewHeightmaps;
	}

	private bool EnsureSamplingState()
	{
		var asset = _resolvedTerrainAsset;
		if (asset is null)
		{
			if (_hasSampleState == false ||
			    _sampledAsset is not null ||
			    _sampledAssetNodeId != _terrainAssetNodeId)
			{
				ClearTiles();
				_hasSampleState = true;
				_sampledAsset = null;
				_sampledAssetNodeId = _terrainAssetNodeId;
			}

			return false;
		}

		var tileSetChanged = _hasSampleState == false ||
		                     ReferenceEquals(_sampledAsset, asset) == false ||
		                     _sampledAssetNodeId != _terrainAssetNodeId ||
		                     _sampledAssetRevision != asset.Revision ||
		                     _sampledLayout != _resolvedLayout ||
		                     Math.Abs(_sampledHeightScale - _resolvedHeightScale) > 0.0001f;
		if (tileSetChanged)
		{
			SynchronizeTiles(asset);
		}

		var changedTiles = new List<TerrainTileRuntime>();
		var holesChanged = tileSetChanged;
		for (var i = 0; i < _orderedTiles.Length; i++)
		{
			var tile = _orderedTiles[i];
			if (tileSetChanged || tile.HasSourceChanged())
			{
				changedTiles.Add(tile);
			}

			if (tile.ConsumeHolesChanged())
			{
				holesChanged = true;
			}
		}

		// Each tile decodes only its own heightmap, so a whole terrain's tiles decode at once.
		var layout = _resolvedLayout;
		var heightScale = _resolvedHeightScale;
		Parallel.ForEach(changedTiles, tile =>
		{
			if (tile.DecodeHeights(layout, heightScale) == false)
			{
				tile.Clear();
			}
		});

		if (changedTiles.Count > 0)
		{
			RebuildNormals(changedTiles);
			UpdateBounds();
		}

		if (holesChanged)
		{
			_chunkHolesStale = true;
		}

		if (changedTiles.Count > 0 ||
		    holesChanged)
		{
			RuntimeVersion++;
		}

		_hasSampleState = true;
		_sampledAsset = asset;
		_sampledAssetNodeId = _terrainAssetNodeId;
		_sampledAssetRevision = asset.Revision;
		_sampledLayout = _resolvedLayout;
		_sampledHeightScale = _resolvedHeightScale;

		return _orderedTiles.Length > 0 && _orderedTiles[0].Heights.Length > 0;
	}

	private void SynchronizeTiles(TerrainAsset asset)
	{
		var keep = new HashSet<TerrainTileCoordinate>();
		var ordered = new TerrainTileRuntime[asset.TileCount];
		for (var i = 0; i < asset.TileCount; i++)
		{
			var source = asset.Tiles[i];
			keep.Add(source.Coordinate);
			if (_tiles.TryGetValue(source.Coordinate, out var tile) == false ||
			    ReferenceEquals(tile.Source, source) == false)
			{
				tile = new TerrainTileRuntime(source);
				_tiles[source.Coordinate] = tile;
			}

			ordered[i] = tile;
		}

		foreach (var coordinate in _tiles.Keys.ToArray())
		{
			if (keep.Contains(coordinate) == false)
			{
				_tiles.Remove(coordinate);
			}
		}

		_orderedTiles = ordered;
		_drawTileSet = null;
	}

	private void ClearTiles()
	{
		_tiles.Clear();
		_orderedTiles = [];
		_drawTileSet = null;
		SampleSpacing = Vector2.Zero;
		LocalBounds = default;
		LocalAreaMin = Vector2.Zero;
		LocalAreaMax = Vector2.Zero;
		RuntimeVersion++;
	}

	/// <summary>
	/// Normals of the changed tiles, and of their neighbours, whose edge normals sample across the shared edge.
	/// </summary>
	private void RebuildNormals(List<TerrainTileRuntime> changedTiles)
	{
		var rebuild = new HashSet<TerrainTileRuntime>();
		for (var i = 0; i < changedTiles.Count; i++)
		{
			var coordinate = changedTiles[i].Coordinate;
			for (var deltaY = -1; deltaY <= 1; deltaY++)
			{
				for (var deltaX = -1; deltaX <= 1; deltaX++)
				{
					if (_tiles.TryGetValue(coordinate.Offset(deltaX, deltaY), out var neighbour))
					{
						rebuild.Add(neighbour);
					}
				}
			}
		}

		// A tile's normals read its neighbours' heights, which no longer change, and write only its own normals.
		Parallel.ForEach(rebuild, tile =>
		{
			if (tile.Heights.Length > 0)
			{
				BuildNormals(tile);
			}
		});
	}

	/// <summary>
	/// Central differences of the heights, across tile edges where the neighbour exists. At an open edge the difference
	/// is one-sided, as on the single heightmap terrains were before tiles.
	/// </summary>
	private void BuildNormals(TerrainTileRuntime tile)
	{
		var width = tile.SampleWidth;
		var height = tile.SampleHeight;
		var heights = tile.Heights;
		var normals = tile.Normals;
		var spacing = _resolvedLayout.SampleSpacing;
		_tiles.TryGetValue(tile.Coordinate.Offset(-1, 0), out var left);
		_tiles.TryGetValue(tile.Coordinate.Offset(1, 0), out var right);
		_tiles.TryGetValue(tile.Coordinate.Offset(0, -1), out var down);
		_tiles.TryGetValue(tile.Coordinate.Offset(0, 1), out var up);
		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
			{
				var center = heights[y * width + x];
				var leftSteps = 1;
				var rightSteps = 1;
				var downSteps = 1;
				var upSteps = 1;
				float leftHeight;
				float rightHeight;
				float downHeight;
				float upHeight;
				if (x > 0)
				{
					leftHeight = heights[y * width + x - 1];
				}
				else if (left is { Heights.Length: > 0 })
				{
					leftHeight = left.Heights[y * width + width - 2];
				}
				else
				{
					leftHeight = center;
					leftSteps = 0;
				}

				if (x < width - 1)
				{
					rightHeight = heights[y * width + x + 1];
				}
				else if (right is { Heights.Length: > 0 })
				{
					rightHeight = right.Heights[y * width + 1];
				}
				else
				{
					rightHeight = center;
					rightSteps = 0;
				}

				if (y > 0)
				{
					downHeight = heights[(y - 1) * width + x];
				}
				else if (down is { Heights.Length: > 0 })
				{
					downHeight = down.Heights[(height - 2) * width + x];
				}
				else
				{
					downHeight = center;
					downSteps = 0;
				}

				if (y < height - 1)
				{
					upHeight = heights[(y + 1) * width + x];
				}
				else if (up is { Heights.Length: > 0 })
				{
					upHeight = up.Heights[width + x];
				}
				else
				{
					upHeight = center;
					upSteps = 0;
				}

				var tangentX = new Vector3(
					Math.Max(spacing.X * (leftSteps + rightSteps), 0.001f),
					(rightHeight - leftHeight) * _resolvedHeightScale,
					0.0f);
				var tangentY = new Vector3(
					0.0f,
					(upHeight - downHeight) * _resolvedHeightScale,
					Math.Max(spacing.Y * (downSteps + upSteps), 0.001f));
				var normal = Vector3.Cross(tangentY, tangentX);
				normals[y * width + x] = normal.LengthSquared() > 0.0f
					? Vector3.Normalize(normal)
					: Vector3.UnitY;
			}
		}
	}

	private void UpdateBounds()
	{
		SampleSpacing = _orderedTiles.Length > 0 ? _resolvedLayout.SampleSpacing : Vector2.Zero;
		if (_orderedTiles.Length == 0)
		{
			LocalBounds = default;
			LocalAreaMin = Vector2.Zero;
			LocalAreaMax = Vector2.Zero;
			return;
		}

		var min = new Vector2(float.MaxValue);
		var max = new Vector2(float.MinValue);
		for (var i = 0; i < _orderedTiles.Length; i++)
		{
			var tileMin = _resolvedLayout.GetTileMinCorner(_orderedTiles[i].Coordinate);
			min = Vector2.Min(min, tileMin);
			max = Vector2.Max(max, tileMin + _resolvedLayout.TileSizeMeters);
		}

		LocalAreaMin = min;
		LocalAreaMax = max;
		var centre = (min + max) * 0.5f;
		LocalBounds = new Box
		{
			Center = new Vector3(centre.X, _resolvedHeightScale * 0.5f, centre.Y),
			Size = new Vector3(max.X - min.X, _resolvedHeightScale, max.Y - min.Y)
		};
	}

	private bool NeedsRenderLayoutRebuild()
	{
		if (_hasLayoutState == false)
		{
			return true;
		}

		if (ReferenceEquals(_layoutAsset, _resolvedTerrainAsset) == false ||
		    _layoutAssetRevision != (_resolvedTerrainAsset?.Revision ?? -1) ||
		    _layoutLayout != _resolvedLayout ||
		    Math.Abs(_layoutHeightScale - _resolvedHeightScale) > 0.0001f ||
		    Math.Abs(_layoutChunkSizeMeters - _resolvedChunkSizeMeters) > 0.0001f ||
		    _layoutLodCount != _resolvedLodCount ||
		    _layoutLod0Resolution != _resolvedLod0Resolution ||
		    _layoutRayTracingResolution != _resolvedRayTracingResolution)
		{
			return true;
		}

		if (_layoutLodDistances.Length != _resolvedLodDistances.Length)
		{
			return true;
		}

		for (var i = 0; i < _resolvedLodDistances.Length; i++)
		{
			if (Math.Abs(_layoutLodDistances[i] - _resolvedLodDistances[i]) > 0.0001f)
			{
				return true;
			}
		}

		return false;
	}

	private void CaptureRenderLayoutState()
	{
		_hasLayoutState = true;
		_layoutAsset = _resolvedTerrainAsset;
		_layoutAssetRevision = _resolvedTerrainAsset?.Revision ?? -1;
		_layoutLayout = _resolvedLayout;
		_layoutHeightScale = _resolvedHeightScale;
		_layoutChunkSizeMeters = _resolvedChunkSizeMeters;
		_layoutLodCount = _resolvedLodCount;
		_layoutLod0Resolution = _resolvedLod0Resolution;
		_layoutRayTracingResolution = _resolvedRayTracingResolution;
		_layoutLodDistances = (float[])_resolvedLodDistances.Clone();
	}

	private void RebuildRenderLayout()
	{
		// The shared chunk meshes depend only on the level-of-detail settings and the tile size, so a new tile set or
		// heightmap resolution keeps them.
		var meshesStale = _sharedLodMeshes.Length == 0 ||
		                  _hasLayoutState == false ||
		                  _layoutLayout.TileSizeMeters != _resolvedLayout.TileSizeMeters ||
		                  Math.Abs(_layoutHeightScale - _resolvedHeightScale) > 0.0001f ||
		                  Math.Abs(_layoutChunkSizeMeters - _resolvedChunkSizeMeters) > 0.0001f ||
		                  _layoutLodCount != _resolvedLodCount ||
		                  _layoutLod0Resolution != _resolvedLod0Resolution;
		if (meshesStale)
		{
			CaptureReleasedSharedMeshes();
			_sharedLodMeshes = Array.Empty<Mesh>();
		}

		_chunks.Clear();
		_rayTracingChunks.Clear();
		var chunksPerTile = GetChunksPerTile();
		var chunkCount = (long)chunksPerTile.X * chunksPerTile.Y * _orderedTiles.Length;
		if (chunkCount > MaxChunkCount)
		{
			Console.WriteLine(
				$"Terrain mesh build refused: {chunkCount} chunks exceeds the limit of {MaxChunkCount}. " +
				$"Tiles={_orderedTiles.Length}, TileSize={_resolvedLayout.TileSizeMeters.X}x{_resolvedLayout.TileSizeMeters.Y}, ChunkSizeMeters={_resolvedChunkSizeMeters}.");
			CaptureReleasedSharedMeshes();
			_sharedLodMeshes = Array.Empty<Mesh>();
			CaptureRenderLayoutState();
			return;
		}

		if (_sharedLodMeshes.Length == 0)
		{
			_sharedLodMeshes = BuildSharedLodMeshes();
		}

		BuildChunks(chunksPerTile);
		_chunkHolesStale = true;
		_chunkNeighbors = FindChunkNeighbors(_chunks);
		CaptureRenderLayoutState();
	}

	private void ClearRenderLayout()
	{
		CaptureReleasedSharedMeshes();
		_chunks.Clear();
		_rayTracingChunks.Clear();
		_sharedLodMeshes = Array.Empty<Mesh>();
		_hasLayoutState = false;
	}

	/// <summary>
	/// The textures each tile draws with this frame: the asset's, except for the heightmaps of tiles an authoring stroke is
	/// previewing. The same set is returned until a texture or its revision changes.
	/// </summary>
	private TerrainDrawTileSet EnsureDrawTileSet()
	{
		// Filled every frame to see whether anything changed, which it rarely has, so only a change is copied out.
		if (_drawTileScratch.Length != _orderedTiles.Length)
		{
			_drawTileScratch = new TerrainDrawTile[_orderedTiles.Length];
		}

		var tiles = _drawTileScratch;
		var changed = _drawTileSet is null ||
		              _drawTileSet.Layout != _resolvedLayout ||
		              _drawTileSet.Tiles.Count != tiles.Length;
		for (var i = 0; i < _orderedTiles.Length; i++)
		{
			var tile = _orderedTiles[i];
			var heightmap = tile.Source.Heightmap;
			if (_previewHeightmaps is not null &&
			    _previewHeightmaps.TryGetValue(tile.Coordinate, out var previewHeightmap))
			{
				heightmap = previewHeightmap;
			}

			tiles[i] = new TerrainDrawTile(
				tile.Coordinate,
				heightmap,
				tile.ResolveLayerIndexSamplingTexture(tile.Source.LayerIndexMap),
				tile.Source.LayerWeightMap,
				holeMask: tile.Source.HoleMask,
				normalMapOwner: tile.DrawIdentity);
			if (changed == false &&
			    tiles[i].HasSameTextures(_drawTileSet!.Tiles[i]) == false)
			{
				changed = true;
			}
		}

		if (changed)
		{
			_drawTileSet = new TerrainDrawTileSet(_resolvedLayout, (TerrainDrawTile[])tiles.Clone());
		}

		return _drawTileSet!;
	}

	private void EnsureTerrainResources(IRenderResourceScheduler resourceScheduler, TerrainDrawTileSet tileSet)
	{
		for (var i = 0; i < tileSet.Tiles.Count; i++)
		{
			var tile = tileSet.Tiles[i];
			if (tile.Heightmap is not null)
			{
				resourceScheduler.EnsureTextureResources(tile.Heightmap);
			}

			if (tile.LayerIndexMap is not null)
			{
				resourceScheduler.EnsureTextureResources(tile.LayerIndexMap);
			}

			if (tile.LayerWeightMap is not null)
			{
				resourceScheduler.EnsureTextureResources(tile.LayerWeightMap);
			}

			if (tile.HoleMask is not null)
			{
				resourceScheduler.EnsureTextureResources(tile.HoleMask);
			}
		}

		if (_resolvedLayerSet is null)
		{
			return;
		}

		for (var i = 0; i < _resolvedLayerSet.ResolvedLayerCount; i++)
		{
			var layer = _resolvedLayerSet.GetLayer(i);
			if (layer.Albedo.Asset is { } albedo)
			{
				resourceScheduler.EnsureTextureResources(albedo);
			}

			if (layer.Normal.Asset is { } normal)
			{
				resourceScheduler.EnsureTextureResources(normal);
			}

			if (layer.Orm.Asset is { } orm)
			{
				resourceScheduler.EnsureTextureResources(orm);
			}

			if (layer.Height.Asset is { } height)
			{
				resourceScheduler.EnsureTextureResources(height);
			}
		}
	}

	/// <summary>
	/// The resolved layers, as the same array as last time while nothing in them changed. Draw surfaces compare
	/// layers every frame, so a new array each frame would be garbage. An array once returned is never changed.
	/// </summary>
	private TerrainResolvedLayer[] ResolveLayersReusingUnchanged(TerrainLayerSet? layerSet)
	{
		var count = layerSet?.ResolvedLayerCount ?? 1;
		if (_lastResolvedLayers is { } previous && previous.Length == count)
		{
			var same = true;
			for (var i = 0; i < count; i++)
			{
				if (ResolveLayer(layerSet, i).IsSameAs(previous[i]) == false)
				{
					same = false;
					break;
				}
			}

			if (same)
			{
				return previous;
			}
		}

		var layers = new TerrainResolvedLayer[count];
		for (var i = 0; i < count; i++)
		{
			layers[i] = ResolveLayer(layerSet, i);
		}

		_lastResolvedLayers = layers;
		return layers;
	}

	/// <summary>Layer <paramref name="index"/> of the set, or the default layer when there is no set.</summary>
	private static TerrainResolvedLayer ResolveLayer(TerrainLayerSet? layerSet, int index)
	{
		if (layerSet is null)
		{
			return default;
		}

		var layer = layerSet.GetLayer(index);
		return new TerrainResolvedLayer(
			layer.Albedo.Asset,
			layer.Normal.Asset,
			layer.Orm.Asset,
			layer.Height.Asset,
			layer.Scale,
			layer.AutoMaterial,
			layer.UseMinimumSlope,
			layer.MinimumSlopeDegrees,
			layer.Glints?.ToShading());
	}

	private Mesh[] BuildSharedLodMeshes()
	{
		var meshes = new Mesh[_resolvedLodCount];
		for (var lodIndex = 0; lodIndex < meshes.Length; lodIndex++)
		{
			var resolution = Math.Max(1, _resolvedLod0Resolution >> lodIndex);
			meshes[lodIndex] = BuildSharedChunkMesh(resolution);
		}

		return meshes;
	}

	private Mesh BuildSharedChunkMesh(int quadsPerAxis)
	{
		var vertsPerAxis = quadsPerAxis + 1;
		var baseVertexCount = vertsPerAxis * vertsPerAxis;
		var vertices = new List<Vector4>(baseVertexCount + vertsPerAxis * 4);
		var normals = new List<Vector3>(baseVertexCount + vertsPerAxis * 4);
		var uvs = new List<Vector2>(baseVertexCount + vertsPerAxis * 4);
		var tangents = new List<Vector4>(baseVertexCount + vertsPerAxis * 4);
		var indices = new List<uint>(quadsPerAxis * quadsPerAxis * 6 + vertsPerAxis * 24);

		for (var y = 0; y < vertsPerAxis; y++)
		{
			var v = quadsPerAxis > 0 ? y / (float)quadsPerAxis : 0.0f;
			for (var x = 0; x < vertsPerAxis; x++)
			{
				var u = quadsPerAxis > 0 ? x / (float)quadsPerAxis : 0.0f;
				AddVertex(u, v, 0.0f);
			}
		}

		for (var y = 0; y < quadsPerAxis; y++)
		{
			for (var x = 0; x < quadsPerAxis; x++)
			{
				var i0 = y * vertsPerAxis + x;
				var i1 = i0 + 1;
				var i2 = i0 + vertsPerAxis;
				var i3 = i2 + 1;
				indices.Add((uint)i0);
				indices.Add((uint)i2);
				indices.Add((uint)i1);
				indices.Add((uint)i1);
				indices.Add((uint)i2);
				indices.Add((uint)i3);
			}
		}

		// Skirt vertices carry their vertex step as a negative y; the vertex shader (ResolveTerrainVertexHeight in
		// terrain_height_sampling.slang) hangs each one only as far below the edge as the ground around it needs.
		var skirtMarker = -GetSkirtVertexStep(quadsPerAxis);
		var topStart = vertices.Count;
		for (var x = 0; x < vertsPerAxis; x++)
		{
			var u = quadsPerAxis > 0 ? x / (float)quadsPerAxis : 0.0f;
			AddVertex(u, 0.0f, skirtMarker);
		}

		var bottomStart = vertices.Count;
		for (var x = 0; x < vertsPerAxis; x++)
		{
			var u = quadsPerAxis > 0 ? x / (float)quadsPerAxis : 0.0f;
			AddVertex(u, 1.0f, skirtMarker);
		}

		var leftStart = vertices.Count;
		for (var y = 0; y < vertsPerAxis; y++)
		{
			var v = quadsPerAxis > 0 ? y / (float)quadsPerAxis : 0.0f;
			AddVertex(0.0f, v, skirtMarker);
		}

		var rightStart = vertices.Count;
		for (var y = 0; y < vertsPerAxis; y++)
		{
			var v = quadsPerAxis > 0 ? y / (float)quadsPerAxis : 0.0f;
			AddVertex(1.0f, v, skirtMarker);
		}

		for (var x = 0; x < vertsPerAxis - 1; x++)
		{
			AddSkirtQuad(x, x + 1, topStart + x, topStart + x + 1);
			AddSkirtQuad((vertsPerAxis - 1) * vertsPerAxis + x + 1, (vertsPerAxis - 1) * vertsPerAxis + x, bottomStart + x + 1, bottomStart + x);
		}

		for (var y = 0; y < vertsPerAxis - 1; y++)
		{
			AddSkirtQuad((y + 1) * vertsPerAxis, y * vertsPerAxis, leftStart + y + 1, leftStart + y);
			AddSkirtQuad(y * vertsPerAxis + (vertsPerAxis - 1), (y + 1) * vertsPerAxis + (vertsPerAxis - 1), rightStart + y, rightStart + y + 1);
		}

		return new Mesh(vertices, indices, normals, uvs, tangents);

		void AddVertex(float x, float z, float y)
		{
			vertices.Add(new Vector4(x, y, z, 1.0f));
			normals.Add(Vector3.UnitY);
			uvs.Add(new Vector2(x, z));
			tangents.Add(new Vector4(1.0f, 0.0f, 0.0f, 1.0f));
		}

		void AddSkirtQuad(int a, int b, int skirtA, int skirtB)
		{
			indices.Add((uint)a);
			indices.Add((uint)b);
			indices.Add((uint)skirtA);
			indices.Add((uint)skirtA);
			indices.Add((uint)b);
			indices.Add((uint)skirtB);
		}
	}

	/// <summary>The spacing of a shared chunk mesh's vertices in chunk uv, which its skirt vertices store negated as y.</summary>
	internal static float GetSkirtVertexStep(int quadsPerAxis)
	{
		return 1.0f / Math.Max(quadsPerAxis, 1);
	}

	/// <summary>
	/// Chunks along each side of a tile. The last chunk of a row is narrower when the tile size is not a multiple of
	/// the chunk size; the grid restarts at each tile, so no chunk straddles a tile edge.
	/// </summary>
	private (int X, int Y) GetChunksPerTile()
	{
		var tileSize = _resolvedLayout.TileSizeMeters;
		var chunkSize = Math.Max(_resolvedChunkSizeMeters, 1.0f);

		return (
			Math.Max(1, (int)MathF.Ceiling(tileSize.X / chunkSize)),
			Math.Max(1, (int)MathF.Ceiling(tileSize.Y / chunkSize)));
	}

	private void BuildChunks((int X, int Y) chunksPerTile)
	{
		var tileSize = _resolvedLayout.TileSizeMeters;
		for (var tileIndex = 0; tileIndex < _orderedTiles.Length; tileIndex++)
		{
			var tile = _orderedTiles[tileIndex].Coordinate;
			var tileMin = _resolvedLayout.GetTileMinCorner(tile);
			var tileMaxX = (tile.X + 0.5f) * tileSize.X;
			var tileMaxZ = (tile.Y + 0.5f) * tileSize.Y;
			for (var chunkY = 0; chunkY < chunksPerTile.Y; chunkY++)
			{
				for (var chunkX = 0; chunkX < chunksPerTile.X; chunkX++)
				{
					var originX = tileMin.X + chunkX * _resolvedChunkSizeMeters;
					var originZ = tileMin.Y + chunkY * _resolvedChunkSizeMeters;
					var sizeX = MathF.Min(_resolvedChunkSizeMeters, tileMaxX - originX);
					var sizeZ = MathF.Min(_resolvedChunkSizeMeters, tileMaxZ - originZ);
					sizeX = MathF.Max(sizeX, 0.001f);
					sizeZ = MathF.Max(sizeZ, 0.001f);
					var uvOffsetX = (originX - tileMin.X) / tileSize.X;
					var uvOffsetZ = (originZ - tileMin.Y) / tileSize.Y;
					var uvScaleX = sizeX / tileSize.X;
					var uvScaleZ = sizeZ / tileSize.Y;
					var bounds = CreateChunkBounds(originX, originZ, sizeX, sizeZ, _resolvedHeightScale);
					var instanceData = new TerrainChunkInstanceData(
						new Vector4(originX, originZ, sizeX, sizeZ),
						new Vector4(uvScaleX, uvScaleZ, uvOffsetX, uvOffsetZ));
					var globalX = tile.X * chunksPerTile.X + chunkX;
					var globalY = tile.Y * chunksPerTile.Y + chunkY;
					_chunks.Add(new TerrainChunkRuntime(globalX, globalY, tile, bounds, instanceData));
					_rayTracingChunks.Add(new TerrainRayTracingChunkRuntime(
						globalX,
						globalY,
						tile,
						_resolvedRayTracingResolution,
						instanceData,
						geometryRevision: 1));
				}
			}
		}
	}

	/// <summary>
	/// Updates the heights chunks span, for the chunks of tiles whose heights changed since they were last measured.
	/// </summary>
	private void RefreshChunkHeightRanges()
	{
		for (var i = 0; i < _chunks.Count; i++)
		{
			var chunk = _chunks[i];
			if (_tiles.TryGetValue(chunk.Tile, out var tile) == false ||
			    chunk.HeightsVersion == tile.HeightsVersion)
			{
				continue;
			}

			var (minHeight, maxHeight) = tile.GetHeightRange(chunk.InstanceData.HeightmapUvScaleOffset);
			chunk.SetHeightRange(minHeight * _resolvedHeightScale, maxHeight * _resolvedHeightScale, tile.HeightsVersion);
		}
	}

	/// <summary>
	/// Marks the chunks a hole cuts through, which draw in the alpha-test lane, and gives their ray-tracing geometry the
	/// quads to leave out. Runs when a tile's holes change or the chunk layout is rebuilt.
	/// </summary>
	private void RefreshChunkHoles()
	{
		if (_chunkHolesStale == false)
		{
			return;
		}

		_chunkHolesStale = false;
		for (var i = 0; i < _chunks.Count; i++)
		{
			var chunk = _chunks[i];
			var rayTracingChunk = _rayTracingChunks[i];
			if (_tiles.TryGetValue(chunk.Tile, out var tile) == false ||
			    tile.Source.HoleMask is null)
			{
				chunk.SetHasHoles(false);
				rayTracingChunk.SetHoleQuads(null);
				continue;
			}

			var mask = tile.Source.HoleMask.MipLevels[0];
			var cellsX = tile.Source.HoleCellsX;
			var cellsY = tile.Source.HoleCellsY;
			var uvScaleOffset = chunk.InstanceData.HeightmapUvScaleOffset;
			var minCellX = (int)MathF.Floor(uvScaleOffset.Z * cellsX);
			var minCellY = (int)MathF.Floor(uvScaleOffset.W * cellsY);
			var maxCellX = (int)MathF.Ceiling((uvScaleOffset.Z + uvScaleOffset.X) * cellsX);
			var maxCellY = (int)MathF.Ceiling((uvScaleOffset.W + uvScaleOffset.Y) * cellsY);
			var hasHoles = TerrainHoleMask.AnyHoleInRegion(mask, minCellX, minCellY, maxCellX - minCellX, maxCellY - minCellY);
			chunk.SetHasHoles(hasHoles);
			rayTracingChunk.SetHoleQuads(hasHoles
				? TerrainChunkHoleQuads.Create(mask, cellsX, cellsY, uvScaleOffset, rayTracingChunk.ResolutionInQuads)
				: null);
		}
	}

	/// <summary>
	/// Bumps the ray-tracing geometry of every chunk whose samples, widened by the two-sample reach of the bicubic
	/// filter, touch an edited region; regions are mapped into the virtual heightfield, so chunks of neighbouring tiles
	/// that read the edited samples across an edge are rebuilt too.
	/// </summary>
	private void ApplyPendingRayTracingDirtyRegions()
	{
		if (_pendingRayTracingDirtyRegions.Count == 0)
		{
			return;
		}

		if (_rayTracingChunks.Count == 0)
		{
			_pendingRayTracingDirtyRegions.Clear();
			return;
		}

		var spanX = _resolvedLayout.HeightmapWidth - 1;
		var spanY = _resolvedLayout.HeightmapHeight - 1;
		foreach (var (tile, dirtyRegion) in _pendingRayTracingDirtyRegions)
		{
			if (dirtyRegion.IsEmpty)
			{
				continue;
			}

			var dirtyMinX = tile.X * spanX + dirtyRegion.X - 2;
			var dirtyMinY = tile.Y * spanY + dirtyRegion.Y - 2;
			var dirtyMaxX = tile.X * spanX + dirtyRegion.X + dirtyRegion.Width + 1;
			var dirtyMaxY = tile.Y * spanY + dirtyRegion.Y + dirtyRegion.Height + 1;
			for (var i = 0; i < _rayTracingChunks.Count; i++)
			{
				var chunk = _rayTracingChunks[i];
				var uv = chunk.InstanceData.HeightmapUvScaleOffset;
				var chunkMinX = chunk.Tile.X * spanX + uv.Z * spanX;
				var chunkMinY = chunk.Tile.Y * spanY + uv.W * spanY;
				var chunkMaxX = chunk.Tile.X * spanX + (uv.Z + uv.X) * spanX;
				var chunkMaxY = chunk.Tile.Y * spanY + (uv.W + uv.Y) * spanY;
				if (dirtyMaxX >= chunkMinX &&
				    dirtyMinX <= chunkMaxX &&
				    dirtyMaxY >= chunkMinY &&
				    dirtyMinY <= chunkMaxY)
				{
					chunk.IncrementGeometryRevision();
				}
			}
		}

		_pendingRayTracingDirtyRegions.Clear();
	}

	private static BoundingSphere CreateChunkBounds(float originX, float originZ, float sizeX, float sizeZ, float heightScale)
	{
		var center = new Vector3(originX + sizeX * 0.5f, heightScale * 0.5f, originZ + sizeZ * 0.5f);
		var halfExtents = new Vector3(sizeX * 0.5f, heightScale * 0.5f, sizeZ * 0.5f);
		return new BoundingSphere(center, halfExtents.Length());
	}

	private void CaptureReleasedSharedMeshes()
	{
		for (var lodIndex = 0; lodIndex < _sharedLodMeshes.Length; lodIndex++)
		{
			var mesh = _sharedLodMeshes[lodIndex];
			if (mesh is not null)
			{
				_pendingReleasedMeshes.Add(mesh);
			}
		}
	}

	private float ResolveChunkSizeMeters(TerrainComponent component)
	{
		if (component.ChunkSize > 0.01f)
		{
			return component.GetResolvedChunkSizeMeters();
		}

		if (_resolvedTerrainAsset is not null &&
		    component.ChunkSizeInQuads > 0)
		{
			var legacyQuads = component.GetResolvedLegacyChunkSizeInQuads();
			var quadsX = Math.Max(_resolvedLayout.HeightmapWidth - 1, 1);
			var quadsY = Math.Max(_resolvedLayout.HeightmapHeight - 1, 1);
			var chunkCountX = Math.Max(1, (quadsX + legacyQuads - 1) / legacyQuads);
			var chunkCountY = Math.Max(1, (quadsY + legacyQuads - 1) / legacyQuads);
			var sizeX = _resolvedLayout.TileSizeMeters.X / chunkCountX;
			var sizeY = _resolvedLayout.TileSizeMeters.Y / chunkCountY;
			return Math.Max(1.0f, MathF.Min(sizeX, sizeY));
		}

		return component.GetResolvedChunkSizeMeters();
	}

	internal static float[]? DecodeHeightSamples(Texture texture, out int width, out int height)
	{
		width = 0;
		height = 0;
		if (texture.MipLevels.Length == 0)
		{
			return null;
		}

		var mip = texture.MipLevels[0];
		width = mip.Width;
		height = mip.Height;
		if (width <= 0 || height <= 0)
		{
			return null;
		}

		return texture.Format switch
		{
			TextureFormat.R16Unorm => DecodeR16Height(mip.Data, width, height),
			TextureFormat.Rgba8Unorm => DecodeRgba8Height(mip.Data, width, height),
			TextureFormat.Bgra8Unorm => DecodeBgra8Height(mip.Data, width, height),
			TextureFormat.Bc1Unorm => DecodeBc1Height(mip.Data, width, height),
			_ => null
		};
	}
	private static float[] DecodeR16Height(byte[] data, int width, int height)
	{
		var result = new float[width * height];
		for (var i = 0; i < result.Length; i++)
		{
			var offset = i * 2;
			var encoded = (ushort)(data[offset] | (data[offset + 1] << 8));
			result[i] = encoded / 65535.0f;
		}

		return result;
	}

	private static float[] DecodeRgba8Height(byte[] data, int width, int height)
	{
		var result = new float[width * height];
		for (var i = 0; i < result.Length; i++)
		{
			result[i] = data[i * 4] / 255.0f;
		}

		return result;
	}

	private static float[] DecodeBgra8Height(byte[] data, int width, int height)
	{
		var result = new float[width * height];
		for (var i = 0; i < result.Length; i++)
		{
			result[i] = data[i * 4 + 2] / 255.0f;
		}

		return result;
	}

	public static ColorRGBA[] DecodeColorMap(Texture texture)
	{
		if (texture.MipLevels.Length == 0)
		{
			return Array.Empty<ColorRGBA>();
		}

		var mip = texture.MipLevels[0];
		return texture.Format switch
		{
			TextureFormat.Rgba8Unorm => DecodeRgba8Colors(mip.Data, mip.Width, mip.Height),
			TextureFormat.Bgra8Unorm => DecodeBgra8Colors(mip.Data, mip.Width, mip.Height),
			TextureFormat.Bc1Unorm => DecodeBc1Colors(mip.Data, mip.Width, mip.Height),
			_ => Array.Empty<ColorRGBA>()
		};
	}

	private static ColorRGBA[] DecodeRgba8Colors(byte[] data, int width, int height)
	{
		var result = new ColorRGBA[width * height];
		for (var i = 0; i < result.Length; i++)
		{
			var offset = i * 4;
			result[i] = new ColorRGBA(
				data[offset] / 255.0f,
				data[offset + 1] / 255.0f,
				data[offset + 2] / 255.0f,
				data[offset + 3] / 255.0f);
		}

		return result;
	}

	private static ColorRGBA[] DecodeBgra8Colors(byte[] data, int width, int height)
	{
		var result = new ColorRGBA[width * height];
		for (var i = 0; i < result.Length; i++)
		{
			var offset = i * 4;
			result[i] = new ColorRGBA(
				data[offset + 2] / 255.0f,
				data[offset + 1] / 255.0f,
				data[offset] / 255.0f,
				data[offset + 3] / 255.0f);
		}

		return result;
	}

	private static float[] DecodeBc1Height(byte[] data, int width, int height)
	{
		var colors = DecodeBc1Colors(data, width, height);
		var heights = new float[colors.Length];
		for (var i = 0; i < colors.Length; i++)
		{
			heights[i] = colors[i].R;
		}

		return heights;
	}

	private static ColorRGBA[] DecodeBc1Colors(byte[] data, int width, int height)
	{
		var result = new ColorRGBA[width * height];
		var blockWidth = (width + 3) / 4;
		var blockHeight = (height + 3) / 4;
		var offset = 0;
		Span<ColorRGBA> palette = stackalloc ColorRGBA[4];
		for (var blockY = 0; blockY < blockHeight; blockY++)
		{
			for (var blockX = 0; blockX < blockWidth; blockX++)
			{
				var color0 = (ushort)(data[offset] | (data[offset + 1] << 8));
				var color1 = (ushort)(data[offset + 2] | (data[offset + 3] << 8));
				var codes = (uint)(data[offset + 4] | (data[offset + 5] << 8) | (data[offset + 6] << 16) | (data[offset + 7] << 24));
				offset += 8;

				palette[0] = DecodeRgb565(color0);
				palette[1] = DecodeRgb565(color1);
				if (color0 > color1)
				{
					palette[2] = Lerp(palette[0], palette[1], 1.0f / 3.0f, 2.0f / 3.0f);
					palette[3] = Lerp(palette[0], palette[1], 2.0f / 3.0f, 1.0f / 3.0f);
				}
				else
				{
					palette[2] = Lerp(palette[0], palette[1], 0.5f, 0.5f);
					palette[3] = new ColorRGBA(0.0f, 0.0f, 0.0f, 0.0f);
				}

				for (var localY = 0; localY < 4; localY++)
				{
					for (var localX = 0; localX < 4; localX++)
					{
						var sampleX = blockX * 4 + localX;
						var sampleY = blockY * 4 + localY;
						if (sampleX >= width || sampleY >= height)
						{
							continue;
						}

						var codeIndex = localY * 4 + localX;
						var paletteIndex = (int)((codes >> (codeIndex * 2)) & 0x3);
						result[sampleY * width + sampleX] = palette[paletteIndex];
					}
				}
			}
		}

		return result;
	}

	private static ColorRGBA DecodeRgb565(ushort packed)
	{
		var r = (packed >> 11) & 0x1F;
		var g = (packed >> 5) & 0x3F;
		var b = packed & 0x1F;
		return new ColorRGBA(
			r / 31.0f,
			g / 63.0f,
			b / 31.0f,
			1.0f);
	}

	private static ColorRGBA Lerp(ColorRGBA a, ColorRGBA b, float aWeight, float bWeight)
	{
		return new ColorRGBA(
			a.R * aWeight + b.R * bWeight,
			a.G * aWeight + b.G * bWeight,
			a.B * aWeight + b.B * bWeight,
			a.A * aWeight + b.A * bWeight);
	}

	private int SelectLod(TerrainChunkRuntime chunk, Matrix4x4 worldTransform, Vector3 cameraOrigin, Vector3 localCamera)
	{
		// The chunk's bounding sphere is no use here: it spans the whole height scale, so on a tall terrain its centre is
		// hundreds of metres from the ground.
		var nearest = Vector3.Clamp(localCamera, chunk.LocalSurfaceMin, chunk.LocalSurfaceMax);
		var distance = Vector3.Distance(Vector3.Transform(nearest, worldTransform), cameraOrigin);
		for (var lodIndex = 0; lodIndex < _resolvedLodDistances.Length; lodIndex++)
		{
			if (distance < _resolvedLodDistances[lodIndex])
			{
				return lodIndex;
			}
		}

		return Math.Max(_resolvedLodCount - 1, 0);
	}

	private const int ChunkNeighborCount = 4;

	/// <summary>
	/// The index of each chunk's left, right, lower and upper neighbour, four per chunk, or -1 where it has none.
	/// Chunk coordinates are global to the terrain, so a neighbour in the next tile counts like any other.
	/// </summary>
	internal static int[] FindChunkNeighbors(IReadOnlyList<TerrainChunkRuntime> chunks)
	{
		var indexByCoordinate = new Dictionary<(int X, int Y), int>(chunks.Count);
		for (var i = 0; i < chunks.Count; i++)
		{
			indexByCoordinate[(chunks[i].ChunkX, chunks[i].ChunkY)] = i;
		}

		var neighbors = new int[chunks.Count * ChunkNeighborCount];
		for (var i = 0; i < chunks.Count; i++)
		{
			var chunk = chunks[i];
			neighbors[i * ChunkNeighborCount] = indexByCoordinate.GetValueOrDefault((chunk.ChunkX - 1, chunk.ChunkY), -1);
			neighbors[i * ChunkNeighborCount + 1] = indexByCoordinate.GetValueOrDefault((chunk.ChunkX + 1, chunk.ChunkY), -1);
			neighbors[i * ChunkNeighborCount + 2] = indexByCoordinate.GetValueOrDefault((chunk.ChunkX, chunk.ChunkY - 1), -1);
			neighbors[i * ChunkNeighborCount + 3] = indexByCoordinate.GetValueOrDefault((chunk.ChunkX, chunk.ChunkY + 1), -1);
		}

		return neighbors;
	}

	/// <summary>
	/// Coarsens no chunk past one level above any edge neighbour, so the skirts only ever bridge a one-level step.
	/// </summary>
	internal static void EnforceNeighborLodDelta(ReadOnlySpan<int> neighbors, int[] lods)
	{
		var changed = true;
		while (changed)
		{
			changed = false;
			for (var i = 0; i < lods.Length; i++)
			{
				for (var side = 0; side < ChunkNeighborCount; side++)
				{
					var neighborIndex = neighbors[i * ChunkNeighborCount + side];
					if (neighborIndex < 0)
					{
						continue;
					}

					if (lods[i] > lods[neighborIndex] + 1)
					{
						lods[i] = lods[neighborIndex] + 1;
						changed = true;
					}
				}
			}
		}
	}

	private bool TryGetInverseTransform(Matrix4x4 localToWorld, out Matrix4x4 worldToLocal)
	{
		worldToLocal = Matrix4x4.Identity;
		return _orderedTiles.Length > 0 &&
		       _orderedTiles[0].Heights.Length > 0 &&
		       Matrix4x4.Invert(localToWorld, out worldToLocal);
	}

	private Vector3 GetLocalVertexPosition(TerrainTileRuntime tile, int sampleX, int sampleY)
	{
		var position = _resolvedLayout.GetSampleLocalPosition(tile.Coordinate, sampleX, sampleY);

		return new Vector3(
			position.X,
			tile.Heights[sampleY * tile.SampleWidth + sampleX] * _resolvedHeightScale,
			position.Y);
	}

	/// <summary>Whether a segment, up to a fraction of its length, passes through an axis-aligned box.</summary>
	private static bool SegmentIntersectsBox(Vector3 origin, Vector3 direction, Vector3 boxMin, Vector3 boxMax, float maxFraction)
	{
		var entry = 0.0f;
		var exit = MathF.Min(maxFraction, 1.0f);
		for (var axis = 0; axis < 3; axis++)
		{
			var start = axis == 0 ? origin.X : (axis == 1 ? origin.Y : origin.Z);
			var delta = axis == 0 ? direction.X : (axis == 1 ? direction.Y : direction.Z);
			var min = axis == 0 ? boxMin.X : (axis == 1 ? boxMin.Y : boxMin.Z);
			var max = axis == 0 ? boxMax.X : (axis == 1 ? boxMax.Y : boxMax.Z);
			if (MathF.Abs(delta) < 1e-12f)
			{
				if (start < min ||
				    start > max)
				{
					return false;
				}

				continue;
			}

			var near = (min - start) / delta;
			var far = (max - start) / delta;
			if (near > far)
			{
				(near, far) = (far, near);
			}

			entry = MathF.Max(entry, near);
			exit = MathF.Min(exit, far);
			if (entry > exit)
			{
				return false;
			}
		}

		return true;
	}

	private static bool TryIntersectSegmentTriangle(
		Vector3 origin,
		Vector3 direction,
		Vector3 a,
		Vector3 b,
		Vector3 c,
		out float fraction,
		out Vector3 point,
		out Vector3 normal)
	{
		fraction = 0.0f;
		point = Vector3.Zero;
		normal = Vector3.UnitY;

		var edge1 = b - a;
		var edge2 = c - a;
		var p = Vector3.Cross(direction, edge2);
		var determinant = Vector3.Dot(edge1, p);
		if (MathF.Abs(determinant) <= 1e-8f)
		{
			return false;
		}

		var inverseDeterminant = 1.0f / determinant;
		var tVector = origin - a;
		var u = Vector3.Dot(tVector, p) * inverseDeterminant;
		if (u < 0.0f || u > 1.0f)
		{
			return false;
		}

		var q = Vector3.Cross(tVector, edge1);
		var v = Vector3.Dot(direction, q) * inverseDeterminant;
		if (v < 0.0f || u + v > 1.0f)
		{
			return false;
		}

		var t = Vector3.Dot(edge2, q) * inverseDeterminant;
		if (t < 0.0f || t > 1.0f)
		{
			return false;
		}

		var triangleNormal = Vector3.Cross(edge1, edge2);
		if (triangleNormal.LengthSquared() <= 1e-8f)
		{
			return false;
		}

		fraction = t;
		point = origin + direction * t;
		normal = Vector3.Normalize(triangleNormal);
		return true;
	}

	private static Vector3 TransformNormal(Vector3 normal, Matrix4x4 worldToLocal)
	{
		var normalMatrix = Matrix4x4.Transpose(worldToLocal);
		return NormalizeDirection(Vector3.TransformNormal(normal, normalMatrix));
	}

	private static bool HasTextureContentChanged(
		Texture? texture,
		int lastWidth,
		int lastHeight,
		TextureFormat lastFormat,
		byte[]? lastTopMipData)
	{
		if (texture is null)
		{
			return lastWidth != 0 || lastHeight != 0 || lastTopMipData is not null;
		}

		return texture.Width != lastWidth ||
		       texture.Height != lastHeight ||
		       texture.Format != lastFormat ||
		       ReferenceEquals(GetTopMipData(texture), lastTopMipData) == false;
	}

	private static byte[]? GetTopMipData(Texture? texture)
	{
		return texture is { MipLevels.Length: > 0 } ? texture.MipLevels[0].Data : null;
	}

	private static Vector3 NormalizeDirection(Vector3 value)
	{
		return value.LengthSquared() > 0.0f ? Vector3.Normalize(value) : Vector3.UnitY;
	}
}


internal readonly record struct TerrainRaycastHit(Vector3 Point, Vector3 Normal, float Fraction);

/// <summary>
/// One tile of a terrain's runtime: its heights decoded for CPU queries and physics, and their normals, which sample
/// the neighbouring tiles across shared edges.
/// </summary>
internal sealed class TerrainTileRuntime
{
	private float[] _heights = [];
	private Vector3[] _normals = [];
	private int _sourceRevision = -1;
	private int _sourceWidth;
	private int _sourceHeight;
	private Texture? _layerIndexSamplingSource;
	private Texture? _layerIndexSamplingTexture;
	private int _layerIndexSamplingSourceRevision = -1;

	internal TerrainTileRuntime(TerrainTile source)
	{
		Source = source ?? throw new ArgumentNullException(nameof(source));
		DrawIdentity = new WeakReference<object>(this);
	}

	/// <summary>The asset tile this runtime samples.</summary>
	public TerrainTile Source { get; }

	/// <summary>This tile, weakly, as the renderer keys its per-tile GPU resources; see <see cref="TerrainDrawTile.NormalMapOwner"/>.</summary>
	public WeakReference<object> DrawIdentity { get; }

	public TerrainTileCoordinate Coordinate => Source.Coordinate;

	/// <summary>Heights from 0 to 1, row by row; multiply by the terrain's height scale for metres.</summary>
	public ReadOnlyMemory<float> HeightSamples => _heights;

	public int SampleWidth { get; private set; }
	public int SampleHeight { get; private set; }

	/// <summary>The local bounds of the tile's surface, at its lowest and highest samples.</summary>
	public Vector3 LocalBoundsMin { get; private set; }
	public Vector3 LocalBoundsMax { get; private set; }

	internal float[] Heights => _heights;
	internal Vector3[] Normals => _normals;

	/// <summary>Changes whenever the sampled heights do.</summary>
	internal int HeightsVersion { get; private set; }

	private int _sampledHolesVersion = -1;

	/// <summary>Whether the source tile's holes changed since the last call, which then counts them as seen.</summary>
	internal bool ConsumeHolesChanged()
	{
		if (_sampledHolesVersion == Source.HolesVersion)
		{
			return false;
		}

		_sampledHolesVersion = Source.HolesVersion;
		return true;
	}

	/// <summary>
	/// Whether the heightmap's data was replaced since the heights were decoded. It compares the content revision, not
	/// the resource revision, which also changes when the renderer uploads the heightmap, and it does not read the mip
	/// data, which a texture whose CPU copy was released after upload would load again.
	/// </summary>
	internal bool HasSourceChanged()
	{
		var heightmap = Source.Heightmap;
		return _sourceRevision != heightmap.ContentRevision ||
		       _sourceWidth != heightmap.Width ||
		       _sourceHeight != heightmap.Height;
	}

	internal bool DecodeHeights(TerrainTileLayout layout, float heightScale)
	{
		var heightmap = Source.Heightmap;
		_sourceRevision = heightmap.ContentRevision;
		_sourceWidth = heightmap.Width;
		_sourceHeight = heightmap.Height;
		var heights = TerrainRuntimeData.DecodeHeightSamples(heightmap, out var width, out var height);
		if (heights is null ||
		    width < 2 ||
		    height < 2)
		{
			return false;
		}

		_heights = heights;
		HeightsVersion++;
		if (_normals.Length != heights.Length)
		{
			_normals = new Vector3[heights.Length];
		}

		SampleWidth = width;
		SampleHeight = height;
		var minHeight = float.MaxValue;
		var maxHeight = float.MinValue;
		for (var i = 0; i < heights.Length; i++)
		{
			minHeight = MathF.Min(minHeight, heights[i]);
			maxHeight = MathF.Max(maxHeight, heights[i]);
		}

		var minCorner = layout.GetTileMinCorner(Coordinate);
		LocalBoundsMin = new Vector3(minCorner.X, minHeight * heightScale, minCorner.Y);
		LocalBoundsMax = new Vector3(minCorner.X + layout.TileSizeMeters.X, maxHeight * heightScale, minCorner.Y + layout.TileSizeMeters.Y);

		return true;
	}

	internal void Clear()
	{
		_heights = [];
		_normals = [];
		HeightsVersion++;
		SampleWidth = 0;
		SampleHeight = 0;
	}

	/// <summary>
	/// The lowest and highest of the samples in part of the tile, from 0 to 1, or the full range without samples.
	/// </summary>
	/// <param name="uvScaleOffset">The part of the tile: its size in XY and its corner in ZW, as fractions of the tile.</param>
	internal (float Min, float Max) GetHeightRange(Vector4 uvScaleOffset)
	{
		if (_heights.Length == 0)
		{
			return (0.0f, 1.0f);
		}

		var lastX = SampleWidth - 1;
		var lastY = SampleHeight - 1;
		var minX = Math.Clamp((int)MathF.Floor(uvScaleOffset.Z * lastX), 0, lastX);
		var minY = Math.Clamp((int)MathF.Floor(uvScaleOffset.W * lastY), 0, lastY);
		var maxX = Math.Clamp((int)MathF.Ceiling((uvScaleOffset.Z + uvScaleOffset.X) * lastX), minX, lastX);
		var maxY = Math.Clamp((int)MathF.Ceiling((uvScaleOffset.W + uvScaleOffset.Y) * lastY), minY, lastY);
		var minHeight = float.MaxValue;
		var maxHeight = float.MinValue;
		for (var y = minY; y <= maxY; y++)
		{
			for (var x = minX; x <= maxX; x++)
			{
				var height = _heights[y * SampleWidth + x];
				minHeight = MathF.Min(minHeight, height);
				maxHeight = MathF.Max(maxHeight, height);
			}
		}

		return (minHeight, maxHeight);
	}

	/// <summary>
	/// The layer index map as the GPU samples it. Bindless textures are read as floats, so the integer map is copied
	/// into a normalised format; the copy is kept until the source changes.
	/// </summary>
	internal Texture? ResolveLayerIndexSamplingTexture(Texture? source)
	{
		if (source is null ||
		    source.Format != TextureFormat.Rgba8Uint)
		{
			return source;
		}

		var sourceRevision = source.ContentRevision;
		if (ReferenceEquals(_layerIndexSamplingSource, source) &&
		    _layerIndexSamplingSourceRevision == sourceRevision &&
		    _layerIndexSamplingTexture is not null)
		{
			return _layerIndexSamplingTexture;
		}

		var mipLevels = new TextureMipData[source.MipLevels.Length];
		for (var i = 0; i < source.MipLevels.Length; i++)
		{
			var mip = source.MipLevels[i];
			mipLevels[i] = new TextureMipData(mip.Width, mip.Height, mip.Data.ToArray());
		}

		if (_layerIndexSamplingTexture is null)
		{
			_layerIndexSamplingTexture = new Texture(
				$"{source.Name}:sampling",
				source.Width,
				source.Height,
				false,
				TextureFormat.Rgba8Unorm,
				mipLevels);
		}
		else
		{
			_layerIndexSamplingTexture.ApplyTextureData(source.Width, source.Height, false, TextureFormat.Rgba8Unorm, mipLevels);
		}

		_layerIndexSamplingSource = source;
		_layerIndexSamplingSourceRevision = sourceRevision;
		return _layerIndexSamplingTexture;
	}
}

internal sealed class TerrainChunkRuntime
{
	public TerrainChunkRuntime(int chunkX, int chunkY, TerrainTileCoordinate tile, BoundingSphere localBounds, TerrainChunkInstanceData instanceData)
	{
		ChunkX = chunkX;
		ChunkY = chunkY;
		Tile = tile;
		LocalBounds = localBounds;
		InstanceData = instanceData;
	}

	/// <summary>The chunk's column, global to the terrain: the same numbering continues across tile edges.</summary>
	public int ChunkX { get; }

	/// <summary>The chunk's row, global to the terrain.</summary>
	public int ChunkY { get; }

	/// <summary>The tile the chunk lies in. Its instance data's uv is in this tile's heightmap.</summary>
	public TerrainTileCoordinate Tile { get; }

	/// <summary>The sphere the chunk is culled by, which spans the terrain's whole height scale.</summary>
	public BoundingSphere LocalBounds { get; }

	/// <summary>Where the chunk lies in its tile, and whether a hole cuts through it.</summary>
	public TerrainChunkInstanceData InstanceData { get; private set; }

	internal void SetHasHoles(bool hasHoles)
	{
		if (InstanceData.HasHoles == hasHoles)
		{
			return;
		}

		InstanceData = InstanceData.WithHoles(hasHoles);
	}

	/// <summary>The local bounds of the chunk's ground, at its lowest and highest samples.</summary>
	public Vector3 LocalSurfaceMin { get; private set; }
	public Vector3 LocalSurfaceMax { get; private set; }

	/// <summary>The <see cref="TerrainTileRuntime.HeightsVersion"/> the surface bounds were measured at.</summary>
	internal int HeightsVersion { get; private set; } = -1;

	internal void SetHeightRange(float minHeight, float maxHeight, int heightsVersion)
	{
		var originSize = InstanceData.ChunkOriginSize;
		LocalSurfaceMin = new Vector3(originSize.X, minHeight, originSize.Y);
		LocalSurfaceMax = new Vector3(originSize.X + originSize.Z, maxHeight, originSize.Y + originSize.W);
		HeightsVersion = heightsVersion;
	}
}

internal sealed class TerrainRayTracingChunkRuntime
{
	public TerrainRayTracingChunkRuntime(
		int chunkX,
		int chunkY,
		TerrainTileCoordinate tile,
		int resolutionInQuads,
		TerrainChunkInstanceData instanceData,
		int geometryRevision)
	{
		ChunkX = chunkX;
		ChunkY = chunkY;
		Tile = tile;
		ResolutionInQuads = resolutionInQuads;
		InstanceData = instanceData;
		GeometryRevision = Math.Max(geometryRevision, 1);
	}

	public int ChunkX { get; }
	public int ChunkY { get; }
	public TerrainTileCoordinate Tile { get; }
	public int ResolutionInQuads { get; }
	public TerrainChunkInstanceData InstanceData { get; }
	public int GeometryRevision { get; private set; }

	/// <summary>The quads a hole removes from the chunk's ray-tracing geometry, or null when none do.</summary>
	public TerrainChunkHoleQuads? HoleQuads { get; private set; }

	internal void SetHoleQuads(TerrainChunkHoleQuads? holeQuads)
	{
		if (TerrainChunkHoleQuads.AreEqual(HoleQuads, holeQuads))
		{
			return;
		}

		HoleQuads = holeQuads;
	}

	public void IncrementGeometryRevision()
	{
		GeometryRevision = GeometryRevision == int.MaxValue ? 1 : GeometryRevision + 1;
	}

	public TerrainRayTracingChunkData CreateData(int chunkIndex)
	{
		return new TerrainRayTracingChunkData(
			chunkIndex,
			ResolutionInQuads,
			GeometryRevision,
			InstanceData.ChunkOriginSize,
			InstanceData.HeightmapUvScaleOffset,
			Tile,
			HoleQuads);
	}
}

internal readonly struct TerrainHeightmapDirtyRegion
{
	public TerrainHeightmapDirtyRegion(int x, int y, int width, int height, int textureWidth, int textureHeight)
	{
		TextureWidth = Math.Max(textureWidth, 0);
		TextureHeight = Math.Max(textureHeight, 0);
		if (TextureWidth == 0 || TextureHeight == 0 || width <= 0 || height <= 0)
		{
			X = 0;
			Y = 0;
			Width = 0;
			Height = 0;
			return;
		}

		var minX = Math.Clamp(x, 0, TextureWidth - 1);
		var minY = Math.Clamp(y, 0, TextureHeight - 1);
		var maxX = Math.Clamp(x + width - 1, 0, TextureWidth - 1);
		var maxY = Math.Clamp(y + height - 1, 0, TextureHeight - 1);
		X = Math.Min(minX, maxX);
		Y = Math.Min(minY, maxY);
		Width = Math.Max(0, Math.Max(minX, maxX) - X + 1);
		Height = Math.Max(0, Math.Max(minY, maxY) - Y + 1);
	}

	public int X { get; }
	public int Y { get; }
	public int Width { get; }
	public int Height { get; }
	public int TextureWidth { get; }
	public int TextureHeight { get; }
	public bool IsEmpty => Width <= 0 || Height <= 0 || TextureWidth <= 0 || TextureHeight <= 0;

	public static TerrainHeightmapDirtyRegion Union(in TerrainHeightmapDirtyRegion left, in TerrainHeightmapDirtyRegion right)
	{
		if (left.IsEmpty)
		{
			return right;
		}

		if (right.IsEmpty)
		{
			return left;
		}

		var textureWidth = Math.Max(left.TextureWidth, right.TextureWidth);
		var textureHeight = Math.Max(left.TextureHeight, right.TextureHeight);
		var minX = Math.Min(left.X, right.X);
		var minY = Math.Min(left.Y, right.Y);
		var maxX = Math.Max(left.X + left.Width - 1, right.X + right.Width - 1);
		var maxY = Math.Max(left.Y + left.Height - 1, right.Y + right.Height - 1);
		return new TerrainHeightmapDirtyRegion(minX, minY, maxX - minX + 1, maxY - minY + 1, textureWidth, textureHeight);
	}
}
