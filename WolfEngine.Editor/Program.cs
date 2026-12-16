using WolfEngine.Editor.UnityImport;
using WolfEngine.Rendering;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.Physics;
using WolfEngine.Editor.Automation;
using WolfEngine.Editor.Build;
using WolfEngine.Audio;
using WolfEngine.Dialogue;
using WolfEngine.Gizmos;
using WolfEngine.Logging;

namespace WolfEngine.Editor;

public static class Program
{
	public static void Main(string[] args)
	{
		if (args.Length == 2 && args[0] == "--migrate-animation")
        {
            var projectRoot = Path.GetFullPath(args[1]);
            Console.WriteLine($"Migrated {AnimationLegacyMigration.UpgradeProject(projectRoot)} animator components and animation assets.");
            Console.WriteLine($"Upgraded {AnimationAssetRefMigration.UpgradeProject(projectRoot)} animation assets to asset references.");
            return;
        }

		if (HeadlessBuildCommand.IsRequested(args))
		{
			Environment.ExitCode = HeadlessBuildCommand.Run(args, Console.Out, Console.Error);
			return;
		}

        using var application = EditorApplication.Create();

		if (EditorAutomationOptions.TryParse(args, out var automationOptions, out var parseError) == false)
		{
			Console.Out.WriteLine($"Args not recognised {parseError}");
			application.Run();
			return;
		}

		var captureController = automationOptions is null ? null : application.CreateCaptureController(automationOptions);
		application.Run(captureController);
		if (captureController is not null) Environment.ExitCode = captureController.ExitCode;
	}

