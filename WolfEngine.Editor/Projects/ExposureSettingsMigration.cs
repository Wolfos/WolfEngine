using System.Text.Json;
using System.Text.Json.Nodes;
using WolfEngine.AssetPipeline;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Editor.Projects;

/// <summary>
/// Idempotent source migration of render configs and render volume profiles saved before exposure became one
/// <see cref="ExposureConfig"/> in stops. A render config's linear <c>Tonemapping.Exposure</c> and its
/// <c>AutoExposure</c> settings become its <c>Exposure</c>, and a profile's exposure overrides follow, keeping the
/// image: EV100 limits become exposures in stops and adaptation speeds become the seconds they take to settle 95
/// percent of the way. See docs/auto-exposure.md.
/// </summary>
internal static class ExposureSettingsMigration
{
	private const int Decimals = 3;

	private static readonly string RenderConfigType = typeof(RenderConfig).FullName + ",";
	private static readonly string RenderVolumeProfileType = typeof(RenderVolumeProfile).FullName + ",";
	private static readonly string[] LegacyOverrideNames =
		["ManualExposure", "AutoExposureEnabled", "MinEv100", "MaxEv100", "AdaptationSpeedUp", "AdaptationSpeedDown"];

	/// <summary>Migrates every data asset of the project in place.</summary>
	/// <returns>How many assets were migrated.</returns>
	public static int UpgradeProject(string projectRoot)
	{
		var assetsPath = AssetPipelinePaths.GetAssetsPath(projectRoot);
		if (Directory.Exists(assetsPath) == false)
		{
			return 0;
		}

		var count = 0;
		foreach (var path in Directory.EnumerateFiles(assetsPath, "*.data.json", SearchOption.AllDirectories).ToArray())
		{
			count += UpgradeFile(path) ? 1 : 0;
		}

		return count;
	}

	/// <summary>Migrates one data asset file in place; it is written only when it held legacy exposure settings.</summary>
	public static bool UpgradeFile(string path)
	{
		var text = File.ReadAllText(path);

		// Most data assets are neither render configs nor profiles; skip parsing them.
		if (text.Contains(typeof(RenderConfig).FullName!, StringComparison.Ordinal) == false &&
		    text.Contains(typeof(RenderVolumeProfile).FullName!, StringComparison.Ordinal) == false)
		{
			return false;
		}

		var root = JsonNode.Parse(text) as JsonObject;
		if (root is null || UpgradeAsset(root) == false)
		{
			return false;
		}

		var temporary = path + ".tmp";
		File.WriteAllText(temporary, root.ToJsonString(AssetJson.SerializerOptions));
		File.Move(temporary, path, true);

		return true;
	}

	/// <summary>Migrates a data asset document: a render config's settings or a profile's exposure overrides.</summary>
	/// <returns>Whether the document changed.</returns>
	public static bool UpgradeAsset(JsonObject asset)
	{
		var type = asset["DataAssetType"] is JsonValue value && value.TryGetValue<string>(out var name) ? name : null;
		if (type is null || asset["Data"] is not JsonObject data)
		{
			return false;
		}

		if (type.StartsWith(RenderConfigType, StringComparison.Ordinal))
		{
			return UpgradeRenderConfig(data);
		}

		if (type.StartsWith(RenderVolumeProfileType, StringComparison.Ordinal) && data["Exposure"] is JsonObject overrides)
		{
			return UpgradeProfileExposure(overrides);
		}

		return false;
	}

