using Microsoft.Extensions.DependencyInjection;
using WolfEngine.ECS;
using WolfEngine.Gameplay;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class GameplayCoroutineTests
{
	[Test]
	public void ReplacingTheWorldCancelsItsCoroutinesBeforeOnUnloading()
	{
		var manager = new WorldManager();
		var events = new List<string>();
		var module = new Module(events);
		using var services = CreateServices();
		var coroutines = services.GetRequiredService<ICoroutineService>();
		var session = new GameplayWorldSession(manager, module, services, _ => { }, () => { });
		var first = new World(WorldTag.Game);
		session.Replace(first);

		Assert.That(coroutines.World, Is.SameAs(first));

		var handle = coroutines.Start("Ambush", async coroutine =>
		{
			try
			{
				await coroutine.Delay(30.0f);
			}
			finally
			{
				events.Add($"finally:{coroutine.World.Id}");
			}
		});
		manager.Update(0.1f, WorldTag.Game);
		var second = new World(WorldTag.Game);
		session.Replace(second);

		Assert.That(events, Is.EqualTo(new[] { $"finally:{first.Id}", $"unload:{first.Id}" }));
		Assert.That(handle.IsRunning, Is.False);
		Assert.That(coroutines.World, Is.SameAs(second));

		session.Stop();

		Assert.That(coroutines.World, Is.Null);
		Assert.Throws<InvalidOperationException>(() => coroutines.Start("Orphan", _ => Task.CompletedTask));
	}

	[Test]
	public void EngineServicesResolveOneCoroutineService()
	{
		var services = new ServiceCollection();
		global::WolfEngine.WolfEngine.ConfigureServices(services);
		using var provider = services.BuildServiceProvider();

		Assert.That(
			provider.GetRequiredService<ICoroutineService>(),
			Is.SameAs(provider.GetRequiredService<CoroutineService>()));
	}

	private static ServiceProvider CreateServices()
	{
		var services = new ServiceCollection();
		services.AddSingleton<CoroutineService>();
		services.AddSingleton<ICoroutineService>(provider => provider.GetRequiredService<CoroutineService>());

		return services.BuildServiceProvider();
	}

	private sealed class Module(List<string> events) : IGameplayModule
	{
		public void OnLoaded(World world)
		{
		}

		public void OnUnloading(World world)
		{
			events.Add($"unload:{world.Id}");
		}

		public void Update(float deltaTime, World world)
		{
		}

		public void PhysicsUpdate(float deltaTime, World world)
		{
		}
	}
}
