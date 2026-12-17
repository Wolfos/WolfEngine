using System.ComponentModel;
using ModelContextProtocol.Server;
using WolfEngine.Animation;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "play_root_motion_clip"), Description("In Play mode, make the animator on or below an entity play one slot of its clip set once, give the entity a RootMotion component, and let the game run for a time in real time. Root motion moves the entity through its CharacterController when it has one (see place_character), otherwise by its transform. Returns where it started and ended, how far it moved against the clip's baked travel (its root-motion curves integrated, scaled for retargeting and by the entity's transform), the turn against the baked turn, and samples along the way.")]
	public Task<AutomationRootMotionResult> PlayRootMotionClip(
		[Description("Persistent id of a Play-mode entity, such as an instantiated character prefab's root.")] string entityId,
		[Description("Slot of the animator's clip set to play, such as '1hswordcombo'.")] string clipSlot,
		[Description("True to only report the delta (RootMotionMode.Manual) rather than move the entity.")] bool manual = false,
		[Description("Real seconds to let the game run, at most 60; longer than the clip so it finishes.")] float seconds = 2.0f,
		CancellationToken cancellationToken = default) =>
		_controller.PlayRootMotionClipAsync(
			Guid.Parse(entityId),
			clipSlot,
			manual ? RootMotionMode.Manual : RootMotionMode.Apply,
			seconds,
			cancellationToken);
}
