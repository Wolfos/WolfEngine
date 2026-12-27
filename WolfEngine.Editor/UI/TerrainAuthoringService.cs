using System.Numerics;
using WolfEngine.Editor.Projects;
using WolfEngine.ECS;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UI;

internal enum TerrainAuthoringSurfaceTarget
{
	Heightmap,
	LayerMaps
}

internal enum TerrainBrushOperation
{
	RaiseLower,
	Flatten,
	Smooth,
	PaintLayer
}

/// <param name="LayerIndex">
/// The layer a paint stroke writes, as the layer maps store it: 1 is the layer set's first layer, and 0 is Auto, which
/// leaves the texel to the slope rules.
/// </param>
internal readonly record struct TerrainBrushSettings(
	float RadiusMeters,
	float Strength,
	float Falloff,
	int LayerIndex,
	float? FlattenHeightNormalized);

internal readonly record struct TerrainBrushModifierState(bool Invert);

internal readonly record struct TerrainBrushStrokeRequest(
	TerrainAuthoringSurfaceTarget SurfaceTarget,
	TerrainBrushOperation Operation,
	TerrainBrushSettings Settings);

internal interface ITerrainAuthoringService
{
	bool HasActiveStroke { get; }
	bool BeginStroke(EditorScene scene, Entity terrainEntity, TerrainBrushStrokeRequest request);
	void AppendStamp(Vector3 localPosition, float pressure, TerrainBrushModifierState modifiers);
	bool EndStroke();
	void CancelStroke();
}

/// <summary>
/// Sculpt and layer-paint strokes on a terrain, across its tiles. A height stroke edits the terrain's virtual heightfield
/// (<see cref="TerrainStrokeHeightfield"/>), so a brush crossing a tile edge changes both copies of the shared edge
/// samples alike, and the terrain draws preview copies of the touched tiles until the stroke ends. A layer stroke paints
/// the virtual layer map straight into the tiles. Ending a stroke records one undo step holding only the tiles it touched.
/// See docs/terrain.md.
/// </summary>
internal sealed partial class TerrainAuthoringService : ITerrainAuthoringService
{
	/// <summary>The height change of a full-strength raise stamp at the brush centre, as a fraction of the height scale.</summary>
	private const float RaiseLowerStampHeight = 0.025f;

	/// <summary>Stamps covering more samples than this are computed on several threads.</summary>
	private const int ParallelSampleThreshold = 16384;

	private readonly IEditorUndoRedoService _undoRedoService;
	private readonly IEditorInteractionState _interactionState;
	private readonly ITerrainAssetPersistenceService _terrainAssetPersistenceService;
	private readonly FoliageAuthoringService? _foliageAuthoringService;
	private StrokeState? _activeStroke;

	public TerrainAuthoringService(
		IEditorUndoRedoService undoRedoService,
		IEditorInteractionState interactionState,
		ITerrainAssetPersistenceService terrainAssetPersistenceService,
		FoliageAuthoringService? foliageAuthoringService = null)
	{
		_undoRedoService = undoRedoService ?? throw new ArgumentNullException(nameof(undoRedoService));
		_interactionState = interactionState ?? throw new ArgumentNullException(nameof(interactionState));
		_terrainAssetPersistenceService = terrainAssetPersistenceService ?? throw new ArgumentNullException(nameof(terrainAssetPersistenceService));
		_foliageAuthoringService = foliageAuthoringService;
	}

	public bool HasActiveStroke => _activeStroke is not null;

