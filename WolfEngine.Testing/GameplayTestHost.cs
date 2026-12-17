using System.Numerics;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.Animation;
using WolfEngine.ConsoleCommands;
using WolfEngine.ECS;
using WolfEngine.Gameplay;
using WolfEngine.Input;
using WolfEngine.Logging;
using WolfEngine.Mathematics;
using WolfEngine.Navigation;
using WolfEngine.Physics;
using WolfEngine.Rendering;
using WolfEngine.UI;
using WolfEngine.Vfx;

namespace WolfEngine.Testing;

/// <summary>
/// Runs gameplay for a test, without a window or renderer, on the engine's own services and systems, stepped the way
/// Play mode steps them. It owns one Game <see cref="World"/>, the engine's gameplay services, simulated input and the
/// log output.
/// </summary>
/// <remarks>
/// <para>
/// The services are the engine's real implementations of what gameplay takes: input, logging, physics queries, sensors
/// and character controllers, terrain and water queries, navigation, prefabs, animation, effects, coroutines, scene
/// loading, cell streaming, quitting, console commands, the cursor lock, the frame profiler and the gameplay UI host.
/// Services that need a renderer, a window, an audio device or project assets, such as <c>IGraphicsSettings</c> or
/// <c>IAudioService</c>, are not registered: register your own implementation or a mock where the code under test
/// takes one.
/// </para>
/// <para>
/// Register gameplay services, and replace engine services, in the <c>configureServices</c> callback or in the module's
/// <see cref="IGameplayModule.ConfigureServices"/>. As in Play mode, those registrations come first when gameplay
/// resolves a service, so a registration of an engine service type replaces the engine's for gameplay, while the
/// engine's own systems keep using the engine's. Console commands added with
/// <see cref="ConsoleCommandServiceCollectionExtensions.AddConsoleCommand{TCommand}"/> can be run with
/// <see cref="RunConsoleCommand"/>.
/// </para>
/// <para>
/// The engine keeps some state in statics, such as the physics library and the asset instance registry, so run tests
/// that use a host one at a time, and dispose the host at the end of each test.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using var game = new GameplayTestHost(services => services.AddSingleton&lt;Inventory&gt;());
/// var pickups = game.AddSystem(game.Create&lt;PickupSystem&gt;());
/// var player = game.World.CreateEntity("Player", Vector3.Zero, Quaternion.Identity, Vector3.One);
///
/// game.Input.Press(InputActionBinding.KeyE);
/// game.Step();
///
/// Assert.That(game.GetService&lt;Inventory&gt;().Count, Is.EqualTo(1));
/// </code>
/// </example>
public sealed class GameplayTestHost : IDisposable
{
	/// <summary>The frame time <see cref="Step"/> and <see cref="Run"/> use when none is given: 60 frames a second.</summary>
	public const float DefaultDeltaTime = 1.0f / 60.0f;

	/// <summary>The most fixed physics steps one frame runs, as in Play mode by default.</summary>
	private const int MaxPhysicsStepsPerFrame = 4;

	private readonly ServiceProvider _engineServices;
	private readonly GameplayServices _gameplayServices;
	private readonly TestGameplayModule _module;
	private readonly IWorldManager _worldManager;
	private readonly GameplayWorldSession _session;
	private readonly RigidbodySystem _rigidbodies;
	private readonly VehicleSystem _vehicles;
	private readonly IInputFeed _inputFeed;
	private readonly IPointerInputRouter _pointerRouter;
	private readonly GameplayUiHost _uiHost;
	private readonly SceneLoadRequests _sceneLoads;
	private readonly ApplicationQuitRequests _quitRequests;
	private readonly ConsoleCommandRegistry _consoleCommands;
	private readonly List<ISystem> _addedSystems = [];
	private readonly Int2 _previousScreenResolution;
	private Int2 _viewportSize = new(1280, 720);
	private float _fixedDeltaTime = DefaultDeltaTime;
	private float _accumulator;
	private bool _disposed;

