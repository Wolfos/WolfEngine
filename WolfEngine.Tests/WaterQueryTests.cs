using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class WaterQueryTests
{
	private const float SeaLevel = 16.8f;

	[Test]
	public void OceanWaves_SampleFindsTheSurfaceTheWavesMovedThere()
	{
		var waves = WaterOceanWaves.Build(RoughSea());
		const double time = 1234.5;
		Span<float> phases = stackalloc float[WaterOceanWaves.WaveCount];
		waves.GetPhases(time, phases);

		var worst = 0.0f;
		for (var z = -40.0f; z <= 40.0f; z += 3.7f)
		{
			for (var x = -40.0f; x <= 40.0f; x += 4.3f)
			{
				var rest = new Vector2(x, z);
				var offset = waves.Displace(rest, phases, out var normal);
				var moved = rest + new Vector2(offset.X, offset.Z);

				var sample = waves.Sample(moved, time);

				worst = Math.Max(worst, MathF.Abs(sample.Height - offset.Y));
				Assert.That(Vector2.Distance(sample.RestPosition, rest), Is.LessThan(1e-3f), $"Rest point at {rest}.");
				Assert.That(Vector3.Dot(sample.Normal, normal), Is.GreaterThan(0.99999f), $"Normal at {rest}.");
			}
		}

		Assert.That(worst, Is.LessThan(1e-3f));
	}

	[Test]
	public void OceanWaves_NormalFollowsTheSlope()
	{
		var waves = WaterOceanWaves.Build(RoughSea());
		const double time = 17.25;
		const float step = 0.01f;

		for (var i = 0; i < 20; i++)
		{
			var point = new Vector2(i * 3.1f, i * -1.7f);
			var centre = waves.Sample(point, time);
			var slopeX = (waves.Sample(point + new Vector2(step, 0.0f), time).Height -
			              waves.Sample(point - new Vector2(step, 0.0f), time).Height) / (2.0f * step);
			var slopeZ = (waves.Sample(point + new Vector2(0.0f, step), time).Height -
			              waves.Sample(point - new Vector2(0.0f, step), time).Height) / (2.0f * step);
			var expected = Vector3.Normalize(new Vector3(-slopeX, 1.0f, -slopeZ));

			Assert.That(Vector3.Dot(centre.Normal, expected), Is.GreaterThan(0.999f), $"Normal at {point}.");
		}
	}

	[Test]
	public void OceanWaves_StayWithinTheirHeightAndRepeatExactly()
	{
		var settings = RoughSea();
		var waves = WaterOceanWaves.Build(settings);

		Assert.That(waves.MaxHeight, Is.EqualTo(settings.WaveHeight).Within(1e-4f));
		Assert.That(waves.Waves, Has.Count.EqualTo(WaterOceanWaves.WaveCount));

		var lowest = float.MaxValue;
		var highest = float.MinValue;
		for (var i = 0; i < 400; i++)
		{
			var point = new Vector2(i * 0.73f, i * 1.31f);
			var time = i * 0.37;
			var sample = waves.Sample(point, time);
			lowest = Math.Min(lowest, sample.Height);
			highest = Math.Max(highest, sample.Height);

			Assert.That(waves.Sample(point, time), Is.EqualTo(sample), "The same point and time gave a different surface.");
		}

		Assert.Multiple(() =>
		{
			Assert.That(highest, Is.LessThanOrEqualTo(settings.WaveHeight + 1e-4f));
			Assert.That(lowest, Is.GreaterThanOrEqualTo(-settings.WaveHeight - 1e-4f));
			Assert.That(highest - lowest, Is.GreaterThan(settings.WaveHeight * 0.5f), "The sea barely moves.");
			Assert.That(
				WaterOceanWaves.Build(settings).Sample(new Vector2(5.0f, 7.0f), 3.0),
				Is.EqualTo(waves.Sample(new Vector2(5.0f, 7.0f), 3.0)),
				"Building the same settings again gave a different sea.");
		});
	}

	[Test]
	public void OceanWaves_PhasesStayFineAfterHours()
	{
		var waves = WaterOceanWaves.Build(RoughSea());
		Span<float> early = stackalloc float[WaterOceanWaves.WaveCount];
		Span<float> late = stackalloc float[WaterOceanWaves.WaveCount];

		waves.GetPhases(10.0, early);
		waves.GetPhases(10.0 + (100000.0 * 2.0 * Math.PI / waves.Waves[0].AngularFrequency), late);

		Assert.That(late[0], Is.EqualTo(early[0]).Within(1e-3f));
		for (var i = 0; i < WaterOceanWaves.WaveCount; i++)
		{
			Assert.That(late[i], Is.InRange(0.0f, 2.0f * MathF.PI));
		}
	}

	[Test]
	public void OceanWaves_UnsetSettingsGiveACalmSea()
	{
		var waves = WaterOceanWaves.Build(default);
		var sample = waves.Sample(new Vector2(1000.0f, -2000.0f), 50.0);

		Assert.Multiple(() =>
		{
			Assert.That(waves.IsCalm, Is.True);
			Assert.That(sample.Height, Is.EqualTo(0.0f));
			Assert.That(sample.Normal.Y, Is.EqualTo(1.0f).Within(1e-6f));
		});
	}

	[Test]
	public void Surface_CalmOceanIsFlatAtSeaLevelEverywhere()
	{
		var surface = new WaterSurface(WaterMap.Empty, new WaterOcean(SeaLevel, WaterOceanWaves.Calm));

		foreach (var point in new[] { new Vector3(0.0f, 0.0f, 0.0f), new Vector3(9000.0f, 30.0f, -12000.0f) })
		{
			Assert.That(surface.TrySample(point, 99.0, out var sample), Is.True);
			Assert.Multiple(() =>
			{
				Assert.That(sample.Height, Is.EqualTo(SeaLevel));
				Assert.That(sample.Depth, Is.EqualTo(SeaLevel - point.Y).Within(1e-4f));
				Assert.That(sample.IsSubmerged, Is.EqualTo(point.Y < SeaLevel));
				Assert.That(sample.Flow, Is.EqualTo(Vector3.Zero));
				Assert.That(sample.Normal.Y, Is.EqualTo(1.0f).Within(1e-6f));
				Assert.That(sample.IsOcean, Is.True);
			});
		}
	}

	[Test]
	public void Surface_RiverSlopesDownhillAndFlowsDownstream()
	{
		// 100 m along +Z, falling from 12 m to 10 m, 6 m wide, flowing at 2 m/s.
		var river = River(
			Point(0.0f, 12.0f, 0.0f, width: 6.0f, flowSpeed: 2.0f),
			Point(0.0f, 10.0f, 100.0f, width: 6.0f, flowSpeed: 2.0f));
		var surface = Surface(river, Matrix4x4.Identity);

		Assert.That(surface.TrySample(new Vector3(0.0f, 0.0f, 50.0f), 0.0, out var middle), Is.True);
		Assert.Multiple(() =>
		{
			Assert.That(middle.Height, Is.EqualTo(11.0f).Within(0.02f));
			Assert.That(middle.Depth, Is.EqualTo(11.0f).Within(0.02f));
			Assert.That(middle.Flow.Z, Is.EqualTo(2.0f).Within(0.01f));
			Assert.That(MathF.Abs(middle.Flow.X), Is.LessThan(0.01f));
			Assert.That(middle.Flow.Y, Is.EqualTo(0.0f));
			Assert.That(middle.Normal.Z, Is.EqualTo(0.02f).Within(0.002f), "The normal leans downstream by the slope, 2 m in 100.");
			Assert.That(middle.IsOcean, Is.False);
		});

		Assert.That(surface.TrySample(new Vector3(2.5f, 0.0f, 25.0f), 0.0, out var nearBank), Is.True);
		Assert.That(nearBank.Height, Is.EqualTo(11.5f).Within(0.02f));
		Assert.That(surface.TrySample(new Vector3(5.0f, 0.0f, 25.0f), 0.0, out _), Is.False, "Beyond the bank.");
		Assert.That(surface.TrySample(new Vector3(0.0f, 0.0f, 120.0f), 0.0, out _), Is.False, "Past the mouth.");
	}

	[Test]
	public void Surface_RiverFollowsItsEntity()
	{
		var river = River(Point(0.0f, 0.0f, 0.0f), Point(0.0f, 0.0f, 40.0f));
		var rotation = Matrix4x4.CreateRotationY(MathF.PI * 0.5f);
		var surface = Surface(river, rotation * Matrix4x4.CreateTranslation(100.0f, 5.0f, 0.0f));

		// Turned a quarter, the river runs along +X from x = 100.
		Assert.That(surface.TrySample(new Vector3(120.0f, 0.0f, 0.0f), 0.0, out var sample), Is.True);
		Assert.That(sample.Height, Is.EqualTo(5.0f).Within(0.01f));
		Assert.That(sample.Flow.X, Is.EqualTo(1.0f).Within(0.01f));
		Assert.That(surface.TrySample(new Vector3(0.0f, 0.0f, 20.0f), 0.0, out _), Is.False);
	}

	[Test]
	public void Surface_LakeIsFlatAndStill()
	{
		var lake = Lake(Square(0.0f, 0.0f, 30.0f));
		var surface = Surface(lake, Matrix4x4.CreateTranslation(0.0f, 42.0f, 0.0f));

		Assert.That(surface.TrySample(new Vector3(15.0f, 40.0f, 15.0f), 0.0, out var sample), Is.True);
		Assert.Multiple(() =>
		{
			Assert.That(sample.Height, Is.EqualTo(42.0f).Within(1e-4f));
			Assert.That(sample.Depth, Is.EqualTo(2.0f).Within(1e-4f));
			Assert.That(sample.IsSubmerged, Is.True);
			Assert.That(sample.Flow, Is.EqualTo(Vector3.Zero));
			Assert.That(sample.Normal.Y, Is.EqualTo(1.0f).Within(1e-5f));
		});

		Assert.That(surface.TrySample(new Vector3(35.0f, 40.0f, 15.0f), 0.0, out _), Is.False);
	}

	[Test]
	public void Surface_TheHigherOfOceanAndLakeWins()
	{
		var high = BuildShape(Lake(Square(0.0f, 0.0f, 20.0f)), Matrix4x4.CreateTranslation(0.0f, 25.0f, 0.0f));
		var low = BuildShape(Lake(Square(100.0f, 0.0f, 20.0f)), Matrix4x4.CreateTranslation(0.0f, 10.0f, 0.0f));
		var ocean = new WaterOcean(SeaLevel, WaterOceanWaves.Build(RoughSea()));
		var surface = new WaterSurface(WaterMap.Build([high, low]), ocean);

		Assert.That(surface.TrySample(new Vector3(10.0f, 0.0f, 10.0f), 5.0, out var upland), Is.True);
		Assert.That(surface.TrySample(new Vector3(110.0f, 0.0f, 10.0f), 5.0, out var lowland), Is.True);
		Assert.Multiple(() =>
		{
			Assert.That(upland.IsOcean, Is.False);
			Assert.That(upland.Height, Is.EqualTo(25.0f).Within(1e-4f));
			Assert.That(lowland.IsOcean, Is.True);
			var wave = ocean.Waves.Sample(new Vector2(110.0f, 10.0f), 5.0);
			Assert.That(lowland.Height, Is.EqualTo(SeaLevel + wave.Height).Within(1e-4f));
		});
	}

	[Test]
	public void Query_AnswersForTheWorldsBodiesAndFollowsChanges()
	{
		var world = new World(WorldTag.Game);
		var lakeEntity = world.CreateEntity("Lake", Matrix4x4.CreateTranslation(0.0f, 30.0f, 0.0f));
		AddBody(world, lakeEntity, Lake(Square(0.0f, 0.0f, 10.0f)));
		var oceanEntity = world.CreateEntity("Sea", Matrix4x4.CreateTranslation(0.0f, SeaLevel, 0.0f));
		world.AddComponent(oceanEntity, new WaterBody { Kind = WaterBodyKind.Ocean, Ocean = RoughSea() });
		new TransformSystem().PreRender(0.0f, world);

		Assert.That(WaterQuery.TrySample(world, new Vector3(5.0f, 29.0f, 5.0f), out var inLake), Is.True);
		Assert.That(inLake.Height, Is.EqualTo(30.0f).Within(1e-4f));
		Assert.That(WaterQuery.TrySample(world, new Vector3(500.0f, 0.0f, 5.0f), out var atSea), Is.True);
		Assert.That(atSea.IsOcean, Is.True);

		// Moved, the lake answers where it went; disabled, the ocean is gone.
		world.SetLocalPosition(lakeEntity, new Vector3(200.0f, 30.0f, 0.0f));
		world.SetEnabled(oceanEntity, false);
		new TransformSystem().PreRender(0.0f, world);

		Assert.That(WaterQuery.TrySample(world, new Vector3(205.0f, 29.0f, 5.0f), out var moved), Is.True);
		Assert.That(moved.Height, Is.EqualTo(30.0f).Within(1e-4f));
		Assert.That(WaterQuery.TrySample(world, new Vector3(5.0f, 29.0f, 5.0f), out _), Is.False);
		Assert.That(WaterQuery.TrySample(world, new Vector3(500.0f, 0.0f, 5.0f), out _), Is.False);
	}

	[Test]
	public void BodyMap_IndexesTexelsByBodyAndGameplayReadsLookZero()
	{
		var world = new World(WorldTag.Game);
		var first = world.CreateEntity("First", Matrix4x4.CreateTranslation(0.0f, 5.0f, 0.0f));
		AddBody(world, first, Lake(Square(0.0f, 0.0f, 10.0f)));
		var second = world.CreateEntity("Second", Matrix4x4.CreateTranslation(0.0f, 8.0f, 0.0f));
		AddBody(world, second, Lake(Square(50.0f, 0.0f, 10.0f)));
		new TransformSystem().PreRender(0.0f, world);

		var bodyMap = WaterQuery.GetBodyMap(world, out var bodies);
		Assert.That(bodyMap.TryGetTexel(10, 10, out var inFirst), Is.True);
		Assert.That(bodyMap.TryGetTexel(110, 10, out var inSecond), Is.True);

		Assert.Multiple(() =>
		{
			Assert.That(bodies[inFirst.Look], Is.EqualTo(first));
			Assert.That(bodies[inSecond.Look], Is.EqualTo(second));

			// Gameplay's surface is built from the same tiles, without the renderer's slots.
			var surface = WaterQuery.GetSurface(world);
			Assert.That(surface.Map.TryGetTexel(110, 10, out var gameplay), Is.True);
			Assert.That(gameplay.Look, Is.EqualTo(0));
			Assert.That(gameplay.Height, Is.EqualTo(8.0f).Within(1e-4f));

			// Asked again with nothing changed, it is the same map, not a rebuilt one.
			Assert.That(WaterQuery.GetBodyMap(world, out _), Is.SameAs(bodyMap));
		});
	}

	[Test]
	public void Query_WavesMoveWithTheWorldsWaterClock()
	{
		var world = new World(WorldTag.Game);
		var oceanEntity = world.CreateEntity("Sea", Matrix4x4.CreateTranslation(0.0f, SeaLevel, 0.0f));
		world.AddComponent(oceanEntity, new WaterBody { Kind = WaterBodyKind.Ocean, Ocean = RoughSea() });
		new TransformSystem().PreRender(0.0f, world);
		var system = new WaterSystem(WorldTag.Game);
		var point = new Vector3(3.0f, 0.0f, 4.0f);

		system.Update(0.5f, world);
		system.Update(0.25f, world);

		Assert.That(WaterQuery.GetTimeSeconds(world), Is.EqualTo(0.75).Within(1e-9));
		Assert.That(WaterQuery.TrySample(world, point, out var now), Is.True);
		Assert.That(WaterQuery.TrySample(world, point, 0.75, out var atTime), Is.True);
		Assert.That(now, Is.EqualTo(atTime));
		var expected = SeaLevel + WaterOceanWaves.Build(RoughSea()).Sample(new Vector2(3.0f, 4.0f), 0.75).Height;
		Assert.That(now.Height, Is.EqualTo(expected).Within(1e-4f));

		// Held, the clock stands still through frames.
		WaterQuery.SetTimeSeconds(world, 10.0, hold: true);
		system.Update(0.5f, world);
		Assert.That(WaterQuery.GetTimeSeconds(world), Is.EqualTo(10.0));
		WaterQuery.SetTimeSeconds(world, 10.0);
		system.Update(0.5f, world);
		Assert.That(WaterQuery.GetTimeSeconds(world), Is.EqualTo(10.5).Within(1e-9));
	}

	[Test]
	public void Service_AnswersFromTheWorldsWaterAndItsClock()
	{
		IWaterQueries water = new WaterQueries();
		var world = new World(WorldTag.Game);
		var lakeEntity = world.CreateEntity("Lake", Matrix4x4.CreateTranslation(0.0f, 30.0f, 0.0f));
		AddBody(world, lakeEntity, Lake(Square(0.0f, 0.0f, 10.0f)));
		var oceanEntity = world.CreateEntity("Sea", Matrix4x4.CreateTranslation(0.0f, SeaLevel, 0.0f));
		world.AddComponent(oceanEntity, new WaterBody { Kind = WaterBodyKind.Ocean, Ocean = RoughSea() });
		new TransformSystem().PreRender(0.0f, world);
		var atSea = new Vector3(500.0f, 0.0f, 5.0f);

		water.SetTimeSeconds(world, 12.5, hold: true);
		new WaterSystem(WorldTag.Game).Update(0.5f, world);

		Assert.That(water.GetTimeSeconds(world), Is.EqualTo(12.5), "Held, the clock stands still.");
		Assert.That(water.TrySample(world, new Vector3(5.0f, 29.0f, 5.0f), out var inLake), Is.True);
		Assert.That(inLake.Height, Is.EqualTo(30.0f).Within(1e-4f));
		Assert.That(inLake.IsSubmerged, Is.True);
		Assert.That(water.TrySample(world, atSea, out var now), Is.True);
		Assert.That(water.TrySample(world, atSea, 12.5, out var atTime), Is.True);
		Assert.That(now, Is.EqualTo(atTime));
		Assert.That(water.GetSurface(world).TrySample(atSea, 12.5, out var fromSurface), Is.True);
		Assert.That(fromSurface, Is.EqualTo(now), "The surface answers as the queries do, from any thread.");
		Assert.Throws<ArgumentOutOfRangeException>(() => water.SetTimeSeconds(world, double.NaN));
	}

	[Test]
	public void OceanGrid_RingsMeetWithoutGapsAndFaceUp()
	{
		var pieces = WaterOceanGrid.Build(1.5f);
		var camera = new Vector3(1234.567f, 40.0f, -987.654f);

		// Every vertex's rest position, per ring, as the shader places it.
		var positionsByRing = new Dictionary<int, HashSet<Vector2>>();
		foreach (var piece in pieces)
		{
			if (positionsByRing.TryGetValue(piece.Ring, out var set) == false)
			{
				set = [];
				positionsByRing.Add(piece.Ring, set);
			}

			var mesh = piece.Mesh;
			var used = mesh.Indices.Distinct().ToArray();
			foreach (var index in used)
			{
				Assert.That(mesh.Normals[index], Is.EqualTo(Vector3.Zero), "Grid vertices are marked by a zero normal.");
				set.Add(WaterOceanGrid.GetVertexPosition(mesh.Vertices[index], mesh.UVs[index], camera));
			}

			AssertTrianglesFaceUp(mesh);
		}

		Assert.That(positionsByRing.Keys, Has.Count.EqualTo(WaterOceanGrid.RingCount + 1));
		Assert.That(pieces, Has.Count.EqualTo(1 + (WaterOceanGrid.RingCount * 4)));

		// A ring's outer edge lands on the next ring's vertices, or halfway between two of them.
		foreach (var piece in pieces.Where(piece => piece.Ring < WaterOceanGrid.RingCount))
		{
			var mesh = piece.Mesh;
			var next = positionsByRing[piece.Ring + 1];
			foreach (var index in mesh.Indices.Distinct())
			{
				var uv = mesh.UVs[index];
				if (uv.X <= WaterOceanGrid.GetSpacing(piece.Ring))
				{
					continue;
				}

				var position = WaterOceanGrid.GetVertexPosition(mesh.Vertices[index], uv, camera);
				if (uv.Y > 0.5f)
				{
					var tangent = mesh.Tangents[index];
					var along = new Vector2(tangent.X, tangent.Z) * tangent.W;
					Assert.That(
						next.Contains(position - along) && next.Contains(position + along),
						Is.True,
						$"Ring {piece.Ring} vertex at {position} has no neighbours.");
					Assert.That(next.Contains(position), Is.False);
				}
				else
				{
					Assert.That(next.Contains(position), Is.True, $"Ring {piece.Ring} vertex at {position} is off the next ring.");
				}
			}
		}

		Assert.That(WaterOceanGrid.ExtentMeters, Is.GreaterThan(10000.0f));
	}

	[Test]
	public void OceanGrid_PiecesAreCulledWhereTheyAreDrawn()
	{
		var camera = new Vector3(5000.3f, 20.0f, -300.7f);
		foreach (var piece in WaterOceanGrid.Build(2.0f))
		{
			var transform = WaterOceanGrid.GetPieceTransform(piece.Ring, camera, SeaLevel);
			var mesh = piece.Mesh;
			var bounds = mesh.BoundingBox;
			var slack = WaterOceanGrid.GetSpacing(piece.Ring) * 2.0f;
			foreach (var index in mesh.Indices.Distinct())
			{
				var drawn = WaterOceanGrid.GetVertexPosition(mesh.Vertices[index], mesh.UVs[index], camera);
				var placed = Vector3.Transform(ToVector3(mesh.Vertices[index]), transform);
				Assert.That(MathF.Abs(drawn.X - placed.X), Is.LessThanOrEqualTo(slack));
				Assert.That(MathF.Abs(drawn.Y - placed.Z), Is.LessThanOrEqualTo(slack));
			}

			Assert.That(transform.Translation.Y, Is.EqualTo(SeaLevel));
			Assert.That(bounds.Size.Y, Is.EqualTo(4.0f).Within(1e-4f), "Bounds reach as high and low as the waves.");
		}
	}

	private static WaterOceanSettings RoughSea()
	{
		return new WaterOceanSettings
		{
			WaveHeight = 1.5f,
			Wavelength = 20.0f,
			DirectionDegrees = 30.0f,
			DirectionSpreadDegrees = 40.0f,
			Choppiness = 1.0f
		};
	}

	private static WaterSurface Surface(in BodyShape body, Matrix4x4 localToWorld)
	{
		return new WaterSurface(WaterMap.Build([BuildShape(body, localToWorld)]), null);
	}

	private static WaterMapShape BuildShape(in BodyShape body, Matrix4x4 localToWorld)
	{
		return WaterRuntimeCache.BuildShape(body.Body, body.Spline, localToWorld, 0);
	}

	private static void AddBody(World world, Entity entity, in BodyShape body)
	{
		world.AddComponent(entity, body.Spline);
		world.AddComponent(entity, body.Body);
	}

	private static BodyShape River(params WaterBodyPoint[] points)
	{
		return new BodyShape(
			new WaterBody { Kind = WaterBodyKind.River },
			WaterBody.CreateSpline(WaterBodyKind.River, points));
	}

	private static BodyShape Lake(Vector2[] outline)
	{
		var points = outline.Select(corner => new WaterBodyPoint { Position = new Vector3(corner.X, 0.0f, corner.Y) }).ToArray();

		return new BodyShape(new WaterBody { Kind = WaterBodyKind.Lake }, WaterBody.CreateSpline(WaterBodyKind.Lake, points));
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

	private static Vector2[] Square(float x, float z, float size)
	{
		return [new(x, z), new(x + size, z), new(x + size, z + size), new(x, z + size)];
	}

	private static Vector3 ToVector3(Vector4 value)
	{
		return new Vector3(value.X, value.Y, value.Z);
	}

	private static void AssertTrianglesFaceUp(Mesh mesh)
	{
		var vertices = mesh.Vertices;
		var indices = mesh.Indices;
		for (var i = 0; i < indices.Length; i += 3)
		{
			var a = ToVector3(vertices[indices[i]]);
			var b = ToVector3(vertices[indices[i + 1]]);
			var c = ToVector3(vertices[indices[i + 2]]);
			Assert.That(Vector3.Cross(b - a, c - a).Y, Is.GreaterThan(0.0f), $"Triangle {i / 3} faces away.");
		}
	}

	/// <summary>A water body and the spline that shapes it, as they sit on one entity.</summary>
	private readonly record struct BodyShape(WaterBody Body, Spline Spline);
}