	public bool BeginStroke(EditorScene scene, Entity terrainEntity, TerrainBrushStrokeRequest request)
	{
		ArgumentNullException.ThrowIfNull(scene);
		CancelStroke();

		var world = scene.World;
		if (world.IsAlive(terrainEntity) == false || world.HasComponent<TerrainComponent>(terrainEntity) == false)
		{
			return false;
		}

		ref var terrain = ref world.GetComponent<TerrainComponent>(terrainEntity);
		var terrainAsset = terrain.TerrainAsset.Asset;
		var terrainAssetId = terrain.TerrainAsset.NodeId;
		if (terrainAsset is null ||
		    terrainAssetId == Guid.Empty ||
		    terrainAsset.TileCount == 0 ||
		    terrain.TryResolveTileLayout(out var layout) == false)
		{
			return false;
		}

		var paintsLayers = request.SurfaceTarget == TerrainAuthoringSurfaceTarget.LayerMaps;
		if (paintsLayers != (request.Operation == TerrainBrushOperation.PaintLayer))
		{
			return false;
		}

		request = NormalizeStrokeRequest(in terrain, request);
		terrain.AuthoringPreviewHeightmaps = null;
		_activeStroke = new StrokeState(scene, terrainEntity, request, terrainAsset, terrainAssetId, layout);

		return true;
	}

	private static TerrainBrushStrokeRequest NormalizeStrokeRequest(in TerrainComponent terrain, TerrainBrushStrokeRequest request)
	{
		if (request.Operation != TerrainBrushOperation.PaintLayer)
		{
			return request;
		}

		var layerCount = terrain.ResolveLayerSet().Asset?.ResolvedLayerCount ?? 4;
		var maxLayerIndex = Math.Clamp(layerCount, 0, TerrainLayerSet.MaxLayerCount);
		var layerIndex = Math.Clamp(request.Settings.LayerIndex, 0, maxLayerIndex);
		return request with
		{
			Settings = request.Settings with
			{
				LayerIndex = layerIndex
			}
		};
	}

	public void AppendStamp(Vector3 localPosition, float pressure, TerrainBrushModifierState modifiers)
	{
		var stroke = _activeStroke;
		if (stroke is null)
		{
			return;
		}

		var world = stroke.Scene.World;
		if (world.IsAlive(stroke.TerrainEntity) == false || world.HasComponent<TerrainComponent>(stroke.TerrainEntity) == false)
		{
			CancelStroke();
			return;
		}

		var radius = MathF.Max(stroke.Request.Settings.RadiusMeters, 0.1f);
		var strength = Math.Clamp(stroke.Request.Settings.Strength, 0.0f, 1.0f) * Math.Clamp(pressure <= 0.0f ? 1.0f : pressure, 0.0f, 1.0f);
		if (strength <= 0.0f)
		{
			return;
		}

		var position = new Vector2(localPosition.X, localPosition.Z);
		if (stroke.Request.Operation == TerrainBrushOperation.PaintLayer)
		{
			ApplyLayerStamp(stroke, position, radius, strength, modifiers);
			return;
		}

		var previewCount = stroke.Heights!.Previews.Count;
		if (ApplyHeightStamp(stroke, position, radius, strength, modifiers) == false)
		{
			return;
		}

		stroke.Heights.UploadChangedPreviews();
		if (stroke.Heights.Previews.Count != previewCount)
		{
			ref var terrain = ref world.GetComponent<TerrainComponent>(stroke.TerrainEntity);
			terrain.AuthoringPreviewHeightmaps = stroke.Heights.CreatePreviewTextureMap();
		}
	}

