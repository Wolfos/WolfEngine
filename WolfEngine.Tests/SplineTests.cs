using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Rendering;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class SplineTests
{
	[Test]
	public void InsertPoint_BetweenTwoOthers_InterpolatesEveryChannel()
	{
		var spline = Path(
			[new Vector3(0.0f, 0.0f, 0.0f), new Vector3(0.0f, 0.0f, 10.0f), new Vector3(10.0f, 0.0f, 20.0f)],
			Channel("Width", 2.0f, 6.0f, 10.0f),
			Channel("Foam", 0.0f, 1.0f, 0.5f));
		var originalPoints = spline.Points;

		var index = spline.InsertPointOnSegment(0, 0.25f);

		Assert.Multiple(() =>
		{
			Assert.That(index, Is.EqualTo(1));
			Assert.That(spline.PointCount, Is.EqualTo(4));
			Assert.That(spline.Channels[0].Values, Is.EqualTo(new[] { 2.0f, 3.0f, 6.0f, 10.0f }));
			Assert.That(spline.Channels[1].Values, Is.EqualTo(new[] { 0.0f, 0.25f, 1.0f, 0.5f }));
			Assert.That(spline.Points[1], Is.EqualTo(SplineMath.EvaluateSegment(originalPoints, false, SplineInterpolation.CatmullRom, 0, 0.25f)));
			Assert.That(originalPoints, Has.Length.EqualTo(3), "An edit replaces the arrays, so earlier copies keep the spline as it was.");
		});

		// By position, the channels follow where the point falls between its neighbours.
		spline.InsertPoint(3, new Vector3(5.0f, 0.0f, 15.0f));
		Assert.That(spline.Channels[0].Values[3], Is.EqualTo(8.0f).Within(1e-4f));
	}

	[Test]
	public void RemovePoint_RemovesItFromEveryChannel()
	{
		var spline = Path(
			[Vector3.Zero, Vector3.UnitZ * 10.0f, Vector3.UnitZ * 20.0f],
			Channel("Width", 2.0f, 6.0f, 10.0f),
			Channel("FlowSpeed", 1.0f, 2.0f, 3.0f));

		spline.RemovePoint(1);

		Assert.Multiple(() =>
		{
			Assert.That(spline.Points, Is.EqualTo(new[] { Vector3.Zero, Vector3.UnitZ * 20.0f }));
			Assert.That(spline.Channels[0].Values, Is.EqualTo(new[] { 2.0f, 10.0f }));
			Assert.That(spline.Channels[1].Values, Is.EqualTo(new[] { 1.0f, 3.0f }));
		});
	}

	[Test]
	public void Require_AddsASplineAndTheMissingChannelsWithDefaults()
	{
		var world = new World(WorldTag.Game);
		var entity = world.CreateEntity("River", Matrix4x4.Identity);
		world.AddComponent(entity, Path([Vector3.Zero, Vector3.UnitX], Channel("Width", 7.0f, 8.0f)));

		Spline.Require(world, entity, WaterBody.SplineChannels);
		var water = new WaterBody();
		water.ApplyDefaultValues(world, entity);

		var spline = world.GetComponent<Spline>(entity);
		Assert.Multiple(() =>
		{
			Assert.That(spline.Channels.Select(channel => channel.Name), Is.EqualTo(new[] { "Width", "FlowSpeed", "Foam" }));
			Assert.That(spline.Channels[0].Values, Is.EqualTo(new[] { 7.0f, 8.0f }), "An existing channel keeps its values.");
			Assert.That(spline.Channels[1].Values, Is.EqualTo(new[] { WaterBody.DefaultFlowSpeed, WaterBody.DefaultFlowSpeed }));
			Assert.That(water.Enabled, Is.True);
		});

		var bare = world.CreateEntity("Lake", Matrix4x4.Identity);
		new WaterBody().ApplyDefaultValues(world, bare);
		Assert.That(world.HasComponent<Spline>(bare), Is.True);
		Assert.That(world.GetComponent<Spline>(bare).FindChannel(WaterBody.WidthChannel), Is.GreaterThanOrEqualTo(0));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void FindClosest_AgreesWithBruteForceSampling(bool closed)
	{
		var points = Wiggle();
		var spline = new Spline { Points = points, Closed = closed };
		var samples = spline.Sample(0.25f);
		var dense = DenseCurve(points, closed);

		Assert.Multiple(() =>
		{
			for (var i = 0; i < 40; i++)
			{
				var query = new Vector3(((i * 37) % 60) - 10.0f, (i % 5) * 2.0f, ((i * 23) % 50) - 5.0f);
				Assert.That(samples.FindClosest(query, out var closest), Is.True);
				var bruteForce = dense.Min(point => Vector3.Distance(point, query));
				// Sampling measures each stretch between points with 16 chords, which cut corners by a few
				// centimetres on these 20 m stretches.
				Assert.That(closest.DistanceToCurve, Is.EqualTo(bruteForce).Within(0.05f), $"query {query}");
				Assert.That(Vector3.Distance(closest.Position, query), Is.EqualTo(closest.DistanceToCurve).Within(1e-3f));
				Assert.That(Vector3.Distance(samples.GetPosition(closest.Distance), closest.Position), Is.LessThan(1e-3f));
				Assert.That(closest.Tangent.Length(), Is.EqualTo(1.0f).Within(1e-3f));
				Assert.That(MathF.Abs(closest.Right.Y), Is.LessThan(1e-3f));
			}
		});
	}

	[Test]
	public void ContainsXZ_AgreesWithBruteForceSampling()
	{
		var points = Wiggle();
		var spline = new Spline { Points = points, Closed = true };
		var samples = spline.Sample();
		var dense = DenseCurve(points, closed: true).Select(point => new Vector2(point.X, point.Z)).ToArray();
		var checkedInside = 0;

		Assert.Multiple(() =>
		{
			for (var z = -10.0f; z <= 50.0f; z += 1.7f)
			{
				for (var x = -10.0f; x <= 50.0f; x += 1.3f)
				{
					var point = new Vector2(x, z);

					// Points right on the curve can fall either side of a sampled chord.
					if (dense.Min(curve => Vector2.Distance(curve, point)) < 0.5f)
					{
						continue;
					}

					var expected = SplineMath.ContainsXZ(dense, point);
					Assert.That(samples.ContainsXZ(new Vector3(x, 100.0f, z)), Is.EqualTo(expected), $"point {point}");
					checkedInside += expected ? 1 : 0;
				}
			}
		});

		Assert.That(checkedInside, Is.GreaterThan(50));
		Assert.That(new Spline { Points = points }.Sample().ContainsXZ(new Vector3(20.0f, 0.0f, 20.0f)), Is.False, "An open curve contains nothing.");
	}

	[Test]
	public void Sample_ClosedCurveEndsWhereItStartsAndWrapsItsFrames()
	{
		var square = new Spline
		{
			Closed = true,
			Interpolation = SplineInterpolation.Linear,
			Points = [Vector3.Zero, new Vector3(10.0f, 0.0f, 0.0f), new Vector3(10.0f, 0.0f, 10.0f), new Vector3(0.0f, 0.0f, 10.0f)]
		};

		var samples = square.Sample(0.5f);

		Assert.Multiple(() =>
		{
			Assert.That(samples.Length, Is.EqualTo(40.0f).Within(1e-3f));
			Assert.That(samples.Positions[0], Is.EqualTo(samples.Positions[^1]));
			Assert.That(Vector3.Distance(samples.Tangents[0], samples.Tangents[^1]), Is.LessThan(1e-4f));
			Assert.That(samples.GetOutlineXZ(), Has.Length.EqualTo(samples.Count - 1));
			Assert.That(samples.Ups.ToArray().All(up => up.Y > 0.99f), Is.True);
		});
	}

	[Test]
	public void WorldSamples_AreKeptUntilTheTransformOrPointsChange()
	{
		var world = new World(WorldTag.Game);
		var entity = world.CreateEntity("Path", Matrix4x4.CreateTranslation(100.0f, 0.0f, 0.0f));
		world.AddComponent(entity, new Spline { Points = [Vector3.Zero, new Vector3(0.0f, 0.0f, 10.0f)] });
		new TransformSystem().PreRender(0.0f, world);

		ref var spline = ref world.GetComponent<Spline>(entity);
		var first = spline.GetWorldSamples(world.GetComponent<WorldTransform>(entity).LocalToWorld);
		var again = spline.GetWorldSamples(world.GetComponent<WorldTransform>(entity).LocalToWorld);

		world.SetLocalPosition(entity, new Vector3(200.0f, 0.0f, 0.0f));
		new TransformSystem().PreRender(0.0f, world);
		var moved = spline.GetWorldSamples(world.GetComponent<WorldTransform>(entity).LocalToWorld);

		spline.SetPoint(1, new Vector3(0.0f, 0.0f, 20.0f));
		var reshaped = spline.GetWorldSamples(world.GetComponent<WorldTransform>(entity).LocalToWorld);

		Assert.Multiple(() =>
		{
			Assert.That(again, Is.SameAs(first));
			Assert.That(first.Positions[0], Is.EqualTo(new Vector3(100.0f, 0.0f, 0.0f)));
			Assert.That(moved, Is.Not.SameAs(first));
			Assert.That(moved.Positions[0], Is.EqualTo(new Vector3(200.0f, 0.0f, 0.0f)));
			Assert.That(reshaped.Length, Is.EqualTo(20.0f).Within(1e-3f));
		});
	}

	/// <summary>
	/// The meshes and water map a river and a lake built from their spline, against what the same points built before
	/// water bodies moved onto splines. The reference values were taken from the previous implementation, where the
	/// points lived on the water body itself. The water map's river values were taken again when rivers came to be
	/// rasterised as their mesh's quads, which dropped the round caps at their ends.
	/// </summary>
	[Test]
	public void WaterBody_OnASpline_BuildsTheSameMeshesAndWaterMapAsBefore()
	{
		var river = WaterBody.CreateSpline(WaterBodyKind.River, ReferenceRiver());
		var lake = WaterBody.CreateSpline(WaterBodyKind.Lake, ReferenceLake());
		var riverBody = new WaterBody { Kind = WaterBodyKind.River };
		var lakeBody = new WaterBody { Kind = WaterBodyKind.Lake };

		var riverMeshes = Describe(WaterMeshBuilder.BuildRiver(WaterRiverPath.Sample(river)));
		var lakeMeshes = Describe(WaterMeshBuilder.BuildLake(WaterBody.GetLakeOutline(lake)));
		var map = WaterMap.Build([
			WaterRuntimeCache.BuildShape(riverBody, river, Matrix4x4.CreateTranslation(5.0f, 2.0f, -3.0f), 0),
			WaterRuntimeCache.BuildShape(lakeBody, lake, Matrix4x4.CreateTranslation(-40.0f, 12.0f, 10.0f), 1)
		]);
		var texels = 0;
		var heights = 0.0;
		var flows = 0.0;
		var foams = 0.0;
		var looks = 0;
		for (var z = -400; z < 400; z++)
		{
			for (var x = -400; x < 400; x++)
			{
				if (map.TryGetTexel(x, z, out var texel))
				{
					texels++;
					heights += texel.Height;
					flows += texel.Flow.X + (2.0 * texel.Flow.Y);
					foams += texel.Foam;
					looks += texel.Look;
				}
			}
		}

		Assert.Multiple(() =>
		{
			Assert.That(riverMeshes.Chunks, Is.EqualTo(8));
			Assert.That(riverMeshes.Vertices, Is.EqualTo(1834));
			Assert.That(riverMeshes.Indices, Is.EqualTo(9144));
			Assert.That(riverMeshes.IndexSum, Is.EqualTo(4216510));
			Assert.That(riverMeshes.Lods, Is.EqualTo(16));
			Assert.That(riverMeshes.Positions, Is.EqualTo(334882.37883488834).Within(1e-6).Percent);
			Assert.That(riverMeshes.Normals, Is.EqualTo(3505.698926353827).Within(1e-6).Percent);
			Assert.That(riverMeshes.Uvs, Is.EqualTo(232624.78002363443).Within(1e-6).Percent);

			Assert.That(lakeMeshes.Chunks, Is.EqualTo(3));
			Assert.That(lakeMeshes.Vertices, Is.EqualTo(18));
			Assert.That(lakeMeshes.Indices, Is.EqualTo(36));
			Assert.That(lakeMeshes.IndexSum, Is.EqualTo(506));
			Assert.That(lakeMeshes.Positions, Is.EqualTo(1269.0).Within(1e-9));
			Assert.That(lakeMeshes.Uvs, Is.EqualTo(912.0).Within(1e-9));

			Assert.That(texels, Is.EqualTo(8691));
			Assert.That(looks, Is.EqualTo(4746));
			Assert.That(heights, Is.EqualTo(109980.24518918991).Within(1e-6).Percent);
			Assert.That(flows, Is.EqualTo(4777.2056601217482).Within(1e-5).Percent);
			Assert.That(foams, Is.EqualTo(1153.0777164030587).Within(1e-5).Percent);
		});
	}

	/// <summary>A river of 40 points with uneven spacing, widths, flow and foam, and a 5 m waterfall.</summary>
	internal static WaterBodyPoint[] ReferenceRiver()
	{
		var points = new WaterBodyPoint[40];
		for (var i = 0; i < points.Length; i++)
		{
			var y = 20.0f - (i * 0.35f) - (i >= 25 ? 5.0f : 0.0f);
			var z = (i * 1.3f) + ((i * i % 17) * 0.9f) + (i == 25 ? -0.99f : 0.0f);
			points[i] = new WaterBodyPoint
			{
				Position = new Vector3((i * 3.1f) + (i % 5 * 0.7f), y, z),
				Width = 3.0f + (i % 4 * 0.5f),
				FlowSpeed = 1.0f + (i % 3 * 0.25f),
				Foam = i % 7 / 10.0f
			};
		}

		return points;
	}

	/// <summary>A concave lake outline of 14 corners.</summary>
	internal static WaterBodyPoint[] ReferenceLake()
	{
		float[] coordinates =
		[
			0, 0, 12, -3, 25, 1, 31, 9, 28, 18, 34, 26, 30, 37, 19, 33, 14, 41, 5, 36, -4, 28, 2, 20, -6, 12, -2, 5
		];
		var points = new WaterBodyPoint[coordinates.Length / 2];
		for (var i = 0; i < points.Length; i++)
		{
			points[i] = new WaterBodyPoint { Position = new Vector3(coordinates[i * 2], 0.0f, coordinates[(i * 2) + 1]) };
		}

		return points;
	}

	private static MeshSummary Describe(IReadOnlyList<Mesh> chunks)
	{
		var summary = new MeshSummary { Chunks = chunks.Count };
		foreach (var chunk in chunks)
		{
			summary.Vertices += chunk.Vertices.Length;
			summary.Indices += chunk.Indices.Length;
			for (var i = 0; i < chunk.Indices.Length; i++)
			{
				summary.IndexSum += chunk.Indices[i] * (long)((i % 7) + 1);
			}

			foreach (var vertex in chunk.Vertices)
			{
				summary.Positions += vertex.X + (2.0 * vertex.Y) + (3.0 * vertex.Z);
			}

			foreach (var normal in chunk.Normals)
			{
				summary.Normals += normal.X + (2.0 * normal.Y) + (3.0 * normal.Z);
			}

			foreach (var uv in chunk.UVs)
			{
				summary.Uvs += uv.X + (2.0 * uv.Y);
			}

			summary.Lods += chunk.LodLevelCount;
		}

		return summary;
	}

	/// <summary>A closed-able wiggly path, sparse enough that the curve bends well away from its chords.</summary>
	private static Vector3[] Wiggle()
	{
		return
		[
			new Vector3(0.0f, 0.0f, 0.0f),
			new Vector3(20.0f, 1.0f, -2.0f),
			new Vector3(38.0f, 3.0f, 8.0f),
			new Vector3(30.0f, 2.0f, 24.0f),
			new Vector3(40.0f, 0.0f, 40.0f),
			new Vector3(15.0f, 4.0f, 35.0f),
			new Vector3(5.0f, 1.0f, 20.0f)
		];
	}

	/// <summary>The curve evaluated densely, segment by segment, with no resampling.</summary>
	private static List<Vector3> DenseCurve(Vector3[] points, bool closed)
	{
		var dense = new List<Vector3>();
		var segments = closed ? points.Length : points.Length - 1;
		for (var segment = 0; segment < segments; segment++)
		{
			for (var step = 0; step < 400; step++)
			{
				dense.Add(SplineMath.EvaluateSegment(points, closed, SplineInterpolation.CatmullRom, segment, step / 400.0f));
			}
		}

		dense.Add(closed ? points[0] : points[^1]);

		return dense;
	}

	private static Spline Path(Vector3[] points, params SplineChannel[] channels)
	{
		return new Spline { Points = points, Channels = channels };
	}

	private static SplineChannel Channel(string name, params float[] values)
	{
		return new SplineChannel { Name = name, Values = values };
	}

	private sealed class MeshSummary
	{
		public int Chunks;
		public int Vertices;
		public long Indices;
		public long IndexSum;
		public double Positions;
		public double Normals;
		public double Uvs;
		public int Lods;
	}
}
