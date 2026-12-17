using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "place_character"), Description("Give an entity of the Play-mode scene a character controller, or make a new character, and put its feet at a point. It also gets a physics observer so placed foliage collides with it. Calling again replaces the previous automation character. Returns where it stands and what it stands on.")]
	public Task<AutomationCharacterResult> PlaceCharacter(
		[Description("Feet X in world space.")] float x,
		[Description("Feet Y in world space.")] float y,
		[Description("Feet Z in world space.")] float z,
		[Description("Persistent id of a Play-mode entity to make the character, such as an instantiated character model; omit to make a new entity.")] string? entityId = null,
		[Description("Capsule radius in metres.")] float radius = 0.4f,
		[Description("Capsule height in metres; the capsule stands on the entity's origin.")] float height = 1.8f,
		[Description("Tallest step climbed, in metres.")] float stepOffset = 0.3f,
		[Description("Steepest walkable slope, in degrees.")] float slopeLimit = 45.0f,
		CancellationToken cancellationToken = default) =>
		_controller.PlaceCharacterAsync(
			new(x, y, z),
			string.IsNullOrWhiteSpace(entityId) ? null : Guid.Parse(entityId),
			radius,
			height,
			stepOffset,
			slopeLimit,
			cancellationToken);

	[McpServerTool(Name = "walk_character"), Description("Walk the character from place_character at a horizontal velocity for a time, one ICharacterControllerService.Move per 1/60 s step with gravity, the way gameplay drives a character. The moves run at once against the scene as it stands. Returns start and end, horizontal distance against the unobstructed distance, the height range, how many moves hit something with the capsule's side, the share of moves on walkable ground, and samples along the way.")]
	public Task<AutomationCharacterWalkResult> WalkCharacter(
		[Description("Velocity X in metres per second.")] float velocityX,
		[Description("Velocity Z in metres per second.")] float velocityZ,
		[Description("How long to walk, in seconds (at most 120).")] float seconds = 2.0f,
		[Description("Upward speed to jump with at the start, in metres per second, when on the ground; 0 to walk.")] float jumpSpeed = 0.0f,
		[Description("Seconds between returned samples.")] float sampleInterval = 0.25f,
		CancellationToken cancellationToken = default) =>
		_controller.WalkCharacterAsync(new(velocityX, 0.0f, velocityZ), seconds, jumpSpeed, sampleInterval, cancellationToken);
}
