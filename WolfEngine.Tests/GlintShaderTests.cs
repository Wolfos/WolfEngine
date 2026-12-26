using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SharpMetal.Foundation;
using SharpMetal.Metal;
using WolfEngine.Editor.Tooling;
using WolfEngine.Platform;
using WolfEngine.Rendering.Abstraction;

namespace WolfEngine.Tests;

/// <summary>
/// Runs glints.slang on the GPU over a flat surface and checks its statistics: glints move light between pixels, so they
/// must not add or remove any, and they must not jump as a pixel's shape on the surface changes. See docs/glints.md.
/// </summary>
[TestFixture]
public sealed class GlintShaderTests
{
	private const int Width = 512;
	private const int PixelCount = Width * Width;

	private const string Kernel = """
		import "Common/glints.slang";

		cbuffer GlintTestSettings : register(b0)
		{
			float4 flakes;
			float4 footprint;
			float4 light;
			float4 parameterization;
		};

		RWStructuredBuffer<float> g_Results : register(u1);

		[shader("compute")]
		[numthreads(64, 1, 1)]
		void GlintTestCS(uint3 id : SV_DispatchThreadID)
		{
			float unitsPerMetre = parameterization.x;
			float2 along = float2(cos(footprint.z), sin(footprint.z));
			float2 across = float2(-along.y, along.x);
			float2 pixel = float2(float(id.x % 512u), float(id.x / 512u));
			// Positions follow a fixed grid, so the same pixels can be compared between footprints.
			float2 world = pixel * footprint.w;

			Glints glints;
			glints.flakeSize = flakes.x;
			glints.brightness = flakes.y;

			GlintSurface surface;
			surface.position = world * unitsPerMetre;
			surface.positionDdx = along * footprint.x * footprint.y * unitsPerMetre;
			surface.positionDdy = across * footprint.x * unitsPerMetre;
			surface.worldDdx = float3(along.x, 0.0f, along.y) * footprint.x * footprint.y;
			surface.worldDdy = float3(across.x, 0.0f, across.y) * footprint.x;
			surface.normal = float3(0.0f, 1.0f, 0.0f);
			surface.tangent = float3(1.0f, 0.0f, 0.0f);
			surface.viewDirection = float3(0.0f, 1.0f, 0.0f);
			surface.roughness = flakes.z;

			g_Results[id.x] = EvaluateGlints(glints, surface, light.xyz);
		}
		""";

	[SetUp]
	public void RequireMetal()
	{
		if (OperatingSystem.IsMacOS() == false)
		{
			Assert.Ignore("Runs the shader on Metal only.");
		}
	}

	[Test]
	[SupportedOSPlatform("macos")]
	public void Glints_OnAverage_AreAsBrightAsTheSmoothHighlight()
	{
		using var harness = new Harness();

		Assert.Multiple(() =>
		{
			foreach (var pixelSize in new[] { 0.0002f, 0.0007f, 0.003f, 0.011f, 0.04f })
			{
				foreach (var anisotropy in new[] { 1.0f, 1.7f, 6.0f, 27.0f, 150.0f })
				{
					foreach (var lightAngle in new[] { 0.05f, 0.4f })
					{
						var settings = new Settings
						{
							PixelSize = pixelSize,
							Anisotropy = anisotropy,
							Orientation = 0.6f + anisotropy,
							LightAngle = lightAngle,
							Spacing = MathF.Max(pixelSize * anisotropy, 0.0005f) * 1.37f
						};
						var results = harness.Run(settings);
						var mean = results.Average();

						Assert.That(mean, Is.EqualTo(1.0f).Within(0.06f), settings.ToString());
					}
				}
			}
		});
	}

	[Test]
	[SupportedOSPlatform("macos")]
	public void Glints_AreAsBrightInARoughSurfaceAsInASmoothOne()
	{
		using var harness = new Harness();

		// What a flake reflects is its ratio times the height of the highlight, which falls with the square of alpha.
		var peaks = new[] { 0.3f, 0.6f, 1.0f }
			.Select(roughness =>
			{
				// Pixels the size of a flake, so that flakes do not add up.
				var results = harness.Run(new Settings
				{
					Roughness = roughness,
					Brightness = 10.0f,
					LightAngle = 0.0f,
					PixelSize = 0.0005f,
					Spacing = 0.0007f
				});
				var brightest = results.Where(value => value > 0.0f).Order().ToArray();
				var typical = brightest[(int)(brightest.Length * 0.9f)];
				return typical / MathF.Pow(roughness, 4.0f);
			})
			.ToArray();

		TestContext.Out.WriteLine("Flake brightness by roughness: " + string.Join(", ", peaks.Select(value => value.ToString("F0"))));
		Assert.That(peaks[1], Is.EqualTo(peaks[0]).Within(35).Percent);
		Assert.That(peaks[2], Is.EqualTo(peaks[0]).Within(35).Percent);
	}

