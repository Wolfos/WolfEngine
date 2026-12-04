using System.Numerics;
using WolfEngine.Rendering;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class WaterTests
{
	[Test]
	public void RiverPath_PassesThroughItsPointsAtEvenSpacing()
	{
		var points = new[]
		{
			Point(0.0f, 10.0f, 0.0f, 4.0f),
			Point(0.0f, 9.0f, 10.0f, 6.0f),
			Point(10.0f, 8.0f, 20.0f, 4.0f)
		};

		var samples = WaterRiverPath.Sample(points, 0.5f);

		Assert.Multiple(() =>
		{
			Assert.That(Vector3.Distance(samples[0].Position, points[0].Position), Is.LessThan(1e-3f));
			Assert.That(Vector3.Distance(samples[^1].Position, points[^1].Position), Is.LessThan(1e-3f));
			Assert.That(samples.Min(sample => DistanceTo(points[1].Position, samples)), Is.LessThan(0.3f));
			for (var i = 1; i < samples.Length; i++)
			{
				var step = Vector3.Distance(samples[i - 1].Position, samples[i].Position);
				Assert.That(step, Is.EqualTo(0.5f).Within(0.05f));
			}

			Assert.That(samples.All(sample => MathF.Abs(sample.Right.Y) < 1e-4f), Is.True);
			Assert.That(samples.Max(sample => sample.Width), Is.LessThanOrEqualTo(6.0f + 1e-3f));
		});
	}

	[Test]
	public void RiverPath_WaterfallKeepsAHorizontalAcrossDirection()
	{
		var points = new[]
		{
			Point(0.0f, 10.0f, 0.0f, 2.0f),
			Point(0.0f, 10.0f, 4.0f, 2.0f),
			Point(0.0f, 0.0f, 4.01f, 2.0f),
			Point(0.0f, 0.0f, 8.0f, 2.0f)
		};

		var samples = WaterRiverPath.Sample(points, 0.5f);

		Assert.That(samples.All(sample => MathF.Abs(MathF.Abs(sample.Right.X) - 1.0f) < 1e-3f), Is.True);
	}

	[Test]
	public void RiverMesh_FacesUpAndChunksMeet()
	{
		var points = new[]
		{
			Point(0.0f, 5.0f, 0.0f, 4.0f),
			Point(0.0f, 5.0f, 100.0f, 4.0f)
		};

		var chunks = WaterMeshBuilder.BuildRiver(WaterRiverPath.Sample(points));

		Assert.That(chunks, Has.Count.GreaterThan(1));
		Assert.Multiple(() =>
		{
			foreach (var chunk in chunks)
			{
				Assert.That(chunk.Normals.All(normal => normal.Y > 0.99f), Is.True);
				Assert.That(chunk.LodLevelCount, Is.EqualTo(2));
				AssertTrianglesFace(chunk, Vector3.UnitY);
			}

			for (var i = 1; i < chunks.Count; i++)
			{
				var previousEnd = chunks[i - 1].Vertices.Max(vertex => vertex.Z);
				var nextStart = chunks[i].Vertices.Min(vertex => vertex.Z);
				Assert.That(nextStart, Is.EqualTo(previousEnd).Within(1e-4f));
			}
		});
	}

	[Test]
	public void LakeMesh_CoversTheOutlineFacingUp()
	{
		// An L shape, wound clockwise in XZ, so triangulation has to cope with a reflex corner and either winding.
		var outline = new[]
		{
			Point(0.0f, 0.0f, 0.0f),
			Point(0.0f, 0.0f, 40.0f),
			Point(20.0f, 0.0f, 40.0f),
			Point(20.0f, 0.0f, 20.0f),
			Point(40.0f, 0.0f, 20.0f),
			Point(40.0f, 0.0f, 0.0f)
		};

		var chunks = WaterMeshBuilder.BuildLake(outline.Select(point => point.Position).ToArray());

		var area = 0.0f;
		foreach (var chunk in chunks)
		{
			AssertTrianglesFace(chunk, Vector3.UnitY);
			var vertices = chunk.Vertices;
			var indices = chunk.Indices;
			for (var i = 0; i < indices.Length; i += 3)
			{
				var a = ToVector3(vertices[indices[i]]);
				var b = ToVector3(vertices[indices[i + 1]]);
				var c = ToVector3(vertices[indices[i + 2]]);
				area += Vector3.Cross(b - a, c - a).Length() * 0.5f;
			}
		}

		Assert.That(area, Is.EqualTo(1200.0f).Within(0.01f));
	}

	[Test]
	public void WaterMap_HoldsARiverWithinItsWidthAndAlongItsSlope()
	{
		var river = new WaterMapRiver(WaterRiverPath.Sample(new[]
		{
			Point(0.0f, 10.0f, 0.0f, 4.0f, flowSpeed: 2.0f),
			Point(0.0f, 8.0f, 40.0f, 4.0f, flowSpeed: 2.0f)
		}));

		var map = WaterMap.Build([river]);

		Assert.Multiple(() =>
		{
			Assert.That(map.TrySample(0.0f, 20.0f, out var middle), Is.True);
			Assert.That(middle.Height, Is.EqualTo(9.0f).Within(0.05f));
			Assert.That(middle.Flow.Y, Is.EqualTo(2.0f).Within(0.01f));
			Assert.That(middle.Flow.X, Is.EqualTo(0.0f).Within(0.01f));
			Assert.That(map.TrySample(1.5f, 20.0f, out _), Is.True);
			Assert.That(map.TrySample(3.5f, 20.0f, out _), Is.False);
		});
	}

	[Test]
	public void WaterMap_LeavesOutWaterfallsAndKeepsTheHigherSurface()
	{
		var fall = new WaterMapRiver(WaterRiverPath.Sample(new[]
		{
			Point(0.0f, 20.0f, 0.0f, 4.0f),
			Point(0.0f, 0.0f, 2.0f, 4.0f)
		}));
		var lowLake = new WaterMapLake(Square(-10.0f, -10.0f, 20.0f), 1.0f, Look: 1);
		var highLake = new WaterMapLake(Square(0.0f, 0.0f, 10.0f), 3.0f, Look: 2);

		var map = WaterMap.Build([fall, lowLake, highLake]);

		Assert.Multiple(() =>
		{
			Assert.That(map.TrySample(-5.0f, -5.0f, out var low), Is.True);
			Assert.That(low.Height, Is.EqualTo(1.0f).Within(1e-4f));
			Assert.That(low.Look, Is.EqualTo(1));
			Assert.That(map.TrySample(5.0f, 5.0f, out var high), Is.True);
			Assert.That(high.Height, Is.EqualTo(3.0f).Within(1e-4f));
			Assert.That(high.Look, Is.EqualTo(2));

			// The fall's top is at 20 metres; only the lake under it remains.
			Assert.That(map.TrySample(0.0f, 0.75f, out var underFall), Is.True);
			Assert.That(underFall.Height, Is.LessThan(3.5f));
		});
	}

	[Test]
	public void WaterMap_WindowMatchesTheTexels()
	{
		var map = WaterMap.Build([new WaterMapLake(Square(-70.0f, 5.0f, 100.0f), 2.0f)]);
		const int size = 64;
		var window = new float[size * size * WaterMap.TexelStride];
		for (var i = 0; i < window.Length; i += WaterMap.TexelStride)
		{
			window[i] = WaterMap.NoWaterHeight;
		}

		map.MergeWindow(-200, -20, size, window);

		Assert.Multiple(() =>
		{
			for (var z = 0; z < size; z += 7)
			{
				for (var x = 0; x < size; x += 5)
				{
					var hasWater = map.TryGetTexel(-200 + x, -20 + z, out var texel);
					var stored = window[((z * size) + x) * WaterMap.TexelStride];
					Assert.That(stored > WaterMap.NoWaterThreshold, Is.EqualTo(hasWater));
					if (hasWater)
					{
						Assert.That(stored, Is.EqualTo(texel.Height));
					}
				}
			}
		});
	}

	[TestCase(0.0f, 0.0f)]
	[TestCase(31.9f, -0.1f)]
	[TestCase(-1000.3f, 12345.6f)]
	public void WaterWindow_KeepsTheCameraWellInside(float x, float z)
	{
		var origin = WaterViewState.GetWindowOrigin(new Vector3(x, 0.0f, z));
		var windowMeters = WaterViewState.WindowTexels * WaterMap.TexelSizeMeters;
		var margin = (WaterViewState.WindowTexels / 2 - WaterViewState.RecentreStepTexels) * WaterMap.TexelSizeMeters;

		var minX = origin.X * WaterMap.TexelSizeMeters;
		var minZ = origin.Y * WaterMap.TexelSizeMeters;

		Assert.Multiple(() =>
		{
			Assert.That(x - minX, Is.GreaterThanOrEqualTo(margin));
			Assert.That(minX + windowMeters - x, Is.GreaterThanOrEqualTo(margin));
			Assert.That(z - minZ, Is.GreaterThanOrEqualTo(margin));
			Assert.That(minZ + windowMeters - z, Is.GreaterThanOrEqualTo(margin));
		});
	}

	private static void AssertTrianglesFace(Mesh mesh, Vector3 expected)
	{
		var vertices = mesh.Vertices;
		var indices = mesh.Indices;
		for (var i = 0; i < indices.Length; i += 3)
		{
			var a = ToVector3(vertices[indices[i]]);
			var b = ToVector3(vertices[indices[i + 1]]);
			var c = ToVector3(vertices[indices[i + 2]]);
			var normal = Vector3.Cross(b - a, c - a);
			Assert.That(Vector3.Dot(normal, expected), Is.GreaterThan(0.0f), $"Triangle {i / 3} faces away.");
		}
	}

	private static float DistanceTo(Vector3 point, WaterPathSample[] samples)
	{
		return samples.Min(sample => Vector3.Distance(sample.Position, point));
	}

	private static Vector2[] Square(float x, float z, float size)
	{
		return [new(x, z), new(x + size, z), new(x + size, z + size), new(x, z + size)];
	}

	private static Vector3 ToVector3(Vector4 value)
	{
		return new Vector3(value.X, value.Y, value.Z);
	}

	private static WaterBodyPoint Point(float x, float y, float z, float width = 4.0f, float flowSpeed = 1.0f)
	{
		return new WaterBodyPoint
		{
			Position = new Vector3(x, y, z),
			Width = width,
			FlowSpeed = flowSpeed
		};
	}
}
