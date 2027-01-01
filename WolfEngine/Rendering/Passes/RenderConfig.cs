using System.Numerics;
using System.Text.Json.Serialization;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Rendering.Passes;

[RuntimeAsset(AssetType.DataAsset, typeof(RenderConfig), typeof(IDataAssetRuntimeResolver))]
public class RenderConfig: IDataAsset
{
	public const float MinRenderScale = 0.25f;

	private float _renderScale = 1.0f;

	/// <summary>
	/// Per-axis fraction of the output resolution the scene renders at. Everything up to tonemapping runs at the
	/// scaled size (G-buffer, lighting, AO, reflections, temporal anti-aliasing); FSR3 then upscales temporally,
	/// and otherwise tonemapping filters the image up to the output. Post-processing and UI stay at full size.
	/// </summary>
	public float RenderScale
	{
		get => _renderScale;
		set => _renderScale = float.IsFinite(value) ? Math.Clamp(value, MinRenderScale, 1.0f) : 1.0f;
	}

	public AmbientOcclusionConfig AmbientOcclusion { get; set; } = new();
	public ReflectionConfig Reflections { get; set; } = new();
	public DiffuseGlobalIlluminationConfig DiffuseGlobalIllumination { get; set; } = new();
	public LightingConfig Lighting { get; set; } = new();
	public ShadowMapConfig ShadowMaps { get; set; } = new();

	/// <summary>Fine sun shadows from the depth buffer, which also continue beyond the shadow maps.</summary>
	public ScreenSpaceShadowConfig ScreenSpaceShadows { get; set; } = new();
	public VolumetricFogConfig VolumetricFog { get; set; } = new();
	public SkyConfig Sky { get; set; } = new();
	public CloudConfig Clouds { get; set; } = new();
	public WindConfig Wind { get; set; } = new();
	// Keep the serialized key for existing render-config assets while presenting the
	// renderer that actually owns these settings in the editor.
	[JsonPropertyName("TemporalAntiAliasing")]
	public AntiAliasingConfig AntiAliasing { get; set; } = new();
	public TonemappingConfig Tonemapping { get; set; } = new();

	/// <summary>How bright the image is shown, fixed or adapting to the scene. See docs/auto-exposure.md.</summary>
	public ExposureConfig Exposure { get; set; } = new();
	public ColorGradingConfig ColorGrading { get; set; } = new();
	public BloomConfig Bloom { get; set; } = new();
	public DecalConfig Decals { get; set; } = new();
	public MeshLodConfig MeshLod { get; set; } = new();
	public MotionVectorDebugConfig MotionVectorDebug { get; set; } = new();

	/// <summary>
	/// A copy of every setting, for tools that resolve render volumes without changing the asset. Every member is a
	/// value type, so a member-wise copy shares nothing with this config.
	/// </summary>
	public RenderConfig Clone()
	{
		return (RenderConfig)MemberwiseClone();
	}
}

/// <summary>How meshes with levels of detail pick a level. See docs/mesh-lod.md.</summary>
public struct MeshLodConfig
{
	private float _bias = 1.0f;
	private float _shadowBias = 1.0f;
	private float _hysteresis = 0.1f;

	public MeshLodConfig()
	{
	}

	/// <summary>Off draws every mesh at level 0, for comparing against full detail.</summary>
	public bool Enabled { get; set; } = true;

	/// <summary>
	/// Multiplies every mesh's screen size before it is compared with its thresholds. Above one keeps detail longer;
	/// below one switches sooner.
	/// </summary>
	public float Bias
	{
		get => _bias;
		set => _bias = float.IsFinite(value) && value > 0.0f ? value : 1.0f;
	}

	/// <summary>
	/// Multiplies <see cref="Bias"/> for shadow casters. Shadows otherwise draw the level the camera does; below one
	/// they switch to coarser levels sooner, which is where most of the shadow saving comes from.
	/// </summary>
	public float ShadowBias
	{
		get => _shadowBias;
		set => _shadowBias = float.IsFinite(value) && value > 0.0f ? value : 1.0f;
	}

	/// <summary>
	/// Fraction of a threshold the screen size has to pass it by before the level changes, so an object sitting on a
	/// threshold does not flicker between two levels.
	/// </summary>
	public float Hysteresis
	{
		get => _hysteresis;
		set => _hysteresis = float.IsFinite(value) ? Math.Clamp(value, 0.0f, 0.5f) : 0.1f;
	}
}

