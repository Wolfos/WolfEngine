using Microsoft.Extensions.DependencyInjection;
using WolfEngine.Animation;
using WolfEngine.ECS;
using WolfEngine.AssetPipeline;
using WolfEngine.Importing;
using WolfEngine.Input;
using WolfEngine.Logging;
using WolfEngine.Platform;
using WolfEngine.Profiling;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Backend.D3D12;
using WolfEngine.Rendering.Backend.Metal;
using WolfEngine.Rendering.Passes;
using WolfEngine.Rendering.UI;
using WolfEngine.Rendering.Shaders;
using WolfEngine.Utility;

namespace WolfEngine;

/// <summary>Adds WolfEngine's core services to a host.</summary>
public static class WolfEngine
{
	/// <summary>
	/// Registers the engine's core services, including the gameplay services such as <see cref="ITerrainQueries"/>,
	/// <see cref="IWaterQueries"/> and <see cref="IPrefabService"/>, all singletons.
	/// </summary>
	/// <remarks>
	/// The editor and the standalone runtime call this, and gameplay resolves the services through them. A test that
	/// runs gameplay against the engine's own implementation of a service can build its own provider from it and pass
	/// the service to the code under test. Physics is registered separately, by
	/// <c>WolfEnginePhysics.ConfigureServices</c> in WolfEngine.Physics.
	/// </remarks>
	/// <example>
	/// <code>
	/// var services = new ServiceCollection();
	/// global::WolfEngine.WolfEngine.ConfigureServices(services);
	/// using var provider = services.BuildServiceProvider();
	/// var footsteps = new FootstepSystem(provider.GetRequiredService&lt;ITerrainQueries&gt;());
	/// </code>
	/// </example>
	public static void ConfigureServices(IServiceCollection services)
	{
		AddGameplayServices(services);
		services.AddSingleton<EngineShaderCatalog>();
		services.AddSingleton<IImageLoader, StbImageLoader>();
		services.AddSingleton<ITextureFactory, TextureFactory>();
		services.AddSingleton<IMaterialFactory, MaterialFactory>();
		services.AddSingleton<IAssetPipelineIndex, AssetPipelineIndex>();
		services.AddSingleton<IAssetMetadataStore, AssetMetadataStore>();
		services.AddSingleton<IRuntimeArtifactTargetProvider, RuntimeArtifactTargetProvider>();
		services.AddSingleton<IArenaAllocator, ArenaAllocator>();
		services.AddSingleton<ImGuiUiSystem>();
		services.AddSingleton<IImGuiInputSink>(sp => sp.GetRequiredService<ImGuiUiSystem>());
		services.AddSingleton<IUiFrameProvider>(sp => sp.GetRequiredService<ImGuiUiSystem>());
		services.AddSingleton<IGameplayUiFrameProvider>(NullGameplayUiFrameProvider.Instance);
		services.AddSingleton<GameplayUiGpuRenderer>();
		services.AddSingleton<EditorViewportStateBus>();
		services.AddSingleton(new RenderPresentationOptions());
		services.AddSingleton<GraphicsSettingsService>();
		services.AddSingleton<IGraphicsSettings>(sp => sp.GetRequiredService<GraphicsSettingsService>());
		services.AddSingleton<IMainThreadDispatcher, MainThreadDispatcher>();
		services.AddSingleton<EditorFrameCoordinator>();
		services.AddSingleton<RenderFrameCoordinator>();
		services.AddSingleton<Rendering.Splash.SplashScreen>();
		services.AddSingleton<IFileDialogService, FileDialogService>();
		services.AddSingleton<IFileManagerService, FileManagerService>();
		services.AddSingleton<GpuDrawResources>();
		services.AddSingleton<GpuDrawHardeningStats>();
		services.AddSingleton<GpuProfiler>();
		services.AddSingleton<BindlessResourceRegistry>();
		services.AddSingleton<Rendering.Shaders.ShaderSource>();
		services.AddSingleton<RenderGraphResourceRegistry>();
		services.AddSingleton<Rendering.Features.RenderFeatureRegistry>();
		services.AddSingleton<Rendering.Features.IRenderFeatureRegistry>(sp =>
			sp.GetRequiredService<Rendering.Features.RenderFeatureRegistry>());
		services.AddSingleton<RenderGraph>();
		
#pragma warning disable CA1416
		services.AddSingleton<WindowChromeController>();
		services.AddSingleton<IWindowChromeController>(sp => sp.GetRequiredService<WindowChromeController>());
#pragma warning restore CA1416

		
		services.AddSingleton<ISceneBuilder, SceneBuilder>();
		
		if (OperatingSystem.IsMacOS())
		{
			services.AddSingleton<IMacOSInputHandler, MacOsInputHandler>();
			services.AddSingleton<IMetalSurface, SdlMetalSurface>();
			services.AddSingleton<IDrawRecordEncoder, MetalDrawRecordEncoder>();
			services.AddSingleton<IGpuDrawDiagnosticsSampler, MetalGpuDrawDiagnosticsSampler>();
			services.AddSingleton<IImGuiRenderer, MetalUiRenderer>();
			services.AddSingleton<IRenderer, WolfRendererMetal>();
			services.AddSingleton<IRenderPipeline, RenderPipeline>();
		}
		else if (OperatingSystem.IsIOS())
		{
			// The app owns the view and the main loop, so it registers its layer with AddHostMetalSurface and drives
			// frames through IRenderPipeline.Start and RenderFrame.
			services.AddSingleton<IDrawRecordEncoder, MetalDrawRecordEncoder>();
			services.AddSingleton<IGpuDrawDiagnosticsSampler, MetalGpuDrawDiagnosticsSampler>();
			services.AddSingleton<IImGuiRenderer, MetalUiRenderer>();
			services.AddSingleton<IRenderer, WolfRendererMetal>();
			services.AddSingleton<IRenderPipeline, RenderPipeline>();
		}
		else if (OperatingSystem.IsWindows())
		{
			services.AddSingleton<IDrawRecordEncoder, D3D12DrawRecordEncoder>();
			services.AddSingleton<IGpuDrawDiagnosticsSampler, D3D12GpuDrawDiagnosticsSampler>();
			services.AddSingleton<IImGuiRenderer, D3D12UiRenderer>();
			services.AddSingleton<IRenderer, WolfRendererD3D>();
			services.AddSingleton<IRenderPipeline, RenderPipeline>();

		}
		
		var provider = services.BuildServiceProvider();
		AddDefaultSystems(provider.GetRequiredService<IWorldManager>(), provider.GetService<ILogService>());
	}

