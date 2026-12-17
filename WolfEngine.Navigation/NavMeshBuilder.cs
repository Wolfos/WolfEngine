using System.Diagnostics;
using System.Numerics;
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour.TileCache;
using DotRecast.Detour.TileCache.Io.Compress;
using DotRecast.Recast;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

/// <summary>How far a bake has got.</summary>
internal readonly record struct NavMeshBuildProgress(int TilesBuilt, int TileCount);

/// <summary>What a bake produced.</summary>
/// <param name="EmptyTiles">Tiles with nothing walkable, which store no layers.</param>
internal readonly record struct NavMeshBuildStats(
	int TileCountX,
	int TileCountZ,
	int LayerCount,
	int EmptyTiles,
	long CompressedBytes,
	TimeSpan Duration);

/// <summary>
/// Bakes navmeshes with Recast, through DotRecast: rasterises a <see cref="NavMeshBuildInput"/> into voxels tile by
/// tile, in parallel, and keeps each tile's walkable height layers as compressed tile-cache layers in a
/// <see cref="NavMeshData"/>. See docs/navigation.md.
/// </summary>
internal static class NavMeshBuilder
{
	/// <summary>More tiles than this is almost certainly a mistake, such as an unbounded bake of a huge background terrain.</summary>
	public const int MaximumTileCount = 1_000_000;

	internal static readonly DtTileCacheStorageParams StorageParams = new(RcByteOrder.LITTLE_ENDIAN, true);

	/// <summary>Collects <paramref name="world"/>'s geometry and bakes it on the calling thread's thread pool.</summary>
	public static NavMeshData Build(World world, NavMeshBuildSettings settings)
	{
		return Build(NavMeshBuildInput.Collect(world, settings), null, CancellationToken.None, out _);
	}

	/// <summary>Bakes collected geometry. Safe to call on any thread.</summary>
	/// <exception cref="InvalidOperationException">There is nothing to bake, or far too many tiles.</exception>
	public static NavMeshData Build(
		NavMeshBuildInput input,
		IProgress<NavMeshBuildProgress>? progress,
		CancellationToken cancellationToken,
		out NavMeshBuildStats stats)
	{
		ArgumentNullException.ThrowIfNull(input);

		if (input.IsEmpty || input.BoundsMin.X > input.BoundsMax.X || input.BoundsMin.Z > input.BoundsMax.Z)
		{
			throw new InvalidOperationException("There is no terrain or static collider to bake a navmesh from.");
		}

		var stopwatch = Stopwatch.StartNew();
		var settings = input.Settings;
		var config = CreateConfig(settings);
		var boundsMin = ToRc(input.BoundsMin);
		var boundsMax = ToRc(input.BoundsMax);
		boundsMin.Y -= settings.AgentHeight;
		boundsMax.Y += settings.AgentHeight;
		RcRecast.CalcTileCount(boundsMin, boundsMax, config.Cs, config.TileSizeX, config.TileSizeZ, out var tileCountX, out var tileCountZ);
		var tileCount = (long)tileCountX * tileCountZ;
		if (tileCount > MaximumTileCount)
		{
			throw new InvalidOperationException(
				$"The bake would make {tileCount} tiles of {settings.TileSizeCells * settings.CellSize:0.#} m. Bound it with the surface's bounds, or use larger cells or tiles.");
		}

		var results = new List<NavMeshTileLayer>?[tileCount];
		var built = 0;
		var options = new ParallelOptions
		{
			CancellationToken = cancellationToken,
			MaxDegreeOfParallelism = Environment.ProcessorCount
		};
		Parallel.For(0, (int)tileCount, options, index =>
		{
			var tileX = index % tileCountX;
			var tileZ = index / tileCountX;
			results[index] = BuildTile(input, config, boundsMin, boundsMax, tileX, tileZ);
			var done = Interlocked.Increment(ref built);
			if (progress is not null && (done % 64 == 0 || done == tileCount))
			{
				progress.Report(new NavMeshBuildProgress(done, (int)tileCount));
			}
		});

		var data = new NavMeshData
		{
			BuildId = Guid.NewGuid(),
			Settings = settings,
			Origin = new Vector3(boundsMin.X, boundsMin.Y, boundsMin.Z),
			BoundsMax = new Vector3(boundsMax.X, boundsMax.Y, boundsMax.Z),
			TileCountX = tileCountX,
			TileCountZ = tileCountZ
		};
		var emptyTiles = 0;
		long bytes = 0;
		foreach (var layers in results)
		{
			if (layers is null || layers.Count == 0)
			{
				emptyTiles++;
				continue;
			}

			foreach (var layer in layers)
			{
				data.Layers.Add(layer);
				bytes += layer.Data.Length;
			}
		}

		stats = new NavMeshBuildStats(tileCountX, tileCountZ, data.Layers.Count, emptyTiles, bytes, stopwatch.Elapsed);

		return data;
	}

