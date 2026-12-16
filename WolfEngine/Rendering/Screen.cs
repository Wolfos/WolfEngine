using WolfEngine.Mathematics;

namespace WolfEngine.Rendering;

/// <summary>
/// The size the primary view renders the scene at, as of the last recorded frame. <see cref="CameraResolutionUpdater"/>
/// copies it into every <see cref="Camera.ScreenResolution"/>, which is where gameplay reads it.
/// </summary>
internal static class Screen
{
	public static Int2 CurrentResolution { get; set; }
}