public struct VolumetricFogConfig
{
	private int _froxelPixelSize = 16;
	private int _sliceCount = 64;
	private float _historyWeight = 0.9f;
	private float _shadowDimming;
	private float _localVolumeDensityScale = 1.0f;

	public VolumetricFogConfig()
	{
	}

	public bool Enabled { get; set; } = false;
	public float Extinction { get; set; } = 0.01f;
	public float BaseHeight { get; set; } = 0.0f;
	public float HeightFalloff { get; set; } = 0.05f;
	public ColorRGBA Albedo { get; set; } = new(0.85f, 0.9f, 1.0f, 1.0f);
	public float Anisotropy { get; set; } = 0.35f;

	/// <summary>How much scene and cloud shadows fade fog density. Zero keeps the authored density; one clears fully shadowed fog.</summary>
	public float ShadowDimming
	{
		readonly get => _shadowDimming;
		set => _shadowDimming = float.IsFinite(value) ? Math.Clamp(value, 0.0f, 1.0f) : 0.0f;
	}

	/// <summary>
	/// Multiplies the extinction of every <see cref="FogVolume"/>, so a render volume can thicken or clear local fog
	/// without editing each one. Zero hides local fog; the global fog above is unaffected.
	/// </summary>
	public float LocalVolumeDensityScale
	{
		readonly get => _localVolumeDensityScale;
		set => _localVolumeDensityScale = float.IsFinite(value) ? Math.Max(value, 0.0f) : 1.0f;
	}

	public float MaxDistance { get; set; } = 250.0f;
	public int FroxelPixelSize { readonly get => _froxelPixelSize; set => _froxelPixelSize = Math.Clamp(value, 4, 32); }
	public int SliceCount { readonly get => _sliceCount; set => _sliceCount = Math.Clamp(value, 16, 128); }
	public float HistoryWeight { readonly get => _historyWeight; set => _historyWeight = Math.Clamp(value, 0.0f, 0.999f); }
}

public struct LightingConfig
{
	public LightingConfig()
	{
	}

	/// <summary>Multiplier for the complete indirect diffuse contribution, including sky and DDGI.</summary>
	public float DiffuseIndirectMultiplier { get; set; } = 1.0f;

	/// <summary>Multiplier for the complete indirect specular contribution, including reflections.</summary>
	public float SpecularIndirectMultiplier { get; set; } = 1.0f;

	/// <summary>Artistic floor for indirect light</summary>
	public float IndirectLightMinimum { get; set; } = 0.0f;
}

public enum ReflectionMode
{
	ScreenSpace,
	RayTraced
}

public struct ReflectionConfig
{
	public ReflectionConfig()
	{
	}

	public bool Enabled { get; set; } = true;
	public ReflectionMode Mode { get; set; } = ReflectionMode.ScreenSpace;

	/// <summary>
	/// How strongly a screen-space hit is reprojected through its motion vector before the
	/// previous frame's color pyramid is sampled, in 0..1. One is geometrically correct per
	/// surface point; zero samples the previous frame where the hit is now, trading a frame of
	/// lag for a fetch that does not warp per pixel as the camera moves.
	/// </summary>
	public float ReprojectionStrength { get; set; } = 1.0f;
	public ScreenSpaceReflectionSettings ScreenSpaceSettings { get; set; } = new();
	public RayTracedReflectionSettings RayTracedSettings { get; set; } = new();
}

public struct ScreenSpaceReflectionSettings
{
	public ScreenSpaceReflectionSettings()
	{
	}

	public int MaxSteps { get; set; } = 48;
	public int BinarySearchSteps { get; set; } = 5;
	public float MaxRayDistance { get; set; } = 40.0f;
	public float Thickness { get; set; } = 0.15f;
	public float Bias { get; set; } = 0.03f;
	public float MaxRoughness { get; set; } = 0.65f;
	public float EdgeFade { get; set; } = 0.08f;
	public float Intensity { get; set; } = 1.0f;
}

public struct RayTracedReflectionSettings
{
	public RayTracedReflectionSettings()
	{
	}

	public float MaxRayDistance { get; set; } = 100.0f;
	public RayTracedReflectionResolution Resolution { get; set; } = RayTracedReflectionResolution.Full;

	/// <summary>
	/// How each pixel picks its reflection ray. See <see cref="RayTracedReflectionSampling"/>.
	/// </summary>
	public RayTracedReflectionSampling Sampling { get; set; } = RayTracedReflectionSampling.Mirror;

