using System.Numerics;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.ConsoleCommands;
using WolfEngine.ECS;
using WolfEngine.Gameplay;
using WolfEngine.Input;
using WolfEngine.Logging;
using WolfEngine.Mathematics;
using WolfEngine.Navigation;
using WolfEngine.Physics;
using WolfEngine.Profiling;
using WolfEngine.UI;
using WolfEngine.Vfx;

namespace WolfEngine.Testing.Tests;

public sealed class GameplayTestHostTests
{
	[TestCase(typeof(IInputSystem))]
	[TestCase(typeof(ILogService))]
	[TestCase(typeof(IPhysicsQueries))]
	[TestCase(typeof(IPhysicsSensors))]
	[TestCase(typeof(ICharacterControllerService))]
	[TestCase(typeof(ITerrainQueries))]
	[TestCase(typeof(IWaterQueries))]
	[TestCase(typeof(INavigationService))]
	[TestCase(typeof(IPrefabService))]
	[TestCase(typeof(IAnimationService))]
	[TestCase(typeof(IVfxService))]
	[TestCase(typeof(ICoroutineService))]
	[TestCase(typeof(ISceneLoadService))]
	[TestCase(typeof(ICellStreamingService))]
	[TestCase(typeof(IApplicationQuitService))]
	[TestCase(typeof(ICursorLockService))]
	[TestCase(typeof(IFrameProfiler))]
	[TestCase(typeof(IGameplayUiHost))]
	public void TheEngineServicesGameplayTakesAreConstructed(Type serviceType)
	{
		using var game = new GameplayTestHost();

		Assert.That(game.Services.GetService(serviceType), Is.InstanceOf(serviceType));
	}

	[Test]
	public void StepRunsAnAddedSystemOncePerFrameWithTheFrameTime()
	{
		using var game = new GameplayTestHost();
		var counter = game.AddSystem(new CountingSystem(WorldTag.Game));

		game.Step(0.1f);
		game.Run(1.0f, 0.25f);

		Assert.That(counter.Updates, Is.EqualTo(5));
		Assert.That(counter.Time, Is.EqualTo(1.1f).Within(1e-5f));
		Assert.That(counter.LastWorld, Is.SameAs(game.World));
	}

	[Test]
	public void WhileTheWorldIsPausedOnlySystemsThatRunPausedUpdate()
	{
		using var game = new GameplayTestHost();
		var gameplay = game.AddSystem(new CountingSystem(WorldTag.Game));
		var menu = game.AddSystem(new CountingSystem(WorldTag.AnyGame));
		var reason = new PauseReason(3);

		game.World.Pause(reason);
		game.Step();
		game.World.Resume(reason);
		game.Step();

		Assert.That(gameplay.Updates, Is.EqualTo(1));
		Assert.That(menu.Updates, Is.EqualTo(2));
	}

	[Test]
	public void AKeyPressReachesTheSystemThatRegisteredForIt()
	{
		using var game = new GameplayTestHost();
		var jumps = game.AddSystem(game.Create<JumpSystem>());

		game.Input.Press(InputActionBinding.KeySpace);
		game.Step();
		game.Step();

		Assert.That(jumps.Jumps, Is.EqualTo(1));
	}

	[Test]
	public void TheMousePositionIsReadRelativeToTheViewport()
	{
		using var game = new GameplayTestHost();
		game.ViewportSize = new Int2(1000, 500);

		game.Input.MoveMouse(new Vector2(250.0f, 250.0f));

		var found = game.GetService<IInputSystem>().TryGetMouseViewportPosition(out var position);
		Assert.That(found, Is.True);
		Assert.That(position, Is.EqualTo(new Vector2(0.25f, 0.5f)));
	}

	[Test]
	public void AClickOnTheGameplayUiDoesNotReachGameplay()
	{
		using var game = new GameplayTestHost();
		var gameplayClicks = 0;
		game.GetService<IInputSystem>().RegisterButton(
			new InputAction("Select", InputActionType.Button, [InputActionBinding.MouseButtonLeft]),
			callback =>
			{
				if (callback.Value)
				{
					gameplayClicks++;
				}
			});
		var probe = new ButtonProbe();
		using var surface = game.GetService<IGameplayUiHost>().Create<ButtonPanel>(
			new UiSurfaceOptions(),
			initialParameters: new Dictionary<string, object?>
			{
				[nameof(ButtonPanel.Probe)] = probe
			});
		game.Step();

		game.Input.Click(new Vector2(50.0f, 25.0f));
		game.Input.Click(new Vector2(600.0f, 400.0f));

		Assert.That(probe.Clicks, Is.EqualTo(1));
		Assert.That(gameplayClicks, Is.EqualTo(1));
		Assert.That(game.Ui.GetStatistics(surface).NodeCount, Is.GreaterThan(0));
		Assert.That(game.Ui.Statistics.NodeCount, Is.EqualTo(game.Ui.GetStatistics(surface).NodeCount));
	}

