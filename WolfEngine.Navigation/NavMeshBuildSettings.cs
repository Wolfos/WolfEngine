using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

/// <summary>
/// How a navmesh is baked: the voxel size, the agent it is built for, the tiling, and which scene geometry counts. Held by
/// <see cref="NavMeshSurface"/> and stored in the baked <see cref="NavMeshData"/>.
/// </summary>
public struct NavMeshBuildSettings
{
	/// <summary>The largest tile side, in cells, the tile cache can store with its border.</summary>
	public const int MaximumTileSizeCells = 240;

	/// <summary>The horizontal size of a voxel in metres. Smaller is more precise and slower to bake and load.</summary>
	[Unit("m")]
	public float CellSize;

	/// <summary>The vertical size of a voxel in metres.</summary>
	[Unit("m")]
	public float CellHeight;

	/// <summary>The radius of the agent the navmesh is built for. Walkable areas keep this far from walls.</summary>
	[Unit("m")]
	public float AgentRadius;

	/// <summary>The height of the agent the navmesh is built for. Lower overhangs are not walkable.</summary>
	[Unit("m")]
	public float AgentHeight;

	/// <summary>The tallest ledge, in metres, the agent steps up or down.</summary>
	[Unit("m")]
	public float AgentMaxClimb;

	/// <summary>The steepest walkable slope, in degrees from horizontal.</summary>
	[Unit("°")]
	public float AgentMaxSlope;

	/// <summary>The side of a navmesh tile in cells. A tile is the unit that is baked, loaded and rebuilt around obstacles.</summary>
	public int TileSizeCells;

	/// <summary>Walkable islands smaller than this, in square metres, are dropped.</summary>
	[Unit("m²")]
	public float MinRegionArea;

	/// <summary>Regions smaller than this, in square metres, are merged into a neighbour when they can be.</summary>
	[Unit("m²")]
	public float MergeRegionArea;

	/// <summary>The longest polygon edge along a wall, in metres.</summary>
	[Unit("m")]
	public float EdgeMaxLength;

	/// <summary>How far, in cells, a simplified wall may stray from the voxel outline.</summary>
	[Unit("cells")]
	public float EdgeMaxError;

	/// <summary>The collision layers whose colliders are baked, as a mask of <c>1 &lt;&lt; layer</c>.</summary>
	public uint CollisionLayers;

	/// <summary>Whether terrain heightfields are baked.</summary>
	public bool IncludeTerrain;

	/// <summary>Whether placed foliage with collision is baked as obstacles.</summary>
	public bool IncludeFoliage;

	/// <summary>Whether only the box from <see cref="BoundsMin"/> to <see cref="BoundsMax"/> is baked, instead of all geometry.</summary>
	public bool UseBounds;

	/// <summary>The world-space minimum corner of the baked box, when <see cref="UseBounds"/> is set.</summary>
	[Unit("m")]
	public Vector3 BoundsMin;

	/// <summary>The world-space maximum corner of the baked box, when <see cref="UseBounds"/> is set.</summary>
	[Unit("m")]
	public Vector3 BoundsMax;

	public static NavMeshBuildSettings CreateDefault()
	{
		return new NavMeshBuildSettings
		{
			CellSize = 0.3f,
			CellHeight = 0.2f,
			AgentRadius = 0.5f,
			AgentHeight = 2.0f,
			AgentMaxClimb = 0.4f,
			AgentMaxSlope = 45.0f,
			TileSizeCells = 64,
			MinRegionArea = 2.0f,
			MergeRegionArea = 20.0f,
			EdgeMaxLength = 12.0f,
			EdgeMaxError = 1.3f,
			CollisionLayers = uint.MaxValue,
			IncludeTerrain = true,
			IncludeFoliage = true,
			UseBounds = false,
			BoundsMin = new Vector3(-50.0f),
			BoundsMax = new Vector3(50.0f)
		};
	}

	/// <summary>The settings with every value clamped to what the builder accepts.</summary>
	internal readonly NavMeshBuildSettings Sanitized()
	{
		var defaults = CreateDefault();
		var settings = this;
		settings.CellSize = Positive(CellSize, defaults.CellSize, 0.01f);
		settings.CellHeight = Positive(CellHeight, defaults.CellHeight, 0.01f);
		settings.AgentRadius = Positive(AgentRadius, defaults.AgentRadius, 0.0f);
		settings.AgentHeight = Positive(AgentHeight, defaults.AgentHeight, settings.CellHeight);
		settings.AgentMaxClimb = Positive(AgentMaxClimb, defaults.AgentMaxClimb, 0.0f);
		settings.AgentMaxSlope = Math.Clamp(float.IsFinite(AgentMaxSlope) ? AgentMaxSlope : defaults.AgentMaxSlope, 0.0f, 89.0f);
		settings.MinRegionArea = Positive(MinRegionArea, defaults.MinRegionArea, 0.0f);
		settings.MergeRegionArea = Positive(MergeRegionArea, defaults.MergeRegionArea, 0.0f);
		settings.EdgeMaxLength = Positive(EdgeMaxLength, defaults.EdgeMaxLength, 0.0f);
		settings.EdgeMaxError = Positive(EdgeMaxError, defaults.EdgeMaxError, 0.1f);

		var maximumTileSize = MaximumTileSizeCells - BorderCells(settings) * 2;
		settings.TileSizeCells = Math.Clamp(TileSizeCells <= 0 ? defaults.TileSizeCells : TileSizeCells, 8, Math.Max(8, maximumTileSize));

		return settings;
	}

	/// <summary>The cells built around each tile so neighbouring tiles join up.</summary>
	internal static int BorderCells(in NavMeshBuildSettings settings)
	{
		return 3 + (int)MathF.Ceiling(settings.AgentRadius / settings.CellSize);
	}

	private static float Positive(float value, float fallback, float minimum)
	{
		if (float.IsFinite(value) == false || value <= 0.0f)
		{
			return MathF.Max(fallback, minimum);
		}

		return MathF.Max(value, minimum);
	}
}
