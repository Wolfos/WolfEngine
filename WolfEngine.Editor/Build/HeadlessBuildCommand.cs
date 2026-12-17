using Microsoft.Extensions.DependencyInjection;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.Build;

/// <summary>
/// The editor's <c>--build</c> mode: opens a project with <see cref="HeadlessEditor"/>, which imports its assets, and
/// builds the game with <see cref="GameBuilder"/>, without the editor's window or renderer. See
/// docs/command-line-builds.md.
/// </summary>
internal sealed class HeadlessBuildCommand
{
	public const string BuildOption = "--build";
	public const string TargetOption = "--target";
	public const string DebugOption = "--debug";
	public const string Usage = "--build <projectPath> <outputPath> [--target <rid>] [--debug]";

	public const int SucceededExitCode = 0;
	public const int FailedExitCode = 1;
	public const int UsageExitCode = 2;

	/// <summary>The project folder, as a full path.</summary>
	public required string ProjectPath { get; init; }

	/// <summary>The folder the game is built into, as a full path. The build replaces what is there.</summary>
	public required string OutputPath { get; init; }

	/// <summary>The runtime identifier to build for, or null for this machine. See <see cref="GameBuildOptions.Target"/>.</summary>
	public string? Target { get; init; }

	/// <summary>Whether the build is a Debug build with gameplay symbols, rather than the configuration the project sets.</summary>
	public bool Debug { get; init; }

	/// <summary>Whether <paramref name="args"/> ask for a build rather than the editor.</summary>
	public static bool IsRequested(string[] args)
	{
		return args.Length > 0 && args[0] == BuildOption;
	}

	/// <summary>
	/// Parses <c>--build &lt;projectPath&gt; &lt;outputPath&gt; [--target &lt;rid&gt;] [--debug]</c>. The options may come
	/// in any order after <c>--build</c>.
	/// </summary>
	/// <returns>False, with <paramref name="error"/> saying why, when the arguments are not a valid build command.</returns>
	public static bool TryParse(string[] args, out HeadlessBuildCommand? command, out string error)
	{
		command = null;
		error = string.Empty;
		if (IsRequested(args) == false)
		{
			error = $"A build command starts with {BuildOption}.";
			return false;
		}

		string? projectPath = null;
		string? outputPath = null;
		string? target = null;
		var debug = false;
		for (var index = 1; index < args.Length; index++)
		{
			var argument = args[index];
			if (argument == DebugOption)
			{
				debug = true;
				continue;
			}

			if (argument == TargetOption)
			{
				if (target is not null)
				{
					error = $"{TargetOption} is given more than once.";
					return false;
				}

				if (index + 1 >= args.Length || args[index + 1].StartsWith("--", StringComparison.Ordinal))
				{
					error = $"{TargetOption} needs a runtime identifier, such as osx-arm64.";
					return false;
				}

				index++;
				target = args[index];
				continue;
			}

			if (argument.StartsWith("--", StringComparison.Ordinal))
			{
				error = $"Unknown option '{argument}'.";
				return false;
			}

			if (projectPath is null)
			{
				projectPath = argument;
			}
			else if (outputPath is null)
			{
				outputPath = argument;
			}
			else
			{
				error = $"Unexpected argument '{argument}'.";
				return false;
			}
		}

		if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(outputPath))
		{
			error = "A build needs the project folder and the output folder.";
			return false;
		}

		command = new HeadlessBuildCommand
		{
			ProjectPath = Path.GetFullPath(projectPath),
			OutputPath = Path.GetFullPath(outputPath),
			Target = target,
			Debug = debug
		};
		return true;
	}

	/// <summary>Parses <paramref name="args"/> and runs the build.</summary>
	/// <returns>
	/// The process exit code: <see cref="SucceededExitCode"/>, <see cref="FailedExitCode"/> when the project could not be
	/// opened or built, or <see cref="UsageExitCode"/> when the arguments are not a valid build command.
	/// </returns>
	public static int Run(string[] args, TextWriter output, TextWriter error)
	{
		ArgumentNullException.ThrowIfNull(output);
		ArgumentNullException.ThrowIfNull(error);

		if (TryParse(args, out var command, out var parseError) == false)
		{
			error.WriteLine(parseError);
			error.WriteLine($"Usage: WolfEngine.Editor {Usage}");
			return UsageExitCode;
		}

		return command!.Run(output, error);
	}

	/// <summary>Opens the project, importing its assets, and builds the game.</summary>
	/// <returns><see cref="SucceededExitCode"/>, or <see cref="FailedExitCode"/> with the reason written to <paramref name="error"/>.</returns>
	public int Run(TextWriter output, TextWriter error)
	{
		ArgumentNullException.ThrowIfNull(output);
		ArgumentNullException.ThrowIfNull(error);

		try
		{
			output.WriteLine($"Opening '{ProjectPath}' and importing its assets.");
			using var editor = HeadlessEditor.Open(ProjectPath);
			ReportDeferredSources(editor, error);

			var build = editor.Services.GetRequiredService<IGameBuildService>();
			build.Build(OutputPath, Debug, Target);

			return SucceededExitCode;
		}
		catch (Exception exception)
		{
			error.WriteLine($"Build failed: {exception.Message}");
			return FailedExitCode;
		}
	}

	private static void ReportDeferredSources(HeadlessEditor editor, TextWriter error)
	{
		var deferred = editor.AssetPipeline.GetDeferredSources(editor.ProjectRootPath);
		if (deferred.Count == 0) return;

		error.WriteLine(
			$"{deferred.Count} asset sources need the GPU to import, such as '{deferred[0].RelativeSourcePath}', and were " +
			"not imported. The build fails if the game uses one: open the project in the editor once to import them.");
	}
}
