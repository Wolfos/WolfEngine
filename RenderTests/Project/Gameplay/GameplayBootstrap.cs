using WolfEngine.ECS;
using WolfEngine.Gameplay;

namespace RenderTests;

public static class GameplayEntrypoint
{
	public static IGameplayModule? CreateModule() => new GameplayModule();
}

public sealed class GameplayModule : IGameplayModule
{
	public IEnumerable<ISystem> CreateSystems(IServiceProvider serviceProvider)
	{
		yield break;
	}

	public void OnLoaded(World world) { }
	public void OnUnloading(World world) { }
	public void PhysicsUpdate(float fixedDeltaTime, World world) { }
	public void Update(float deltaTime, World world) { }
}