	public bool EndStroke()
	{
		var stroke = _activeStroke;
		if (stroke is null)
		{
			return false;
		}

		_activeStroke = null;
		var world = stroke.Scene.World;
		if (world.IsAlive(stroke.TerrainEntity) == false || world.HasComponent<TerrainComponent>(stroke.TerrainEntity) == false)
		{
			return false;
		}

		ref var terrain = ref world.GetComponent<TerrainComponent>(stroke.TerrainEntity);
		var before = new List<TerrainTileSnapshot>();
		var after = new List<TerrainTileSnapshot>();
		IEditorUndoRedoEntry? foliageEdit = null;
		if (stroke.Heights is { } heights)
		{
			var heightEdits = CommitHeights(stroke, heights, before, after);
			foliageEdit = _foliageAuthoringService?.FollowHeightmapEdit(stroke.Scene, stroke.TerrainEntity, heightEdits);
			terrain.AuthoringPreviewHeightmaps = null;
			TerrainColliderRefresh.MarkTerrainAssetChanged(world, stroke.TerrainAssetId);
		}
		else
		{
			CommitLayers(stroke, before, after);
		}

		if (after.Count == 0)
		{
			return true;
		}

		_terrainAssetPersistenceService.RecordPendingTerrainTileStates(after);
		_undoRedoService.BeginCapture("Terrain Stroke");
		IEditorUndoRedoEntry edit = new TerrainAssetEditUndoRedoEntry("Terrain Stroke", before, after);
		if (foliageEdit is not null)
		{
			edit = new CompositeUndoRedoEntry("Terrain Stroke", [edit, foliageEdit]);
		}

		_undoRedoService.CommitCapture(edit);
		_interactionState.MarkSceneDirty();

		return true;
	}

	public void CancelStroke()
	{
		var stroke = _activeStroke;
		if (stroke is null)
		{
			return;
		}

		_activeStroke = null;
		var world = stroke.Scene.World;
		if (world.IsAlive(stroke.TerrainEntity) && world.HasComponent<TerrainComponent>(stroke.TerrainEntity))
		{
			ref var terrain = ref world.GetComponent<TerrainComponent>(stroke.TerrainEntity);
			terrain.AuthoringPreviewHeightmaps = null;
		}

		foreach (var (_, layerBefore) in stroke.LayerBefore)
		{
			stroke.LayerTiles[layerBefore.Coordinate].ApplyMaps(
				layerBefore.Heightmap!,
				layerBefore.LayerIndexMap!,
				layerBefore.LayerWeightMap!,
				layerBefore.HoleMask);
		}
	}

	/// <summary>
	/// Writes the stroke's preview heights into the tiles it touched and records them for undo and ray tracing.
	/// </summary>
	/// <returns>Each changed tile's heights before and after, for the foliage standing on them.</returns>
	private static List<TerrainHeightmapTileEdit> CommitHeights(
		StrokeState stroke,
		TerrainStrokeHeightfield heights,
		List<TerrainTileSnapshot> before,
		List<TerrainTileSnapshot> after)
	{
		var heightEdits = new List<TerrainHeightmapTileEdit>();
		var world = stroke.Scene.World;
		for (var i = 0; i < heights.Previews.Count; i++)
		{
			var preview = heights.Previews[i];
			if (preview.DirtyRegion is not { } dirtyRegion)
			{
				continue;
			}

			var tile = preview.Tile;
			var width = tile.HeightmapWidth;
			var height = tile.HeightmapHeight;
			tile.Heightmap.ApplyTextureData(width, height, false, TextureFormat.R16Unorm, [new TextureMipData(width, height, preview.Samples.ToArray())]);
			TerrainRuntimeRegistry.MarkHeightmapEdited(world, stroke.TerrainEntity, tile.Coordinate, dirtyRegion);
			heightEdits.Add(new TerrainHeightmapTileEdit(tile.Coordinate, preview.Before.Heightmap!, tile.Heightmap, dirtyRegion));
			before.Add(preview.Before);
			after.Add(tile.CaptureSnapshot(stroke.TerrainAssetId));
		}

		return heightEdits;
	}

	/// <summary>Regenerates the lower layer mips of the tiles the stroke painted and records them for undo.</summary>
	private static void CommitLayers(StrokeState stroke, List<TerrainTileSnapshot> before, List<TerrainTileSnapshot> after)
	{
		foreach (var (coordinate, layerBefore) in stroke.LayerBefore)
		{
			var tile = stroke.LayerTiles[coordinate];
			var baseIndices = tile.LayerIndexMap.MipLevels[0];
			var baseWeights = tile.LayerWeightMap.MipLevels[0];
			var mips = TerrainLayerMapUtility.GenerateLayerMipChain(baseIndices, baseWeights);
			tile.LayerIndexMap.ApplyTextureData(baseIndices.Width, baseIndices.Height, false, TextureFormat.Rgba8Uint, mips.Indices);
			tile.LayerWeightMap.ApplyTextureData(baseWeights.Width, baseWeights.Height, false, TextureFormat.Rgba8Unorm, mips.Weights);
			before.Add(layerBefore);
			after.Add(tile.CaptureSnapshot(stroke.TerrainAssetId));
		}
	}

