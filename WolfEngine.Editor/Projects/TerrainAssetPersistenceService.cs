using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Projects;

/// <summary>
/// Keeps edited terrain tiles until the scene is saved, then writes only those tiles' files and the terrain header.
/// Undo and redo hand tile snapshots back here. See docs/terrain.md.
/// </summary>
public interface ITerrainAssetPersistenceService
{
	/// <summary>Records tiles as they now are, to be written on the next save.</summary>
	void RecordPendingTerrainTileStates(IReadOnlyList<TerrainTileSnapshot> snapshots);

	/// <summary>
	/// Puts tiles back as snapshots recorded them, adding and removing tiles as needed, and records them to be written on
	/// the next save.
	/// </summary>
	void ApplyTerrainTileStates(IReadOnlyList<TerrainTileSnapshot> snapshots);

	/// <summary>Records that a terrain's shared settings changed, so the next save writes its header.</summary>
	void RecordPendingTerrainHeader(Guid assetId);

	void SaveDirtyTerrainAssets();
}

public sealed class TerrainAssetPersistenceService : ITerrainAssetPersistenceService
{
	/// <summary>The extension of a tile's foliage file, next to its <c>.terraintile</c> file. See docs/foliage.md.</summary>
	private const string TileFoliageFileExtension = ".foliage";

	private readonly IEditorProjectService _projectService;
	private readonly TerrainFoliageAssetService? _foliageAssets;
	private readonly Dictionary<Guid, Dictionary<TerrainTileCoordinate, TerrainTileSnapshot>> _dirtyTiles = new();
	private readonly HashSet<Guid> _dirtyHeaders = new();

	public TerrainAssetPersistenceService(
		IEditorProjectService projectService,
		TerrainFoliageAssetService? foliageAssets = null)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_foliageAssets = foliageAssets;
	}

	public void RecordPendingTerrainTileStates(IReadOnlyList<TerrainTileSnapshot> snapshots)
	{
		ArgumentNullException.ThrowIfNull(snapshots);
		for (var i = 0; i < snapshots.Count; i++)
		{
			MarkDirty(snapshots[i].CloneMaps());
		}
	}

	public void ApplyTerrainTileStates(IReadOnlyList<TerrainTileSnapshot> snapshots)
	{
		ArgumentNullException.ThrowIfNull(snapshots);

		var byAsset = new Dictionary<Guid, List<TerrainTileSnapshot>>();
		for (var i = 0; i < snapshots.Count; i++)
		{
			var snapshot = snapshots[i].CloneMaps();
			if (byAsset.TryGetValue(snapshot.AssetId, out var assetSnapshots) == false)
			{
				assetSnapshots = new List<TerrainTileSnapshot>();
				byAsset.Add(snapshot.AssetId, assetSnapshots);
			}

			assetSnapshots.Add(snapshot);
			MarkDirty(snapshot);
		}

		foreach (var (assetId, assetSnapshots) in byAsset)
		{
			var terrainAsset = AssetDatabase.GetInstance<TerrainAsset>(assetId);
			if (terrainAsset is null)
			{
				continue;
			}

			terrainAsset.ApplyTileSnapshots(assetSnapshots);
		}
	}

	public void RecordPendingTerrainHeader(Guid assetId)
	{
		if (assetId == Guid.Empty)
		{
			return;
		}

		_dirtyHeaders.Add(assetId);
	}

	private void MarkDirty(TerrainTileSnapshot snapshot)
	{
		if (snapshot.AssetId == Guid.Empty)
		{
			return;
		}

		if (_dirtyTiles.TryGetValue(snapshot.AssetId, out var tiles) == false)
		{
			tiles = new Dictionary<TerrainTileCoordinate, TerrainTileSnapshot>();
			_dirtyTiles.Add(snapshot.AssetId, tiles);
		}

		tiles[snapshot.Coordinate] = snapshot;
	}

	public void SaveDirtyTerrainAssets()
	{
		_foliageAssets?.SaveDirtyAssets();
		if (_dirtyTiles.Count == 0 &&
		    _dirtyHeaders.Count == 0)
		{
			return;
		}

		foreach (var (assetId, tiles) in _dirtyTiles.ToArray())
		{
			SaveTiles(assetId, tiles.Values.ToArray());
			_dirtyHeaders.Remove(assetId);
		}

		foreach (var assetId in _dirtyHeaders.ToArray())
		{
			SaveTiles(assetId, []);
		}

		_dirtyTiles.Clear();
		_dirtyHeaders.Clear();
	}

	/// <summary>
	/// Writes the dirty tiles' files, deleting those of removed tiles together with their foliage, then the header with
	/// the terrain's current settings and tile list. A terrain still in the one-heightmap format becomes a header and tile
	/// files here.
	/// </summary>
	private void SaveTiles(Guid assetId, IReadOnlyList<TerrainTileSnapshot> snapshots)
	{
		if (_projectService.TryGetAsset(assetId, out var asset) == false ||
		    asset.Type != AssetType.Terrain)
		{
			return;
		}

		if (_projectService.IsAssetReadOnly(assetId))
		{
			throw new InvalidOperationException($"Terrain asset '{assetId}' belongs to a read-only mount.");
		}

		var path = _projectService.GetAbsoluteAssetPath(asset.Id, asset.RelativeAssetPath);
		var terrainAsset = AssetDatabase.GetInstance<TerrainAsset>(assetId);
		if (terrainAsset is not null &&
		    TerrainAssetSerializer.IsLegacyFormat(path))
		{
			// The one-heightmap file is about to become a header, so its tile must be on disk too.
			TerrainAssetSerializer.Write(path, terrainAsset);
		}

		for (var i = 0; i < snapshots.Count; i++)
		{
			TerrainAssetSerializer.WriteTile(path, snapshots[i]);
			if (snapshots[i].Exists == false)
			{
				DeleteTileFoliage(path, snapshots[i].Coordinate);
			}
		}

		if (terrainAsset is not null)
		{
			TerrainAssetSerializer.WriteHeader(path, terrainAsset);
		}
	}

	/// <summary>
	/// Deletes a removed tile's foliage file. Per-tile foliage files are planned (docs/foliage.md); until the foliage
	/// code owns them, the tile's removal deletes the file by its name.
	/// </summary>
	private static void DeleteTileFoliage(string terrainPath, TerrainTileCoordinate coordinate)
	{
		var foliagePath = Path.Combine(
			TerrainAssetSerializer.GetTilesDirectory(terrainPath),
			coordinate.FileStem + TileFoliageFileExtension);
		if (File.Exists(foliagePath))
		{
			File.Delete(foliagePath);
		}
	}
}
