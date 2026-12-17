using WolfEngine.Animation;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorProcessController
{
	public Task<AutomationAnimatorTraceResult> TraceAnimatorAsync(
		Guid entityId,
		float seconds,
		string? parameters,
		AnimatorCullingMode? culling,
		CancellationToken cancellationToken) =>
		GetRunningEditor().TraceAnimatorAsync(entityId, seconds, parameters, culling, cancellationToken);
}
