using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Gameplay;

namespace WolfEngine.Editor;

/// <summary>
/// The editor's <see cref="ISceneEntityTargetDirectory"/>. It builds each scene's target table from the authored
/// scene files, without loading the scenes as worlds, and from the live world for the open scene so its unsaved
/// targets are included. Play mode, the reference picker and validation all read it.
/// </summary>
/// <remarks>
/// Tables are cached per scene and rebuilt when any of the scene's files changes on disk. A cell file without the
/// <see cref="ECS.SceneEntityTarget"/> type name in it is never parsed, so scanning large scenes costs one read.
/// </remarks>
internal sealed class EditorSceneEntityTargetDirectory : ISceneEntityTargetDirectory
{
	private readonly IEditorProjectService _project;
	private readonly Func<EditorScene?> _openScene;
	private readonly Dictionary<Guid, CachedScene> _cache = new();

	/// <param name="openScene">The scene open for editing, whose live world is read instead of its files.</param>
	public EditorSceneEntityTargetDirectory(IEditorProjectService project, Func<EditorScene?>? openScene = null)
	{
		_project = project ?? throw new ArgumentNullException(nameof(project));
		_openScene = openScene ?? (() => null);
	}

	public IReadOnlyList<SceneEntityTargetInfo> GetTargets(AssetRef<SceneAsset> scene)
	{
		if (scene.IsValid == false)
		{
			return [];
		}

		return GetScene(scene.NodeId).List;
	}

	public bool TryGetTarget(SceneEntityRef reference, out SceneEntityTargetInfo target)
	{
		target = default;
		if (reference.IsSet == false)
		{
			return false;
		}

		return GetScene(reference.Scene.NodeId).ById.TryGetValue(reference.Target, out target);
	}

	/// <summary>Every scene asset in the project, by name, with its targets. Scenes without targets are left out.</summary>
	public IReadOnlyList<(AssetDatabaseEntry Scene, IReadOnlyList<SceneEntityTargetInfo> Targets)> GetAllTargets()
	{
		if (_project.HasOpenProject == false)
		{
			return [];
		}

		var scenes = _project.CurrentAssetCatalog.Assets
			.Select(mounted => mounted.Asset)
			.Where(asset => asset.Type == AssetType.Scene)
			.OrderBy(asset => asset.Name, StringComparer.OrdinalIgnoreCase)
			.ToList();
		var result = new List<(AssetDatabaseEntry Scene, IReadOnlyList<SceneEntityTargetInfo> Targets)>();
		for (var i = 0; i < scenes.Count; i++)
		{
			var targets = GetScene(scenes[i].Id).List;
			if (targets.Count > 0)
			{
				result.Add((scenes[i], targets));
			}
		}

		return result;
	}

	/// <summary>Forgets every cached table, for when the project changes.</summary>
	public void Invalidate()
	{
		_cache.Clear();
	}

	private CachedScene GetScene(Guid sceneId)
	{
		var openScene = _openScene();
		if (openScene is not null && openScene.AssetId == sceneId && sceneId != Guid.Empty)
		{
			return new CachedScene(
				string.Empty,
				CookedSceneEntityTargetDirectory.ToInfos(sceneId, EditorSceneEntityTargets.BuildTable(openScene)));
		}

		if (TryGetSceneFiles(sceneId, out var manifestPath, out var cellFiles) == false)
		{
			return CachedScene.Empty;
		}

		var signature = GetSignature(manifestPath, cellFiles);
		if (_cache.TryGetValue(sceneId, out var cached) && string.Equals(cached.Signature, signature, StringComparison.Ordinal))
		{
			return cached;
		}

		var scene = new CachedScene(signature, CookedSceneEntityTargetDirectory.ToInfos(sceneId, ReadTable(cellFiles)));
		_cache[sceneId] = scene;

		return scene;
	}

