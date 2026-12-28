using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Rendering.Shaders;

internal readonly record struct ShaderProgramId
{
	private const string EngineNamespace = "engine://shaders/";
	private const string AssetNamespace = "asset://shaders/";

	public ShaderProgramId(string value)
	{
		if (string.IsNullOrWhiteSpace(value) ||
		    (value.StartsWith(EngineNamespace, StringComparison.Ordinal) == false &&
		     value.StartsWith(AssetNamespace, StringComparison.Ordinal) == false))
		{
			throw new ArgumentException(
				$"Shader IDs must use the '{EngineNamespace}' or '{AssetNamespace}' namespace.", nameof(value));
		}

		Value = value;
	}

	/// <summary>Identifies a compute shader asset. Its kernels are compiled at import, never through the catalog.</summary>
	public static ShaderProgramId ForAsset(Guid assetId) => new($"{AssetNamespace}{assetId:D}");

	public string Value { get; }

	public override string ToString() => Value;
}

internal sealed record EngineShaderProgramDescriptor(ShaderProgramId Id, string RelativeSourcePath);

internal static class EngineShaderPrograms
{
	public static readonly ShaderProgramId GBuffer = Id("gbuffer");
	public static readonly ShaderProgramId DeferredLighting = Id("deferred-lighting");
	public static readonly ShaderProgramId ClusteredLighting = Id("clustered-lighting");
	public static readonly ShaderProgramId ImGui = Id("imgui");
	public static readonly ShaderProgramId AtmosphereTransmittanceLut = Id("atmosphere-transmittance-lut");
	public static readonly ShaderProgramId AtmosphereMultipleScatteringLut = Id("atmosphere-multiple-scattering-lut");
	public static readonly ShaderProgramId AtmosphereSkyViewLut = Id("atmosphere-sky-view-lut");
	public static readonly ShaderProgramId AtmosphereAerialPerspective = Id("atmosphere-aerial-perspective");
	public static readonly ShaderProgramId AtmosphereEnvironment = Id("atmosphere-environment");
	public static readonly ShaderProgramId CloudNoise = Id("cloud-noise");
	public static readonly ShaderProgramId Clouds = Id("clouds");
	public static readonly ShaderProgramId GradientSky = Id("gradient-sky");
	public static readonly ShaderProgramId IblBrdfLut = Id("ibl-brdf-lut");
	public static readonly ShaderProgramId IblIrradiance = Id("ibl-irradiance");
	public static readonly ShaderProgramId IblPrefilter = Id("ibl-prefilter");
	public static readonly ShaderProgramId GpuDrawCull = Id("gpu-draw-cull");
	public static readonly ShaderProgramId GpuDrawCompact = Id("gpu-draw-compact");
	public static readonly ShaderProgramId FoliageCull = Id("foliage-cull");
	public static readonly ShaderProgramId FoliageDetailGenerate = Id("foliage-detail-generate");
	public static readonly ShaderProgramId TransparentForward = Id("transparent-forward");
	public static readonly ShaderProgramId WaterScreen = Id("water-screen");
	public static readonly ShaderProgramId ShadowMap = Id("shadow-map");
	public static readonly ShaderProgramId ImpostorGBuffer = Id("impostor-gbuffer");
	public static readonly ShaderProgramId ImpostorShadow = Id("impostor-shadow");
	public static readonly ShaderProgramId AmbientOcclusionVbao = Id("ao-vbao");
	public static readonly ShaderProgramId AmbientOcclusionRayTraced = Id("ao-rtao");
	public static readonly ShaderProgramId ScreenSpaceShadows = Id("screen-space-shadows");
	public static readonly ShaderProgramId ReflectionsScreenSpace = Id("reflections-ssr");
	public static readonly ShaderProgramId ReflectionsRayTraced = Id("reflections-rt");
	public static readonly ShaderProgramId ReflectionsUpsample = Id("reflections-upsample");
	public static readonly ShaderProgramId ReflectionsResolve = Id("reflections-resolve");
	public static readonly ShaderProgramId ReflectionsTemporal = Id("reflections-temporal");
	public static readonly ShaderProgramId ReflectionsFilter = Id("reflections-filter");
	public static readonly ShaderProgramId DdgiClassify = Id("ddgi-classify");
	public static readonly ShaderProgramId DdgiTrace = Id("ddgi-trace");
	public static readonly ShaderProgramId DdgiRelocate = Id("ddgi-relocate");
	public static readonly ShaderProgramId DdgiIrradianceIntegrate = Id("ddgi-irradiance-integrate");
	public static readonly ShaderProgramId DdgiIntegrate = Id("ddgi-integrate");
	public static readonly ShaderProgramId DdgiProbePack = Id("ddgi-probe-pack");
	public static readonly ShaderProgramId DdgiFinalGather = Id("ddgi-final-gather");
	public static readonly ShaderProgramId DdgiFinalGatherSvgf = Id("ddgi-final-gather-svgf");
	public static readonly ShaderProgramId PathTracedReference = Id("path-traced-reference");
	public static readonly ShaderProgramId AmbientOcclusionBlur = Id("ao-blur");
	public static readonly ShaderProgramId AmbientOcclusionUpsample = Id("ao-upsample");
	public static readonly ShaderProgramId TaaResolve = Id("taa-resolve");
	public static readonly ShaderProgramId TaaHistoryStore = Id("taa-history-store");
	public static readonly ShaderProgramId Fsr3Rcas = Id("fsr3-rcas");
	public static readonly ShaderProgramId Fsr3PrepareInputs = Id("fsr3-prepare-inputs");
	public static readonly ShaderProgramId Fsr3LumaPyramid = Id("fsr3-luma-pyramid");
	public static readonly ShaderProgramId Fsr3ShadingChangePyramid = Id("fsr3-shading-change-pyramid");
	public static readonly ShaderProgramId Fsr3ShadingChange = Id("fsr3-shading-change");
	public static readonly ShaderProgramId Fsr3PrepareReactivity = Id("fsr3-prepare-reactivity");
	public static readonly ShaderProgramId Fsr3DebugView = Id("fsr3-debug-view");
	public static readonly ShaderProgramId Fsr3LumaInstability = Id("fsr3-luma-instability");
	public static readonly ShaderProgramId Fsr3Accumulate = Id("fsr3-accumulate");
	public static readonly ShaderProgramId Fsr3Clear = Id("fsr3-clear");
	public static readonly ShaderProgramId Tonemapping = Id("tonemapping");
	public static readonly ShaderProgramId AutoExposure = Id("auto-exposure");
	public static readonly ShaderProgramId Bloom = Id("bloom");
	public static readonly ShaderProgramId ColorPyramid = Id("color-pyramid");
	public static readonly ShaderProgramId CasSharpen = Id("cas-sharpen");
	public static readonly ShaderProgramId CopyToFinal = Id("copy-to-final");
	public static readonly ShaderProgramId MotionVectorDebug = Id("motion-vector-debug");
	public static readonly ShaderProgramId Bc1Compress = Id("bc1-compress");
	public static readonly ShaderProgramId Bc4Compress = Id("bc4-compress");
	public static readonly ShaderProgramId Bc3Stitch = Id("bc3-stitch");
	public static readonly ShaderProgramId Bc5Stitch = Id("bc5-stitch");
	public static readonly ShaderProgramId Bc6hCompress = Id("bc6h-compress");
	public static readonly ShaderProgramId TextureSampleProbe = Id("texture-sample-probe");
	public static readonly ShaderProgramId TerrainSharedGBuffer = Id("terrain-shared-gbuffer");
	public static readonly ShaderProgramId DebugPrimitiveForward = Id("debug-primitive-forward");
	public static readonly ShaderProgramId DebugPrimitiveGBuffer = Id("debug-primitive-gbuffer");
	public static readonly ShaderProgramId GpuDrawInstanceUpdate = Id("gpu-draw-instance-update");
	public static readonly ShaderProgramId GpuDrawMaterialUpdate = Id("gpu-draw-material-update");
	public static readonly ShaderProgramId GpuDrawMeshUpdate = Id("gpu-draw-mesh-update");
	public static readonly ShaderProgramId GpuDrawTerrainLayerUpdate = Id("gpu-draw-terrain-layer-update");
	public static readonly ShaderProgramId GpuDrawTerrainMaterialUpdate = Id("gpu-draw-terrain-material-update");
	public static readonly ShaderProgramId TerrainRayTracingVertexUpdate = Id("terrain-rt-vertex-update");
	public static readonly ShaderProgramId TerrainNormalMap = Id("terrain-normal-map");
	public static readonly ShaderProgramId Skinning = Id("skinning");
	public static readonly ShaderProgramId ScreenSpaceDecal = Id("screen-space-decal");
	public static readonly ShaderProgramId SelectionOutline = Id("selection-outline");
	public static readonly ShaderProgramId GBufferDecalSeed = Id("gbuffer-decal-seed");
	public static readonly ShaderProgramId VfxSimulate = Id("vfx-simulate");
	public static readonly ShaderProgramId VfxSprite = Id("vfx-sprite");
	public static readonly ShaderProgramId VfxRibbon = Id("vfx-ribbon");
	public static readonly ShaderProgramId SplashScreen = Id("splash-screen");
	public static readonly ShaderProgramId VolumetricFog = Id("volumetric-fog");

