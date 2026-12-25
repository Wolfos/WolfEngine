using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.UI;

/// <summary>
/// The asset editor for a terrain: the settings its tiles share, their resolutions and the foliage types its placed
/// foliage uses. Tiles themselves are added and
/// removed with the terrain tool's tile mode in the scene view. See docs/terrain.md.
/// </summary>
internal sealed partial class TerrainAssetEditor
{
	private static readonly int[] HeightmapResolutionOptions = [129, 257, 513, 1025, 2049, 4097];
	private static readonly int[] LayerMapResolutionOptions = [128, 256, 512, 1024, 2048, 4096, 8192];
	private const string ResizePopupId = "Resample terrain tiles";

	private readonly ITerrainAssetPersistenceService _terrainAssetPersistenceService;
	private readonly IEditorUndoRedoService _undoRedoService;
	private readonly IEditorInteractionState _interactionState;
	private readonly IPropertyDrawerRegistry _propertyDrawers;
	private readonly IEditorSceneWorkspace _sceneWorkspace;
	private readonly TerrainFoliageAssetService _foliageAssets;
	private readonly IIconManager _icons;
	private readonly IAssetSelectionService _assetSelectionService;
	private PendingResize? _pendingResize;
	private Vector2 _editedTileSize;
	private float _editedHeightScale;
	private Guid _failedAssetId;
	private string _loadError = string.Empty;

	public TerrainAssetEditor(
		ITerrainAssetPersistenceService terrainAssetPersistenceService,
		IEditorUndoRedoService undoRedoService,
		IEditorInteractionState interactionState,
		IPropertyDrawerRegistry propertyDrawers,
		IEditorSceneWorkspace sceneWorkspace,
		TerrainFoliageAssetService foliageAssets,
		IIconManager icons,
		IAssetSelectionService assetSelectionService)
	{

		_terrainAssetPersistenceService = terrainAssetPersistenceService ?? throw new ArgumentNullException(nameof(terrainAssetPersistenceService));
		_undoRedoService = undoRedoService ?? throw new ArgumentNullException(nameof(undoRedoService));
		_interactionState = interactionState ?? throw new ArgumentNullException(nameof(interactionState));
		_propertyDrawers = propertyDrawers ?? throw new ArgumentNullException(nameof(propertyDrawers));
		_sceneWorkspace = sceneWorkspace ?? throw new ArgumentNullException(nameof(sceneWorkspace));
		_foliageAssets = foliageAssets ?? throw new ArgumentNullException(nameof(foliageAssets));
		_icons = icons ?? throw new ArgumentNullException(nameof(icons));
		_assetSelectionService = assetSelectionService ?? throw new ArgumentNullException(nameof(assetSelectionService));
	}

	public void Draw(AssetDatabaseEntry asset)
	{
		if (TryLoadTerrain(asset.Id, out var terrainAsset) == false)
		{
			DrawLoadError();
			return;
		}

		if (terrainAsset is null)
		{
			ImGui.TextUnformatted("Terrain asset is unavailable.");
			return;
		}

		DrawTileSummary(terrainAsset);

		ImGui.SeparatorText("Shared settings");
		DrawSharedSettings(asset.Id, terrainAsset);

		ImGui.SeparatorText("Resolution per tile");
		DrawResolutionCombo(
			"Heightmap",
			terrainAsset.HeightmapWidth,
			HeightmapResolutionOptions,
			resolution => RequestResize(asset.Id, terrainAsset, resolution, terrainAsset.LayerMapWidth));
		DrawResolutionCombo(
			"Layer maps",
			terrainAsset.LayerMapWidth,
			LayerMapResolutionOptions,
			resolution => RequestResize(asset.Id, terrainAsset, terrainAsset.HeightmapWidth, resolution));
		DrawHint("Heightmaps count edge samples, which neighbouring tiles share (1025 samples span 1024 cells).");
		DrawResizeConfirmation();

		ImGui.SeparatorText("Foliage types");
		DrawFoliageTypes(asset.Id, terrainAsset);
	}

	/// <summary>
	/// Loads the terrain, or returns false when its files cannot be read, such as when a tile file is missing. A failure
	/// is kept until Retry or another terrain is selected, because this runs every frame and a load reads every tile.
	/// </summary>
	internal bool TryLoadTerrain(Guid assetId, out TerrainAsset? terrainAsset)
	{
		terrainAsset = null;
		if (_failedAssetId == assetId)
		{
			return false;
		}

		ClearLoadError();
		try
		{
			terrainAsset = AssetDatabase.GetInstance<TerrainAsset>(assetId);
			return true;
		}
		catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
		{
			_failedAssetId = assetId;
			_loadError = exception is FileNotFoundException { FileName: { } fileName }
				? $"{exception.Message}{Environment.NewLine}{fileName}"
				: exception.Message;

			return false;
		}
	}

	private void ClearLoadError()
	{
		_failedAssetId = Guid.Empty;
		_loadError = string.Empty;
	}