	/// <summary>
	/// Stochastic sampling only: denoise the resolved reflections by accumulating them over frames, reprojected along
	/// the reflection, then filtering them spatially within each pixel's lobe footprint. Off shows the resolve alone,
	/// for comparison.
	/// </summary>
	public bool Denoise { get; set; } = true;
	public float Bias { get; set; } = 0.03f;
	public float MaxRoughness { get; set; } = 0.8f;
	public float ScreenReuseThickness { get; set; } = 0.2f;

	/// <summary>
	/// Fraction of the screen-reuse depth budget over which reused screen color cross-fades into
	/// freshly shaded hit material, in 0..1. Zero restores a hard cutoff, which makes the choice
	/// binary per pixel and tends to crawl as the camera moves.
	/// </summary>
	public float ScreenReuseFalloff { get; set; } = 0.5f;
	public float UpsampleSharpness { get; set; } = 16.0f;
	public float Intensity { get; set; } = 1.0f;
}

/// <summary>
/// Per-axis resolution used for hardware reflection rays. Half traces one quarter as many rays;
/// quarter traces one sixteenth as many. The result is reconstructed against full-resolution
/// depth and normals before deferred lighting consumes it.
/// </summary>
public enum RayTracedReflectionResolution
{
	// Full is zero so serialized settings that predate this property retain their original behavior.
	// Reduced-resolution tracing is an explicit quality/performance choice.
	Full = 0,
	Half = 1,
	Quarter = 2
}

/// <summary>
/// How a ray traced reflection picks its ray direction.
/// </summary>
public enum RayTracedReflectionSampling
{
	/// <summary>
	/// One ray in the mirror direction, with glossiness approximated by blurring the reflected image by the GGX
	/// lobe's footprint. Deterministic and cheap; the default.
	/// </summary>
	Mirror = 0,

	/// <summary>
	/// One ray per pixel drawn from the GGX lobe, resolved by reusing neighbouring pixels' rays weighted by each
	/// pixel's own BRDF. Gives correct glossy reflections, including streaks at grazing angles and contact
	/// hardening, at the cost of more divergent rays and a resolve pass. Meant for GPUs with ray tracing headroom,
	/// at Full or Half resolution: a Quarter trace leaves the resolve too few rays.
	/// </summary>
	Stochastic = 1
}

/// <summary>Surface filtering for directional shadow maps.</summary>
public enum ShadowMapFilter
{
	/// <summary>Fixed 5×5 percentage-closer filtering.</summary>
	Pcf = 0,

	/// <summary>Contact-hardening shadows based on the directional light's angular diameter.</summary>
	Pcss = 1
}

public struct ShadowMapConfig
{
	public ShadowMapConfig()
	{
	}

	public bool Enabled { get; set; } = true;
	/// <summary>Use PCF by default or select PCSS to vary softness with <see cref="Light.AngularDiameter"/>.</summary>
	public ShadowMapFilter Filter { get; set; } = ShadowMapFilter.Pcf;
	public int CascadeCount { get; set; } = ShadowMapPass.MaxCascadeCount;
	public bool TightCasterCulling { get; set; } = true;
	/// <summary>Use lossless shadow indices generated during asset import; UV and skinning seams are retained when required.</summary>
	public bool WeldShadowVertices { get; set; } = true;
	public int CascadeResolution { get; set; } = ShadowMapPass.DefaultCascadeResolution;
	public float CascadeBlendDistance { get; set; } = ShadowMapPass.DefaultCascadeBlendDistance;
	public float MaxDistance { get; set; } = ShadowMapPass.DefaultMaxShadowDistance;
	public float DepthBias { get; set; } = ShadowMapPass.DefaultDepthBias;
}

/// <summary>
/// Sun shadows traced through the depth buffer. Near the camera they add the small shadows that shadow maps leave out,
/// such as those between blades of grass. Beyond <see cref="ShadowMapConfig.MaxDistance"/> they replace the shadow maps,
/// so distant trees keep their shadows. Where both find a shadow the darker one counts. They need
/// <see cref="ShadowMapConfig.Enabled"/>, and only what is on screen casts them.
/// </summary>
public struct ScreenSpaceShadowConfig
{
	internal const int MaxStepCount = 64;

	public ScreenSpaceShadowConfig()
	{
	}

	public bool Enabled { get; set; } = false;

	/// <summary>
	/// How dark the shadows are within the range of the shadow maps, from 0 to 1. Below 1 thin foliage lets some light
	/// through.
	/// </summary>
	public float NearStrength { get; set; } = 0.5f;