	/// <summary>Starts a host with the engine's services and no gameplay module.</summary>
	/// <param name="configureServices">
	/// Registers the test's gameplay services and replacements for engine services, as
	/// <see cref="IGameplayModule.ConfigureServices"/> would.
	/// </param>
	public GameplayTestHost(Action<IServiceCollection>? configureServices = null)
		: this(null, configureServices)
	{
	}

	/// <summary>
	/// Starts a host that runs <paramref name="module"/> as Play mode does: its services are registered, its systems are
	/// created for the world, and <see cref="IGameplayModule.OnLoaded"/> runs before the constructor returns.
	/// </summary>
	/// <param name="module">The gameplay module to run, or null for none.</param>
	/// <param name="configureServices">
	/// Registers services after the module's own, so the test can replace the module's services as well as the
	/// engine's.
	/// </param>
	public GameplayTestHost(IGameplayModule? module, Action<IServiceCollection>? configureServices = null)
	{
		Log = new TestLog();

		var services = new ServiceCollection();
		global::WolfEngine.WolfEngine.AddGameplayServices(services);
		WolfEnginePhysics.ConfigureServices(services);
		services.AddSingleton<INavigationService, NavigationService>();
		services.AddWolfEngineGameplayUi();
		services.AddSingleton<ILogSink>(Log);

		// Dependency injection only uses public constructors. Validating every registration here makes an engine service
		// that can no longer be constructed fail every test, rather than only the tests that happen to resolve it.
		_engineServices = services.BuildServiceProvider(new ServiceProviderOptions
		{
			ValidateOnBuild = true
		});

		try
		{
			_worldManager = _engineServices.GetRequiredService<IWorldManager>();
			_rigidbodies = _engineServices.GetRequiredService<RigidbodySystem>();
			_vehicles = new VehicleSystem();
			_inputFeed = _engineServices.GetRequiredService<IInputFeed>();
			_pointerRouter = _engineServices.GetRequiredService<IPointerInputRouter>();
			_uiHost = _engineServices.GetRequiredService<GameplayUiHost>();
			_sceneLoads = _engineServices.GetRequiredService<SceneLoadRequests>();
			_quitRequests = _engineServices.GetRequiredService<ApplicationQuitRequests>();
			_consoleCommands = _engineServices.GetRequiredService<ConsoleCommandRegistry>();

			_previousScreenResolution = Screen.CurrentResolution;
			Input = new TestInput(_inputFeed, DeliverInput);
			Ui = new TestUi(_uiHost);
			ApplyViewportSize();
			AddEngineSystems();

			_module = new TestGameplayModule(module, configureServices);
			_gameplayServices = GameplayServices.Create(_module, _engineServices);
			RegisterConsoleCommands();

			_session = new GameplayWorldSession(
				_worldManager,
				_module,
				_gameplayServices.Provider,
				_ => { },
				() => { });
			_session.Replace(new World(WorldTag.Game));
		}
		catch
		{
			_vehicles?.Dispose();
			_engineServices.Dispose();
			Screen.CurrentResolution = _previousScreenResolution;
			throw;
		}
	}

	/// <summary>
	/// The running Game world. Gameplay loading a scene replaces it with a new one at the start of the next
	/// <see cref="Step"/>; see <see cref="Step"/>.
	/// </summary>
	public World World => _session.World ?? throw new ObjectDisposedException(nameof(GameplayTestHost));

	/// <summary>
	/// Resolves gameplay's services: the test's and the module's registrations first, then the engine's, as
	/// <see cref="IGameplayModule.CreateSystems"/> receives them in Play mode.
	/// </summary>
	public IServiceProvider Services => _gameplayServices.Provider;

	/// <summary>Simulates the keyboard, mouse and text input the platform would give the game.</summary>
	public TestInput Input { get; }

	/// <summary>What gameplay and the engine logged through <see cref="ILogService"/>.</summary>
	public TestLog Log { get; }

	/// <summary>Measures what the gameplay UI host renders.</summary>
	public TestUi Ui { get; }

