using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Editor.UnityImport;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class UnityWaterConversionTests
{
	[Test]
	public void Strip_BecomesARiverRunningDownhill()
	{
		// Three vertices across, four rows along +Z, rising, so the river has to be reversed to run downhill.
		const int across = 3;
		const int rows = 4;
		var positions = new List<float>();
		for (var row = 0; row < rows; row++)
		{
			for (var column = 0; column < across; column++)
			{
				positions.Add((column - 1) * 2.0f);
				positions.Add(row * 0.5f);
				positions.Add(row * 3.0f);
			}
		}

		var surface = new UnityWaterSurfaceExport
		{
			Name = "River",
			Shader = "NatureManufacture Shaders/Water/Water River",
			Positions = positions.ToArray(),
			Indices = StripIndices(across, rows)
		};

		var plan = UnityWaterConversion.Describe(surface, out var reason);

		Assert.That(plan, Is.Not.Null, reason);
		Assert.Multiple(() =>
		{
			Assert.That(plan!.Kind, Is.EqualTo(WaterBodyKind.River));
			Assert.That(plan.Points, Has.Length.EqualTo(rows));
			Assert.That(plan.Points[0].Position, Is.EqualTo(new Vector3(0.0f, 1.5f, 9.0f)));
			Assert.That(plan.Points[^1].Position, Is.EqualTo(Vector3.Zero));
			Assert.That(plan.Points.All(point => MathF.Abs(point.Width - 4.0f) < 1e-4f), Is.True);
			Assert.That(plan.Points.All(point => point.FlowSpeed > 0.6f), Is.True);

			// A 9.5° slope is a rapid: some foam, not full.
			Assert.That(plan.Points.All(point => point.Foam > 0.1f && point.Foam < 0.9f), Is.True);
		});
	}

	[Test]
	public void FlatPolygon_BecomesALakeAtItsHeight()
	{
		// A square as two triangles that share no vertices, the way an unwelded polygon mesh comes out.
		var corners = new[]
		{
			new Vector3(0.0f, 7.0f, 0.0f), new Vector3(10.0f, 7.0f, 0.0f), new Vector3(10.0f, 7.0f, 10.0f),
			new Vector3(0.0f, 7.0f, 0.0f), new Vector3(10.0f, 7.0f, 10.0f), new Vector3(0.0f, 7.0f, 10.0f)
		};
		var surface = new UnityWaterSurfaceExport
		{
			Name = "Lake",
			Shader = "NatureManufacture Shaders/Water/Water Swamp",
			Positions = corners.SelectMany(corner => new[] { corner.X, corner.Y, corner.Z }).ToArray(),
			Indices = [0, 1, 2, 3, 4, 5]
		};

		var plan = UnityWaterConversion.Describe(surface, out var reason);

		Assert.That(plan, Is.Not.Null, reason);
		Assert.Multiple(() =>
		{
			Assert.That(plan!.Kind, Is.EqualTo(WaterBodyKind.Lake));
			Assert.That(plan.Origin.Y, Is.EqualTo(7.0f).Within(1e-4f));
			Assert.That(plan.Points, Has.Length.EqualTo(4));
			Assert.That(plan.Points.All(point => point.Position.Y == 0.0f), Is.True);
		});
	}

	[Test]
	public void AddBody_PutsTheRiverOnAnOpenSplineAndTheLakeOnAClosedOne()
	{
		var world = new World(WorldTag.Authoring);
		var river = world.CreateEntity("River", Matrix4x4.Identity);
		var lake = world.CreateEntity("Lake", Matrix4x4.Identity);
		var riverPoints = new[]
		{
			new WaterBodyPoint { Position = Vector3.Zero, Width = 3.0f, FlowSpeed = 2.0f, Foam = 0.5f },
			new WaterBodyPoint { Position = Vector3.UnitZ * 5.0f, Width = 4.0f, FlowSpeed = 1.0f }
		};
		var corners = new[] { Vector3.Zero, Vector3.UnitX * 10.0f, new Vector3(10.0f, 0.0f, 10.0f) }
			.Select(corner => new WaterBodyPoint { Position = corner })
			.ToArray();
		var materialId = Guid.NewGuid();

		UnityWaterConversion.AddBody(world, river, new UnityWaterBodyPlan("River", WaterBodyKind.River, riverPoints, Vector3.Zero, null), materialId);
		UnityWaterConversion.AddBody(world, lake, new UnityWaterBodyPlan("Lake", WaterBodyKind.Lake, corners, Vector3.UnitY, null), materialId);

		var riverSpline = world.GetComponent<Spline>(river);
		var lakeSpline = world.GetComponent<Spline>(lake);
		Assert.Multiple(() =>
		{
			Assert.That(world.GetComponent<WaterBody>(river).Material.NodeId, Is.EqualTo(materialId));
			Assert.That(riverSpline.Closed, Is.False);
			Assert.That(riverSpline.Points, Is.EqualTo(riverPoints.Select(point => point.Position).ToArray()));
			Assert.That(riverSpline.GetChannelValues(WaterBody.WidthChannel), Is.EqualTo(new[] { 3.0f, 4.0f }));
			Assert.That(riverSpline.GetChannelValues(WaterBody.FlowSpeedChannel), Is.EqualTo(new[] { 2.0f, 1.0f }));
			Assert.That(riverSpline.GetChannelValues(WaterBody.FoamChannel), Is.EqualTo(new[] { 0.5f, 0.0f }));
			Assert.That(lakeSpline.Closed, Is.True);
			Assert.That(lakeSpline.Interpolation, Is.EqualTo(SplineInterpolation.Linear));
			Assert.That(world.GetComponent<WaterBody>(lake).IsValidWith(lakeSpline), Is.True);
		});
	}

	[Test]
	public void SwampMaterial_AbsorbsMoreAndBlueMost()
	{
		var deep = System.Text.Json.JsonSerializer.SerializeToElement(new[] { 0.0055f, 0.0043f, 0.001f, 0.0f });
		var properties = new Dictionary<string, System.Text.Json.JsonElement> { ["_DeepColor"] = deep };

		var swamp = UnityWaterConversion.DescribeMaterial("Swamp", "Water/Water Swamp", properties);
		var river = UnityWaterConversion.DescribeMaterial("River", "Water/Water River", properties);

		Assert.Multiple(() =>
		{
			Assert.That(swamp.Water.AbsorptionPerMeter.Z, Is.GreaterThan(swamp.Water.AbsorptionPerMeter.X));
			Assert.That(swamp.Water.AbsorptionPerMeter.Z, Is.GreaterThan(river.Water.AbsorptionPerMeter.Z));
		});
	}

	private static int[] StripIndices(int across, int rows)
	{
		var indices = new List<int>();
		for (var row = 0; row < rows - 1; row++)
		{
			for (var column = 0; column < across - 1; column++)
			{
				var v00 = (row * across) + column;
				indices.AddRange([v00, v00 + across, v00 + across + 1, v00 + across + 1, v00 + 1, v00]);
			}
		}

		return indices.ToArray();
	}
}
