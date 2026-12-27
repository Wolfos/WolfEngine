using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.UI;

internal struct TerrainModifier : IEntityComponent
{
	public AssetRef<TerrainAsset> Terrain;
	public int Order;
	public int Seed;
	public int Layer;
	public bool Paint;
	public bool Sculpt;
	public float Width;
	public float Feather;
	public float Irregularity;
	public float Shoulder;
	public float Strength;

	public TerrainModifier(AssetRef<TerrainAsset> terrain, PenSettings settings)
	{
		Terrain = terrain;
		Seed = settings.Seed;
		Layer = settings.Layer;
		Paint = settings.Paint;
		Sculpt = settings.Sculpt;
		Width = settings.Width;
		Feather = settings.Feather;
		Irregularity = settings.Irregularity;
		Shoulder = settings.Shoulder;
		Strength = settings.Strength;
	}
}

internal struct SplineFoliage : IEntityComponent
{
	public AssetRef<FoliageType> Type;
	public float Spacing;
	public float Offset;
	public float Jitter;
	public float ScaleVariation;
	public int Side;
	public bool Yaw;

	public SplineFoliage(PenSettings settings)
	{
		Type = new()
		{
			NodeId = settings.Type
		};
		Spacing = settings.Spacing;
		Offset = settings.Offset;
		Jitter = settings.Jitter;
		ScaleVariation = settings.ScaleVariation;
		Side = settings.Side;
		Yaw = settings.Yaw;
	}
}

internal readonly record struct TerrainPath(
	Guid Id,
	TerrainModifier Modifier,
	SplineFoliage Row,
	Spline Shape,
	Matrix4x4 Matrix)
{
	public PenSettings Settings() => SettingsFor(Modifier, Row);

	internal static PenSettings SettingsFor(TerrainModifier modifier, SplineFoliage row)
	{
		if (row.Type.IsValid == false)
		{
			row = new SplineFoliage(new PenSettings());
		}

		var settings = new PenSettings
		{
			Seed = modifier.Seed,
			Paint = modifier.Paint,
			Sculpt = modifier.Sculpt,
			Layer = Math.Clamp(modifier.Layer, 0, 255),
			Width = modifier.Width,
			Feather = modifier.Feather,
			Shoulder = modifier.Shoulder,
			Strength = modifier.Strength,
			Irregularity = modifier.Irregularity,
			Foliage = row.Type.IsValid,
			Type = row.Type.NodeId,
			Spacing = row.Spacing,
			Offset = row.Offset,
			Jitter = row.Jitter,
			ScaleVariation = row.ScaleVariation,
			Side = row.Side,
			Yaw = row.Yaw
		};
		settings.Clamp();

		return settings;
	}

	public SplineSamples Sample()
	{
		var points = new Vector3[Shape.Points.Length];

		for (int i = 0; i < points.Length; i++)
		{
			points[i] = Vector3.Transform(Shape.Points[i], Matrix);
		}

		return SplineMath.Sample(points, Shape.Closed, Shape.Interpolation, [], 0.5f);
	}
}

internal sealed class TerrainModifiers
{
	private sealed record Stamp(int Value, Dictionary<FoliageInstanceId, Guid> Owners);
	private readonly ConditionalWeakTable<TerrainAsset, Stamp> _previews = new();

	internal Guid Owner(TerrainAsset? preview, FoliageInstanceId id) =>
		preview != null && _previews.TryGetValue(preview, out var stamp)
			? stamp.Owners.GetValueOrDefault(id)
			: Guid.Empty;

	internal List<TerrainPath> Paths(EditorScene scene, Entity terrain)
	{
		var world = scene.World;
		var id = world.GetComponent<TerrainComponent>(terrain).TerrainAsset.NodeId;
		var paths = new List<TerrainPath>();

		if (Matrix4x4.Invert(world.GetComponent<WorldTransform>(terrain).LocalToWorld, out var worldToTerrain) == false)
		{
			return paths;
		}

		foreach (var entry in world.View<TerrainModifier, WorldTransform>())
		{
			var entity = entry.Entity;

			if (entry.First.Terrain.NodeId != id ||
				world.HasComponent<Spline>(entity) == false ||
				world.IsComponentEnabled(entity, typeof(Spline)) == false)
			{
				continue;
			}

			var shape = world.GetComponent<Spline>(entity);

			if (shape.Points is not { Length: >= 2 })
			{
				continue;
			}

			bool hasRow = world.HasComponent<SplineFoliage>(entity) &&
			              world.IsComponentEnabled(entity, typeof(SplineFoliage));
			var row = hasRow ? world.GetComponent<SplineFoliage>(entity) : default;
			var splineToTerrain = entry.Second.LocalToWorld * worldToTerrain;
			var pathId = scene.EntityIds.GetValueOrDefault(entity);
			paths.Add(new TerrainPath(pathId, entry.First, row, shape, splineToTerrain));
		}

		return paths;
	}