	/// <summary>
	/// The length of a fixed physics step in seconds. It starts at <see cref="DefaultDeltaTime"/>, so each
	/// <see cref="Step"/> with the default frame time runs exactly one physics step.
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">The value is not a positive, finite number.</exception>
	public float FixedDeltaTime
	{
		get => _fixedDeltaTime;
		set
		{
			if (float.IsFinite(value) == false ||
			    value <= 0.0f)
			{
				throw new ArgumentOutOfRangeException(nameof(value), value, "A fixed step must be a positive number of seconds.");
			}

			_fixedDeltaTime = value;
		}
	}

	/// <summary>
	/// The size in pixels of the window the game is shown in, 1280 by 720 unless changed. Mouse positions given to
	/// <see cref="Input"/> are pixels in it, screen surfaces of the gameplay UI are laid out to it, and cameras render at
	/// it.
	/// </summary>
	/// <exception cref="ArgumentOutOfRangeException">A dimension is zero or negative.</exception>
	public Int2 ViewportSize
	{
		get => _viewportSize;
		set
		{
			if (value.X <= 0 ||
			    value.Y <= 0)
			{
				throw new ArgumentOutOfRangeException(nameof(value), value, "A viewport needs a positive width and height.");
			}

			_viewportSize = value;
			ApplyViewportSize();
			DeliverInput();
		}
	}

	/// <summary>Whether gameplay asked to quit through <see cref="IApplicationQuitService"/> during a step.</summary>
	public bool QuitRequested { get; private set; }

	/// <summary>Resolves a service gameplay could take, as <see cref="Services"/> does.</summary>
	/// <exception cref="InvalidOperationException">No such service is registered.</exception>
	public T GetService<T>()
		where T : notnull
	{
		return Services.GetRequiredService<T>();
	}

	/// <summary>
	/// Constructs <typeparamref name="T"/>, such as a gameplay system, with its constructor parameters taken from
	/// <paramref name="arguments"/> and then from <see cref="Services"/>, as a module does with
	/// <see cref="ActivatorUtilities"/>. The host does not keep or dispose what it creates.
	/// </summary>
	public T Create<T>(params object[] arguments)
	{
		return ActivatorUtilities.CreateInstance<T>(Services, arguments);
	}

	/// <summary>
	/// Runs <paramref name="system"/> every frame, after the engine's systems and those of the module, as Play mode runs
	/// the module's. It keeps running when gameplay loads another scene, until the host is disposed. The host does not
	/// dispose it.
	/// </summary>
	/// <returns><paramref name="system"/>, for chaining.</returns>
	public T AddSystem<T>(T system)
		where T : ISystem
	{
		ArgumentNullException.ThrowIfNull(system);
		ThrowIfDisposed();

		_worldManager.AddSystem(system, SystemExecutionGroup.Gameplay);
		_addedSystems.Add(system);

		return system;
	}

	/// <summary>
	/// Runs one frame the way Play mode does: a scene load gameplay requested, the input given since the last frame,
	/// as many fixed physics steps as <paramref name="deltaTime"/> has accumulated, the module's and every system's
	/// update, and the pre-render phase, in which transforms propagate to <see cref="WorldTransform"/>.
	/// </summary>
	/// <remarks>
	/// While the world is paused, physics doesn't advance and only systems that run while paused update, as in Play
	/// mode. A scene load replaces <see cref="World"/> with an empty world whose <see cref="World.SceneId"/> is the
	/// requested scene, because the host has no scene content to load: add what the scene would hold after this step.
	/// </remarks>
	/// <param name="deltaTime">The frame time in seconds.</param>
	public void Step(float deltaTime = DefaultDeltaTime)
	{
		ThrowIfDisposed();

		if (_quitRequests.TryTake(_session.World))
		{
			QuitRequested = true;
		}

		ProcessSceneLoadRequest();

		var world = World;
		var paused = world.IsPaused;
		if (paused == false)
		{
			_accumulator += deltaTime;
		}

		DeliverInput();

		var steps = 0;
		while (paused == false &&
		       _accumulator >= _fixedDeltaTime &&
		       steps++ < MaxPhysicsStepsPerFrame)
		{
			RunPhysicsStep(world);
			_accumulator -= _fixedDeltaTime;

			// Gameplay can pause during a step; the rest of this frame's steps wait for the resume.
			if (world.IsPaused)
			{
				break;
			}
		}

		_rigidbodies.PublishFixedStepAccumulator(world, _accumulator, _fixedDeltaTime);

		if (world.IsPaused == false)
		{
			_module.Update(deltaTime, world);
		}

		_worldManager.Update(deltaTime, WorldTag.Game, SystemExecutionGroup.All);
		_worldManager.OnPreRender(deltaTime, WorldTag.Game, SystemExecutionGroup.All);
	}