	/// <summary>
	/// Registers the services gameplay takes that need no renderer or window: logging, input, scene loading, cell
	/// streaming, coroutines, terrain and water queries, prefabs, animation, effects, the console command registry and the
	/// world manager. <see cref="ConfigureServices"/> calls it, and headless hosts such as the gameplay test harness call it
	/// on its own.
	/// </summary>
	internal static void AddGameplayServices(IServiceCollection services)
	{
		services.AddSingleton<ILogService, LogService>();
		services.AddSingleton<ConsoleCommands.ConsoleCommandRegistry>();
		services.AddSingleton<Gameplay.SceneLoadRequests>();
		services.AddSingleton<Gameplay.ISceneLoadService>(sp => sp.GetRequiredService<Gameplay.SceneLoadRequests>());
		services.AddSingleton<Gameplay.CellStreamingService>();
		services.AddSingleton<Gameplay.ICellStreamingService>(sp => sp.GetRequiredService<Gameplay.CellStreamingService>());
		services.AddSingleton<Gameplay.ApplicationQuitRequests>();
		services.AddSingleton<Gameplay.IApplicationQuitService>(sp => sp.GetRequiredService<Gameplay.ApplicationQuitRequests>());
		services.AddSingleton<Gameplay.CoroutineService>();
		services.AddSingleton<Gameplay.ICoroutineService>(sp => sp.GetRequiredService<Gameplay.CoroutineService>());
		services.AddSingleton<TerrainQueries>();
		services.AddSingleton<ITerrainQueries>(sp => sp.GetRequiredService<TerrainQueries>());
		services.AddSingleton<WaterQueries>();
		services.AddSingleton<IWaterQueries>(sp => sp.GetRequiredService<WaterQueries>());
		services.AddSingleton<IPrefabService, PrefabService>();
		services.AddSingleton<IAnimationService, AnimationService>();
		services.AddSingleton<IFrameProfiler>(FrameProfiler.Instance);
		services.AddSingleton<PointerInputQueue>();
		services.AddSingleton<InputSystem>();
		services.AddSingleton<IInputSystem>(sp => sp.GetRequiredService<InputSystem>());
		services.AddSingleton<IInputFeed>(sp => sp.GetRequiredService<InputSystem>());
		services.AddSingleton<CursorLockState>();
		services.AddSingleton<ICursorLockService>(sp => sp.GetRequiredService<CursorLockState>());
		services.AddSingleton<IPointerInputRouter>(NullPointerInputRouter.Instance);
		services.AddSingleton<Vfx.VfxService>();
		services.AddSingleton<Vfx.IVfxService>(sp => sp.GetRequiredService<Vfx.VfxService>());
		Ecs.ConfigureServices(services);
	}

	/// <param name="log">Where systems report problems with the content they run, such as an Animator that cannot play.</param>
	internal static void AddDefaultSystems(IWorldManager worldManager, ILogService? log = null)
	{
		worldManager.AddSystem<CameraResolutionUpdater>();
		// Before TransformSystem, so exposed bone sockets propagate in the frame they are posed.
		worldManager.AddSystem(new AnimationSystem(WorldTag.All, log));
		worldManager.AddSystem<TransformSystem>();
	}
}
