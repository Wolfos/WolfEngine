using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Physics;

/// <summary>
/// The engine's <see cref="ICharacterControllerService"/>. It moves characters through the host's
/// <see cref="CharacterControllerSystem"/>, which finds each world's characters from the world.
/// </summary>
internal sealed class CharacterControllerService : ICharacterControllerService
{
	private readonly CharacterControllerSystem _characterControllers;

	public CharacterControllerService(CharacterControllerSystem characterControllers)
	{
		ArgumentNullException.ThrowIfNull(characterControllers);

		_characterControllers = characterControllers;
	}

	public CharacterCollisionFlags Move(World world, Entity entity, Vector3 motion, float deltaTime)
	{
		return _characterControllers.Move(world, entity, motion, deltaTime);
	}

	public bool SimpleMove(World world, Entity entity, Vector3 speed, float deltaTime)
	{
		return _characterControllers.SimpleMove(world, entity, speed, deltaTime);
	}
}
