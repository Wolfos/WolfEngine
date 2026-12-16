using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Physics;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.UI;

/// <summary>
/// The terrain tool's tile mode: draws the terrain's tile grid over the scene, with the empty squares next to existing
/// tiles, and adds the square under the pointer on click or removes the tile under it on Shift-click.
/// </summary>
internal sealed class TerrainTileToolController
{
	/// <summary>Line segments drawn along each tile edge, so the grid follows the ground.</summary>
	private const int SegmentsPerEdge = 32;

	/// <summary>How far above the ground the grid is drawn, so it is not hidden by the surface it follows.</summary>
	private const float GridLiftMeters = 0.25f;

	private static readonly ColorRGBA TileColor = new(0.95f, 0.95f, 0.95f, 0.75f);
	private static readonly ColorRGBA EmptySquareColor = new(0.35f, 0.85f, 0.45f, 0.45f);
	private static readonly ColorRGBA AddColor = new(0.35f, 1.0f, 0.45f, 1.0f);
	private static readonly ColorRGBA RemoveColor = new(1.0f, 0.3f, 0.25f, 1.0f);
	private static readonly ColorRGBA HoverColor = new(1.0f, 0.85f, 0.25f, 1.0f);

	private readonly TerrainTileAuthoringService _tileAuthoringService;
	private readonly IGizmoLineRenderer _lineRenderer;
	private readonly RigidbodySystem _rigidbodySystem;

	public TerrainTileToolController(
		TerrainTileAuthoringService tileAuthoringService,
		IGizmoLineRenderer lineRenderer,
		RigidbodySystem rigidbodySystem)
	{
		_tileAuthoringService = tileAuthoringService ?? throw new ArgumentNullException(nameof(tileAuthoringService));
		_lineRenderer = lineRenderer ?? throw new ArgumentNullException(nameof(lineRenderer));
		_rigidbodySystem = rigidbodySystem ?? throw new ArgumentNullException(nameof(rigidbodySystem));
	}

	/// <summary>The square under the pointer in the last frame, or null.</summary>
	public TerrainTileCoordinate? HoveredTile { get; private set; }

	/// <summary>Whether <see cref="HoveredTile"/> holds a tile.</summary>
	public bool HoveredTileExists { get; private set; }

	/// <summary>Why the last click did nothing, for the tool's settings panel; null after a click that worked.</summary>
	public string? Message { get; private set; }

	/// <summary>Draws the grid and, given a pointer ray, picks and edits the square under it.</summary>
	internal void DrawAndHandle(
		EditorScene scene,
		Entity terrainEntity,
		Ray? pointerRay,
		float maxDistance,
		bool clicked,
		bool removeModifier)
	{
		HoveredTile = null;
		HoveredTileExists = false;
		var world = scene.World;
		ref var terrain = ref world.GetComponent<TerrainComponent>(terrainEntity);
		if (terrain.TerrainAsset.Asset is not { } terrainAsset ||
		    terrain.TryResolveTileLayout(out var layout) == false)
		{
			return;
		}

		var localToWorld = world.GetComponent<WorldTransform>(terrainEntity).LocalToWorld;
		if (pointerRay is { } ray &&
		    TryPickSquare(world, terrainEntity, localToWorld, layout, ray, maxDistance, out var hovered))
		{
			HoveredTile = hovered;
			HoveredTileExists = terrainAsset.ContainsTile(hovered);
		}

		DrawGrid(terrainAsset, layout, terrain.GetResolvedHeightScale(), localToWorld, removeModifier);
		if (clicked == false ||
		    HoveredTile is not { } target)
		{
			return;
		}

		var status = HoveredTileExists
			? removeModifier
				? _tileAuthoringService.RemoveTile(scene, terrainEntity, target)
				: TerrainTileEditStatus.TileExists
			: removeModifier
				? TerrainTileEditStatus.TileMissing
				: _tileAuthoringService.AddTile(scene, terrainEntity, target);
		Message = status switch
		{
			TerrainTileEditStatus.Done => null,
			TerrainTileEditStatus.TileExists => $"Tile {target} exists. Shift-click it to remove it.",
			TerrainTileEditStatus.TileMissing => $"There is no tile at {target} to remove.",
			TerrainTileEditStatus.LastTile => "A terrain keeps at least one tile.",
			_ => "The selected entity has no terrain asset."
		};
	}

