using System.Numerics;
using System.Reflection;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Tests;

[TestFixture]
[NonParallelizable]
public sealed class RenderVolumeTests
{
	[Test]
	public void GlobalVolume_AppliesItsWeightEverywhere()
	{
		var volume = new RenderVolume
		{
			Shape = RenderVolumeShape.Global,
			Weight = 0.4f
		};

		var weight = RenderVolumeResolver.GetWeight(volume, Matrix4x4.CreateTranslation(1000.0f, 0.0f, 0.0f), Vector3.Zero);

		Assert.That(weight, Is.EqualTo(0.4f).Within(1e-6f));
	}

	[Test]
	public void BoxVolume_IsFullInsideAndFadesOverTheBlendDistanceOutside()
	{
		var volume = new RenderVolume
		{
			Shape = RenderVolumeShape.Box,
			Size = new Vector3(10.0f, 4.0f, 10.0f),
			BlendDistance = 4.0f
		};
		var transform = Matrix4x4.CreateTranslation(20.0f, 0.0f, 0.0f);

		Assert.That(RenderVolumeResolver.GetWeight(volume, transform, new Vector3(22.0f, 1.0f, -3.0f)), Is.EqualTo(1.0f));
		Assert.That(RenderVolumeResolver.GetWeight(volume, transform, new Vector3(27.0f, 0.0f, 0.0f)), Is.EqualTo(0.5f).Within(1e-5f));
		Assert.That(RenderVolumeResolver.GetWeight(volume, transform, new Vector3(30.0f, 0.0f, 0.0f)), Is.Zero);
	}

	[Test]
	public void BoxVolume_MeasuresDistanceInWorldMetresWhenRotatedAndScaled()
	{
		var volume = new RenderVolume
		{
			Shape = RenderVolumeShape.Box,
			Size = Vector3.One,
			BlendDistance = 10.0f
		};
		// A unit box scaled to 4 m along its local X, then turned so local X points along world Z.
		var transform = Matrix4x4.CreateScale(4.0f, 1.0f, 1.0f) *
		                Matrix4x4.CreateRotationY(MathF.PI * 0.5f);

		var insideAlongWorldZ = RenderVolumeResolver.GetDistanceOutside(volume, transform, new Vector3(0.0f, 0.0f, 1.9f));
		var outsideAlongWorldZ = RenderVolumeResolver.GetDistanceOutside(volume, transform, new Vector3(0.0f, 0.0f, 5.0f));
		var outsideAlongWorldX = RenderVolumeResolver.GetDistanceOutside(volume, transform, new Vector3(2.5f, 0.0f, 0.0f));

		Assert.That(insideAlongWorldZ, Is.Zero);
		Assert.That(outsideAlongWorldZ, Is.EqualTo(3.0f).Within(1e-4f));
		Assert.That(outsideAlongWorldX, Is.EqualTo(2.0f).Within(1e-4f));
	}

	[Test]
	public void SphereVolume_ScalesItsRadiusByTheLargestAxis()
	{
		var volume = new RenderVolume
		{
			Shape = RenderVolumeShape.Sphere,
			Radius = 2.0f,
			BlendDistance = 0.0f
		};
		var transform = Matrix4x4.CreateScale(1.0f, 3.0f, 1.0f) * Matrix4x4.CreateTranslation(0.0f, 10.0f, 0.0f);

		Assert.That(RenderVolumeResolver.GetWeight(volume, transform, new Vector3(5.5f, 10.0f, 0.0f)), Is.EqualTo(1.0f));
		Assert.That(RenderVolumeResolver.GetWeight(volume, transform, new Vector3(6.5f, 10.0f, 0.0f)), Is.Zero);
	}

	[Test]
	public void Apply_ChangesOnlyOverriddenSettings()
	{
		var config = new RenderConfig();
		var before = config.Clone();
		var profile = new RenderVolumeProfile();
		var bloom = profile.Bloom;
		bloom.Intensity = new VolumeOverride<float>(0.5f) { Override = true };
		profile.Bloom = bloom;

		RenderVolumeResolver.Apply(config, profile, 1.0f);

		Assert.That(config.Bloom.Intensity, Is.EqualTo(0.5f));
		Assert.That(config.Bloom.Threshold, Is.EqualTo(before.Bloom.Threshold));
		Assert.That(config.VolumetricFog, Is.EqualTo(before.VolumetricFog));
		Assert.That(config.Tonemapping, Is.EqualTo(before.Tonemapping));
		Assert.That(config.Exposure, Is.EqualTo(before.Exposure));
		Assert.That(config.Sky.Tint, Is.EqualTo(before.Sky.Tint));
		Assert.That(config.Lighting, Is.EqualTo(before.Lighting));
		Assert.That(config.ColorGrading, Is.EqualTo(before.ColorGrading));
	}

