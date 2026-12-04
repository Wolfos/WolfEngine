namespace WolfEngine.Editor.Projects;

/// <summary>What importing one asset source did.</summary>
public enum AssetSourceImportStatus
{
	/// <summary>The source was imported, and its Library records and artifacts are current.</summary>
	Imported,

	/// <summary>
	/// The source needs a service the pipeline was created without, such as GPU texture compression in a tool that has no
	/// renderer. Its <c>.meta</c> was saved, so its ids exist and other assets can reference it, but it has no Library
	/// records or artifacts. The next refresh by a pipeline that has the service imports it.
	/// </summary>
	Deferred,

	/// <summary>The source file no longer exists, so its Library records and artifacts were removed.</summary>
	Removed
}

/// <summary>A source a pipeline left unimported; see <see cref="AssetSourceImportStatus.Deferred"/>.</summary>
/// <param name="RelativeSourcePath">The source's project-relative path.</param>
/// <param name="Reason">Why it could not be imported, for reports.</param>
public sealed record DeferredAssetSource(string RelativeSourcePath, string Reason);

/// <summary>
/// The sources a pipeline deferred, per project. A deferred source has no index record, so every full refresh retries it:
/// a refresh clears the project's entries before it starts and adds back the sources it defers again.
/// </summary>
internal sealed class DeferredAssetSourceRegistry
{
	private readonly object _sync = new();
	private readonly Dictionary<string, Dictionary<string, DeferredAssetSource>> _sourcesByProject =
		new(StringComparer.OrdinalIgnoreCase);

	public void Add(string projectRootPath, string relativeSourcePath, string reason)
	{
		lock (_sync)
		{
			var projectKey = GetProjectKey(projectRootPath);
			if (_sourcesByProject.TryGetValue(projectKey, out var sources) == false)
			{
				sources = new Dictionary<string, DeferredAssetSource>(StringComparer.OrdinalIgnoreCase);
				_sourcesByProject[projectKey] = sources;
			}

			sources[relativeSourcePath] = new DeferredAssetSource(relativeSourcePath, reason);
		}
	}

	public void Remove(string projectRootPath, string relativeSourcePath)
	{
		lock (_sync)
		{
			if (_sourcesByProject.TryGetValue(GetProjectKey(projectRootPath), out var sources))
			{
				sources.Remove(relativeSourcePath);
			}
		}
	}

	public void RemoveUnderFolder(string projectRootPath, string relativeFolderPath)
	{
		lock (_sync)
		{
			if (_sourcesByProject.TryGetValue(GetProjectKey(projectRootPath), out var sources) == false)
			{
				return;
			}

			var folderPrefix = relativeFolderPath.TrimEnd('/') + "/";
			var removedPaths = sources.Keys
				.Where(path => path.StartsWith(folderPrefix, StringComparison.OrdinalIgnoreCase))
				.ToList();
			for (var i = 0; i < removedPaths.Count; i++)
			{
				sources.Remove(removedPaths[i]);
			}
		}
	}

	public void Clear(string projectRootPath)
	{
		lock (_sync)
		{
			_sourcesByProject.Remove(GetProjectKey(projectRootPath));
		}
	}

	public IReadOnlyList<DeferredAssetSource> Get(string projectRootPath)
	{
		lock (_sync)
		{
			if (_sourcesByProject.TryGetValue(GetProjectKey(projectRootPath), out var sources) == false)
			{
				return [];
			}

			return sources.Values
				.OrderBy(source => source.RelativeSourcePath, StringComparer.OrdinalIgnoreCase)
				.ToList();
		}
	}

	private static string GetProjectKey(string projectRootPath)
	{
		return Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectRootPath));
	}
}