	/// <summary>
	/// How dark the shadows are beyond the range of the shadow maps, from 0 to 1. At 1 they match the shadow maps.
	/// </summary>
	public float FarStrength { get; set; } = 1.0f;

	/// <summary>
	/// The distance before <see cref="ShadowMapConfig.MaxDistance"/> over which the shadow maps fade out and the
	/// strength goes from <see cref="NearStrength"/> to <see cref="FarStrength"/>.
	/// </summary>
	[Unit("m")]
	public float FadeDistance { get; set; } = 10.0f;

	/// <summary>
	/// The longest shadow, as a fraction of the height of the view. The same setting covers centimetres in nearby grass
	/// and metres on a distant tree.
	/// </summary>
	public float Length { get; set; } = 0.06f;

	/// <summary>
	/// How deep objects are taken to be behind their visible surface, as a fraction of <see cref="Length"/>. Higher
	/// values close gaps in shadows, but let thin objects shadow things far behind them.
	/// </summary>
	public float Thickness { get; set; } = 0.5f;

	/// <summary>Depth samples along each ray, up to 64. More find thinner objects and cost more.</summary>
	public int StepCount { get; set; } = 16;
}

public enum DiffuseGlobalIlluminationMode
{
	None,
	RayTracedDdgi
}

/// <summary>
/// Per-axis texels each probe gets in the DDGI visibility atlas, which stores the depth moments that keep light
/// from leaking through walls. Half stores 8x8 per probe instead of 16x16: a quarter of the memory and of the
/// integration work, with coarser occlusion. It holds up to 64 rays per probe, so more rays than that are not
/// used for visibility.
/// </summary>
public enum DdgiVisibilityResolution
{
	// Full is zero so serialized settings that predate this property keep their original behavior.
	Full = 0,
	Half = 1
}

public struct DdgiProbeCounts
{
	public DdgiProbeCounts()
	{
	}

	public int X { get; set; } = 16;
	public int Y { get; set; } = 8;
	public int Z { get; set; } = 16;
}

/// <summary>
/// Per-axis resolution of the DDGI final gather rays. Half traces one quarter as many rays; quarter traces one
/// sixteenth as many. The result is reconstructed against full-resolution depth and normals.
/// </summary>
public enum DdgiFinalGatherResolution
{
	Full = 0,
	Half = 1,
	Quarter = 2
}

/// <summary>
/// Higher quality DDGI shading. Instead of interpolating probes at the visible surface, each pixel traces its first
/// diffuse bounce and samples the probes where that ray lands. Visibility at the shading point is then exact, which
/// removes most light bleeding through walls and adds contact detail the probe grid is too coarse to hold. Specular
/// still samples the probes directly. One ray per pixel is noisy, so the result is denoised with SVGF.
/// </summary>
public struct DdgiFinalGatherSettings
{
	public DdgiFinalGatherSettings()
	{
	}

	public bool Enabled { get; set; } = false;
	public DdgiFinalGatherResolution Resolution { get; set; } = DdgiFinalGatherResolution.Half;

	/// <summary>
	/// World-space length of the gather rays. A ray that reaches it without hitting anything takes the sky's light,
	/// dimmed by how much of the sky the probes at its end point see. Covering the range where probe interpolation
	/// leaks is enough to remove bleeding, but longer rays reach more emissive surfaces directly, which the probes
	/// resolve poorly.
	/// </summary>
	public float MaxRayDistance { get; set; } = 12.0f;

	/// <summary>
	/// Minimum offset of a gather ray's origin from the surface. The trace already pushes the origin off by at
	/// least a pixel's footprint, so this only matters close to the camera.
	/// </summary>
	public float Bias { get; set; } = 0.001f;

	/// <summary>
	/// Luminance ceiling for the emissive and probe light a single gather sample brings back, in the gather's
	/// irradiance / PI units. Rare rays that hit a small emissive surface otherwise flash as isolated bright pixels.
	/// Sky light and sunlight that bounces off the hit are not clamped, so the value does not depend on how bright
	/// they are. Zero disables the clamp.
	/// </summary>
	public float FireflyClamp { get; set; } = 0.15f;

	/// <summary>
	/// Spatiotemporal variance-guided filtering (SVGF) of the gather at its trace resolution. Off shows the raw
	/// one-sample trace, which is only useful for debugging.
	/// </summary>
	public bool Denoise { get; set; } = true;