	private static ShaderProgramId Id(string name) => new($"engine://shaders/{name}");
}

internal sealed class EngineShaderCatalog
{
	public const int Version = 1;

	private readonly Dictionary<ShaderProgramId, EngineShaderProgramDescriptor> _byId;
	private readonly Dictionary<string, EngineShaderProgramDescriptor> _bySourcePath;

	public EngineShaderCatalog()
	{
		var descriptors = new[]
		{
			D(EngineShaderPrograms.GBuffer, "Geometry/gbuffer.slang"),
			D(EngineShaderPrograms.DeferredLighting, "Lighting/deferred_lighting.compute.slang"),
			D(EngineShaderPrograms.ClusteredLighting, "Lighting/clustered_lighting.compute.slang"),
			D(EngineShaderPrograms.ImGui, "Ui/imgui.slang"),
			D(EngineShaderPrograms.AtmosphereTransmittanceLut, "Atmosphere/atmosphere_transmittance_lut.compute.slang"),
			D(EngineShaderPrograms.AtmosphereMultipleScatteringLut, "Atmosphere/atmosphere_multiple_scattering_lut.compute.slang"),
			D(EngineShaderPrograms.AtmosphereSkyViewLut, "Atmosphere/atmosphere_sky_view_lut.compute.slang"),
			D(EngineShaderPrograms.AtmosphereAerialPerspective, "Atmosphere/atmosphere_aerial_perspective.compute.slang"),
			D(EngineShaderPrograms.AtmosphereEnvironment, "Atmosphere/atmosphere_environment.compute.slang"),
			D(EngineShaderPrograms.CloudNoise, "Clouds/cloud_noise.compute.slang"),
			D(EngineShaderPrograms.Clouds, "Clouds/clouds.compute.slang"),
			D(EngineShaderPrograms.GradientSky, "Ibl/gradient_sky.compute.slang"),
			D(EngineShaderPrograms.IblBrdfLut, "Ibl/ibl_brdf_lut.compute.slang"),
			D(EngineShaderPrograms.IblIrradiance, "Ibl/ibl_irradiance.compute.slang"),
			D(EngineShaderPrograms.IblPrefilter, "Ibl/ibl_prefilter.compute.slang"),
			D(EngineShaderPrograms.GpuDrawCull, "GpuDraw/gpu_draw_cull.compute.slang"),
			D(EngineShaderPrograms.GpuDrawCompact, "GpuDraw/gpu_draw_compact.compute.slang"),
			D(EngineShaderPrograms.FoliageCull, "GpuDraw/foliage_cull.compute.slang"),
			D(EngineShaderPrograms.FoliageDetailGenerate, "GpuDraw/foliage_detail_generate.compute.slang"),
			D(EngineShaderPrograms.TransparentForward, "Geometry/transparent_forward.slang"),
			D(EngineShaderPrograms.WaterScreen, "Water/water_screen.compute.slang"),
			D(EngineShaderPrograms.ShadowMap, "Geometry/shadow_map.slang"),
			D(EngineShaderPrograms.ImpostorGBuffer, "Geometry/impostor_gbuffer.slang"),
			D(EngineShaderPrograms.ImpostorShadow, "Geometry/impostor_shadow.slang"),
			D(EngineShaderPrograms.AmbientOcclusionVbao, "AmbientOcclusion/ao_vbao.compute.slang"),
			D(EngineShaderPrograms.AmbientOcclusionRayTraced, "AmbientOcclusion/ao_rtao.compute.slang"),
			D(EngineShaderPrograms.ScreenSpaceShadows, "ScreenSpaceShadows/screen_space_shadows.compute.slang"),
			D(EngineShaderPrograms.ReflectionsScreenSpace, "Reflections/reflections_ssr.compute.slang"),
			D(EngineShaderPrograms.ReflectionsRayTraced, "Reflections/reflections_rt.compute.slang"),
			D(EngineShaderPrograms.ReflectionsUpsample, "Reflections/reflections_upsample.compute.slang"),
			D(EngineShaderPrograms.ReflectionsResolve, "Reflections/reflections_resolve.compute.slang"),
			D(EngineShaderPrograms.ReflectionsTemporal, "Reflections/reflections_temporal.compute.slang"),
			D(EngineShaderPrograms.ReflectionsFilter, "Reflections/reflections_filter.compute.slang"),
			D(EngineShaderPrograms.DdgiClassify, "Ddgi/ddgi_classify.compute.slang"),
			D(EngineShaderPrograms.DdgiTrace, "Ddgi/ddgi_trace.compute.slang"),
			D(EngineShaderPrograms.DdgiRelocate, "Ddgi/ddgi_relocate.compute.slang"),
			D(EngineShaderPrograms.DdgiIrradianceIntegrate, "Ddgi/ddgi_irradiance_integrate.compute.slang"),
			D(EngineShaderPrograms.DdgiIntegrate, "Ddgi/ddgi_integrate.compute.slang"),
			D(EngineShaderPrograms.DdgiProbePack, "Ddgi/ddgi_probe_pack.compute.slang"),
			D(EngineShaderPrograms.DdgiFinalGather, "Ddgi/ddgi_final_gather.compute.slang"),
			D(EngineShaderPrograms.DdgiFinalGatherSvgf, "Ddgi/ddgi_final_gather_svgf.compute.slang"),
			D(EngineShaderPrograms.PathTracedReference, "Ddgi/path_traced_reference.compute.slang"),
			D(EngineShaderPrograms.AmbientOcclusionBlur, "AmbientOcclusion/ao_blur.compute.slang"),
			D(EngineShaderPrograms.AmbientOcclusionUpsample, "AmbientOcclusion/ao_upsample.compute.slang"),
			D(EngineShaderPrograms.TaaResolve, "Taa/taa_resolve.compute.slang"),
			D(EngineShaderPrograms.TaaHistoryStore, "Taa/taa_history_store.compute.slang"),
			D(EngineShaderPrograms.Fsr3Rcas, "ThirdParty/Fsr3/fsr3_rcas.compute.slang"),
			D(EngineShaderPrograms.Fsr3PrepareInputs, "ThirdParty/Fsr3/fsr3_prepare_inputs.compute.slang"),
			D(EngineShaderPrograms.Fsr3LumaPyramid, "ThirdParty/Fsr3/fsr3_luma_pyramid.compute.slang"),
			D(EngineShaderPrograms.Fsr3ShadingChangePyramid, "ThirdParty/Fsr3/fsr3_shading_change_pyramid.compute.slang"),
			D(EngineShaderPrograms.Fsr3ShadingChange, "ThirdParty/Fsr3/fsr3_shading_change.compute.slang"),
			D(EngineShaderPrograms.Fsr3PrepareReactivity, "ThirdParty/Fsr3/fsr3_prepare_reactivity.compute.slang"),
			D(EngineShaderPrograms.Fsr3DebugView, "ThirdParty/Fsr3/fsr3_debug_view.compute.slang"),
			D(EngineShaderPrograms.Fsr3LumaInstability, "ThirdParty/Fsr3/fsr3_luma_instability.compute.slang"),
			D(EngineShaderPrograms.Fsr3Accumulate, "ThirdParty/Fsr3/fsr3_accumulate.compute.slang"),
			D(EngineShaderPrograms.Fsr3Clear, "ThirdParty/Fsr3/fsr3_clear.compute.slang"),
			D(EngineShaderPrograms.Tonemapping, "PostProcess/tonemapping.compute.slang"),
			D(EngineShaderPrograms.AutoExposure, "PostProcess/auto_exposure.compute.slang"),
			D(EngineShaderPrograms.Bloom, "PostProcess/bloom.compute.slang"),
			D(EngineShaderPrograms.ColorPyramid, "PostProcess/color_pyramid.compute.slang"),
			D(EngineShaderPrograms.CasSharpen, "ThirdParty/FfxCas/cas_sharpen.compute.slang"),
			D(EngineShaderPrograms.CopyToFinal, "PostProcess/copy_to_final.compute.slang"),
			D(EngineShaderPrograms.MotionVectorDebug, "PostProcess/motion_vector_debug.compute.slang"),
			D(EngineShaderPrograms.Bc1Compress, "ThirdParty/Betsy/bc1_compress.compute.slang"),
			D(EngineShaderPrograms.Bc4Compress, "ThirdParty/Betsy/bc4_compress.compute.slang"),
			D(EngineShaderPrograms.Bc3Stitch, "ThirdParty/Betsy/bc3_stitch.compute.slang"),
			D(EngineShaderPrograms.Bc5Stitch, "ThirdParty/Betsy/bc5_stitch.compute.slang"),
			D(EngineShaderPrograms.Bc6hCompress, "ThirdParty/Betsy/bc6h_compress.compute.slang"),
			D(EngineShaderPrograms.TextureSampleProbe, "Tools/texture_sample_probe.compute.slang"),
			D(EngineShaderPrograms.TerrainSharedGBuffer, "Terrain/terrain_shared_gbuffer.slang"),
			D(EngineShaderPrograms.DebugPrimitiveForward, "Geometry/debug_primitive_forward.slang"),
			D(EngineShaderPrograms.DebugPrimitiveGBuffer, "Geometry/debug_primitive_gbuffer.slang"),
			D(EngineShaderPrograms.GpuDrawInstanceUpdate, "GpuDraw/gpu_draw_instance_update.compute.slang"),
			D(EngineShaderPrograms.GpuDrawMaterialUpdate, "GpuDraw/gpu_draw_material_update.compute.slang"),
			D(EngineShaderPrograms.GpuDrawMeshUpdate, "GpuDraw/gpu_draw_mesh_update.compute.slang"),
			D(EngineShaderPrograms.GpuDrawTerrainLayerUpdate, "GpuDraw/gpu_draw_terrain_layer_update.compute.slang"),
			D(EngineShaderPrograms.GpuDrawTerrainMaterialUpdate, "GpuDraw/gpu_draw_terrain_material_update.compute.slang"),
			D(EngineShaderPrograms.TerrainRayTracingVertexUpdate, "Terrain/terrain_rt_vertex_update.compute.slang"),
			D(EngineShaderPrograms.TerrainNormalMap, "Terrain/terrain_normal_map.compute.slang"),
			D(EngineShaderPrograms.Skinning, "Animation/skinning.compute.slang"),
			D(EngineShaderPrograms.ScreenSpaceDecal, "Geometry/screen_space_decal.slang"),
			D(EngineShaderPrograms.SelectionOutline, "Geometry/selection_outline.slang"),
			D(EngineShaderPrograms.GBufferDecalSeed, "Geometry/gbuffer_decal_seed.compute.slang"),
			D(EngineShaderPrograms.VolumetricFog, "VolumetricFog/volumetric_fog.compute.slang"),
			D(EngineShaderPrograms.VfxSimulate, "Vfx/vfx_simulate.compute.slang"),
			D(EngineShaderPrograms.VfxSprite, "Vfx/vfx_sprite.slang"),
			D(EngineShaderPrograms.VfxRibbon, "Vfx/vfx_ribbon.slang"),
			D(EngineShaderPrograms.SplashScreen, "Splash/splash_screen.slang")
		};

		_byId = new();
		_bySourcePath = new(StringComparer.OrdinalIgnoreCase);
		foreach (var descriptor in descriptors)
		{
			if (_byId.TryAdd(descriptor.Id, descriptor) == false)
				throw new InvalidOperationException($"Duplicate engine shader ID '{descriptor.Id}'.");
			if (_bySourcePath.TryAdd(NormalizePath(descriptor.RelativeSourcePath), descriptor) == false)
				throw new InvalidOperationException($"Duplicate engine shader source '{descriptor.RelativeSourcePath}'.");
		}
	}

