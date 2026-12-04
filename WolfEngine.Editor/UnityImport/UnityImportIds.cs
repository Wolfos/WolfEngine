using System.Security.Cryptography;
using System.Text;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.UnityImport;

/// <summary>
/// Keeps the ids of what a Unity scene import writes the same from one import to the next, so that importing an export
/// again rewrites the same files instead of every id in them.
/// </summary>
/// <remarks>
/// <para>
/// An asset keeps the ids of the meta file already beside it. A new asset gets ids derived from its project path, so a
/// fresh import into an empty folder gives the same ids every time as well. Sources the asset pipeline imports itself,
/// such as glTF meshes, keep their meta file the same way, and the pipeline keeps their sub-assets' ids by key.
/// </para>
/// <para>
/// An entity gets an id derived from the scene or prefab it is in and a key: the Unity object it came from where it
/// came from one, and otherwise its parent's key and its name, numbered among its siblings of that name.
/// </para>
/// </remarks>
internal static class UnityImportIds
{
	private const string Namespace = "WolfEngine:UnityImport";

	/// <summary>An id that depends only on <paramref name="scope"/> and <paramref name="key"/>.</summary>
	public static Guid Derive(string scope, string key)
	{
		var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"{Namespace}\n{scope}\n{key}"));
		var id = bytes.AsSpan(0, 16).ToArray();

		// Mark it as a name-based (version 5 style) RFC 4122 id, so it can't be mistaken for a random one.
		id[7] = (byte)((id[7] & 0x0F) | 0x50);
		id[8] = (byte)((id[8] & 0x3F) | 0x80);

		return new Guid(id);
	}

	/// <summary>
	/// The meta file for a single-asset source at <paramref name="relativePath"/>: the source and main node ids of the meta
	/// file already there, or ids derived from the path.
	/// </summary>
	public static AssetSourceMetaFile CreateMetadata(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		string relativePath,
		string importerId,
		AssetType type,
		string name)
	{
		var (sourceId, nodeId) = GetAssetIds(projectService, metadataStore, relativePath);

		return new AssetSourceMetaFile
		{
			SourceId = sourceId,
			ImporterId = importerId,
			ImporterVersion = 1,
			SubAssets =
			[
				new AssetSubAssetManifestEntry
				{
					Key = "main",
					NodeId = nodeId,
					Type = type,
					Name = name
				}
			]
		};
	}

	/// <summary>
	/// The source id and main node id an asset at <paramref name="relativePath"/> keeps: those of its meta file when it
	/// has one, else ids derived from the path.
	/// </summary>
	public static (Guid SourceId, Guid NodeId) GetAssetIds(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		string relativePath)
	{
		var metaPath = AssetFileExtensions.GetMetaPath(projectService.GetAbsolutePath(relativePath));
		var sourceId = Guid.Empty;
		var nodeId = Guid.Empty;
		if (File.Exists(metaPath))
		{
			var existing = metadataStore.Load(metaPath);
			sourceId = existing.SourceId;
			nodeId = existing.SubAssets.FirstOrDefault(subAsset => subAsset.Key == "main")?.NodeId ?? Guid.Empty;
		}

		var normalized = relativePath.Replace('\\', '/');
		if (sourceId == Guid.Empty)
		{
			sourceId = Derive(normalized, "source");
		}

		if (nodeId == Guid.Empty)
		{
			nodeId = Derive(normalized, "main");
		}

		return (sourceId, nodeId);
	}

	/// <summary>
	/// Gives the main node of the meta file just written for <paramref name="relativePath"/> the ids
	/// <see cref="GetAssetIds"/> returned before it was written, for writers that make up their own.
	/// </summary>
	public static Guid Restamp(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		string relativePath,
		(Guid SourceId, Guid NodeId) ids)
	{
		var metaPath = AssetFileExtensions.GetMetaPath(projectService.GetAbsolutePath(relativePath));
		var metadata = metadataStore.Load(metaPath);
		metadata.SourceId = ids.SourceId;
		foreach (var subAsset in metadata.SubAssets)
		{
			if (subAsset.Key == "main")
			{
				subAsset.NodeId = ids.NodeId;
			}
		}

		metadataStore.Save(metaPath, metadata);

		return ids.NodeId;
	}

	/// <summary>
	/// Gives every entity of <paramref name="scene"/> an id derived from <paramref name="scope"/> and its key: its entry in
	/// <paramref name="keys"/>, else its prefab source entity's id under its parent's key when it is part of a prefab
	/// instance, else its name under its parent's key, numbered among its siblings of that name.
	/// </summary>
	/// <param name="keys">Keys of the entities that came from Unity objects, such as the objects' export ids.</param>
	public static void AssignEntityIds(EditorScene scene, string scope, IReadOnlyDictionary<Entity, string> keys)
	{
		var world = scene.World;
		var roots = new List<Entity>();
		var all = new List<Entity>();
		world.GetAllEntities(all);
		foreach (var entity in all)
		{
			if (world.HasComponent<Parent>(entity) == false)
			{
				roots.Add(entity);
			}
		}

		var used = new HashSet<Guid>();
		AssignSiblings(scene, scope, "root", roots, keys, used);
	}

	private static void AssignSiblings(
		EditorScene scene,
		string scope,
		string parentKey,
		List<Entity> siblings,
		IReadOnlyDictionary<Entity, string> keys,
		HashSet<Guid> used)
	{
		var world = scene.World;
		var nameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
		foreach (var entity in siblings)
		{
			string key;
			if (keys.TryGetValue(entity, out var unityKey))
			{
				key = $"unity:{unityKey}";
			}
			else if (scene.EntityPrefabSourcePaths.TryGetValue(entity, out var sourcePath) && sourcePath.Count > 0)
			{
				key = $"{parentKey}/prefab:{sourcePath[0].PrefabEntityId:N}";
			}
			else
			{
				var name = world.HasComponent<NameComponent>(entity) ? world.GetComponent<NameComponent>(entity).Name ?? string.Empty : string.Empty;
				var index = nameCounts.GetValueOrDefault(name);
				nameCounts[name] = index + 1;
				key = $"{parentKey}/{name}#{index}";
			}

			var id = Derive(scope, key);
			var attempt = 1;
			while (used.Add(id) == false)
			{
				id = Derive(scope, $"{key}~{attempt}");
				attempt++;
			}

			scene.EntityIds[entity] = id;
			AssignSiblings(scene, scope, key, GetChildren(world, entity), keys, used);
		}
	}

	private static List<Entity> GetChildren(World world, Entity entity)
	{
		var children = new List<Entity>();
		if (world.HasComponent<Children>(entity) == false) return children;

		var child = world.GetComponent<Children>(entity).First;
		while (child.IsValid)
		{
			children.Add(child);
			child = world.HasComponent<Sibling>(child) ? world.GetComponent<Sibling>(child).Next : default;
		}

		return children;
	}
}
