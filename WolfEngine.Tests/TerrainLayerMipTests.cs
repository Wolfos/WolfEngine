using WolfEngine.Rendering;

namespace WolfEngine.Tests;

/// <summary>
/// The layer maps' lower mips keep the four heaviest layers under each texel. The generator avoids allocating per texel,
/// so these compare it with a plain reference implementation of the same rule.
/// </summary>
[TestFixture]
public sealed class TerrainLayerMipTests
{
	[TestCase(64, 64, 4, 1)]
	[TestCase(64, 64, 16, 2)]
	[TestCase(37, 23, 12, 3)]
	[TestCase(1, 9, 6, 4)]
	public void GenerateLayerMipChain_MatchesTheReferenceRule(int width, int height, int layerCount, int seed)
	{
		var (indices, weights) = CreateRandomLayerMap(width, height, layerCount, seed);

		var mips = TerrainLayerMapUtility.GenerateLayerMipChain(indices, weights);
		var expected = ReferenceMipChain(indices, weights);

		Assert.That(mips.Indices, Has.Length.EqualTo(expected.Count));
		Assert.Multiple(() =>
		{
			for (var level = 0; level < expected.Count; level++)
			{
				Assert.That(mips.Indices[level].Width, Is.EqualTo(expected[level].Indices.Width), $"Width of mip {level}.");
				Assert.That(mips.Indices[level].Height, Is.EqualTo(expected[level].Indices.Height), $"Height of mip {level}.");
				Assert.That(mips.Indices[level].Data, Is.EqualTo(expected[level].Indices.Data), $"Layers of mip {level}.");
				Assert.That(mips.Weights[level].Data, Is.EqualTo(expected[level].Weights.Data), $"Weights of mip {level}.");
			}
		});
	}

	[Test]
	public void GenerateLayerMipChain_BreaksTiesTowardsTheLowerLayer()
	{
		// Five layers of equal weight under one texel: the four lowest are kept.
		var indices = new TextureMipData(2, 2, [9, 3, 0, 0, 7, 0, 0, 0, 5, 0, 0, 0, 1, 0, 0, 0]);
		var weights = new TextureMipData(2, 2, [100, 100, 0, 0, 200, 0, 0, 0, 200, 0, 0, 0, 200, 0, 0, 0]);

		var mips = TerrainLayerMapUtility.GenerateLayerMipChain(indices, weights);

		Assert.That(mips.Indices[1].Data, Is.EqualTo(new byte[] { 1, 5, 7, 3 }));
		Assert.That(mips.Weights[1].Data.Sum(value => value), Is.EqualTo(255));
	}

	private static (TextureMipData Indices, TextureMipData Weights) CreateRandomLayerMap(int width, int height, int layerCount, int seed)
	{
		var random = new Random(seed);
		var indices = new byte[width * height * 4];
		var weights = new byte[width * height * 4];
		for (var i = 0; i < indices.Length; i++)
		{
			indices[i] = (byte)random.Next(layerCount);

			// Coarse weights, so equal totals and empty channels both turn up.
			weights[i] = (byte)(random.Next(4) * 60);
		}

		return (new TextureMipData(width, height, indices), new TextureMipData(width, height, weights));
	}

	private static List<(TextureMipData Indices, TextureMipData Weights)> ReferenceMipChain(TextureMipData indices, TextureMipData weights)
	{
		var chain = new List<(TextureMipData Indices, TextureMipData Weights)> { (indices, weights) };
		while (chain[^1].Indices.Width > 1 || chain[^1].Indices.Height > 1)
		{
			chain.Add(ReferenceDownsample(chain[^1].Indices, chain[^1].Weights));
		}

		return chain;
	}

	private static (TextureMipData Indices, TextureMipData Weights) ReferenceDownsample(TextureMipData sourceIndices, TextureMipData sourceWeights)
	{
		var width = Math.Max(1, sourceIndices.Width / 2);
		var height = Math.Max(1, sourceIndices.Height / 2);
		var indices = new byte[width * height * 4];
		var weights = new byte[width * height * 4];
		for (var y = 0; y < height; y++)
		{
			for (var x = 0; x < width; x++)
			{
				var totals = new Dictionary<byte, int>();
				for (var oy = 0; oy < 2; oy++)
				{
					for (var ox = 0; ox < 2; ox++)
					{
						var sx = Math.Min(sourceIndices.Width - 1, (x * 2) + ox);
						var sy = Math.Min(sourceIndices.Height - 1, (y * 2) + oy);
						var offset = ((sy * sourceIndices.Width) + sx) * 4;
						for (var channel = 0; channel < 4; channel++)
						{
							var weight = sourceWeights.Data[offset + channel];
							if (weight == 0)
							{
								continue;
							}

							var layer = sourceIndices.Data[offset + channel];
							totals[layer] = totals.GetValueOrDefault(layer) + weight;
						}
					}
				}

				var destination = ((y * width) + x) * 4;
				var top = totals
					.OrderByDescending(pair => pair.Value)
					.ThenBy(pair => pair.Key)
					.Take(4)
					.ToArray();
				if (top.Length == 0)
				{
					weights[destination] = 255;
					continue;
				}

				var total = top.Sum(pair => pair.Value);
				var remaining = 255;
				for (var i = 0; i < top.Length; i++)
				{
					indices[destination + i] = top[i].Key;
					var value = i == top.Length - 1
						? remaining
						: Math.Clamp((int)MathF.Round(top[i].Value / (float)total * 255.0f), 0, remaining);
					weights[destination + i] = (byte)value;
					remaining -= value;
				}
			}
		}

		return (new TextureMipData(width, height, indices), new TextureMipData(width, height, weights));
	}
}
