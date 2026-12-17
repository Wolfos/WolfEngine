using System.ComponentModel;
using ModelContextProtocol.Server;

namespace WolfEngine.Editor.Automation;

internal sealed partial class EditorAutomationTools
{
	[McpServerTool(Name = "set_physics_observer"), Description("Place one physics observer in the Play-mode scene, the way the player or an NPC carries one, so placed foliage within its radius gets collision bodies on the next physics steps. Calling again moves it; a radius of 0 removes it.")]
	public Task<PhysicsObserverResult> SetPhysicsObserver(
		[Description("Observer X in world space.")] float x,
		[Description("Observer Y in world space.")] float y,
		[Description("Observer Z in world space.")] float z,
		[Description("Horizontal distance in metres within which foliage gets collision; 0 removes the observer.")] float radius = 48.0f,
		CancellationToken cancellationToken = default) =>
		_controller.SetPhysicsObserverAsync(new(x, y, z), radius, cancellationToken);

	[McpServerTool(Name = "cast_capsule"), Description("Sweep an upright capsule through the colliders of the Play-mode scene, or of the authoring scene outside Play mode, the way a character controller tests a move. Returns the entity hit, the contact point and normal, and how far the capsule travelled, or no hit.")]
	public Task<PhysicsCapsuleCastResult> CastCapsule(
		[Description("Capsule centre X in world space.")] float x,
		[Description("Capsule centre Y in world space.")] float y,
		[Description("Capsule centre Z in world space.")] float z,
		[Description("Sweep direction X; the direction is normalised.")] float directionX,
		[Description("Sweep direction Y.")] float directionY,
		[Description("Sweep direction Z.")] float directionZ,
		[Description("How far to sweep, in metres.")] float maxDistance = 10.0f,
		[Description("Capsule radius in metres.")] float radius = 0.4f,
		[Description("Half the length of the capsule's cylinder, without the caps, in metres.")] float halfHeight = 0.5f,
		CancellationToken cancellationToken = default) =>
		_controller.CastCapsuleAsync(new(x, y, z), new(directionX, directionY, directionZ), maxDistance, radius, halfHeight, cancellationToken);

	[McpServerTool(Name = "get_foliage_collision_state"), Description("Return the Play-mode scene's physics observers and placed-foliage collision as of its last physics step: terrains with foliage, foliage cells with bodies, static bodies and collision shapes, and the active cells.")]
	public Task<FoliageCollisionStateResult> GetFoliageCollisionState(CancellationToken cancellationToken) =>
		_controller.GetFoliageCollisionStateAsync(cancellationToken);
}