	[Test]
	[SupportedOSPlatform("macos")]
	public void Glints_WithManyFlakesInAPixel_BecomeTheSmoothHighlight()
	{
		using var harness = new Harness();
		var deviations = new List<double>();
		foreach (var pixelSize in new[] { 0.001f, 0.004f, 0.016f, 0.064f, 0.256f })
		{
			var results = harness.Run(new Settings { PixelSize = pixelSize, Spacing = pixelSize * 1.37f });
			deviations.Add(Math.Sqrt(results.Average(value => (value - 1.0) * (value - 1.0))));
		}

		TestContext.Out.WriteLine("Deviation from the smooth highlight: " + string.Join(", ", deviations.Select(value => value.ToString("F3"))));
		Assert.That(deviations, Is.Ordered.Descending);
		Assert.That(deviations[0], Is.GreaterThan(1.0), "single flakes stand out up close");
		Assert.That(deviations[^1], Is.Zero, "far away the highlight is exactly the smooth one");
	}

	[Test]
	[SupportedOSPlatform("macos")]
	public void Glints_AsTheFootprintChanges_DoNotJump()
	{
		using var harness = new Harness();

		// Through every kind of grid change: scale levels, anisotropy levels and orientations.
		const int stepCount = 240;
		var steps = new List<(float Start, float End, double Change)>();
		var previous = harness.Run(FootprintAt(0.0f));
		for (var step = 1; step <= stepCount; step++)
		{
			var results = harness.Run(FootprintAt(step / (float)stepCount));
			steps.Add(((step - 1) / (float)stepCount, step / (float)stepCount, MeanChange(previous, results)));
			previous = results;
		}

		// A continuous change shrinks with the step. A jump keeps its size in whichever half of the step holds it.
		foreach (var (start, end, change) in steps.OrderByDescending(step => step.Change).Take(12))
		{
			var low = start;
			var high = end;
			var remaining = change;
			for (var halving = 0; halving < 12; halving++)
			{
				var middle = (low + high) * 0.5f;
				var atMiddle = harness.Run(FootprintAt(middle));
				var lowerChange = MeanChange(harness.Run(FootprintAt(low)), atMiddle);
				var upperChange = MeanChange(atMiddle, harness.Run(FootprintAt(high)));
				if (lowerChange > upperChange)
				{
					high = middle;
				}
				else
				{
					low = middle;
				}

				remaining = Math.Max(lowerChange, upperChange);
			}

			TestContext.Out.WriteLine($"{change:F3} in the step from {start:F4}, {remaining:F4} after narrowing it down to {low:F5}.");
			Assert.That(remaining, Is.LessThan(0.03), FootprintAt(low).ToString());
		}
	}

	private static Settings FootprintAt(float progress)
	{
		return new Settings
		{
			PixelSize = 0.002f * MathF.Pow(2.0f, progress * 1.6f),
			Anisotropy = 1.0f + progress * 9.0f,
			Orientation = progress * 3.0f,
			LightAngle = 0.1f,
			Spacing = 0.01f
		};
	}

	private static double MeanChange(float[] first, float[] second)
	{
		var total = 0.0;
		for (var i = 0; i < first.Length; i++)
		{
			total += Math.Abs(first[i] - second[i]);
		}

		return total / first.Length;
	}

	[Test]
	[SupportedOSPlatform("macos")]
	public void Glints_DoNotDependOnTheUnitsOfTheParameterization()
	{
		using var harness = new Harness();
		var deviations = new[] { 0.01f, 1.0f, 40.0f }
			.Select(units => harness.Run(new Settings { PixelSize = 0.003f, Spacing = 0.0041f, UnitsPerMetre = units }))
			.Select(results => Math.Sqrt(results.Average(value => (value - 1.0) * (value - 1.0))))
			.ToArray();

		Assert.That(deviations[1], Is.EqualTo(deviations[0]).Within(12).Percent);
		Assert.That(deviations[2], Is.EqualTo(deviations[0]).Within(12).Percent);
	}

