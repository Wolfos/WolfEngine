using System.Text.Json.Nodes;
using WolfEngine.AssetPipeline;
using WolfEngine.Audio;
using WolfEngine.Physics;

namespace WolfEngine.Editor.Projects;

/// <summary>
/// Idempotent source migration of component fields that were renamed when their units moved out of their names, such as
/// <c>FadeInSeconds</c> becoming <c>FadeIn</c>. Saved values are read by field name, so without it scenes and prefabs
/// would lose them. The values themselves are unchanged.
/// </summary>
internal static class ComponentFieldRenameMigration
{
	private static readonly ComponentRename[] Renames =
	[
		new(typeof(AudioSource),
		[
			new("FadeInSeconds", nameof(AudioSource.FadeIn)),
			new("FadeOutSeconds", nameof(AudioSource.FadeOut))
		]),
		new(typeof(TerrainComponent),
		[
			new("WorldSizeMeters", nameof(TerrainComponent.WorldSize)),
			new("HeightScaleMeters", nameof(TerrainComponent.HeightScale)),
			new("ChunkSizeMeters", nameof(TerrainComponent.ChunkSize)),
			new("LodDistancesMeters", nameof(TerrainComponent.LodDistances))
		]),
		new(typeof(Vehicle),
		[
			new("EngineMinRpm", nameof(Vehicle.EngineMinSpeed)),
			new("EngineMaxRpm", nameof(Vehicle.EngineMaxSpeed)),
			new("TransmissionShiftUpRpm", nameof(Vehicle.TransmissionShiftUpEngineSpeed)),
			new("TransmissionShiftDownRpm", nameof(Vehicle.TransmissionShiftDownEngineSpeed))
		]),
		new(typeof(WaterBody),
		[
			new("DirectionDegrees", nameof(WaterOceanSettings.Direction)),
			new("DirectionSpreadDegrees", nameof(WaterOceanSettings.DirectionSpread))
		],
		NestedObject: nameof(WaterBody.Ocean))
	];

	/// <summary>Migrates every scene cell, scene and prefab of the project in place.</summary>
	/// <returns>How many components were migrated.</returns>
	public static int UpgradeProject(string projectRoot)
	{
		var assetsPath = AssetPipelinePaths.GetAssetsPath(projectRoot);
		if (Directory.Exists(assetsPath) == false)
		{
			return 0;
		}

		var count = 0;
		foreach (var path in Directory.EnumerateFiles(assetsPath, "*.json", SearchOption.AllDirectories).ToArray())
		{
			if (IsEntityFile(path) == false)
			{
				continue;
			}

			count += UpgradeFile(path);
		}

		return count;
	}

	/// <summary>Migrates the components of one scene cell, scene or prefab file in place.</summary>
	/// <returns>How many components were migrated; the file is written only when that is more than zero.</returns>
	public static int UpgradeFile(string path)
	{
		var text = File.ReadAllText(path);

		// Most files hold none of the old names; skip parsing them.
		if (ContainsLegacyName(text) == false)
		{
			return 0;
		}

		var root = JsonNode.Parse(text);
		var count = UpgradeNode(root);
		if (count == 0)
		{
			return 0;
		}

		var temporary = path + ".tmp";
		File.WriteAllText(temporary, root!.ToJsonString(AssetJson.SerializerOptions));
		File.Move(temporary, path, true);

		return count;
	}

	/// <summary>Migrates every saved component under <paramref name="node"/>.</summary>
	/// <returns>How many components were migrated.</returns>
	public static int UpgradeNode(JsonNode? node)
	{
		var count = 0;
		if (node is JsonObject obj)
		{
			if (UpgradeComponent(obj))
			{
				count++;
			}

			foreach (var child in obj.ToArray())
			{
				count += UpgradeNode(child.Value);
			}
		}
		else if (node is JsonArray array)
		{
			foreach (var child in array.ToArray())
			{
				count += UpgradeNode(child);
			}
		}

		return count;
	}

	private static bool UpgradeComponent(JsonObject component)
	{
		if (component["Type"] is not JsonValue typeValue ||
		    typeValue.TryGetValue<string>(out var typeName) == false ||
		    component["Data"] is not JsonObject data)
		{
			return false;
		}

		foreach (var rename in Renames)
		{
			if (typeName.StartsWith(rename.TypePrefix, StringComparison.Ordinal) == false)
			{
				continue;
			}

			var target = rename.NestedObject is null ? data : data[rename.NestedObject] as JsonObject;

			return target is not null && RenameProperties(target, rename.Fields);
		}

		return false;
	}

	private static bool RenameProperties(JsonObject target, FieldRename[] fields)
	{
		var changed = false;
		foreach (var field in fields)
		{
			var index = target.IndexOf(field.OldName);
			if (index < 0)
			{
				continue;
			}

			var value = target[field.OldName];
			target.RemoveAt(index);

			// A value saved under the new name is the newer one.
			if (target.ContainsKey(field.NewName) == false)
			{
				target.Insert(index, field.NewName, value);
			}

			changed = true;
		}

		return changed;
	}

	private static bool ContainsLegacyName(string text)
	{
		foreach (var rename in Renames)
		{
			foreach (var field in rename.Fields)
			{
				if (text.Contains(field.OldName, StringComparison.Ordinal))
				{
					return true;
				}
			}
		}

		return false;
	}

	private static bool IsEntityFile(string path)
	{
		return path.EndsWith(".cell.json", StringComparison.OrdinalIgnoreCase) ||
		       path.EndsWith(".scene.json", StringComparison.OrdinalIgnoreCase) ||
		       path.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase);
	}

	private sealed record ComponentRename(Type Type, FieldRename[] Fields, string? NestedObject = null)
	{
		public string TypePrefix { get; } = Type.FullName + ",";
	}

	private readonly record struct FieldRename(string OldName, string NewName);
}
