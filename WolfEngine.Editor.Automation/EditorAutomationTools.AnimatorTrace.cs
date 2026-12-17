using System.ComponentModel;
using ModelContextProtocol.Server;
using WolfEngine.Animation;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "trace_animator"), Description("In Play mode, set parameters on the animator on or below an entity, then follow it for a time in real time and return every evaluation in which one of its curves (other than root-motion velocity) changed or a marker fired: the animator's clock, whether visibility culled it, each state machine's current state, the curve values, and the markers with their weight and payload. Use it to check that an attack raises its gameplay curves, fires Hit with its payload and returns the curves to 0, or that a culled animator with culling 'UpdateGameplay' still does.")]
	public Task<AutomationAnimatorTraceResult> TraceAnimator(
		[Description("Persistent id of a Play-mode entity, such as an instantiated character prefab's root.")] string entityId,
		[Description("Real seconds to follow the animator, at most 60.")] float seconds = 2.0f,
		[Description("Parameters to set first, as name=value separated by ';', such as 'Attack=1;Speed=0'. A trigger is set with 1.")] string? parameters = null,
		[Description("Culling mode to give the animator first: AdvanceClock, UpdateGameplay or AlwaysAnimate. Omit to keep its own.")] string? culling = null,
		CancellationToken cancellationToken = default) =>
		_controller.TraceAnimatorAsync(
			Guid.Parse(entityId),
			seconds,
			parameters,
			culling is null ? null : Enum.Parse<AnimatorCullingMode>(culling, true),
			cancellationToken);
}