	/// <summary>
	/// Applies one raise, flatten or smooth stamp to the virtual heightfield. Returns whether any sample changed.
	/// </summary>
	private static bool ApplyHeightStamp(
		StrokeState stroke,
		Vector2 localPosition,
		float radiusMeters,
		float strength,
		TerrainBrushModifierState modifiers)
	{
		var heights = stroke.Heights!;
		var layout = heights.Layout;
		var spacing = layout.SampleSpacing;
		var center = layout.GetTileSamplePosition(TerrainTileCoordinate.Origin, localPosition);
		var radius = new Vector2(
			MathF.Max(radiusMeters / spacing.X, 0.001f),
			MathF.Max(radiusMeters / spacing.Y, 0.001f));
		var minX = (int)MathF.Floor(center.X - radius.X);
		var minY = (int)MathF.Floor(center.Y - radius.Y);
		var maxX = (int)MathF.Ceiling(center.X + radius.X);
		var maxY = (int)MathF.Ceiling(center.Y + radius.Y);
		if (stroke.TerrainAsset.TryGetTileBounds(out var minTile, out var maxTile) == false)
		{
			return false;
		}

		// A brush can be far larger than the terrain, so only the part over the tile grid is buffered.
		var (gridMinX, gridMinY) = layout.GetGlobalSample(minTile, 0, 0);
		var (gridMaxX, gridMaxY) = layout.GetGlobalSample(maxTile, layout.HeightmapWidth - 1, layout.HeightmapHeight - 1);
		minX = Math.Max(minX, gridMinX);
		minY = Math.Max(minY, gridMinY);
		maxX = Math.Min(maxX, gridMaxX);
		maxY = Math.Min(maxY, gridMaxY);
		if (minX > maxX || minY > maxY)
		{
			return false;
		}

		var width = maxX - minX + 1;
		var height = maxY - minY + 1;
		var operation = stroke.Request.Operation;
		if (operation == TerrainBrushOperation.Flatten &&
		    stroke.FlattenHeightNormalized.HasValue == false)
		{
			Span<int> centerSample = stackalloc int[1];
			heights.Read((int)MathF.Round(center.X), (int)MathF.Round(center.Y), 1, 1, centerSample);
			if (centerSample[0] == TerrainStrokeHeightfield.Missing)
			{
				return false;
			}

			stroke.FlattenHeightNormalized = centerSample[0] / 65535.0f;
		}

		// One sample of margin on every side, for the smoothing average.
		var inputWidth = width + 2;
		var inputHeight = height + 2;
		var input = new int[inputWidth * inputHeight];
		heights.Read(minX - 1, minY - 1, inputWidth, inputHeight, input);
		var output = new int[width * height];
		var settings = stroke.Request.Settings;
		var invertSign = modifiers.Invert ? -1.0f : 1.0f;
		var flattenHeight = Math.Clamp(stroke.FlattenHeightNormalized ?? 0.0f, 0.0f, 1.0f);

		void ComputeRow(int row)
		{
			for (var column = 0; column < width; column++)
			{
				var inputIndex = ((row + 1) * inputWidth) + column + 1;
				var current = input[inputIndex];
				var weight = ComputeBrushWeight(new Vector2(minX + column, minY + row), center, radius, settings.Falloff);
				if (current == TerrainStrokeHeightfield.Missing ||
				    weight <= 0.0f)
				{
					output[row * width + column] = -1;
					continue;
				}

				var normalized = current / 65535.0f;
				normalized = operation switch
				{
					TerrainBrushOperation.RaiseLower => normalized + strength * weight * invertSign * RaiseLowerStampHeight,
					TerrainBrushOperation.Flatten => float.Lerp(normalized, flattenHeight, strength * weight),
					_ => float.Lerp(normalized, AverageNeighbourhood(input, inputWidth, inputIndex), strength * weight)
				};
				output[row * width + column] = (int)MathF.Round(Math.Clamp(normalized, 0.0f, 1.0f) * 65535.0f);
			}
		}

		if (width * height >= ParallelSampleThreshold)
		{
			Parallel.For(0, height, ComputeRow);
		}
		else
		{
			for (var row = 0; row < height; row++)
			{
				ComputeRow(row);
			}
		}

		return heights.Write(minX, minY, width, height, output);
	}

