import "../Common/common.slang";
import "../Common/constants.slang";
import "../Common/common_bindless.slang";
import "../Common/common_lighting.slang";
import "../Common/sky_sampling.slang";
import "../Ddgi/ddgi_sample.slang";
import "../Common/volumetric_fog.slang";
import "../Atmosphere/atmosphere_common.slang";
import "../Common/cloud_sampling.slang";
import "../Common/foliage_shading.slang";
import "../Common/gbuffer_shading_model.slang";

cbuffer BindlessHandles : register(b0)
{
    uint gbufferAlbedoHandle;
    uint gbufferNormalHandle;
    uint gbufferMaterialHandle;
    uint gbufferEmissiveHandle;
    uint gbufferDepthHandle;
    uint ambientOcclusionHandle;
    uint reflectionsHandle;
    uint ddgiProbeSampleHandle;
    uint ddgiVisibilityHandle;
    uint ddgiProbeRelocationDecisionHandle;
    uint ddgiFinalContributionHandle;
    uint ddgiProbeBaseWeightDebugHandle;
    uint ddgiWeightedVisibilityDebugHandle;
    uint ddgiDominantProbeDebugHandle;
    uint ddgiDominantProbeCoordDebugHandle;
    uint ddgiProbeRelocationDebugHandle;
    uint ddgiProbeRelocationDecisionDebugHandle;
    SkyEnvironment skyEnvironment;
    uint irradianceHandle;
    uint prefilteredHandle;
    uint brdfLutHandle;
    uint lightingTargetHandle;
    uint samplerHandle;
    uint shadowMapHandle0;
    uint shadowMapHandle1;
    uint shadowMapHandle2;
    uint shadowSamplerHandle;
    uint fogIntegratedHandle;
    uint ddgiFinalGatherHandle;
    uint screenSpaceShadowsHandle;
};

cbuffer CameraParams : register(b1)
{
    CameraParams camera;
};

cbuffer LightingParams : register(b2)
{
    uint directionalLightCount;
    uint shadowLightIndex;
    uint shadowsEnabled;
    uint aoEnabled;
    uint reflectionsEnabled;
    uint ddgiEnabled;
    uint ddgiFinalContributionDebugEnabled;
    uint ddgiProbeDebugEnabled;
    uint ddgiVisibilityTileInteriorSize;
    DirectionalLightData directionalLights[MAX_DIRECTIONAL_LIGHTS];
    row_major float4x4 shadowViewProjection0;
    row_major float4x4 shadowViewProjection1;
    row_major float4x4 shadowViewProjection2;
    float4 shadowSplitsBlend;
    float4 shadowTexelSizeBiasStrength;
    float4 shadowDepthBiases;
    float4 shadowNormalOffsets;
    float4 pcssParameters;
    float3 ddgiOrigin;
    float ddgiProbeSpacing;
    int ddgiStorageOffsetX;
    int ddgiStorageOffsetY;
    int ddgiStorageOffsetZ;
    int ddgiScrollDeltaX;
    int ddgiScrollDeltaY;
    int ddgiScrollDeltaZ;
    uint ddgiScrollingPad0;
    uint ddgiScrollingPad1;
    uint ddgiProbeCountX;
    uint ddgiProbeCountY;
    uint ddgiProbeCountZ;
    uint ddgiProbeCount;
    uint ddgiAtlasColumns;
    uint ddgiAtlasRows;
    float ddgiViewBias;
    float ddgiHorizontalBlendDistance;
    float ddgiVerticalBlendDistance;
    float shadowMaxDistance;
    float nearPlane;
    float farPlane;
    uint framebufferSizeX;
    uint framebufferSizeY;
    float diffuseIndirectMultiplier;
    float specularIndirectMultiplier;
    uint fogEnabled;
    uint fogSliceCount;
    float fogMaxDistance;
    float indirectLightMinimum;
    uint ddgiFinalGatherEnabled;
    /// The Procedural sky's atmosphere. atmosphereEnabled is zero in the other sky modes, which draw skyEnvironment.
    uint atmosphereEnabled;
    uint skyViewLutHandle;
    uint atmosphereTransmittanceLutHandle;
    uint aerialPerspectiveHandle;
    AtmosphereConstants atmosphere;
    /// The volumetric cloud layer and its sun shadow; disabled outside the Procedural sky.
    CloudComposite cloudComposite;
    uint screenSpaceShadowsEnabled;
    /// Where the shadow maps start to fade out for screen-space shadows to take over.
    float shadowMapFadeStart;
};

