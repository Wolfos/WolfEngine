using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Physics;

/// <summary>Which parts of a <see cref="CharacterController"/>'s capsule touched something during its last move.</summary>
[Flags]
public enum CharacterCollisionFlags
{
	None = 0,

	/// <summary>The capsule's side touched something, such as a wall.</summary>
	Sides = 1,

	/// <summary>The top of the capsule touched something, such as a ceiling.</summary>
	Above = 2,

	/// <summary>The bottom of the capsule touched or stood on something.</summary>
	Below = 4
}

/// <summary>What a <see cref="CharacterController"/> stood on after its last move.</summary>
public enum CharacterGroundState
{
	/// <summary>Touching nothing below.</summary>
	InAir,

	/// <summary>Standing on ground no steeper than <see cref="CharacterController.SlopeLimit"/>.</summary>
	OnGround,

	/// <summary>Touching ground steeper than <see cref="CharacterController.SlopeLimit"/>, which it slides down under gravity.</summary>
	OnSteepGround,

	/// <summary>Touching something below that cannot hold it, such as the edge of a ledge.</summary>
	NotSupported
}

/// <summary>
/// A kinematic capsule that walks through the world without passing through colliders. It climbs
/// steps up to <see cref="StepOffset"/>, cannot walk up slopes steeper than
/// <see cref="SlopeLimit"/>, slides along walls, pushes dynamic bodies, and is pushed by dynamic bodies that move into it.
/// </summary>
/// <remarks>
/// <para>
/// Move it with <see cref="ICharacterControllerService.Move"/> or <see cref="ICharacterControllerService.SimpleMove"/>. It is
/// not simulated: it applies no gravity of its own, so gameplay adds gravity to the motion it passes to
/// <c>Move</c>. The results of the last move are on this component: <see cref="IsGrounded"/>,
/// <see cref="CollisionFlags"/>, <see cref="GroundNormal"/> and <see cref="Velocity"/>.
/// </para>
/// <para>
/// The capsule stands upright whatever the entity's rotation. Its size scales with the entity's world scale the way a
/// <see cref="CapsuleCollider"/>'s does. Setting the entity's transform teleports the character to it on its next move.
/// The entity's <see cref="CollisionFilter"/> sets the layer the character is on and the layers it collides with.
/// Don't add another collider to the same entity: the controller is the character's collider, and raycasts and
/// overlaps report the character's entity when they hit it.
/// </para>
/// <para>
/// Placed foliage only has collision near a <see cref="PhysicsObserver"/>. Give the player and every NPC that is active
/// near the player a <see cref="PhysicsObserver"/> on the same entity, or the character walks through trees; idle or far
/// away NPCs can go without one, which keeps the number of foliage bodies down.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// // In a gameplay system that received ICharacterControllerService through dependency injection:
/// ref var controller = ref world.GetComponent&lt;CharacterController&gt;(player);
/// if (controller.IsGrounded &amp;&amp; _verticalSpeed &lt; 0.0f)
/// {
/// 	_verticalSpeed = 0.0f;
/// }
///
/// _verticalSpeed += -9.81f * deltaTime;
/// var motion = (walkDirection * walkSpeed + new Vector3(0.0f, _verticalSpeed, 0.0f)) * deltaTime;
/// _characterControllers.Move(world, player, motion, deltaTime);
/// </code>
/// </example>
public struct CharacterController : IEntityComponent
{
	/// <summary>The capsule's full height in meters, from the bottom of its lower cap to the top of its upper cap.</summary>
	[Unit("m")]
	public float Height;

	/// <summary>The capsule's radius in meters.</summary>
	[Unit("m")]
	public float Radius;

	/// <summary>The capsule's center relative to the entity, in the entity's space. The default stands it on the entity's origin.</summary>
	[Unit("m")]
	public Vector3 Center;

	/// <summary>The tallest step, in meters, the character climbs without jumping. It also keeps the character on the ground when walking down steps or slopes no taller than this.</summary>
	[Unit("m")]
	public float StepOffset;

	/// <summary>The steepest slope, in degrees from horizontal, the character can walk up and stand on.</summary>
	[Unit("°")]
	public float SlopeLimit;

	/// <summary>The gap, in meters, the character keeps between its capsule and other colliders.</summary>
	[Unit("m")]
	public float SkinWidth;

	/// <summary>The character's mass in kilograms, which sets how hard it presses on dynamic bodies it stands on.</summary>
	[Unit("kg")]
	public float Mass;

	/// <summary>The most force, in newtons, the character pushes dynamic bodies with.</summary>
	[Unit("N")]
	public float PushStrength;

	/// <summary>
	/// Whether the character keeps to the ground when walking down steps and slopes, within <see cref="StepOffset"/>.
	/// Moving upward, as in a jump, is never held down.
	/// </summary>
	public bool SnapToGround;

	/// <summary>Whether the character stood on walkable ground after its last move: <see cref="GroundState"/> is <see cref="CharacterGroundState.OnGround"/>.</summary>
	[NotSerialized]
	[HideFromEditor]
	public bool IsGrounded { readonly get; internal set; }

	/// <summary>What the character stood on after its last move.</summary>
	[NotSerialized]
	[HideFromEditor]
	public CharacterGroundState GroundState { readonly get; internal set; }

	/// <summary>The normal of the ground under the character after its last move, or up when it is in the air.</summary>
	[NotSerialized]
	[HideFromEditor]
	public Vector3 GroundNormal { readonly get; internal set; }

	/// <summary>The entity the character stood on after its last move, or an invalid entity.</summary>
	[NotSerialized]
	[HideFromEditor]
	public Entity GroundEntity { readonly get; internal set; }

	/// <summary>Which parts of the capsule touched something during the last move.</summary>
	[NotSerialized]
	[HideFromEditor]
	public CharacterCollisionFlags CollisionFlags { readonly get; internal set; }

	/// <summary>How fast the character actually moved during its last move, in meters per second, after collisions.</summary>
	[NotSerialized]
	[HideFromEditor]
	public Vector3 Velocity { readonly get; internal set; }

	/// <summary>
	/// The vertical speed <see cref="ICharacterControllerService.SimpleMove"/> has built up from gravity, in meters per
	/// second. It resets when the character lands.
	/// </summary>
	[NotSerialized]
	[HideFromEditor]
	public float SimpleMoveFallSpeed { readonly get; internal set; }

	public void ApplyDefaultValues(World world, Entity entity)
	{
		Height = 2.0f;
		Radius = 0.5f;
		Center = new Vector3(0.0f, 1.0f, 0.0f);
		StepOffset = 0.3f;
		SlopeLimit = 45.0f;
		SkinWidth = 0.02f;
		Mass = 70.0f;
		PushStrength = 100.0f;
		SnapToGround = true;
		GroundNormal = Vector3.UnitY;
	}

	public static CharacterController CreateDefault()
	{
		var controller = new CharacterController();
		controller.ApplyDefaultValues(null!, new Entity());
		return controller;
	}
}
