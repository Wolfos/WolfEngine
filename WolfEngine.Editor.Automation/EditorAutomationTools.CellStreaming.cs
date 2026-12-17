using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "get_cell_streaming_state"), Description("Return the Play-mode scene's streamed cells: whether it streams, the streaming sources' positions, each cell that isn't unloaded with its stage and entity count, and the world's entity count. See docs/cell-streaming.md.")]
	public Task<CellStreamingStateResult> GetCellStreamingState(CancellationToken cancellationToken) =>
		_controller.GetCellStreamingStateAsync(cancellationToken);

	[McpServerTool(Name = "teleport_streaming_source"), Description("Move the Play-mode scene's first streaming source, usually the player, to a world position the way gameplay teleports: request the cells there, wait until they have loaded, then move. Returns how long the cells took.")]
	public Task<CellStreamingTeleportResult> TeleportStreamingSource(
		[Description("Destination X in world space.")] float x,
		[Description("Destination Y in world space.")] float y,
		[Description("Destination Z in world space.")] float z,
		CancellationToken cancellationToken) =>
		_controller.TeleportStreamingSourceAsync(new(x, y, z), cancellationToken);
}
