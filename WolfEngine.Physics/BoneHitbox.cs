using WolfEngine.ECS;

namespace WolfEngine.Physics;

/// <summary>
/// Makes a collider follow a skeleton bone as one of a character's hitboxes, for weapon and projectile queries.
/// </summary>
/// <remarks>
/// <para>
/// Put it on an entity with a <see cref="BoxCollider"/>, <see cref="SphereCollider"/> or <see cref="CapsuleCollider"/>
/// that follows a bone: an entity with an <see cref="Animation.ExposedBone"/>, or a child of one, which can offset and turn
/// the collider to fit the limb. <see cref="BoneHitboxSystem"/> gives the entity a kinematic sensor
/// <see cref="Rigidbody"/> if it has none, and after animation moves its body to the bone's new pose, so queries made
/// later in the frame hit the pose being rendered.
/// </para>
/// <para>
/// Being sensors, hitboxes don't push bodies or block characters, and every query reports them with
/// <see cref="PhysicsRaycastHit.IsSensor"/> set. Put them on their own <see cref="CollisionFilter"/> layer and pass that
/// layer in a query's mask to hit only hitboxes, or leave it out to hit only the world. Use
/// <see cref="TryGetCharacter"/> to find whose hitbox a query hit.
/// </para>
/// <para>
/// An animator that was culled for not being visible doesn't move its exposed bones, so its hitboxes keep their last pose
/// until it is visible again.
/// </para>
/// </remarks>
public struct BoneHitbox : IEntityComponent
{
	/// <summary>The character the hitbox belongs to, usually the entity with its <see cref="Animation.Animator"/> or <see cref="CharacterController"/>.</summary>
	public Entity Character;

	/// <summary>Finds the character a query hit on <paramref name="hitEntity"/> belongs to, when it is a hitbox.</summary>
	/// <returns>False when the entity is not a hitbox or names no character.</returns>
	public static bool TryGetCharacter(World world, Entity hitEntity, out Entity character)
	{
		ArgumentNullException.ThrowIfNull(world);
		character = default;

		if (world.IsAlive(hitEntity) == false || world.HasComponent<BoneHitbox>(hitEntity) == false)
		{
			return false;
		}

		character = world.GetComponent<BoneHitbox>(hitEntity).Character;
		return character.IsValid;
	}

	/// <summary>The rigidbody <see cref="BoneHitboxSystem"/> gives a hitbox that has none: kinematic, a sensor, and without gravity.</summary>
	internal static Rigidbody CreateRigidbody()
	{
		var rigidbody = Rigidbody.CreateDefault();
		rigidbody.BodyType = RigidbodyBodyType.Kinematic;
		rigidbody.IsSensor = true;
		rigidbody.GravityFactor = 0.0f;
		rigidbody.StartActivated = false;

		return rigidbody;
	}
}
