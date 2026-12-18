using System.Diagnostics;
using WolfEngine.Editor.Tooling.Imaging;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// Renders the scenes of the RenderTests project through the editor's capture automation and compares each frame
/// with its reference image. The references are rendered on WARP, Direct3D 12's software adapter, which is
/// deterministic, so CI machines without a GPU can run these tests. See docs/render-tests.md.
/// </summary>
[TestFixture]
[Category("Render")]
public sealed class RenderRegressionTests
{
	private const int Width = 640;
	private const int Height = 360;
	private const int Frames = 30;

	// WARP renders the same frame every run, so a match could be exact. The tolerance leaves room for a WARP or
	// CPU difference while still catching anything visible.
	private const int ChannelTolerance = 8;
	private const double MaxDifferingPixelFraction = 0.001;

	private static readonly TimeSpan EditorTimeout = TimeSpan.FromMinutes(5);

	[TestCase("Primitives")]
	public void SceneMatchesItsReference(string scene)
	{
		if (Environment.GetEnvironmentVariable("WOLF_RENDER_TESTS") != "1")
		{
			Assert.Ignore("Render tests run with WOLF_RENDER_TESTS=1; see docs/render-tests.md.");
		}

		if (OperatingSystem.IsWindows() == false)
		{
			Assert.Ignore("Render tests run on Windows: their references are rendered on WARP.");
		}

		var outputDirectory = Directory.CreateDirectory(Path.Combine(OutputRoot(), scene)).FullName;
		var actualPath = Path.Combine(outputDirectory, "actual.png");
		var logPath = Path.Combine(outputDirectory, "editor.log");
		File.Delete(actualPath);

		var exitCode = RunEditor(scene, actualPath, logPath);
		Assert.That(exitCode, Is.EqualTo(0), $"The editor failed to capture '{scene}'.\n{Tail(logPath)}");
		Assert.That(File.Exists(actualPath), Is.True, $"The editor wrote no capture for '{scene}'.\n{Tail(logPath)}");
		TestContext.AddTestAttachment(actualPath, $"{scene}: actual");

		var referencePath = Path.Combine(RepositoryRoot(), "RenderTests", "References", scene + ".png");
		if (Environment.GetEnvironmentVariable("WOLF_UPDATE_RENDER_REFERENCES") == "1")
		{
			File.Copy(actualPath, referencePath, overwrite: true);
			Assert.Pass($"Wrote {referencePath}");
		}

		Assert.That(File.Exists(referencePath), Is.True,
			$"No reference at {referencePath}. Check {actualPath} and copy it there, or run with WOLF_UPDATE_RENDER_REFERENCES=1.");

		var actual = RgbaImage.Load(actualPath);
		var reference = RgbaImage.Load(referencePath);
		Assert.That((actual.Width, actual.Height), Is.EqualTo((reference.Width, reference.Height)), "Capture size");

		var comparison = Compare(actual, reference);
		var diffPath = Path.Combine(outputDirectory, "diff.png");
		comparison.Diff.SavePng(diffPath);
		TestContext.AddTestAttachment(diffPath, $"{scene}: differing pixels in red");

		var fraction = comparison.DifferingPixels / (double)(actual.Width * actual.Height);
		Assert.That(fraction, Is.LessThanOrEqualTo(MaxDifferingPixelFraction),
			$"{comparison.DifferingPixels} pixels ({fraction:P3}) differ from the reference by more than " +
			$"{ChannelTolerance}/255, the largest by {comparison.LargestDifference}. The capture and a diff are in " +
			$"{outputDirectory}; if the change is intended, copy actual.png to {referencePath}.");
	}

	private static int RunEditor(string scene, string capturePath, string logPath)
	{
		var startInfo = new ProcessStartInfo(EditorExecutable())
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false
		};
		foreach (var argument in new[]
		         {
			         "--project", Path.Combine(RepositoryRoot(), "RenderTests", "Project"),
			         "--scene", $"Assets/Scenes/{scene}/{scene}.scene.json",
			         "--width", Width.ToString(), "--height", Height.ToString(),
			         "--frames", Frames.ToString(),
			         "--capture", capturePath,
			         "--quit"
		         })
		{
			startInfo.ArgumentList.Add(argument);
		}