	/// <summary>
	/// The square under a ray: where it hits this terrain, or else where it crosses the terrain entity's ground plane.
	/// </summary>
	private bool TryPickSquare(
		World world,
		Entity terrainEntity,
		Matrix4x4 localToWorld,
		TerrainTileLayout layout,
		Ray ray,
		float maxDistance,
		out TerrainTileCoordinate square)
	{
		square = default;
		if (Matrix4x4.Invert(localToWorld, out var worldToLocal) == false)
		{
			return false;
		}

		Vector3 localPoint;
		if (_rigidbodySystem.TryRaycast(world, ray.Origin, ray.Direction * maxDistance, out var hit) &&
		    hit.Entity == terrainEntity)
		{
			localPoint = Vector3.Transform(hit.Point, worldToLocal);
		}
		else
		{
			var localOrigin = Vector3.Transform(ray.Origin, worldToLocal);
			var localDirection = Vector3.TransformNormal(ray.Direction, worldToLocal);
			if (MathF.Abs(localDirection.Y) <= 1e-6f)
			{
				return false;
			}

			var distance = -localOrigin.Y / localDirection.Y;
			if (distance <= 0.0f)
			{
				return false;
			}

			localPoint = localOrigin + (localDirection * distance);
		}

		square = layout.GetTileAt(new Vector2(localPoint.X, localPoint.Z));

		return true;
	}

	private void DrawGrid(
		TerrainAsset terrainAsset,
		TerrainTileLayout layout,
		float heightScale,
		Matrix4x4 localToWorld,
		bool removeModifier)
	{
		var emptySquares = new HashSet<TerrainTileCoordinate>();
		for (var i = 0; i < terrainAsset.Tiles.Count; i++)
		{
			var tile = terrainAsset.Tiles[i];
			var hovered = HoveredTile == tile.Coordinate;
			var color = hovered
				? removeModifier ? RemoveColor : HoverColor
				: TileColor;
			DrawTileOutline(tile, layout, heightScale, localToWorld, color, hovered ? 3.0f : 1.5f);
			AddIfEmpty(terrainAsset, tile.Coordinate.Offset(-1, 0), emptySquares);
			AddIfEmpty(terrainAsset, tile.Coordinate.Offset(1, 0), emptySquares);
			AddIfEmpty(terrainAsset, tile.Coordinate.Offset(0, -1), emptySquares);
			AddIfEmpty(terrainAsset, tile.Coordinate.Offset(0, 1), emptySquares);
		}

		if (HoveredTile is { } hoveredSquare &&
		    HoveredTileExists == false)
		{
			emptySquares.Add(hoveredSquare);
		}

		foreach (var square in emptySquares)
		{
			var hovered = HoveredTile == square;
			var color = hovered
				? removeModifier ? RemoveColor : AddColor
				: EmptySquareColor;
			DrawEmptySquareOutline(terrainAsset, layout, heightScale, localToWorld, square, color, hovered ? 3.0f : 1.0f);
		}
	}

	private static void AddIfEmpty(TerrainAsset terrainAsset, TerrainTileCoordinate square, HashSet<TerrainTileCoordinate> emptySquares)
	{
		if (terrainAsset.ContainsTile(square) == false)
		{
			emptySquares.Add(square);
		}
	}

	/// <summary>A tile's four edges, following its heights.</summary>
	private void DrawTileOutline(
		TerrainTile tile,
		TerrainTileLayout layout,
		float heightScale,
		Matrix4x4 localToWorld,
		ColorRGBA color,
		float thickness)
	{
		var lastX = tile.HeightmapWidth - 1;
		var lastY = tile.HeightmapHeight - 1;
		DrawTileEdge(tile, layout, heightScale, localToWorld, (0, 0), (lastX, 0), color, thickness);
		DrawTileEdge(tile, layout, heightScale, localToWorld, (lastX, 0), (lastX, lastY), color, thickness);
		DrawTileEdge(tile, layout, heightScale, localToWorld, (lastX, lastY), (0, lastY), color, thickness);
		DrawTileEdge(tile, layout, heightScale, localToWorld, (0, lastY), (0, 0), color, thickness);
	}