	private sealed record Settings
	{
		public float FlakeSize { get; init; } = 0.0005f;
		public float Brightness { get; init; } = 1.0f;
		public float Roughness { get; init; } = 0.5f;
		public float PixelSize { get; init; } = 0.002f;
		public float Anisotropy { get; init; } = 1.0f;
		public float Orientation { get; init; }
		public float LightAngle { get; init; } = 0.1f;
		public float UnitsPerMetre { get; init; } = 1.0f;

		/// <summary>The distance between the positions that are evaluated, in metres.</summary>
		public float Spacing { get; init; } = 0.003f;
	}

	[SupportedOSPlatform("macos")]
	private sealed class Harness : IDisposable
	{
		private readonly MTLDevice _device;
		private readonly MTLCommandQueue _queue;
		private readonly MTLComputePipelineState _pipeline;
		private readonly MTLBuffer _settings;
		private readonly MTLBuffer _results;
		private readonly uint _settingsRegister;
		private readonly uint _resultsRegister;

		public Harness()
		{
			var directory = Directory.CreateTempSubdirectory("wolf-glints-");
			try
			{
				var sourcePath = Path.Combine(directory.FullName, "glint_test.compute.slang");
				File.WriteAllText(sourcePath, Kernel);
				var shader = ShaderCompiler.CompileComputeShader(
					sourcePath,
					"GlintTestCS",
					GraphicsBackendKind.Metal,
					[ResolveShaderDirectory()]);
				_settingsRegister = shader.ReflectionLayout.GetConstantBuffer("GlintTestSettings").RegisterIndex;
				_resultsRegister = shader.ReflectionLayout.GetResource("g_Results").RegisterIndex;

				var libraryPath = Path.Combine(directory.FullName, "glint_test.metallib");
				File.WriteAllBytes(libraryPath, shader.Bytecode.ToArray());
				_device = MTLDevice.CreateSystemDefaultDevice();
				_queue = _device.NewCommandQueue();

				using var nsPath = NSStringHelper.From(libraryPath);
				using var name = NSStringHelper.From("GlintTestCS");
				var error = new NSError(IntPtr.Zero);
				var library = _device.NewLibrary(nsPath, ref error);
				_pipeline = _device.NewComputePipelineState(library.NewFunction(name), ref error);
				Assert.That(_pipeline.NativePtr, Is.Not.EqualTo(IntPtr.Zero), "The test kernel's pipeline was not created.");
			}
			finally
			{
				directory.Delete(recursive: true);
			}

			_settings = _device.NewBuffer(16 * sizeof(float), MTLResourceOptions.ResourceStorageModeShared);
			_results = _device.NewBuffer(PixelCount * sizeof(float), MTLResourceOptions.ResourceStorageModeShared);
		}

		public float[] Run(Settings settings)
		{
			float[] parameters =
			[
				settings.FlakeSize, settings.Brightness, settings.Roughness, 0.0f,
				settings.PixelSize, settings.Anisotropy, settings.Orientation, settings.Spacing,
				MathF.Sin(settings.LightAngle), MathF.Cos(settings.LightAngle), 0.0f, 0.0f,
				settings.UnitsPerMetre, 0.0f, 0.0f, 0.0f
			];
			Marshal.Copy(parameters, 0, _settings.Contents, parameters.Length);

			var commandBuffer = _queue.CommandBuffer();
			var encoder = commandBuffer.ComputeCommandEncoder();
			encoder.SetComputePipelineState(_pipeline);
			encoder.SetBuffer(_settings, 0, _settingsRegister);
			encoder.SetBuffer(_results, 0, _resultsRegister);
			encoder.DispatchThreadgroups(
				new MTLSize { width = PixelCount / 64, height = 1, depth = 1 },
				new MTLSize { width = 64, height = 1, depth = 1 });
			encoder.EndEncoding();
			commandBuffer.Commit();
			commandBuffer.WaitUntilCompleted();

			var results = new float[PixelCount];
			Marshal.Copy(_results.Contents, results, 0, results.Length);

			return results;
		}

		public void Dispose()
		{
			_settings.Dispose();
			_results.Dispose();
			_pipeline.Dispose();
			_queue.Dispose();
		}
	}

	private static string ResolveShaderDirectory() => Path.GetFullPath(Path.Combine(
		TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "WolfEngine", "Shaders"));
}