	[Test]
	public void Apply_BlendsFloatsAndColoursByWeight()
	{
		var config = new RenderConfig();
		var profile = new RenderVolumeProfile();
		var fog = profile.Fog;
		fog.Albedo = new VolumeOverride<ColorRGBA>(new ColorRGBA(0.0f, 0.0f, 0.0f, 1.0f)) { Override = true };
		profile.Fog = fog;
		var sky = profile.Sky;
		sky.Tint = new VolumeOverride<ColorRGBA>(new ColorRGBA(0.5f, 0.0f, 1.0f, 1.0f)) { Override = true };
		profile.Sky = sky;
		var ambient = profile.Ambient;
		ambient.DiffuseIndirectMultiplier = new VolumeOverride<float>(3.0f) { Override = true };
		profile.Ambient = ambient;

		RenderVolumeResolver.Apply(config, profile, 0.5f);

		Assert.That(config.Lighting.DiffuseIndirectMultiplier, Is.EqualTo(2.0f).Within(1e-6f));
		Assert.That(config.Sky.Tint.R, Is.EqualTo(0.75f).Within(1e-6f));
		Assert.That(config.Sky.Tint.G, Is.EqualTo(0.5f).Within(1e-6f));
		Assert.That(config.Sky.Tint.B, Is.EqualTo(1.0f).Within(1e-6f));
		Assert.That(config.VolumetricFog.Albedo.R, Is.EqualTo(0.425f).Within(1e-6f));
	}

	[Test]
	public void Apply_BlendsExposureLinearlyInStops()
	{
		var config = new RenderConfig();
		var profile = new RenderVolumeProfile();
		var exposure = profile.Exposure;
		exposure.Compensation = new VolumeOverride<float>(2.0f) { Override = true };
		exposure.MaxExposure = new VolumeOverride<float>(0.0f) { Override = true };
		profile.Exposure = exposure;

		RenderVolumeResolver.Apply(config, profile, 0.5f);

		Assert.That(config.Exposure.Compensation, Is.EqualTo(1.0f).Within(1e-5f));
		Assert.That(config.Exposure.MaxExposure, Is.EqualTo(2.0f).Within(1e-5f));
	}

	[Test]
	public void Apply_SwitchesAutomaticExposureOnlyFromHalfWeight()
	{
		var profile = new RenderVolumeProfile();
		var exposure = profile.Exposure;
		exposure.Automatic = new VolumeOverride<bool>(true) { Override = true };
		exposure.Compensation = new VolumeOverride<float>(2.0f) { Override = true };
		profile.Exposure = exposure;

		var lightlyInside = new RenderConfig();
		RenderVolumeResolver.Apply(lightlyInside, profile, 0.25f);
		var halfInside = new RenderConfig();
		RenderVolumeResolver.Apply(halfInside, profile, 0.5f);

		Assert.That(lightlyInside.Exposure.Automatic, Is.False);
		Assert.That(lightlyInside.Exposure.Compensation, Is.EqualTo(0.5f).Within(1e-6f));
		Assert.That(halfInside.Exposure.Automatic, Is.True);
	}

	[Test]
	public void Apply_TurningFogOnFadesItInFromClearAir()
	{
		var config = new RenderConfig();
		Assert.That(config.VolumetricFog.Enabled, Is.False);
		var profile = new RenderVolumeProfile();
		var fog = profile.Fog;
		fog.Enabled = new VolumeOverride<bool>(true) { Override = true };
		fog.Extinction = new VolumeOverride<float>(0.2f) { Override = true };
		profile.Fog = fog;

		RenderVolumeResolver.Apply(config, profile, 0.25f);

		Assert.That(config.VolumetricFog.Enabled, Is.True);
		Assert.That(config.VolumetricFog.Extinction, Is.EqualTo(0.05f).Within(1e-6f));
		Assert.That(config.VolumetricFog.LocalVolumeDensityScale, Is.EqualTo(0.25f).Within(1e-6f));
	}

	[Test]
	public void Apply_TurningFogOffThinsItAndSwitchesOffOnlyAtFullWeight()
	{
		var profile = new RenderVolumeProfile();
		var fog = profile.Fog;
		fog.Enabled = new VolumeOverride<bool>(false) { Override = true };
		profile.Fog = fog;

		var partly = CreateFoggyConfig(0.08f);
		RenderVolumeResolver.Apply(partly, profile, 0.5f);
		var fully = CreateFoggyConfig(0.08f);
		RenderVolumeResolver.Apply(fully, profile, 1.0f);

		Assert.That(partly.VolumetricFog.Enabled, Is.True);
		Assert.That(partly.VolumetricFog.Extinction, Is.EqualTo(0.04f).Within(1e-6f));
		Assert.That(fully.VolumetricFog.Enabled, Is.False);
	}

