using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Projects;

/// <summary>
/// Idempotent source migration of water bodies saved before their points moved onto a <see cref="Spline"/>: each
/// river's or lake's <c>Points</c> become a spline component on the same entity, with the positions as its points and
/// width, flow speed and foam as its water channels. A lake's spline is closed and straight from corner to corner, so
/// its outline is unchanged; an ocean had no points and gets no spline. See docs/water.md.
/// </summary>
internal static class WaterSplineMigration
{
	private const string LegacyPointsProperty = "Points";

	private static readonly string WaterBodyTypePrefix = typeof(WaterBody).FullName + ",";

	/// <summary>Migrates every scene cell, scene and prefab of the project in place.</summary>
	/// <returns>How many water bodies were migrated.</returns>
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

	/// <summary>Migrates the water bodies of one scene cell, scene or prefab file in place.</summary>
	/// <returns>How many water bodies were migrated; the file is written only when that is more than zero.</returns>
	public static int UpgradeFile(string path)
	{
		var text = File.ReadAllText(path);

		// Most files have no water; skip parsing them.
		if (text.Contains(typeof(WaterBody).FullName!, StringComparison.Ordinal) == false)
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

	/// <summary>
	/// Migrates every saved entity under <paramref name="node"/>: an object with a <c>Components</c> array holding a
	/// water body with legacy points.
	/// </summary>
	/// <returns>How many water bodies were migrated.</returns>
	public static int UpgradeNode(JsonNode? node)
	{
		var count = 0;
		if (node is JsonObject entity && entity["Components"] is JsonArray components)
		{
			count += UpgradeEntity(entity, components);
		}

		if (node is JsonObject obj)
		{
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

	private static int UpgradeEntity(JsonObject entity, JsonArray components)
	{
		JsonObject? waterBody = null;
		var hasSpline = false;
		foreach (var component in components)
		{
			var type = component?["Type"]?.GetValue<string>();
			if (type is null)
			{
				continue;
			}

			if (type.StartsWith(WaterBodyTypePrefix, StringComparison.Ordinal))
			{
				waterBody = component as JsonObject;
			}
			else if (type.StartsWith(typeof(Spline).FullName + ",", StringComparison.Ordinal))
			{
				hasSpline = true;
			}
		}

		if (waterBody?["Data"] is not JsonObject data || data.ContainsKey(LegacyPointsProperty) == false)
		{
			return 0;
		}

		var points = ReadLegacyPoints(data[LegacyPointsProperty]);
		data.Remove(LegacyPointsProperty);

		// A get-only property the old component wrote and never read.
		data.Remove("IsValid");

		var kind = ReadKind(data);
		if (kind != WaterBodyKind.Ocean && hasSpline == false)
		{
			var spline = WaterBody.CreateSpline(kind, points);
			components.Add(new JsonObject
			{
				["Type"] = ProjectTypeResolverUtility.GetTypeName(typeof(Spline)),
				["TypeId"] = ProjectTypeResolverUtility.GetStableTypeId(typeof(Spline)),
				["Data"] = JsonSerializer.SerializeToNode(spline, AssetJson.SerializerOptions)
			});
			MarkSplineOverriddenWithWaterBody(entity, waterBody);
		}

		return 1;
	}

	/// <summary>A prefab instance that overrode its water body overrides the spline that now holds its points too.</summary>
	private static void MarkSplineOverriddenWithWaterBody(JsonObject entity, JsonObject waterBody)
	{
		if (entity["PrefabOverrides"]?["ComponentTypeIds"] is not JsonArray overridden)
		{
			return;
		}

		var waterBodyTypeId = waterBody["TypeId"]?.GetValue<string>();
		var hasWaterBody = false;
		foreach (var typeId in overridden)
		{
			if (string.Equals(typeId?.GetValue<string>(), waterBodyTypeId, StringComparison.Ordinal))
			{
				hasWaterBody = true;
			}
		}

		if (hasWaterBody)
		{
			overridden.Add(ProjectTypeResolverUtility.GetStableTypeId(typeof(Spline)));
		}
	}

	private static WaterBodyKind ReadKind(JsonObject data)
	{
		var kind = data["Kind"];
		if (kind is JsonValue value && value.TryGetValue<string>(out var name) && Enum.TryParse<WaterBodyKind>(name, out var parsed))
		{
			return parsed;
		}

		if (kind is JsonValue number && number.TryGetValue<int>(out var index) && Enum.IsDefined((WaterBodyKind)index))
		{
			return (WaterBodyKind)index;
		}

		return WaterBodyKind.River;
	}

	private static WaterBodyPoint[] ReadLegacyPoints(JsonNode? node)
	{
		if (node is not JsonArray array)
		{
			return [];
		}

		var points = new List<WaterBodyPoint>(array.Count);
		foreach (var item in array)
		{
			if (item is not JsonObject point)
			{
				continue;
			}

			points.Add(new WaterBodyPoint
			{
				Position = ReadVector3(point["Position"]),
				Width = ReadFloat(point["Width"], WaterBody.DefaultWidth),
				FlowSpeed = ReadFloat(point["FlowSpeed"], WaterBody.DefaultFlowSpeed),
				Foam = ReadFloat(point["Foam"], WaterBody.DefaultFoam)
			});
		}

		return points.ToArray();
	}

	private static Vector3 ReadVector3(JsonNode? node)
	{
		return new Vector3(
			ReadFloat(node?["X"], 0.0f),
			ReadFloat(node?["Y"], 0.0f),
			ReadFloat(node?["Z"], 0.0f));
	}

	private static float ReadFloat(JsonNode? node, float fallback)
	{
		return node is JsonValue value && value.TryGetValue<float>(out var result) ? result : fallback;
	}

	private static bool IsEntityFile(string path)
	{
		return path.EndsWith(".cell.json", StringComparison.OrdinalIgnoreCase) ||
		       path.EndsWith(".scene.json", StringComparison.OrdinalIgnoreCase) ||
		       path.EndsWith(".prefab.json", StringComparison.OrdinalIgnoreCase);
	}
}