	/// <summary>Runs frames of <paramref name="deltaTime"/> with <see cref="Step"/> until about <paramref name="seconds"/> have passed, at least one.</summary>
	public void Run(float seconds, float deltaTime = DefaultDeltaTime)
	{
		if (float.IsFinite(deltaTime) == false ||
		    deltaTime <= 0.0f)
		{
			throw new ArgumentOutOfRangeException(nameof(deltaTime), deltaTime, "A frame must be a positive number of seconds.");
		}

		var frames = Math.Max(1, (int)MathF.Round(seconds / deltaTime));
		for (var frame = 0; frame < frames; frame++)
		{
			Step(deltaTime);
		}
	}

	/// <summary>
	/// Runs one fixed physics step of <see cref="FixedDeltaTime"/> on its own: the module's physics update and every
	/// system's, including the simulation step. For tests that order their own systems around physics; <see cref="Step"/>
	/// runs these as part of a frame. Does nothing while the world is paused, as physics doesn't advance then.
	/// </summary>
	public void StepPhysics()
	{
		ThrowIfDisposed();

		var world = World;
		if (world.IsPaused)
		{
			return;
		}

		RunPhysicsStep(world);
	}

	/// <summary>
	/// Runs the pre-render phase on its own, in which transforms propagate to <see cref="WorldTransform"/>, interpolated
	/// bodies are posed and effects advance. For tests that run their own systems; <see cref="Step"/> ends with it.
	/// </summary>
	/// <param name="deltaTime">The frame time in seconds.</param>
	public void PreRender(float deltaTime = DefaultDeltaTime)
	{
		ThrowIfDisposed();

		_worldManager.OnPreRender(deltaTime, WorldTag.Game, SystemExecutionGroup.All);
	}

	/// <summary>
	/// Runs a line as if it were typed into the console, such as <c>time 7.5</c>, against <see cref="World"/> and
	/// <see cref="Services"/>.
	/// </summary>
	public ConsoleCommandResult RunConsoleCommand(string line)
	{
		ArgumentNullException.ThrowIfNull(line);
		ThrowIfDisposed();

		return _consoleCommands.Execute(line, new ConsoleCommandTarget(World, Services));
	}

	/// <summary>
	/// Registers <paramref name="entity"/>, which has a <see cref="SceneEntityTarget"/>, as loading scene
	/// <paramref name="sceneId"/> would, so <see cref="SceneEntityRef.TryResolve"/> finds it.
	/// </summary>
	/// <exception cref="ArgumentException">The entity has no <see cref="SceneEntityTarget"/> with an id.</exception>
	public void RegisterSceneTarget(Entity entity, Guid sceneId)
	{
		ThrowIfDisposed();

		var world = World;
		if (world.IsAlive(entity) == false ||
		    world.HasComponent<SceneEntityTarget>(entity) == false ||
		    world.GetComponent<SceneEntityTarget>(entity).Id == Guid.Empty)
		{
			throw new ArgumentException($"The entity has no {nameof(SceneEntityTarget)} with an id.", nameof(entity));
		}

		var id = world.GetComponent<SceneEntityTarget>(entity).Id;
		world.SceneTargets.Add(id, entity, sceneId, Guid.Empty);
	}