	/// <summary>
	/// Weight of this frame's sample in the temporal moving average. Lower is smoother and slower to follow
	/// lighting changes. The SVGF paper uses 0.2, which averages too few frames for one sample per pixel to resolve
	/// small emissive surfaces. The temporal pass keeps at most 64 frames of history, so values below about 0.016
	/// behave as 0.016.
	/// </summary>
	public float TemporalAlpha { get; set; } = 0.02f;

	/// <summary>
	/// Levels of the a-trous wavelet filter, each doubling its reach and each costing a full pass over the trace.
	/// Four covers 33x33 trace pixels, which at the default half-resolution trace is already 66 screen pixels; the
	/// SVGF paper's five levels are for a full-resolution signal with a much shorter temporal average than this one.
	/// </summary>
	public int FilterIterations { get; set; } = 4;
	public float UpsampleSharpness { get; set; } = 16.0f;
}

public struct DiffuseGlobalIlluminationConfig
{
	public DiffuseGlobalIlluminationConfig()
	{
	}

	public bool Enabled { get; set; } = false;
	public DiffuseGlobalIlluminationMode Mode { get; set; } = DiffuseGlobalIlluminationMode.RayTracedDdgi;
	public Vector3 Origin { get; set; } = Vector3.Zero;
	public DdgiProbeCounts ProbeCounts { get; set; } = new();
	public float ProbeSpacing { get; set; } = 2.0f;
	public int RaysPerProbe { get; set; } = 64;
	public DdgiVisibilityResolution VisibilityResolution { get; set; } = DdgiVisibilityResolution.Full;
	public int ProbeUpdateFrames { get; set; } = 8;

	/// <summary>
	/// How far a probe looks for surfaces around it when it moves out of or away from geometry. It does not limit
	/// the light a probe gathers: those rays run until they hit something or leave the scene.
	/// </summary>
	public float MaxRayDistance { get; set; } = 6.0f;
	public float NormalBias { get; set; } = 0.05f;
	public float ViewBias { get; set; } = 0.2f;
	public float HorizontalBlendDistance { get; set; } = 6.0f;
	public float VerticalBlendDistance { get; set; } = 6.0f;
	public float IrradianceTemporalBlendSpeed { get; set; } = 0.08f;
	public float Hysteresis { get; set; } = 0.95f;

	/// <summary>
	/// The share of light that carries over from one bounce to the next, from 0 to 1. At 1 the light is only
	/// reduced by the colour of the surfaces it bounces off, which is physically correct. Lower values darken rooms
	/// that daylight reaches only after several bounces.
	/// </summary>
	public float RecursiveBounceEnergy { get; set; } = DdgiUtilities.DefaultRecursiveBounceEnergy;
	public DdgiFinalGatherSettings FinalGather { get; set; } = new();
	public bool ProbeRelocationEnabled { get; set; } = true;

	/// <summary>
	/// The distance a probe keeps from the closest surface when relocation is on. It is raised to
	/// <see cref="ViewBias"/> plus 15% of <see cref="ProbeSpacing"/> if it is lower, because a probe closer than that
	/// leaves a spot on the wall beside it.
	/// </summary>
	public float ProbeMinFrontfaceDistance { get; set; } = 0.2f;
	public float ProbeBackfaceThreshold { get; set; } = 0.25f;
	public float ProbeMaxRelocationDistanceFactor { get; set; } = 0.45f;
	public bool DebugProbeSpheres { get; set; }
	public float DebugProbeSphereRadius { get; set; } = 0.15f;
	public bool DebugProbeClassificationStats { get; set; }
	public bool DebugFirstProbeRelocationReadback { get; set; }
	public int DebugProbeRelocationReadbackIndex { get; set; }
}

public enum AmbientOcclusionMode
{
	VisibilityBitmask,
	RayTraced
}

public enum AmbientOcclusionResolution
{
	Full,
	Half
}

public struct AmbientOcclusionConfig
{
	public AmbientOcclusionConfig()
	{
	}

	public bool Enabled { get; set; } = true;
	public AmbientOcclusionMode Mode { get; set; } = AmbientOcclusionMode.VisibilityBitmask;
	public AmbientOcclusionResolution Resolution { get; set; } = AmbientOcclusionResolution.Full;
	public VisibilityBitmaskAmbientOcclusionSettings VisibilityBitmaskSettings { get; set; } = new();
	public RayTracedAmbientOcclusionSettings RayTracedSettings { get; set; } = new();
	public float BlurSharpness { get; set; } = 16.0f;
}

