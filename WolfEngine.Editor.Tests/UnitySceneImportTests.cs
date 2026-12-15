using System.Numerics;
using WolfEngine.Editor.UnityImport;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class UnitySceneImportTests
{
	[Test]
	public void PackLayerMaps_KeepsTheFourHeaviestLayersAsIndexPlusOne()
	{
		// One texel, six layers: weights 10, 0, 90, 40, 60, 50. The four heaviest are layers 2, 4, 5 and 3.
		byte[] alphamaps = [10, 0, 90, 40, 60, 50];

		var (indices, weights) = UnityTerrainConversion.PackLayerMaps(alphamaps, 1, 6, out var discarded);

		Assert.Multiple(() =>
		{
			Assert.That(indices, Is.EqualTo(new byte[] { 3, 5, 6, 4 }));
			Assert.That(weights.Sum(weight => weight), Is.EqualTo(255));
			Assert.That(weights[0], Is.GreaterThan(weights[1]));
			Assert.That(weights[1], Is.GreaterThan(weights[2]));
			Assert.That(weights[2], Is.GreaterThan(weights[3]));
			Assert.That(discarded, Is.EqualTo(10.0f / 250.0f).Within(0.0001f));
		});
	}

	[Test]
	public void PackLayerMaps_ReadsLayerPlanesInRowOrder()
	{
		// Two by two texels, two layers. Texel 1 is all layer 1; the others are all layer 0.
		byte[] alphamaps =
		[
			255, 0, 255, 255,
			0, 255, 0, 0
		];

		var (indices, weights) = UnityTerrainConversion.PackLayerMaps(alphamaps, 2, 2, out var discarded);

		Assert.Multiple(() =>
		{
			Assert.That(indices[0], Is.EqualTo(1));
			Assert.That(indices[4], Is.EqualTo(2));
			Assert.That(indices[8], Is.EqualTo(1));
			Assert.That(weights[4], Is.EqualTo(255));
			Assert.That(discarded, Is.Zero);
		});
	}

	[Test]
	public void PackLayerMaps_FallsBackToTheAutomaticLayerWhereNothingIsPainted()
	{
		byte[] alphamaps = [0, 0];

		var (indices, weights) = UnityTerrainConversion.PackLayerMaps(alphamaps, 1, 2, out _);

		Assert.That(indices[0], Is.Zero);
		Assert.That(weights[0], Is.EqualTo(255));
	}

	[Test]
	public void PackLayerMaps_StoresEachLayerAsItsLayerSetEntry()
	{
		// One texel, two Unity layers that are entries 5 and 2 of the terrain's layer set.
		byte[] alphamaps = [200, 55];

		var (indices, _) = UnityTerrainConversion.PackLayerMaps(alphamaps, 1, 2, [5, 2], out _);

		Assert.That(indices[..2], Is.EqualTo(new byte[] { 6, 3 }));
	}

	[Test]
	public void ResampleAlphamaps_KeepsAFlatPlaneFlatAndBlendsBetweenTexelCentres()
	{
		// Two by two texels, two layers: layer 0 everywhere, layer 1 a ramp from left to right.
		byte[] alphamaps =
		[
			255, 255, 255, 255,
			0, 200, 0, 200
		];

		var resampled = UnityTerrainConversion.ResampleAlphamaps(alphamaps, 2, 2, 4);

		Assert.Multiple(() =>
		{
			Assert.That(resampled.Length, Is.EqualTo(32));
			Assert.That(resampled[..16], Has.All.EqualTo(255));

			// Target texel centres 0.125, 0.375, 0.625 and 0.875 across fall at source positions clamped 0, 0.25, 0.75, 1.
			Assert.That(resampled[16..20], Is.EqualTo(new byte[] { 0, 50, 150, 200 }));
		});
	}

	[Test]
	public void LayerUnion_MatchesLayersAcrossTerrainsByAsset()
	{
		var grass = new UnityTerrainLayerExport { Name = "Grass", Asset = "Assets/Grass.terrainlayer" };
		var rock = new UnityTerrainLayerExport { Name = "Rock", Asset = "Assets/Rock.terrainlayer" };
		var sand = new UnityTerrainLayerExport { Name = "Sand", Asset = "Assets/Sand.terrainlayer" };
		var first = new UnityTerrainExport { Layers = [grass, rock] };
		var second = new UnityTerrainExport { Layers = [sand, new UnityTerrainLayerExport { Name = "Grass", Asset = "Assets/Grass.terrainlayer" }] };

		var union = UnityTerrainLayerUnion.Create([first, second]);

		Assert.Multiple(() =>
		{
			Assert.That(union.Layers.Select(layer => layer.Name), Is.EqualTo(new[] { "Grass", "Rock", "Sand" }));
			Assert.That(union.GetRemap(first), Is.EqualTo(new[] { 0, 1 }));
			Assert.That(union.GetRemap(second), Is.EqualTo(new[] { 2, 0 }));
		});
	}

	[Test]
	public void Group_JoinsTerrainsOnOneGridCountedFromTheWorldOrigin()
	{
		// A row of three 1000 m terrains, from -1000 to 2000 along X, off by a millimetre as Unity scenes are; one off the
		// grid; and a large background.
		UnityTerrainExport[] terrains =
		[
			CreateTerrain("Terrain_(0, 0)", 0.001f, 0.0f, 0.0f),
			CreateTerrain("Terrain_(1000, 0)", 1000.0f, 0.0f, -0.001f),
			CreateTerrain("Terrain_(-1000, 0)", -999.999f, 0.0f, 0.0f),
			CreateTerrain("Loose", 4500.0f, 0.0f, 0.0f),
			CreateTerrain("Background", -5000.0f, -20.0f, -5000.0f, size: 10000.0f, resolution: 513)
		];

		var groups = UnityTerrainGrouping.Group(terrains);

		Assert.That(groups, Has.Count.EqualTo(3));
		var row = groups[0];
		Assert.Multiple(() =>
		{
			Assert.That(row.Name, Is.EqualTo("Terrain"));
			Assert.That(row.Tiles.Select(tile => tile.Coordinate), Is.EqualTo(new[]
			{
				new TerrainTileCoordinate(0, 0),
				new TerrainTileCoordinate(1, 0),
				new TerrainTileCoordinate(-1, 0)
			}));

			// Tile (0, 0) is centred on the entity, half a tile in from the Unity terrain's corner.
			Assert.That(Vector3.Distance(row.EntityPosition, new Vector3(500.0f, 0.0f, 500.0f)), Is.LessThan(0.01f));
			Assert.That(row.ReencodesHeights, Is.False);
			Assert.That(groups[1].Name, Is.EqualTo("Loose"));
			Assert.That(groups[2].Tiles.Single().Coordinate, Is.EqualTo(TerrainTileCoordinate.Origin));
			Assert.That(groups[2].EntityPosition, Is.EqualTo(new Vector3(0.0f, -20.0f, 0.0f)));
		});
	}

	[Test]
	public void Group_NumbersTilesByTheirUnityPositionEvenAwayFromTheOrigin()
	{
		// Two terrains east of the origin keep their place on the world grid, so tile (0, 0) has no terrain.
		var groups = UnityTerrainGrouping.Group(
		[
			CreateTerrain("East_(3000, -2000)", 3000.0f, 0.0f, -2000.0f),
			CreateTerrain("East_(2000, -2000)", 2000.0f, 0.0f, -2000.0f)
		]);

		var group = groups.Single();
		Assert.Multiple(() =>
		{
			Assert.That(group.Tiles.Select(tile => tile.Coordinate), Is.EqualTo(new[]
			{
				new TerrainTileCoordinate(3, -2),
				new TerrainTileCoordinate(2, -2)
			}));
			Assert.That(Vector3.Distance(group.EntityPosition, new Vector3(500.0f, 0.0f, 500.0f)), Is.LessThan(0.01f));
		});
	}

	[Test]
	public void Group_ShiftsAGridThatMissesTheOriginByLessThanATile()
	{
		var groups = UnityTerrainGrouping.Group(
		[
			CreateTerrain("A", 1250.0f, 0.0f, 250.0f),
			CreateTerrain("B", 250.0f, 0.0f, 250.0f)
		]);

		var group = groups.Single();
		Assert.Multiple(() =>
		{
			Assert.That(group.Tiles.Select(tile => tile.Coordinate), Is.EqualTo(new[]
			{
				new TerrainTileCoordinate(1, 0),
				new TerrainTileCoordinate(0, 0)
			}));
			Assert.That(Vector3.Distance(group.EntityPosition, new Vector3(750.0f, 0.0f, 750.0f)), Is.LessThan(0.01f));
		});
	}

	[Test]
	public void Group_JoinsTerrainsWithSmallerAlphamapsAndResamplesToTheLargest()
	{
		var small = CreateTerrain("A", 0.0f, 0.0f, 0.0f);
		small.AlphamapResolution = 512;
		var large = CreateTerrain("B", 1000.0f, 0.0f, 0.0f);
		large.AlphamapResolution = 2048;

		var group = UnityTerrainGrouping.Group([small, large]).Single();

		Assert.That(group.AlphamapResolution, Is.EqualTo(2048));
	}

	[Test]
	public void ConvertHeights_ReencodesTerrainsAtDifferentHeightsIntoOneRange()
	{
		var low = CreateTerrain("Low", 0.0f, 0.0f, 0.0f, height: 100.0f, resolution: 2);
		var high = CreateTerrain("High", 1000.0f, 100.0f, 0.0f, height: 100.0f, resolution: 2);
		var group = UnityTerrainGrouping.Group([low, high]).Single();
		byte[] top = [0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff, 0xff];

		var lowHeights = UnityTerrainGrouping.ConvertHeights(group, low, top);
		var highHeights = UnityTerrainGrouping.ConvertHeights(group, high, top);

		Assert.Multiple(() =>
		{
			Assert.That(group.ReencodesHeights, Is.True);
			Assert.That(group.BaseHeight, Is.Zero);
			Assert.That(group.HeightScaleMeters, Is.EqualTo(200.0f));

			// The low terrain's top is halfway up the group's range; the high one's is its top.
			Assert.That(lowHeights[0], Is.EqualTo(32768));
			Assert.That(highHeights[0], Is.EqualTo(65535));
		});
	}

	[Test]
	public void JoinSharedEdges_MakesEveryTileHoldingASampleAgree()
	{
		// Four 2 x 2 tiles meeting at one corner, each flat at its own height.
		var heights = new Dictionary<TerrainTileCoordinate, ushort[]>
		{
			[new TerrainTileCoordinate(0, 0)] = [100, 100, 100, 100],
			[new TerrainTileCoordinate(1, 0)] = [200, 200, 200, 200],
			[new TerrainTileCoordinate(0, 1)] = [300, 300, 300, 300],
			[new TerrainTileCoordinate(1, 1)] = [400, 400, 400, 400]
		};

		var largest = UnityTerrainGrouping.JoinSharedEdges(heights, 2);

		Assert.Multiple(() =>
		{
			Assert.That(largest, Is.EqualTo(300));

			// The shared corner is sample 3 of (0, 0), 2 of (1, 0), 1 of (0, 1) and 0 of (1, 1).
			Assert.That(heights[new TerrainTileCoordinate(0, 0)][3], Is.EqualTo(250));
			Assert.That(heights[new TerrainTileCoordinate(1, 1)][0], Is.EqualTo(250));

			// The edge between (0, 0) and (1, 0), away from the corner, meets halfway.
			Assert.That(heights[new TerrainTileCoordinate(0, 0)][1], Is.EqualTo(150));
			Assert.That(heights[new TerrainTileCoordinate(1, 0)][0], Is.EqualTo(150));

			// A sample only one tile holds is unchanged.
			Assert.That(heights[new TerrainTileCoordinate(0, 0)][0], Is.EqualTo(100));
		});
	}

	[Test]
	public void TerrainComponent_ChunksDivideATileAndStartOnASample()
	{
		var foreground = UnityTerrainGrouping.Group([CreateTerrain("Tile", 0.0f, 0.0f, 0.0f)]).Single();
		var background = UnityTerrainGrouping.Group([CreateTerrain("Background", 0.0f, 0.0f, 0.0f, size: 10000.0f, resolution: 513)]).Single();
		var component = new TerrainComponent();
		component.ApplyDefaultValues(null!, default);
		var backgroundComponent = component;

		UnityTerrainGrouping.ApplyTo(ref component, foreground);
		UnityTerrainGrouping.ApplyTo(ref backgroundComponent, background);

		Assert.Multiple(() =>
		{
			Assert.That(component.WorldSizeMeters, Is.EqualTo(new Vector2(1000.0f, 1000.0f)));
			Assert.That(component.HeightScaleMeters, Is.EqualTo(600.0f));

			// 1000 m over 1024 spacings: 64 spacings make a 62.5 m chunk, 16 to a tile.
			Assert.That(component.ChunkSizeMeters, Is.EqualTo(62.5f));
			Assert.That(component.Lod0ResolutionInQuads, Is.EqualTo(64));
			Assert.That(component.RayTracingResolutionInQuads, Is.EqualTo(32));

			// 10 km over 512 spacings is 19.5 m apart; a chunk still spans at least 32 of them.
			Assert.That(backgroundComponent.ChunkSizeMeters, Is.EqualTo(625.0f));
			Assert.That(backgroundComponent.Lod0ResolutionInQuads, Is.EqualTo(32));
		});
	}

	[Test]
	public void TreeInstance_IsPlacedInItsTileAboveTheGroupsBase()
	{
		var tile = CreateTerrain("East", 1000.0f, 0.0f, 0.0f);
		var group = UnityTerrainGrouping.Group([CreateTerrain("Origin", 0.0f, 0.0f, 0.0f), tile]).Single();
		var tree = new UnityTreeExport { Position = [0.5f, 0.25f, 0.5f] };

		var instance = UnityTerrainGrouping.CreateTreeInstance(group, group.Tiles[1], tree, 0);

		Assert.That(instance.Position, Is.EqualTo(new Vector3(1000.0f, 150.0f, 0.0f)));
	}

	private static UnityTerrainExport CreateTerrain(
		string name,
		float x,
		float y,
		float z,
		float size = 1000.0f,
		float height = 600.0f,
		int resolution = 1025)
	{
		return new UnityTerrainExport
		{
			Name = name,
			Position = [x, y, z],
			Size = [size, height, size],
			HeightmapResolution = resolution,
			AlphamapResolution = 512
		};
	}

	[Test]
	public void TreeInstance_IsInTheTerrainsLocalSpaceWithBothScales()
	{
		var tree = new UnityTreeExport
		{
			Position = [0.25f, 0.5f, 1.0f],
			Rotation = 0.0f,
			WidthScale = 0.8f,
			HeightScale = 1.6f
		};

		var instance = UnityTerrainConversion.CreateTreeInstance(tree, new Vector3(256.0f, 80.0f, 128.0f), 3);

		Assert.Multiple(() =>
		{
			Assert.That(instance.Position, Is.EqualTo(new Vector3(-64.0f, 40.0f, 64.0f)));
			Assert.That(instance.HeightScale, Is.EqualTo(1.6f));
			Assert.That(instance.WidthScale, Is.EqualTo(0.8f));
			Assert.That(instance.TypeIndex, Is.EqualTo(3));
		});
	}

	[Test]
	public void TreeRotation_TurnsAboutUpOnly()
	{
		var rotation = UnitySpace.ToTreeRotation(MathF.PI / 2.0f);
		var forward = Vector3.Transform(Vector3.UnitZ, rotation);

		Assert.Multiple(() =>
		{
			Assert.That(Vector3.Distance(Vector3.Transform(Vector3.UnitY, rotation), Vector3.UnitY), Is.LessThan(0.0001f));

			// Both engines are left-handed, so Unity's quarter turn about +Y takes +Z to +X here too.
			Assert.That(Vector3.Distance(forward, Vector3.UnitX), Is.LessThan(0.0001f));
		});
	}

	[Test]
	public void ColorTemperature_IsWarmBelowDaylightAndNormalisedToItsBrightestChannel()
	{
		var warm = UnitySpace.ColorTemperatureToLinear(3000.0f);
		var daylight = UnitySpace.ColorTemperatureToLinear(6500.0f);

		Assert.Multiple(() =>
		{
			Assert.That(warm.X, Is.EqualTo(1.0f));
			Assert.That(warm.Z, Is.LessThan(warm.Y));
			Assert.That(daylight.X, Is.EqualTo(1.0f).Within(0.02f));
			Assert.That(daylight.Z, Is.GreaterThan(0.85f));
		});
	}

	[Test]
	public void Load_RefusesAnotherFormatVersion()
	{
		var folder = Path.Combine(Path.GetTempPath(), "WolfEngineUnityExportTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		try
		{
			File.WriteAllText(Path.Combine(folder, UnitySceneExport.SceneFileName), "{ \"formatVersion\": 99 }");

			Assert.That(() => UnitySceneExport.Load(folder), Throws.TypeOf<InvalidDataException>());
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}
}
