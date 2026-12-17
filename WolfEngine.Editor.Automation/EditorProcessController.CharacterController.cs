using System.Numerics;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<AutomationCharacterResult> PlaceCharacterAsync(
		Vector3 position,
		Guid? entityId,
		float radius,
		float height,
		float stepOffset,
		float slopeLimit,
		CancellationToken cancellationToken) =>
		GetRunningEditor().PlaceCharacterAsync(position, entityId, radius, height, stepOffset, slopeLimit, cancellationToken);

	public Task<AutomationCharacterWalkResult> WalkCharacterAsync(
		Vector3 velocity,
		float seconds,
		float jumpSpeed,
		float sampleInterval,
		CancellationToken cancellationToken) =>
		GetRunningEditor().WalkCharacterAsync(velocity, seconds, jumpSpeed, sampleInterval, cancellationToken);
}