	/// <summary>The mean of a sample and its eight neighbours that some tile stores, from 0 to 1.</summary>
	private static float AverageNeighbourhood(int[] input, int inputWidth, int centerIndex)
	{
		var total = 0.0f;
		var count = 0;
		for (var y = -1; y <= 1; y++)
		{
			for (var x = -1; x <= 1; x++)
			{
				var value = input[centerIndex + (y * inputWidth) + x];
				if (value == TerrainStrokeHeightfield.Missing)
				{
					continue;
				}

				total += value;
				count++;
			}
		}

		return count == 0
			? input[centerIndex] / 65535.0f
			: total / count / 65535.0f;
	}

	/// <summary>
	/// Paints one stamp into the virtual layer map (see <see cref="TerrainTileLayout"/>): each texel the brush reaches is
	/// painted in the one tile that stores it. Lower mips are regenerated when the stroke ends.
	/// </summary>
	private static void ApplyLayerStamp(
		StrokeState stroke,
		Vector2 localPosition,
		float radiusMeters,
		float strength,
		TerrainBrushModifierState modifiers)
	{
		var layout = stroke.Layout;
		var texelSize = new Vector2(
			layout.TileSizeMeters.X / layout.LayerMapWidth,
			layout.TileSizeMeters.Y / layout.LayerMapHeight);
		var origin = layout.GetTileMinCorner(TerrainTileCoordinate.Origin);

		// Texel centres sit at whole numbers in this space.
		var center = ((localPosition - origin) / texelSize) - new Vector2(0.5f, 0.5f);
		var radius = new Vector2(
			MathF.Max(radiusMeters / texelSize.X, 0.001f),
			MathF.Max(radiusMeters / texelSize.Y, 0.001f));
		var minX = (int)MathF.Floor(center.X - radius.X);
		var minY = (int)MathF.Floor(center.Y - radius.Y);
		var maxX = (int)MathF.Ceiling(center.X + radius.X);
		var maxY = (int)MathF.Ceiling(center.Y + radius.Y);
		var targetLayer = (byte)Math.Clamp(stroke.Request.Settings.LayerIndex, 0, 255);
		var falloff = stroke.Request.Settings.Falloff;
		var minTileX = TerrainStrokeHeightfield.FloorDivide(minX, layout.LayerMapWidth);
		var minTileY = TerrainStrokeHeightfield.FloorDivide(minY, layout.LayerMapHeight);
		var maxTileX = TerrainStrokeHeightfield.FloorDivide(maxX, layout.LayerMapWidth);
		var maxTileY = TerrainStrokeHeightfield.FloorDivide(maxY, layout.LayerMapHeight);
		for (var tileY = minTileY; tileY <= maxTileY; tileY++)
		{
			for (var tileX = minTileX; tileX <= maxTileX; tileX++)
			{
				var coordinate = new TerrainTileCoordinate(tileX, tileY);
				if (stroke.TerrainAsset.TryGetTile(coordinate, out var tile) == false)
				{
					continue;
				}

				var tileMinX = tileX * layout.LayerMapWidth;
				var tileMinY = tileY * layout.LayerMapHeight;
				var firstX = Math.Max(minX, tileMinX);
				var firstY = Math.Max(minY, tileMinY);
				var lastX = Math.Min(maxX, tileMinX + layout.LayerMapWidth - 1);
				var lastY = Math.Min(maxY, tileMinY + layout.LayerMapHeight - 1);

				// The weight only falls with distance, so if the tile's nearest texel is unchanged, all of them are.
				var nearest = new Vector2(
					Math.Clamp((int)MathF.Round(center.X), firstX, lastX),
					Math.Clamp((int)MathF.Round(center.Y), firstY, lastY));
				if (ComputeLayerDelta(nearest) == 0)
				{
					continue;
				}

				stroke.CaptureLayerBefore(tile);
				var indexMap = tile.LayerIndexMap;
				var weightMap = tile.LayerWeightMap;
				var indices = indexMap.MipLevels[0].Data;
				var weights = weightMap.MipLevels[0].Data;

				void PaintRow(int y)
				{
					for (var x = firstX; x <= lastX; x++)
					{
						var delta = ComputeLayerDelta(new Vector2(x, y));
						if (delta == 0)
						{
							continue;
						}

						var pixelIndex = ((y - tileMinY) * layout.LayerMapWidth) + (x - tileMinX);
						ApplyLayerDelta(indices, weights, pixelIndex, targetLayer, delta);
					}
				}

				if ((lastX - firstX + 1) * (lastY - firstY + 1) >= ParallelSampleThreshold)
				{
					Parallel.For(firstY, lastY + 1, PaintRow);
				}
				else
				{
					for (var y = firstY; y <= lastY; y++)
					{
						PaintRow(y);
					}
				}

				indexMap.ApplyTextureData(indexMap.Width, indexMap.Height, indexMap.IsSrgb, indexMap.Format, indexMap.MipLevels);
				weightMap.ApplyTextureData(weightMap.Width, weightMap.Height, weightMap.IsSrgb, weightMap.Format, weightMap.MipLevels);
			}
		}

		int ComputeLayerDelta(Vector2 texel)
		{
			var brushWeight = ComputeBrushWeight(texel, center, radius, falloff);

			return (int)MathF.Round(strength * brushWeight * 255.0f) * (modifiers.Invert ? -1 : 1);
		}
	}