	private void DrawLoadError()
	{
		ImGui.TextWrapped("This terrain could not be loaded.");
		ImGui.PushTextWrapPos(0.0f);
		ImGui.TextUnformatted(_loadError);
		ImGui.PopTextWrapPos();
		if (ImGui.Button("Retry"))
		{
			ClearLoadError();
		}
	}

	/// <summary>The button beside an asset field that selects the asset. Icons load after construction, so made per draw.</summary>
	private AssetLinkSelectionButton CreateAssetLinkButton()
	{
		return new AssetLinkSelectionButton(_icons.Get("search"), assetId => _assetSelectionService.Select(assetId));
	}

	/// <summary>Greyed help text that wraps to the panel's width instead of running past it.</summary>
	private static void DrawHint(string text)
	{
		ImGui.PushTextWrapPos(0.0f);
		ImGui.TextDisabled(text);
		ImGui.PopTextWrapPos();
	}

	private static void DrawTileSummary(TerrainAsset terrainAsset)
	{
		var tileWord = terrainAsset.TileCount == 1 ? "tile" : "tiles";
		if (terrainAsset.TryGetTileBounds(out var min, out var max))
		{
			ImGui.TextUnformatted($"{terrainAsset.TileCount} {tileWord}, from {min} to {max}");
		}
		else
		{
			ImGui.TextUnformatted("No tiles");
		}

		DrawHint("Add and remove tiles with the terrain tool's Tiles mode in the scene view.");
	}

	private void DrawSharedSettings(Guid assetId, TerrainAsset terrainAsset)
	{
		if (ImGui.IsAnyItemActive() == false)
		{
			_editedTileSize = terrainAsset.TileSizeMeters;
			_editedHeightScale = terrainAsset.HeightScaleMeters;
		}

		ImGui.DragFloat2("Tile size (m)", ref _editedTileSize, 1.0f, 0.0f, 100000.0f, "%.1f");
		if (ImGui.IsItemDeactivatedAfterEdit())
		{
			var tileSize = new Vector2(MathF.Max(_editedTileSize.X, 0.0f), MathF.Max(_editedTileSize.Y, 0.0f));
			var cleared = tileSize.X <= 0.0f || tileSize.Y <= 0.0f;
			ApplySettings(assetId, terrainAsset, TerrainSharedSettings.From(terrainAsset) with
			{
				TileSizeMeters = cleared ? Vector2.Zero : tileSize
			}, "Edit Terrain Tile Size");
		}

		if (terrainAsset.HasTileSize == false)
		{
			DrawHint("Zero: each terrain component's World Size Meters applies.");
		}

		ImGui.DragFloat("Height scale (m)", ref _editedHeightScale, 1.0f, 0.0f, 100000.0f, "%.1f");
		if (ImGui.IsItemDeactivatedAfterEdit())
		{
			ApplySettings(assetId, terrainAsset, TerrainSharedSettings.From(terrainAsset) with
			{
				HeightScaleMeters = MathF.Max(_editedHeightScale, 0.0f)
			}, "Edit Terrain Height Scale");
		}

		if (terrainAsset.HeightScaleMeters <= 0.0f)
		{
			DrawHint("Zero: each terrain component's Height Scale Meters applies.");
		}

		var layerSet = terrainAsset.LayerSet;
		if (_propertyDrawers.DrawAssetRef("Layer set", ref layerSet, CreateAssetLinkButton()))
		{
			ApplySettings(assetId, terrainAsset, TerrainSharedSettings.From(terrainAsset) with
			{
				LayerSet = layerSet
			}, "Edit Terrain Layer Set");
		}

		if (terrainAsset.LayerSet.IsValid == false)
		{
			DrawHint("Unset: each terrain component's Layer Set Asset applies.");
		}
	}

	private void ApplySettings(Guid assetId, TerrainAsset terrainAsset, TerrainSharedSettings after, string description)
	{
		var before = TerrainSharedSettings.From(terrainAsset);
		if (before == after)
		{
			return;
		}

		after.ApplyTo(terrainAsset);
		_terrainAssetPersistenceService.RecordPendingTerrainHeader(assetId);
		_undoRedoService.BeginCapture(description);
		_undoRedoService.CommitCapture(new TerrainSettingsUndoRedoEntry(description, assetId, before, after));
		_interactionState.MarkSceneDirty();
		TerrainColliderRefresh.MarkTerrainAssetChanged(_sceneWorkspace.CurrentScene.World, assetId);
	}

	private static void DrawResolutionCombo(string label, int currentResolution, int[] options, Action<int> onSelected)
	{
		var preview = $"{currentResolution} x {currentResolution}";
		EditorUIUtility.Combo(label, preview, () =>
		{
			for (var i = 0; i < options.Length; i++)
			{
				var resolution = options[i];
				var selected = resolution == currentResolution;
				if (ImGui.Selectable($"{resolution} x {resolution}", selected) && selected == false)
				{
					onSelected(resolution);
				}

				if (selected)
				{
					ImGui.SetItemDefaultFocus();
				}
			}
		});
	}

