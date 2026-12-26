namespace WolfEngine.Editor;

/// <summary>
/// What another application, such as a launcher, tells the editor to open: <c>--project &lt;folder&gt;</c> and
/// <c>--content-root &lt;folder&gt;</c>. Without them the editor finds its own content and opens the last project.
/// </summary>
internal sealed class EditorLaunchOptions
{
	public const string ProjectOption = "--project";
	public const string CreateOption = "--create-project";
	public bool CreateProject { get; private init; }
	public const string ContentRootOption = "--content-root";

	/// <summary>The project to open, or null when the arguments do not just ask for a project.</summary>
	public string? ProjectPath { get; private init; }

	/// <summary>The folder holding the engine's shaders and built-in content, or null to use the editor's own.</summary>
	public string? EngineContentRoot { get; private init; }

	/// <summary>The arguments without <see cref="ContentRootOption"/>, for <c>EditorAutomationOptions</c>.</summary>
	public required string[] RemainingArguments { get; init; }

	public static bool TryParse(string[] args, out EditorLaunchOptions? options, out string error)
	{
		options = null;
		error = string.Empty;

		var remaining = args.ToList();
		string? contentRoot = null;
		var index = remaining.IndexOf(ContentRootOption);
		if (index >= 0)
		{
			if (index + 1 >= remaining.Count || string.IsNullOrWhiteSpace(remaining[index + 1]))
			{
				error = $"{ContentRootOption} needs the engine folder.";
				return false;
			}

			contentRoot = EngineContentLocator.Resolve(remaining[index + 1]);
			if (contentRoot is null)
			{
				error = $"'{remaining[index + 1]}' does not hold the engine's shaders and built-in content.";
				return false;
			}

			remaining.RemoveRange(index, 2);
		}

		if (remaining.Contains(CreateOption))
		{
			if (remaining.Count != 2 || remaining[0] != CreateOption || remaining[1].StartsWith("--", StringComparison.Ordinal))
			{
				error = "--create-project needs one directory and cannot be combined with --project or automation commands.";
				return false;
			}

			if (!Projects.EditorProjectService.TryGetNewProjectPath(remaining[1], out var destination, out error))
				return false;

			options = new EditorLaunchOptions
			{
				CreateProject = true, ProjectPath = destination, EngineContentRoot = contentRoot, RemainingArguments = []
			};
			return true;
		}

		// With more arguments than the project, --project belongs to a capture command.
		var opensProject = remaining.Count == 2 && remaining[0] == ProjectOption && string.IsNullOrWhiteSpace(remaining[1]) == false;
		options = new EditorLaunchOptions
		{
			ProjectPath = opensProject ? Path.GetFullPath(remaining[1]) : null,
			EngineContentRoot = contentRoot,
			RemainingArguments = remaining.ToArray()
		};
		return true;
	}
}
