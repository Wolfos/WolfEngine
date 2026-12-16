using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.Tooling;
using WolfEngine.Editor.UnityImport;
using WolfEngine.Importing;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Editor;

/// <summary>
/// A project opened with the editor's asset pipeline and none of its user interface: no window, renderer or GPU. Game
/// tools use it to import, author and build assets in code with the importers, asset database and metadata the editor
/// uses, so what they write opens in the editor unchanged.
/// </summary>
/// <remarks>
/// <para>
/// Opening a project refreshes its asset database as the editor does when it opens the project, upgrading old source
/// formats first. Run a tool with the editor closed: both write the project's <c>Library</c>.
/// </para>
/// <para>
/// Without a GPU, a texture that compresses to a block format is not imported. The pipeline defers it, keeping its
/// <c>.meta</c>, and the editor imports it when it next opens the project;
/// <see cref="IProjectAssetPipelineService.GetDeferredSources"/> lists the deferred sources. Materials and textures can't
/// be loaded as runtime instances for the same reason.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using var editor = HeadlessEditor.Open(projectRoot);
/// var metadata = editor.Services.GetRequiredService&lt;IAssetMetadataStore&gt;();
/// editor.Project.RefreshAssetSource("Assets/Characters/Hero.fbx");
/// </code>
/// </example>
public sealed class HeadlessEditor : IDisposable
{
	private readonly ServiceProvider _services;
	private readonly IGameplayAssemblyHost? _gameplayAssemblyHost;
	private bool _disposed;

	private HeadlessEditor(ServiceProvider services, string projectRootPath)
	{
		_services = services;
		_gameplayAssemblyHost = services.GetService<IGameplayAssemblyHost>();
		ProjectRootPath = projectRootPath;
		Project = services.GetRequiredService<IEditorProjectService>();
		AssetPipeline = services.GetRequiredService<IProjectAssetPipelineService>();
	}

	/// <summary>The full path of the open project's folder, which holds its <c>Assets</c> and <c>Library</c>.</summary>
	public string ProjectRootPath { get; }

	/// <summary>
	/// The editor's project and asset services: <see cref="IEditorProjectService"/>,
	/// <see cref="IProjectAssetPipelineService"/>, <see cref="IAssetMetadataStore"/>, <see cref="IDataAssetStore"/>,
	/// <see cref="IMaterialAssetStore"/>, <see cref="IProjectTypeResolver"/>, the asset creators and
	/// <see cref="IGameBuildService"/>.
	/// </summary>
	public IServiceProvider Services => _services;

	/// <summary>The open project: its paths, current asset database and asset file operations.</summary>
	public IEditorProjectService Project { get; }

	/// <summary>The project's asset import pipeline, which imports sources into the project's <c>Library</c>.</summary>
	public IProjectAssetPipelineService AssetPipeline { get; }

	/// <summary>Opens the project in <paramref name="projectRootPath"/>, refreshing its asset database.</summary>
	/// <param name="projectRootPath">The project folder, which holds the project manifest and the <c>Assets</c> folder.</param>
	/// <param name="options">How to load the gameplay types and where the engine's content is, or null for the defaults.</param>
	/// <exception cref="InvalidOperationException">The project could not be opened. The message says why.</exception>
	/// <exception cref="DirectoryNotFoundException">
	/// The engine's shaders and built-in content were not found; see <see cref="HeadlessEditorOptions.EngineContentRoot"/>.
	/// </exception>
	public static HeadlessEditor Open(string projectRootPath, HeadlessEditorOptions? options = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);
		options ??= new HeadlessEditorOptions();

