using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using SharpMetal.Foundation;
using SharpMetal.Metal;
using WolfEngine.Platform;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Tests;

/// <summary>
/// Guards the stack memory the Metal driver reserves for engine compute kernels. The driver gives every GPU thread
/// the stack of the largest kernel the process has run and reserves it for all threads the GPU can hold, so a few KB
/// per thread costs hundreds of MB, outside Metal's own allocation count. See docs/metal-shader-stack.md.
/// </summary>
[TestFixture]
[NonParallelizable]
public sealed partial class MetalShaderStackTests
{
	// Kernels without ray tracing need almost no stack; terrain detail generation is the largest at about 2.3 KB.
	private const double NonRayTracingBudgetKilobytes = 3.0;

	// Any ray query costs about 5.5 KB on Apple GPUs; the DDGI probe trace is the largest at about 8 KB.
	private const double RayTracingBudgetKilobytes = 9.0;

	private const int CalibrationKilobytes = 2;

	// A step in the process footprint this large after one dispatch is the kernel growing the stack reservation.
	private const long RaiseThresholdBytes = 16L * 1024 * 1024;

	private const string CalibrationSource = """
		#include <metal_stdlib>
		using namespace metal;

		kernel void Trivial(device float* output [[buffer(0)]], uint index [[thread_position_in_grid]])
		{
			output[index] = float(index);
		}

		// A dynamically indexed local array lives on the stack: 512 floats is 2 KB per thread.
		kernel void Calibration(device float* output [[buffer(0)]], constant uint& seed [[buffer(1)]],
			uint index [[thread_position_in_grid]])
		{
			float values[512];
			for (uint i = 0; i < 512; i++)
			{
				values[i] = float(i ^ seed ^ index);
			}

			float sum = 0;
			uint cursor = index * seed;
			for (uint i = 0; i < 64; i++)
			{
				cursor = cursor * 1664525u + 1013904223u;
				sum += values[cursor % 512];
			}

			output[index] = sum;
		}
		""";

	[Test]
	public void EngineComputeKernelsKeepTheDriverStackSmall()
	{
		if (OperatingSystem.IsMacOS())
		{
			MeasureEngineKernels();
			return;
		}

		Assert.Ignore("The driver stack reservation is measured on Metal only.");
	}

	[SupportedOSPlatform("macos")]
	private static void MeasureEngineKernels()
	{
		var kernels = CompileEngineKernels();
		var device = MTLDevice.CreateSystemDefaultDevice();
		var queue = device.NewCommandQueue();

		var calibrationLibrary = CompileSource(device, CalibrationSource);
		Dispatch(device, queue, calibrationLibrary, "Trivial");
		var baseline = ReadDriverStackBytes();
		Dispatch(device, queue, calibrationLibrary, "Calibration");
		var calibrated = ReadDriverStackBytes();
		var bytesPerKilobyte = (calibrated - baseline) / (double)CalibrationKilobytes;
		if (bytesPerKilobyte <= 0)
		{
			Assert.Inconclusive(
				$"A {CalibrationKilobytes} KB stack did not grow the driver's reservation ({baseline} -> {calibrated} bytes), " +
				"so the GPU had already run a kernel with a larger stack or the driver no longer works this way.");
		}

		// The reservation only grows, so kernels without ray tracing are measured before the ones with it.
		var nonRayTracing = kernels.Where(kernel => kernel.UsesRayTracing == false).ToArray();
		var rayTracing = kernels.Where(kernel => kernel.UsesRayTracing).ToArray();
		var nonRayTracingRaises = DispatchAll(device, queue, nonRayTracing);
		var nonRayTracingKilobytes = Math.Max(
			CalibrationKilobytes,
			(ReadDriverStackBytes() - baseline) / bytesPerKilobyte);
		var rayTracingRaises = DispatchAll(device, queue, rayTracing);
		var rayTracingKilobytes = (ReadDriverStackBytes() - baseline) / bytesPerKilobyte;

		TestContext.Out.WriteLine(
			$"{nonRayTracing.Length} kernels without ray tracing: {nonRayTracingKilobytes:F1} KB per thread; " +
			$"{rayTracing.Length} with: {rayTracingKilobytes:F1} KB; {bytesPerKilobyte / (1024 * 1024):F0} MB per KB.");

		Assert.Multiple(() =>
		{
			Assert.That(nonRayTracingKilobytes, Is.LessThanOrEqualTo(NonRayTracingBudgetKilobytes),
				"A kernel without ray tracing needs too much stack per thread. " +
				"Kernels that grew the reservation, in the order they ran; the last one needs the most:\n" +
				nonRayTracingRaises);
			Assert.That(rayTracingKilobytes, Is.LessThanOrEqualTo(RayTracingBudgetKilobytes),
				"A ray tracing kernel needs too much stack per thread. " +
				"Kernels that grew the reservation, in the order they ran; the last one needs the most, " +
				"and the first also pays the fixed cost of ray queries:\n" +
				rayTracingRaises);
		});
	}