	/// <summary>
	/// Resampling changes every tile, and its undo step holds two copies of each, so a terrain of more than one tile asks
	/// first.
	/// </summary>
	private void RequestResize(Guid assetId, TerrainAsset terrainAsset, int heightmapResolution, int layerMapResolution)
	{
		var resize = new PendingResize(assetId, terrainAsset, heightmapResolution, layerMapResolution);
		if (terrainAsset.TileCount <= 1)
		{
			Resize(resize);
			return;
		}

		_pendingResize = resize;
		ImGui.OpenPopup(ResizePopupId);
	}

	private void DrawResizeConfirmation()
	{
		if (ImGui.BeginPopupModal(ResizePopupId, ImGuiWindowFlags.AlwaysAutoResize) == false)
		{
			return;
		}

		if (_pendingResize is { } resize)
		{
			ImGui.TextUnformatted(
				$"Resample all {resize.TerrainAsset.TileCount} tiles to {resize.HeightmapResolution} heights and " +
				$"{resize.LayerMapResolution} layer texels per side?");
			ImGui.TextDisabled("Every tile file is rewritten on save. Shared edges stay identical.");
			if (ImGui.Button("Resample"))
			{
				Resize(resize);
				_pendingResize = null;
				ImGui.CloseCurrentPopup();
			}

			ImGui.SameLine();
		}

		if (ImGui.Button("Cancel"))
		{
			_pendingResize = null;
			ImGui.CloseCurrentPopup();
		}

		ImGui.EndPopup();
	}

	private void Resize(PendingResize resize)
	{
		var before = resize.TerrainAsset.CaptureTileSnapshots(resize.AssetId);
		resize.TerrainAsset.ResizeMaps(resize.HeightmapResolution, resize.LayerMapResolution);
		var after = resize.TerrainAsset.CaptureTileSnapshots(resize.AssetId);
		_terrainAssetPersistenceService.RecordPendingTerrainTileStates(after);
		_undoRedoService.BeginCapture("Resize Terrain Textures");
		_undoRedoService.CommitCapture(new TerrainAssetEditUndoRedoEntry("Resize Terrain Textures", before, after));
		_interactionState.MarkSceneDirty();
		TerrainColliderRefresh.MarkTerrainAssetChanged(_sceneWorkspace.CurrentScene.World, resize.AssetId);
	}

	private sealed record PendingResize(Guid AssetId, TerrainAsset TerrainAsset, int HeightmapResolution, int LayerMapResolution);
}

/// <summary>The settings in a terrain's header that every tile shares; zero or unset defers to the terrain component.</summary>
internal readonly record struct TerrainSharedSettings(Vector2 TileSizeMeters, float HeightScaleMeters, AssetRef<TerrainLayerSet> LayerSet)
{
	public static TerrainSharedSettings From(TerrainAsset terrainAsset)
	{
		ArgumentNullException.ThrowIfNull(terrainAsset);

		return new TerrainSharedSettings(terrainAsset.TileSizeMeters, terrainAsset.HeightScaleMeters, terrainAsset.LayerSet);
	}

	public void ApplyTo(TerrainAsset terrainAsset)
	{
		ArgumentNullException.ThrowIfNull(terrainAsset);

		terrainAsset.TileSizeMeters = TileSizeMeters;
		terrainAsset.HeightScaleMeters = HeightScaleMeters;
		terrainAsset.LayerSet = LayerSet;
	}

	public bool Equals(TerrainSharedSettings other)
	{
		return TileSizeMeters == other.TileSizeMeters &&
		       HeightScaleMeters == other.HeightScaleMeters &&
		       LayerSet.NodeId == other.LayerSet.NodeId;
	}

	public override int GetHashCode() => HashCode.Combine(TileSizeMeters, HeightScaleMeters, LayerSet.NodeId);
}

/// <summary>An edit of a terrain's shared settings, saved with its header.</summary>
internal sealed class TerrainSettingsUndoRedoEntry : IEditorUndoRedoEntry
{
	private readonly Guid _assetId;
	private readonly TerrainSharedSettings _before;
	private readonly TerrainSharedSettings _after;

	public TerrainSettingsUndoRedoEntry(string description, Guid assetId, TerrainSharedSettings before, TerrainSharedSettings after)
	{
		Description = string.IsNullOrWhiteSpace(description) ? "Edit Terrain Settings" : description;
		_assetId = assetId;
		_before = before;
		_after = after;
	}

	public string Description { get; }

	public EditorUndoRedoScope Scope => EditorUndoRedoScope.Asset;

	public void Undo(EditorUndoRedoContext context)
	{
		Apply(context, _before);
	}

	public void Redo(EditorUndoRedoContext context)
	{
		Apply(context, _after);
	}

	private void Apply(EditorUndoRedoContext context, TerrainSharedSettings settings)
	{
		if (AssetDatabase.GetInstance<TerrainAsset>(_assetId) is { } terrainAsset)
		{
			settings.ApplyTo(terrainAsset);
		}

		context.TerrainAssetPersistenceService.RecordPendingTerrainHeader(_assetId);
		context.InteractionState.MarkSceneDirty();
		if (context.SceneWorkspace.CurrentScene?.World is { } world)
		{
			TerrainColliderRefresh.MarkTerrainAssetChanged(world, _assetId);
		}
	}
}
