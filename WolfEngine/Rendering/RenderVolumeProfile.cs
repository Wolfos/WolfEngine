using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Rendering;

/// <summary>
/// One render setting a <see cref="RenderVolumeProfile"/> may override. Only settings with
/// <see cref="Override"/> set change; the rest keep whatever the render config and lower-priority volumes chose.
/// </summary>
public struct VolumeOverride<T>
{
	public VolumeOverride()
	{
	}

	public VolumeOverride(T value)
	{
		Value = value;
	}

	public bool Override { get; set; }
	public T Value { get; set; } = default!;
}

/// <summary>
/// The visual render settings a <see cref="RenderVolume"/> overrides, shared by every volume that uses it. Settings
/// are grouped as they are in <see cref="RenderConfig"/>, and each holds the value the volume blends toward. Quality
/// and performance settings are deliberately absent. See docs/render-volumes.md.
/// </summary>
[RuntimeAsset(AssetType.DataAsset, typeof(RenderVolumeProfile), typeof(IDataAssetRuntimeResolver))]
public sealed class RenderVolumeProfile : IDataAsset
{
	public RenderVolumeFogOverrides Fog { get; set; } = new();
	public RenderVolumeExposureOverrides Exposure { get; set; } = new();
	public RenderVolumeSkyOverrides Sky { get; set; } = new();
	public RenderVolumeAmbientOverrides Ambient { get; set; } = new();
	public RenderVolumeBloomOverrides Bloom { get; set; } = new();
	public RenderVolumeColorGradingOverrides ColorGrading { get; set; } = new();
}

/// <summary>Overrides of <see cref="VolumetricFogConfig"/>.</summary>
public struct RenderVolumeFogOverrides
{
	public RenderVolumeFogOverrides()
	{
	}

	/// <summary>
	/// Turns volumetric fog on or off. Fog a volume turns on fades in from clear as the volume's weight rises, and
	/// fog it turns off thins out and only switches off once the camera is fully inside.
	/// </summary>
	public VolumeOverride<bool> Enabled { get; set; } = new(true);
	public VolumeOverride<float> Extinction { get; set; } = new(0.01f);
	public VolumeOverride<float> BaseHeight { get; set; } = new(0.0f);
	public VolumeOverride<float> HeightFalloff { get; set; } = new(0.05f);
	public VolumeOverride<ColorRGBA> Albedo { get; set; } = new(new ColorRGBA(0.85f, 0.9f, 1.0f, 1.0f));
	public VolumeOverride<float> Anisotropy { get; set; } = new(0.35f);
	public VolumeOverride<float> ShadowDimming { get; set; } = new(0.0f);

	/// <summary>Multiplies the extinction of every local <see cref="FogVolume"/>.</summary>
	public VolumeOverride<float> LocalVolumeDensityScale { get; set; } = new(1.0f);
}

/// <summary>Overrides of <see cref="TonemappingConfig.Exposure"/> and <see cref="AutoExposureConfig"/>.</summary>
public struct RenderVolumeExposureOverrides
{
	public RenderVolumeExposureOverrides()
	{
	}

	/// <summary>The manual exposure multiplier, blended in stops.</summary>
	public VolumeOverride<float> ManualExposure { get; set; } = new(1.0f);
	public VolumeOverride<bool> AutoExposureEnabled { get; set; } = new(true);
	public VolumeOverride<float> MinEv100 { get; set; } = new(-4.0f);
	public VolumeOverride<float> MaxEv100 { get; set; } = new(18.0f);
	public VolumeOverride<float> Compensation { get; set; } = new(0.0f);
	public VolumeOverride<float> AdaptationSpeedUp { get; set; } = new(3.0f);
	public VolumeOverride<float> AdaptationSpeedDown { get; set; } = new(1.0f);
}

/// <summary>Overrides of <see cref="SkyConfig"/>.</summary>
public struct RenderVolumeSkyOverrides
{
	public RenderVolumeSkyOverrides()
	{
	}

	public VolumeOverride<ColorRGBA> Tint { get; set; } = new(ColorRGBA.White);
}

/// <summary>Overrides of <see cref="LightingConfig"/>: how much indirect light the scene receives.</summary>
public struct RenderVolumeAmbientOverrides
{
	public RenderVolumeAmbientOverrides()
	{
	}

	public VolumeOverride<float> DiffuseIndirectMultiplier { get; set; } = new(1.0f);
	public VolumeOverride<float> SpecularIndirectMultiplier { get; set; } = new(1.0f);
	public VolumeOverride<float> IndirectLightMinimum { get; set; } = new(0.0f);
}

/// <summary>Overrides of <see cref="BloomConfig"/>, apart from its quality.</summary>
public struct RenderVolumeBloomOverrides
{
	public RenderVolumeBloomOverrides()
	{
	}

	public VolumeOverride<float> Threshold { get; set; } = new(1.0f);
	public VolumeOverride<float> SoftKnee { get; set; } = new(0.5f);
	public VolumeOverride<float> Intensity { get; set; } = new(0.08f);
	public VolumeOverride<float> Scatter { get; set; } = new(0.7f);
	public VolumeOverride<Vector3> Tint { get; set; } = new(Vector3.One);
}

/// <summary>Overrides of <see cref="ColorGradingConfig"/>.</summary>
public struct RenderVolumeColorGradingOverrides
{
	public RenderVolumeColorGradingOverrides()
	{
	}

	/// <summary>
	/// The lookup table to grade with. Fading from no table to one blends its contribution in; switching from one
	/// table to another happens once the volume's weight reaches one half, because one frame grades with one table.
	/// </summary>
	public VolumeOverride<AssetRef<ColorLookupTable>> LookupTable { get; set; } = new();
	public VolumeOverride<float> Contribution { get; set; } = new(1.0f);
}
