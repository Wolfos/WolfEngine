using System.Numerics;
using WolfEngine.Rendering;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class DetailFoliageTests
{
	[Test]
	public void DensityLevels_ShareOneBudgetAndUseDisjointSlots()
	{
		var grass = new FoliageTypeRuntime(
			new FoliageType { CullDistance = 160, DetailFadeDistance = 40, DetailDensityLevels = 4 },
			prefab: null!, renderers: [], screenSizes: [],
			bounds: new Mathematics.BoundingSphere(Vector3.Zero, 0.5f));
		var entry = new GpuDetailEntry { DensityScale = new Vector4(16, 1, 1, 0) };
		var content = new TerrainDetailContent(new TerrainLayerSet(), [grass], [Guid.NewGuid()], [entry], 1);
		Assert.That(content.RequestedCandidateCount, Is.EqualTo(102400));
		foreach (float scale in new[] { 1f, .5f })
		{
			var runtime = new TerrainDetailRuntime(content, scale);
			Assert.That(runtime.DetailTypes.Length, Is.EqualTo(4));
			int start = 0;
			for (int i = 0; i < 4; i++)
			{
				var grid = runtime.DetailTypes[i];
				Assert.That(grid.Level, Is.EqualTo(i));
				Assert.That(grid.LastLevel, Is.EqualTo(3));
				Assert.That(grid.Distance, Is.EqualTo((20 << i) * scale));
				Assert.That(grid.FadeDistance, Is.EqualTo(5 << i));
				Assert.That(grid.Spacing, Is.EqualTo(.25f * (1 << i)));
				Assert.That(grid.Seed, Is.EqualTo(runtime.DetailTypes[0].Seed));
				Assert.That(grid.ChunkStart, Is.EqualTo(start));
				start += grid.ChunkCount;
			}
			Assert.That(runtime.ChunkCount, Is.EqualTo(start));
			Assert.That(runtime.TypeCandidateCounts[0], Is.EqualTo(runtime.CandidateCount));
		}
	}

	[Test]
	public void PatchSettings_PreserveLegacyAndPackSharedMask()
	{
		var entry = new FoliageBiomeEntry();
		Assert.That(TerrainDetailRuntimeCache.PackPatch(entry), Is.Zero);
		entry.PatchCoverage = 0;
		Assert.That(TerrainDetailRuntimeCache.PackPatch(entry), Is.EqualTo(-2));
		entry.PatchCoverage = 1;
		Assert.That(TerrainDetailRuntimeCache.PackPatch(entry), Is.EqualTo(-1));
		entry.PatchCoverage = .05f;
		entry.PatchSeed = 255;
		entry.PatchFeather = .04f;
		int packed = (int)TerrainDetailRuntimeCache.PackPatch(entry);
		Assert.That(packed >> 16, Is.EqualTo(255));
		Assert.That((packed >> 8) & 255, Is.EqualTo(10));
		Assert.That(packed & 255, Is.EqualTo(194));
		entry.PatchCoverage = .95f;
		Assert.That((int)TerrainDetailRuntimeCache.PackPatch(entry) & 255, Is.EqualTo(61));
	}

	[TestCase(60.0f, 0.5f)]
	[TestCase(60.0f, 0.7071f)]
	[TestCase(17.0f, 1.3f)]
	[TestCase(80.0f, 2.0f)]
	public void Window_CoversTheDistanceWhereverTheCameraIs(float distance, float spacing)
	{
		var type = CreateType(distance, spacing);
		var tileSize = type.TileSize;

		foreach (var offset in new[] { 0.0f, 0.01f, 0.5f, 0.99f })
		{
			var camera = new Vector3((offset + 3.0f) * tileSize, 0.0f, (-offset - 7.0f) * tileSize);
			var (originX, originZ) = TerrainDetailRuntime.GetWindowOrigin(type, camera);
			var minX = originX * tileSize;
			var maxX = (originX + type.GridDimension) * tileSize;
			var minZ = originZ * tileSize;
			var maxZ = (originZ + type.GridDimension) * tileSize;

			Assert.Multiple(() =>
			{
				Assert.That(camera.X - minX, Is.GreaterThanOrEqualTo(distance - 1e-3f));
				Assert.That(maxX - camera.X, Is.GreaterThanOrEqualTo(distance - 1e-3f));
				Assert.That(camera.Z - minZ, Is.GreaterThanOrEqualTo(distance - 1e-3f));
				Assert.That(maxZ - camera.Z, Is.GreaterThanOrEqualTo(distance - 1e-3f));
			});
		}
	}

	[Test]
	public void TileSlots_AreUniqueInTheWindow_AndKeptWhileTheWindowMoves()
	{
		var type = CreateType(20.0f, 0.5f);
		var dimension = type.GridDimension;
		var slots = new Dictionary<(int X, int Z), int>();
		var used = new HashSet<int>();
		for (var z = -4; z < dimension - 4; z++)
		{
			for (var x = -2; x < dimension - 2; x++)
			{
				var slot = TerrainDetailRuntime.GetTileSlot(type, x, z);
				Assert.That(used.Add(slot), Is.True, $"tile ({x}, {z}) shares slot {slot}");
				slots[(x, z)] = slot;
			}
		}

		// One tile on, the window drops a column and gains one; every tile still in it keeps its slot.
		for (var z = -4; z < dimension - 4; z++)
		{
			for (var x = -1; x < dimension - 1; x++)
			{
				var slot = TerrainDetailRuntime.GetTileSlot(type, x, z);
				if (slots.TryGetValue((x, z), out var previous))
				{
					Assert.That(slot, Is.EqualTo(previous));
				}
				else
				{
					Assert.That(slot, Is.EqualTo(slots[(x - dimension, z)]), "a new tile takes the slot of the one that left");
				}
			}
		}
	}

	private static TerrainDetailTypeRuntime CreateType(float distance, float spacing)
	{
		var tileSize = spacing * TerrainDetailRuntime.TileCandidatesPerAxis;

		// Only the grid is under test, so no foliage type is resolved.
		return new TerrainDetailTypeRuntime(
			null!,
			0,
			1.0f / (spacing * spacing),
			spacing,
			distance,
			0.0f,
			TerrainDetailRuntime.GetGridDimension(distance, tileSize),
			0,
			0u);
	}
}