RWStructuredBuffer<PointLightData> g_PointLights : register(u3);
RWStructuredBuffer<ClusterHeader> g_ClusterHeaders : register(u4);
RWStructuredBuffer<uint> g_ClusterLightIndices : register(u5);

/// Packs the DDGI fields of LightingParams into the shared sampler's parameter
/// struct. The probe update passes bind the same values as DdgiSettings at b1,
/// so ddgi_sample.slang takes them as an argument instead of reading a cbuffer
/// and can be shared by both.
DdgiSampleParams MakeDdgiSampleParams()
{
    DdgiSampleParams params;
    params.origin = ddgiOrigin;
    params.probeSpacing = ddgiProbeSpacing;
    params.probeCount = uint3(ddgiProbeCountX, ddgiProbeCountY, ddgiProbeCountZ);
    params.totalProbeCount = ddgiProbeCount;
    params.storageOffset = int3(ddgiStorageOffsetX, ddgiStorageOffsetY, ddgiStorageOffsetZ);
    params.atlasColumns = ddgiAtlasColumns;
    params.atlasRows = ddgiAtlasRows;
    params.tileBorderSize = DDGI_TILE_BORDER_SIZE;
    params.visibilityTileInteriorSize = ddgiVisibilityTileInteriorSize;
    params.viewBias = ddgiViewBias;
    params.horizontalBlendDistance = ddgiHorizontalBlendDistance;
    params.verticalBlendDistance = ddgiVerticalBlendDistance;
    params.enabled = ddgiEnabled;
    params.probeSampleHandle = ddgiProbeSampleHandle;
    params.visibilityHandle = ddgiVisibilityHandle;
    params.relocationDecisionHandle = ddgiProbeRelocationDecisionHandle;
    params.samplerHandle = samplerHandle;
    return params;
}


/// The light arriving along the reflection direction, blurred for a lobe of the given roughness, from the sky and the
/// DDGI probes. skyVisibility is how much of the sky the probes leave unoccluded there.
float3 EvaluateEnvironmentRadiance(
    float3 reflectionDirection,
    float roughness,
    float3 skyVisibility,
    float3 probeRadiance,
    float probeInfluence)
{
    float3 skyRadiance =
        SamplePrefiltered(prefilteredHandle, samplerHandle, reflectionDirection, roughness) * IBL_EXPOSURE * skyVisibility;

    // Probe radiance is too low frequency to stand in for a glossy reflection, so below this roughness the
    // occluded sky keeps its detail and the probes only shade it.
    float probeBlend = probeInfluence * smoothstep(0.25f, 0.6f, roughness);
    return lerp(skyRadiance, probeRadiance, probeBlend);
}

float3 ReconstructCameraRelativeWorldPosition(uint2 pixel, uint2 size, float depth, float4x4 invViewProjection)
{
    float2 ndc;
    ndc.x = (float(pixel.x) + 0.5f) / float(size.x) * 2.0f - 1.0f;
    ndc.y = -((float(pixel.y) + 0.5f) / float(size.y) * 2.0f - 1.0f);

    float4 clip = float4(ndc, depth, 1.0f);
    float4 cameraRelativeWorldPosH = mul(clip, invViewProjection);
    return cameraRelativeWorldPosH.xyz / cameraRelativeWorldPosH.w;
}