	[Test]
	public void Apply_LookupTableFadesInWhenNoneWasSet()
	{
		var config = new RenderConfig();
		var table = new AssetRef<ColorLookupTable> { NodeId = Guid.NewGuid() };
		var profile = new RenderVolumeProfile();
		var grading = profile.ColorGrading;
		grading.LookupTable = new VolumeOverride<AssetRef<ColorLookupTable>>(table) { Override = true };
		profile.ColorGrading = grading;

		RenderVolumeResolver.Apply(config, profile, 0.3f);

		Assert.That(config.ColorGrading.LookupTable.NodeId, Is.EqualTo(table.NodeId));
		Assert.That(config.ColorGrading.Contribution, Is.EqualTo(0.3f).Within(1e-6f));
	}

	[Test]
	public void Apply_LookupTableSwitchesBetweenTablesAtHalfWeight()
	{
		var current = new AssetRef<ColorLookupTable> { NodeId = Guid.NewGuid() };
		var target = new AssetRef<ColorLookupTable> { NodeId = Guid.NewGuid() };
		var profile = new RenderVolumeProfile();
		var grading = profile.ColorGrading;
		grading.LookupTable = new VolumeOverride<AssetRef<ColorLookupTable>>(target) { Override = true };
		profile.ColorGrading = grading;

		var below = CreateGradedConfig(current);
		RenderVolumeResolver.Apply(below, profile, 0.4f);
		var above = CreateGradedConfig(current);
		RenderVolumeResolver.Apply(above, profile, 0.6f);

		Assert.That(below.ColorGrading.LookupTable.NodeId, Is.EqualTo(current.NodeId));
		Assert.That(above.ColorGrading.LookupTable.NodeId, Is.EqualTo(target.NodeId));
	}

	[Test]
	public void Resolve_AppliesHigherPriorityLast()
	{
		var config = new RenderConfig();
		var low = CreateBloomProfile(0.2f);
		var high = CreateBloomProfile(0.9f);
		var volumes = new List<ActiveRenderVolume>
		{
			new(default, high, 1.0f, 5.0f, 0),
			new(default, low, 1.0f, 1.0f, 1)
		};

		RenderVolumeResolver.Resolve(config, volumes);

		Assert.That(config.Bloom.Intensity, Is.EqualTo(0.9f));
		Assert.That(volumes[0].Profile, Is.SameAs(low));
	}

	[Test]
	public void Collect_FindsEnabledVolumesAroundTheCamera()
	{
		using var assets = new ProfileRegistry();
		var profile = CreateBloomProfile(0.3f);
		var profileRef = assets.Register(profile);
		var world = new World(WorldTag.Game);
		var inside = AddVolume(world, "Inside", Matrix4x4.Identity, RenderVolumeShape.Box, profileRef);
		AddVolume(world, "Far", Matrix4x4.CreateTranslation(500.0f, 0.0f, 0.0f), RenderVolumeShape.Box, profileRef);
		var disabled = AddVolume(world, "Disabled", Matrix4x4.Identity, RenderVolumeShape.Global, profileRef);
		world.GetComponent<RenderVolume>(disabled).Enabled = false;
		AddVolume(world, "No profile", Matrix4x4.Identity, RenderVolumeShape.Global, default);
		var results = new List<ActiveRenderVolume>();

		RenderVolumeResolver.Collect(world, Vector3.Zero, results);

		Assert.That(results, Has.Count.EqualTo(1));
		Assert.That(results[0].Entity, Is.EqualTo(inside));
		Assert.That(results[0].Profile, Is.SameAs(profile));
		Assert.That(results[0].Weight, Is.EqualTo(1.0f));
	}

	[Test]
	public void Clone_CopiesEverySetting_BecauseEverySettingIsAValueType()
	{
		var properties = typeof(RenderConfig).GetProperties(BindingFlags.Instance | BindingFlags.Public);

		foreach (var property in properties)
		{
			Assert.That(
				property.PropertyType.IsValueType,
				Is.True,
				$"RenderConfig.{property.Name} is a reference type, so RenderConfig.Clone would share it.");
		}
	}

