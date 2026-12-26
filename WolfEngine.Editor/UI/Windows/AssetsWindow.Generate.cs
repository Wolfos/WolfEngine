using ImGuiNET;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.UI;

internal sealed partial class AssetsWindow
{
	/// <summary>The Generate submenu of a texture, which creates new textures from it.</summary>
	private void DrawGenerateMenu(AssetDatabaseEntry asset)
	{
		if (_textureGeneration is null || _textureGeneration.CanGenerate(asset) == false) return;

		var isOpen = ImGui.BeginMenu("Generate");
		RecordBrowserControl("context:generate");
		if (isOpen == false) return;

		if (ImGui.MenuItem("Normal Map"))
		{
			_textureGeneration.Generate(asset, GeneratedTextureKind.NormalMap, HandleGeneratedTexture);
		}

		RecordBrowserControl("context:generateNormalMap");

		if (ImGui.MenuItem("Alphas"))
		{
			_textureGeneration.Generate(asset, GeneratedTextureKind.Alphas, HandleGeneratedTexture);
		}

		RecordBrowserControl("context:generateAlphas");
		ImGui.EndMenu();
	}

	private void HandleGeneratedTexture(EditorAssetCreationResult result)
	{
		if (result.Success == false)
		{
			ShowError(result.ErrorMessage ?? "Failed to generate texture.");
			return;
		}

		_browserModelCache.Invalidate();
		if (result.AssetId is { } assetId && _projectService.TryGetAsset(assetId, out var texture))
		{
			SelectAsset(texture);
		}
	}
}
