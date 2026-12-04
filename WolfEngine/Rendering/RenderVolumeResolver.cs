using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Rendering;

/// <summary>A <see cref="RenderVolume"/> that affects the camera this frame, with its weight there.</summary>
public readonly record struct ActiveRenderVolume(
	Entity Entity,
	RenderVolumeProfile Profile,
	float Weight,
	float Priority,
	int Order);

/// <summary>
/// Resolves a view's render settings from the scene's render config and the <see cref="RenderVolume"/>s around its
/// camera. Runs on the game thread while a frame snapshot is built, writing into the snapshot's own copy of the
/// config, so the source asset is never changed. See docs/render-volumes.md.
/// </summary>
public static class RenderVolumeResolver
{
	/// <summary>Weight at and above which a setting that cannot blend, such as a switch, takes the volume's value.</summary>
	public const float SwitchWeight = 0.5f;

	private static readonly Comparison<ActiveRenderVolume> ApplyOrder = CompareApplyOrder;

	/// <summary>
	/// How strongly a volume applies at <paramref name="cameraPosition"/>, in 0..1: one inside its shape, falling to
	/// zero over its blend distance outside it, times its <see cref="RenderVolume.Weight"/>.
	/// </summary>
	public static float GetWeight(in RenderVolume volume, in Matrix4x4 localToWorld, Vector3 cameraPosition)
	{
		var weight = float.IsFinite(volume.Weight) ? Math.Clamp(volume.Weight, 0.0f, 1.0f) : 0.0f;
		if (weight <= 0.0f)
		{
			return 0.0f;
		}

		if (volume.Shape == RenderVolumeShape.Global)
		{
			return weight;
		}

		var distance = GetDistanceOutside(volume, localToWorld, cameraPosition);
		if (float.IsFinite(distance) == false)
		{
			return 0.0f;
		}

		if (distance <= 0.0f)
		{
			return weight;
		}

		var blendDistance = float.IsFinite(volume.BlendDistance) ? volume.BlendDistance : 0.0f;
		if (blendDistance <= 0.0f)
		{
			return 0.0f;
		}

		return weight * Math.Clamp(1.0f - distance / blendDistance, 0.0f, 1.0f);
	}

	/// <summary>
	/// World-space distance from <paramref name="cameraPosition"/> to a local volume's shape: zero inside it.
	/// </summary>
	public static float GetDistanceOutside(in RenderVolume volume, in Matrix4x4 localToWorld, Vector3 cameraPosition)
	{
		if (volume.Shape == RenderVolumeShape.Sphere)
		{
			var scale = MathF.Max(
				new Vector3(localToWorld.M11, localToWorld.M12, localToWorld.M13).Length(),
				MathF.Max(
					new Vector3(localToWorld.M21, localToWorld.M22, localToWorld.M23).Length(),
					new Vector3(localToWorld.M31, localToWorld.M32, localToWorld.M33).Length()));
			var radius = MathF.Max(volume.Radius, 0.0f) * scale;

			return MathF.Max(Vector3.Distance(cameraPosition, localToWorld.Translation) - radius, 0.0f);
		}

		if (Matrix4x4.Invert(localToWorld, out var worldToLocal) == false)
		{
			return float.PositiveInfinity;
		}

		// The closest point is found in local space, where the box is axis aligned, and measured in world space, so
		// rotation and non-uniform scale give the true distance in metres.
		var halfSize = Vector3.Max(volume.Size, Vector3.Zero) * 0.5f;
		var local = Vector3.Transform(cameraPosition, worldToLocal);
		var closestLocal = Vector3.Clamp(local, -halfSize, halfSize);
		if (closestLocal == local)
		{
			return 0.0f;
		}

		return Vector3.Distance(cameraPosition, Vector3.Transform(closestLocal, localToWorld));
	}

	/// <summary>
	/// Appends every enabled volume of <paramref name="world"/> that affects <paramref name="cameraPosition"/>.
	/// Volumes without a loaded profile are skipped.
	/// </summary>
	public static void Collect(World world, Vector3 cameraPosition, List<ActiveRenderVolume> results)
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(results);

