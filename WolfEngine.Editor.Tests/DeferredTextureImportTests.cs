using Microsoft.Data.Sqlite;
using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.Importing;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// A pipeline without GPU texture compression, as in a tool that has no renderer, defers the textures that need it, and
/// the editor's pipeline imports them at its next refresh.
/// </summary>
[TestFixture]
public sealed class DeferredTextureImportTests
{
	private const string TexturePath = "Assets/Rock_Albedo.png";
	private const string MaterialPath = "Assets/Rock.mat.json";

	private string _root = string.Empty;

	[SetUp]
	public void SetUp()
	{
		_root = Path.Combine(Path.GetTempPath(), "WolfEngineDeferredTextureTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_root);
	}

	[TearDown]
	public void TearDown()
	{
		SqliteConnection.ClearAllPools();
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}
	}

	[Test]
	public void BcTextureWithoutGpu_IsDeferredUntilAPipelineWithGpuRefreshes()
	{
		var headless = CreatePipeline(compression: null);
		headless.InitializeProject(_root);
		var textureId = WriteTexture(TexturePath, TextureSemantic.BaseColor, new RgbaPixel(200, 120, 40));
		WriteMaterial(MaterialPath, textureId);

		var headlessDatabase = headless.RebuildProject(_root);

		Assert.That(headlessDatabase.Assets.Any(asset => asset.Id == textureId), Is.False);
		Assert.That(headlessDatabase.Assets.Count(asset => asset.Type == AssetType.Material), Is.EqualTo(1));
		Assert.That(
			headless.GetDependencies(_root).Any(dependency => dependency.ToNodeId == textureId),
			Is.True,
			"The material keeps its reference to the texture.");
		Assert.That(
			headless.GetDeferredSources(_root).Select(source => source.RelativeSourcePath),
			Is.EqualTo(new[] { TexturePath }));
		Assert.That(headless.GetDeferredSources(_root)[0].Reason, Does.Contain(nameof(TextureFormat.Bc1Unorm)));
		Assert.That(Directory.Exists(GetArtifactFolder(textureId)), Is.False);
		Assert.That(ReadTextureMeta(TexturePath).SubAssets.Single().NodeId, Is.EqualTo(textureId));

		Assert.That(headless.ReimportSource(_root, TexturePath), Is.EqualTo(AssetSourceImportStatus.Deferred));
		Assert.That(Directory.Exists(GetArtifactFolder(textureId)), Is.False);

		var compression = CreateBc1Compression();
		var editor = CreatePipeline(compression);
		var editorDatabase = editor.RefreshProjectIncremental(_root);

		compression.ReceivedWithAnyArgs(1).CompileBcTexture(default);
		var texture = editorDatabase.Assets.Single(asset => asset.Id == textureId);
		Assert.That(ReadRuntimeArtifact(texture).Format, Is.EqualTo(TextureFormat.Bc1Unorm));
		Assert.That(editor.GetDeferredSources(_root), Is.Empty);
	}

	[Test]
	public void ReimportingAnImportedBcTextureWithoutGpu_RemovesTheStaleImport()
	{
		var compression = CreateBc1Compression();
		var editor = CreatePipeline(compression);
		editor.InitializeProject(_root);
		var textureId = WriteTexture(TexturePath, TextureSemantic.BaseColor, new RgbaPixel(200, 120, 40));
		editor.RebuildProject(_root);
		Assert.That(Directory.Exists(GetArtifactFolder(textureId)), Is.True);

		WriteImage(TexturePath, new RgbaPixel(10, 220, 90));
		var headless = CreatePipeline(compression: null);
		var status = headless.ReimportSource(_root, TexturePath);

		Assert.That(status, Is.EqualTo(AssetSourceImportStatus.Deferred));
		Assert.That(headless.LoadDatabase(_root).Assets.Any(asset => asset.Id == textureId), Is.False);
		Assert.That(Directory.Exists(GetArtifactFolder(textureId)), Is.False);

		var refreshed = editor.RefreshProjectIncrementalWithChanges(_root);

		Assert.That(refreshed.ReimportedNodeIds, Does.Contain(textureId));
		compression.ReceivedWithAnyArgs(2).CompileBcTexture(default);
	}