	internal void Update(EditorScene scene)
	{
		var draft = scene.TerrainPathDraft;
		scene.TerrainPathDraft = default;

		foreach (var entry in scene.World.View<TerrainComponent, WorldTransform>())
		{
			ref var component = ref entry.First;
			var paths = Paths(scene, entry.Entity);

			if (draft.IsValid && scene.EntityIds.TryGetValue(draft, out var draftId))
			{
				paths.RemoveAll(p => p.Id == draftId);
			}

			if (paths.Count == 0 || component.TerrainAsset.Asset is not { } source)
			{
				if (component.ModifierPreview == null)
				{
					continue;
				}

				component.ModifierPreview = null;
			}
			else
			{
				var key = PreviewKey(source, component, paths);

				if (component.ModifierPreview is { } preview &&
					_previews.TryGetValue(preview, out var stamp) &&
					stamp.Value == key)
				{
					continue;
				}

				var next = new Stamp(key, []);
				component.ModifierPreview = Evaluate(source, component, paths, next.Owners);
				_previews.Add(component.ModifierPreview, next);
			}

			TerrainColliderRefresh.MarkTerrainAssetChanged(scene.World, component.TerrainAsset.NodeId);
		}
	}

	private static int PreviewKey(TerrainAsset source, TerrainComponent component, List<TerrainPath> paths)
	{
		var hash = new HashCode();
		hash.Add(source);
		hash.Add(source.Revision);
		hash.Add(source.Foliage.Revision);
		hash.Add(component.WorldSize);
		hash.Add(component.HeightScale);

		foreach (var tile in source.Tiles)
		{
			hash.Add(tile.Heightmap.ContentRevision);
			hash.Add(tile.LayerIndexMap.ContentRevision);
			hash.Add(tile.LayerWeightMap.ContentRevision);
			hash.Add(tile.HolesVersion);
		}

		foreach (var path in paths)
		{
			hash.Add(path.Id);
			hash.Add(path.Matrix);
			hash.Add(path.Settings());
			hash.Add(path.Modifier.Order);
			hash.Add(path.Shape.Closed);
			hash.Add(path.Shape.Interpolation);

			foreach (var point in path.Shape.Points)
			{
				hash.Add(point);
			}
		}

		return hash.ToHashCode();
	}

	/// <summary>Editor previews and cooked terrain use the same path order and sampling rules.</summary>
	internal TerrainAsset Evaluate(
		TerrainAsset source,
		TerrainComponent component,
		List<TerrainPath> paths,
		Dictionary<FoliageInstanceId, Guid>? owners = null)
	{
		component.ModifierPreview = source;
		var evaluation = new Evaluation(source, component);

		foreach (var path in paths.OrderBy(path => path.Modifier.Order).ThenBy(path => path.Id))
		{
			evaluation.Apply(path);
		}

		return evaluation.Finish(component, owners);
	}

	private sealed class Evaluation
	{
		private readonly TerrainAsset _source;
		private readonly TerrainAsset _result;
		private readonly Guid _assetId;
		private readonly TerrainTileLayout _layout;
		private readonly float _heightScale;
		private readonly HashSet<TerrainTile> _paintedTiles = [];
		private readonly List<(Guid Owner, SplineSamples Curve, PenSettings Settings)> _rows = [];

		public Evaluation(TerrainAsset source, TerrainComponent component)
		{
			_source = source;
			_assetId = component.TerrainAsset.NodeId;
			_layout = source.GetLayout(component.GetResolvedTileSize());
			_heightScale = component.GetResolvedHeightScale();
			_result = new TerrainAsset(
				source.Name,
				source.HeightmapWidth, source.HeightmapHeight, source.LayerMapWidth, source.LayerMapHeight)
			{
				TileSizeMeters = source.TileSizeMeters,
				HeightScaleMeters = source.HeightScaleMeters,
				LayerSet = source.LayerSet
			};
		}

		public void Apply(TerrainPath path)
		{
			var curve = path.Sample();
			var settings = path.Settings();

			if (settings.Sculpt)
			{
				Sculpt(curve, settings);
			}

			if (settings.Paint)
			{
				Paint(curve, settings);
			}

			// Trees must sample the final grade, including roads that cross this one later.
			if (settings.Foliage)
			{
				_rows.Add((path.Id, curve, settings));
			}
		}