public struct VisibilityBitmaskAmbientOcclusionSettings
{
	public VisibilityBitmaskAmbientOcclusionSettings()
	{
	}

	public int SliceCount { get; set; } = 2;
	public int StepCount { get; set; } = 4;
	public float Radius { get; set; } = 0.4f;
	public float Thickness { get; set; } = 0.3f;
	public float Bias { get; set; } = 0.03f;
	public float Strength { get; set; } = 0.6f;
	public float Power { get; set; } = 1.5f;
}

public struct RayTracedAmbientOcclusionSettings
{
	public RayTracedAmbientOcclusionSettings()
	{
	}

	public float Radius { get; set; } = 2.0f;
	public float Bias { get; set; } = 0.03f;
	public float Strength { get; set; } = 1.0f;
}

/// <summary>Tuning for the Motion Vectors scene debug view; has no effect on the rendered image.</summary>
public struct MotionVectorDebugConfig
{
	public MotionVectorDebugConfig()
	{
	}

	/// <summary>Per-frame displacement, in pixels, that maps to a fully saturated colour.</summary>
	public float MaxPixelsPerFrame { get; set; } = 16.0f;
	public bool ShowLegend { get; set; } = true;
	public int LegendRadiusPixels { get; set; } = 48;
}

public struct DecalConfig
{
	public DecalConfig()
	{
	}

	public bool Enabled { get; set; } = true;
	public int MaxProjectorCount { get; set; } = 256;
	public bool DebugProjectorBounds { get; set; }
}

public enum TonemappingMode
{
	Aces = 0,
	AgX = 1,
	KhronosPbrNeutral = 2
}

public struct TonemappingConfig
{
	public TonemappingConfig()
	{
	}

	public TonemappingMode Mode { get; set; } = TonemappingMode.Aces;
}

/// <summary>
/// How bright the image is shown, in stops: each stop doubles the light. Zero shows the scene as lit, which is what
/// WolfEngine's lights are authored for, with a sun of 1 to 4.
/// </summary>
/// <remarks>
/// <para>
/// With <see cref="Automatic"/> off the exposure is <see cref="Compensation"/>. With it on, the renderer meters the
/// scene each frame from a histogram of its brightness and picks the exposure that shows it at mid grey, within
/// <see cref="MinExposure"/> and <see cref="MaxExposure"/>, then adds <see cref="Compensation"/>. The exposure eases
/// toward that over the adaptation times, so walking out of a dungeon into daylight dims over a moment rather than in
/// one frame.
/// </para>
/// <para>Render volumes can override every setting but the metering. See docs/auto-exposure.md.</para>
/// </remarks>
public struct ExposureConfig
{
	/// <summary>The darkest <see cref="MinExposure"/> the meter can reach.</summary>
	public const float MinSupportedExposure = -22.0f;

	/// <summary>The brightest <see cref="MaxExposure"/> the meter can reach.</summary>
	public const float MaxSupportedExposure = 9.75f;

	/// <summary>The longest adaptation time, in seconds.</summary>
	public const float MaxAdaptationTime = 60.0f;

	private float _compensation;
	private float _minExposure = -18.0f;
	private float _maxExposure = 4.0f;
	private float _adaptToBrightTime = 1.0f;
	private float _adaptToDarkTime = 3.0f;
	private float _ignoreDarkest = 0.5f;
	private float _ignoreBrightest = 0.05f;

	public ExposureConfig()
	{
	}

	/// <summary>Adapts the exposure to the scene's brightness each frame. Off shows the scene at <see cref="Compensation"/>.</summary>
	public bool Automatic { get; set; } = false;

	/// <summary>
	/// Stops added to the exposure; positive brightens. With <see cref="Automatic"/> off this is the exposure itself:
	/// zero shows the scene as lit.
	/// </summary>
	public float Compensation
	{
		readonly get => _compensation;
		set => _compensation = float.IsFinite(value) ? Math.Clamp(value, -10.0f, 10.0f) : 0.0f;
	}

	/// <summary>
	/// The darkest automatic exposure, in stops before <see cref="Compensation"/>: -4 darkens a bright scene by at most
	/// four stops. A sunlit scene needs about -1 to -2, and a physical 100,000 lux sun about -15.
	/// </summary>
	[Header("Automatic")]
	public float MinExposure
	{
		readonly get => _minExposure;
		set => _minExposure = float.IsFinite(value) ? Math.Clamp(value, MinSupportedExposure, MaxSupportedExposure) : -18.0f;
	}

