namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<AutomationInputHoldResult> HoldInputAsync(
		IReadOnlyList<string> bindings,
		IReadOnlyList<string> taps,
		float seconds,
		string? entity,
		float sampleInterval,
		CancellationToken cancellationToken) =>
		GetRunningEditor().HoldInputAsync(bindings, taps, seconds, entity, sampleInterval, cancellationToken);

	public Task<AutomationEntityMotionSample> GetEntityMotionAsync(string entity, CancellationToken cancellationToken) =>
		GetRunningEditor().GetEntityMotionAsync(entity, cancellationToken);
}
