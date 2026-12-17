using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using WolfEngine.Rendering;
using WolfEngine.Rendering.UI;
using WolfEngine.ECS;
using WolfEngine.Gameplay;
using WolfEngine.Physics;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class EditorGameplayServicesTests
{
	[Test]
	public void SameGeneration_KeepsServicesAcrossSceneLoads()
	{
		using var engine = new ServiceCollection().BuildServiceProvider();
		var services = new EditorGameplayServices(engine);
		var module = new Module();

		var firstScene = services.Acquire(module, 1).GetRequiredService<SessionState>();
		var secondScene = services.Acquire(module, 1).GetRequiredService<SessionState>();

		Assert.That(secondScene, Is.SameAs(firstScene));
		Assert.That(firstScene.IsDisposed, Is.False);
		Assert.That(module.ConfigureCount, Is.EqualTo(1));

		services.Release();
	}

	[Test]
	public void Release_DisposesServicesWhenPlayStops()
	{
		using var engine = new ServiceCollection().BuildServiceProvider();
		var services = new EditorGameplayServices(engine);
		var module = new Module();
		var state = services.Acquire(module, 1).GetRequiredService<SessionState>();

		services.Release();

		Assert.That(state.IsDisposed, Is.True);
		Assert.That(services.IsActive, Is.False);

		var nextPlay = services.Acquire(module, 1).GetRequiredService<SessionState>();
		Assert.That(nextPlay, Is.Not.SameAs(state), "the next Play session starts with new services");
		services.Release();
	}

	[Test]
	public void NewGeneration_DisposesServicesOfReloadedAssembly()
	{
		using var engine = new ServiceCollection().BuildServiceProvider();
		var services = new EditorGameplayServices(engine);
		var oldModule = new Module();
		var newModule = new Module();
		var oldState = services.Acquire(oldModule, 1).GetRequiredService<SessionState>();

		var newState = services.Acquire(newModule, 2).GetRequiredService<SessionState>();

		Assert.That(oldState.IsDisposed, Is.True);
		Assert.That(newState.IsDisposed, Is.False);
		services.Release();
		Assert.That(newState.IsDisposed, Is.True);
	}

	[Test]
	public void EditorServices_CanAllBeConstructed()
	{
		var engineServices = new ServiceCollection();
		EditorApplication.AddEditorServices(engineServices, TestContext.CurrentContext.TestDirectory);
		AddStandInRendererOnUnsupportedPlatforms(engineServices);

		// Dependency injection only uses public constructors, so a type whose constructor became internal can no longer
		// be built. Validating on build checks every registration's constructor without starting the editor.
		var options = new ServiceProviderOptions
		{
			ValidateOnBuild = true
		};

		Assert.DoesNotThrow(() =>
		{
			using var provider = engineServices.BuildServiceProvider(options);
		});
	}

	/// <summary>
	/// The engine registers its renderer only on platforms it renders on (Direct3D 12 on Windows, Metal on Apple
	/// platforms). Elsewhere, such as a Linux build machine, stand-ins take the renderer's place so the rest of the
	/// editor's services are still checked.
	/// </summary>
	private static void AddStandInRendererOnUnsupportedPlatforms(IServiceCollection services)
	{
		if (services.Any(descriptor => descriptor.ServiceType == typeof(IRenderer))) return;

		services.AddSingleton(Substitute.For<IRenderer>());
		services.AddSingleton(Substitute.For<IDrawRecordEncoder>());
		services.AddSingleton(Substitute.For<IGpuDrawDiagnosticsSampler>());
		services.AddSingleton(Substitute.For<IImGuiRenderer>());
		services.AddSingleton<IRenderPipeline, RenderPipeline>();
	}

	[Test]
	public void Gameplay_ResolvesTheEditorsPhysicsServices()
	{
		var engineServices = new ServiceCollection();
		Program.ConfigureServices(engineServices);
		using var engine = engineServices.BuildServiceProvider();

		using var gameplay = GameplayServices.Create(new Module(), engine);

		Assert.Multiple(() =>
		{
			Assert.That(
				gameplay.Provider.GetRequiredService<IPhysicsQueries>(),
				Is.SameAs(engine.GetRequiredService<IPhysicsQueries>()));
			Assert.That(
				gameplay.Provider.GetRequiredService<IPhysicsSensors>(),
				Is.SameAs(engine.GetRequiredService<IPhysicsSensors>()));
			Assert.That(
				gameplay.Provider.GetRequiredService<ICharacterControllerService>(),
				Is.SameAs(engine.GetRequiredService<ICharacterControllerService>()));
		});
	}

	private sealed class SessionState : IDisposable
	{
		public bool IsDisposed { get; private set; }

		public void Dispose()
		{
			IsDisposed = true;
		}
	}

	private sealed class Module : IGameplayModule
	{
		public int ConfigureCount { get; private set; }

		public void ConfigureServices(IServiceCollection services)
		{
			ConfigureCount++;
			services.AddSingleton<SessionState>();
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
}
