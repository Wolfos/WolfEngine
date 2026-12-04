using System.Numerics;
using System.Text.Json.Serialization;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

/// <summary>
/// A baked navmesh: the compressed tile-cache layers of every tile, built by <see cref="NavMeshBuilder"/> and referenced
/// by a scene's <see cref="NavMeshSurface"/>. At run time the layers become a Detour navmesh, rebuilt per tile around
/// <see cref="NavMeshObstacle"/>s and <see cref="NavMeshOffMeshLink"/>s.
/// </summary>
[RuntimeAsset(AssetType.DataAsset, typeof(NavMeshData), typeof(IDataAssetRuntimeResolver))]
public sealed class NavMeshData : IDataAsset
{
	/// <summary>The layout version this code writes.</summary>
	public const int CurrentVersion = 1;

	public int Version { get; set; } = CurrentVersion;

	/// <summary>Changes on every bake, so worlds holding the previous navmesh know to reload.</summary>
	public Guid BuildId { get; set; }

	/// <summary>The settings it was baked with.</summary>
	public NavMeshBuildSettings Settings { get; set; } = NavMeshBuildSettings.CreateDefault();

	/// <summary>The world-space corner tile (0, 0) starts at.</summary>
	public Vector3 Origin { get; set; }

	/// <summary>The world-space maximum corner of the baked box.</summary>
	public Vector3 BoundsMax { get; set; }

	public int TileCountX { get; set; }

	public int TileCountZ { get; set; }

	/// <summary>The compressed layers, one or more per tile where something is walkable.</summary>
	[HideFromEditor]
	public List<NavMeshTileLayer> Layers { get; set; } = [];

	/// <summary>The side of a tile in metres.</summary>
	[JsonIgnore]
	public float TileSizeMeters => Settings.TileSizeCells * Settings.CellSize;
}

/// <summary>One compressed tile-cache layer: the walkable voxels of one height layer of one tile.</summary>
public sealed class NavMeshTileLayer
{
	public int X { get; set; }

	public int Z { get; set; }

	public int Layer { get; set; }

	[HideFromEditor]
	public byte[] Data { get; set; } = [];
}
