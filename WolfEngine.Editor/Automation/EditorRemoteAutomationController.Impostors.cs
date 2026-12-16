using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Impostors;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.Automation;

/// <summary>Impostor automation: baking a prefab's impostor level.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	/// <summary>
	/// Bakes a prefab's impostor through <see cref="ImpostorBakeService"/>, on the editor thread, and saves the prefab.
	/// Scenes already open keep the prefab as loaded; load the scene again to draw the new level.
	/// </summary>
	public Task<ImpostorBakeReport> BakeImpostorAsync(
		string prefabPath,
		ImpostorBakeOptions options,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var prefab = ResolveCatalogAsset(prefabPath, AssetType.Prefab, "prefab_path");
			var service = new ImpostorBakeService(_projectService, new AssetMetadataStore(), new MaterialAssetStore());

			return service.BakePrefab(prefab.RelativeSourcePath, options);
		}, cancellationToken);
}