	/// <summary>Moves a render config's tonemapping exposure and auto exposure settings into its exposure.</summary>
	public static bool UpgradeRenderConfig(JsonObject config)
	{
		var tonemapping = config["Tonemapping"] as JsonObject;
		var hasLinearExposure = tonemapping?.ContainsKey("Exposure") == true;
		var autoExposure = config["AutoExposure"] as JsonObject;
		if (hasLinearExposure == false && autoExposure is null)
		{
			return false;
		}

		var automatic = ReadBool(autoExposure?["Enabled"], false);
		var linear = ReadFloat(tonemapping?["Exposure"], 1.0f);
		var exposure = new ExposureConfig
		{
			Automatic = automatic,
			Compensation = Round(automatic
				? ReadFloat(autoExposure?["Compensation"], 0.0f)
				: MathF.Log2(MathF.Max(linear, 1e-6f))),
			MinExposure = Round(ExposureMath.Ev100ToStops(ReadFloat(autoExposure?["MaxEv100"], 18.0f))),
			MaxExposure = Round(ExposureMath.Ev100ToStops(ReadFloat(autoExposure?["MinEv100"], -4.0f))),
			AdaptToBrightTime = Round(SpeedToTime(ReadFloat(autoExposure?["AdaptationSpeedUp"], 3.0f))),
			AdaptToDarkTime = Round(SpeedToTime(ReadFloat(autoExposure?["AdaptationSpeedDown"], 1.0f))),
			IgnoreDarkest = Round(ReadFloat(autoExposure?["LowPercentile"], 0.5f)),
			IgnoreBrightest = Round(1.0f - ReadFloat(autoExposure?["HighPercentile"], 0.95f))
		};

		tonemapping?.Remove("Exposure");

		// The exposure takes the place of the auto exposure settings, or follows the tonemapping.
		var index = autoExposure is not null ? config.IndexOf("AutoExposure") : config.IndexOf("Tonemapping") + 1;
		config.Remove("AutoExposure");
		if (config.ContainsKey("Exposure") == false)
		{
			var node = JsonSerializer.SerializeToNode(exposure, AssetJson.SerializerOptions);
			config.Insert(Math.Clamp(index, 0, config.Count), "Exposure", node);
		}

		return true;
	}

	/// <summary>Rewrites a profile's legacy exposure overrides as overrides of the exposure in stops.</summary>
	public static bool UpgradeProfileExposure(JsonObject overrides)
	{
		if (LegacyOverrideNames.Any(overrides.ContainsKey) == false)
		{
			return false;
		}

		var manual = ReadOverride(overrides["ManualExposure"], 1.0f);
		var compensation = ReadOverride(overrides["Compensation"], 0.0f);
		var automatic = overrides["AutoExposureEnabled"] is JsonObject enabled
			? new VolumeOverride<bool>(ReadBool(enabled["Value"], true)) { Override = ReadBool(enabled["Override"], false) }
			: new VolumeOverride<bool>(true);

		// One compensation now serves both modes: the old one where it was set, else the manual exposure in stops.
		if (compensation.Override == false && manual.Override)
		{
			compensation = new VolumeOverride<float>(MathF.Log2(MathF.Max(manual.Value, 1e-6f))) { Override = true };
		}

		var upgraded = new RenderVolumeExposureOverrides
		{
			Automatic = automatic,
			Compensation = Rounded(compensation, value => value),
			MinExposure = Rounded(ReadOverride(overrides["MaxEv100"], 18.0f), ExposureMath.Ev100ToStops),
			MaxExposure = Rounded(ReadOverride(overrides["MinEv100"], -4.0f), ExposureMath.Ev100ToStops),
			AdaptToBrightTime = Rounded(ReadOverride(overrides["AdaptationSpeedUp"], 3.0f), SpeedToTime),
			AdaptToDarkTime = Rounded(ReadOverride(overrides["AdaptationSpeedDown"], 1.0f), SpeedToTime)
		};

		overrides.Clear();
		var node = JsonSerializer.SerializeToNode(upgraded, AssetJson.SerializerOptions) as JsonObject;
		foreach (var (key, value) in node!.ToArray())
		{
			node.Remove(key);
			overrides[key] = value;
		}

		return true;
	}

	/// <summary>The seconds an exponential approach at <paramref name="speed"/> per second takes to cover 95 percent.</summary>
	private static float SpeedToTime(float speed)
	{
		return speed > 0.0f ? MathF.Min(3.0f / speed, ExposureConfig.MaxAdaptationTime) : ExposureConfig.MaxAdaptationTime;
	}

	private static VolumeOverride<float> Rounded(VolumeOverride<float> value, Func<float, float> convert)
	{
		return new VolumeOverride<float>(Round(convert(value.Value))) { Override = value.Override };
	}

	private static float Round(float value)
	{
		return MathF.Round(value, Decimals);
	}

	private static VolumeOverride<float> ReadOverride(JsonNode? node, float fallback)
	{
		return node is JsonObject value
			? new VolumeOverride<float>(ReadFloat(value["Value"], fallback)) { Override = ReadBool(value["Override"], false) }
			: new VolumeOverride<float>(fallback);
	}

	private static float ReadFloat(JsonNode? node, float fallback)
	{
		return node is JsonValue value && value.TryGetValue<float>(out var result) && float.IsFinite(result) ? result : fallback;
	}

	private static bool ReadBool(JsonNode? node, bool fallback)
	{
		return node is JsonValue value && value.TryGetValue<bool>(out var result) ? result : fallback;
	}
}
