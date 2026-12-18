using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "set_exposure"), Description("Change the active scene's exposure in memory without saving its render config. Exposures are in stops: each doubles the light, and 0 shows the scene as lit. Settings left out keep their current values. See docs/auto-exposure.md.")]
	public Task<string> SetExposure(
		[Description("Adapt the exposure to the scene's brightness; off shows the scene at the compensation.")] bool? automatic = null,
		[Description("Stops added to the exposure; positive brightens. With automatic off, the exposure itself.")] float? compensation = null,
		[Description("The darkest automatic exposure in stops, such as -4 to darken a bright scene by at most four stops.")] float? minExposure = null,
		[Description("The brightest automatic exposure in stops, such as 4 to brighten a dark scene by at most four stops.")] float? maxExposure = null,
		[Description("Seconds the exposure takes to settle after the scene gets brighter.")] float? adaptToBrightTime = null,
		[Description("Seconds the exposure takes to settle after the scene gets darker.")] float? adaptToDarkTime = null,
		[Description("Fraction of the darkest pixels the meter leaves out.")] float? ignoreDarkest = null,
		[Description("Fraction of the brightest pixels the meter leaves out.")] float? ignoreBrightest = null,
		CancellationToken cancellationToken = default) =>
		_controller.SetExposureAsync(
			new ExposureOverrides(
				automatic,
				compensation,
				minExposure,
				maxExposure,
				adaptToBrightTime,
				adaptToDarkTime,
				ignoreDarkest,
				ignoreBrightest),
			cancellationToken);

	[McpServerTool(Name = "get_exposure_state"), Description("Read the primary view's exposure back from the GPU (linear exposure, and the adapted and metered exposure in stops) and list the render volumes affecting the camera it renders from, with their weights and the visual settings they resolve to. Waits a few render frames for the readback.")]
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
