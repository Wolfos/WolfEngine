using WolfEngine.ECS;

namespace WolfEngine.Animation;

/// <summary>
/// Animation operations gameplay calls on a world. Graph parameters, curves and markers are read and written on
/// <see cref="Animator.Instance"/>; this covers what needs the engine's animation code. The engine registers an
/// implementation, and a gameplay module can register its own in its place.
/// </summary>
public interface IAnimationService
{
	/// <summary>
	/// Places a socket at its bone right away. A socket otherwise follows its bone when the animator is next evaluated,
	/// so one gameplay adds after that would be at its parent for a frame, along with whatever it holds. Call it after
	/// adding an <see cref="ExposedBone"/>.
	/// </summary>
	/// <param name="world">The world the socket and its animator are in.</param>
	/// <param name="socket">The entity with the <see cref="ExposedBone"/>, parented to its animator's entity.</param>
	/// <returns>False when the entity has no <see cref="ExposedBone"/>, or its animator can't play or lacks the bone.</returns>
	bool PlaceSocket(World world, Entity socket);
}

/// <summary>The engine's <see cref="IAnimationService"/>.</summary>
internal sealed class AnimationService : IAnimationService
{
	public bool PlaceSocket(World world, Entity socket)
	{
		return AnimationSystem.PlaceSocket(world, socket);
	}
}
