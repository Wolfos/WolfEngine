using System.Text.Json;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Gameplay;

/// <summary>
/// The standalone runtime's <see cref="ISceneEntityTargetDirectory"/>: it reads the target table the build cooked into
/// each scene manifest, once per scene.
/// </summary>
internal sealed class CookedSceneEntityTargetDirectory : ISceneEntityTargetDirectory
{
	private readonly Func<Guid, byte[]?> _readSceneManifest;
	private readonly Dictionary<Guid, SceneTargets> _scenes = new();
	private readonly object _sync = new();

	internal CookedSceneEntityTargetDirectory(WolfPackCatalog catalog)
		: this(sceneId => ReadManifest(catalog, sceneId))
	{
		ArgumentNullException.ThrowIfNull(catalog);
	}

	/// <param name="readSceneManifest">Returns a cooked scene manifest's bytes, or null when there is no such scene.</param>
	public CookedSceneEntityTargetDirectory(Func<Guid, byte[]?> readSceneManifest)
	{
		_readSceneManifest = readSceneManifest ?? throw new ArgumentNullException(nameof(readSceneManifest));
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

	/// <summary>Turns a cooked target table into directory entries for <paramref name="sceneId"/>.</summary>
	internal static IReadOnlyList<SceneEntityTargetInfo> ToInfos(Guid sceneId, IReadOnlyList<SceneEntityTargetDocument> rows)
	{
		ArgumentNullException.ThrowIfNull(rows);

		var infos = new SceneEntityTargetInfo[rows.Count];
		for (var i = 0; i < rows.Count; i++)
		{
			var row = rows[i];
			infos[i] = new SceneEntityTargetInfo(
				sceneId,
				row.EntityId,
				row.CellId,
				row.Name,
				row.Position,
				row.Rotation);
		}

		return infos;
	}

	private SceneTargets GetScene(Guid sceneId)
	{
		lock (_sync)
		{
			if (_scenes.TryGetValue(sceneId, out var cached))
			{
				return cached;
			}

			var bytes = _readSceneManifest(sceneId);
			var manifest = bytes is null
				? null
				: JsonSerializer.Deserialize(bytes, EngineJsonContext.Default.SceneManifestDocument);
			var targets = new SceneTargets(manifest is null
				? []
				: ToInfos(sceneId, manifest.Targets ?? []));
			_scenes[sceneId] = targets;

			return targets;
		}
	}

	private static byte[]? ReadManifest(WolfPackCatalog catalog, Guid sceneId)
	{
		if (catalog.AssetIds.Contains(sceneId) == false)
		{
			return null;
		}

		if (string.Equals(catalog.GetEntry(sceneId).Kind, nameof(AssetType.Scene), StringComparison.Ordinal) == false)
		{
			return null;
		}

		return catalog.Read(sceneId);
	}

	private sealed class SceneTargets
	{
		public SceneTargets(IReadOnlyList<SceneEntityTargetInfo> list)
		{
			List = list;
			ById = new Dictionary<Guid, SceneEntityTargetInfo>(list.Count);
			for (var i = 0; i < list.Count; i++)
			{
				ById[list[i].EntityId] = list[i];
			}
		}

		public IReadOnlyList<SceneEntityTargetInfo> List { get; }

		public Dictionary<Guid, SceneEntityTargetInfo> ById { get; }
	}
}