	/// <summary>The brush's weight at a point, both in the same sample or texel space: 1 at the centre, 0 at the radius.</summary>
	private static float ComputeBrushWeight(Vector2 point, Vector2 center, Vector2 radius, float falloff)
	{
		var normalizedOffset = (point - center) / radius;
		var distance = normalizedOffset.Length();
		if (distance >= 1.0f)
		{
			return 0.0f;
		}

		return MathF.Pow(1.0f - distance, MathF.Max(falloff, 0.1f));
	}

	internal static void ApplyLayerDelta(byte[] indices, byte[] weights, int pixelIndex, byte targetLayer, int delta)
	{
		var offset = pixelIndex * 4;
		var slot = -1;
		var lowestSlot = 0;
		for (var i = 0; i < 4; i++)
		{
			if (indices[offset + i] == targetLayer)
			{
				if (slot < 0)
				{
					slot = i;
				}
				else
				{
					weights[offset + i] = 0;
				}
			}

			if (weights[offset + i] < weights[offset + lowestSlot])
			{
				lowestSlot = i;
			}
		}

		if (slot < 0)
		{
			if (delta <= 0)
			{
				return;
			}

			slot = lowestSlot;
			indices[offset + slot] = targetLayer;
			weights[offset + slot] = 0;
		}

		var targetWeight = Math.Clamp(weights[offset + slot] + delta, 0, 255);
		ApplyTargetLayerWeight(indices, weights, pixelIndex, slot, targetLayer, targetWeight);
	}

