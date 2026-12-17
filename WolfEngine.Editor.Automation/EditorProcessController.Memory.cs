namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<string> GetMemoryReportAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetMemoryReportAsync(cancellationToken);
}
