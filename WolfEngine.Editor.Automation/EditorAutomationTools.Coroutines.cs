using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "start_coroutine_probe"), Description("Start a coroutine on the Play-mode world that repeats one wait (NextFrame, Delay, DelayRealtime or NextPhysicsUpdate) and counts each completion. Read its ticks, and whether it was cancelled and ran its finally block, with get_coroutine_state. Delay is game time and stops while a game pause reason is held; DelayRealtime does not.")]
	public Task<AutomationCoroutineProbeResult> StartCoroutineProbe(
		[Description("Name shown in the Coroutines window and exception reports.")] string name,
		[Description("NextFrame, Delay, DelayRealtime or NextPhysicsUpdate.")] string wait = "NextFrame",
		[Description("Seconds per Delay or DelayRealtime.")] float seconds = 0.5f,
		[Description("Persistent id of a Play-mode entity whose destruction cancels the coroutine; omit for none.")] string? ownerEntityId = null,
		CancellationToken cancellationToken = default) =>
		_controller.StartCoroutineProbeAsync(
			name,
			wait,
			seconds,
			string.IsNullOrWhiteSpace(ownerEntityId) ? null : Guid.Parse(ownerEntityId),
			cancellationToken);

	[McpServerTool(Name = "get_coroutine_state"), Description("The Play-mode world's running coroutines, as the Coroutines window lists them (name, owner, what each waits on, time left, running time), the world's coroutine game and real time and pause reasons, and every probe started with start_coroutine_probe, including ones whose world has gone.")]
	public Task<AutomationCoroutineStateResult> GetCoroutineState(CancellationToken cancellationToken = default) =>
		_controller.GetCoroutineStateAsync(cancellationToken);
}
