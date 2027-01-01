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
		Assert.That(config.ShadowMaps.Filter, Is.EqualTo(ShadowMapFilter.Pcf));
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

		Assert.That(light.AngularDiameter, Is.EqualTo(0.545f));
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

	[Test]
	public void PcssSettingsRoundTrip()
	{
		var config = new ShadowMapConfig { Filter = ShadowMapFilter.Pcss };
		var json = JsonSerializer.Serialize(config, AssetJson.SerializerOptions);
		var loaded = JsonSerializer.Deserialize<ShadowMapConfig>(json, AssetJson.SerializerOptions);

		Assert.That(loaded.Filter, Is.EqualTo(ShadowMapFilter.Pcss));
	}

	[Test]
	public void OnlyEnabledPcssUsesTheBlockerSearch()
	{
		var pass = DrawRecordFakes.CreateShadowMapPass();
		var scene = CreateSceneData(hasDirectionalLight: true);
		pass.PrepareFrame(scene, new ShadowMapConfig());

		Assert.That(pass.GetCurrentFrameData().PcssParameters, Is.EqualTo(Vector4.Zero));

		var config = new ShadowMapConfig
		{
			Filter = ShadowMapFilter.Pcss,
			Enabled = false
		};

		pass.PrepareFrame(scene, config);

		Assert.That(pass.GetCurrentFrameData().PcssParameters, Is.EqualTo(Vector4.Zero));
	}

	[Test]
	public void PcssUsesTheFirstDirectionalLightEvenWhenAPointLightComesFirst()
	{
		var point = new Light { Type = LightType.Point, AngularDiameter = 4.0f };
		var first = new Light { Type = LightType.Directional, AngularDiameter = 0.0f };
		var second = new Light { Type = LightType.Directional, AngularDiameter = 2.0f };
		var scene = CreateSceneWithLights(
		[
			new LightPacket(point, Matrix4x4.Identity),
			new LightPacket(first, Matrix4x4.Identity),
			new LightPacket(second, Matrix4x4.Identity)
		]);

		var pass = DrawRecordFakes.CreateShadowMapPass();
		pass.PrepareFrame(scene, new ShadowMapConfig { Filter = ShadowMapFilter.Pcss });

		var parameters = pass.GetCurrentFrameData().PcssParameters;
		Assert.That(parameters.W, Is.Positive);
		Assert.That(new Vector3(parameters.X, parameters.Y, parameters.Z), Is.EqualTo(Vector3.Zero));
	}

	[TestCase(0.0f, 0.0f)]
	[TestCase(-1.0f, 0.0f)]
	[TestCase(2.0f, 2.0f)]
	[TestCase(float.NaN, 0.545f)]
	[TestCase(40.0f, 20.0f)]
	public void PcssProjectsTheLightConeConsistentlyAcrossCascades(float diameter, float expected)
	{
		var pass = DrawRecordFakes.CreateShadowMapPass();
		var scene = CreateSceneData(hasDirectionalLight: true, angularDiameter: diameter);
		var config = new ShadowMapConfig { Filter = ShadowMapFilter.Pcss };
		pass.PrepareFrame(scene, config);

		var frame = pass.GetCurrentFrameData();
		var slope = MathF.Tan(expected * MathF.PI / 360.0f);
		Assert.That(frame.PcssParameters.W, Is.Positive);

		for (var i = 0; i < frame.CascadeCount; i++)
		{
			var projection = frame.GetCascadeViewProjection(i);
			var depthPerMeter = new Vector3(projection.M13, projection.M23, projection.M33).Length();
			var metersPerTexel = 2 * frame.GetCascadeSplit(i) / frame.MapResolution;
			var radiusMeters = frame.PcssParameters[i] * depthPerMeter * metersPerTexel;

			Assert.That(radiusMeters, Is.EqualTo(slope).Within(1e-6f));
		}
	}

	private static SceneDrawData CreateSceneData(
		bool hasDirectionalLight,
		float shadowStrength = 1.0f,
		float angularDiameter = 0.545f)
	{
		var lights = hasDirectionalLight
			? new[]
			{
				new LightPacket(
					new Light
					{
						Type = LightType.Directional,
						Intensity = 1.0f,
						ShadowStrength = shadowStrength,
						AngularDiameter = angularDiameter
					},
					Matrix4x4.Identity)
			}
			: Array.Empty<LightPacket>();

		return CreateSceneWithLights(lights);
	}

	private static SceneDrawData CreateSceneWithLights(LightPacket[] lights)
	{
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