	[Test]
	public void StepsAdvancePhysicsSoADynamicBodyFalls()
	{
		using var game = new GameplayTestHost();
		var crate = game.World.CreateEntity("Crate", new Vector3(0.0f, 10.0f, 0.0f), Quaternion.Identity, Vector3.One);
		game.World.AddComponent(crate, BoxCollider.CreateDefault());
		game.World.AddComponent(crate, Rigidbody.CreateDefault());

		game.Run(0.5f);

		// Half a second of free fall is about 1.2 m.
		var height = game.World.GetComponent<LocalTransform>(crate).LocalPosition.Y;
		Assert.That(height, Is.LessThan(9.0f));
		Assert.That(height, Is.GreaterThan(8.0f));
	}

	[Test]
	public void APhysicsStepMakesCollidersVisibleToQueries()
	{
		using var game = new GameplayTestHost();
		var floor = game.World.CreateEntity("Floor", Matrix4x4.CreateTranslation(0.0f, -0.5f, 0.0f));
		game.World.AddComponent(floor, new BoxCollider
		{
			HalfExtents = new Vector3(5.0f, 0.5f, 5.0f)
		});

		game.StepPhysics();

		var physics = game.GetService<IPhysicsQueries>();
		var hit = physics.TryRaycast(game.World, new Vector3(0.0f, 5.0f, 0.0f), new Vector3(0.0f, -10.0f, 0.0f), out var result);
		Assert.That(hit, Is.True);
		Assert.That(result.Entity, Is.EqualTo(floor));
		Assert.That(result.Point.Y, Is.EqualTo(0.0f).Within(1e-3f));
	}

	[Test]
	public void PreRenderPropagatesTransformsToChildren()
	{
		using var game = new GameplayTestHost();
		var parent = game.World.CreateEntity("Parent", new Vector3(1.0f, 2.0f, 3.0f), Quaternion.Identity, Vector3.One);
		var child = game.World.CreateEntity("Child", new Vector3(0.0f, 1.0f, 0.0f), Quaternion.Identity, Vector3.One);
		game.World.SetParent(child, parent);

		game.PreRender();

		var position = game.World.GetComponent<WorldTransform>(child).LocalToWorld.Translation;
		Assert.That(position, Is.EqualTo(new Vector3(1.0f, 3.0f, 3.0f)));
	}

	[Test]
	public void WhatGameplayLogsIsCaptured()
	{
		using var game = new GameplayTestHost();
		var log = game.GetService<ILogService>();

		log.Info("Loaded the save.");
		log.Warning("The quest has no giver.");
		log.Error("The door leads nowhere.", new InvalidOperationException("No exit."));

		Assert.That(game.Log.Infos, Is.EqualTo(new[] { "Loaded the save." }));
		Assert.That(game.Log.Warnings, Is.EqualTo(new[] { "The quest has no giver." }));
		Assert.That(game.Log.Errors, Is.EqualTo(new[] { "The door leads nowhere." }));

		game.Log.Clear();

		Assert.That(game.Log.Warnings, Is.Empty);
	}

	[Test]
	public void ATestRegistrationReplacesAnEngineServiceForGameplay()
	{
		var scenes = new RecordingSceneLoads();
		using var game = new GameplayTestHost(services => services.AddSingleton<ISceneLoadService>(scenes));
		var scene = new AssetRef<SceneAsset>
		{
			NodeId = Guid.NewGuid()
		};

		var loader = game.Create<SceneLoader>(scene);
		loader.Load(game.World);
		game.Step();

		Assert.That(game.GetService<ISceneLoadService>(), Is.SameAs(scenes));
		Assert.That(scenes.Requested, Is.EqualTo(new[] { scene.NodeId }));
		Assert.That(game.World.SceneId, Is.EqualTo(Guid.Empty), "The engine's scene loading never saw the request.");
	}

	[Test]
	public void TheModuleRunsAsInPlayMode()
	{
		var module = new RecordingModule();

		using (var game = new GameplayTestHost(module))
		{
			Assert.That(module.Loaded, Is.SameAs(game.World));
			Assert.That(game.GetService<Score>(), Is.SameAs(game.GetService<Score>()));

			game.Step();

			Assert.That(module.Updates, Is.EqualTo(1));
			Assert.That(module.PhysicsUpdates, Is.EqualTo(1));
			Assert.That(module.System.Updates, Is.EqualTo(1));
		}

		Assert.That(module.Unloaded, Is.SameAs(module.Loaded));
	}

	[Test]
	public void LoadingASceneReplacesTheWorldAtTheNextStep()
	{
		var module = new RecordingModule();
		using var game = new GameplayTestHost(module);
		var first = game.World;
		var scene = new AssetRef<SceneAsset>
		{
			NodeId = Guid.NewGuid()
		};

		var load = game.GetService<ISceneLoadService>().LoadAsync(first, scene);
		game.Step();

		Assert.That(load.IsCompletedSuccessfully, Is.True);
		Assert.That(game.World, Is.Not.SameAs(first));
		Assert.That(game.World.SceneId, Is.EqualTo(scene.NodeId));
		Assert.That(module.Unloaded, Is.SameAs(first));
		Assert.That(module.Loaded, Is.SameAs(game.World));
	}

