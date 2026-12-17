using System.Numerics;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class ShadowMapPassTests
{
	[Test]
	public void ShadowMapConfigDefaultsOnForExistingSerializedAssets()
	{
		var config = JsonSerializer.Deserialize<RenderConfig>(
			"""{ "ShadowMaps": { "CascadeCount": 2 } }""", AssetJson.SerializerOptions)!;
		Assert.That(config.ShadowMaps.Enabled, Is.True);
		Assert.That(config.ShadowMaps.CascadeCount, Is.EqualTo(2));
		Assert.That(config.ShadowMaps.TightCasterCulling, Is.True);
	}

	[Test]
	public void PrepareFrame_ExplicitlyDisabledIgnoresDirectionalLight()
	{
		var pass = DrawRecordFakes.CreateShadowMapPass();
		pass.PrepareFrame(CreateSceneData(hasDirectionalLight: true), new ShadowMapConfig { Enabled = false });
		Assert.That(pass.GetCurrentFrameData().Enabled, Is.False);
	}

	[TestCase(1)]
	[TestCase(2)]
	[TestCase(3)]
	public void PrepareFrame_UsesConfiguredCascadeCount(int cascadeCount)
	{
		var pass = DrawRecordFakes.CreateShadowMapPass();
		var sceneData = CreateSceneData(hasDirectionalLight: true);
		var config = new ShadowMapConfig { CascadeCount = cascadeCount };

		pass.PrepareFrame(sceneData, config);

		var frameData = pass.GetCurrentFrameData();
		Assert.That(frameData.Enabled, Is.True);
		Assert.That(frameData.CascadeCount, Is.EqualTo(cascadeCount));
		for (var cascadeIndex = 0; cascadeIndex < cascadeCount; cascadeIndex++)
		{
			Assert.That(
				frameData.GetCascadeViewProjection(cascadeIndex),
				Is.Not.EqualTo(default(Matrix4x4)));
		}
	}

	[Test]
	public void PrepareFrame_WithoutDirectionalLight_DisablesShadowRendering()
	{
		var pass = DrawRecordFakes.CreateShadowMapPass();

		pass.PrepareFrame(CreateSceneData(hasDirectionalLight: false), new ShadowMapConfig());

		Assert.That(pass.GetCurrentFrameData().Enabled, Is.False);
	}

	[Test]
	public void LightShadowStrengthDefaultsToFullForExistingSerializedLights()
	{
		var light = JsonSerializer.Deserialize<Light>(
			"""{ "Type": "Directional", "Intensity": 2 }""",
			AssetJson.GetSerializerOptions(typeof(Light)));

		Assert.That(light.ShadowStrength, Is.EqualTo(1.0f));
		Assert.That(new Light().ShadowStrength, Is.EqualTo(1.0f));
	}

	[Test]
	public void PrepareFrame_UsesTheShadowedLightsShadowStrength()
	{
		var pass = DrawRecordFakes.CreateShadowMapPass();

		pass.PrepareFrame(CreateSceneData(hasDirectionalLight: true, shadowStrength: 0.6f), new ShadowMapConfig());

		Assert.That(pass.GetCurrentFrameData().Enabled, Is.True);
		Assert.That(pass.GetCurrentFrameData().Strength, Is.EqualTo(0.6f));
	}

	[TestCase(-0.5f, 0.0f)]
	[TestCase(1.5f, 1.0f)]
	public void PrepareFrame_ClampsShadowStrength(float shadowStrength, float expected)
	{
		var pass = DrawRecordFakes.CreateShadowMapPass();

		pass.PrepareFrame(CreateSceneData(hasDirectionalLight: true, shadowStrength: shadowStrength), new ShadowMapConfig());

		Assert.That(pass.GetCurrentFrameData().Strength, Is.EqualTo(expected));
	}

	private static SceneDrawData CreateSceneData(bool hasDirectionalLight, float shadowStrength = 1.0f)
	{
		var lights = hasDirectionalLight
			? new[]
			{
				new LightPacket(
					new Light
					{
						Type = LightType.Directional,
						Intensity = 1.0f,
						ShadowStrength = shadowStrength
					},
					Matrix4x4.Identity)
			}
			: Array.Empty<LightPacket>();

		return new SceneDrawData(
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Vector3.Zero,
			Vector3.Zero,
			new Int2(1920, 1080),
			0.1f,
			1000.0f,
			Vector2.Zero,
			Vector2.Zero,
			Vector2.Zero,
			resetHistory: false,
			lights,
			Array.Empty<DecalProjectorPacket>(),
			Array.Empty<FogVolumePacket>(),
			Array.Empty<OutlinePacket>());
	}
}
