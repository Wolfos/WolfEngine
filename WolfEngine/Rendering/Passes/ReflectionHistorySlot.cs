using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Rendering.Passes;

/// <summary>
/// The textures denoising stochastic reflections carries from one frame to the next, each with a read
/// and a write copy, at full resolution.
/// </summary>
internal static class ReflectionHistorySlot
{
	/// <summary>Accumulated lobe-weighted radiance in rgb, history length in frames in alpha.</summary>
	public const int Color = 0;

	/// <summary>Accumulated luminance mean and second moment in rg, for the variance the filter steers by.</summary>
	public const int Moments = 1;

	/// <summary>
	/// The surface each pixel saw: linear view depth in r, zero for sky, and its normal in g, packed as in the DDGI
	/// final gather's guide. Next frame tests reprojected history against it to reject disocclusions.
	/// </summary>
	public const int Guide = 2;

	public const int Count = 3;

	private static readonly TextureFormat[] Formats =
	[
		TextureFormat.Rgba16Float,
		TextureFormat.Rgba16Float,
		TextureFormat.Rg32Float
	];

	public static TextureFormat GetFormat(int slot) => Formats[slot];
}