	/// <summary>
	/// The brightest automatic exposure, in stops before <see cref="Compensation"/>: 4 brightens a dark scene by at most
	/// four stops. A lower value keeps a night or a dungeon dark instead of brightening it to daylight.
	/// </summary>
	public float MaxExposure
	{
		readonly get => _maxExposure;
		set => _maxExposure = float.IsFinite(value) ? Math.Clamp(value, MinSupportedExposure, MaxSupportedExposure) : 4.0f;
	}

	/// <summary>
	/// Seconds the exposure takes to settle, 95 percent of the way, after the scene gets brighter. Eyes adapt to light
	/// faster than to dark, so this is usually shorter than <see cref="AdaptToDarkTime"/>. Zero adapts at once.
	/// </summary>
	public float AdaptToBrightTime
	{
		readonly get => _adaptToBrightTime;
		set => _adaptToBrightTime = float.IsFinite(value) ? Math.Clamp(value, 0.0f, MaxAdaptationTime) : 1.0f;
	}

	/// <summary>Seconds the exposure takes to settle after the scene gets darker, as <see cref="AdaptToBrightTime"/>.</summary>
	public float AdaptToDarkTime
	{
		readonly get => _adaptToDarkTime;
		set => _adaptToDarkTime = float.IsFinite(value) ? Math.Clamp(value, 0.0f, MaxAdaptationTime) : 3.0f;
	}

	/// <summary>Fraction of the darkest pixels the meter leaves out, from 0 to 0.99, such as shadows and the night sky.</summary>
	[Header("Metering")]
	public float IgnoreDarkest
	{
		readonly get => _ignoreDarkest;
		set => _ignoreDarkest = float.IsFinite(value) ? Math.Clamp(value, 0.0f, 0.99f) : 0.5f;
	}

	/// <summary>
	/// Fraction of the brightest pixels the meter leaves out, from 0 to 0.99, such as the sun or a lamp, so they do not
	/// darken the rest of the frame.
	/// </summary>
	public float IgnoreBrightest
	{
		readonly get => _ignoreBrightest;
		set => _ignoreBrightest = float.IsFinite(value) ? Math.Clamp(value, 0.0f, 0.99f) : 0.05f;
	}
}

/// <summary>
/// Conversions between exposures in stops, the linear multiplier the tonemapper applies and EV100, by the standard
/// photographic definitions: a reflected-light meter calibration of 12.5 and saturation-based exposure. See
/// docs/auto-exposure.md.
/// </summary>
internal static class ExposureMath
{
	/// <summary>log2(100 / 12.5): the EV100 of a scene whose average luminance is one.</summary>
	public const float Ev100AtUnitLuminance = 3.0f;

	/// <summary>The linear exposure that maps a scene metered at <paramref name="ev100"/> to mid grey.</summary>
	public static float Ev100ToExposure(float ev100)
	{
		return 1.0f / (1.2f * MathF.Pow(2.0f, ev100));
	}

	/// <summary>The EV100 at which <see cref="Ev100ToExposure"/> returns <paramref name="exposure"/>.</summary>
	public static float ExposureToEv100(float exposure)
	{
		return -MathF.Log2(1.2f * MathF.Max(exposure, 1e-12f));
	}

	/// <summary>The EV100 whose exposure is <paramref name="stops"/> stops: two to the power of it as a multiplier.</summary>
	public static float StopsToEv100(float stops)
	{
		return -MathF.Log2(1.2f) - stops;
	}

	/// <summary>The exposure in stops of <paramref name="ev100"/>; the inverse of <see cref="StopsToEv100"/>.</summary>
	public static float Ev100ToStops(float ev100)
	{
		return -MathF.Log2(1.2f) - ev100;
	}

	/// <summary>
	/// The rate of the exponential approach that covers 95 percent of a change in <paramref name="seconds"/>; a very
	/// fast rate for zero, which adapts at once.
	/// </summary>
	public static float AdaptationTimeToRate(float seconds)
	{
		return seconds > 1e-3f ? 3.0f / seconds : 3000.0f;
	}

	/// <summary>The EV100 a scene of average luminance <paramref name="luminance"/> meters at.</summary>
	public static float LuminanceToEv100(float luminance)
	{
		return MathF.Log2(MathF.Max(luminance, 1e-12f)) + Ev100AtUnitLuminance;
	}
}

