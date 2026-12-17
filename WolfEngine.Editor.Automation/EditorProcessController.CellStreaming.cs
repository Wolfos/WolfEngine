using System.Numerics;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<CellStreamingStateResult> GetCellStreamingStateAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetCellStreamingStateAsync(cancellationToken);

	public Task<CellStreamingTeleportResult> TeleportStreamingSourceAsync(Vector3 destination, CancellationToken cancellationToken) =>
		GetRunningEditor().TeleportStreamingSourceAsync(destination, cancellationToken);
}
