using System.Numerics;
using System.Text.Json;
using WolfEngine.Editor.UnityImport;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class UnityCrestWaterConversionTests
{
	[Test]
	public void SplineWithHeightAndFlow_BecomesARiverAsWideAsTheRibbon()
	{
		var spline = Spline(
			"River",
			radius: 20.0f,
			[Input("height"), Input("flow"), Input("foam"), Input("waves", "Assets/RiverSpectrum.asset")],
			Point(0.0f, 30.0f, 0.0f, radiusMultiplier: 1.0f, flow: 1.5f, foam: 0.0f),
			Point(0.0f, 25.0f, 50.0f, radiusMultiplier: 2.0f, flow: 4.0f, foam: 0.6f),
			Point(0.0f, 20.0f, 100.0f, radiusMultiplier: 0.5f, flow: null, foam: null));

		var plan = UnityCrestWaterConversion.Describe(Export(spline));

		Assert.That(plan.Bodies, Has.Count.EqualTo(1));
		var body = plan.Bodies[0].Body;
		Assert.Multiple(() =>
		{
			Assert.That(plan.Bodies[0].Key, Is.EqualTo("crest:g1_0"));
			Assert.That(body.Kind, Is.EqualTo(WaterBodyKind.River));
			Assert.That(body.Origin, Is.EqualTo(Vector3.Zero));

			// The points sit on Crest's surface: the height input puts the water at each point's own height.
			Assert.That(body.Points.Select(point => point.Position), Is.EqualTo(new[]
			{
				new Vector3(0.0f, 30.0f, 0.0f),
				new Vector3(0.0f, 25.0f, 50.0f),
				new Vector3(0.0f, 20.0f, 100.0f)
			}));
			Assert.That(body.Points.Select(point => point.Width), Is.EqualTo(new[] { 20.0f, 40.0f, 10.0f }));

			// A point without flow or foam data takes Crest's defaults.
			Assert.That(
				body.Points.Select(point => point.FlowSpeed),
				Is.EqualTo(new[] { 1.5f, 4.0f, UnityCrestWaterConversion.DefaultFlowVelocity }));
			Assert.That(body.Points.Select(point => point.Foam), Is.EqualTo(new[] { 0.0f, 0.6f, UnityCrestWaterConversion.DefaultFoamAmount }));
			Assert.That(plan.Approximations, Has.Some.Contains("local RiverSpectrum waves").And.Some.Contains("River"));
		});
	}

	[Test]
	public void SplineWithoutFlowOrFoamInputs_IsStillWaterWithoutFoam()
	{
		var spline = Spline(
			"Canal",
			radius: 10.0f,
			[Input("height")],
			Point(0.0f, 17.8f, 0.0f, foam: 1.0f),
			Point(0.0f, 18.4f, 40.0f, foam: 1.0f));

		var body = UnityCrestWaterConversion.Describe(Export(spline)).Bodies.Single().Body;

		Assert.Multiple(() =>
		{
			// Not level, so not a lake: a river that does not flow.
			Assert.That(body.Kind, Is.EqualTo(WaterBodyKind.River));
			Assert.That(body.Points.All(point => point.FlowSpeed == 0.0f), Is.True);
			Assert.That(body.Points.All(point => point.Foam == 0.0f), Is.True);
		});
	}

	[Test]
	public void NegativeFlow_ReversesTheRiver()
	{
		var spline = Spline(
			"Backwards",
			radius: 10.0f,
			[Input("height"), Input("flow")],
			Point(0.0f, 10.0f, 0.0f, flow: -2.0f),
			Point(0.0f, 12.0f, 30.0f, flow: -3.0f));

		var body = UnityCrestWaterConversion.Describe(Export(spline)).Bodies.Single().Body;

		Assert.Multiple(() =>
		{
			Assert.That(body.Points[0].Position, Is.EqualTo(new Vector3(0.0f, 12.0f, 30.0f)));
			Assert.That(body.Points.Select(point => point.FlowSpeed), Is.EqualTo(new[] { 3.0f, 2.0f }));
		});
	}

	[Test]
	public void LeftOffset_MovesThePointsToTheRibbonsCentre()
	{
		var spline = Spline(
			"Bank",
			radius: 10.0f,
			[Input("height"), Input("flow")],
			Point(0.0f, 5.0f, 0.0f, flow: 1.0f),
			Point(0.0f, 5.0f, 20.0f, flow: 1.0f));
		spline.Offset = "Left";

		var body = UnityCrestWaterConversion.Describe(Export(spline)).Bodies.Single().Body;

		// Along +Z Crest's normal is +X, and a left ribbon spans from the points to 10 m toward -X.
		Assert.That(body.Points[0].Position, Is.EqualTo(new Vector3(-5.0f, 5.0f, 0.0f)));
	}

	[Test]
	public void LevelStillSpline_BecomesALakeShapedLikeTheRibbon()
	{
		var spline = Spline(
			"DunesLake",
			radius: 40.0f,
			[Input("height"), Input("waves", "Assets/LakeSpectrum.asset")],
			Point(0.0f, 19.5f, 0.0f),
			Point(100.0f, 19.5f, 0.0f));

		var body = UnityCrestWaterConversion.Describe(Export(spline)).Bodies.Single().Body;
		var xs = body.Points.Select(point => point.Position.X).ToArray();
		var zs = body.Points.Select(point => point.Position.Z).ToArray();

		Assert.Multiple(() =>
		{
			Assert.That(body.Kind, Is.EqualTo(WaterBodyKind.Lake));
			Assert.That(body.Origin, Is.EqualTo(new Vector3(0.0f, 19.5f, 0.0f)));

			// Two points make a straight ribbon: a 100 × 40 m rectangle, thinned to its corners.
			Assert.That(body.Points, Has.Length.EqualTo(4));
			Assert.That(xs.Min(), Is.EqualTo(0.0f).Within(1e-3f));
			Assert.That(xs.Max(), Is.EqualTo(100.0f).Within(1e-3f));
			Assert.That(zs.Min(), Is.EqualTo(-20.0f).Within(1e-3f));
			Assert.That(zs.Max(), Is.EqualTo(20.0f).Within(1e-3f));
		});
	}

	[Test]
	public void LevelSplineWithZeroFlow_IsALake()
	{
		var spline = Spline(
			"Pond",
			radius: 20.0f,
			[Input("height"), Input("flow")],
			Point(0.0f, 24.5f, 0.0f, flow: 0.0f),
			Point(0.0f, 24.5f, 30.0f, flow: 0.0f));

		var body = UnityCrestWaterConversion.Describe(Export(spline)).Bodies.Single().Body;

		Assert.That(body.Kind, Is.EqualTo(WaterBodyKind.Lake));
	}

	[Test]
	public void RibbonThatCrossesItself_FallsBackToAStillRiver()
	{
		// A tight U whose 120 m wide ribbon folds over itself on the inside of the bend.
		var spline = Spline(
			"Swamp",
			radius: 120.0f,
			[Input("height")],
			Point(0.0f, 22.0f, 0.0f),
			Point(100.0f, 22.0f, 0.0f),
			Point(100.0f, 22.0f, 30.0f),
			Point(0.0f, 22.0f, 30.0f));

		var plan = UnityCrestWaterConversion.Describe(Export(spline));

		Assert.Multiple(() =>
		{
			Assert.That(plan.Bodies.Single().Body.Kind, Is.EqualTo(WaterBodyKind.River));
			Assert.That(plan.Approximations, Has.Some.Contains("crosses itself"));
		});
	}

	[Test]
	public void SplinesWithoutAHeightInputOrInactive_AreSkippedWithAReason()
	{
		var foamOnly = Spline("Foam trail", 10.0f, [Input("foam")], Point(0.0f, 0.0f, 0.0f), Point(0.0f, 0.0f, 10.0f));
		var inactive = Spline("Old river", 10.0f, [Input("height")], Point(0.0f, 0.0f, 0.0f), Point(0.0f, 0.0f, 10.0f));
		inactive.Active = false;
		var disabledHeight = Spline(
			"Disabled",
			10.0f,
			[Input("height", enabled: false), Input("waves")],
			Point(0.0f, 0.0f, 0.0f),
			Point(0.0f, 0.0f, 10.0f));

		var plan = UnityCrestWaterConversion.Describe(Export(foamOnly, inactive, disabledHeight));

		Assert.Multiple(() =>
		{
			Assert.That(plan.Bodies, Is.Empty);
			Assert.That(plan.Skipped, Has.Count.EqualTo(3));
			Assert.That(plan.Skipped[0], Does.Contain("Foam trail").And.Contain("only feeds foam"));
			Assert.That(plan.Skipped[1], Does.Contain("inactive"));
			Assert.That(plan.Skipped[2], Does.Contain("only feeds waves"));
		});
	}

	[Test]
	public void WaterFromAnotherScene_IsNamedAndKeyedByThatScene()
	{
		var spline = Spline("Pond", 20.0f, [Input("height")], Point(0.0f, 19.0f, 0.0f), Point(30.0f, 19.0f, 0.0f));

		var body = UnityCrestWaterConversion.Describe(Export(spline), "Chunk 16, 16").Bodies.Single();

		Assert.Multiple(() =>
		{
			Assert.That(body.Body.Name, Is.EqualTo("Pond (Chunk 16, 16)"));
			Assert.That(body.Key, Is.EqualTo("crest:Chunk 16, 16:g1_0"));
		});
	}

	[Test]
	public void WaterOfSeveralScenes_ReportsOneLinePerKindOfApproximation()
	{
		var river = Spline(
			"River",
			20.0f,
			[Input("height"), Input("waves", "Assets/RiverSpectrum.asset")],
			Point(0.0f, 30.0f, 0.0f),
			Point(0.0f, 20.0f, 100.0f));
		var stream = Spline(
			"Stream",
			10.0f,
			[Input("height"), Input("waves", "Assets/RiverSpectrum.asset")],
			Point(0.0f, 30.0f, 0.0f),
			Point(0.0f, 20.0f, 100.0f));
		var notes = new Dictionary<string, List<string>>(StringComparer.Ordinal);

		UnityCrestWaterConversion.Describe(Export(river), null, notes);
		var plan = UnityCrestWaterConversion.Describe(Export(stream), "Chunk 19, 18", notes);

		var waves = plan.Approximations.Where(line => line.Contains("local RiverSpectrum waves")).ToList();
		Assert.That(waves, Has.Count.EqualTo(1));
		Assert.That(waves[0], Does.Contain("River, Stream (Chunk 19, 18)"));
	}

	[Test]
	public void Ocean_GetsWavesWithTheSpectrumsEnergyAtItsSeaLevel()
	{
		var export = Export();
		export.Ocean = new UnityCrestOceanExport { Id = "g9_0", Name = "Sea", SeaLevel = 16.8f, GlobalWindSpeedKmh = 150.0f };
		export.Waves.Add(new UnityCrestInputExport
		{
			Type = "Crest.ShapeFFT",
			Kind = "waves",
			Spectrum = "Assets/Waves.asset",
			HeadingDegrees = 0.0f
		});
		export.Spectra.Add(BoatWakesSpectrum());

		var plan = UnityCrestWaterConversion.Describe(export);
		var ocean = plan.Ocean!;

		Assert.Multiple(() =>
		{
			Assert.That(ocean.SeaLevel, Is.EqualTo(16.8f));
			Assert.That(ocean.Key, Is.EqualTo("crest:g9_0"));

			// The 128-256 m octave is the longest one on; the waves' variance matches the spectrum's, about 0.15 m RMS.
			Assert.That(ocean.Waves.Wavelength, Is.EqualTo(128.0f * MathF.Sqrt(2.0f)).Within(0.01f));
			var waves = WaterOceanWaves.Build(ocean.Waves);
			var rms = MathF.Sqrt(waves.Waves.Sum(wave => wave.Amplitude * wave.Amplitude) * 0.5f);
			Assert.That(rms, Is.EqualTo(0.149f).Within(0.01f));

			// Crest heads 0° toward +X; WolfEngine's 0° is +Z.
			Assert.That(ocean.Waves.DirectionDegrees, Is.EqualTo(90.0f));
			Assert.That(ocean.Waves.DirectionSpreadDegrees, Is.EqualTo(90.0f));
			Assert.That(ocean.Waves.Choppiness, Is.EqualTo(0.845f).Within(1e-4f));
		});
	}

	[Test]
	public void OceanWithoutWaveShapes_IsCalm()
	{
		var export = Export();
		export.Ocean = new UnityCrestOceanExport { Name = "Water", SeaLevel = -19.4f };

		var plan = UnityCrestWaterConversion.Describe(export);

		Assert.That(plan.Ocean!.Waves.WaveHeight, Is.Zero);
	}

	[Test]
	public void Material_TakesCrestsScatterColourAndDepthFog()
	{
		var properties = new Dictionary<string, JsonElement>
		{
			["_ScatterColourBase"] = JsonSerializer.SerializeToElement(new[] { 0.016f, 0.031f, 0.04f, 0.0f }),
			["_DepthFogDensity"] = JsonSerializer.SerializeToElement(new[] { 0.07f, 0.08f, 0.09f, 0.0f }),
			["_Smoothness"] = JsonSerializer.SerializeToElement(0.75f),
			["_TextureNormals"] = JsonSerializer.SerializeToElement("Assets/WaveNormals.png")
		};

		var material = UnityCrestWaterConversion.DescribeMaterial("Ocean High", properties);

		Assert.Multiple(() =>
		{
			Assert.That(material.ScatterColor, Is.EqualTo(new Vector3(0.016f, 0.031f, 0.04f)));
			Assert.That(material.Water.AbsorptionPerMeter, Is.EqualTo(new Vector3(0.07f, 0.08f, 0.09f)));
			Assert.That(material.Roughness, Is.EqualTo(0.25f).Within(1e-6f));
			Assert.That(material.NormalPath, Is.EqualTo("Assets/WaveNormals.png"));
		});
	}

	[Test]
	public void Ribbon_FollowsCrestsCurveThroughEveryPoint()
	{
		var points = new[] { new Vector3(0.0f, 0.0f, 0.0f), new Vector3(50.0f, 0.0f, 50.0f), new Vector3(100.0f, 0.0f, 0.0f) };

		var (left, right) = UnityCrestWaterConversion.BuildRibbon(points, [1.0f, 1.0f, 1.0f], 10.0f, "Center", false, 1);

		Assert.Multiple(() =>
		{
			Assert.That(left, Has.Length.EqualTo(right.Length));

			// 4 m apart at one subdivision, as in Crest.
			Assert.That(left.Length, Is.EqualTo((int)MathF.Ceiling((2.0f * 50.0f * MathF.Sqrt(2.0f)) / 4.0f)));

			// The ends sit 5 m either side of the first and last points; the middle passes over the apex, a little
			// inside it, since Crest smooths the edges after offsetting them.
			Assert.That(Vector3.Distance(left[0], right[0]), Is.EqualTo(10.0f).Within(1e-3f));
			var middle = (left[left.Length / 2] + right[right.Length / 2]) * 0.5f;
			Assert.That(middle.Z, Is.EqualTo(50.0f).Within(1.5f));
		});
	}

	private static UnityCrestWaterExport Export(params UnityCrestSplineExport[] splines)
	{
		var export = new UnityCrestWaterExport { FormatVersion = 1 };
		export.Splines.AddRange(splines);

		return export;
	}

	private static UnityCrestSplineExport Spline(
		string name,
		float radius,
		List<UnityCrestInputExport> inputs,
		params UnityCrestPointExport[] points)
	{
		return new UnityCrestSplineExport
		{
			Id = "g1_0",
			Name = name,
			Path = "Water/" + name,
			Radius = radius,
			Inputs = inputs,
			Points = points.ToList()
		};
	}

	private static UnityCrestInputExport Input(string kind, string? spectrum = null, bool enabled = true)
	{
		return new UnityCrestInputExport
		{
			Type = "Crest." + kind,
			Kind = kind,
			Enabled = enabled,
			Spectrum = spectrum
		};
	}

	private static UnityCrestPointExport Point(
		float x,
		float y,
		float z,
		float? radiusMultiplier = 1.0f,
		float? flow = null,
		float? foam = null)
	{
		return new UnityCrestPointExport
		{
			Position = [x, y, z],
			RadiusMultiplier = radiusMultiplier,
			FlowVelocity = flow,
			FoamAmount = foam
		};
	}

	/// <summary>A sea spectrum taken from Crest's WavesBoatWakes example.</summary>
	private static UnityCrestSpectrumExport BoatWakesSpectrum()
	{
		return new UnityCrestSpectrumExport
		{
			Path = "Assets/Waves.asset",
			PowerLog =
			[
				-7.593099f, -6.840524f, -6.0879493f, -5.3353744f, -4.5827994f, -3.8302243f, -3.0776494f,
				-2.3250742f, -1.5724993f, -0.8199243f, -0.06734933f, 0.68522567f, 1.4378006f, 2.1903756f
			],
			PowerDisabled = [1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 1, 1],
			Multiplier = 0.13f,
			GravityScale = 0.5f,
			Chop = 1.69f,
			WaveDirectionVariance = 90.0f
		};
	}
}
