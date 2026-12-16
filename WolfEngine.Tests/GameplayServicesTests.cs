using Microsoft.Extensions.DependencyInjection;
using WolfEngine.ECS;
using WolfEngine.Gameplay;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class GameplayServicesTests
{
	[Test]
	public void ModuleService_SurvivesSceneReplacementAndIsInjectedIntoSystems()
	{
		var manager = new WorldManager();
		using var engine = CreateEngineServices();
		var module = new ServiceModule();
		using var gameplayServices = GameplayServices.Create(module, engine);
		var session = new GameplayWorldSession(manager, module, gameplayServices.Provider, _ => { }, () => { });

		session.Replace(new World(WorldTag.Game));
		session.Replace(new World(WorldTag.Game));
		session.Replace(new World(WorldTag.Game));

		Assert.That(module.ConfigureCount, Is.EqualTo(1));
		Assert.That(module.Systems, Has.Count.EqualTo(3));

		var inventory = module.Systems[0].Inventory;
		foreach (var system in module.Systems)
		{
			Assert.That(system.Inventory, Is.SameAs(inventory), "every scene's systems share the session's inventory");
			Assert.That(system.Clock, Is.SameAs(engine.GetRequiredService<EngineClock>()), "engine services are injected too");
		}

		Assert.That(inventory.Clock, Is.SameAs(engine.GetRequiredService<EngineClock>()), "gameplay services take engine services");
		Assert.That(inventory.IsDisposed, Is.False, "scene loads don't dispose gameplay services");

		session.Stop();
		Assert.That(inventory.IsDisposed, Is.False, "stopping the world alone doesn't end the session");

		gameplayServices.Dispose();
		Assert.That(inventory.IsDisposed, Is.True);
	}

	[Test]
	public void Dispose_DisposesCreatedServicesOnly()
	{
		using var engine = CreateEngineServices();
		var passedIn = new Inventory(new EngineClock());
		var module = new ConfiguredModule(services =>
		{
			services.AddSingleton<Inventory>();
			services.AddTransient<QuestLog>();
			services.AddSingleton(passedIn);
			services.AddSingleton<IShop>(provider => new Shop(provider.GetRequiredService<EngineClock>()));
		});
		var gameplayServices = GameplayServices.Create(module, engine);

		var inventory = gameplayServices.Provider.GetRequiredService<IEnumerable<Inventory>>().First();
		var questLog = gameplayServices.Provider.GetRequiredService<QuestLog>();
		var shop = (Shop)gameplayServices.Provider.GetRequiredService<IShop>();
		var clock = engine.GetRequiredService<EngineClock>();

		gameplayServices.Dispose();
		gameplayServices.Dispose();

		Assert.That(inventory.IsDisposed, Is.True);
		Assert.That(questLog.IsDisposed, Is.True);
		Assert.That(shop.IsDisposed, Is.True);
		Assert.That(shop.Clock, Is.SameAs(clock), "factories resolve engine services");
		Assert.That(passedIn.IsDisposed, Is.False, "instances the module passed in belong to the module");
		Assert.That(clock.IsDisposed, Is.False, "engine services belong to the engine");
	}

	[Test]
	public void Provider_PrefersModuleRegistrationAndCombinesLists()
	{
		var engineServices = new ServiceCollection();
		engineServices.AddSingleton<EngineClock>();
		engineServices.AddSingleton<IShop, EngineShop>();
		using var engine = engineServices.BuildServiceProvider();
		var module = new ConfiguredModule(services =>
		{
			services.AddSingleton<IShop, Shop>();
		});
		using var gameplayServices = GameplayServices.Create(module, engine);

		var provider = gameplayServices.Provider;

		Assert.That(provider.GetRequiredService<IShop>(), Is.TypeOf<Shop>());
		Assert.That(
			provider.GetRequiredService<IEnumerable<IShop>>().Select(shop => shop.GetType()),
			Is.EqualTo(new[] { typeof(EngineShop), typeof(Shop) }));
		Assert.That(provider.GetRequiredService<IServiceProvider>(), Is.SameAs(provider));
		Assert.That(provider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(EngineClock)), Is.True);
		Assert.That(provider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(IShop)), Is.True);
		Assert.That(provider.GetRequiredService<IServiceProviderIsService>().IsService(typeof(QuestLog)), Is.False);
	}

	[Test]
	public void ModuleWithoutServices_ResolvesEngineServices()
	{
		using var engine = CreateEngineServices();
		using var gameplayServices = GameplayServices.Create(new EmptyModule(), engine);

		Assert.That(
			gameplayServices.Provider.GetRequiredService<EngineClock>(),
			Is.SameAs(engine.GetRequiredService<EngineClock>()));
	}

	[Test]
	public void ScopedAndOpenGenericRegistrations_AreRefused()
	{
		using var engine = CreateEngineServices();
		var scoped = new ConfiguredModule(services =>
		{
			services.AddScoped<Inventory>();
		});
		var openGeneric = new ConfiguredModule(services =>
		{
			services.AddSingleton(typeof(List<>), typeof(List<>));
		});

		Assert.Throws<NotSupportedException>(() => GameplayServices.Create(scoped, engine));
		Assert.Throws<NotSupportedException>(() => GameplayServices.Create(openGeneric, engine));
	}

	[Test]
	public void KeyedService_TakesEngineServices()
	{
		using var engine = CreateEngineServices();
		var module = new ConfiguredModule(services =>
		{
			services.AddKeyedSingleton<IShop, Shop>("blacksmith");
		});
		using var gameplayServices = GameplayServices.Create(module, engine);

		var shop = (Shop)gameplayServices.Provider.GetRequiredKeyedService<IShop>("blacksmith");

		Assert.That(shop.Clock, Is.SameAs(engine.GetRequiredService<EngineClock>()));
	}

	[Test]
	public void EngineGameplayServices_ReachGameplayAndAModuleCanReplaceThem()
	{
		var engineServices = new ServiceCollection();
		global::WolfEngine.WolfEngine.ConfigureServices(engineServices);
		using var engine = engineServices.BuildServiceProvider();
		using var defaults = GameplayServices.Create(new EmptyModule(), engine);
		var replacing = new ConfiguredModule(services =>
		{
			services.AddSingleton<IPrefabService, PoolingPrefabs>();
		});
		using var replaced = GameplayServices.Create(replacing, engine);

		Assert.Multiple(() =>
		{
			Assert.That(defaults.Provider.GetRequiredService<IPrefabService>(), Is.TypeOf<PrefabService>());
			Assert.That(defaults.Provider.GetRequiredService<Animation.IAnimationService>(), Is.TypeOf<Animation.AnimationService>());
			Assert.That(defaults.Provider.GetService<Profiling.IFrameProfiler>(), Is.Not.Null);
			Assert.That(replaced.Provider.GetRequiredService<IPrefabService>(), Is.TypeOf<PoolingPrefabs>());
		});
	}

	private static ServiceProvider CreateEngineServices()
	{
		var services = new ServiceCollection();
		services.AddSingleton<EngineClock>();

		return services.BuildServiceProvider();
	}

	private sealed class PoolingPrefabs : IPrefabService
	{
		public Entity Instantiate(World world, AssetPipeline.AssetRef<Prefab> prefab)
		{
			throw new NotSupportedException();
		}

		public Entity Instantiate(
			World world,
			AssetPipeline.AssetRef<Prefab> prefab,
			System.Numerics.Vector3 position,
			System.Numerics.Quaternion rotation,
			Entity parent = default)
		{
			throw new NotSupportedException();
		}
	}

	private sealed class EngineClock : IDisposable
	{
		public bool IsDisposed { get; private set; }

		public void Dispose()
		{
			IsDisposed = true;
		}
	}

	private sealed class Inventory(EngineClock clock) : IDisposable
	{
		public EngineClock Clock { get; } = clock;

		public bool IsDisposed { get; private set; }

		public void Dispose()
		{
			IsDisposed = true;
		}
	}

	private sealed class QuestLog : IDisposable
	{
		public bool IsDisposed { get; private set; }

		public void Dispose()
		{
			IsDisposed = true;
		}
	}

	private interface IShop
	{
	}

	private sealed class Shop(EngineClock clock) : IShop, IDisposable
	{
		public EngineClock Clock { get; } = clock;

		public bool IsDisposed { get; private set; }

		public void Dispose()
		{
			IsDisposed = true;
		}
	}

	private sealed class EngineShop : IShop
	{
	}

	private sealed class InventorySystem(Inventory inventory, EngineClock clock) : ISystem
	{
		public Inventory Inventory { get; } = inventory;

		public EngineClock Clock { get; } = clock;
	}

	private sealed class ServiceModule : IGameplayModule
	{
		public int ConfigureCount { get; private set; }

		public List<InventorySystem> Systems { get; } = [];

		public void ConfigureServices(IServiceCollection services)
		{
			ConfigureCount++;
			services.AddSingleton<Inventory>();
		}

		public IEnumerable<ISystem> CreateSystems(IServiceProvider serviceProvider)
		{
			var system = ActivatorUtilities.CreateInstance<InventorySystem>(serviceProvider);
			Systems.Add(system);

			yield return system;
		}

		public void OnLoaded(World world)
		{
		}

		public void OnUnloading(World world)
		{
		}

		public void PhysicsUpdate(float fixedDeltaTime, World world)
		{
		}

		public void Update(float deltaTime, World world)
		{
		}
	}

	private sealed class ConfiguredModule(Action<IServiceCollection> configure) : IGameplayModule
	{
		public void ConfigureServices(IServiceCollection services)
		{
			configure(services);
		}

		public void OnLoaded(World world)
		{
		}

		public void OnUnloading(World world)
		{
		}

		public void PhysicsUpdate(float fixedDeltaTime, World world)
		{
		}

		public void Update(float deltaTime, World world)
		{
		}
	}

	private sealed class EmptyModule : IGameplayModule
	{
		public void OnLoaded(World world)
		{
		}

		public void OnUnloading(World world)
		{
		}

		public void PhysicsUpdate(float fixedDeltaTime, World world)
		{
		}

		public void Update(float deltaTime, World world)
		{
		}
	}
}
