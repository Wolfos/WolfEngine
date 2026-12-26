using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Tests;

/// <summary>Saving edited terrain tiles: only the edited tiles' files change, and old one-heightmap files convert.</summary>
[TestFixture]
public sealed class TerrainTilePersistenceTests
{
	private string _directory = string.Empty;

	[SetUp]
	public void SetUp()
	{
		_directory = Path.Combine(Path.GetTempPath(), "wolf-terrain-persistence-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_directory);
	}

	[TearDown]
	public void TearDown()
	{
		AssetDatabase.ClearInstanceRegistry();
		if (Directory.Exists(_directory))
		{
			Directory.Delete(_directory, recursive: true);
		}
	}

	[Test]
	public void Save_WritesOnlyDirtyTilesAndTheHeader()
	{
		var assetId = Guid.NewGuid();
		var path = Path.Combine(_directory, "Grid.terrain");
		var terrain = new TerrainAsset("Grid", 5, 5, 4, 4);
		terrain.AddTile(TerrainTileCoordinate.Origin);
		terrain.AddTile(new TerrainTileCoordinate(1, 0));
		TerrainAssetSerializer.Write(path, terrain);
		var untouchedPath = TerrainAssetSerializer.GetTilePath(path, TerrainTileCoordinate.Origin);
		var untouchedWriteTime = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
		File.SetLastWriteTimeUtc(untouchedPath, untouchedWriteTime);
		using var registry = new SingleAssetRegistry(assetId, terrain);
		var persistence = CreatePersistence(assetId, path);

		var edited = terrain.GetTile(new TerrainTileCoordinate(1, 0));
		edited.WriteHeights(2, 2, 1, 1, [40000]);
		var added = terrain.AddTile(new TerrainTileCoordinate(1, 1));
		persistence.RecordPendingTerrainTileStates([edited.CaptureSnapshot(assetId), added.CaptureSnapshot(assetId)]);
		persistence.SaveDirtyTerrainAssets();

		Assert.That(File.GetLastWriteTimeUtc(untouchedPath), Is.EqualTo(untouchedWriteTime), "A tile nobody edited keeps its file.");
		var loaded = TerrainAssetSerializer.Read(path, "Grid");
		Assert.That(loaded.TileCount, Is.EqualTo(3));
		Assert.That(loaded.GetTile(new TerrainTileCoordinate(1, 0)).ReadHeight(2, 2), Is.EqualTo(40000));
	}

	[Test]
	public void Save_AfterTheTerrainWasLoadedAgain_WritesAHeaderThatMatchesTheTiles()
	{
		var assetId = Guid.NewGuid();
		var path = Path.Combine(_directory, "Grid.terrain");
		var terrain = new TerrainAsset("Grid", 5, 5, 4, 4);
		terrain.AddTile(TerrainTileCoordinate.Origin);
		TerrainAssetSerializer.Write(path, terrain);
		using var registry = new SingleAssetRegistry(assetId, TerrainAssetSerializer.Read(path, "Grid"));
		var persistence = CreatePersistence(assetId, path);

		terrain.ResizeMaps(9, 8);
		terrain.AddTile(new TerrainTileCoordinate(1, 0));
		persistence.RecordPendingTerrainTileStates(terrain.CaptureTileSnapshots(assetId));
		persistence.SaveDirtyTerrainAssets();

		var loaded = TerrainAssetSerializer.Read(path, "Grid");
		Assert.That(loaded.HeightmapWidth, Is.EqualTo(9));
		Assert.That(loaded.LayerMapWidth, Is.EqualTo(8));
		Assert.That(loaded.TileCount, Is.EqualTo(2));
	}

	[Test]
	public void Save_ConvertsAOneHeightmapTerrainAndUndoOfAnAddedTileDeletesItsFile()
	{
		var assetId = Guid.NewGuid();
		var path = Path.Combine(_directory, "Legacy.terrain");
		File.WriteAllBytes(path, WriteLegacyTerrain());
		var terrain = TerrainAssetSerializer.Read(path, "Legacy");
		using var registry = new SingleAssetRegistry(assetId, terrain);
		var persistence = CreatePersistence(assetId, path);

		var origin = terrain.GetTile(TerrainTileCoordinate.Origin);
		origin.WriteHeights(0, 0, 1, 1, [1234]);
		var absent = terrain.CaptureTileSnapshot(assetId, new TerrainTileCoordinate(0, 1));
		terrain.AddTile(new TerrainTileCoordinate(0, 1));
		persistence.RecordPendingTerrainTileStates([origin.CaptureSnapshot(assetId), terrain.CaptureTileSnapshot(assetId, new TerrainTileCoordinate(0, 1))]);
		persistence.SaveDirtyTerrainAssets();

		Assert.That(TerrainAssetSerializer.IsLegacyFormat(path), Is.False);
		Assert.That(TerrainAssetSerializer.Read(path, "Legacy").GetTile(TerrainTileCoordinate.Origin).ReadHeight(0, 0), Is.EqualTo(1234));
		Assert.That(File.Exists(TerrainAssetSerializer.GetTilePath(path, new TerrainTileCoordinate(0, 1))), Is.True);

		persistence.ApplyTerrainTileStates([absent]);
		persistence.SaveDirtyTerrainAssets();

		Assert.That(terrain.ContainsTile(new TerrainTileCoordinate(0, 1)), Is.False);
		Assert.That(File.Exists(TerrainAssetSerializer.GetTilePath(path, new TerrainTileCoordinate(0, 1))), Is.False);
		Assert.That(TerrainAssetSerializer.ReadHeader(path).Tiles, Is.EqualTo(new[] { TerrainTileCoordinate.Origin }));
	}

	internal static TerrainAssetPersistenceService CreatePersistence(Guid assetId, string path)
	{
		var project = Substitute.For<IEditorProjectService>();
		var entry = new AssetDatabaseEntry
		{
			Id = assetId,
			Type = AssetType.Terrain,
			RelativeAssetPath = Path.GetFileName(path)
		};
		project.TryGetAsset(assetId, out Arg.Any<AssetDatabaseEntry>())
			.Returns(call =>
			{
				call[1] = entry;
				return true;
			});
		project.GetAbsoluteAssetPath(assetId, Arg.Any<string>()).Returns(path);
		project.IsAssetReadOnly(assetId).Returns(false);

		return new TerrainAssetPersistenceService(project);
	}

	/// <summary>A 5x5 terrain in the one-heightmap format terrains were saved in before tiles.</summary>
	private static byte[] WriteLegacyTerrain()
	{
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write("WETR"u8);
		writer.Write(1);
		WriteTexture(TextureFormat.R16Unorm, [new TextureMipData(5, 5, new byte[50])]);
		var weights = new byte[4 * 4 * 4];
		for (var i = 0; i < 16; i++)
		{
			weights[i * 4] = 255;
		}

		var mips = TerrainLayerMapUtility.GenerateLayerMipChain(new TextureMipData(4, 4, new byte[64]), new TextureMipData(4, 4, weights));
		WriteTexture(TextureFormat.Rgba8Uint, mips.Indices);
		WriteTexture(TextureFormat.Rgba8Unorm, mips.Weights);
		writer.Flush();

		return stream.ToArray();

		void WriteTexture(TextureFormat format, TextureMipData[] mipLevels)
		{
			writer.Write(mipLevels[0].Width);
			writer.Write(mipLevels[0].Height);
			writer.Write((byte)0);
			writer.Write((int)format);
			writer.Write(mipLevels.Length);
			for (var i = 0; i < mipLevels.Length; i++)
			{
				writer.Write(mipLevels[i].Width);
				writer.Write(mipLevels[i].Height);
				writer.Write(mipLevels[i].Data.Length);
				writer.Write(mipLevels[i].Data);
			}
		}
	}

	private sealed class SingleAssetRegistry : IAssetInstanceRegistry, IDisposable
	{
		private readonly Guid _assetId;
		private readonly object _asset;

		public SingleAssetRegistry(Guid assetId, object asset)
		{
			_assetId = assetId;
			_asset = asset;
			AssetDatabase.SetInstanceRegistry(this);
		}

		public object? GetInstance(Guid assetId, Type expectedType)
		{
			return assetId == _assetId && expectedType.IsInstanceOfType(_asset) ? _asset : null;
		}

		public void RefreshProject(string projectRootPath, AssetDatabase database)
		{
		}

		public void InvalidateAssets(IEnumerable<Guid> assetIds)
		{
		}

		public void ClearCachedInstances()
		{
		}

		public void Clear()
		{
		}

		public void Dispose()
		{
			AssetDatabase.ClearInstanceRegistry();
		}
	}
}
