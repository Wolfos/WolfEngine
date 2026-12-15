namespace WolfEngine.Editor.Automation;

public sealed partial class EditorProcessController
{
	public Task<string> GetMemoryReportAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetMemoryReportAsync(cancellationToken);
}