		foreach (var entry in world.View<RenderVolume>())
		{
			ref var volume = ref entry.First;
			if (volume.Enabled == false ||
			    world.IsEnabled(entry.Entity) == false ||
			    volume.Profile.IsValid == false)
			{
				continue;
			}

			var localToWorld = world.HasComponent<WorldTransform>(entry.Entity)
				? world.GetComponent<WorldTransform>(entry.Entity).LocalToWorld
				: Matrix4x4.Identity;
			var weight = GetWeight(volume, localToWorld, cameraPosition);
			if (weight <= 0.0f)
			{
				continue;
			}

			if (volume.Profile.Asset is not { } profile)
			{
				continue;
			}

			var priority = float.IsFinite(volume.Priority) ? volume.Priority : 0.0f;
			results.Add(new ActiveRenderVolume(entry.Entity, profile, weight, priority, results.Count));
		}
	}

	/// <summary>
	/// Applies <paramref name="volumes"/> to <paramref name="config"/> from the lowest priority to the highest,
	/// sorting the list in place. Volumes of equal priority apply in the order they were collected.
	/// </summary>
	public static void Resolve(RenderConfig config, List<ActiveRenderVolume> volumes)
	{
		ArgumentNullException.ThrowIfNull(config);
		ArgumentNullException.ThrowIfNull(volumes);

		volumes.Sort(ApplyOrder);
		for (var i = 0; i < volumes.Count; i++)
		{
			Apply(config, volumes[i].Profile, volumes[i].Weight);
		}
	}

	/// <summary>Blends every setting <paramref name="profile"/> overrides into <paramref name="config"/> by <paramref name="weight"/>.</summary>
	public static void Apply(RenderConfig config, RenderVolumeProfile profile, float weight)
	{
		ArgumentNullException.ThrowIfNull(config);
		ArgumentNullException.ThrowIfNull(profile);

		var t = float.IsFinite(weight) ? Math.Clamp(weight, 0.0f, 1.0f) : 0.0f;
		if (t <= 0.0f)
		{
			return;
		}

		config.VolumetricFog = ApplyFog(config.VolumetricFog, profile.Fog, t);
		ApplyExposure(config, profile.Exposure, t);
		config.Sky = ApplySky(config.Sky, profile.Sky, t);
		config.Lighting = ApplyAmbient(config.Lighting, profile.Ambient, t);
		config.Bloom = ApplyBloom(config.Bloom, profile.Bloom, t);
		config.ColorGrading = ApplyColorGrading(config.ColorGrading, profile.ColorGrading, t);
	}

	private static VolumetricFogConfig ApplyFog(VolumetricFogConfig fog, in RenderVolumeFogOverrides overrides, float t)
	{
		var enabledBefore = fog.Enabled;
		var turnsOn = overrides.Enabled.Override &&
		              overrides.Enabled.Value &&
		              enabledBefore == false;
		var turnsOff = overrides.Enabled.Override &&
		               overrides.Enabled.Value == false &&
		               enabledBefore;

		if (turnsOn)
		{
			// Fog that was off starts from clear air, so turning it on fades it in instead of popping.
			fog.Enabled = true;
			var targetExtinction = overrides.Extinction.Override ? overrides.Extinction.Value : fog.Extinction;
			var targetLocalScale = overrides.LocalVolumeDensityScale.Override
				? overrides.LocalVolumeDensityScale.Value
				: fog.LocalVolumeDensityScale;
			fog.Extinction = Lerp(0.0f, targetExtinction, t);
			fog.LocalVolumeDensityScale = Lerp(0.0f, targetLocalScale, t);
		}
		else if (turnsOff)
		{
			// Fog thins out toward clear and only switches off once the volume applies fully.
			fog.Extinction = Lerp(fog.Extinction, 0.0f, t);
			fog.LocalVolumeDensityScale = Lerp(fog.LocalVolumeDensityScale, 0.0f, t);
			if (t >= 1.0f)
			{
				fog.Enabled = false;
			}
		}
		else
		{
			fog.Extinction = Blend(fog.Extinction, overrides.Extinction, t);
			fog.LocalVolumeDensityScale = Blend(fog.LocalVolumeDensityScale, overrides.LocalVolumeDensityScale, t);
		}

		fog.BaseHeight = Blend(fog.BaseHeight, overrides.BaseHeight, t);
		fog.HeightFalloff = Blend(fog.HeightFalloff, overrides.HeightFalloff, t);
		fog.Albedo = Blend(fog.Albedo, overrides.Albedo, t);
		fog.Anisotropy = Blend(fog.Anisotropy, overrides.Anisotropy, t);
		fog.ShadowDimming = Blend(fog.ShadowDimming, overrides.ShadowDimming, t);

		return fog;
	}

	private static void ApplyExposure(RenderConfig config, in RenderVolumeExposureOverrides overrides, float t)
	{
		var tonemapping = config.Tonemapping;
		if (overrides.ManualExposure.Override)
		{
			// Exposure is perceived in stops, so it blends in log space: half way between 1 and 4 is 2, not 2.5.
			var from = MathF.Log2(MathF.Max(tonemapping.Exposure, 1e-6f));
			var to = MathF.Log2(MathF.Max(overrides.ManualExposure.Value, 1e-6f));
			tonemapping.Exposure = MathF.Pow(2.0f, Lerp(from, to, t));
		}

		config.Tonemapping = tonemapping;

		var autoExposure = config.AutoExposure;
		autoExposure.Enabled = Switch(autoExposure.Enabled, overrides.AutoExposureEnabled, t);
		autoExposure.MinEv100 = Blend(autoExposure.MinEv100, overrides.MinEv100, t);
		autoExposure.MaxEv100 = Blend(autoExposure.MaxEv100, overrides.MaxEv100, t);
		autoExposure.Compensation = Blend(autoExposure.Compensation, overrides.Compensation, t);
		autoExposure.AdaptationSpeedUp = Blend(autoExposure.AdaptationSpeedUp, overrides.AdaptationSpeedUp, t);
		autoExposure.AdaptationSpeedDown = Blend(autoExposure.AdaptationSpeedDown, overrides.AdaptationSpeedDown, t);
		config.AutoExposure = autoExposure;
	}

	private static SkyConfig ApplySky(SkyConfig sky, in RenderVolumeSkyOverrides overrides, float t)
	{
		sky.Tint = Blend(sky.Tint, overrides.Tint, t);

		return sky;
	}

	private static LightingConfig ApplyAmbient(LightingConfig lighting, in RenderVolumeAmbientOverrides overrides, float t)
	{
		lighting.DiffuseIndirectMultiplier = Blend(lighting.DiffuseIndirectMultiplier, overrides.DiffuseIndirectMultiplier, t);
		lighting.SpecularIndirectMultiplier = Blend(lighting.SpecularIndirectMultiplier, overrides.SpecularIndirectMultiplier, t);
		lighting.IndirectLightMinimum = Blend(lighting.IndirectLightMinimum, overrides.IndirectLightMinimum, t);

		return lighting;
	}

	private static BloomConfig ApplyBloom(BloomConfig bloom, in RenderVolumeBloomOverrides overrides, float t)
	{
		bloom.Threshold = Blend(bloom.Threshold, overrides.Threshold, t);
		bloom.SoftKnee = Blend(bloom.SoftKnee, overrides.SoftKnee, t);
		bloom.Intensity = Blend(bloom.Intensity, overrides.Intensity, t);
		bloom.Scatter = Blend(bloom.Scatter, overrides.Scatter, t);
		if (overrides.Tint.Override)
		{
			bloom.Tint = Vector3.Lerp(bloom.Tint, overrides.Tint.Value, t);
		}

		return bloom;
	}

	private static ColorGradingConfig ApplyColorGrading(
		ColorGradingConfig grading,
		in RenderVolumeColorGradingOverrides overrides,
		float t)
	{
		var contributionTarget = overrides.Contribution.Override
			? overrides.Contribution.Value
			: grading.Contribution;
		if (overrides.LookupTable.Override == false)
		{
			grading.Contribution = Lerp(grading.Contribution, contributionTarget, t);

			return grading;
		}

		var current = grading.LookupTable;
		var target = overrides.LookupTable.Value;
		if (current.IsValid == false && target.IsValid)
		{
			// Nothing was graded, so the table fades in from an ungraded image.
			grading.LookupTable = target;
			grading.Contribution = Lerp(0.0f, contributionTarget, t);
		}
		else if (current.IsValid && target.IsValid == false)
		{
			grading.Contribution = Lerp(grading.Contribution, 0.0f, t);
			if (t >= 1.0f)
			{
				grading.LookupTable = default;
			}
		}
		else
		{
			if (current.NodeId != target.NodeId && t >= SwitchWeight)
			{
				grading.LookupTable = target;
			}

			grading.Contribution = Lerp(grading.Contribution, contributionTarget, t);
		}

		return grading;
	}

	private static float Blend(float current, in VolumeOverride<float> value, float t)
	{
		if (value.Override == false || float.IsFinite(value.Value) == false)
		{
			return current;
		}

		return Lerp(current, value.Value, t);
	}

	private static ColorRGBA Blend(ColorRGBA current, in VolumeOverride<ColorRGBA> value, float t)
	{
		if (value.Override == false)
		{
			return current;
		}

		var target = value.Value;

		return new ColorRGBA(
			Lerp(current.R, target.R, t),
			Lerp(current.G, target.G, t),
			Lerp(current.B, target.B, t),
			Lerp(current.A, target.A, t));
	}

	private static bool Switch(bool current, in VolumeOverride<bool> value, float t)
	{
		if (value.Override == false || t < SwitchWeight)
		{
			return current;
		}

		return value.Value;
	}

	private static float Lerp(float from, float to, float t)
	{
		return from + (to - from) * t;
	}

	private static int CompareApplyOrder(ActiveRenderVolume left, ActiveRenderVolume right)
	{
		var byPriority = left.Priority.CompareTo(right.Priority);
		if (byPriority != 0)
		{
			return byPriority;
		}

		return left.Order.CompareTo(right.Order);
	}
}
