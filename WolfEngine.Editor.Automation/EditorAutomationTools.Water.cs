using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "set_water_ocean"), Description("Make an entity of the active scene an ocean in memory, without saving: a WaterBody of kind Ocean with a Water material and Gerstner waves, its entity moved to the sea level. Without an entity id a new 'Ocean' entity is made. Returns the entity id and the waves built. See docs/water.md.")]
	public Task<AutomationWaterOceanResult> SetWaterOcean(
		[Description("Project-relative path of a Water material, such as 'Assets/Water/Ocean.mat.json'.")] string materialPath,
		[Description("Sea level: the world height of the calm sea, in metres.")] float seaLevel,
		[Description("The most the waves raise or lower the surface, in metres; 0 is a calm sea.")] float waveHeight = 0.5f,
		[Description("Length of the longest wave, in metres.")] float wavelength = 24.0f,
		[Description("Which way the waves travel, in degrees: 0 toward +Z, 90 toward +X.")] float directionDegrees = 0.0f,
		[Description("How far the waves' directions fan out either side, in degrees.")] float directionSpreadDegrees = 35.0f,
		[Description("Crest sharpness from 0, round, to 1, as sharp as the waves allow.")] float choppiness = 0.7f,
		[Description("Persistent id of an entity to make the ocean; omit to make a new one.")] string? entityId = null,
		CancellationToken cancellationToken = default) =>
		_controller.SetWaterOceanAsync(
			string.IsNullOrWhiteSpace(entityId) ? null : Guid.Parse(entityId),
			materialPath,
			seaLevel,
			new WaterOceanSettings
			{
				WaveHeight = waveHeight,
				Wavelength = wavelength,
				DirectionDegrees = directionDegrees,
				DirectionSpreadDegrees = directionSpreadDegrees,
				Choppiness = choppiness
			},
			cancellationToken);

	[McpServerTool(Name = "sample_water"), Description("Ask the engine's IWaterQueries for the water at a point of the active scene (Play mode's while it runs): surface height, the point's depth below it, normal, river flow and whether it is the ocean, at the world's water clock or a given time. Compare with a capture by holding the clock with set_water_time.")]
	public Task<AutomationWaterSampleResult> SampleWater(
		[Description("World X.")] float x,
		[Description("World Y of the point, for its depth below the surface.")] float y,
		[Description("World Z.")] float z,
		[Description("Water clock time in seconds; omit for the world's current time.")] double? timeSeconds = null,
		CancellationToken cancellationToken = default) =>
		_controller.SampleWaterAsync(new(x, y, z), timeSeconds, cancellationToken);

	[McpServerTool(Name = "set_water_time"), Description("Set the active scene's water clock, which the ocean's waves are drawn at. With hold the clock stays there, so the waves stand still for captures and sample_water answers for the captured surface; set it again without hold to let it run.")]
	public Task<string> SetWaterTime(
		[Description("Water clock time in seconds.")] double timeSeconds,
		[Description("Keep the clock at this time until set again.")] bool hold = true,
		CancellationToken cancellationToken = default) =>
		_controller.SetWaterTimeAsync(timeSeconds, hold, cancellationToken);
}
