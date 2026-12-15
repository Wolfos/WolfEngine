namespace WolfEngine.Editor.Automation;

public sealed partial class EditorProcessController
{
	public Task<IReadOnlyList<AutomationLogEntry>> GetLogEntriesAsync(long afterSequence, int limit, CancellationToken cancellationToken) =>
		GetRunningEditor().GetLogEntriesAsync(afterSequence, limit, cancellationToken);
}
