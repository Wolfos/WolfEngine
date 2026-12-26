using Microsoft.Extensions.DependencyInjection;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Editor;

/// <summary>
/// Registers the editor's project and asset services that need no window, renderer or GPU. The editor and
/// <see cref="HeadlessEditor"/> both register them here, so a project a tool opens gets the editor's pipeline.
/// </summary>
internal static class EditorProjectServices
{
	/// <summary>
	/// Registers the project service, the asset pipeline with its index and metadata store, the asset stores and
	/// creators, the runtime resolvers that loading scenes and prefabs needs, and the game build service.
	/// </summary>
	/// <remarks>
	/// The pipeline also needs the engine's image loader, shader provider and runtime artifact target, the editor
	/// tooling's importers, and a way to name gameplay types, such as <see cref="AddGameplayProjectTypes"/>. The caller
	/// registers those. A texture compression service is optional: without one, block-compressed textures are deferred.
	/// </remarks>
	public static IServiceCollection AddEditorProjectServices(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		services.AddSingleton<IAssetPipelineIndex, AssetPipelineIndex>();
		services.AddSingleton<IAssetMetadataStore, AssetMetadataStore>();
		services.AddSingleton<IMaterialTypeRegistry, MaterialTypeRegistry>();
		services.AddSingleton<IDataAssetStore, DataAssetStore>();
		services.AddSingleton<IMaterialAssetStore, MaterialAssetStore>();
		services.AddSingleton<IProjectAssetPipelineService, ProjectAssetPipelineService>();

		services.AddSingleton<IAssetInstanceRegistry, EditorAssetInstanceRegistry>();
		services.AddSingleton<IMeshRuntimeAssetResolver, MeshRuntimeAssetResolver>();
		services.AddSingleton<ISkeletonRuntimeAssetResolver, SkeletonRuntimeAssetResolver>();
		services.AddSingleton<IAnimationClipRuntimeAssetResolver, AnimationClipRuntimeAssetResolver>();
		services.AddSingleton<IAnimationAssetRuntimeResolver, AnimationAssetRuntimeResolver>();
		services.AddSingleton<IPrefabRuntimeAssetResolver, PrefabRuntimeAssetResolver>();
		services.AddSingleton<IDataAssetRuntimeResolver, DataAssetRuntimeResolver>();

		services.AddSingleton<IEditorProjectService, EditorProjectService>();
		services.AddSingleton<IEditorSceneSnapshotService, EditorSceneSnapshotService>();
		services.AddSingleton<IEditorSceneFactory, EditorSceneFactory>();
		services.AddSingleton<IPrefabAssetCreator, PrefabAssetCreator>();
		services.AddSingleton<IDataAssetCreator, DataAssetCreator>();
		services.AddSingleton<IMaterialAssetCreator, MaterialAssetCreator>();
		services.AddSingleton<ITerrainAssetCreator, TerrainAssetCreator>();
		services.AddSingleton<IGameBuildService, GameBuildService>();

		return services;
	}

	/// <summary>
	/// Names gameplay types the way the editor does, building and loading the open project's gameplay project the
	/// first time a gameplay type is needed.
	/// </summary>
	public static IServiceCollection AddGameplayProjectTypes(this IServiceCollection services)
	{
		ArgumentNullException.ThrowIfNull(services);

		services.AddSingleton<IGameplayAssemblyHost>(provider => new GameplayAssemblyHost(
			() => provider.GetRequiredService<IEditorProjectService>(),
			EngineContentLocator.FindCheckout(provider.GetRequiredService<EngineShaderOptions>().EngineContentRoot)));
		services.AddSingleton<IProjectTypeCatalog>(provider => new ProjectTypeCatalog(
			() => provider.GetRequiredService<IEditorProjectService>(),
			provider.GetRequiredService<IGameplayAssemblyHost>()));
		services.AddSingleton<IProjectTypeResolver>(provider =>
			(IProjectTypeResolver)provider.GetRequiredService<IProjectTypeCatalog>());

		return services;
	}

	/// <summary>Mounts the engine's built-in content into every project the project service opens.</summary>
	/// <param name="services">The services to add to.</param>
	/// <param name="engineContentRoot">The engine content folder, which holds <c>BuiltInContent/Assets</c>.</param>
	/// <param name="cacheRoot">Where the built-in content is imported to, or null for the cache the editor uses.</param>
	public static IServiceCollection AddEngineAssetMount(
		this IServiceCollection services,
		string engineContentRoot,
		string? cacheRoot = null)
	{
		ArgumentNullException.ThrowIfNull(services);
		ArgumentException.ThrowIfNullOrWhiteSpace(engineContentRoot);

		services.AddSingleton<IEngineAssetMountProvider>(provider => new EngineAssetMountProvider(
			engineContentRoot,
			provider.GetRequiredService<IProjectAssetPipelineService>(),
			provider.GetRequiredService<IRuntimeArtifactTargetProvider>(),
			cacheRoot));

		return services;
	}
}