	private static List<CompiledKernel> CompileEngineKernels()
	{
		var catalog = new EngineShaderCatalog();
		var compiler = new ShaderCompiler();
		var kernels = new List<CompiledKernel>();
		foreach (var request in catalog.GetDeclaredRuntimeRequests(GraphicsBackendKind.Metal))
		{
			if (request.Kind != ShaderRequestKind.Compute)
			{
				continue;
			}

			var library = compiler.GetArtifact(request).Bytecode.Compute;
			if (library is null)
			{
				continue;
			}

			kernels.Add(new CompiledKernel(request.ToString(), request.ComputeEntryPoint!, library.Value.ToArray()));
		}

		return kernels;
	}

	[SupportedOSPlatform("macos")]
	private static string DispatchAll(MTLDevice device, MTLCommandQueue queue, IReadOnlyList<CompiledKernel> kernels)
	{
		var raises = new StringBuilder();
		foreach (var kernel in kernels)
		{
			var library = LoadLibrary(device, kernel.Library);
			var before = ReadProcessFootprint();
			Dispatch(device, queue, library, kernel.EntryPoint);
			var raise = ReadProcessFootprint() - before;
			if (raise >= RaiseThresholdBytes)
			{
				raises.AppendLine($"  +{raise / (1024 * 1024)} MB  {kernel.Name}");
			}
		}

		return raises.Length == 0 ? "  (none)" : raises.ToString();
	}

	/// <summary>
	/// Encodes an empty dispatch: no thread runs, so the kernel's unbound resources are never read, but the driver
	/// still sizes the stack reservation for it.
	/// </summary>
	[SupportedOSPlatform("macos")]
	private static void Dispatch(MTLDevice device, MTLCommandQueue queue, MTLLibrary library, string entryPoint)
	{
		using var name = NSStringHelper.From(entryPoint);
		var function = library.NewFunction(name);
		Assert.That(function.NativePtr, Is.Not.EqualTo(IntPtr.Zero), $"The library does not define '{entryPoint}'.");

		var error = new NSError(IntPtr.Zero);
		var pipeline = device.NewComputePipelineState(function, ref error);
		Assert.That(pipeline.NativePtr, Is.Not.EqualTo(IntPtr.Zero), $"Could not create a pipeline for '{entryPoint}'.");

		var commandBuffer = queue.CommandBuffer();
		var encoder = commandBuffer.ComputeCommandEncoder();
		encoder.SetComputePipelineState(pipeline);
		encoder.DispatchThreadgroups(
			new MTLSize { width = 0, height = 1, depth = 1 },
			new MTLSize { width = 32, height = 1, depth = 1 });
		encoder.EndEncoding();
		commandBuffer.Commit();
		commandBuffer.WaitUntilCompleted();
	}

