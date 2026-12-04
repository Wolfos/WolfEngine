using System.Numerics;

namespace WolfEngine;

/// <summary>
/// A scene's manifest as the editor saves it in a <c>.scene.json</c> file: the cells that make up the scene.
/// It is small and read once per scene load, so it ships as JSON.
/// </summary>
public sealed class SceneManifestDocument
{
	public const int CurrentVersion = 1;

	public int Version { get; set; } = CurrentVersion;
	public Guid GlobalCellId { get; set; }
	public List<SceneSpatialCellDocument> SpatialCells { get; set; } = [];

	/// <summary>
	/// The scene's <see cref="ECS.SceneEntityTarget"/> entities. The build fills this in when it cooks the manifest;
	/// authored manifests leave it empty. See <see cref="AssetPipeline.SceneEntityTargetTable"/>.
	/// </summary>
	public List<SceneEntityTargetDocument> Targets { get; set; } = [];
}

public sealed class SceneSpatialCellDocument
{
	public int X { get; set; }
	public int Y { get; set; }
	public Guid CellId { get; set; }
}

/// <summary>One row of a scene's cooked target table.</summary>
public sealed class SceneEntityTargetDocument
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
public sealed class SceneCellDocument
{
	public const int CurrentVersion = 1;

	public int Version { get; set; } = CurrentVersion;
	public List<EntityDocument> Entities { get; set; } = [];
}
