using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.Editor.UI;
using WolfEngine.Importing;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Tests;

public sealed class TextureGenerationTests
{
	private static readonly RgbaPixel Leaf = new(40, 160, 30);
	private static readonly RgbaPixel Bark = new(90, 60, 20);
	private static readonly RgbaPixel Matte = new(255, 255, 255, 0);

	private string _root = string.Empty;

	[SetUp]
	public void SetUp()
	{
		_root = Path.Combine(Path.GetTempPath(), "TextureGenerationTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(Path.Combine(_root, "Assets/Foliage"));
	}

	[TearDown]
	public void TearDown()
	{
		Directory.Delete(_root, true);
	}

	[Test]
	public void NearestSeedMapMatchesBruteForce()
	{
		const int width = 37;
		const int height = 23;
		var random = new Random(4);
		var seeds = Enumerable.Range(0, width * height).Where(_ => random.Next(40) == 0).ToHashSet();

		var map = NearestSeedMap.Build(width, height, seeds.Contains)!;

		for (var index = 0; index < width * height; index++)
		{
			var expected = seeds.Min(seed => DistanceSquared(index, seed, width));
			Assert.That(seeds, Does.Contain(map[index]));
			Assert.That(map.DistanceSquared(index), Is.EqualTo(expected), $"Pixel {index}");
		}
	}

	[Test]
	public void NearestSeedMapIsNullWithoutSeeds()
	{
		Assert.That(NearestSeedMap.Build(4, 4, _ => false), Is.Null);
	}

	[Test]
	public void PaddingExtendsTheNearestColourAndKeepsAlpha()
	{
		var image = new RgbaImage(64, 16, Matte);
		FillColumn(image, 10, Leaf);
		FillColumn(image, 50, Bark);

		var padded = AlphaEdgePadding.Apply(image);

		for (var y = 0; y < image.Height; y++)
		{
			for (var x = 0; x < image.Width; x++)
			{
				var expected = x <= 30 ? Leaf : Bark;
				Assert.That(padded[x, y], Is.EqualTo(expected with { A = image[x, y].A }), $"Pixel {x}, {y}");
			}
		}
	}

	[Test]
	public void PaddingRemovesTheMatteFromSoftEdgesButKeepsTranslucentColour()
	{
		var translucent = new RgbaPixel(10, 20, 200, 128);
		var image = new RgbaImage(32, 4, Matte);
		FillColumn(image, 5, Leaf);
		FillColumn(image, 6, new RgbaPixel(200, 220, 200, 100));
		FillColumn(image, 25, translucent);

		var padded = AlphaEdgePadding.Apply(image);

		Assert.Multiple(() =>
		{
			Assert.That(padded[6, 1], Is.EqualTo(Leaf with { A = 100 }));
			Assert.That(padded[25, 1], Is.EqualTo(translucent));
			Assert.That(padded[31, 1], Is.EqualTo(translucent with { A = 0 }));
		});
	}

	[Test]
	public void FlatColourGivesAFlatNormalMap()
	{
		var normals = NormalMapGenerator.Generate(new RgbaImage(16, 16, Bark));

		Assert.That(normals[8, 8], Is.EqualTo(new RgbaPixel(128, 128, 255)));
		Assert.That(normals[0, 0], Is.EqualTo(new RgbaPixel(128, 128, 255)));
	}

	[Test]
	public void NormalsLeanAwayFromABrightBumpWithGreenUp()
	{
		var image = new RgbaImage(64, 64, new RgbaPixel(0, 0, 0));
		for (var y = 24; y < 40; y++)
		{
			for (var x = 24; x < 40; x++)
			{
				image[x, y] = new RgbaPixel(255, 255, 255);
			}
		}

		var normals = NormalMapGenerator.Generate(image);

		Assert.Multiple(() =>
		{
			Assert.That(normals[24, 32].R, Is.LessThan(100), "left side leans left");
			Assert.That(normals[39, 32].R, Is.GreaterThan(156), "right side leans right");
			Assert.That(normals[32, 24].G, Is.GreaterThan(156), "top side leans up");
			Assert.That(normals[32, 39].G, Is.LessThan(100), "bottom side leans down");
		});
	}

	[Test]
	public void ACutoutSilhouetteLeavesNoRidgeInTheNormalMap()
	{
		var image = new RgbaImage(64, 64, Matte);
		for (var y = 0; y < 64; y++)
		{
			for (var x = 20; x < 44; x++)
			{
				image[x, y] = Leaf;
			}
		}

		var normals = NormalMapGenerator.Generate(image);

		Assert.That(normals[20, 32], Is.EqualTo(new RgbaPixel(128, 128, 255)));
	}

	[TestCase(GeneratedTextureKind.Alphas, "Assets/Foliage/Fern_Padded 1.tga", TextureSemantic.BaseColorTransparent, true)]
	[TestCase(GeneratedTextureKind.NormalMap, "Assets/Foliage/Fern_Normal.png", TextureSemantic.Normal, false)]
	public void GeneratesBesideTheSourceWithoutOverwriting(
		object kind,
		string expectedPath,
		TextureSemantic expectedSemantic,
		bool expectedCoverage)
	{
		var image = new RgbaImage(16, 16, Matte);
		FillColumn(image, 4, Leaf);
		var sourcePath = Path.Combine(_root, "Assets/Foliage/Fern.png");
		image.SavePng(sourcePath);
		var sourceBytes = File.ReadAllBytes(sourcePath);
		File.WriteAllText(Path.Combine(_root, "Assets/Foliage/Fern_Padded.tga"), "hand-made");
		var store = new AssetMetadataStore();
		var sourceMetadata = new AssetSourceMetaFile
		{
			SourceId = Guid.NewGuid(),
			ImporterId = AssetImporterIds.Texture
		};
		sourceMetadata.SetImportSettings(new TextureImportSettings
		{
			MaxResolution = 512,
			PreserveAlphaCoverage = true,
			AlphaCoverageCutoff = 0.3f
		});
		store.Save(AssetFileExtensions.GetMetaPath(sourcePath), sourceMetadata);
		var project = CreateProject();

		var result = Generate(project, store, CreateTextureEntry(), (GeneratedTextureKind)kind);

		Assert.That(result.Success, Is.True, result.ErrorMessage);
		project.Received(1).RefreshAssetSource(expectedPath);
		var metadata = store.Load(AssetFileExtensions.GetMetaPath(Path.Combine(_root, expectedPath)));
		var settings = metadata.GetImportSettingsOrDefault(() => new TextureImportSettings());
		Assert.Multiple(() =>
		{
			Assert.That(File.ReadAllBytes(sourcePath), Is.EqualTo(sourceBytes));
			Assert.That(File.ReadAllText(Path.Combine(_root, "Assets/Foliage/Fern_Padded.tga")), Is.EqualTo("hand-made"));
			Assert.That(metadata.SubAssets.Single().NodeId, Is.EqualTo(result.AssetId));
			Assert.That(settings.TextureSemantic, Is.EqualTo(expectedSemantic));
			Assert.That(settings.MaxResolution, Is.EqualTo(512));
			Assert.That(settings.PreserveAlphaCoverage, Is.EqualTo(expectedCoverage));
		});
	}

	[Test]
	public void PaddedColourSurvivesTheSavedTga()
	{
		var image = new RgbaImage(16, 16, Matte);
		FillColumn(image, 4, Leaf);
		image.SavePng(Path.Combine(_root, "Assets/Foliage/Fern.png"));

		Generate(CreateProject(), new AssetMetadataStore(), CreateTextureEntry(), GeneratedTextureKind.Alphas);

		var saved = RgbaImage.Load(Path.Combine(_root, "Assets/Foliage/Fern_Padded.tga"));
		Assert.That(saved[15, 15], Is.EqualTo(Leaf with { A = 0 }));
	}

	[Test]
	public void TgaKeepsEveryPixelAndDeclaresItsAlpha()
	{
		var image = new RgbaImage(301, 47);
		new Random(7).NextBytes(image.Pixels);
		FillColumn(image, 20, Matte);
		image.Pixels.AsSpan(0, 301 * 4 * 3).Fill(90);
		var path = Path.Combine(_root, "Noise.tga");

		image.SaveTga(path);

		var header = File.ReadAllBytes(path).AsSpan(0, 18).ToArray();
		Assert.Multiple(() =>
		{
			Assert.That(RgbaImage.Load(path).Pixels, Is.EqualTo(image.Pixels));
			Assert.That(header[16], Is.EqualTo(32), "bits per pixel");
			Assert.That(header[17] & 0x0F, Is.EqualTo(8), "alpha bits");
		});
	}

	[Test]
	public void AlphasFailWithoutTransparencyAndWriteNothing()
	{
		new RgbaImage(8, 8, Leaf).SavePng(Path.Combine(_root, "Assets/Foliage/Fern.png"));

		var result = Generate(CreateProject(), new AssetMetadataStore(), CreateTextureEntry(), GeneratedTextureKind.Alphas);

		Assert.That(result.Success, Is.False);
		Assert.That(result.ErrorMessage, Does.Contain("no transparent pixels"));
		Assert.That(Directory.GetFiles(_root, "*", SearchOption.AllDirectories), Has.Length.EqualTo(1));
	}

	[Test]
	public void OnlyWritable2DTexturesWithTheirOwnSourceCanBeUsed()
	{
		var project = CreateProject();
		var service = new TextureGenerationService(project, new AssetMetadataStore(), new EditorOperationService());
		var embedded = CreateTextureEntry();
		embedded.IsGenerated = true;
		var readOnly = CreateTextureEntry();
		project.IsAssetReadOnly(readOnly.Id).Returns(true);

		Assert.Multiple(() =>
		{
			Assert.That(service.CanGenerate(CreateTextureEntry()), Is.True);
			Assert.That(service.CanGenerate(embedded), Is.False);
			Assert.That(service.CanGenerate(readOnly), Is.False);
			Assert.That(service.CanGenerate(CreateTextureEntry(isHdr: true)), Is.False);
			Assert.That(service.CanGenerate(CreateTextureEntry(TextureDimension.Cube)), Is.False);
		});
	}

	private IEditorProjectService CreateProject()
	{
		var project = Substitute.For<IEditorProjectService>();
		project.GetAbsolutePath(Arg.Any<string>()).Returns(call => Path.Combine(_root, call.Arg<string>()));
		project.GetAbsoluteAssetPath(Arg.Any<Guid>(), Arg.Any<string>())
			.Returns(call => Path.Combine(_root, call.ArgAt<string>(1)));
		project.IsAssetReadOnly(Arg.Any<Guid>()).Returns(false);

		return project;
	}

	private static EditorAssetCreationResult Generate(
		IEditorProjectService project,
		IAssetMetadataStore store,
		AssetDatabaseEntry asset,
		GeneratedTextureKind kind)
	{
		var operations = new EditorOperationService();
		var service = new TextureGenerationService(project, store, operations);
		EditorAssetCreationResult? result = null;
		service.Generate(asset, kind, value => result = value);

		SpinWait.SpinUntil(
			() =>
			{
				operations.Update();

				return result is not null;
			},
			TimeSpan.FromSeconds(30));

		return result ?? throw new TimeoutException("Generation did not finish.");
	}

	private static AssetDatabaseEntry CreateTextureEntry(
		TextureDimension dimension = TextureDimension.Texture2D,
		bool isHdr = false)
	{
		var entry = new AssetDatabaseEntry
		{
			Id = Guid.NewGuid(),
			SourceId = Guid.NewGuid(),
			Type = AssetType.Texture2D,
			Name = "Fern",
			RelativeSourcePath = "Assets/Foliage/Fern.png"
		};
		entry.SetSummary(new TextureAssetSummary
		{
			Dimension = dimension,
			IsHdr = isHdr
		});

		return entry;
	}

	private static void FillColumn(RgbaImage image, int x, RgbaPixel pixel)
	{
		for (var y = 0; y < image.Height; y++)
		{
			image[x, y] = pixel;
		}
	}

	private static long DistanceSquared(int left, int right, int width)
	{
		long deltaX = (left % width) - (right % width);
		long deltaY = (left / width) - (right / width);

		return (deltaX * deltaX) + (deltaY * deltaY);
	}
}
