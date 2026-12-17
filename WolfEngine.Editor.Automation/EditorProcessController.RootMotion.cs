using WolfEngine.Animation;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<AutomationRootMotionResult> PlayRootMotionClipAsync(
		Guid entityId,
		string clipSlot,
		RootMotionMode mode,
		float seconds,
		CancellationToken cancellationToken) =>
		GetRunningEditor().PlayRootMotionClipAsync(entityId, clipSlot, mode, seconds, cancellationToken);
}
