using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Physics;

/// <summary>
/// Moves <see cref="CharacterController"/> entities through the physics world, the way Unity's
/// <c>CharacterController.Move</c> and <c>SimpleMove</c> do.
/// </summary>
/// <remarks>
/// <para>
/// Moves act at once: the entity is at its new position and the controller's <see cref="CharacterController.IsGrounded"/>,
/// <see cref="CharacterController.CollisionFlags"/> and <see cref="CharacterController.Velocity"/> are up to date when
/// they return. Call them from gameplay updates or physics updates, on the thread that runs the world's systems, and not
/// while a physics step runs.
/// </para>
/// <para>
/// The engine registers an implementation for gameplay: take this interface as a constructor parameter. A game can
/// replace it by registering its own in <c>IGameplayModule.ConfigureServices</c>. A character that gameplay does not move
/// in a physics step is still updated by the engine with no motion of its own, so dynamic bodies can push it.
/// </para>
/// </remarks>
/// <example>
/// <code>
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
public interface ICharacterControllerService
{
	/// <summary>
	/// Moves the character by <paramref name="motion"/>, in meters, sliding along what it collides with, climbing steps up
	/// to <see cref="CharacterController.StepOffset"/> and stopping at slopes steeper than
	/// <see cref="CharacterController.SlopeLimit"/>. Like Unity's <c>CharacterController.Move</c>, it adds no gravity.
	/// </summary>
	/// <param name="world">The world the character is in.</param>
	/// <param name="entity">An enabled entity with a <see cref="CharacterController"/>.</param>
	/// <param name="motion">The displacement to attempt this call, in world space.</param>
	/// <param name="deltaTime">
	/// The time the motion covers, in seconds: the frame or fixed step. It sets the speed the character pushes dynamic
	/// bodies with and moves at for <see cref="CharacterController.Velocity"/>; a value that is not positive uses 1/60.
	/// </param>
	/// <returns>
	/// Which parts of the capsule touched something, or <see cref="CharacterCollisionFlags.None"/> when the entity has no
	/// enabled controller.
	/// </returns>
	CharacterCollisionFlags Move(World world, Entity entity, Vector3 motion, float deltaTime);

	/// <summary>
	/// Moves the character horizontally at <paramref name="speed"/>, in meters per second, and lets it fall under the
	/// physics world's gravity, like Unity's <c>CharacterController.SimpleMove</c>. The vertical part of
	/// <paramref name="speed"/> is ignored.
	/// </summary>
	/// <remarks>
	/// The fall speed it builds up is kept in <see cref="CharacterController.SimpleMoveFallSpeed"/> and resets when the
	/// character lands.
	/// </remarks>
	/// <param name="world">The world the character is in.</param>
	/// <param name="entity">An enabled entity with a <see cref="CharacterController"/>.</param>
	/// <param name="speed">The horizontal velocity, in meters per second, in world space.</param>
	/// <param name="deltaTime">The time to move for, in seconds; a value that is not positive uses 1/60.</param>
	/// <returns>Whether the character stands on the ground afterwards. False when the entity has no enabled controller.</returns>
	bool SimpleMove(World world, Entity entity, Vector3 speed, float deltaTime);
}