	[SupportedOSPlatform("macos")]
	private static MTLLibrary CompileSource(MTLDevice device, string source)
	{
		using var text = NSStringHelper.From(source);
		using var options = new MTLCompileOptions();
		var error = new NSError(IntPtr.Zero);
		var library = device.NewLibrary(text, options, ref error);
		Assert.That(library.NativePtr, Is.Not.EqualTo(IntPtr.Zero), "The calibration kernels did not compile.");

		return library;
	}

	[SupportedOSPlatform("macos")]
	private static MTLLibrary LoadLibrary(MTLDevice device, byte[] metallib)
	{
		var path = Path.Combine(Path.GetTempPath(), $"wolf-stack-test-{Guid.NewGuid():N}.metallib");
		File.WriteAllBytes(path, metallib);
		try
		{
			using var nsPath = NSStringHelper.From(path);
			var error = new NSError(IntPtr.Zero);
			var library = device.NewLibrary(nsPath, ref error);
			Assert.That(library.NativePtr, Is.Not.EqualTo(IntPtr.Zero), "An engine kernel's library did not load.");

			return library;
		}
		finally
		{
			File.Delete(path);
		}
	}

	/// <summary>
	/// The driver's stack reservation, read from the GPU memory the process owns but has not mapped. The test creates
	/// no private resources of its own, so this is the reservation plus a small fixed amount.
	/// </summary>
	private static long ReadDriverStackBytes()
	{
		var startInfo = new ProcessStartInfo("/usr/bin/footprint")
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false
		};
		startInfo.ArgumentList.Add("-p");
		startInfo.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
		using var process = Process.Start(startInfo)!;
		var output = process.StandardOutput.ReadToEnd();
		process.WaitForExit();

		foreach (var line in output.Split('\n'))
		{
			if (line.Contains("Owned physical footprint (unmapped) (graphics)", StringComparison.Ordinal) == false)
			{
				continue;
			}

			var match = SizePattern().Match(line);
			if (match.Success)
			{
				return ParseSize(match.Groups["value"].Value, match.Groups["unit"].Value);
			}
		}

		// No line means the process owns no unmapped GPU memory at all.
		return 0;
	}

	private static long ParseSize(string value, string unit)
	{
		var number = double.Parse(value, CultureInfo.InvariantCulture);
		var scale = unit switch
		{
			"B" => 1.0,
			"KB" => 1024.0,
			"MB" => 1024.0 * 1024,
			"GB" => 1024.0 * 1024 * 1024,
			_ => throw new FormatException($"Unknown size unit '{unit}' in footprint output.")
		};

		return (long)(number * scale);
	}

	private static long ReadProcessFootprint()
	{
		// rusage_info_v2: a 16-byte UUID, then six 64-bit counters before ri_phys_footprint.
		var buffer = new byte[256];
		if (proc_pid_rusage(Environment.ProcessId, 2, buffer) != 0)
		{
			return 0;
		}

		return BitConverter.ToInt64(buffer, 72);
	}

	[DllImport("libproc", EntryPoint = "proc_pid_rusage")]
	private static extern int proc_pid_rusage(int pid, int flavor, byte[] buffer);

	[GeneratedRegex(@"^\s*(?<value>[0-9.]+)\s*(?<unit>B|KB|MB|GB)\b")]
	private static partial Regex SizePattern();

	private sealed class CompiledKernel
	{
		private static readonly byte[] RayTracingMarker = Encoding.ASCII.GetBytes("air.instance_acceleration_structure");

		public CompiledKernel(string name, string entryPoint, byte[] library)
		{
			Name = name;
			EntryPoint = entryPoint;
			Library = library;
			UsesRayTracing = library.AsSpan().IndexOf(RayTracingMarker) >= 0;
		}

		public string Name { get; }
		public string EntryPoint { get; }
		public byte[] Library { get; }
		public bool UsesRayTracing { get; }
	}
}
