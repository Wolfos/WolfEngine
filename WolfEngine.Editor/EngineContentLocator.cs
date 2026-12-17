namespace WolfEngine.Editor;

/// <summary>
/// Finds the folder holding the engine's shader sources and built-in content for a process that did not get it passed
/// in: a packaged editor carries both beside its executable, and a build from source finds the engine project above it.
/// </summary>
internal static class EngineContentLocator
{
	private const string EngineProjectFolder = "WolfEngine";
	private const string EngineProjectFile = "WolfEngine.csproj";

	/// <summary>
	/// The engine content folder for an executable in <paramref name="baseDirectory"/>: that folder itself when it carries
	/// the engine's content, otherwise the engine project folder in the nearest folder above it that has one, directly or
	/// as an engine checkout (a game with the engine as a submodule). When nothing above the executable holds the engine,
	/// as for a tool built outside the source tree, the search starts again from <paramref name="projectRootPath"/>.
	/// </summary>
	public static string Find(string baseDirectory, string projectRootPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(baseDirectory);
		ArgumentException.ThrowIfNullOrWhiteSpace(projectRootPath);

		if (HasEngineContent(baseDirectory))
		{
			return Path.GetFullPath(baseDirectory);
		}

		var engineProject = FindAbove(baseDirectory) ?? FindAbove(projectRootPath);
		if (engineProject is null)
		{
			throw new DirectoryNotFoundException(
				$"Could not find the engine's shaders and built-in content above '{baseDirectory}' or '{projectRootPath}'. " +
				$"Pass the engine project folder as {nameof(HeadlessEditorOptions)}.{nameof(HeadlessEditorOptions.EngineContentRoot)}.");
		}

		return engineProject;
	}

	private static string? FindAbove(string directory)
	{
		var current = new DirectoryInfo(Path.GetFullPath(directory));
		while (current is not null)
		{
			var engineProject = Path.Combine(current.FullName, EngineProjectFolder);
			if (File.Exists(Path.Combine(engineProject, EngineProjectFile)))
			{
				return engineProject;
			}

			var submoduleEngineProject = Path.Combine(current.FullName, EngineProjectFolder, EngineProjectFolder);
			if (File.Exists(Path.Combine(submoduleEngineProject, EngineProjectFile)))
			{
				return submoduleEngineProject;
			}

			current = current.Parent;
		}

		return null;
	}

	private static bool HasEngineContent(string directory)
	{
		return Directory.Exists(Path.Combine(directory, "BuiltInContent", "Assets")) &&
		       File.Exists(Path.Combine(directory, "Shaders", "Geometry", "gbuffer.slang"));
	}
}