	internal static RcConfig CreateConfig(in NavMeshBuildSettings settings)
	{
		return new RcConfig(
			true,
			settings.TileSizeCells,
			settings.TileSizeCells,
			NavMeshBuildSettings.BorderCells(settings),
			RcPartition.LAYERS,
			settings.CellSize,
			settings.CellHeight,
			settings.AgentMaxSlope,
			settings.AgentHeight,
			settings.AgentRadius,
			settings.AgentMaxClimb,
			settings.MinRegionArea,
			settings.MergeRegionArea,
			settings.EdgeMaxLength,
			settings.EdgeMaxError,
			6,
			6.0f,
			1.0f,
			true,
			true,
			true,
			new RcAreaModification(RcRecast.RC_WALKABLE_AREA),
			false);
	}

	private static List<NavMeshTileLayer> BuildTile(
		NavMeshBuildInput input,
		RcConfig config,
		RcVec3f boundsMin,
		RcVec3f boundsMax,
		int tileX,
		int tileZ)
	{
		var builderConfig = new RcBuilderConfig(config, boundsMin, boundsMax, tileX, tileZ);
		var context = new RcContext();
		var heightfield = new RcHeightfield(
			builderConfig.width,
			builderConfig.height,
			builderConfig.bmin,
			builderConfig.bmax,
			config.Cs,
			config.Ch,
			config.BorderSize);
		var walkableThreshold = MathF.Cos(config.WalkableSlopeAngle / 180.0f * MathF.PI);
		var rasterized = RasterizeMeshes(input, context, config, builderConfig, heightfield, walkableThreshold);
		rasterized |= RasterizeTerrains(input, context, config, builderConfig, heightfield, walkableThreshold);
		if (rasterized == false)
		{
			return [];
		}

		RcFilters.FilterLowHangingWalkableObstacles(context, config.WalkableClimb, heightfield);
		RcFilters.FilterLedgeSpans(context, config.WalkableHeight, config.WalkableClimb, heightfield);
		RcFilters.FilterWalkableLowHeightSpans(context, config.WalkableHeight, heightfield);
		var compact = RcCompacts.BuildCompactHeightfield(context, config.WalkableHeight, config.WalkableClimb, heightfield);
		RcAreas.ErodeWalkableArea(context, config.WalkableRadius, compact);
		if (RcLayers.BuildHeightfieldLayers(context, compact, config.BorderSize, config.WalkableHeight, out var layerSet) == false ||
		    layerSet?.layers is null)
		{
			return [];
		}

		var compressor = DtTileCacheCompressorFactory.Shared.Create(0);
		var layers = new List<NavMeshTileLayer>(layerSet.layers.Length);
		for (var i = 0; i < layerSet.layers.Length; i++)
		{
			var layer = layerSet.layers[i];
			var header = new DtTileCacheLayerHeader
			{
				magic = DtTileCacheLayerHeader.DT_TILECACHE_MAGIC,
				version = DtTileCacheLayerHeader.DT_TILECACHE_VERSION,
				tx = tileX,
				ty = tileZ,
				tlayer = i,
				bmin = layer.bmin,
				bmax = layer.bmax,
				width = layer.width,
				height = layer.height,
				minx = layer.minx,
				maxx = layer.maxx,
				miny = layer.miny,
				maxy = layer.maxy,
				hmin = layer.hmin,
				hmax = layer.hmax
			};
			var bytes = DtTileCacheBuilder.CompressTileCacheLayer(
				header,
				layer.heights,
				layer.areas,
				layer.cons,
				StorageParams.Order,
				StorageParams.Compatibility,
				compressor);
			layers.Add(new NavMeshTileLayer
			{
				X = tileX,
				Z = tileZ,
				Layer = i,
				Data = bytes
			});
		}

		return layers;
	}

	private static bool RasterizeMeshes(
		NavMeshBuildInput input,
		RcContext context,
		RcConfig config,
		RcBuilderConfig builderConfig,
		RcHeightfield heightfield,
		float walkableThreshold)
	{
		var rectMin = new RcVec2f(builderConfig.bmin.X, builderConfig.bmin.Z);
		var rectMax = new RcVec2f(builderConfig.bmax.X, builderConfig.bmax.Z);
		var rasterized = false;
		foreach (var mesh in input.Meshes)
		{
			if (mesh.Max.X < rectMin.X ||
			    mesh.Min.X > rectMax.X ||
			    mesh.Max.Z < rectMin.Y ||
			    mesh.Min.Z > rectMax.Y)
			{
				continue;
			}

			var vertices = mesh.Mesh.GetVerts();
			foreach (var node in mesh.Mesh.GetChunksOverlappingRect(rectMin, rectMax))
			{
				var triangles = node.tris;
				var triangleCount = triangles.Length / 3;
				var areas = new int[triangleCount];
				for (var i = 0; i < triangleCount; i++)
				{
					areas[i] = IsWalkable(vertices, triangles[i * 3], triangles[i * 3 + 1], triangles[i * 3 + 2], walkableThreshold)
						? mesh.Area
						: RcRecast.RC_NULL_AREA;
				}

				RcRasterizations.RasterizeTriangles(context, vertices, triangles, areas, triangleCount, heightfield, config.WalkableClimb);
				rasterized = true;
			}
		}

		return rasterized;
	}

