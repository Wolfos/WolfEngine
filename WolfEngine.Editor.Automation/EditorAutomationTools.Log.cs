using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "get_log_entries"), Description("Read the editor's Log window: each entry's sequence, kind (Info, Warning or Error), message and details, such as a gameplay exception's stack trace. Pass the last sequence seen to read only newer entries.")]
	public Task<IReadOnlyList<AutomationLogEntry>> GetLogEntries(
		[Description("Only entries after this sequence; 0 for all of them.")] long afterSequence = 0,
		[Description("At most this many of the newest entries.")] int limit = 50,
		CancellationToken cancellationToken = default) =>
		_controller.GetLogEntriesAsync(afterSequence, limit, cancellationToken);
}