		var engineContentRoot = string.IsNullOrWhiteSpace(options.EngineContentRoot)
			? EngineContentLocator.Find(AppContext.BaseDirectory, projectRootPath)
			: Path.GetFullPath(options.EngineContentRoot);
		var services = CreateServices(engineContentRoot, options).BuildServiceProvider();
		try
		{
			var project = services.GetRequiredService<IEditorProjectService>();
			if (project.OpenProject(projectRootPath, out var error) == false)
			{
				throw new InvalidOperationException(error);
			}

			return new HeadlessEditor(services, project.ProjectRootPath!);
		}
		catch
		{
			services.GetService<IGameplayAssemblyHost>()?.UnloadCurrent();
			services.Dispose();
			throw;
		}
	}

	/// <summary>
	/// Creates a <typeparamref name="T"/>, such as one of the Unity importers, resolving its constructor's parameters
	/// from <see cref="Services"/>.
	/// </summary>
	public T Create<T>() where T : notnull
	{
		ObjectDisposedException.ThrowIf(_disposed, this);

		return ActivatorUtilities.CreateInstance<T>(_services);
	}

	/// <summary>Closes the project, releasing its asset database, and unloads the gameplay assembly it loaded.</summary>
	public void Dispose()
	{
		if (_disposed) return;

		_disposed = true;
		Project.CloseProject();
		_gameplayAssemblyHost?.UnloadCurrent();
		_services.Dispose();
	}

	private static ServiceCollection CreateServices(string engineContentRoot, HeadlessEditorOptions options)
	{
		var services = new ServiceCollection();
		services.AddSingleton<EngineShaderCatalog>();
		services.AddSingleton<IRuntimeArtifactTargetProvider, RuntimeArtifactTargetProvider>();
		services.AddSingleton<IImageLoader, StbImageLoader>();
		services.AddEditorToolingShaders(new EngineShaderOptions { EngineContentRoot = engineContentRoot });
		services.AddEditorToolingImporter();

		services.AddSingleton<IAssetPipelineIndex, AssetPipelineIndex>();
		services.AddSingleton<IAssetMetadataStore, AssetMetadataStore>();
		services.AddSingleton<IMaterialTypeRegistry, MaterialTypeRegistry>();
		services.AddSingleton<IDataAssetStore, DataAssetStore>();
		services.AddSingleton<IMaterialAssetStore, MaterialAssetStore>();
		AddTypeResolution(services, options.GameplayAssembly);

		// No texture compression service: without a renderer, block-compressed textures are deferred to the editor.
		services.AddSingleton<IProjectAssetPipelineService, ProjectAssetPipelineService>();
		services.AddSingleton<IEngineAssetMountProvider>(provider => new EngineAssetMountProvider(
			engineContentRoot,
			provider.GetRequiredService<IProjectAssetPipelineService>(),
			provider.GetRequiredService<IRuntimeArtifactTargetProvider>(),
			options.EngineAssetCacheRoot));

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
		services.AddSingleton<UnityPrefabImporter>();
		services.AddSingleton<IGameBuildService, GameBuildService>();

		return services;
	}

	private static void AddTypeResolution(ServiceCollection services, Assembly? gameplayAssembly)
	{
		if (gameplayAssembly is not null)
		{
			// The tool references the gameplay assembly, so nothing builds or loads the gameplay project.
			services.AddSingleton<IProjectTypeCatalog>(provider => new ProjectTypeCatalog(
				() => provider.GetRequiredService<IEditorProjectService>()));
			services.AddSingleton<IProjectTypeResolver>(provider => new ReferencedGameplayTypeResolver(
				(IProjectTypeResolver)provider.GetRequiredService<IProjectTypeCatalog>(),
				gameplayAssembly));

			return;
		}

		services.AddSingleton<IGameplayAssemblyHost>(provider => new GameplayAssemblyHost(
			() => provider.GetRequiredService<IEditorProjectService>()));
		services.AddSingleton<IProjectTypeCatalog>(provider => new ProjectTypeCatalog(
			() => provider.GetRequiredService<IEditorProjectService>(),
			provider.GetRequiredService<IGameplayAssemblyHost>()));
		services.AddSingleton<IProjectTypeResolver>(provider =>
			(IProjectTypeResolver)provider.GetRequiredService<IProjectTypeCatalog>());
	}
}