	private bool TryGetSceneFiles(Guid sceneId, out string manifestPath, out List<(Guid CellId, string Path)> cellFiles)
	{
		manifestPath = string.Empty;
		cellFiles = [];
		if (_project.HasOpenProject == false ||
		    _project.TryGetAsset(sceneId, out var sceneAsset) == false ||
		    sceneAsset.Type != AssetType.Scene)
		{
			return false;
		}

		manifestPath = _project.GetAbsoluteAssetPath(sceneId, sceneAsset.RelativeAssetPath);
		if (File.Exists(manifestPath) == false)
		{
			return false;
		}

		EditorSceneAssetFile manifest;
		try
		{
			manifest = EditorSceneAssetFile.Load(manifestPath);
		}
		catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException)
		{
			return false;
		}

		var cellIds = new List<Guid>
		{
			manifest.GlobalCellId
		};
		cellIds.AddRange(manifest.SpatialCells.Select(cell => cell.CellId));
		for (var i = 0; i < cellIds.Count; i++)
		{
			var cellId = cellIds[i];
			if (cellId == Guid.Empty ||
			    _project.TryGetAsset(cellId, out var cellAsset) == false ||
			    string.IsNullOrWhiteSpace(cellAsset.RelativeAssetPath))
			{
				continue;
			}

			cellFiles.Add((cellId, _project.GetAbsoluteAssetPath(cellId, cellAsset.RelativeAssetPath)));
		}

		return true;
	}

	private static List<SceneEntityTargetDocument> ReadTable(List<(Guid CellId, string Path)> cellFiles)
	{
		var contents = new List<(Guid CellId, byte[] Json)>(cellFiles.Count);
		var hasTargets = false;
		for (var i = 0; i < cellFiles.Count; i++)
		{
			var (cellId, path) = cellFiles[i];
			if (File.Exists(path) == false)
			{
				continue;
			}

			var json = File.ReadAllBytes(path);
			contents.Add((cellId, json));
			hasTargets |= SceneEntityTargetTable.MayContainTargets(json);
		}

		if (hasTargets == false)
		{
			return [];
		}

		// Targets' parents may sit in other cells, so every cell is parsed once any of them has a target.
		var cells = new List<SceneCellEntities>(contents.Count);
		for (var i = 0; i < contents.Count; i++)
		{
			var document = JsonSerializer.Deserialize<SceneCellDocument>(contents[i].Json, AssetJson.SerializerOptions);
			if (document is not null)
			{
				cells.Add(new SceneCellEntities(contents[i].CellId, document.Entities ?? []));
			}
		}

		return SceneEntityTargetTable.Build(cells);
	}

	private static string GetSignature(string manifestPath, List<(Guid CellId, string Path)> cellFiles)
	{
		var builder = new System.Text.StringBuilder();
		AppendFile(builder, manifestPath);
		for (var i = 0; i < cellFiles.Count; i++)
		{
			AppendFile(builder, cellFiles[i].Path);
		}

		return builder.ToString();
	}

	private static void AppendFile(System.Text.StringBuilder builder, string path)
	{
		var info = new FileInfo(path);
		builder.Append(path);
		builder.Append('|');
		if (info.Exists)
		{
			builder.Append(info.LastWriteTimeUtc.Ticks);
			builder.Append('|');
			builder.Append(info.Length);
		}

		builder.Append(';');
	}

	private sealed class CachedScene
	{
		public static readonly CachedScene Empty = new(string.Empty, []);

		public CachedScene(string signature, IReadOnlyList<SceneEntityTargetInfo> list)
		{
			Signature = signature;
			List = list;
			ById = new Dictionary<Guid, SceneEntityTargetInfo>(list.Count);
			for (var i = 0; i < list.Count; i++)
			{
				ById[list[i].EntityId] = list[i];
			}
		}

		public string Signature { get; }

		public IReadOnlyList<SceneEntityTargetInfo> List { get; }

		public Dictionary<Guid, SceneEntityTargetInfo> ById { get; }
	}
}
