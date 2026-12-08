using WolfEngine.Rendering;

namespace WolfEngine.Editor.Automation;

/// <summary>Where the editor's memory goes.</summary>
public sealed partial class EditorRemoteAutomationController
{
	public Task<string> GetMemoryReportAsync(CancellationToken cancellationToken) =>
		Enqueue(() => EngineMemoryReport.Format(_renderer), cancellationToken);
}