[numthreads(8, 8, 1)]
void DeferredLightingCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint width, height;
    RWTexture2D<float4> lightingTarget = GetRWTexture(lightingTargetHandle);
    lightingTarget.GetDimensions(width, height);
    if (dispatchThreadId.x >= width || dispatchThreadId.y >= height)
    {
        return;
    }

    float2 uv = (float2(dispatchThreadId.xy) + 0.5f) / float2(width, height);

    int3 pixel = int3(dispatchThreadId.xy, 0);
    float depth = GetTexture(gbufferDepthHandle).Load(pixel).r;
    if (IsBackgroundDepth(depth))
    {
        float3 skyDir = ReconstructWorldDirection(dispatchThreadId.xy, uint2(width, height), WOLF_FAR_DEPTH, camera.invViewProjection);
        float3 skyColor;
        if (atmosphereEnabled != 0u)
        {
            AtmosphereLuts atmosphereLuts = MakeAtmosphereLuts(atmosphereTransmittanceLutHandle, 0u, samplerHandle);
            skyColor = (SampleSkyViewLut(atmosphere, skyViewLutHandle, samplerHandle, skyDir) +
                GetSunDiscLuminance(atmosphere, atmosphereLuts, skyDir)) * SkyTint(skyEnvironment);
        }
        else
        {
            skyColor = SampleSky(skyEnvironment, samplerHandle, skyDir, 0.0f);
        }
        if (CloudCompositeEnabled(cloudComposite))
        {
            float4 cloud = SampleCloudsUpsampled(cloudComposite, uv, CLOUD_BACKGROUND_DISTANCE_KM);
            skyColor = skyColor * cloud.a + cloud.rgb;
        }
        if (fogEnabled != 0u)
        {
            float4 fog = SampleIntegratedFog(fogIntegratedHandle, samplerHandle, uv,
                fogMaxDistance, fogSliceCount, nearPlane, fogMaxDistance);
            skyColor = skyColor * fog.a + fog.rgb;
        }
        if (ddgiFinalContributionDebugEnabled != 0u)
        {
            GetRWTexture(ddgiFinalContributionHandle)[dispatchThreadId.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
        }
        if (ddgiProbeDebugEnabled != 0u)
        {
            GetRWTexture(ddgiProbeBaseWeightDebugHandle)[dispatchThreadId.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
            GetRWTexture(ddgiWeightedVisibilityDebugHandle)[dispatchThreadId.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
            GetRWTexture(ddgiDominantProbeDebugHandle)[dispatchThreadId.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
            GetRWTexture(ddgiDominantProbeCoordDebugHandle)[dispatchThreadId.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
            GetRWTexture(ddgiProbeRelocationDebugHandle)[dispatchThreadId.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
            GetRWTexture(ddgiProbeRelocationDecisionDebugHandle)[dispatchThreadId.xy] = float4(0.0f, 0.0f, 0.0f, 1.0f);
        }
        lightingTarget[dispatchThreadId.xy] = float4(skyColor, 1.0f);
        return;
    }

    // The G-buffer matches the lighting target pixel for pixel.
    float4 albedoSample = GetTexture(gbufferAlbedoHandle).Load(pixel);
    float3 albedo = albedoSample.rgb;
    float4 normalSample = GetTexture(gbufferNormalHandle).Load(pixel);
    float3 normal = DecodeNormal(normalSample.xyz);
    float foliageTranslucency;
    bool isFoliage = DecodeGBufferFoliage(normalSample.w, foliageTranslucency);
    float4 material = GetTexture(gbufferMaterialHandle).Load(pixel);
    // The alpha is the sun's highlight relative to the smooth one, which glints change; see glints.slang.
    float4 emissiveSample = GetTexture(gbufferEmissiveHandle).Load(pixel);
    float3 emissive = emissiveSample.rgb;

    float materialOcclusion = material.r;
    float occlusion = materialOcclusion;
    float metallic = material.b;
    float roughness;
    float clearCoat;
    float clearCoatRoughness;
    DecodeGBufferClearCoat(albedoSample, normalSample.w, material, roughness, clearCoat, clearCoatRoughness);

    if (aoEnabled != 0u)
    {
        float aoFactor = GetTexture(ambientOcclusionHandle).SampleLevel(GetSampler(samplerHandle), uv, 0.0f).r;
        occlusion = saturate(occlusion * aoFactor);
    }

    float3 cameraRelativeWorldPos = ReconstructCameraRelativeWorldPosition(dispatchThreadId.xy, uint2(width, height), depth, camera.invViewProjection);
    float3 absoluteWorldPos = cameraRelativeWorldPos + camera.cameraOrigin;
    float3 viewPos = ReconstructViewPosition(dispatchThreadId.xy, uint2(width, height), depth, camera.invProjection);
    float3 viewDir = normalize(-cameraRelativeWorldPos);

    if (isFoliage)
    {
        normal = FaceFoliageNormalToViewer(normal, viewDir);
    }

    SurfaceLightingInput surface = (SurfaceLightingInput)0;
    surface.worldPos = cameraRelativeWorldPos;
    surface.normal = normal;
    surface.albedo = albedo;
    surface.metallic = metallic;
    surface.roughness = roughness;
    surface.occlusion = occlusion;
    surface.emissive = emissive;
    surface.clearCoat = clearCoat;
    surface.clearCoatRoughness = clearCoatRoughness;
    surface.sunGlint = emissiveSample.a - 1.0f;

    if (screenSpaceShadowsEnabled != 0u)
    {
        surface.screenSpaceShadow = 1.0f - GetTexture(screenSpaceShadowsHandle).Load(pixel).r;
        surface.shadowMapFade = ComputeShadowMapFade(length(cameraRelativeWorldPos), shadowMapFadeStart, shadowMaxDistance);
    }

    // The sun is the first directional light; the clouds shadow it.
    DirectionalLightData shadedDirectionalLights[MAX_DIRECTIONAL_LIGHTS] = directionalLights;
    if (directionalLightCount > 0u)
    {
        float cloudShadow = SampleCloudShadow(cloudComposite, samplerHandle, cameraRelativeWorldPos);
        shadedDirectionalLights[0].colorIntensity.rgb *= cloudShadow;
    }

    // Foliage shares each light's shadow lookup between its direct and transmitted light.
    float3 color;
    if (isFoliage)
    {
        color = EvaluateDirectionalLightsWithTransmission(
            surface,
            viewDir,
            foliageTranslucency,
            directionalLightCount,
            shadedDirectionalLights,
            shadowViewProjection0,
            shadowViewProjection1,
            shadowViewProjection2,
            shadowMapHandle0,
            shadowMapHandle1,
            shadowMapHandle2,
            shadowSamplerHandle,
            shadowSplitsBlend.xyz,
            shadowSplitsBlend.w,
            shadowLightIndex,
            shadowTexelSizeBiasStrength.xy,
            shadowDepthBiases.xyz,
            shadowNormalOffsets.xyz,
            pcssParameters,
            shadowTexelSizeBiasStrength.w,
            shadowsEnabled,
            shadowMaxDistance);
    }
    else
    {
        color = EvaluateDirectionalLights(
            surface,
            viewDir,
            directionalLightCount,
            shadedDirectionalLights,
            shadowViewProjection0,
            shadowViewProjection1,
            shadowViewProjection2,
            shadowMapHandle0,
            shadowMapHandle1,
            shadowMapHandle2,
            shadowSamplerHandle,
            shadowSplitsBlend.xyz,
            shadowSplitsBlend.w,
            shadowLightIndex,
            shadowTexelSizeBiasStrength.xy,
            shadowDepthBiases.xyz,
            shadowNormalOffsets.xyz,
            pcssParameters,
            shadowTexelSizeBiasStrength.w,
            shadowsEnabled,
            shadowMaxDistance);
    }

    uint clusterIndex = ComputeClusterIndex(dispatchThreadId.xy, uint2(framebufferSizeX, framebufferSizeY), max(viewPos.z, nearPlane), nearPlane, farPlane);
    ClusterHeader header = g_ClusterHeaders[clusterIndex];

    uint pointLightIterations = min(header.count, CLUSTER_MAX_LIGHTS_PER_CLUSTER);
    for (uint i = 0; i < pointLightIterations; ++i)
    {
        uint pointLightIndex = g_ClusterLightIndices[header.offset + i];
        color += EvaluatePointLight(surface, viewDir, g_PointLights[pointLightIndex]);
    }

    DdgiSampleParams ddgiParams = MakeDdgiSampleParams();
    float ddgiGridInfluence = DdgiGridInfluence(ddgiParams, absoluteWorldPos);
    DdgiProbeDebug ddgiDebug;
    DdgiShSample ddgiSample = SampleDdgiSh(
        ddgiParams,
        absoluteWorldPos,
        normal,
        ddgiGridInfluence,
        ddgiProbeDebugEnabled,
        ddgiDebug);

    // Each source uses the same surface BRDF, so blend the incoming radiance first.
    float3 reflectionDirection = reflect(-viewDir, normalize(normal));
    float3 probeRadiance = EvaluateDdgiRadiance(ddgiSample, reflectionDirection);
    float3 skyVisibility = 1.0f.xxx;
    float probeInfluence = 0.0f;
    if (ddgiSample.valid != 0u)
    {
        float3 skyIrradianceInReflection = GetTexture(irradianceHandle)
            .SampleLevel(GetSampler(samplerHandle), DirToEnvUV(reflectionDirection), 0.0f).rgb * IBL_EXPOSURE / PI;
        float3 skySpecularOcclusion = DdgiSkySpecularOcclusion(probeRadiance, skyIrradianceInReflection);
        skyVisibility = lerp(1.0f.xxx, skySpecularOcclusion, ddgiGridInfluence);
        probeInfluence = ddgiGridInfluence;
    }

    float4 reflectionSample = 0.0f.xxxx;
    if (reflectionsEnabled != 0u)
    {
        reflectionSample = GetTexture(reflectionsHandle).Load(pixel);
        reflectionSample.a = saturate(reflectionSample.a);
    }

    float3 specularRadiance = EvaluateEnvironmentRadiance(
        reflectionDirection, roughness, skyVisibility, probeRadiance, probeInfluence);
    float3 coatRadiance = 0.0f.xxx;
    float coatReflectance = 0.0f;
    float surfaceTraceWeight = reflectionSample.a;
    if (HasClearCoat(surface))
    {
        // The reflection was traced for the sharper layer, whose roughness the material target holds.
        float tracedRoughness = material.g;
        coatRadiance = EvaluateEnvironmentRadiance(
            reflectionDirection, clearCoatRoughness, skyVisibility, probeRadiance, probeInfluence);
        coatRadiance = lerp(
            coatRadiance,
            reflectionSample.rgb,
            reflectionSample.a * ClearCoatTraceReuse(clearCoatRoughness, tracedRoughness));
        coatReflectance = EvaluateClearCoatReflectance(surface, viewDir, brdfLutHandle, samplerHandle);
        surfaceTraceWeight *= ClearCoatTraceReuse(roughness, tracedRoughness);
    }

    specularRadiance = lerp(specularRadiance, reflectionSample.rgb, surfaceTraceWeight);
    float3 specularContribution = EvaluateSpecularImageBasedLightingFromRadiance(
        surface, viewDir, specularRadiance, brdfLutHandle, samplerHandle);

    float3 F0 = lerp(float3(0.04f, 0.04f, 0.04f), albedo, metallic);
    float3 diffuseEnergy = (1.0f - metallic) * (1.0f - F0);
    float3 ddgiDiffuseIrradiance;
    float3 diffuseIndirectContribution;
    if (ddgiFinalGatherEnabled != 0u)
    {
        ddgiDiffuseIrradiance = GetTexture(ddgiFinalGatherHandle).Load(pixel).rgb * occlusion;
        ddgiGridInfluence = 1.0f;
        diffuseIndirectContribution = ddgiDiffuseIrradiance * diffuseEnergy * albedo * materialOcclusion;
    }
    else
    {
        float3 skyDiffuseContribution = EvaluateDiffuseImageBasedLighting(
            surface,
            irradianceHandle,
            samplerHandle,
            IBL_EXPOSURE);
        ddgiDiffuseIrradiance = EvaluateDdgiDiffuse(ddgiSample, normal);
        float3 ddgiContribution = ddgiDiffuseIrradiance * diffuseEnergy * albedo * occlusion;
        diffuseIndirectContribution = lerp(skyDiffuseContribution, ddgiContribution, ddgiGridInfluence);
    }

    // The final gather resolves only the visible hemisphere. Reuse the interpolated probe
    // coefficients for the reverse direction in both modes, without another gather or ray.
    if (isFoliage && foliageTranslucency > 0.0f)
    {
        float3 backIrradiance = EvaluateDdgiDiffuse(ddgiSample, -normal);
        if (probeInfluence < 1.0f)
        {
            float3 backSky = GetTexture(irradianceHandle)
                .SampleLevel(GetSampler(samplerHandle), DirToEnvUV(-normal), 0.0f).rgb * IBL_EXPOSURE / PI;
            backIrradiance = lerp(backSky, backIrradiance, probeInfluence);
        }

        // Screen-space AO describes the visible side only.
        diffuseIndirectContribution += backIrradiance * diffuseEnergy * albedo * materialOcclusion * foliageTranslucency;
    }

    diffuseIndirectContribution *= diffuseIndirectMultiplier;
    specularContribution *= specularIndirectMultiplier;
    coatRadiance *= specularIndirectMultiplier;
    if (indirectLightMinimum > 0.0f)
    {
        // Floor the incoming light rather than the final contribution, so albedo and occlusion
        // still shape the lifted result instead of greying out dark or saturated materials.
        diffuseIndirectContribution = max(
            diffuseIndirectContribution,
            indirectLightMinimum * diffuseEnergy * albedo * occlusion);
        float3 minimumSpecularContribution = EvaluateSpecularImageBasedLightingFromRadiance(
            surface,
            viewDir,
            indirectLightMinimum.xxx,
            brdfLutHandle,
            samplerHandle);
        specularContribution = max(specularContribution, minimumSpecularContribution);
        coatRadiance = max(coatRadiance, indirectLightMinimum.xxx);
    }

    float3 indirectContribution = diffuseIndirectContribution + specularContribution;
    if (HasClearCoat(surface))
    {
        indirectContribution = ApplyClearCoatToIndirect(surface, indirectContribution, coatRadiance, coatReflectance);
    }

    color += indirectContribution;
    if (ddgiFinalContributionDebugEnabled != 0u)
    {
        RWTexture2D<float4> ddgiFinalContribution = GetRWTexture(ddgiFinalContributionHandle);
        ddgiFinalContribution[dispatchThreadId.xy] = float4(ddgiDiffuseIrradiance * ddgiGridInfluence, 1.0f);
    }
    if (ddgiProbeDebugEnabled != 0u)
    {
        GetRWTexture(ddgiProbeBaseWeightDebugHandle)[dispatchThreadId.xy] =
            float4(ddgiDebug.baseWeight.xxx, 1.0f);
        GetRWTexture(ddgiWeightedVisibilityDebugHandle)[dispatchThreadId.xy] =
            float4(ddgiDebug.weightedVisibility.xxx, 1.0f);
        GetRWTexture(ddgiDominantProbeDebugHandle)[dispatchThreadId.xy] =
            float4(ddgiDebug.dominantProbe, 1.0f);
        GetRWTexture(ddgiDominantProbeCoordDebugHandle)[dispatchThreadId.xy] =
            float4(ddgiDebug.dominantProbeCoord, 1.0f);
        GetRWTexture(ddgiProbeRelocationDebugHandle)[dispatchThreadId.xy] =
            float4(saturate(ddgiDebug.probeRelocation), 1.0f);
        GetRWTexture(ddgiProbeRelocationDecisionDebugHandle)[dispatchThreadId.xy] =
            float4(saturate(ddgiDebug.probeRelocationDecision), 1.0f);
    }
    color += EvaluateEmissive(surface, viewDir);

    // Atmosphere between the surface and the camera, then local fog in front of it.
    if (atmosphereEnabled != 0u)
    {
        float4 aerialPerspective = SampleAerialPerspective(aerialPerspectiveHandle, samplerHandle, uv, length(cameraRelativeWorldPos));
        float sunVisibility = ComputeViewRaySunVisibility(
            cameraRelativeWorldPos,
            dispatchThreadId.xy,
            shadowViewProjection0,
            shadowViewProjection1,
            shadowViewProjection2,
            shadowMapHandle0,
            shadowMapHandle1,
            shadowMapHandle2,
            shadowSamplerHandle,
            shadowSplitsBlend.xyz,
            shadowDepthBiases.xyz,
            shadowTexelSizeBiasStrength.w,
            shadowLightIndex,
            shadowsEnabled,
            shadowMaxDistance);
        color = ApplyAerialPerspective(color, aerialPerspective, sunVisibility);
    }

    // Clouds in front of the surface, already carrying the atmosphere between them and the camera.
    if (CloudCompositeEnabled(cloudComposite))
    {
        float4 cloud = SampleCloudsUpsampled(cloudComposite, uv, length(cameraRelativeWorldPos) * 0.001f);
        color = color * cloud.a + cloud.rgb;
    }

    if (fogEnabled != 0u)
    {
        float4 fog = SampleIntegratedFog(fogIntegratedHandle, samplerHandle, uv,
            viewPos.z, fogSliceCount, nearPlane, fogMaxDistance);
        color = color * fog.a + fog.rgb;
    }

    lightingTarget[dispatchThreadId.xy] = float4(color, 1.0f);
}
