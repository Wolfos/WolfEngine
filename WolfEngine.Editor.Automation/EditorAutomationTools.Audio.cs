using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "play_audio_source"), Description("Give an entity of the Play-mode scene an AudioSource playing a clip, or make a new entity for it at a point. The spatial audio system starts it on the next frame; read the mix with get_audio_state.")]
	public Task<AutomationAudioSourceResult> PlayAudioSource(
		[Description("Project-relative path of the audio clip's source file, such as Assets/Audio/Boost.wav.")] string clipPath,
		[Description("X of a new source entity, in world space.")] float x = 0.0f,
		[Description("Y of a new source entity, in world space.")] float y = 0.0f,
		[Description("Z of a new source entity, in world space.")] float z = 0.0f,
		[Description("Persistent id of a Play-mode entity to play from; omit to make a new entity at x, y, z.")] string? entityId = null,
		[Description("Loop the clip.")] bool loop = true,
		[Description("Source volume in decibels, from -80 (silent) to 12; 0 is the clip as authored.")] float volume = 0.0f,
		[Description("Distance in metres within which the source is at full volume.")] float minDistance = 1.0f,
		[Description("Distance in metres from which the source is silent.")] float maxDistance = 50.0f,
		[Description("InverseDistance, Linear or Curve.")] string falloff = "InverseDistance",
		[Description("From 0, plain 2D, to 1, fully positional.")] float spatialBlend = 1.0f,
		[Description("Sfx, Music or Ambient.")] string bus = "Sfx",
		CancellationToken cancellationToken = default) =>
		_controller.PlayAudioSourceAsync(
			clipPath,
			new(x, y, z),
			string.IsNullOrWhiteSpace(entityId) ? null : Guid.Parse(entityId),
			loop,
			volume,
			minDistance,
			maxDistance,
			falloff,
			spatialBlend,
			bus,
			cancellationToken);

	[McpServerTool(Name = "place_audio_listener"), Description("Put an AudioListener in the Play-mode scene at a point, facing a target, and disable the scene's other listeners, so sounds are heard from there. Calling again moves it.")]
	public Task<AutomationAudioListenerResult> PlaceAudioListener(
		[Description("Listener X in world space.")] float x,
		[Description("Listener Y in world space.")] float y,
		[Description("Listener Z in world space.")] float z,
		[Description("X of the point it faces.")] float targetX,
		[Description("Y of the point it faces.")] float targetY,
		[Description("Z of the point it faces.")] float targetZ,
		CancellationToken cancellationToken = default) =>
		_controller.PlaceAudioListenerAsync(new(x, y, z), new(targetX, targetY, targetZ), cancellationToken);

	[McpServerTool(Name = "get_audio_state"), Description("The Play-mode scene's audio listener and every AudioSource with the mix the audio thread last reported for it: distance, spatial gain, fade, effective volume, pan (-1 left to 1 right) and pitch, whether its voice plays or is paused, plus the audio clock and the game pause reasons.")]
	public Task<AutomationAudioStateResult> GetAudioState(CancellationToken cancellationToken = default) =>
		_controller.GetAudioStateAsync(cancellationToken);
}