		private TerrainTile? GetWritableTile(TerrainTileCoordinate coordinate)
		{
			if (_result.TryGetTile(coordinate, out var copy))
			{
				return copy;
			}

			if (_source.TryGetTile(coordinate, out var original) == false)
			{
				return null;
			}

			_result.ApplyTileSnapshots([original.CaptureSnapshot(_assetId)]);

			return _result.GetTile(coordinate);
		}

		private void Sculpt(SplineSamples curve, PenSettings settings)
		{
			// A corner sample belongs to all four neighbouring tiles.
			Span<(TerrainTileCoordinate Tile, int X, int Z)> samples = stackalloc (TerrainTileCoordinate, int, int)[4];

			foreach (var ((x, z), pixel) in TerrainPenPath.HeightSamples(curve, settings, _layout))
			{
				int count = _layout.GetTilesStoringGlobalSample(x, z, samples);

				foreach (var (coordinate, localX, localZ) in samples[..count])
				{
					var tile = GetWritableTile(coordinate);

					if (tile == null)
					{
						continue;
					}

					var data = tile.Heightmap.MipLevels[0].Data;
					var heights = MemoryMarshal.Cast<byte, ushort>(data.AsSpan());
					int index = localZ * tile.HeightmapWidth + localX;
					heights[index] = pixel.BlendHeight(heights[index], _heightScale, settings.Strength);
				}
			}
		}

		private void Paint(SplineSamples curve, PenSettings settings)
		{
			foreach (var ((x, z), pixel) in TerrainPenPath.LayerTexels(curve, settings, _layout))
			{
				var (coordinate, localX, localZ) = _layout.GetTileStoringGlobalLayerTexel(x, z);
				var tile = GetWritableTile(coordinate);

				if (tile == null)
				{
					continue;
				}

				_paintedTiles.Add(tile);
				pixel.PaintLayer(tile, localX, localZ, settings.Layer);
			}
		}

		public TerrainAsset Finish(TerrainComponent component, Dictionary<FoliageInstanceId, Guid>? owners)
		{
			// Rebuild the mip chain once per tile after all paint operations.
			foreach (var tile in _paintedTiles)
			{
				var indices = tile.LayerIndexMap.MipLevels[0].Data;
				var weights = tile.LayerWeightMap.MipLevels[0].Data;
				tile.WriteLayers(0, 0, tile.LayerMapWidth, tile.LayerMapHeight, indices, weights);
			}

			// Only share untouched tiles once no more writes are possible.
			foreach (var tile in _source.Tiles)
			{
				if (_result.ContainsTile(tile.Coordinate) == false)
				{
					_result.AddLoadedTile(tile);
				}
			}

			var paintedFoliage = _source.Foliage;
			_result.Foliage.LoadHeader(paintedFoliage.CellSizeMeters, paintedFoliage.Types);

			foreach (var tile in paintedFoliage.Tiles)
			{
				_result.Foliage.ApplyTile(paintedFoliage.CaptureTile(tile.Coordinate));
			}

			component.ModifierPreview = _result;
			PlantRows(component, owners);

			return _result;
		}

		private void PlantRows(TerrainComponent component, Dictionary<FoliageInstanceId, Guid>? owners)
		{
			var surface = new TerrainRuntimeData();

			if (_rows.Count == 0 || surface.EnsureSampling(component) == false)
			{
				return;
			}

			var instances = new List<FoliageInstance>();
			var nextIndices = new Dictionary<TerrainFoliageCellKey, int>();

			foreach (var (owner, curve, settings) in _rows)
			{
				int typeIndex = _result.Foliage.AddType(new() { NodeId = settings.Type });

				foreach (var plant in TerrainPenPath.Plants(curve, settings))
				{
					var position = plant.Position;

					if (surface.TrySampleLocalSurface(position.X, position.Y, out var ground, out _) == false)
					{
						continue;
					}

					if (owners != null)
					{
						var id = NextInstanceId(position, nextIndices);
						owners[id] = owner;
					}

					var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, plant.Yaw);
					instances.Add(new FoliageInstance(ground, rotation, plant.Scale, typeIndex));
				}
			}

			_result.Foliage.AddInstances(_layout, instances);
		}

		// AddInstances appends in input order within each cell, after painted instances.
		private FoliageInstanceId NextInstanceId(
			Vector2 position,
			Dictionary<TerrainFoliageCellKey, int> nextIndices)
		{
			var cell = _result.Foliage.ResolveCell(_layout, position);

			if (nextIndices.TryGetValue(cell, out var index) == false)
			{
				index = _result.Foliage.GetCell(cell)?.InstanceCount ?? 0;
			}

			nextIndices[cell] = index + 1;

			return new FoliageInstanceId(cell.Tile, cell.X, cell.Z, index);
		}
	}
}
