using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class ScreenSpaceShadowPassTests
{
	[Test]
	public void ScreenSpaceShadowsAreOffByDefault()
	{
		Assert.That(ScreenSpaceShadowPass.IsEnabled(new RenderConfig()), Is.False);
	}

	[Test]
	public void EnabledShadowsNeedShadowMaps()
	{
		var config = new RenderConfig
		{
			ScreenSpaceShadows = new ScreenSpaceShadowConfig { Enabled = true }
		};

		Assert.That(ScreenSpaceShadowPass.IsEnabled(config), Is.True);

		config.ShadowMaps = new ShadowMapConfig { Enabled = false };

		Assert.That(ScreenSpaceShadowPass.IsEnabled(config), Is.False);
	}

	[TestCase(0.0f, 0.0f, 0.06f, 16, false)]
	[TestCase(0.0f, 1.0f, 0.06f, 16, true)]
	[TestCase(0.5f, 0.0f, 0.06f, 16, true)]
	[TestCase(0.5f, 1.0f, 0.0f, 16, false)]
	[TestCase(0.5f, 1.0f, 0.06f, 0, false)]
	public void SettingsWithoutAnEffectSkipThePass(
		float nearStrength,
		float farStrength,
		float length,
		int stepCount,
		bool expected)
	{
		var config = new RenderConfig
		{
			ScreenSpaceShadows = new ScreenSpaceShadowConfig
			{
				Enabled = true,
				NearStrength = nearStrength,
				FarStrength = farStrength,
				Length = length,
				StepCount = stepCount
			}
		};

		Assert.That(ScreenSpaceShadowPass.IsEnabled(config), Is.EqualTo(expected));
	}

	[TestCase(10.0f, 100.0f, 90.0f)]
	[TestCase(0.0f, 100.0f, 100.0f)]
	[TestCase(-5.0f, 100.0f, 100.0f)]
	[TestCase(200.0f, 100.0f, 0.0f)]
	public void ShadowMapsFadeOutBeforeTheirMaxDistance(float fadeDistance, float maxDistance, float expected)
	{
		var settings = new ScreenSpaceShadowConfig { FadeDistance = fadeDistance };

		Assert.That(ScreenSpaceShadowPass.GetShadowMapFadeStart(in settings, maxDistance), Is.EqualTo(expected));
	}

	[Test]
	public void SettingsSurviveSerialization()
	{
		var config = new RenderConfig
		{
			ScreenSpaceShadows = new ScreenSpaceShadowConfig
			{
				Enabled = true,
				NearStrength = 0.3f,
				FarStrength = 0.9f,
				FadeDistance = 25.0f,
				Length = 0.1f,
				Thickness = 0.4f,
				StepCount = 24
			}
		};

		var json = JsonSerializer.Serialize(config, AssetJson.SerializerOptions);
		var roundTripped = JsonSerializer.Deserialize<RenderConfig>(json, AssetJson.SerializerOptions)!;

		Assert.That(roundTripped.ScreenSpaceShadows, Is.EqualTo(config.ScreenSpaceShadows));
	}
}