	[Test]
	public void UncompressedTextureWithoutGpu_IsImported()
	{
		var headless = CreatePipeline(compression: null);
		headless.InitializeProject(_root);
		var textureId = WriteTexture("Assets/Height.png", TextureSemantic.Unknown, new RgbaPixel(128, 128, 128));

		var database = headless.RebuildProject(_root);

		Assert.That(database.Assets.Any(asset => asset.Id == textureId), Is.True);
		Assert.That(headless.GetDeferredSources(_root), Is.Empty);
	}

	private static IProjectAssetPipelineService CreatePipeline(ITextureGpuCompressionService? compression)
	{
		return new ProjectAssetPipelineService(
			new AssetPipelineIndex(),
			new AssetMetadataStore(),
			new StbImageLoader(),
			new DataAssetStore(),
			new MaterialAssetStore(),
			Substitute.For<IThreeDFileImporter>(),
			compression,
			new ProjectTypeCatalog(() => throw new InvalidOperationException("No gameplay types are needed.")));
	}

	/// <summary>Stands in for the GPU: returns a BC1 texture of the right size, with zeroed blocks.</summary>
	private static ITextureGpuCompressionService CreateBc1Compression()
	{
		var compression = Substitute.For<ITextureGpuCompressionService>();
		compression.CompileBcTexture(Arg.Any<ImportedTexture>()).Returns(call =>
		{
			var source = call.Arg<ImportedTexture>();
			var size = TextureFormatUtilities.GetMipDataSize(TextureFormat.Bc1Unorm, source.Width, source.Height);

			return new Texture(
				source.NameOrPath,
				source.Width,
				source.Height,
				source.IsSrgb,
				TextureFormat.Bc1Unorm,
				[new TextureMipData(source.Width, source.Height, new byte[size])]);
		});

		return compression;
	}

	/// <summary>Writes a PNG and the <c>.meta</c> that gives it a node id up front, the way generated textures are written.</summary>
	private Guid WriteTexture(string relativePath, TextureSemantic semantic, RgbaPixel color)
	{
		WriteImage(relativePath, color);
		var nodeId = Guid.NewGuid();
		var metadata = new AssetSourceMetaFile
		{
			SourceId = Guid.NewGuid(),
			ImporterId = AssetImporterIds.Texture,
			SubAssets =
			[
				new AssetSubAssetManifestEntry
				{
					Key = "main",
					NodeId = nodeId,
					Type = AssetType.Texture2D,
					Name = Path.GetFileNameWithoutExtension(relativePath)
				}
			]
		};
		metadata.SetImportSettings(new TextureImportSettings { TextureSemantic = semantic });
		new AssetMetadataStore().Save(GetAbsolutePath(relativePath) + ".meta", metadata);

		return nodeId;
	}

	private void WriteImage(string relativePath, RgbaPixel color)
	{
		var absolutePath = GetAbsolutePath(relativePath);
		Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
		new RgbaImage(8, 8, color).SavePng(absolutePath);
	}

	private void WriteMaterial(string relativePath, Guid albedoId)
	{
		new MaterialAssetStore().SaveAsset(GetAbsolutePath(relativePath), new MaterialAsset
		{
			MaterialType = MaterialAssetType.Opaque,
			Textures = new MaterialTextureAssignments
			{
				Albedo = new AssetRef<Texture> { NodeId = albedoId }
			}
		});
	}

	private AssetSourceMetaFile ReadTextureMeta(string relativePath)
	{
		return new AssetMetadataStore().Load(GetAbsolutePath(relativePath) + ".meta");
	}

	private Texture ReadRuntimeArtifact(AssetDatabaseEntry asset)
	{
		var artifact = asset.Artifacts.Single(entry => entry.Kind == "RuntimeTexture");

		return TextureArtifactSerializer.Read(Path.Combine(_root, artifact.RelativePath), asset.Name);
	}

	private string GetArtifactFolder(Guid nodeId)
	{
		return Path.Combine(AssetPipelinePaths.GetArtifactsRoot(_root), nodeId.ToString("D"));
	}

	private string GetAbsolutePath(string relativePath)
	{
		return Path.Combine(_root, relativePath.Replace('/', Path.DirectorySeparatorChar));
	}
}
