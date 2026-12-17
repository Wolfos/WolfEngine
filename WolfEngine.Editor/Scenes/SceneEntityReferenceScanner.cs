using System.Text;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Gameplay;

namespace WolfEngine.Editor;

/// <summary>A <see cref="SceneEntityRef"/> value saved in a project file.</summary>
/// <param name="SourceAssetId">The scene cell, prefab or data asset that holds the reference.</param>
/// <param name="SourcePath">The project-relative path of that file.</param>
/// <param name="OwnerEntityId">The entity whose component holds it, or empty in a data asset.</param>
/// <param name="OwnerName">That entity's name, or empty.</param>
/// <param name="Path">Where in the saved data the value sits, such as <c>DungeonDoor.Exit</c>.</param>
internal readonly record struct SavedSceneEntityRef(
	Guid SourceAssetId,
	string SourcePath,
	Guid OwnerEntityId,
	string OwnerName,
	string Path,
	SceneEntityRef Reference);

/// <summary>A saved reference whose target can't be found, and why.</summary>
internal readonly record struct MissingSceneEntityTarget(SavedSceneEntityRef Reference, string Reason);

/// <summary>
/// Finds <see cref="SceneEntityRef"/> values in the project's saved scenes, prefabs and data assets, for the warning
/// before a referenced target is deleted and for the validation pass that lists references whose target is missing.
/// </summary>
/// <remarks>
/// A reference is recognised by its saved shape, an object with a <c>Scene</c> asset reference and a <c>Target</c>
/// GUID, so the scan needs no gameplay types. Files that can't hold a reference are skipped by a byte search before
/// any parsing. It reads saved files: unsaved edits in the open scene are not seen.
/// </remarks>
internal static class SceneEntityReferenceScanner
{
	private static readonly byte[] TargetPropertyUtf8 = Encoding.UTF8.GetBytes($"\"{nameof(SceneEntityRef.Target)}\"");

	/// <summary>Every saved reference in the project.</summary>
	public static List<SavedSceneEntityRef> FindAll(IEditorProjectService project)
	{
		return Find(project, null);
	}

	/// <summary>The saved references that point at any of <paramref name="targetIds"/>.</summary>
	public static List<SavedSceneEntityRef> FindReferencesTo(IEditorProjectService project, IReadOnlyCollection<Guid> targetIds)
	{
		ArgumentNullException.ThrowIfNull(targetIds);

		if (targetIds.Count == 0)
		{
			return [];
		}

		return Find(project, targetIds);
	}

	/// <summary>Lists every saved reference whose scene or target doesn't exist.</summary>
	public static List<MissingSceneEntityTarget> FindMissingTargets(
		IEditorProjectService project,
		ISceneEntityTargetDirectory directory)
	{
		ArgumentNullException.ThrowIfNull(directory);

		var missing = new List<MissingSceneEntityTarget>();
		var references = FindAll(project);
		for (var i = 0; i < references.Count; i++)
		{
			var reference = references[i];
			var value = reference.Reference;
			if (value.Scene.IsValid == false && value.Target == Guid.Empty)
			{
				continue;
			}

			if (value.IsSet == false)
			{
				missing.Add(new MissingSceneEntityTarget(reference, "The reference has a scene or a target but not both."));
				continue;
			}

			if (project.TryGetAsset(value.Scene.NodeId, out var scene) == false || scene.Type != AssetType.Scene)
			{
				missing.Add(new MissingSceneEntityTarget(reference, $"Scene '{value.Scene.NodeId:D}' is not in the project."));
				continue;
			}

			if (directory.TryGetTarget(value, out _) == false)
			{
				missing.Add(new MissingSceneEntityTarget(
					reference,
					$"Scene '{scene.Name}' has no entity '{value.Target:D}' with a SceneEntityTarget."));
			}
		}

		return missing;
	}

	/// <summary>Finds the reference values in one saved JSON value, with their paths below <paramref name="path"/>.</summary>
	public static void FindInJson(JsonElement element, string path, List<(string Path, SceneEntityRef Reference)> found)
	{
		ArgumentNullException.ThrowIfNull(found);

		switch (element.ValueKind)
		{
			case JsonValueKind.Object:
				if (TryReadReference(element, out var reference))
				{
					found.Add((path, reference));
					return;
				}

				foreach (var property in element.EnumerateObject())
				{
					FindInJson(property.Value, path.Length == 0 ? property.Name : $"{path}.{property.Name}", found);
				}

				break;

			case JsonValueKind.Array:
				var index = 0;
				foreach (var item in element.EnumerateArray())
				{
					FindInJson(item, $"{path}[{index}]", found);
					index++;
				}

				break;
		}
	}