	private static void ApplyTargetLayerWeight(byte[] indices, byte[] weights, int pixelIndex, int targetSlot, byte targetLayer, int targetWeight)
	{
		var offset = pixelIndex * 4;
		indices[offset + targetSlot] = targetLayer;
		weights[offset + targetSlot] = (byte)targetWeight;

		var remaining = 255 - targetWeight;
		if (remaining <= 0)
		{
			for (var i = 0; i < 4; i++)
			{
				if (i != targetSlot)
				{
					weights[offset + i] = 0;
				}
			}

			return;
		}

		var otherWeightSum = 0;
		for (var i = 0; i < 4; i++)
		{
			if (i != targetSlot)
			{
				otherWeightSum += weights[offset + i];
			}
		}

		if (otherWeightSum <= 0)
		{
			var fallbackSlot = targetSlot == 0 ? 1 : 0;
			indices[offset + fallbackSlot] = 0;
			weights[offset + fallbackSlot] = (byte)remaining;
			for (var i = 0; i < 4; i++)
			{
				if (i != targetSlot && i != fallbackSlot)
				{
					weights[offset + i] = 0;
				}
			}

			return;
		}

		var distributed = 0;
		var lastWeightedSlot = -1;
		for (var i = 0; i < 4; i++)
		{
			if (i == targetSlot)
			{
				continue;
			}

			if (weights[offset + i] > 0)
			{
				lastWeightedSlot = i;
			}
		}

		for (var i = 0; i < 4; i++)
		{
			if (i == targetSlot)
			{
				continue;
			}

			var value = weights[offset + i] <= 0
				? 0
				: i == lastWeightedSlot
					? remaining - distributed
					: Math.Clamp((int)MathF.Round(weights[offset + i] / (float)otherWeightSum * remaining), 0, remaining - distributed);
			weights[offset + i] = (byte)value;
			distributed += value;
		}

		TerrainLayerMapUtility.NormalizePixel(indices, weights, pixelIndex);
	}

	private sealed class StrokeState
	{
		public StrokeState(
			EditorScene scene,
			Entity terrainEntity,
			TerrainBrushStrokeRequest request,
			TerrainAsset terrainAsset,
			Guid terrainAssetId,
			TerrainTileLayout layout)
		{
			Scene = scene;
			TerrainEntity = terrainEntity;
			Request = request;
			TerrainAsset = terrainAsset;
			TerrainAssetId = terrainAssetId;
			Layout = layout;
			FlattenHeightNormalized = request.Settings.FlattenHeightNormalized;
			Heights = request.SurfaceTarget == TerrainAuthoringSurfaceTarget.Heightmap
				? new TerrainStrokeHeightfield(terrainAsset, terrainAssetId, layout)
				: null;
		}

		public EditorScene Scene { get; }
		public Entity TerrainEntity { get; }
		public TerrainBrushStrokeRequest Request { get; }
		public TerrainAsset TerrainAsset { get; }
		public Guid TerrainAssetId { get; }
		public TerrainTileLayout Layout { get; }
		public float? FlattenHeightNormalized { get; set; }

		/// <summary>The heights a sculpt stroke edits; null for a layer stroke.</summary>
		public TerrainStrokeHeightfield? Heights { get; }

		/// <summary>The tiles a layer stroke has painted, as they were before it, in the order it first painted them.</summary>
		public List<KeyValuePair<TerrainTileCoordinate, TerrainTileSnapshot>> LayerBefore { get; } = new();

		public Dictionary<TerrainTileCoordinate, TerrainTile> LayerTiles { get; } = new();

		public void CaptureLayerBefore(TerrainTile tile)
		{
			if (LayerTiles.ContainsKey(tile.Coordinate))
			{
				return;
			}

			LayerTiles.Add(tile.Coordinate, tile);
			LayerBefore.Add(new KeyValuePair<TerrainTileCoordinate, TerrainTileSnapshot>(tile.Coordinate, tile.CaptureSnapshot(TerrainAssetId)));
		}
	}
}
