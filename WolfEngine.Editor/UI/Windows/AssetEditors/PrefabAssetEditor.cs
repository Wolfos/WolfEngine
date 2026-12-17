using ImGuiNET;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Impostors;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.UI;

internal sealed class PrefabAssetEditor
{
	private static readonly int[] AtlasResolutions = [512, 1024, 2048, 4096];
	private readonly IEditorProjectService _projectService;
	private readonly IAssetMetadataStore _metadataStore;
	private readonly IMaterialAssetStore _materialAssetStore;
	private readonly IEditorNotificationService _notifications;
	private int _impostorFrames = 12;
	private int _impostorResolutionIndex = 1;
	private ImpostorProjection _impostorProjection = ImpostorProjection.Hemisphere;

	public PrefabAssetEditor(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		IMaterialAssetStore materialAssetStore,
		IEditorNotificationService notifications)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore));
		_materialAssetStore = materialAssetStore ?? throw new ArgumentNullException(nameof(materialAssetStore));
		_notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
	}

	public void Draw(AssetDatabaseEntry asset)
	{
		if (asset.TryGetSummary<PrefabAssetSummary>(out var summary) == false)
		{
			ImGui.TextUnformatted("Prefab");
			return;
		}

		ImGui.TextUnformatted($"Root Entity: {summary.RootEntityId}");
		ImGui.TextUnformatted($"Entities: {summary.EntityCount}");

		ImGui.Separator();
		DrawImpostorBake(asset);
	}

	/// <summary>
	/// Bakes the prefab's octahedral impostor into its last level of detail; see <see cref="ImpostorBakeService"/>.
	/// </summary>
	private void DrawImpostorBake(AssetDatabaseEntry asset)
	{
		ImGui.TextUnformatted("Impostor");
		EditorUIUtility.InputInt("Frames Per Side", ref _impostorFrames);
		_impostorFrames = Math.Clamp(_impostorFrames, ImpostorShading.MinFramesPerSide, ImpostorShading.MaxFramesPerSide);
		EditorUIUtility.Combo("Atlas Resolution", AtlasResolutions[_impostorResolutionIndex].ToString(), () =>
		{
			for (var i = 0; i < AtlasResolutions.Length; i++)
			{
				if (ImGui.Selectable(AtlasResolutions[i].ToString(), i == _impostorResolutionIndex))
				{
					_impostorResolutionIndex = i;
				}
			}
		});
		EditorUIUtility.Combo("Projection", _impostorProjection.ToString(), () =>
		{
			foreach (var projection in Enum.GetValues<ImpostorProjection>())
			{
				if (ImGui.Selectable(projection.ToString(), projection == _impostorProjection))
				{
					_impostorProjection = projection;
				}
			}
		});

		if (ImGui.Button("Bake Impostor"))
		{
			BakeImpostor(asset);
		}
	}

	private void BakeImpostor(AssetDatabaseEntry asset)
	{
		var service = new ImpostorBakeService(_projectService, _metadataStore, _materialAssetStore);
		try
		{
			var report = service.BakePrefab(asset.RelativeSourcePath, new ImpostorBakeOptions
			{
				FramesPerSide = _impostorFrames,
				AtlasResolution = AtlasResolutions[_impostorResolutionIndex],
				Projection = _impostorProjection
			});
			_notifications.ReportInfo(
				$"Baked the impostor of '{report.PrefabPath}' at level {report.Level} in {report.BakeMilliseconds:0} ms.");
			foreach (var warning in report.Warnings)
			{
				_notifications.ReportError(warning);
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException)
		{
			_notifications.ReportError($"Could not bake the impostor: {exception.Message}");
		}
	}
}