	[Test]
	public void AConsoleCommandTheTestRegistersCanBeRun()
	{
		using var game = new GameplayTestHost(services => services.AddConsoleCommand(_ => ConsoleCommand.Create(
			"greet",
			"Says hello.",
			context => ConsoleCommandResult.Success($"Hello, {context.Arguments.GetText("name")}."),
			new ConsoleCommandParameter("name", ConsoleArgumentKind.Text, "Who to greet."))));

		var result = game.RunConsoleCommand("greet world");

		Assert.That(result.Succeeded, Is.True, result.Output);
		Assert.That(result.Output, Is.EqualTo("Hello, world."));
	}

	[Test]
	public void AQuitRequestIsReportedAtTheNextStep()
	{
		using var game = new GameplayTestHost();

		game.GetService<IApplicationQuitService>().Quit(game.World);
		Assert.That(game.QuitRequested, Is.False);
		game.Step();

		Assert.That(game.QuitRequested, Is.True);
	}

	[Test]
	public void ARegisteredSceneTargetResolves()
	{
		using var game = new GameplayTestHost();
		var sceneId = Guid.NewGuid();
		var targetId = Guid.NewGuid();
		var exit = game.World.CreateEntity("Exit");
		game.World.AddComponent(exit, new SceneEntityTarget
		{
			Id = targetId
		});

		game.RegisterSceneTarget(exit, sceneId);

		var reference = new SceneEntityRef(sceneId, targetId);
		Assert.That(reference.TryResolve(game.World, out var resolved), Is.True);
		Assert.That(resolved, Is.EqualTo(exit));
	}

	private sealed class CountingSystem(WorldTag tag) : IUpdate
	{
		public int Updates { get; private set; }

		public float Time { get; private set; }

		public World? LastWorld { get; private set; }

		public WorldTag GetTag() => tag;

		public void Update(float deltaTime, World world)
		{
			Updates++;
			Time += deltaTime;
			LastWorld = world;
		}
	}

	private sealed class JumpSystem : IUpdate
	{
		private bool _pressed;

		public JumpSystem(IInputSystem input)
		{
			input.RegisterButton(
				new InputAction("Jump", InputActionType.Button, [InputActionBinding.KeySpace]),
				callback =>
				{
					if (callback.Value)
					{
						_pressed = true;
					}
				});
		}

		public int Jumps { get; private set; }

		public WorldTag GetTag() => WorldTag.Game;

		public void Update(float deltaTime, World world)
		{
			if (_pressed)
			{
				Jumps++;
			}

			_pressed = false;
		}
	}

	private sealed class SceneLoader(ISceneLoadService scenes, AssetRef<SceneAsset> scene)
	{
		public void Load(World world)
		{
			scenes.LoadAsync(world, scene);
		}
	}

	private sealed class RecordingSceneLoads : ISceneLoadService
	{
		public List<Guid> Requested { get; } = [];

		public Task LoadAsync(World world, AssetRef<SceneAsset> scene)
		{
			Requested.Add(scene.NodeId);

			return Task.CompletedTask;
		}
	}

	private sealed class Score;

	private sealed class RecordingModule : IGameplayModule
	{
		public CountingSystem System { get; } = new(WorldTag.Game);

		public World? Loaded { get; private set; }

		public World? Unloaded { get; private set; }

		public int Updates { get; private set; }

		public int PhysicsUpdates { get; private set; }

		public void ConfigureServices(IServiceCollection services)
		{
			services.AddSingleton<Score>();
		}

		public IEnumerable<ISystem> CreateSystems(IServiceProvider serviceProvider)
		{
			yield return System;
		}

		public void OnLoaded(World world)
		{
			Loaded = world;
		}

		public void OnUnloading(World world)
		{
			Unloaded = world;
		}

		public void PhysicsUpdate(float fixedDeltaTime, World world)
		{
			PhysicsUpdates++;
		}

		public void Update(float deltaTime, World world)
		{
			Updates++;
		}
	}

	public sealed class ButtonProbe
	{
		public int Clicks { get; set; }
	}

	/// <summary>A 100 by 50 pixel button in the top left corner of the screen.</summary>
	public sealed class ButtonPanel : ComponentBase
	{
		[Parameter]
		public ButtonProbe Probe { get; set; } = null!;

		protected override void BuildRenderTree(RenderTreeBuilder builder)
		{
			builder.OpenElement(0, "button");
			builder.AddAttribute(1, "style", "width: 100px; height: 50px;");
			builder.AddAttribute(2, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () => Probe.Clicks++));
			builder.AddContent(3, "Buy");
			builder.CloseElement();
		}
	}
}