	/// <summary>
	/// Unloads the world as Play mode does when it stops: coroutines are cancelled, the module's
	/// <see cref="IGameplayModule.OnUnloading"/> runs and the world's systems are removed. Then the services are disposed.
	/// </summary>
	public void Dispose()
	{
		if (_disposed)
		{
			return;
		}

		_disposed = true;
		try
		{
			_session.Stop();
		}
		finally
		{
			try
			{
				foreach (var system in _addedSystems)
				{
					_worldManager.RemoveSystem(system);
				}

				_addedSystems.Clear();
				_gameplayServices.Dispose();
			}
			finally
			{
				_vehicles.Dispose();
				_engineServices.Dispose();
				Screen.CurrentResolution = _previousScreenResolution;
			}
		}
	}

	/// <summary>
	/// Delivers the input given to <see cref="Input"/> since the last delivery: the gameplay UI sees it first, and
	/// gameplay gets what the UI doesn't consume, as at the start of a frame in Play mode.
	/// </summary>
	private void DeliverInput()
	{
		ThrowIfDisposed();

		var size = new Vector2(_viewportSize.X, _viewportSize.Y);
		_inputFeed.ProcessPointerInput(_pointerRouter, new PointerInputContext(true, true, true, Vector2.Zero, size));
	}

	private void RunPhysicsStep(World world)
	{
		_module.PhysicsUpdate(_fixedDeltaTime, world);
		_worldManager.PhysicsUpdate(_fixedDeltaTime, WorldTag.Game, SystemExecutionGroup.All);
	}

	private void ProcessSceneLoadRequest()
	{
		if (_sceneLoads.TryTake(_session.World, out var request) == false)
		{
			return;
		}

		var next = new World(WorldTag.Game)
		{
			SceneId = request.SceneId
		};

		try
		{
			_session.Replace(next);
		}
		catch (Exception exception)
		{
			request.Fail(exception);
			throw;
		}

		_accumulator = 0.0f;
		request.Complete();
	}

	/// <summary>The engine's systems in the order Play mode runs them, without those that only feed the renderer or audio.</summary>
	private void AddEngineSystems()
	{
		var characterControllers = _engineServices.GetRequiredService<CharacterControllerSystem>();

		// First, so every other system sees the cells that came and went this frame.
		_worldManager.AddSystem(
			new CellStreamingSystem(_engineServices.GetRequiredService<CellStreamingService>()),
			SystemExecutionGroup.Gameplay);
		// Before gameplay, so each world's first terrain query of the frame checks its terrains.
		_worldManager.AddSystem(new TerrainQuerySystem(_engineServices.GetRequiredService<TerrainQueries>()));
		_worldManager.AddSystem<CameraResolutionUpdater>();
		_worldManager.AddSystem(new AnimationSystem(WorldTag.Game, _engineServices.GetRequiredService<ILogService>()));
		_worldManager.AddSystem(new RootMotionSystem(characterControllers));
		_worldManager.AddSystem(new WaterSystem(WorldTag.Game));
		_worldManager.AddSystem(_vehicles, SystemExecutionGroup.Gameplay);
		_worldManager.AddSystem(_rigidbodies, SystemExecutionGroup.Gameplay);
		_worldManager.AddSystem(characterControllers, SystemExecutionGroup.Gameplay);
		_worldManager.AddSystem(new BoneHitboxSystem(), SystemExecutionGroup.Gameplay);
		_worldManager.AddSystem(new NavigationSystem(characterControllers), SystemExecutionGroup.Gameplay);
		_worldManager.AddSystem<TransformSystem>();
		_worldManager.AddSystem(
			new VfxSystem(_engineServices.GetRequiredService<VfxService>()),
			SystemExecutionGroup.Gameplay);
	}

	private void RegisterConsoleCommands()
	{
		var errors = _gameplayServices.RegisterConsoleCommands(_consoleCommands);
		if (errors.Count > 0)
		{
			throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
		}
	}

	/// <summary>Cameras take the window's size from <see cref="Screen"/>, and the UI host lays screen surfaces out to it.</summary>
	private void ApplyViewportSize()
	{
		Screen.CurrentResolution = _viewportSize;
		_uiHost.SetViewportSize(_viewportSize);
	}

	private void ThrowIfDisposed()
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
	}
}
