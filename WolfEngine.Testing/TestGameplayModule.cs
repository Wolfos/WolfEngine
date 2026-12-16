using Microsoft.Extensions.DependencyInjection;
using WolfEngine.ECS;
using WolfEngine.Gameplay;

namespace WolfEngine.Testing;

/// <summary>
/// The module a <see cref="GameplayTestHost"/> runs: the test's module, if it has one, with the test's own service
/// registrations added after the module's.
/// </summary>
internal sealed class TestGameplayModule(IGameplayModule? module, Action<IServiceCollection>? configureServices) : IGameplayModule
{
	public void ConfigureServices(IServiceCollection services)
	{
		module?.ConfigureServices(services);
		configureServices?.Invoke(services);
	}

	public IEnumerable<ISystem> CreateSystems(IServiceProvider serviceProvider)
	{
		if (module is null)
		{
			return Array.Empty<ISystem>();
		}

		return module.CreateSystems(serviceProvider);
	}

	public void OnLoaded(World world)
	{
		module?.OnLoaded(world);
	}

	public void OnUnloading(World world)
	{
		module?.OnUnloading(world);
	}

	public void PhysicsUpdate(float fixedDeltaTime, World world)
	{
		module?.PhysicsUpdate(fixedDeltaTime, world);
	}

	public void Update(float deltaTime, World world)
	{
		module?.Update(deltaTime, world);
	}
}
