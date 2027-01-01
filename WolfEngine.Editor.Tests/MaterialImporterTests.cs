using System.Reflection;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Importing;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class MaterialImporterTests
{
	[Test]
	public void MaterialAssetStore_UvTransformDefaultsToIdentityAndRoundTrips()
	{
		using var tempDirectory = new TempDirectory();
		var path = Path.Combine(tempDirectory.Path, "tiling.mat.json");
		var store = new MaterialAssetStore();
		var legacyJson = JsonNode.Parse(JsonSerializer.Serialize(store.CreateDefault(), AssetJson.SerializerOptions))!.AsObject();
		legacyJson.Remove(nameof(MaterialAsset.UvOffsetScale));
		File.WriteAllText(path, legacyJson.ToJsonString());
		var material = store.LoadAsset(path);
		Assert.That(material.UvOffsetScale, Is.EqualTo(new Vector4(0, 0, 1, 1)));
		material.UvOffsetScale = new Vector4(0.25f, -0.5f, 4, 2);
		store.SaveAsset(path, material);
		Assert.That(store.LoadAsset(path).UvOffsetScale, Is.EqualTo(material.UvOffsetScale));
	}

	[TestCase(MaterialAssetType.Opaque, TextureSemantic.BaseColor)]
	[TestCase(MaterialAssetType.AlphaTest, TextureSemantic.BaseColorTransparent)]
	[TestCase(MaterialAssetType.AlphaBlend, TextureSemantic.BaseColorTransparent)]
	public void ImportMaterial_WritesExpectedTextureSemantics(MaterialAssetType materialType, TextureSemantic expectedAlbedoSemantic)
	{
		using var tempDirectory = new TempDirectory();
		var projectRoot = tempDirectory.Path;
		var projectService = new TestProjectService(projectRoot);
		var metadataStore = new AssetMetadataStore();
		var materialStore = new MaterialAssetStore();
		var importer = new MaterialImporter(projectService, materialStore, metadataStore);

		var sourceDirectory = Path.Combine(projectRoot, "SourceTextures");
		Directory.CreateDirectory(sourceDirectory);
		var albedoPath = CreateTexture(sourceDirectory, "albedo.png", new RgbaPixel(255, 0, 0, 255));
		var normalPath = CreateTexture(sourceDirectory, "normal.png", new RgbaPixel(128, 128, 255, 255));
		var metallicPath = CreateTexture(sourceDirectory, "metallic.png", new RgbaPixel(0, 0, 64, 255));
		var roughnessPath = CreateTexture(sourceDirectory, "roughness.png", new RgbaPixel(0, 128, 0, 255));
		var emissivePath = CreateTexture(sourceDirectory, "emissive.png", new RgbaPixel(16, 32, 64, 255));
		var occlusionPath = CreateTexture(sourceDirectory, "occlusion.png", new RgbaPixel(200, 0, 0, 255));

		var result = importer.ImportMaterial(new MaterialImportRequest
		{
			MaterialName = $"Material_{materialType}",
			MaterialType = materialType,
			AlbedoPath = albedoPath,
			NormalPath = normalPath,
			MetallicPath = metallicPath,
			RoughnessPath = roughnessPath,
			EmissivePath = emissivePath,
			OcclusionPath = occlusionPath
		});

		Assert.That(result.Success, Is.True, result.ErrorMessage);
		Assert.That(projectService.ReloadCalls, Is.EqualTo(1));

		var importDirectory = Path.Combine(projectRoot, "Assets", "Imported", $"Material_{materialType}");
		AssertTextureSemantic(metadataStore, Path.Combine(importDirectory, $"Material_{materialType}_Albedo.png.meta"), expectedAlbedoSemantic);
		AssertTextureSemantic(metadataStore, Path.Combine(importDirectory, $"Material_{materialType}_Normal.png.meta"), TextureSemantic.Normal);
		AssertTextureSemantic(metadataStore, Path.Combine(importDirectory, $"Material_{materialType}_ORM.png.meta"), TextureSemantic.MetallicRoughness);
		AssertTextureSemantic(metadataStore, Path.Combine(importDirectory, $"Material_{materialType}_Emissive.png.meta"), TextureSemantic.Emissive);
	}

	[Test]
	public void ImportMaterial_WithoutAMetallicMap_IsNotMetal()
	{
		using var tempDirectory = new TempDirectory();
		var roughnessPath = CreateTexture(tempDirectory.Path, "roughness.png", new RgbaPixel(0, 128, 0, 255));

		var (material, orm) = Import(tempDirectory.Path, new MaterialImportRequest
		{
			MaterialName = "Snow",
			RoughnessPath = roughnessPath
		});

		Assert.That(orm![0, 0], Is.EqualTo(new RgbaPixel(255, 128, 0, 255)));
		Assert.That(material.MetallicFactor, Is.EqualTo(1.0f), "the texture holds the value, so the factor leaves it alone");
	}

	[Test]
	public void ImportMaterial_WithoutAMetallicMap_IsMetalWhenThatIsTheDefault()
	{
		using var tempDirectory = new TempDirectory();
		var occlusionPath = CreateTexture(tempDirectory.Path, "occlusion.png", new RgbaPixel(200, 0, 0, 255));

		var (_, orm) = Import(tempDirectory.Path, new MaterialImportRequest
		{
			MaterialName = "Steel",
			OcclusionPath = occlusionPath,
			MetallicDefault = true
		});

		Assert.That(orm![0, 0], Is.EqualTo(new RgbaPixel(200, 255, 255, 255)));
	}

	[Test]
	public void ImportMaterial_WithAMetallicMap_IgnoresTheDefault()
	{
		using var tempDirectory = new TempDirectory();
		var metallicPath = CreateTexture(tempDirectory.Path, "metallic.png", new RgbaPixel(0, 0, 64, 255));
		var roughnessPath = CreateTexture(tempDirectory.Path, "roughness.png", new RgbaPixel(0, 128, 0, 255));

		var (_, orm) = Import(tempDirectory.Path, new MaterialImportRequest
		{
			MaterialName = "Mapped",
			MetallicPath = metallicPath,
			RoughnessPath = roughnessPath,
			MetallicDefault = true
		});

		Assert.That(orm![0, 0], Is.EqualTo(new RgbaPixel(255, 128, 64, 255)));
	}

	[TestCase(false, 0.0f)]
	[TestCase(true, 1.0f)]
	public void ImportMaterial_WithoutAnOrmTexture_KeepsTheDefaultInTheFactor(bool metallicDefault, float expectedFactor)
	{
		using var tempDirectory = new TempDirectory();
		var albedoPath = CreateTexture(tempDirectory.Path, "albedo.png", new RgbaPixel(255, 0, 0, 255));

		var (material, orm) = Import(tempDirectory.Path, new MaterialImportRequest
		{
			MaterialName = "Plain",
			AlbedoPath = albedoPath,
			MetallicDefault = metallicDefault
		});

		Assert.That(orm, Is.Null);
		Assert.That(material.MetallicFactor, Is.EqualTo(expectedFactor));
	}

	/// <summary>Imports a material into a project and loads what was written; the ORM texture is null if there is none.</summary>
	private static (MaterialAsset Material, RgbaImage? Orm) Import(string projectRoot, MaterialImportRequest request)
	{
		var store = new MaterialAssetStore();
		var importer = new MaterialImporter(new TestProjectService(projectRoot), store, new AssetMetadataStore());

		var result = importer.ImportMaterial(request);
		Assert.That(result.Success, Is.True, result.ErrorMessage);

		var folder = Path.Combine(projectRoot, "Assets", "Imported", request.MaterialName);
		var ormPath = Path.Combine(folder, $"{request.MaterialName}_ORM.png");
		return (
			store.LoadAsset(Path.Combine(folder, $"{request.MaterialName}{MaterialAsset.FileExtension}")),
			File.Exists(ormPath) ? RgbaImage.Load(ormPath) : null);
	}

	[Test]
	public void ProjectAssetPipelineService_CreateOrmImportedTexture_PacksOcclusionRoughnessAndMetallic()
	{
		var metallicRoughness = new ImportedTexture(
			"mr.png",
			1,
			1,
			false,
			TextureSemantic.MetallicRoughness,
			[new TextureMipData(1, 1, [11, 128, 64, 255])]);
		var occlusion = new ImportedTexture(
			"ao.png",
			1,
			1,
			false,
			TextureSemantic.Occlusion,
			[new TextureMipData(1, 1, [200, 7, 9, 255])]);

		var ormTexture = CreateOrmTexture(metallicRoughness, occlusion, null);

		Assert.That(ormTexture.Semantic, Is.EqualTo(TextureSemantic.MetallicRoughness));
		Assert.That(ormTexture.PixelData, Is.EqualTo(new byte[] { 200, 128, 64, 255 }));
	}

	[Test]
	public void ProjectAssetPipelineService_CreateOrmImportedTexture_PacksClearCoatStrengthIntoAlpha()
	{
		// The coat's texture is half the size of the others, so each of its texels covers two of theirs.
		var metallicRoughness = new ImportedTexture(
			"mr.png",
			2,
			1,
			false,
			TextureSemantic.MetallicRoughness,
			[new TextureMipData(2, 1, [0, 128, 64, 255, 0, 32, 16, 255])]);
		var clearCoat = new ImportedTexture(
			"coat.png",
			1,
			1,
			false,
			TextureSemantic.Occlusion,
			[new TextureMipData(1, 1, [90, 7, 9, 255])]);

		var ormTexture = CreateOrmTexture(metallicRoughness, null, clearCoat);

		Assert.That(ormTexture.PixelData, Is.EqualTo(new byte[] { 255, 128, 64, 90, 255, 32, 16, 90 }));
	}

	[Test]
	public void ProjectAssetPipelineService_CreateOrmImportedTexture_FromOnlyAClearCoatLeavesTheFactorsAlone()
	{
		var clearCoat = new ImportedTexture(
			"coat.png",
			2,
			1,
			false,
			TextureSemantic.Occlusion,
			[new TextureMipData(2, 1, [0, 0, 0, 255, 255, 0, 0, 255])]);

		var ormTexture = CreateOrmTexture(null, null, clearCoat);

		Assert.That(ormTexture.PixelData, Is.EqualTo(new byte[] { 255, 255, 255, 0, 255, 255, 255, 255 }));
	}

	[TestCase(true, 47)]
	[TestCase(false, 255)]
	public void GltfOrm_UsesRedOnlyWhenOcclusionIsDeclared(bool hasOcclusion, int expectedRed)
	{
		using var directory = new TempDirectory();
		CreateTexture(directory.Path, "packed.png", new RgbaPixel(47, 125, 201, 255));

		var document = JsonNode.Parse(CreateClearCoatGltf())!;
		document["images"]![0]!["uri"] = "packed.png";
		var material = document["materials"]![1]!;
		var pbr = material["pbrMetallicRoughness"]!;
		pbr["metallicRoughnessTexture"] = new JsonObject { ["index"] = 0 };

		if (hasOcclusion)
		{
			material["occlusionTexture"] = new JsonObject { ["index"] = 0 };
		}

		var path = Path.Combine(directory.Path, "packed.gltf");
		File.WriteAllText(path, document.ToJsonString());

		IThreeDFileImporter importer = new ThreeDFileImporter(new StbImageLoader());
		var scene = importer.Import(path, 1.0f);
		var imported = scene.Materials.Single(item => item.MetallicRoughnessTextureIndex.HasValue);
		var roughness = scene.Textures[imported.MetallicRoughnessTextureIndex!.Value];
		ImportedTexture? occlusion = imported.OcclusionTextureIndex is int index ? scene.Textures[index] : null;

		var packed = CreateOrmTexture(roughness, occlusion, null);

		Assert.That(packed.PixelData[..4], Is.EqualTo(new byte[] { (byte)expectedRed, 125, 201, 255 }));
	}

	[Test]
	public void ThreeDFileImporter_GltfClearCoat_ReachesTheImportedMaterial()
	{
		using var tempDirectory = new TempDirectory();
		CreateTexture(tempDirectory.Path, "coat.png", new RgbaPixel(128, 0, 0, 255));
		var path = Path.Combine(tempDirectory.Path, "coated.gltf");
		File.WriteAllText(path, CreateClearCoatGltf());
		IThreeDFileImporter importer = new ThreeDFileImporter(new StbImageLoader());

		var scene = importer.Import(path, 1.0f);

		var coated = scene.Materials.Single(material => material.ClearCoatFactor > 0.0f);
		Assert.That(coated.ClearCoatFactor, Is.EqualTo(0.8f).Within(1e-5f));
		Assert.That(coated.ClearCoatRoughnessFactor, Is.EqualTo(0.15f).Within(1e-5f));
		Assert.That(coated.RoughnessFactor, Is.EqualTo(0.6f).Within(1e-5f));
		Assert.That(coated.ClearCoatTextureIndex, Is.Not.Null);
		Assert.That(scene.Textures[coated.ClearCoatTextureIndex!.Value].PixelData[0], Is.EqualTo(128));

		var plain = scene.Materials.First(material => material.ClearCoatFactor == 0.0f);
		Assert.That(plain.ClearCoatTextureIndex, Is.Null);
	}

	/// <summary>Two triangles: one with a textured clear coat and one with a plain material.</summary>
	private static string CreateClearCoatGltf()
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		float[] positions = [0, 0, 0, 1, 0, 0, 0, 1, 0];
		float[] normals = [0, 0, 1, 0, 0, 1, 0, 0, 1];
		float[] uvs = [0, 0, 1, 0, 0, 1];
		foreach (var value in positions.Concat(normals).Concat(uvs))
		{
			writer.Write(value);
		}

		writer.Flush();
		var buffer = Convert.ToBase64String(stream.ToArray());

		return $$"""
			{
				"asset": { "version": "2.0" },
				"extensionsUsed": ["KHR_materials_clearcoat"],
				"scene": 0,
				"scenes": [{ "nodes": [0] }],
				"nodes": [{ "mesh": 0 }],
				"meshes": [{
					"primitives": [
						{ "attributes": { "POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2 }, "material": 0 },
						{ "attributes": { "POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2 }, "material": 1 }
					]
				}],
				"materials": [
					{
						"name": "Coated",
						"pbrMetallicRoughness": { "roughnessFactor": 0.6 },
						"extensions": {
							"KHR_materials_clearcoat": {
								"clearcoatFactor": 0.8,
								"clearcoatRoughnessFactor": 0.15,
								"clearcoatTexture": { "index": 0 }
							}
						}
					},
					{ "name": "Plain", "pbrMetallicRoughness": { "roughnessFactor": 0.4 } }
				],
				"textures": [{ "source": 0 }],
				"images": [{ "uri": "coat.png" }],
				"accessors": [
					{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0, 0, 0], "max": [1, 1, 0] },
					{ "bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC3" },
					{ "bufferView": 2, "componentType": 5126, "count": 3, "type": "VEC2" }
				],
				"bufferViews": [
					{ "buffer": 0, "byteOffset": 0, "byteLength": 36 },
					{ "buffer": 0, "byteOffset": 36, "byteLength": 36 },
					{ "buffer": 0, "byteOffset": 72, "byteLength": 24 }
				],
				"buffers": [{ "byteLength": 96, "uri": "data:application/octet-stream;base64,{{buffer}}" }]
			}
			""";
	}

	private static ImportedTexture CreateOrmTexture(
		ImportedTexture? metallicRoughness,
		ImportedTexture? occlusion,
		ImportedTexture? clearCoat)
	{
		var method = typeof(ProjectAssetPipelineService).GetMethod(
			"CreateOrmImportedTexture",
			BindingFlags.NonPublic | BindingFlags.Static)
			?? throw new AssertionException("CreateOrmImportedTexture method was not found.");

		return (ImportedTexture)method.Invoke(null, [metallicRoughness, occlusion, clearCoat, 0])!;
	}

	private static void AssertTextureSemantic(AssetMetadataStore metadataStore, string metaPath, TextureSemantic expectedSemantic)
	{
		var metadata = metadataStore.Load(metaPath);
		Assert.That(metadata.TryGetImportSettings<TextureImportSettings>(out var settings), Is.True);
		Assert.That(settings.TextureSemantic, Is.EqualTo(expectedSemantic));
	}

	private static string CreateTexture(string directory, string fileName, RgbaPixel color)
	{
		var path = Path.Combine(directory, fileName);
		var image = new RgbaImage(2, 2, color);
		image.SavePng(path);
		return path;
	}

	private sealed class TestProjectService : IEditorProjectService
	{
		private readonly string _projectRootPath;

		public TestProjectService(string projectRootPath)
		{
			_projectRootPath = projectRootPath;
			Directory.CreateDirectory(Path.Combine(projectRootPath, AssetPipelinePaths.AssetsFolderName));
			Directory.CreateDirectory(Path.Combine(projectRootPath, AssetPipelinePaths.LibraryFolderName));
		}

		public int ReloadCalls { get; private set; }
		public bool HasOpenProject => true;
		public string? ProjectRootPath => _projectRootPath;
		public string? AssetsPath => Path.Combine(_projectRootPath, AssetPipelinePaths.AssetsFolderName);
		public string? LibraryPath => Path.Combine(_projectRootPath, AssetPipelinePaths.LibraryFolderName);
		public string? DatabasePath => LibraryPath;
		public string? GameplayProjectRelativePath => null;
		public string? GameplayProjectPath => null;
		public AssetDatabase CurrentAssetDatabase { get; } = new();

		public bool CreateProject(string parentFolder, string projectName, out string errorMessage) => throw new NotSupportedException();
		public bool OpenProject(string projectRoot, out string errorMessage) => throw new NotSupportedException();
		public void CloseProject() => throw new NotSupportedException();

		public AssetDatabaseRefreshResult ReloadAssetDatabase()
		{
			ReloadCalls++;
			return AssetDatabaseRefreshResult.Empty;
		}

		public void ReloadAssetDatabaseFromIndex() => throw new NotSupportedException();
		public AssetSourceImportStatus RefreshAssetSource(string relativeSourcePath) => throw new NotSupportedException();
		public void SaveAssetDatabase(AssetDatabase database) => throw new NotSupportedException();
		public AssetDatabase CloneCurrentAssetDatabase() => throw new NotSupportedException();
		public bool TryGetAsset(Guid assetId, out AssetDatabaseEntry asset) => throw new NotSupportedException();
		public string GetAbsolutePath(string relativePath) => Path.Combine(_projectRootPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
		public void DeleteAssetSource(string relativeSourcePath) => throw new NotSupportedException();
		public void DeleteFolder(string relativeFolderPath) => throw new NotSupportedException();
		public string RenameAssetSource(string relativeSourcePath, string newName) => throw new NotSupportedException();
		public string RenameFolder(string relativeFolderPath, string newName) => throw new NotSupportedException();
		public string MoveAssetSourceToFolder(string relativeSourcePath, string targetFolderPath) => throw new NotSupportedException();
		public string MoveFolderToFolder(string relativeFolderPath, string targetFolderPath) => throw new NotSupportedException();
		public string CreateFolder(string parentFolderPath, string folderName) => throw new NotSupportedException();
	}

	private sealed class TempDirectory : IDisposable
	{
		public TempDirectory()
		{
			Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WolfEngineTests", Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(Path);
		}

		public string Path { get; }

		public void Dispose()
		{
			if (Directory.Exists(Path))
			{
				Directory.Delete(Path, recursive: true);
			}
		}
	}
}