	public IReadOnlyCollection<EngineShaderProgramDescriptor> Programs => _byId.Values;

	public EngineShaderProgramDescriptor Get(ShaderProgramId id) =>
		_byId.TryGetValue(id, out var descriptor)
			? descriptor
			: throw new KeyNotFoundException($"Engine shader program '{id}' is not declared in the catalog.");

	public void ValidateRequest(ShaderRequest request)
	{
		Get(request.ProgramId);
		if (request.Kind == ShaderRequestKind.Graphics)
		{
			if (IsGraphicsProgram(request.ProgramId) == false ||
			    IsDeclaredGraphicsEntryPointCombination(request) == false)
				throw new InvalidOperationException($"Shader request '{request}' is not a declared graphics entry-point combination.");
		}
		else if (GetComputeEntryPoints(request.ProgramId).Contains(request.ComputeEntryPoint!, StringComparer.Ordinal) == false)
		{
			throw new InvalidOperationException($"Compute entry point '{request.ComputeEntryPoint}' is not declared for '{request.ProgramId}'.");
		}

		foreach (var define in request.GetDefines())
		{
			var legal = define == "WOLF_GBUFFER_SKINNED" && request.ProgramId == EngineShaderPrograms.GBuffer ||
                            define == "WOLF_ALPHA_CLIP" && SupportsAlphaClip(request.ProgramId) ||
			            define == "WOLF_GPU_DRAW_DIAGNOSTICS" && request.ProgramId == EngineShaderPrograms.GpuDrawCull ||
			            define == "WOLF_WATER" && request.ProgramId == EngineShaderPrograms.TransparentForward ||
			            define == "WOLF_REFLECTION_PREPASS" && request.ProgramId == EngineShaderPrograms.TransparentForward ||
			            define == DdgiUtilities.GetVisibilityIntegrateDefine(DdgiUtilities.HalfVisibilityTileInteriorSize) &&
			            request.ProgramId == EngineShaderPrograms.DdgiIntegrate ||
			            define == GpuDrawPass.GlintsDefine && SupportsGlints(request.ProgramId) ||
			            define == ClearCoatKernel.WithoutClearCoatDefine && ClearCoatKernel.IsUsedBy(request.ProgramId) ||
			            request.ProgramId == EngineShaderPrograms.ShadowMap &&
			            (define == "WOLF_SHADOW_TERRAIN" || define == "WOLF_SHADOW_CASCADE_INDEX=0" ||
			             define == "WOLF_SHADOW_CASCADE_INDEX=1" || define == "WOLF_SHADOW_CASCADE_INDEX=2") ||
			            request.ProgramId == EngineShaderPrograms.ImpostorShadow &&
			            (define == "WOLF_SHADOW_CASCADE_INDEX=0" ||
			             define == "WOLF_SHADOW_CASCADE_INDEX=1" ||
			             define == "WOLF_SHADOW_CASCADE_INDEX=2");
			if (legal == false)
				throw new InvalidOperationException($"Define variant '{define}' is not declared for '{request.ProgramId}'.");
		}
	}

