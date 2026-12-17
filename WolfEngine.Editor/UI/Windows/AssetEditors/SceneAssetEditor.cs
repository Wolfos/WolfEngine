using System.Numerics;
using System.Text.Json;
using ImGuiNET;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.UI;

internal sealed class SceneAssetEditor
{
	private static readonly Vector4 WarningColor = new(1.0f, 0.78f, 0.25f, 1.0f);

	private readonly SceneStreamingSettingsService _streaming;
	private readonly IEditorNotificationService _notifications;
	private Guid _assetId;
	private DateTime _lastWriteTime;
	private SceneStreamingSettings? _saved;
	private SceneStreamingSettings _edited;

	public SceneAssetEditor(SceneStreamingSettingsService streaming, IEditorNotificationService notifications)
	{
		_streaming = streaming ?? throw new ArgumentNullException(nameof(streaming));
		_notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
	}

	public void Draw(AssetDatabaseEntry asset)
	{
		if (asset.TryGetSummary<SceneAssetSummary>(out var summary) == false)
		{
			ImGui.TextUnformatted("Scene summary unavailable.");
			return;
		}

		ImGui.TextUnformatted("Editor Scene");
		ImGui.Separator();
		ImGui.TextUnformatted($"Global Cell: {summary.GlobalCellId}");
		ImGui.TextUnformatted($"Spatial Cells: {summary.SpatialCellCount}");
		ImGui.Spacing();
		DrawStreaming(asset, summary);
	}

	private void DrawStreaming(AssetDatabaseEntry asset, SceneAssetSummary summary)
	{
		// Read again whenever nothing is being edited, so a change made elsewhere shows up.
		if (_assetId != asset.Id || ImGui.IsAnyItemActive() == false)
		{
			Reload(asset);
		}

		ImGui.TextUnformatted("Cell Streaming");
		ImGui.Separator();
		if (_saved is null)
		{
			ImGui.TextUnformatted("The scene file could not be read.");
			return;
		}

		var streamCells = _edited.StreamCells;
		if (EditorUIUtility.Checkbox("Stream Cells", ref streamCells))
		{
			var radius = _edited.CellStreamingRadius;
			if (streamCells && radius <= 0)
			{
				radius = SceneManifestDocument.DefaultCellStreamingRadius;
			}

			_edited = _edited with { StreamCells = streamCells, CellStreamingRadius = radius };
		}

		ImGui.BeginDisabled(_edited.StreamCells == false);
		var radiusCells = _edited.CellStreamingRadius;
		if (radiusCells <= 0)
		{
			radiusCells = SceneManifestDocument.DefaultCellStreamingRadius;
		}

		if (EditorUIUtility.InputInt("Radius (cells)", ref radiusCells))
		{
			_edited = _edited with { CellStreamingRadius = Math.Max(radiusCells, 1) };
		}

		ImGui.EndDisabled();

		var cellSize = _edited.SpatialCellSizeMeters;
		if (EditorUIUtility.InputFloat("Cell Size (m)", ref cellSize) && float.IsFinite(cellSize))
		{
			_edited = _edited with { SpatialCellSizeMeters = Math.Max(cellSize, 0.0f) };
		}

		// Once the field is left, not on every key.
		if (_edited != _saved && ImGui.IsAnyItemActive() == false)
		{
			Save(asset);
		}

		DrawStreamingHints(summary);
	}

	private void DrawStreamingHints(SceneAssetSummary summary)
	{
		if (_edited.StreamCells == false)
		{
			ImGui.TextDisabled("Every cell loads with the scene.");
			return;
		}

		if (_edited.SpatialCellSizeMeters <= 0.0f)
		{
			ImGui.PushStyleColor(ImGuiCol.Text, WarningColor);
			ImGui.TextWrapped("The scene has no cell size, so it won't stream. Every cell loads with it.");
			ImGui.PopStyleColor();
			return;
		}

		if (summary.SpatialCellCount == 0)
		{
			ImGui.PushStyleColor(ImGuiCol.Text, WarningColor);
			ImGui.TextWrapped("The scene has no spatial cells, so there is nothing to stream.");
			ImGui.PopStyleColor();
			return;
		}

		var side = _edited.CellStreamingRadius * 2 + 1;
		ImGui.TextDisabled($"Keeps {side} x {side} cells loaded, {side * _edited.SpatialCellSizeMeters:0} m across.");
	}

	private void Reload(AssetDatabaseEntry asset)
	{
		// Edited values wait here until they are saved, at the end of the frame in which the field is left.
		if (_assetId == asset.Id && _saved is not null && _edited != _saved)
		{
			return;
		}

		try
		{
			var lastWriteTime = _streaming.GetLastWriteTime(asset);
			if (_assetId == asset.Id && _lastWriteTime == lastWriteTime)
			{
				return;
			}

			_assetId = asset.Id;
			_lastWriteTime = lastWriteTime;
			_edited = _streaming.Load(asset);
			_saved = _edited;
		}
		catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
		{
			_saved = null;
		}
	}

	private void Save(AssetDatabaseEntry asset)
	{
		try
		{
			_streaming.Save(asset, _edited);
			_saved = _edited;
		}
		catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or UnauthorizedAccessException)
		{
			_notifications.ReportError($"Could not save the scene's streaming settings: {exception.Message}");
			_edited = _saved!.Value;
		}
	}
}
