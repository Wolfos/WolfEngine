using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "hold_input"), Description("In a running Play-mode scene, hold input bindings down for a time in real time, as a player would, tapping others at set times, and follow an entity every frame meanwhile; everything pressed is released at the end. Returns the entity's start and end, distance across the ground, steady and top horizontal speed, height range, each time it left the ground (rise, drop and air time, from its character controller), every change of its animator's states with its time, and samples. Use it to measure walk, sprint and jump against expected values, or to check an animation's state flow.")]
	public Task<AutomationInputHoldResult> HoldInput(
		[Description("InputActionBinding names held for the whole time, such as KeyW and KeyLeftShift. May be empty.")] string[]? bindings = null,
		[Description("Real seconds to hold, at most 120.")] float seconds = 2.0f,
		[Description("Bindings pressed for one frame at a time into the hold, as binding@seconds, such as KeySpace@1.0 or KeyG@1.5.")] string[]? taps = null,
		[Description("Persistent id or name of the Play-mode entity to follow, such as an instantiated player's root. Omit to follow nothing.")] string? entity = null,
		[Description("Seconds between returned samples; every frame is measured for the summary whatever this is.")] float sampleInterval = 0.1f,
		CancellationToken cancellationToken = default) =>
		_controller.HoldInputAsync(bindings ?? [], taps ?? [], seconds, entity, sampleInterval, cancellationToken);

	[McpServerTool(Name = "get_entity_motion"), Description("Where a Play-mode entity is and how it moves now: world position, its character controller's velocity and ground state, and its animator's current states.")]
	public Task<AutomationEntityMotionSample> GetEntityMotion(
		[Description("Persistent id or name of the Play-mode entity.")] string entity,
		CancellationToken cancellationToken = default) =>
		_controller.GetEntityMotionAsync(entity, cancellationToken);
}
