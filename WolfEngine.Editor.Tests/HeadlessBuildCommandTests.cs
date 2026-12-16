using WolfEngine.Editor.Build;

namespace WolfEngine.Editor.Tests;

/// <summary>The editor's <c>--build</c> command line.</summary>
[TestFixture]
public sealed class HeadlessBuildCommandTests
{
	[Test]
	public void ProjectAndOutput_AreReadAsFullPaths()
	{
		var parsed = HeadlessBuildCommand.TryParse(["--build", "Game", "Builds/Game"], out var command, out var error);

		Assert.That(parsed, Is.True, error);
		Assert.That(command!.ProjectPath, Is.EqualTo(Path.GetFullPath("Game")));
		Assert.That(command.OutputPath, Is.EqualTo(Path.GetFullPath("Builds/Game")));
		Assert.That(command.Target, Is.Null);
		Assert.That(command.Debug, Is.False);
	}

	[Test]
	public void TargetAndDebug_MayComeInAnyOrder()
	{
		var parsed = HeadlessBuildCommand.TryParse(
			["--build", "--debug", "/Projects/Game", "--target", "ios-arm64", "/Builds/Game"],
			out var command,
			out var error);

		Assert.That(parsed, Is.True, error);
		Assert.That(command!.ProjectPath, Is.EqualTo(Path.GetFullPath("/Projects/Game")));
		Assert.That(command.OutputPath, Is.EqualTo(Path.GetFullPath("/Builds/Game")));
		Assert.That(command.Target, Is.EqualTo("ios-arm64"));
		Assert.That(command.Debug, Is.True);
	}

	private static readonly string[][] ArgumentsMissingAPath =
	[
		["--build"],
		["--build", "/Projects/Game"],
		["--build", "/Projects/Game", "--debug"]
	];

	private static readonly string[][] ArgumentsWithATargetWithoutValue =
	[
		["--build", "/Projects/Game", "/Builds/Game", "--target"],
		["--build", "/Projects/Game", "/Builds/Game", "--target", "--debug"]
	];

	[TestCaseSource(nameof(ArgumentsMissingAPath))]
	public void MissingProjectOrOutput_IsAnError(string[] args)
	{
		var parsed = HeadlessBuildCommand.TryParse(args, out var command, out var error);

		Assert.That(parsed, Is.False);
		Assert.That(command, Is.Null);
		Assert.That(error, Does.Contain("project folder and the output folder"));
	}

	[TestCaseSource(nameof(ArgumentsWithATargetWithoutValue))]
	public void TargetWithoutARuntimeIdentifier_IsAnError(string[] args)
	{
		var parsed = HeadlessBuildCommand.TryParse(args, out _, out var error);

		Assert.That(parsed, Is.False);
		Assert.That(error, Does.Contain("--target"));
	}

	[Test]
	public void TargetGivenTwice_IsAnError()
	{
		var parsed = HeadlessBuildCommand.TryParse(
			["--build", "/Projects/Game", "/Builds/Game", "--target", "osx-arm64", "--target", "ios-arm64"],
			out _,
			out var error);

		Assert.That(parsed, Is.False);
		Assert.That(error, Does.Contain("more than once"));
	}

	[Test]
	public void UnknownOption_IsAnError()
	{
		var parsed = HeadlessBuildCommand.TryParse(["--build", "/Projects/Game", "/Builds/Game", "--release"], out _, out var error);

		Assert.That(parsed, Is.False);
		Assert.That(error, Does.Contain("'--release'"));
	}

	[Test]
	public void AThirdPath_IsAnError()
	{
		var parsed = HeadlessBuildCommand.TryParse(["--build", "/Projects/Game", "/Builds/Game", "/Extra"], out _, out var error);

		Assert.That(parsed, Is.False);
		Assert.That(error, Does.Contain("'/Extra'"));
	}

	[Test]
	public void OnlyArgumentsStartingWithBuild_AskForABuild()
	{
		Assert.That(HeadlessBuildCommand.IsRequested(["--build", "/Projects/Game", "/Builds/Game"]), Is.True);
		Assert.That(HeadlessBuildCommand.IsRequested(["--project", "/Projects/Game", "--build"]), Is.False);
		Assert.That(HeadlessBuildCommand.IsRequested([]), Is.False);
	}

	[Test]
	public void Run_WithInvalidArguments_PrintsUsageAndReturnsTheUsageExitCode()
	{
		using var output = new StringWriter();
		using var error = new StringWriter();

		var exitCode = HeadlessBuildCommand.Run(["--build", "/Projects/Game"], output, error);

		Assert.That(exitCode, Is.EqualTo(HeadlessBuildCommand.UsageExitCode));
		Assert.That(error.ToString(), Does.Contain(HeadlessBuildCommand.Usage));
	}

	[Test]
	public void Run_OnAFolderThatIsNotAProject_FailsWithANonZeroExitCode()
	{
		var folder = Path.Combine(Path.GetTempPath(), "WolfEngineHeadlessBuildTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(folder);
		try
		{
			using var output = new StringWriter();
			using var error = new StringWriter();

			var exitCode = HeadlessBuildCommand.Run(["--build", folder, Path.Combine(folder, "Build")], output, error);

			Assert.That(exitCode, Is.EqualTo(HeadlessBuildCommand.FailedExitCode));
			Assert.That(error.ToString(), Does.StartWith("Build failed:"));
			Assert.That(Directory.Exists(Path.Combine(folder, "Build")), Is.False);
		}
		finally
		{
			Directory.Delete(folder, recursive: true);
		}
	}
}
