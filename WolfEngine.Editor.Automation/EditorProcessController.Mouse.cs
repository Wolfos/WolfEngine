using System.Numerics;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<AutomationMouseInputResult> MoveMouseAsync(Vector2 delta, float durationSeconds, CancellationToken cancellationToken) =>
		GetRunningEditor().MoveMouseAsync(delta, durationSeconds, cancellationToken);

	public Task<AutomationMouseInputResult> ScrollMouseAsync(Vector2 scroll, float durationSeconds, CancellationToken cancellationToken) =>
		GetRunningEditor().ScrollMouseAsync(scroll, durationSeconds, cancellationToken);

	public Task<AutomationGameplayCameraResult> GetGameplayCameraAsync(CancellationToken cancellationToken) =>
		GetRunningEditor().GetGameplayCameraAsync(cancellationToken);
}
