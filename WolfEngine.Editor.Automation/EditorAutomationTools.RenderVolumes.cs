using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "set_auto_exposure"), Description("Change the active scene's auto exposure in memory without saving its render config. Settings left out keep their current values. See docs/auto-exposure.md.")]
	public Task<string> SetAutoExposure(
		[Description("Turn histogram auto exposure on; off uses the tonemapping exposure.")] bool? enabled = null,
		[Description("Darkest EV100 the meter settles on.")] float? minEv100 = null,
		[Description("Brightest EV100 the meter settles on.")] float? maxEv100 = null,
		[Description("Stops added to the metered exposure; positive brightens.")] float? compensation = null,
		[Description("Rate per second at which exposure follows the scene getting brighter.")] float? adaptationSpeedUp = null,
		[Description("Rate per second at which exposure follows the scene getting darker.")] float? adaptationSpeedDown = null,
		[Description("Fraction of the darkest pixels the meter ignores.")] float? lowPercentile = null,
		[Description("Fraction of pixels below which the meter averages; brighter pixels are ignored.")] float? highPercentile = null,
		CancellationToken cancellationToken = default) =>
		_controller.SetAutoExposureAsync(
			new AutoExposureOverrides(
				enabled,
				minEv100,
				maxEv100,
				compensation,
				adaptationSpeedUp,
				adaptationSpeedDown,
				lowPercentile,
				highPercentile),
			cancellationToken);

	[McpServerTool(Name = "get_exposure_state"), Description("Read the primary view's exposure back from the GPU (linear exposure, adapted and metered EV100) and list the render volumes affecting the camera it renders from, with their weights and the visual settings they resolve to. Waits a few render frames for the readback.")]
	public Task<ExposureStateResult> GetExposureState(CancellationToken cancellationToken) =>
		_controller.GetExposureStateAsync(cancellationToken);

	[McpServerTool(Name = "create_render_volume"), Description("Create a render volume entity in the active scene, in memory, with a profile: an existing profile asset by project-relative path, or a new one written from profileJson, a RenderVolumeProfile as JSON such as {\"Fog\":{\"Extinction\":{\"Override\":true,\"Value\":0.05}}}. A new profile is written to disk at once. See docs/render-volumes.md.")]
	public Task<RenderVolumeCreationResult> CreateRenderVolume(
		[Description("Global, Box or Sphere.")] string shape,
		[Description("Volume centre X in world space.")] float x = 0.0f,
		[Description("Volume centre Y in world space.")] float y = 0.0f,
		[Description("Volume centre Z in world space.")] float z = 0.0f,
		[Description("Box size along X in metres.")] float sizeX = 10.0f,
		[Description("Box size along Y in metres.")] float sizeY = 10.0f,
		[Description("Box size along Z in metres.")] float sizeZ = 10.0f,
		[Description("Sphere radius in metres.")] float radius = 5.0f,
		[Description("Distance outside the shape over which the volume fades in, in metres.")] float blendDistance = 2.0f,
		[Description("Higher priorities apply later and win.")] float priority = 0.0f,
		[Description("Influence in 0..1.")] float weight = 1.0f,
		[Description("Entity name; the new profile is named after it.")] string? name = null,
		[Description("Project-relative path of an existing RenderVolumeProfile to use instead of creating one.")] string? profilePath = null,
		[Description("The new profile's settings as RenderVolumeProfile JSON.")] string? profileJson = null,
		[Description("Project-relative folder the new profile is written to.")] string profileFolder = "Assets/Render Volumes",
		CancellationToken cancellationToken = default) =>
		_controller.CreateRenderVolumeAsync(
			name,
			shape,
			new(x, y, z),
			new(sizeX, sizeY, sizeZ),
			radius,
			blendDistance,
			priority,
			weight,
			profilePath,
			profileJson,
			profileFolder,
			cancellationToken);
}
