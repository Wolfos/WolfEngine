using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.Importing;

namespace WolfEngine.Editor.Tests;

/// <summary>A game tool opens a project through <see cref="HeadlessEditor"/> and gets the editor's asset pipeline.</summary>
[TestFixture]
public sealed class HeadlessEditorTests
{
	private const string MeshPath = "Assets/Triangle.obj";
	private const string MaterialPath = "Assets/Grey.mat.json";
	private const string TexturePath = "Assets/Rock_Albedo.png";

	private string _root = string.Empty;
	private string _engineAssetCache = string.Empty;

	[SetUp]
	public void SetUp()
	{
		var testRoot = Path.Combine(Path.GetTempPath(), "WolfEngineHeadlessEditorTests", Guid.NewGuid().ToString("N"));
		_root = Path.Combine(testRoot, "Project");
		_engineAssetCache = Path.Combine(testRoot, "EngineAssetCache");
		Directory.CreateDirectory(Path.Combine(_root, "Assets"));
		Directory.CreateDirectory(Path.Combine(_root, "Gameplay"));
		File.WriteAllText(Path.Combine(_root, "Gameplay", "Gameplay.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />");
		EditorProjectManifestFile.Save(_root, new EditorProjectManifest { GameplayProjectRelativePath = "Gameplay/Gameplay.csproj" });
	}

	[TearDown]
	public void TearDown()
	{
		SqliteConnection.ClearAllPools();
		var testRoot = Path.GetDirectoryName(_root)!;
		if (Directory.Exists(testRoot))
		{
			Directory.Delete(testRoot, recursive: true);
		}
	}

	[Test]
	public void Open_ImportsTheProjectAndDefersTexturesThatNeedTheGpu()
	{
		File.WriteAllText(GetAbsolutePath(MeshPath), "o Triangle\nv 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
		new MaterialAssetStore().SaveAsset(GetAbsolutePath(MaterialPath), new MaterialAsset { RoughnessFactor = 0.7f });
		WriteBaseColorTexture(TexturePath);

		using var editor = HeadlessEditor.Open(_root, CreateOptions());

		Assert.That(editor.ProjectRootPath, Is.EqualTo(Path.GetFullPath(_root)));
		Assert.That(editor.Project.HasOpenProject, Is.True);
		var assets = editor.Project.CurrentAssetDatabase.Assets;
		Assert.That(assets.Any(asset => asset.Type == AssetType.Mesh && asset.RelativeSourcePath == MeshPath), Is.True);
		Assert.That(assets.Any(asset => asset.Type == AssetType.Material && asset.RelativeSourcePath == MaterialPath), Is.True);
		Assert.That(
			editor.AssetPipeline.GetDeferredSources(editor.ProjectRootPath).Select(source => source.RelativeSourcePath),
			Is.EqualTo(new[] { TexturePath }));
		Assert.That(
			editor.Project.CurrentAssetCatalog.Mounts.Select(mount => mount.Id),
			Is.EquivalentTo(new[] { "project", "engine" }),
			"The engine's built-in content is mounted as in the editor.");
	}

	[Test]
	public void Open_ProvidesTheEditorsProjectServices()
	{
		using var editor = HeadlessEditor.Open(_root, CreateOptions());

		Assert.That(editor.Services.GetRequiredService<IEditorProjectService>(), Is.SameAs(editor.Project));
		Assert.That(editor.Services.GetRequiredService<IProjectAssetPipelineService>(), Is.SameAs(editor.AssetPipeline));
		Assert.That(editor.Services.GetService<IAssetMetadataStore>(), Is.Not.Null);
		Assert.That(editor.Services.GetService<IDataAssetStore>(), Is.Not.Null);
		Assert.That(editor.Services.GetService<IMaterialAssetStore>(), Is.Not.Null);
		Assert.That(editor.Services.GetService<IPrefabAssetCreator>(), Is.Not.Null);
		Assert.That(editor.Services.GetService<IGameBuildService>(), Is.Not.Null);
		Assert.That(editor.Create<ProjectTool>(), Is.Not.Null);
	}

	[Test]
	public void Open_WithAGameplayAssembly_NamesItsTypesTheWayTheEditorDoes()
	{
		using var editor = HeadlessEditor.Open(_root, CreateOptions());
		var types = editor.Services.GetRequiredService<IProjectTypeResolver>();

		var stableTypeId = types.GetStableTypeId(typeof(HeadlessEditorTests));

		Assert.That(stableTypeId, Is.EqualTo("gameplay:" + typeof(HeadlessEditorTests).FullName));
		Assert.That(types.TryResolveStableTypeId(stableTypeId, out var resolved), Is.True);
		Assert.That(resolved, Is.EqualTo(typeof(HeadlessEditorTests)));
		Assert.That(types.GetStableTypeId(typeof(MaterialAsset)), Is.EqualTo(typeof(MaterialAsset).AssemblyQualifiedName));
	}

	[Test]
	public void Open_WithoutAGameplayAssembly_LoadsGameplayTheWayTheEditorDoes()
	{
		var options = new HeadlessEditorOptions { EngineAssetCacheRoot = _engineAssetCache };

		using var editor = HeadlessEditor.Open(_root, options);

		Assert.That(editor.Services.GetService<IGameplayAssemblyHost>(), Is.Not.Null);
		Assert.That(editor.Services.GetRequiredService<IProjectTypeResolver>(), Is.InstanceOf<ProjectTypeCatalog>());
	}

	[Test]
	public void Services_CanAllBeConstructed([Values] bool referencesGameplayAssembly)
	{
		var options = new HeadlessEditorOptions
		{
			GameplayAssembly = referencesGameplayAssembly ? typeof(HeadlessEditorTests).Assembly : null,
			EngineAssetCacheRoot = _engineAssetCache
		};
		var services = HeadlessEditor.CreateServices(TestContext.CurrentContext.TestDirectory, options);

		// Dependency injection only uses public constructors, so a type whose constructor became internal can no longer
		// be built. Validating on build checks every registration's constructor without opening a project.
		var providerOptions = new ServiceProviderOptions
		{
			ValidateOnBuild = true
		};

		Assert.DoesNotThrow(() =>
		{
			using var provider = services.BuildServiceProvider(providerOptions);
		});
	}

	[Test]
	public void Services_AreAlsoRegisteredByTheEditor()
	{
		var options = new HeadlessEditorOptions
		{
			EngineAssetCacheRoot = _engineAssetCache
		};
		var headlessServices = HeadlessEditor.CreateServices(TestContext.CurrentContext.TestDirectory, options);
		var editorServices = new ServiceCollection();
		EditorApplication.AddEditorServices(editorServices, TestContext.CurrentContext.TestDirectory);

		var editorServiceTypes = editorServices.Select(service => service.ServiceType).ToHashSet();
		var missingFromEditor = headlessServices
			.Select(service => service.ServiceType)
			.Where(serviceType => editorServiceTypes.Contains(serviceType) == false)
			.Select(serviceType => serviceType.FullName)
			.ToList();

		Assert.That(missingFromEditor, Is.Empty, "A tool's project gets only services the editor has too.");
	}

	[Test]
	public void Open_AFolderThatIsNotAProject_Throws()
	{
		File.Delete(EditorProjectManifestFile.GetPath(_root));

		var exception = Assert.Throws<InvalidOperationException>(() => HeadlessEditor.Open(_root, CreateOptions()));

		Assert.That(exception!.Message, Does.Contain(EditorProjectManifestFile.FileName));
	}

	[Test]
	public void Dispose_ClosesTheProject()
	{
		var editor = HeadlessEditor.Open(_root, CreateOptions());
		var project = editor.Project;

		editor.Dispose();

		Assert.That(project.HasOpenProject, Is.False);
		Assert.Throws<ObjectDisposedException>(() => editor.Create<ProjectTool>());
	}

	private HeadlessEditorOptions CreateOptions()
	{
		return new HeadlessEditorOptions
		{
			GameplayAssembly = typeof(HeadlessEditorTests).Assembly,
			EngineAssetCacheRoot = _engineAssetCache
		};
	}

	private void WriteBaseColorTexture(string relativePath)
	{
		var absolutePath = GetAbsolutePath(relativePath);
		new RgbaImage(8, 8, new RgbaPixel(200, 120, 40)).SavePng(absolutePath);
		var metadata = new AssetSourceMetaFile
		{
			SourceId = Guid.NewGuid(),
			ImporterId = AssetImporterIds.Texture
		};
		metadata.SetImportSettings(new TextureImportSettings { TextureSemantic = TextureSemantic.BaseColor });
		new AssetMetadataStore().Save(absolutePath + ".meta", metadata);
	}

	private string GetAbsolutePath(string relativePath)
	{
		return Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
	}

	/// <summary>A tool built through <see cref="HeadlessEditor.Create{T}"/>, from a service the editor provides.</summary>
	private sealed class ProjectTool(IEditorProjectService project)
	{
		public IEditorProjectService Project { get; } = project;
	}
}