		// The references are WARP renders; WOLF_D3D_ADAPTER set to anything else renders on the GPU instead.
		if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WOLF_D3D_ADAPTER")))
		{
			startInfo.Environment["WOLF_D3D_ADAPTER"] = "warp";
		}

		using var log = new StreamWriter(logPath);
		using var process = new Process { StartInfo = startInfo };
		process.OutputDataReceived += (_, line) => Write(log, line.Data);
		process.ErrorDataReceived += (_, line) => Write(log, line.Data);
		process.Start();
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();

		if (process.WaitForExit(EditorTimeout) == false)
		{
			process.Kill(entireProcessTree: true);
			process.WaitForExit();
			Write(log, $"Killed the editor after {EditorTimeout.TotalMinutes} minutes.");
			return -1;
		}

		process.WaitForExit();
		return process.ExitCode;
	}

	private static void Write(StreamWriter log, string? line)
	{
		if (line is null)
		{
			return;
		}

		lock (log)
		{
			log.WriteLine(line);
		}
	}

	private static (int DifferingPixels, int LargestDifference, RgbaImage Diff) Compare(RgbaImage actual, RgbaImage reference)
	{
		var diff = new RgbaImage(actual.Width, actual.Height);
		var differing = 0;
		var largest = 0;
		for (var offset = 0; offset < actual.Pixels.Length; offset += 4)
		{
			var difference = 0;
			for (var channel = 0; channel < 3; channel++)
			{
				difference = Math.Max(difference, Math.Abs(actual.Pixels[offset + channel] - reference.Pixels[offset + channel]));
			}

			largest = Math.Max(largest, difference);
			if (difference > ChannelTolerance)
			{
				differing++;
				diff.Pixels[offset] = 255;
				diff.Pixels[offset + 1] = 0;
				diff.Pixels[offset + 2] = 0;
			}
			else
			{
				// The reference, dimmed, so the red pixels can be placed.
				var grey = (byte)((reference.Pixels[offset] + reference.Pixels[offset + 1] + reference.Pixels[offset + 2]) / 9);
				diff.Pixels[offset] = grey;
				diff.Pixels[offset + 1] = grey;
				diff.Pixels[offset + 2] = grey;
			}

			diff.Pixels[offset + 3] = 255;
		}

		return (differing, largest, diff);
	}

	private static string Tail(string path) =>
		File.Exists(path) ? string.Join('\n', File.ReadLines(path).Where(line => line.Contains("Library Build") == false).TakeLast(20)) : "";

	private static string OutputRoot() =>
		Environment.GetEnvironmentVariable("WOLF_RENDER_TEST_OUTPUT") is { Length: > 0 } output
			? output
			: Path.Combine(TestContext.CurrentContext.WorkDirectory, "RenderTests");

	/// <summary>The editor built in the same configuration as these tests; WOLF_RENDER_TEST_EDITOR overrides it.</summary>
	private static string EditorExecutable()
	{
		if (Environment.GetEnvironmentVariable("WOLF_RENDER_TEST_EDITOR") is { Length: > 0 } editor)
		{
			return editor;
		}

		// The tests run from WolfEngine.Editor.Tests/bin/<configuration>/<framework>.
		var configuration = new DirectoryInfo(TestContext.CurrentContext.TestDirectory).Parent!.Name;
		var path = Path.Combine(RepositoryRoot(), "WolfEngine.Editor", "bin", configuration, "net10.0", "WolfEngine.Editor.exe");
		Assert.That(File.Exists(path), Is.True, $"No editor at {path}; build WolfEngine.Editor in {configuration} first.");
		return path;
	}

	private static string RepositoryRoot() =>
		Path.GetFullPath(Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", ".."));
}
