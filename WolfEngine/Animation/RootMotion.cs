using System.Numerics;
using System.Text.Json.Serialization;
using WolfEngine.ECS;

namespace WolfEngine.Animation;

/// <summary>The names of the clip curves root motion is read from.</summary>
/// <remarks>
/// Velocities are in metres per second in the character's own frame, where +Z is the way it faces, and in the units of
/// the skeleton the clip was made for. The yaw rate is in degrees per second about +Y, positive turning +Z towards +X.
/// The Unity clip import writes them as step curves that hold each frame's average velocity until the next frame.
/// </remarks>
public static class RootMotionCurves
{
	public const string VelocityX = "RootMotion.VelocityX";
	public const string VelocityY = "RootMotion.VelocityY";
	public const string VelocityZ = "RootMotion.VelocityZ";
	public const string YawRate = "RootMotion.YawRate";

	/// <summary>
	/// A curve some clips carry that is 1 while gameplay should follow the clip's root motion and 0 otherwise, such as
	/// By Coin and Blade's attack clips. The engine does not read it; gameplay reads it with
	/// <see cref="CompiledAnimationGraph.TryGetCurve"/> to blend root motion with its own velocity.
	/// </summary>
	public const string Enabled = "RootMotion";
}

/// <summary>How far root motion moved and turned a character over one evaluation.</summary>
/// <param name="Translation">
/// Metres in the character's frame at the start of the evaluation, where +Z is the way it faces. Turning during the
/// evaluation is already accounted for.
/// </param>
/// <param name="Yaw">Radians about +Y; positive turns +Z towards +X.</param>
public readonly record struct RootMotionDelta(Vector3 Translation, float Yaw)
{
	/// <summary>The turn as a rotation about +Y.</summary>
	public Quaternion Rotation => Quaternion.CreateFromAxisAngle(Vector3.UnitY, Yaw);

	public bool IsZero => Translation == Vector3.Zero && Yaw == 0.0f;
}

public enum RootMotionMode
{
	/// <summary>
	/// The root-motion system moves and turns the entity: as <c>ICharacterControllerService.Move</c> moves it when it has
	/// a character controller, otherwise by its transform.
	/// </summary>
	Apply = 0,

	/// <summary>The system only fills in <see cref="RootMotion.Delta"/>; gameplay moves the entity.</summary>
	Manual = 1
}

/// <summary>
/// Moves an entity by the root motion of an <see cref="Animator"/>: the one on the same entity, or else the first one
/// below it in the hierarchy.
/// </summary>
/// <remarks>
/// <para>
/// Put it on the entity that should move, normally the character's root, which carries its character controller. Root
/// motion is in that entity's own frame, so it moves the way the entity faces, and in its units, so the entity's scale
/// scales it. Clips played through a humanoid retarget are scaled by <see cref="CompiledAnimationGraph.RootMotionScale"/>.
/// </para>
/// <para>
/// The animator it reads is evaluated every frame, even while it is off screen, so a character keeps moving where the
/// camera can't see it.
/// </para>
/// </remarks>
public struct RootMotion : IEntityComponent
{
	public RootMotionMode Mode;

	/// <summary>
	/// The root motion taken from the animator this frame, scaled for retargeting but not yet by the entity's transform;
	/// zero when the animator did not evaluate. <see cref="ToWorld"/> turns it into a world-space displacement.
	/// </summary>
	[JsonIgnore] public RootMotionDelta Delta { get; internal set; }

	/// <summary>The animator entity found last, checked again every frame.</summary>
	[JsonIgnore] internal Entity AnimatorEntity;

	/// <summary>The evaluation of <see cref="AppliedInstance"/> whose motion was taken last, so a pose is never applied twice.</summary>
	[JsonIgnore] internal uint AppliedEvaluation;

	[JsonIgnore] internal AnimationGraphInstance? AppliedInstance;

	/// <summary>
	/// The world-space displacement <paramref name="delta"/> moves <paramref name="entity"/> by: its translation turned
	/// and scaled by the entity's world transform.
	/// </summary>
	internal static Vector3 ToWorld(World world, Entity entity, in RootMotionDelta delta)
	{
		ArgumentNullException.ThrowIfNull(world);

		if (world.TryGetCurrentWorldMatrix(entity, out var worldMatrix) == false)
		{
			return delta.Translation;
		}

		return Vector3.TransformNormal(delta.Translation, worldMatrix);
	}

	/// <summary>
	/// Finds the animator <paramref name="entity"/> takes root motion from: its own, or else the first below it, depth
	/// first. The result is cached on the component and checked again on later calls.
	/// </summary>
	internal static bool TryResolveAnimator(World world, Entity entity, ref RootMotion rootMotion, out Entity animatorEntity)
	{
		animatorEntity = rootMotion.AnimatorEntity;
		if (IsOwnAnimator(world, entity, animatorEntity))
		{
			return true;
		}

		animatorEntity = FindAnimator(world, entity);
		rootMotion.AnimatorEntity = animatorEntity;
		rootMotion.AppliedInstance = null;

		return animatorEntity.IsValid;
	}

	private static bool IsOwnAnimator(World world, Entity entity, Entity animatorEntity)
	{
		if (animatorEntity.IsValid == false ||
		    world.IsAlive(animatorEntity) == false ||
		    world.HasComponent<Animator>(animatorEntity) == false)
		{
			return false;
		}

		// The cached animator still counts only while it is this entity or one below it.
		var current = animatorEntity;
		while (current != entity)
		{
			if (world.HasComponent<Parent>(current) == false)
			{
				return false;
			}

			current = world.GetComponent<Parent>(current).Value;
			if (current.IsValid == false)
			{
				return false;
			}
		}

		return true;
	}

	private static Entity FindAnimator(World world, Entity entity)
	{
		if (world.HasComponent<Animator>(entity))
		{
			return entity;
		}

		if (world.HasComponent<Children>(entity) == false)
		{
			return default;
		}

		var child = world.GetComponent<Children>(entity).First;
		while (child.IsValid)
		{
			var found = FindAnimator(world, child);
			if (found.IsValid)
			{
				return found;
			}

			child = world.HasComponent<Sibling>(child) ? world.GetComponent<Sibling>(child).Next : default;
		}

		return default;
	}
}