	private static List<SavedSceneEntityRef> Find(IEditorProjectService project, IReadOnlyCollection<Guid>? targetIds)
	{
		ArgumentNullException.ThrowIfNull(project);

		var result = new List<SavedSceneEntityRef>();
		if (project.HasOpenProject == false)
		{
			return result;
		}

		var targetIdBytes = targetIds?
			.Select(id => Encoding.UTF8.GetBytes(id.ToString("D")))
			.ToArray();
		var assets = project.CurrentAssetCatalog.Assets
			.Select(mounted => mounted.Asset)
			.Where(asset => asset.Type is AssetType.SceneCell or AssetType.Prefab or AssetType.DataAsset)
			.Where(asset => string.IsNullOrWhiteSpace(asset.RelativeAssetPath) == false)
			.OrderBy(asset => asset.RelativeAssetPath, StringComparer.Ordinal)
			.ToList();
		var found = new List<(string Path, SceneEntityRef Reference)>();
		for (var i = 0; i < assets.Count; i++)
		{
			var asset = assets[i];
			var absolutePath = project.GetAbsoluteAssetPath(asset.Id, asset.RelativeAssetPath);
			if (File.Exists(absolutePath) == false)
			{
				continue;
			}

			var json = File.ReadAllBytes(absolutePath);
			if (json.AsSpan().IndexOf(TargetPropertyUtf8) < 0)
			{
				continue;
			}

			if (targetIdBytes is not null && ContainsAny(json, targetIdBytes) == false)
			{
				continue;
			}

			JsonDocument document;
			try
			{
				document = JsonDocument.Parse(json);
			}
			catch (JsonException)
			{
				continue;
			}

			using (document)
			{
				CollectFromAsset(asset, document.RootElement, targetIds, found, result);
			}
		}

		return result;
	}

	private static void CollectFromAsset(
		AssetDatabaseEntry asset,
		JsonElement root,
		IReadOnlyCollection<Guid>? targetIds,
		List<(string Path, SceneEntityRef Reference)> found,
		List<SavedSceneEntityRef> result)
	{
		if (asset.Type == AssetType.DataAsset)
		{
			found.Clear();
			FindInJson(root, string.Empty, found);
			Add(asset, Guid.Empty, string.Empty, targetIds, found, result);
			return;
		}

		if (root.TryGetProperty("Entities", out var entities) == false || entities.ValueKind != JsonValueKind.Array)
		{
			return;
		}

		foreach (var entity in entities.EnumerateArray())
		{
			var entityId = entity.TryGetProperty("EntityId", out var idElement) && TryGetGuid(idElement, out var parsedId)
				? parsedId
				: Guid.Empty;
			var name = entity.TryGetProperty("Name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String
				? nameElement.GetString() ?? string.Empty
				: string.Empty;
			if (entity.TryGetProperty("Components", out var components) == false || components.ValueKind != JsonValueKind.Array)
			{
				continue;
			}

			foreach (var component in components.EnumerateArray())
			{
				if (component.TryGetProperty("Data", out var data) == false)
				{
					continue;
				}

				found.Clear();
				FindInJson(data, GetComponentName(component), found);
				Add(asset, entityId, name, targetIds, found, result);
			}
		}
	}

	private static void Add(
		AssetDatabaseEntry asset,
		Guid entityId,
		string name,
		IReadOnlyCollection<Guid>? targetIds,
		List<(string Path, SceneEntityRef Reference)> found,
		List<SavedSceneEntityRef> result)
	{
		for (var i = 0; i < found.Count; i++)
		{
			var (path, reference) = found[i];
			if (targetIds is not null && targetIds.Contains(reference.Target) == false)
			{
				continue;
			}

			result.Add(new SavedSceneEntityRef(asset.Id, asset.RelativeAssetPath, entityId, name, path, reference));
		}
	}

	private static string GetComponentName(JsonElement component)
	{
		if (component.TryGetProperty("Type", out var type) == false || type.ValueKind != JsonValueKind.String)
		{
			return "Component";
		}

		var typeName = type.GetString() ?? string.Empty;
		var comma = typeName.IndexOf(',');
		var fullName = comma < 0 ? typeName : typeName[..comma];
		var dot = fullName.LastIndexOf('.');

		return dot < 0 ? fullName : fullName[(dot + 1)..];
	}

	private static bool TryReadReference(JsonElement element, out SceneEntityRef reference)
	{
		reference = default;
		if (element.TryGetProperty(nameof(SceneEntityRef.Scene), out var scene) == false ||
		    element.TryGetProperty(nameof(SceneEntityRef.Target), out var target) == false)
		{
			return false;
		}

		if (scene.ValueKind != JsonValueKind.Object ||
		    scene.TryGetProperty(nameof(AssetRef<SceneAsset>.NodeId), out var nodeId) == false ||
		    TryGetGuid(nodeId, out var sceneId) == false ||
		    TryGetGuid(target, out var targetId) == false)
		{
			return false;
		}

		reference = new SceneEntityRef(sceneId, targetId);
		return true;
	}

	private static bool TryGetGuid(JsonElement element, out Guid value)
	{
		value = Guid.Empty;

		return element.ValueKind == JsonValueKind.String && element.TryGetGuid(out value);
	}

	private static bool ContainsAny(byte[] json, byte[][] needles)
	{
		for (var i = 0; i < needles.Length; i++)
		{
			if (json.AsSpan().IndexOf(needles[i]) >= 0)
			{
				return true;
			}
		}

		return false;
	}
}
