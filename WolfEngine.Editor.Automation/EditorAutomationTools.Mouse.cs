using System.ComponentModel;
using System.Numerics;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "move_mouse"), Description("Move the mouse by a total delta in Play mode, through the gameplay input system's MouseDelta binding, in the pixels the platform reports (SDL points on macOS). With a duration the delta is spread evenly over that much real time, about one share per 1/60 s, the way a hand drags; 0 sends it at once. Returns when the last share is sent.")]
	public Task<AutomationMouseInputResult> MoveMouse(
		[Description("Total horizontal motion; positive moves right.")] float deltaX,
		[Description("Total vertical motion; positive moves down, as the platform reports it.")] float deltaY,
		[Description("Real seconds to spread the motion over, 0 to 60.")] float durationSeconds = 0.0f,
		CancellationToken cancellationToken = default) =>
		_controller.MoveMouseAsync(new Vector2(deltaX, deltaY), durationSeconds, cancellationToken);

	[McpServerTool(Name = "scroll_mouse"), Description("Turn the mouse wheel in Play mode, through the gameplay input system's MouseScroll binding, in notches (positive Y scrolls up, away from the user). With a duration the amount is spread evenly over that much real time. Returns when the last share is sent.")]
	public Task<AutomationMouseInputResult> ScrollMouse(
		[Description("Total vertical scroll in notches; positive scrolls up.")] float y,
		[Description("Total horizontal scroll in notches.")] float x = 0.0f,
		[Description("Real seconds to spread the scroll over, 0 to 60.")] float durationSeconds = 0.0f,
		CancellationToken cancellationToken = default) =>
		_controller.ScrollMouseAsync(new Vector2(x, y), durationSeconds, cancellationToken);

	[McpServerTool(Name = "get_gameplay_camera"), Description("Read the camera the Play-mode game renders from (its first enabled Camera): name, persistent id, world position, forward, yaw and pitch in degrees (yaw from +Z towards +X, pitch positive looking down), field of view and clip planes. Also reports the gameplay cursor lock: whether gameplay asked for it, whether the editor allows it (Play mode running and not released with Escape), and whether it is in effect.")]
	public Task<AutomationGameplayCameraResult> GetGameplayCamera(CancellationToken cancellationToken = default) =>
		_controller.GetGameplayCameraAsync(cancellationToken);
}