	public static void ConfigureServices(IServiceCollection services)
	{
		services.AddSingleton<WolfEngineEditor>();
		WolfEnginePhysics.ConfigureServices(services);
		services.AddSingleton<Navigation.NavigationSystem>();
		services.AddSingleton<Navigation.INavigationService, Navigation.NavigationService>();
		services.AddSingleton<NavMeshBakeService>();
		services.AddSingleton<NavMeshGizmoDrawer>();
		services.AddSingleton<IEditorPlaySession, EditorPlaySession>();
		services.AddSingleton<EditorGameplayServices>();
		services.AddSingleton(provider => new EditorConsole(
			provider.GetRequiredService<ConsoleCommands.ConsoleCommandRegistry>(),
			provider.GetRequiredService<IEditorPlaySession>(),
			provider.GetRequiredService<EditorGameplayServices>(),
			provider,
			provider.GetService<ILogService>()));
		services.AddSingleton<EditorCameraContext>();
		services.AddSingleton<EditorRenderViews>();
		services.AddSingleton<IRenderViewHost>(provider => provider.GetRequiredService<RenderGraph>());
		services.AddSingleton<EditorCameraSystem>();
		services.AddSingleton<FramerateTool>();
		services.AddSingleton<IEditorNotificationService, EditorNotificationService>();
		services.AddSingleton<EditorLogBuffer>();
		services.AddSingleton<IEditorLogStore>(provider => provider.GetRequiredService<EditorLogBuffer>());
		services.AddSingleton<ILogSink>(provider => provider.GetRequiredService<EditorLogBuffer>());
		services.AddSingleton<IEditorOperationService, EditorOperationService>();
		services.AddSingleton<IEditorInteractionState, EditorInteractionState>();
		services.AddSingleton<IEditorAssetRefreshService, EditorAssetRefreshService>();
		services.AddSingleton<IEditorSceneSnapshotService, EditorSceneSnapshotService>();
		services.AddSingleton<IEditorAssetSnapshotService, EditorAssetSnapshotService>();
		services.AddSingleton<ITerrainAssetPersistenceService, TerrainAssetPersistenceService>();
		services.AddSingleton<TerrainFoliageAssetService>();
		services.AddSingleton<IEditorUndoRedoService, EditorUndoRedoService>();
		services.AddSingleton<IEditorCommandService, EditorCommandService>();
		services.AddSingleton<IMaterialTypeRegistry, MaterialTypeRegistry>();
		services.AddSingleton<IGameplayAssemblyHost>(provider => new GameplayAssemblyHost(() => provider.GetRequiredService<IEditorProjectService>()));
		services.AddSingleton<IProjectTypeCatalog>(provider => new ProjectTypeCatalog(
			() => provider.GetRequiredService<IEditorProjectService>(),
			provider.GetRequiredService<IGameplayAssemblyHost>()));
		services.AddSingleton<IProjectTypeResolver>(provider => (IProjectTypeResolver)provider.GetRequiredService<IProjectTypeCatalog>());
		services.AddSingleton<IDataAssetTypeRegistry, DataAssetTypeRegistry>();
		services.AddSingleton<ITextureGpuCompressionService, TextureGpuCompressionService>();
		services.AddSingleton<IAssetPipelineIndex, AssetPipelineIndex>();
		services.AddSingleton<IAssetMetadataStore, AssetMetadataStore>();
		services.AddSingleton<IProjectAssetPipelineService, ProjectAssetPipelineService>();
		services.AddSingleton<IProjectSceneImporter, ProjectSceneImporter>();
		services.AddSingleton<IEditorSceneFactory, EditorSceneFactory>();
		services.AddSingleton<IEditorSceneWorkspace, EditorSceneWorkspace>();
		services.AddSingleton<IEditorSceneReloadService, EditorSceneReloadService>();
		services.AddSingleton<IAssetInstanceRegistry, EditorAssetInstanceRegistry>();
		services.AddSingleton<IEditorProjectService, EditorProjectService>();
		services.AddSingleton<IGameBuildService, GameBuildService>();
		services.AddSingleton<IAssetSelectionService, AssetSelectionService>();
		services.AddSingleton<ITextureAssetStore, TextureAssetStore>();
		services.AddSingleton<IMaterialAssetStore, MaterialAssetStore>();
		services.AddSingleton<IDataAssetStore, DataAssetStore>();
		services.AddSingleton<IMaterialAssetCreator, MaterialAssetCreator>();
		services.AddSingleton<IMaterialExtractionService, MaterialExtractionService>();
		services.AddSingleton<IDataAssetCreator, DataAssetCreator>();
		services.AddSingleton<ITerrainAssetCreator, TerrainAssetCreator>();
		services.AddSingleton<UnityPrefabImporter>();
		services.AddSingleton<UnitySceneImporter>();
		services.AddSingleton<IPrefabAssetCreator, PrefabAssetCreator>();
		services.AddSingleton<ITextureAssetImporter, TextureAssetImporter>();
		services.AddSingleton<IAudioAssetImporter, AudioAssetImporter>();
		services.AddSingleton<IFontAssetImporter, FontAssetImporter>();
		services.AddSingleton<IFontContentProvider, EditorFontContentProvider>();
		services.AddSingleton<ITextureSourceProvider, EditorTextureSourceProvider>();
		services.AddSingleton<EditorAudioContentProvider>();
		services.AddSingleton<IAudioContentProvider>(provider => provider.GetRequiredService<EditorAudioContentProvider>());
		services.AddSingleton<AudioService>();
		services.AddSingleton<IAudioService>(provider => provider.GetRequiredService<AudioService>());
		services.AddSingleton<IAudioRuntime>(provider => provider.GetRequiredService<AudioService>());
		services.AddSingleton<MusicPlayer>();
		services.AddSingleton<IMusicPlayer>(provider => provider.GetRequiredService<MusicPlayer>());
		services.AddSingleton<IAudioClipRuntimeResolver, AudioClipRuntimeResolver>();
		services.AddSingleton<IYarnProjectRuntimeResolver, YarnProjectRuntimeResolver>();
		services.AddSingleton<IMaterialImporter, MaterialImporter>();
		services.AddSingleton<IDataAssetRuntimeResolver, DataAssetRuntimeResolver>();
		services.AddSingleton<ITerrainAssetRuntimeResolver, TerrainAssetRuntimeResolver>();
		services.AddSingleton<IMaterialRuntimeAssetResolver, MaterialRuntimeAssetResolver>();
		services.AddSingleton<ITextureRuntimeAssetResolver, TextureRuntimeAssetResolver>();
		services.AddSingleton<IColorLookupTableRuntimeResolver, ColorLookupTableRuntimeAssetResolver>();
		services.AddSingleton<IComputeShaderRuntimeResolver, ComputeShaderRuntimeAssetResolver>();
		services.AddSingleton<IMeshRuntimeAssetResolver, MeshRuntimeAssetResolver>();
		services.AddSingleton<ISkeletonRuntimeAssetResolver, SkeletonRuntimeAssetResolver>();
		services.AddSingleton<IAnimationClipRuntimeAssetResolver, AnimationClipRuntimeAssetResolver>();
		services.AddSingleton<IAnimationAssetRuntimeResolver, AnimationAssetRuntimeResolver>();
		services.AddSingleton<IPrefabRuntimeAssetResolver, PrefabRuntimeAssetResolver>();
		services.AddSingleton<IPropertyDrawerRegistry, PropertyDrawerRegistry>();
		services.AddSingleton<TextureAssetEditor>();
		services.AddSingleton<AudioAssetEditor>();
		services.AddSingleton<TerrainAssetEditor>();
		services.AddSingleton<MaterialAssetEditor>();
		services.AddSingleton<VfxAssetEditor>();
		services.AddSingleton<DataAssetEditor>();
		services.AddSingleton<SceneStreamingSettingsService>();
		services.AddSingleton<SceneAssetEditor>();
		services.AddSingleton<PrefabAssetEditor>();
		services.AddSingleton<ModelAssetEditor>();
		services.AddSingleton<SkeletonAssetEditor>();
        services.AddSingleton<AnimationWindow>();
		services.AddSingleton<AnimationClipEditorSession>();
		services.AddSingleton<IEditorDocumentEditor>(provider => provider.GetRequiredService<AnimationClipEditorSession>());
		services.AddSingleton<IEditorDocument>(provider => provider.GetRequiredService<AnimationClipEditorSession>());
		services.AddSingleton<IEditorDocument>(provider => provider.GetRequiredService<AnimationWindow>());
		services.AddSingleton<IEditorAssetHandler, AnimationClipEditorAssetHandler>();
        foreach (var type in new[] { AssetType.AnimationGraph })
            services.AddSingleton<IEditorAssetHandler>(provider => new AnimationEditorAssetHandler(type,
                provider.GetRequiredService<AnimationWindow>(), provider.GetRequiredService<IEditorProjectService>(), provider.GetRequiredService<IProjectAssetPipelineService>()));
		services.AddSingleton<IEditorAssetHandler, TextureEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, AudioEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, YarnProjectEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, YarnScriptEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, ColorLookupTableEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, ComputeShaderEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, FontEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, MaterialEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, DataEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, TerrainEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, SceneEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, PrefabEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, ModelEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandler, SkeletonEditorAssetHandler>();
		services.AddSingleton<IEditorAssetHandlerRegistry, EditorAssetHandlerRegistry>();
		services.AddSingleton<IEditorWorkspaceService, EditorWorkspaceService>();
		services.AddSingleton<EditorWindowRegistry>();
		services.AddSingleton<IMenuBar, MenuBar>();
		services.AddSingleton<IImageLoader, ImageLoader>();
		services.AddSingleton<IAssetThumbnailLoader, AssetThumbnailLoader>();
		services.AddSingleton<IIconManager, IconManager>();
		services.AddSingleton<IGizmoLineRenderer, GizmoLineRenderer>();
		services.AddSingleton<IGizmoRenderer>(provider => provider.GetRequiredService<IGizmoLineRenderer>());
		services.AddSingleton<TerrainToolSettingsOverlay>();
		services.AddSingleton<TerrainBrushPreviewDecalController>();
		services.AddSingleton<ISceneAuthoringService, SceneAuthoringService>();
		services.AddSingleton<ISceneEntityTargetGuard, SceneEntityTargetGuard>();
		services.AddSingleton<EditorSceneEntityTargetDirectory>(provider => new EditorSceneEntityTargetDirectory(provider.GetRequiredService<IEditorProjectService>(), () => provider.GetRequiredService<IEditorSceneWorkspace>().CurrentScene));
		services.AddSingleton<Gameplay.ISceneEntityTargetDirectory>(provider => provider.GetRequiredService<EditorSceneEntityTargetDirectory>());
		services.AddSingleton<ITerrainAuthoringService, TerrainAuthoringService>();
		services.AddSingleton<TerrainTileAuthoringService>();
		services.AddSingleton<FoliageAuthoringService>();
		services.AddSingleton<FoliageTypeRuntimeCache>();
		services.AddSingleton<FoliageInstanceInspector>();
		services.AddSingleton<TerrainTileToolController>();
		services.AddSingleton<TerrainToolController>();
		services.AddSingleton<BoxColliderGizmoDrawer>();
		services.AddSingleton<SphereColliderGizmoDrawer>();
		services.AddSingleton<CapsuleColliderGizmoDrawer>();
		services.AddSingleton<PhysicsColliderGizmoOverlay>();
		services.AddSingleton<LightGizmoDrawer>();
		services.AddSingleton<CameraGizmoDrawer>();
		services.AddSingleton<EntityIconGizmoDrawer>();
		services.AddSingleton<TransformGizmoController>();
		services.AddSingleton<SceneSelectionController>();
		services.AddSingleton<SelectionOutlineController>();
		services.AddSingleton<EditorGui>();
		services.AddSingleton<ProjectSettingsWindow>();
		services.AddSingleton<EditorPreferencesWindow>();
		
		ConfigureEditorWindows(services);
	}

	private static void ConfigureEditorWindows(IServiceCollection services)
	{
		services.AddSingleton<ComponentsWindow>();
		services.AddSingleton<IComponentEditor>(provider => provider.GetRequiredService<ComponentsWindow>());
		services.AddSingleton<EntitiesWindow>();
		services.AddSingleton<AssetsWindow>();
		services.AddSingleton<AssetEditorWindow>();
		services.AddSingleton<MaterialImporterWindow>();
		services.AddSingleton<ProfilerWindow>();
		services.AddSingleton<NavigationWindow>();
		services.AddSingleton<CoroutinesWindow>();
		services.AddSingleton<ConsoleWindow>();
		services.AddSingleton(provider => new LogWindow(
			provider.GetRequiredService<IEditorLogStore>(),
			provider.GetRequiredService<IIconManager>()));
		services.AddSingleton<SceneWindow>();
		services.AddSingleton<AnimationClipViewportWindow>();
		services.AddSingleton<AnimationClipBonesWindow>();
		services.AddSingleton<AnimationClipInspectorWindow>();
		services.AddSingleton<AnimationClipTimelineWindow>();
	}
}