	[Test]
	public void ExposureMath_FollowsThePhotographicDefinitions()
	{
		// Zero stops is the scene as lit, a multiplier of one.
		Assert.That(ExposureMath.Ev100ToExposure(ExposureMath.StopsToEv100(0.0f)), Is.EqualTo(1.0f).Within(1e-6f));
		Assert.That(ExposureMath.Ev100ToExposure(ExposureMath.StopsToEv100(3.0f)), Is.EqualTo(8.0f).Within(1e-5f));
		Assert.That(ExposureMath.Ev100ToStops(ExposureMath.StopsToEv100(-4.5f)), Is.EqualTo(-4.5f).Within(1e-5f));
		// An adaptation time covers 95 percent of a change: e^-3 is about 5 percent left.
		Assert.That(MathF.Exp(-ExposureMath.AdaptationTimeToRate(2.0f) * 2.0f), Is.EqualTo(0.0498f).Within(1e-3f));
		Assert.That(ExposureMath.Ev100ToExposure(0.0f), Is.EqualTo(1.0f / 1.2f).Within(1e-6f));
		Assert.That(ExposureMath.ExposureToEv100(ExposureMath.Ev100ToExposure(12.5f)), Is.EqualTo(12.5f).Within(1e-4f));
		// Average luminance 1 meters at EV100 log2(100 / 12.5) = 3.
		Assert.That(ExposureMath.LuminanceToEv100(1.0f), Is.EqualTo(3.0f).Within(1e-6f));
	}

	[Test]
	public void ExposureConfig_ClampsOutOfRangeValues()
	{
		var config = new ExposureConfig
		{
			MinExposure = -100.0f,
			MaxExposure = float.NaN,
			AdaptToBrightTime = -1.0f,
			IgnoreBrightest = 2.0f
		};

		Assert.That(config.Automatic, Is.False, "Exposure is fixed by default so existing scenes keep their look.");
		Assert.That(config.Compensation, Is.Zero);
		Assert.That(config.MinExposure, Is.EqualTo(ExposureConfig.MinSupportedExposure));
		Assert.That(config.MaxExposure, Is.EqualTo(4.0f));
		Assert.That(config.AdaptToBrightTime, Is.Zero);
		Assert.That(config.IgnoreBrightest, Is.EqualTo(0.99f));
	}

	private static RenderConfig CreateFoggyConfig(float extinction)
	{
		var config = new RenderConfig();
		var fog = config.VolumetricFog;
		fog.Enabled = true;
		fog.Extinction = extinction;
		config.VolumetricFog = fog;

		return config;
	}

	private static RenderConfig CreateGradedConfig(AssetRef<ColorLookupTable> table)
	{
		var config = new RenderConfig();
		var grading = config.ColorGrading;
		grading.LookupTable = table;
		config.ColorGrading = grading;

		return config;
	}

	private static RenderVolumeProfile CreateBloomProfile(float intensity)
	{
		var profile = new RenderVolumeProfile();
		var bloom = profile.Bloom;
		bloom.Intensity = new VolumeOverride<float>(intensity) { Override = true };
		profile.Bloom = bloom;

		return profile;
	}

	private static Entity AddVolume(
		World world,
		string name,
		Matrix4x4 transform,
		RenderVolumeShape shape,
		AssetRef<RenderVolumeProfile> profile)
	{
		var entity = world.CreateEntity(name);
		world.AddComponent(entity, new WorldTransform { LocalToWorld = transform });
		world.AddComponent(entity, new RenderVolume
		{
			Shape = shape,
			Size = new Vector3(4.0f),
			BlendDistance = 1.0f,
			Profile = profile
		});

		return entity;
	}

	private sealed class ProfileRegistry : IAssetInstanceRegistry, IDisposable
	{
		private readonly Dictionary<Guid, object> _assets = new();

		public ProfileRegistry()
		{
			AssetDatabase.SetInstanceRegistry(this);
		}

		public AssetRef<RenderVolumeProfile> Register(RenderVolumeProfile profile)
		{
			var id = Guid.NewGuid();
			_assets[id] = profile;

			return new AssetRef<RenderVolumeProfile> { NodeId = id };
		}

		public object? GetInstance(Guid assetId, Type expectedType)
		{
			return _assets.TryGetValue(assetId, out var asset) && expectedType.IsInstanceOfType(asset)
				? asset
				: null;
		}

		public void RefreshProject(string projectRootPath, AssetDatabase database)
		{
		}

		public void InvalidateAssets(IEnumerable<Guid> assetIds)
		{
		}

		public void ClearCachedInstances()
		{
		}

		public void Clear()
		{
			_assets.Clear();
		}

		public void Dispose()
		{
			AssetDatabase.ClearInstanceRegistry();
		}
	}
}