	private static bool RasterizeTerrains(
		NavMeshBuildInput input,
		RcContext context,
		RcConfig config,
		RcBuilderConfig builderConfig,
		RcHeightfield heightfield,
		float walkableThreshold)
	{
		var rasterized = false;
		var worldMin = new Vector3(builderConfig.bmin.X, builderConfig.bmin.Y, builderConfig.bmin.Z);
		var worldMax = new Vector3(builderConfig.bmax.X, builderConfig.bmax.Y, builderConfig.bmax.Z);
		var vertices = new List<float>();
		var triangles = new List<int>();
		foreach (var terrain in input.Terrains)
		{
			NavMeshBuildInput.TransformBounds(worldMin, worldMax, terrain.WorldToLocal, out var localMin, out var localMax);
			foreach (var tile in terrain.Tiles)
			{
				vertices.Clear();
				triangles.Clear();
				AppendTerrainTriangles(terrain, tile, localMin, localMax, vertices, triangles);
				if (triangles.Count == 0)
				{
					continue;
				}

				var vertexArray = vertices.ToArray();
				var triangleArray = triangles.ToArray();
				var triangleCount = triangleArray.Length / 3;
				var areas = new int[triangleCount];
				for (var i = 0; i < triangleCount; i++)
				{
					areas[i] = IsWalkable(vertexArray, triangleArray[i * 3], triangleArray[i * 3 + 1], triangleArray[i * 3 + 2], walkableThreshold)
						? NavMeshAreas.Walkable
						: RcRecast.RC_NULL_AREA;
				}

				RcRasterizations.RasterizeTriangles(context, vertexArray, triangleArray, areas, triangleCount, heightfield, config.WalkableClimb);
				rasterized = true;
			}
		}

		return rasterized;
	}

	private static void AppendTerrainTriangles(
		NavMeshBuildInput.TerrainSource terrain,
		NavMeshBuildInput.TerrainTileSource tile,
		Vector3 localMin,
		Vector3 localMax,
		List<float> vertices,
		List<int> triangles)
	{
		var spacing = terrain.SampleSpacing;
		if (spacing.X <= 0.0f || spacing.Y <= 0.0f)
		{
			return;
		}

		var firstX = Math.Max(0, (int)MathF.Floor((localMin.X - tile.MinCorner.X) / spacing.X));
		var lastX = Math.Min(tile.SampleWidth - 1, (int)MathF.Ceiling((localMax.X - tile.MinCorner.X) / spacing.X));
		var firstZ = Math.Max(0, (int)MathF.Floor((localMin.Z - tile.MinCorner.Y) / spacing.Y));
		var lastZ = Math.Min(tile.SampleHeight - 1, (int)MathF.Ceiling((localMax.Z - tile.MinCorner.Y) / spacing.Y));
		if (lastX <= firstX || lastZ <= firstZ)
		{
			return;
		}

		var columns = lastX - firstX + 1;
		for (var z = firstZ; z <= lastZ; z++)
		{
			for (var x = firstX; x <= lastX; x++)
			{
				var height = tile.Heights[z * tile.SampleWidth + x] * terrain.HeightScale;
				var local = new Vector3(tile.MinCorner.X + x * spacing.X, height, tile.MinCorner.Y + z * spacing.Y);
				var world = Vector3.Transform(local, terrain.LocalToWorld);
				vertices.Add(world.X);
				vertices.Add(world.Y);
				vertices.Add(world.Z);
			}
		}

		for (var z = 0; z < lastZ - firstZ; z++)
		{
			for (var x = 0; x < columns - 1; x++)
			{
				var corner = z * columns + x;
				triangles.Add(corner);
				triangles.Add(corner + columns);
				triangles.Add(corner + 1);

				triangles.Add(corner + 1);
				triangles.Add(corner + columns);
				triangles.Add(corner + columns + 1);
			}
		}
	}

	/// <summary>Whether a triangle is flat enough to walk on, facing up or down.</summary>
	private static bool IsWalkable(float[] vertices, int a, int b, int c, float walkableThreshold)
	{
		var v0 = new Vector3(vertices[a * 3], vertices[a * 3 + 1], vertices[a * 3 + 2]);
		var v1 = new Vector3(vertices[b * 3], vertices[b * 3 + 1], vertices[b * 3 + 2]);
		var v2 = new Vector3(vertices[c * 3], vertices[c * 3 + 1], vertices[c * 3 + 2]);
		var normal = Vector3.Cross(v1 - v0, v2 - v0);
		var length = normal.Length();
		if (length <= 1e-12f)
		{
			return false;
		}

		return MathF.Abs(normal.Y / length) > walkableThreshold;
	}

	internal static RcVec3f ToRc(Vector3 value)
	{
		return new RcVec3f(value.X, value.Y, value.Z);
	}

	internal static Vector3 ToVector3(RcVec3f value)
	{
		return new Vector3(value.X, value.Y, value.Z);
	}
}
