using System.Numerics;
using System.Text.Json.Serialization;

namespace WolfEngine;

/// <summary>
/// A scene's manifest as the editor saves it in a <c>.scene.json</c> file: the cells that make up the scene.
/// It is small and read once per scene load, so it ships as JSON.
/// </summary>
internal sealed class SceneManifestDocument
{
	public const int CurrentVersion = 1;

	public int Version { get; set; } = CurrentVersion;
	public Guid GlobalCellId { get; set; }
	public List<SceneSpatialCellDocument> SpatialCells { get; set; } = [];

	/// <summary>
	/// The side of the square grid the spatial cells lie on, in metres, or 0 when the scene declares none. Cell (X, Y)
	/// holds the content placed over world X from X × size to (X + 1) × size and world Z from Y × size to (Y + 1) × size,
	/// so a cell streamer can tell from its coordinates where a cell is without loading it. See
	/// <see cref="GetSpatialCellBounds"/>.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public float SpatialCellSizeMeters { get; set; }

	/// <summary>The radius a scene gets when streaming is first turned on for it.</summary>
	public const int DefaultCellStreamingRadius = 2;

	/// <summary>
	/// Whether the game loads the spatial cells around the player only, rather than all of them with the scene. Needs
	/// <see cref="CellStreamingRadius"/> and <see cref="SpatialCellSizeMeters"/>. See docs/cell-streaming.md.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public bool StreamCells { get; set; }

	/// <summary>Whether cells stream: <see cref="StreamCells"/> is on and the settings it needs are there.</summary>
	[JsonIgnore]
	public bool CanStreamCells => StreamsCells(StreamCells, CellStreamingRadius, SpatialCellSizeMeters);

	/// <summary>See <see cref="CanStreamCells"/>.</summary>
	public static bool StreamsCells(bool streamCells, int radius, float cellSizeMeters)
	{
		return streamCells && radius > 0 && cellSizeMeters > 0.0f;
	}

	/// <summary>
	/// How many cells load in each direction around the cell a streaming source is in: 2 keeps a 5 × 5 block loaded.
	/// Used while <see cref="StreamCells"/> is on.
	/// </summary>
	[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
	public int CellStreamingRadius { get; set; }

	/// <summary>
	/// The world XZ rectangle spatial cell (<paramref name="x"/>, <paramref name="y"/>) covers on a grid of
	/// <paramref name="cellSizeMeters"/>: the minimum and maximum world X and Z. See <see cref="SpatialCellSizeMeters"/>.
	/// </summary>
	public static (Vector2 Min, Vector2 Max) GetSpatialCellBounds(int x, int y, float cellSizeMeters)
	{
		var min = new Vector2(x * cellSizeMeters, y * cellSizeMeters);

		return (min, min + new Vector2(cellSizeMeters, cellSizeMeters));
	}

	/// <summary>
	/// The scene's <see cref="ECS.SceneEntityTarget"/> entities. The build fills this in when it cooks the manifest;
	/// authored manifests leave it empty. See <see cref="AssetPipeline.SceneEntityTargetTable"/>.
	/// </summary>
	public List<SceneEntityTargetDocument> Targets { get; set; } = [];
}

internal sealed class SceneSpatialCellDocument
{
	public int X { get; set; }
	public int Y { get; set; }
	public Guid CellId { get; set; }
}

/// <summary>One row of a scene's cooked target table.</summary>
internal sealed class SceneEntityTargetDocument
{
	public Guid EntityId { get; set; }
	public Guid CellId { get; set; }
	public string Name { get; set; } = string.Empty;
	public Vector3 Position { get; set; }
	public Quaternion Rotation { get; set; } = Quaternion.Identity;
}

/// <summary>
/// A scene cell as the editor saves it in a <c>.cell.json</c> file. The build cooks it to the binary format
/// <see cref="AssetPipeline.CookedSceneCell"/> reads.
/// </summary>
internal sealed class SceneCellDocument
{
	public const int CurrentVersion = 1;

	public int Version { get; set; } = CurrentVersion;
	public List<EntityDocument> Entities { get; set; } = [];
}
