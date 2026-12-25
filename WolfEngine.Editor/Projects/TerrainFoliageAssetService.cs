using System.Collections.Concurrent;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Projects;

/// <summary>
/// Keeps track of edited terrain foliage until the scene is saved, then writes the <c>.foliage</c> files of the tiles
/// that changed, and the terrain header when the foliage type list changed. Also saves foliage migrated from the
/// <see cref="TerrainFoliage"/> data assets terrains referenced before foliage moved onto tiles. See docs/foliage.md.
/// </summary>
internal sealed class TerrainFoliageAssetService : IUnsavedAssetEdits
{
	private readonly IEditorProjectService _projectService;
	private readonly ConcurrentDictionary<(string ProjectRoot, Guid AssetId), DirtyFoliage> _dirty = new();

	public TerrainFoliageAssetService(IEditorProjectService projectService)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
	}

	private sealed class DirtyFoliage
	{
		public readonly HashSet<TerrainTileCoordinate> Tiles = new();
		public bool Header;
	}

	/// <summary>Whether a terrain asset's files can be written: it exists in a writable mount.</summary>
	internal bool CanEdit(Guid terrainAssetId) =>
		_projectService.TryGetAsset(terrainAssetId, out var asset) &&
		asset.Type == AssetType.Terrain &&
		_projectService.IsAssetReadOnly(terrainAssetId) == false;

	/// <summary>Records tiles whose foliage changed, and whether the type list did, to be written on the next save.</summary>
	internal void MarkDirty(Guid terrainAssetId, IEnumerable<TerrainTileCoordinate> tiles, bool header)
	{
		ArgumentNullException.ThrowIfNull(tiles);

		if (terrainAssetId == Guid.Empty)
		{
			return;
		}

		var key = GetKey(terrainAssetId);
		if (_dirty.TryGetValue(key, out var dirty) == false)
		{
			dirty = new DirtyFoliage();
			_dirty[key] = dirty;
		}

		dirty.Tiles.UnionWith(tiles);
		dirty.Header |= header;
	}

	/// <summary>Records every tile of a terrain's foliage and its header, as a migration needs.</summary>
	internal void MarkAllDirty(Guid terrainAssetId, TerrainAsset terrain)
	{
		ArgumentNullException.ThrowIfNull(terrain);

		MarkDirty(terrainAssetId, terrain.Foliage.Tiles.Select(tile => tile.Coordinate), header: true);
	}

	/// <summary>Whether a terrain has foliage edits that are not saved yet.</summary>
	internal bool IsDirty(Guid terrainAssetId) => _dirty.ContainsKey(GetKey(terrainAssetId));

	bool IUnsavedAssetEdits.HasUnsavedEdits(Guid assetId) => IsDirty(assetId);

	/// <summary>
	/// Migrates the foliage of every terrain in the scene that still references a <see cref="TerrainFoliage"/> data
	/// asset, records it to be saved and clears the reference. Called before the scene is saved, so the migration
	/// reaches disk with the scene that no longer references the old asset. The old asset itself is left on disk.
	/// </summary>
	/// <returns>How many terrain components were migrated.</returns>
	internal int MigrateLegacyFoliage(EditorScene scene)
	{
		ArgumentNullException.ThrowIfNull(scene);

		var migrated = 0;
		foreach (var entry in scene.World.ViewIncludingDisabled<TerrainComponent>())
		{
			ref var terrain = ref entry.First;
			if (terrain.Foliage.IsValid == false ||
			    terrain.TerrainAsset.Asset is not { } terrainAsset ||
			    CanEdit(terrain.TerrainAsset.NodeId) == false)
			{
				continue;
			}

			if (TerrainFoliageMigration.TryMigrate(terrain) ||
			    terrainAsset.Foliage.HasUnsavedMigration)
			{
				MarkAllDirty(terrain.TerrainAsset.NodeId, terrainAsset);
			}

			terrain.Foliage = default;
			migrated++;
		}

		return migrated;
	}

	/// <summary>Writes every recorded tile's foliage file, and the header where the type list changed.</summary>
	internal void SaveDirtyAssets()
	{
		var projectRoot = _projectService.ProjectRootPath ?? string.Empty;
		foreach (var (key, dirty) in _dirty.Where(pair => pair.Key.ProjectRoot == projectRoot).ToArray())
		{
			Save(key.AssetId, dirty);
			_dirty.TryRemove(key, out _);
		}
	}

	private void Save(Guid terrainAssetId, DirtyFoliage dirty)
	{
		if (_projectService.TryGetAsset(terrainAssetId, out var asset) == false ||
		    asset.Type != AssetType.Terrain ||
		    AssetDatabase.GetInstance<TerrainAsset>(terrainAssetId) is not { } terrain)
		{
			return;
		}

		if (_projectService.IsAssetReadOnly(terrainAssetId))
		{
			throw new InvalidOperationException($"Terrain asset '{terrainAssetId}' belongs to a read-only mount.");
		}

		var path = _projectService.GetAbsoluteAssetPath(asset.Id, asset.RelativeAssetPath);
		if (TerrainAssetSerializer.IsLegacyFormat(path))
		{
			// The one-heightmap file becomes a header and tile files, foliage included.
			TerrainAssetSerializer.Write(path, terrain);
			terrain.Foliage.HasUnsavedMigration = false;
			return;
		}

		foreach (var coordinate in dirty.Tiles)
		{
			TerrainFoliageSerializer.WriteTile(path, terrain.Foliage, coordinate);
		}

		if (dirty.Header)
		{
			TerrainAssetSerializer.WriteHeader(path, terrain);
		}

		terrain.Foliage.HasUnsavedMigration = false;
	}

	private (string ProjectRoot, Guid AssetId) GetKey(Guid assetId) => (_projectService.ProjectRootPath ?? string.Empty, assetId);
}
