using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.UI;

internal enum AssetThumbnailState
{
	Unavailable,
	Loading,
	Ready
}

internal interface IAssetThumbnailLoader
{
	AssetThumbnailState GetTextureThumbnailState(AssetDatabaseEntry asset, out nint textureId);
	bool TryGetTextureThumbnailId(AssetDatabaseEntry asset, out nint textureId);
}