	private void DrawTileEdge(
		TerrainTile tile,
		TerrainTileLayout layout,
		float heightScale,
		Matrix4x4 localToWorld,
		(int X, int Y) start,
		(int X, int Y) end,
		ColorRGBA color,
		float thickness)
	{
		var sampleCount = Math.Max(Math.Abs(end.X - start.X), Math.Abs(end.Y - start.Y));
		var segments = Math.Clamp(sampleCount, 1, SegmentsPerEdge);
		var previous = GetSampleWorldPosition(tile, layout, heightScale, localToWorld, start.X, start.Y);
		for (var i = 1; i <= segments; i++)
		{
			var x = start.X + (int)MathF.Round((end.X - start.X) * i / (float)segments);
			var y = start.Y + (int)MathF.Round((end.Y - start.Y) * i / (float)segments);
			var next = GetSampleWorldPosition(tile, layout, heightScale, localToWorld, x, y);
			_lineRenderer.DrawLine(previous, next, color, thickness);
			previous = next;
		}
	}

	private static Vector3 GetSampleWorldPosition(
		TerrainTile tile,
		TerrainTileLayout layout,
		float heightScale,
		Matrix4x4 localToWorld,
		int sampleX,
		int sampleY)
	{
		var position = layout.GetSampleLocalPosition(tile.Coordinate, sampleX, sampleY);
		var height = (tile.ReadHeight(sampleX, sampleY) / 65535.0f * heightScale) + GridLiftMeters;

		return Vector3.Transform(new Vector3(position.X, height, position.Y), localToWorld);
	}

	/// <summary>
	/// An empty square's outline, straight between its corners. A corner an existing tile stores sits at that tile's
	/// height; the others at the mean of the known corners, or the ground plane.
	/// </summary>
	private void DrawEmptySquareOutline(
		TerrainAsset terrainAsset,
		TerrainTileLayout layout,
		float heightScale,
		Matrix4x4 localToWorld,
		TerrainTileCoordinate square,
		ColorRGBA color,
		float thickness)
	{
		var lastX = layout.HeightmapWidth - 1;
		var lastY = layout.HeightmapHeight - 1;
		Span<(int X, int Y)> corners = [(0, 0), (lastX, 0), (lastX, lastY), (0, lastY)];
		Span<float> heights = stackalloc float[4];
		Span<bool> known = stackalloc bool[4];
		var knownSum = 0.0f;
		var knownCount = 0;
		for (var i = 0; i < corners.Length; i++)
		{
			known[i] = TryReadStoredHeight(terrainAsset, layout, square, corners[i].X, corners[i].Y, out heights[i]);
			if (known[i])
			{
				knownSum += heights[i];
				knownCount++;
			}
		}

		var fallbackHeight = knownCount > 0 ? knownSum / knownCount : 0.0f;
		Span<Vector3> points = stackalloc Vector3[4];
		for (var i = 0; i < corners.Length; i++)
		{
			var position = layout.GetSampleLocalPosition(square, corners[i].X, corners[i].Y);
			var height = ((known[i] ? heights[i] : fallbackHeight) * heightScale) + GridLiftMeters;
			points[i] = Vector3.Transform(new Vector3(position.X, height, position.Y), localToWorld);
		}

		for (var i = 0; i < points.Length; i++)
		{
			_lineRenderer.DrawLine(points[i], points[(i + 1) % points.Length], color, thickness);
		}
	}

	/// <summary>A sample of a square, from 0 to 1, read from whichever existing tile also stores it.</summary>
	private static bool TryReadStoredHeight(
		TerrainAsset terrainAsset,
		TerrainTileLayout layout,
		TerrainTileCoordinate square,
		int sampleX,
		int sampleY,
		out float height)
	{
		var (globalX, globalY) = layout.GetGlobalSample(square, sampleX, sampleY);
		Span<(TerrainTileCoordinate Tile, int SampleX, int SampleY)> owners = stackalloc (TerrainTileCoordinate, int, int)[4];
		var count = layout.GetTilesStoringGlobalSample(globalX, globalY, owners);
		for (var i = 0; i < count; i++)
		{
			if (terrainAsset.TryGetTile(owners[i].Tile, out var tile))
			{
				height = tile.ReadHeight(owners[i].SampleX, owners[i].SampleY) / 65535.0f;
				return true;
			}
		}

		height = 0.0f;
		return false;
	}
}
