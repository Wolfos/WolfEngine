using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "get_memory_report"), Description("Run a full garbage collection, then report the managed heap and, on Metal, GPU memory; on Direct3D 12, the acceleration-structure memory and how much compaction saved. GPU memory is broken down by owner when the host started with WOLF_GPU_MEMORY_CENSUS=1.")]
	public Task<string> GetMemoryReport(CancellationToken cancellationToken) =>
		_controller.GetMemoryReportAsync(cancellationToken);
}
