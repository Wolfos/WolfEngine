using WolfEngine.AssetPipeline;
using WolfEngine.Editor.UI;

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

	void SaveDirtyTerrainAssets();
}

public sealed class TerrainAssetPersistenceService : ITerrainAssetPersistenceService
{
	private readonly IEditorProjectService _projectService;
	private readonly ITerrainTexturePreviewRegistry _texturePreviewRegistry;
	private readonly ITerrainBrushGpuExecutor _brushGpuExecutor;
	private readonly TerrainFoliageAssetService? _foliageAssets;
	private readonly Dictionary<Guid, Dictionary<TerrainTileCoordinate, TerrainTileSnapshot>> _dirtyTiles = new();

	public TerrainAssetPersistenceService(
		IEditorProjectService projectService,
		ITerrainTexturePreviewRegistry texturePreviewRegistry,
		ITerrainBrushGpuExecutor brushGpuExecutor,
		TerrainFoliageAssetService? foliageAssets = null)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_texturePreviewRegistry = texturePreviewRegistry ?? throw new ArgumentNullException(nameof(texturePreviewRegistry));
		_brushGpuExecutor = brushGpuExecutor ?? throw new ArgumentNullException(nameof(brushGpuExecutor));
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
			SynchronizeRegisteredPreviews(assetId, terrainAsset);
		}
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

	private void SynchronizeRegisteredPreviews(Guid assetId, TerrainAsset terrainAsset)
	{
		var previews = _texturePreviewRegistry.GetPreviews(assetId);
		for (var i = 0; i < previews.Count; i++)
		{
			var preview = previews[i];
			if (preview.SurfaceTarget != TerrainAuthoringSurfaceTarget.Heightmap ||
			    terrainAsset.TryGetTile(preview.Tile, out var tile) == false)
			{
				continue;
			}

			_brushGpuExecutor.SynchronizePreviewTexture(
				preview.PreviewTexture,
				tile.Heightmap,
				preview.SurfaceTarget);
		}
	}

	public void SaveDirtyTerrainAssets()
	{
		_foliageAssets?.SaveDirtyAssets();
		if (_dirtyTiles.Count == 0)
		{
			return;
		}

		foreach (var (assetId, tiles) in _dirtyTiles.ToArray())
		{
			SaveTiles(assetId, tiles.Values.ToArray());
		}

		_dirtyTiles.Clear();
	}

	/// <summary>
	/// Writes the dirty tiles' files, deleting those of removed tiles, then the header with the terrain's current tile
	/// list. A terrain still in the one-heightmap format becomes a header and tile files here.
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
		}

		if (terrainAsset is not null)
		{
			TerrainAssetSerializer.WriteHeader(path, terrainAsset);
		}
	}
}