	public ShaderProgramId GetIdBySourcePath(string relativeSourcePath) =>
		_bySourcePath.TryGetValue(NormalizePath(relativeSourcePath), out var descriptor)
			? descriptor.Id
			: throw new KeyNotFoundException($"Engine shader source '{relativeSourcePath}' is not declared in the catalog.");

	public void ValidateSourceTree(string shaderSourceRoot)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(shaderSourceRoot);
		foreach (var descriptor in _byId.Values)
		{
			var fullPath = Path.GetFullPath(Path.Combine(shaderSourceRoot, descriptor.RelativeSourcePath));
			if (fullPath.StartsWith(Path.GetFullPath(shaderSourceRoot), StringComparison.Ordinal) == false || File.Exists(fullPath) == false)
				throw new FileNotFoundException($"Catalogued shader source '{descriptor.RelativeSourcePath}' was not found.", fullPath);
		}
	}

	public IReadOnlyList<ShaderRequest> GetDeclaredRuntimeRequests(GraphicsBackendKind backendKind)
	{
		var requests = new List<ShaderRequest>();
		foreach (var descriptor in _byId.Values.OrderBy(value => value.Id.Value, StringComparer.Ordinal))
		{
			if (descriptor.Id == EngineShaderPrograms.Bc1Compress ||
			    descriptor.Id == EngineShaderPrograms.Bc4Compress || descriptor.Id == EngineShaderPrograms.Bc3Stitch ||
			    descriptor.Id == EngineShaderPrograms.Bc5Stitch || descriptor.Id == EngineShaderPrograms.Bc6hCompress ||
			    descriptor.Id == EngineShaderPrograms.TextureSampleProbe)
				continue;
			if (IsGraphicsProgram(descriptor.Id))
			{
				requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind));
				if (descriptor.Id == EngineShaderPrograms.ImGui && backendKind == GraphicsBackendKind.D3D12)
				{
					requests.Add(ShaderRequest.Graphics(
						descriptor.Id,
						"vertexShader",
						"solidFragmentShader",
						backendKind));
				}
				if (SupportsAlphaClip(descriptor.Id))
					requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind, "WOLF_ALPHA_CLIP"));
				if (SupportsGlints(descriptor.Id))
				{
					requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind, GpuDrawPass.GlintsDefine));
					requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind, "WOLF_ALPHA_CLIP", GpuDrawPass.GlintsDefine));
				}
				if (descriptor.Id == EngineShaderPrograms.TransparentForward)
				{
					requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind, "WOLF_WATER"));
					requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind, "WOLF_REFLECTION_PREPASS"));
					requests.Add(ShaderRequest.Graphics(
						descriptor.Id,
						"vertexShader",
						"fragmentShader",
						backendKind,
						"WOLF_WATER",
						"WOLF_REFLECTION_PREPASS"));
				}
                if (descriptor.Id == EngineShaderPrograms.GBuffer)
                {
                    requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind, "WOLF_GBUFFER_SKINNED"));
                    requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind, "WOLF_GBUFFER_SKINNED", "WOLF_ALPHA_CLIP"));
                    requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind, "WOLF_GBUFFER_SKINNED", GpuDrawPass.GlintsDefine));
                    requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind, "WOLF_GBUFFER_SKINNED", "WOLF_ALPHA_CLIP", GpuDrawPass.GlintsDefine));
                }
				if (descriptor.Id == EngineShaderPrograms.ImpostorShadow)
				{
					for (var cascade = 0; cascade < 3; cascade++)
					{
						requests.Add(ShaderRequest.Graphics(
							descriptor.Id,
							"vertexShader",
							"fragmentShader",
							backendKind,
							$"WOLF_SHADOW_CASCADE_INDEX={cascade}"));
					}
				}

				if (descriptor.Id == EngineShaderPrograms.ShadowMap)
					for (var cascade = 0; cascade < 3; cascade++)
					{
						requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind,
							$"WOLF_SHADOW_CASCADE_INDEX={cascade}"));
						requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind,
							"WOLF_ALPHA_CLIP", $"WOLF_SHADOW_CASCADE_INDEX={cascade}"));
						requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind,
							"WOLF_SHADOW_TERRAIN", $"WOLF_SHADOW_CASCADE_INDEX={cascade}"));
						requests.Add(ShaderRequest.Graphics(descriptor.Id, "vertexShader", "fragmentShader", backendKind,
							"WOLF_ALPHA_CLIP", "WOLF_SHADOW_TERRAIN", $"WOLF_SHADOW_CASCADE_INDEX={cascade}"));
					}
			}
			else
			{
				foreach (var entryPoint in GetComputeEntryPoints(descriptor.Id))
				{
					requests.Add(ShaderRequest.Compute(descriptor.Id, entryPoint, backendKind));
					if (descriptor.Id == EngineShaderPrograms.GpuDrawCull)
					{
						requests.Add(ShaderRequest.Compute(
							descriptor.Id,
							entryPoint,
							backendKind,
							"WOLF_GPU_DRAW_DIAGNOSTICS"));
					}

					if (ClearCoatKernel.IsUsedBy(descriptor.Id))
					{
						requests.Add(ShaderRequest.Compute(
							descriptor.Id,
							entryPoint,
							backendKind,
							ClearCoatKernel.WithoutClearCoatDefine));
					}

					if (descriptor.Id == EngineShaderPrograms.DdgiIntegrate)
					{
						requests.Add(ShaderRequest.Compute(
							descriptor.Id,
							entryPoint,
							backendKind,
							DdgiUtilities.GetVisibilityIntegrateDefine(DdgiUtilities.HalfVisibilityTileInteriorSize)!));
					}
				}
			}
		}
		return requests;
	}

	private static EngineShaderProgramDescriptor D(ShaderProgramId id, string source) => new(id, source);
	private static string NormalizePath(string value) => value.Replace('\\', '/').TrimStart('/');

	private static bool IsGraphicsProgram(ShaderProgramId id) =>
		id == EngineShaderPrograms.GBuffer || id == EngineShaderPrograms.ImGui ||
		id == EngineShaderPrograms.TransparentForward || id == EngineShaderPrograms.ShadowMap ||
		id == EngineShaderPrograms.TerrainSharedGBuffer || id == EngineShaderPrograms.DebugPrimitiveForward ||
		id == EngineShaderPrograms.DebugPrimitiveGBuffer || id == EngineShaderPrograms.ScreenSpaceDecal ||
		id == EngineShaderPrograms.SelectionOutline || id == EngineShaderPrograms.VfxSprite ||
		id == EngineShaderPrograms.VfxRibbon || id == EngineShaderPrograms.SplashScreen ||
		id == EngineShaderPrograms.ImpostorGBuffer || id == EngineShaderPrograms.ImpostorShadow;

	private static bool IsDeclaredGraphicsEntryPointCombination(ShaderRequest request) =>
		request.VertexEntryPoint == "vertexShader" &&
		(request.PixelEntryPoint == "fragmentShader" ||
		 request.ProgramId == EngineShaderPrograms.ImGui &&
		 request.BackendKind == GraphicsBackendKind.D3D12 &&
		 request.PixelEntryPoint == "solidFragmentShader");

	// The terrain g-buffer's alpha clip cuts holes; see docs/terrain.md.
	private static bool SupportsAlphaClip(ShaderProgramId id) =>
		id == EngineShaderPrograms.GBuffer ||
		id == EngineShaderPrograms.ShadowMap ||
		id == EngineShaderPrograms.TerrainSharedGBuffer;

	private static bool SupportsGlints(ShaderProgramId id) =>
		id == EngineShaderPrograms.GBuffer ||
		id == EngineShaderPrograms.TerrainSharedGBuffer;

	private static string[] GetComputeEntryPoints(ShaderProgramId id)
	{
		if (id == EngineShaderPrograms.DeferredLighting) return ["DeferredLightingCS"];
		if (id == EngineShaderPrograms.ClusteredLighting) return ["CSBuildClusters", "CSWriteLightIndices"];
		if (id == EngineShaderPrograms.AtmosphereTransmittanceLut) return ["AtmosphereTransmittanceLutCSMain"];
		if (id == EngineShaderPrograms.AtmosphereMultipleScatteringLut) return ["AtmosphereMultipleScatteringLutCSMain"];
		if (id == EngineShaderPrograms.AtmosphereSkyViewLut) return ["AtmosphereSkyViewLutCSMain"];
		if (id == EngineShaderPrograms.AtmosphereAerialPerspective) return ["AtmosphereAerialPerspectiveCSMain"];
		if (id == EngineShaderPrograms.AtmosphereEnvironment) return ["AtmosphereEnvironmentCSMain"];
		if (id == EngineShaderPrograms.CloudNoise) return ["CloudNoiseShapeCS", "CloudNoiseDetailCS", "CloudNoiseWeatherCS"];
		if (id == EngineShaderPrograms.Clouds)
		{
			return
			[
				"CloudMarchCS",
				"CloudTemporalCS",
				"CloudShadowCS",
				"CloudEnvironmentMarchCS",
				"CloudEnvironmentCompositeCS"
			];
		}
		if (id == EngineShaderPrograms.GradientSky) return ["GradientSkyCSMain"];
		if (id == EngineShaderPrograms.IblBrdfLut) return ["IblBrdfCSMain"];
		if (id == EngineShaderPrograms.IblIrradiance) return ["IblIrradianceCSMain"];
		if (id == EngineShaderPrograms.IblPrefilter) return ["IblPrefilterCSMain"];
		if (id == EngineShaderPrograms.GpuDrawCull) return ["CSPrepareBatchArgs", "CSCull"];
		if (id == EngineShaderPrograms.GpuDrawCompact) return ["CSCompact"];
		if (id == EngineShaderPrograms.FoliageCull) return ["CSCullFoliage"];
		if (id == EngineShaderPrograms.FoliageDetailGenerate) return ["CSGenerateDetail"];
		if (id == EngineShaderPrograms.WaterScreen) return ["CSCopyRefraction", "CSUnderwater"];
		if (id == EngineShaderPrograms.AmbientOcclusionVbao) return ["AmbientOcclusionVisibilityBitmaskCS"];
		if (id == EngineShaderPrograms.AmbientOcclusionRayTraced) return ["AmbientOcclusionRayTracedCS"];
		if (id == EngineShaderPrograms.ScreenSpaceShadows) return ["ScreenSpaceShadowsCS"];
		if (id == EngineShaderPrograms.ReflectionsScreenSpace) return ["ReflectionsScreenSpaceCS"];
		if (id == EngineShaderPrograms.ReflectionsRayTraced) return ["ReflectionsRayTracedCS"];
		if (id == EngineShaderPrograms.ReflectionsUpsample) return ["ReflectionsUpsampleCS"];
		if (id == EngineShaderPrograms.ReflectionsResolve) return ["ReflectionsResolveCS"];
		if (id == EngineShaderPrograms.ReflectionsTemporal) return ["ReflectionsTemporalCS"];
		if (id == EngineShaderPrograms.ReflectionsFilter) return ["ReflectionsFilterCS"];
		if (id == EngineShaderPrograms.DdgiClassify) return ["DdgiProbeActivityClearCS", "DdgiProbeActivityScatterCS", "DdgiProbeClassifyCS"];
		if (id == EngineShaderPrograms.DdgiTrace) return ["DdgiProbeTraceCS", "DdgiRelocationTraceCS"];
		if (id == EngineShaderPrograms.DdgiRelocate) return ["DdgiRelocationSolveCS"];
		if (id == EngineShaderPrograms.DdgiIrradianceIntegrate) return ["DdgiIrradianceIntegrateCS"];
		if (id == EngineShaderPrograms.DdgiIntegrate) return ["DdgiVisibilityIntegrateCS"];
		if (id == EngineShaderPrograms.DdgiProbePack) return ["DdgiProbeSamplePackCS"];
		if (id == EngineShaderPrograms.DdgiFinalGather) return ["DdgiFinalGatherCS"];
		if (id == EngineShaderPrograms.DdgiFinalGatherSvgf) return ["DdgiSvgfTemporalCS", "DdgiSvgfVarianceCS", "DdgiSvgfFilterCS"];
		if (id == EngineShaderPrograms.PathTracedReference) return ["PathTracedReferenceCS"];
		if (id == EngineShaderPrograms.AmbientOcclusionBlur) return ["AmbientOcclusionBlurCS"];
		if (id == EngineShaderPrograms.AmbientOcclusionUpsample) return ["AmbientOcclusionUpsampleCS"];
		if (id == EngineShaderPrograms.TaaResolve) return ["TaaResolveCS"];
		if (id == EngineShaderPrograms.TaaHistoryStore) return ["TaaHistoryStoreCS"];
		if (id == EngineShaderPrograms.Fsr3Rcas) return ["Fsr3RcasCS"];
		if (id == EngineShaderPrograms.Fsr3PrepareInputs) return ["Fsr3PrepareInputsCS"];
		if (id == EngineShaderPrograms.Fsr3LumaPyramid) return ["Fsr3LumaPyramidCS"];
		if (id == EngineShaderPrograms.Fsr3ShadingChangePyramid) return ["Fsr3ShadingChangePyramidCS"];
		if (id == EngineShaderPrograms.Fsr3ShadingChange) return ["Fsr3ShadingChangeCS"];
		if (id == EngineShaderPrograms.Fsr3PrepareReactivity) return ["Fsr3PrepareReactivityCS"];
		if (id == EngineShaderPrograms.Fsr3DebugView) return ["Fsr3DebugViewCS"];
		if (id == EngineShaderPrograms.Fsr3LumaInstability) return ["Fsr3LumaInstabilityCS"];
		if (id == EngineShaderPrograms.Fsr3Accumulate) return ["Fsr3AccumulateCS"];
		if (id == EngineShaderPrograms.Fsr3Clear) return ["Fsr3ClearFloatCS", "Fsr3ClearUintCS"];
		if (id == EngineShaderPrograms.Tonemapping) return ["TonemappingAces", "TonemappingAgX", "TonemappingPbrNeutral"];
		if (id == EngineShaderPrograms.AutoExposure) return ["AutoExposureClearCS", "AutoExposureHistogramCS", "AutoExposureAdaptCS"];
		if (id == EngineShaderPrograms.Bloom) return ["BloomPrefilterCS", "BloomDownsampleCS", "BloomUpsampleCS", "BloomCompositeCS"];
		if (id == EngineShaderPrograms.ColorPyramid) return ["ColorPyramidCopyCS", "ColorPyramidDownsampleCS"];
		if (id == EngineShaderPrograms.CasSharpen) return ["CasSharpenCS"];
		if (id == EngineShaderPrograms.CopyToFinal) return ["CopyToFinalCS"];
		if (id == EngineShaderPrograms.MotionVectorDebug) return ["MotionVectorDebugCS"];
		if (id == EngineShaderPrograms.Bc1Compress) return ["CompressBc1"];
		if (id == EngineShaderPrograms.Bc4Compress) return ["CompressBc4"];
		if (id == EngineShaderPrograms.Bc3Stitch) return ["StitchBc3"];
		if (id == EngineShaderPrograms.Bc5Stitch) return ["StitchBc5"];
		if (id == EngineShaderPrograms.Bc6hCompress) return ["CompressBc6h"];
		if (id == EngineShaderPrograms.TextureSampleProbe) return ["SampleTextureCS"];
		if (id == EngineShaderPrograms.GpuDrawInstanceUpdate) return ["CSUpdateInstance"];
		if (id == EngineShaderPrograms.GpuDrawMaterialUpdate) return ["CSUpdateMaterial"];
		if (id == EngineShaderPrograms.GpuDrawMeshUpdate) return ["CSUpdateMesh"];
		if (id == EngineShaderPrograms.GpuDrawTerrainLayerUpdate) return ["CSUpdateTerrainLayer"];
		if (id == EngineShaderPrograms.GpuDrawTerrainMaterialUpdate) return ["CSUpdateTerrainMaterial"];
		if (id == EngineShaderPrograms.TerrainRayTracingVertexUpdate) return ["TerrainRayTracingVertexUpdateCS"];
		if (id == EngineShaderPrograms.TerrainNormalMap) return ["TerrainNormalMapCS"];
		if (id == EngineShaderPrograms.Skinning) return ["SkinningCS"];
		if (id == EngineShaderPrograms.GBufferDecalSeed) return ["GBufferDecalSeedCS"];
		if (id == EngineShaderPrograms.VolumetricFog) return ["VolumetricFogInjectCS", "VolumetricFogTemporalCS", "VolumetricFogIntegrateCS"];
		if (id == EngineShaderPrograms.VfxSimulate) return ["VfxSimulateCS", "VfxEmitCS"];
		return [];
	}
}
