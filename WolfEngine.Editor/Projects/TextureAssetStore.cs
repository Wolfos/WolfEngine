using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Projects;

internal interface ITextureAssetStore
{
	TextureImportSettings CreateDefaultImportSettings();
}

internal sealed class TextureAssetStore : ITextureAssetStore
{
	public TextureImportSettings CreateDefaultImportSettings()
	{
		return new TextureImportSettings();
	}
}