/// <summary>
/// Look applied to the display-referred image after tonemapping. Colour lookup tables are authored against
/// display-encoded sRGB, which is the space the tonemapper's output is sampled in.
/// </summary>
public struct ColorGradingConfig
{
	public ColorGradingConfig()
	{
	}

	/// <summary>3D lookup table imported from a .cube file. Unset disables grading.</summary>
	public AssetRef<ColorLookupTable> LookupTable { get; set; }

	/// <summary>Blend from the ungraded image (0) to the fully graded image (1).</summary>
	public float Contribution { get; set; } = 1.0f;
}

public enum BloomQuality
{
	Low,
	Medium,
	High
}

public struct BloomConfig
{
	public BloomConfig()
	{
	}

	public bool Enabled { get; set; } = true;
	public float Threshold { get; set; } = 1.0f;
	public float SoftKnee { get; set; } = 0.5f;
	public float Intensity { get; set; } = 0.08f;
	public float Scatter { get; set; } = 0.7f;
	public Vector3 Tint { get; set; } = Vector3.One;
	public BloomQuality Quality { get; set; } = BloomQuality.High;
}

public struct TemporalAntiAliasingConfig
{
	public TemporalAntiAliasingConfig()
	{
	}

	public int PhaseCount { get; set; } = 8;
	public float StaticHistoryWeight { get; set; } = 0.95f;
	public float MovingHistoryWeight { get; set; } = 0.65f;
	public float MotionResponsePixels { get; set; } = 8.0f;
	public float DepthRejectionAbsolute { get; set; } = 0.02f;
	public float DepthRejectionRelative { get; set; } = 0.01f;
	public float VarianceClipGamma { get; set; } = 1.0f;

	/// <summary>
	/// Widens the neighbourhood clamp box, scaled by local contrast, for pixels that are
	/// stationary and have converged. Stops a single jitter phase's neighbourhood from
	/// clamping away the supersampled history on high-frequency geometry. 1.0 disables it.
	/// </summary>
	public float StaticClampExpansion { get; set; } = 4.0f;

	/// <summary>
	/// Screen-space motion, in pixels per frame, at which <see cref="StaticClampExpansion"/>
	/// has fully faded back to the tight clamp box.
	/// </summary>
	public float ClampExpansionMotionPixels { get; set; } = 1.0f;

	public float AlphaTestHistoryScale { get; set; } = 0.75f;
	public bool EnableCasSharpen { get; set; } = true;
	public float CasSharpness { get; set; } = 0.35f;
}

/// <summary>
/// Selects the temporal resolve method. TAA tuning and CAS apply only to TAA;
/// the remaining host controls apply only to FSR3.
/// </summary>
public struct AntiAliasingConfig
{
	public AntiAliasingConfig()
	{
	}

	public bool Enabled { get; set; } = true;
	public AntiAliasingMode Mode { get; set; } = AntiAliasingMode.Taa;
	public TemporalAntiAliasingConfig Taa { get; set; } = new();

	[JsonIgnore]
	public bool UsesFsr3 => Enabled && Mode == AntiAliasingMode.Fsr3;

	[JsonIgnore]
	public bool UsesCasSharpening => Enabled && Mode == AntiAliasingMode.Taa && Taa.EnableCasSharpen;

	/// <summary>Runs FSR3's RCAS pass on the temporally reconstructed HDR image.</summary>
	public bool EnableSharpening { get; set; } = false;

	/// <summary>FSR3 dispatch sharpness in 0..1. Zero is the mildest RCAS setting.</summary>
	public float Sharpness { get; set; } = 0.2f;

	/// <summary>
	/// Scales coverage-aware reactivity for surviving alpha-tested samples. Zero, the default, lets FSR3
	/// treat them as ordinary opaque pixels; one marks fractional coverage reactive.
	/// </summary>
	/// <remarks>
	/// Leave this at zero unless a material's cutout changes in a way motion vectors cannot describe,
	/// such as a dissolve or a scrolling alpha texture. Which texels pass the alpha test changes with the
	/// jitter phase, and accumulating those phases is what anti-aliases a cutout edge. Marking the edge
	/// reactive makes FSR3 show each frame's own clip result instead, so the edge steps every frame,
	/// most visibly against a bright sky.
	/// </remarks>
	public float AlphaTestReactiveScale { get; set; } = 0.0f;

	/// <summary>Scales the transparent-forward composition mask supplied to FSR3.</summary>
	public float TransparencyAndCompositionMaskScale { get; set; } = 1.0f;
}

public enum AntiAliasingMode
{
	Taa,
	Fsr3
}
