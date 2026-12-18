using System.Numerics;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<AutomationAudioSourceResult> PlayAudioSourceAsync(
		string clipPath,
		Vector3 position,
		Guid? entityId,
		bool loop,
		float volume,
		float minDistance,
		float maxDistance,
		string falloff,
		float spatialBlend,
		string bus,
		CancellationToken cancellationToken) =>
		GetRunningEditor().PlayAudioSourceAsync(
			clipPath,
			position,
			entityId,
			loop,
			volume,
			minDistance,
			maxDistance,
			falloff,
			spatialBlend,
			bus,
			cancellationToken);

	public Task<AutomationAudioListenerResult> PlaceAudioListenerAsync(
		Vector3 position,
		Vector3 target,
		CancellationToken cancellationToken) =>
		GetRunningEditor().PlaceAudioListenerAsync(position, target, cancellationToken);

	public Task<AutomationAudioStateResult> GetAudioStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetAudioStateAsync(cancellationToken);
}
