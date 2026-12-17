namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<AutomationCoroutineProbeResult> StartCoroutineProbeAsync(
		string name,
		string wait,
		float seconds,
		Guid? ownerEntityId,
		CancellationToken cancellationToken) =>
		GetRunningEditor().StartCoroutineProbeAsync(name, wait, seconds, ownerEntityId, cancellationToken);

	public Task<AutomationCoroutineStateResult> GetCoroutineStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetCoroutineStateAsync(cancellationToken);
}
