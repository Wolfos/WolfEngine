using System.Text.Json;
using System.Text.Json.Nodes;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class ExposureSettingsMigrationTests
{
	private const float Tolerance = 1e-3f;

	[Test]
	public void FixedExposure_BecomesCompensationInStops()
	{
		var asset = RenderConfigAsset("""
			"Tonemapping": { "Mode": "Aces", "Exposure": 4 },
			"Bloom": {}
			""");

		Assert.That(ExposureSettingsMigration.UpgradeAsset(asset), Is.True);

		var data = (JsonObject)asset["Data"]!;
		Assert.That(((JsonObject)data["Tonemapping"]!).ContainsKey("Exposure"), Is.False);
		Assert.That(data.Select(pair => pair.Key), Is.EqualTo(new[] { "Tonemapping", "Exposure", "Bloom" }));
		var exposure = Read<ExposureConfig>(data["Exposure"]);
		Assert.That(exposure.Automatic, Is.False);
		Assert.That(exposure.Compensation, Is.EqualTo(2.0f).Within(Tolerance));
	}

	[Test]
	public void AutoExposure_KeepsItsRangeSpeedsAndMetering()
	{
		var asset = RenderConfigAsset("""
			"Tonemapping": { "Mode": "Aces", "Exposure": 1 },
			"AutoExposure": {
				"Enabled": true, "MinEv100": -10, "MaxEv100": -1.8, "Compensation": 0.5,
				"AdaptationSpeedUp": 3, "AdaptationSpeedDown": 1.5, "LowPercentile": 0.4, "HighPercentile": 0.9
			},
			"Bloom": {}
			""");

		Assert.That(ExposureSettingsMigration.UpgradeAsset(asset), Is.True);

		var data = (JsonObject)asset["Data"]!;
		Assert.That(data.Select(pair => pair.Key), Is.EqualTo(new[] { "Tonemapping", "Exposure", "Bloom" }));
		var exposure = Read<ExposureConfig>(data["Exposure"]);
		Assert.Multiple(() =>
		{
			Assert.That(exposure.Automatic, Is.True);
			Assert.That(exposure.Compensation, Is.EqualTo(0.5f).Within(Tolerance));

			// The same EV100 range: the darkest exposure is the brightest EV100 and the other way round.
			Assert.That(ExposureMath.StopsToEv100(exposure.MinExposure), Is.EqualTo(-1.8f).Within(Tolerance));
			Assert.That(ExposureMath.StopsToEv100(exposure.MaxExposure), Is.EqualTo(-10.0f).Within(Tolerance));
			Assert.That(exposure.AdaptToBrightTime, Is.EqualTo(1.0f).Within(Tolerance));
			Assert.That(exposure.AdaptToDarkTime, Is.EqualTo(2.0f).Within(Tolerance));
			Assert.That(exposure.IgnoreDarkest, Is.EqualTo(0.4f).Within(Tolerance));
			Assert.That(exposure.IgnoreBrightest, Is.EqualTo(0.1f).Within(Tolerance));
		});
	}

	[Test]
	public void ProfileOverrides_FoldManualExposureIntoCompensation()
	{
		var asset = Asset(typeof(RenderVolumeProfile), """
			"Exposure": {
				"ManualExposure": { "Override": true, "Value": 0.5 },
				"AutoExposureEnabled": { "Override": false, "Value": true },
				"MinEv100": { "Override": true, "Value": -3 },
				"MaxEv100": { "Override": false, "Value": 18 },
				"Compensation": { "Override": false, "Value": 0 },
				"AdaptationSpeedUp": { "Override": true, "Value": 6 },
				"AdaptationSpeedDown": { "Override": false, "Value": 1 }
			}
			""");

		Assert.That(ExposureSettingsMigration.UpgradeAsset(asset), Is.True);

		var overrides = Read<RenderVolumeExposureOverrides>(asset["Data"]!["Exposure"]);
		Assert.Multiple(() =>
		{
			Assert.That(overrides.Automatic.Override, Is.False);
			Assert.That(overrides.Compensation.Override, Is.True);
			Assert.That(overrides.Compensation.Value, Is.EqualTo(-1.0f).Within(Tolerance));
			Assert.That(overrides.MaxExposure.Override, Is.True);
			Assert.That(ExposureMath.StopsToEv100(overrides.MaxExposure.Value), Is.EqualTo(-3.0f).Within(Tolerance));
			Assert.That(overrides.MinExposure.Override, Is.False);
			Assert.That(overrides.AdaptToBrightTime.Override, Is.True);
			Assert.That(overrides.AdaptToBrightTime.Value, Is.EqualTo(0.5f).Within(Tolerance));
		});
		Assert.That(((JsonObject)asset["Data"]!["Exposure"]!).ContainsKey("ManualExposure"), Is.False);
	}

	[Test]
	public void UpgradedAssets_AreLeftAlone()
	{
		var config = RenderConfigAsset("""
			"Tonemapping": { "Mode": "Aces", "Exposure": 2 },
			"AutoExposure": { "Enabled": false }
			""");
		var profile = Asset(typeof(RenderVolumeProfile), """
			"Exposure": { "ManualExposure": { "Override": true, "Value": 2 } }
			""");
		ExposureSettingsMigration.UpgradeAsset(config);
		ExposureSettingsMigration.UpgradeAsset(profile);
		var configAfterOne = config.ToJsonString();
		var profileAfterOne = profile.ToJsonString();

		Assert.That(ExposureSettingsMigration.UpgradeAsset(config), Is.False);
		Assert.That(ExposureSettingsMigration.UpgradeAsset(profile), Is.False);
		Assert.That(config.ToJsonString(), Is.EqualTo(configAfterOne));
		Assert.That(profile.ToJsonString(), Is.EqualTo(profileAfterOne));
	}

	[Test]
	public void UpgradeProject_RewritesOnlyLegacyFiles()
	{
		var root = Path.Combine(Path.GetTempPath(), "exposure-migration-" + Guid.NewGuid().ToString("N"));
		var assets = AssetPipelinePaths.GetAssetsPath(root);
		Directory.CreateDirectory(assets);
		try
		{
			var legacy = Path.Combine(assets, "Legacy.data.json");
			File.WriteAllText(legacy, RenderConfigAsset("""
				"Tonemapping": { "Mode": "Aces", "Exposure": 1 }
				""").ToJsonString());
			var current = Path.Combine(assets, "Current.data.json");
			var currentText = RenderConfigAsset("""
				"Tonemapping": { "Mode": "Aces" }
				""").ToJsonString();
			File.WriteAllText(current, currentText);

			Assert.That(ExposureSettingsMigration.UpgradeProject(root), Is.EqualTo(1));
			Assert.That(File.ReadAllText(legacy), Does.Contain("\"Exposure\""));
			Assert.That(File.ReadAllText(current), Is.EqualTo(currentText));

			// The upgraded file loads as a render config with a fixed exposure of zero stops.
			var loaded = JsonNode.Parse(File.ReadAllText(legacy))!["Data"].Deserialize<RenderConfig>(AssetJson.SerializerOptions)!;
			Assert.That(loaded.Exposure.Automatic, Is.False);
			Assert.That(loaded.Exposure.Compensation, Is.Zero);
		}
		finally
		{
			Directory.Delete(root, recursive: true);
		}
	}

	private static JsonObject RenderConfigAsset(string data) => Asset(typeof(RenderConfig), data);

	private static JsonObject Asset(Type type, string data)
	{
		var typeName = JsonSerializer.Serialize(type.AssemblyQualifiedName);
		return (JsonObject)JsonNode.Parse(
			$$"""{ "Version": 1, "AssetType": "DataAsset", "DataAssetType": {{typeName}}, "Data": { {{data}} } }""")!;
	}

	private static T Read<T>(JsonNode? node) => node.Deserialize<T>(AssetJson.SerializerOptions);
}
