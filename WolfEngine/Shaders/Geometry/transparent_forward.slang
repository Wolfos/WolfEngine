#define WOLF_NO_RW_TEXTURES 1
import "../Common/common_bindless.slang";
import "../Common/draw_data.slang";
import "../Common/wind.slang";
import "../Common/common_lighting.slang";
import "../Common/normal_decode.slang";
import "../Common/gbuffer_shading_model.slang";
import "../Common/clear_coat.slang";
import "../Common/volumetric_fog.slang";
import "../Atmosphere/atmosphere_common.slang";
import "../Common/cloud_sampling.slang";
import "../Water/water_common.slang";
import "../Water/water_surface.slang";

#define WOLF_MAX_INSTANCE_COUNT 1048576
#define WOLF_MAX_MATERIAL_COUNT 1048576

StructuredBuffer<GpuInstanceData> g_InstanceTable : register(t10);
StructuredBuffer<GpuMaterialData> g_MaterialTable : register(t11);
StructuredBuffer<GpuDrawArgs> g_DrawArgsTable : register(t12);
StructuredBuffer<uint> g_MaterialGenerations : register(t13);
// Instance ids of each batch's visible members, from the batch's draw args start onwards.
StructuredBuffer<uint> g_VisibleInstances : register(t9);
StructuredBuffer<PointLightData> g_PointLights : register(t14);
StructuredBuffer<ClusterHeader> g_ClusterHeaders : register(t15);
StructuredBuffer<uint> g_ClusterLightIndices : register(t16);

// Written per indirect command by the command signature's root constant rather than by any binding
// call, so each draw can find its own entry in the draw args table.
cbuffer DrawIndexParams : register(b1)
{
    uint drawIndex;
};

cbuffer TransparentEnvironmentParams : register(b0)
{
    uint irradianceHandle;
    uint prefilteredHandle;
    uint brdfLutHandle;
    uint samplerHandle;
    uint shadowMapHandle0;
    uint shadowMapHandle1;
    uint shadowMapHandle2;
    uint shadowSamplerHandle;
    uint fogIntegratedHandle;
    uint fogEnabled;
    uint fogSliceCount;
    float fogMaxDistance;
    /// The Procedural sky's aerial perspective volume, used when aerialPerspectiveEnabled is non-zero.
    uint aerialPerspectiveHandle;
    uint aerialPerspectiveEnabled;
    /// Only the sun shadow is read: clouds are composited behind transparents by deferred lighting.
    CloudComposite cloudComposite;
    /// The water lane's inputs; see water_surface.slang. Other lanes leave them unread.
    WaterMapWindowParams waterMap;
    /// The frame's ocean, which the water lane's vertex shader moves the ocean grid with; see water_common.slang.
    WaterOceanParams waterOcean;
    /// The lit scene and its linear view depth as they were before transparents, for refraction and absorption.
    uint waterSceneColorHandle;
    uint waterSceneDepthHandle;
    float waterTimeSeconds;
    /// Non-zero when the scene copies exist. A view without water bodies, such as a material preview, has none, and
    /// water drawn there shades as deep water with nothing seen through it.
    uint waterSceneValid;
    /// Traced reflections for flagged transparents; see docs/transparent-reflections.md. The opaque depth is what the
    /// reflection prepass tests against; the prepass's own depth and its (instance id, roughness) target tell a surface
    /// whether it is the one the reflection was traced for; the radiance is the traced reflection and its weight.
    uint reflectionOpaqueDepthHandle;
    uint reflectionDepthHandle;
    uint reflectionMaterialHandle;
    uint reflectionRadianceHandle;
    uint reflectionsEnabled;
    uint _reflectionPadding0;
    uint _reflectionPadding1;
    uint _reflectionPadding2;
};

cbuffer CameraParams : register(b2)
{
    row_major float4x4 viewProjection;
    float3 cameraPosition;
    float currentJitterPixelsX;
    float3 previousCameraPosition;
    float currentJitterPixelsY;
    row_major float4x4 unjitteredViewProjection;
    row_major float4x4 previousViewProjection;
    float2 currentJitterNdc;
    uint frameSizeX;
    uint frameSizeY;
    row_major float4x4 viewMatrix;
    float nearPlane;
    float farPlane;
    // LOD bias for material textures; see SceneDrawData.MaterialMipBias.
    float materialMipBias;
    float _cameraPadding;
    // This and the previous frame's wind; see wind.slang.
    float4 windDirectionStrength;
    float4 windGustParams;
    float4 previousWindDirectionStrength;
    float4 previousWindGustParams;
};

cbuffer LightingParams : register(b3)
{
    uint directionalLightCount;
    uint shadowLightIndex;
    uint shadowsEnabled;
    uint _lightingPadding0;
    DirectionalLightData directionalLights[MAX_DIRECTIONAL_LIGHTS];
    row_major float4x4 shadowViewProjection0;
    row_major float4x4 shadowViewProjection1;
    row_major float4x4 shadowViewProjection2;
    float4 shadowSplitsBlend;
    float4 shadowTexelSizeBiasStrength;
    float4 shadowDepthBiases;
    float4 shadowNormalOffsets;
    float4 pcssParameters;
    float shadowMaxDistance;
    float _lightingPadding1;
    float _lightingPadding2;
    float _lightingPadding3;
};

struct VSInput
{
    float3 position : POSITION;
    float3 normal : NORMAL;
    float2 uv : TEXCOORD0;
    float4 tangent : TANGENT;
    uint instanceId : SV_InstanceID;
};

struct VSOutput
{
    float4 position : SV_Position;
    float3 worldPos : TEXCOORD0;
    float3 viewPos : TEXCOORD1;
    float3 normal : TEXCOORD2;
    float2 uv : TEXCOORD3;
    float4 tangent : TEXCOORD4;
    uint instanceId : TEXCOORD5;
};

uint ResolveVertexMaterialIndex(uint materialHandle)
{
    if (IsPackedHandleValid(materialHandle))
    {
        uint candidateIndex = GetHandleIndex(materialHandle);
        uint candidateGeneration = GetHandleGeneration(materialHandle);
        if (candidateIndex < WOLF_MAX_MATERIAL_COUNT &&
            g_MaterialGenerations[candidateIndex] == candidateGeneration)
        {
            return candidateIndex;
        }
    }

    return 0;
}

VSOutput vertexShader(VSInput input)
{
    VSOutput output;
    GpuDrawArgs drawArgs = g_DrawArgsTable[drawIndex];
    // A record executed without compaction draws its batch's full capacity; instances past the visible count
    // are discarded here.
    uint instanceId = 0;
    if (input.instanceId < drawArgs.instanceCount)
    {
        instanceId = g_VisibleInstances[drawArgs.startInstance + input.instanceId];
    }

    if (instanceId == 0 || instanceId >= WOLF_MAX_INSTANCE_COUNT)
    {
        output.position = float4(2.0f, 2.0f, 2.0f, 1.0f);
        output.worldPos = 0.0f.xxx;
        output.viewPos = 0.0f.xxx;
        output.normal = float3(0.0f, 1.0f, 0.0f);
        output.uv = 0.0f.xx;
        output.tangent = float4(1.0f, 0.0f, 0.0f, 1.0f);
        output.instanceId = 0u;
        return output;
    }

    GpuInstanceData instanceData = g_InstanceTable[instanceId];

#if defined(WOLF_WATER)
    // The ocean grid is the only water mesh without a normal; its vertices are placed around the camera here, on the
    // waves. See WaterOceanGrid.
    if (dot(input.normal, input.normal) < 0.25f)
    {
        float seaLevel = mul(float4(0.0f, 0.0f, 0.0f, 1.0f), instanceData.world).y;
        OceanGridVertex ocean = PlaceOceanGridVertex(waterOcean, input.position, input.uv, input.tangent, seaLevel, cameraPosition);
        float3 oceanRelative = ocean.worldPosition - cameraPosition;
        float3 oceanTangent = normalize(float3(1.0f, 0.0f, 0.0f) - ocean.normal * ocean.normal.x);
        output.position = mul(float4(oceanRelative, 1.0f), viewProjection);
        output.worldPos = oceanRelative;
        output.viewPos = mul(float4(oceanRelative, 1.0f), viewMatrix).xyz;
        output.normal = ocean.normal;
        // In metres over the calm sea, as on a lake: U along +X and V along +Z, which the bitangent's sign gives. The
        // sign's size of 2 tells the fragment shader this is the ocean; see IsOceanFragment.
        output.uv = ocean.restPosition;
        output.tangent = float4(oceanTangent, -WATER_OCEAN_TANGENT_SIGN);
        output.instanceId = instanceId;
        return output;
    }
#endif

    float4 worldPosition = mul(float4(input.position, 1.0f), instanceData.world);
    GpuMaterialData vertexMaterial = g_MaterialTable[ResolveVertexMaterialIndex(instanceData.materialHandle)];
    worldPosition.xyz += EvaluateWindOffset(
        worldPosition.xyz,
        GetWindInstanceOrigin(instanceData.world),
        GetMaterialWindMode(vertexMaterial),
        GetMaterialWindScales(vertexMaterial),
        MakeWindFrame(windDirectionStrength, windGustParams));
    worldPosition.xyz -= cameraPosition;
    float4 viewPosition = mul(float4(worldPosition.xyz, 1.0f), viewMatrix);
    float4 worldNormal = mul(float4(input.normal, 0.0f), instanceData.world);
    float3 worldTangent = mul(float4(input.tangent.xyz, 0.0f), instanceData.world).xyz;

    output.position = mul(float4(worldPosition.xyz, 1.0f), viewProjection);
    output.worldPos = worldPosition.xyz;
    output.viewPos = viewPosition.xyz;
    output.normal = normalize(worldNormal.xyz);
    output.uv = input.uv;
    // A reflection reverses the tangent frame handedness as well as triangle winding.
    float orientation = determinant((float3x3)instanceData.world) < 0.0f ? -1.0f : 1.0f;
    output.tangent = float4(normalize(worldTangent), input.tangent.w * orientation);
    output.instanceId = instanceId;
    return output;
}

struct TransparentOutput
{
    float4 color : SV_Target0;
    float4 reactive : SV_Target1;
};

// What the reflection prepass keeps of the nearest flagged transparent surface in each pixel: its shading normal, encoded
// as the G-buffer's, and its instance id and roughness. The reflection kernel reads roughness from the second target's
// green channel, as it reads the G-buffer's material target.
struct ReflectionPrepassOutput
{
    float4 normal : SV_Target0;
    float4 material : SV_Target1;
};

// Two depths of one surface rasterised by two passes match to within this.
static const float REFLECTION_DEPTH_MATCH = 1.0e-5f;

GpuMaterialData ResolveFragmentMaterial(uint instanceId)
{
    GpuInstanceData instanceData = g_InstanceTable[instanceId];
    uint materialIndex = 0u;
    uint materialHandle = instanceData.materialHandle;
    if (IsPackedHandleValid(materialHandle))
    {
        uint candidateIndex = GetHandleIndex(materialHandle);
        uint candidateGeneration = GetHandleGeneration(materialHandle);
        if (candidateIndex < WOLF_MAX_MATERIAL_COUNT &&
            g_MaterialGenerations[candidateIndex] == candidateGeneration)
        {
            materialIndex = candidateIndex;
        }
    }

    return g_MaterialTable[materialIndex];
}

bool HasTracedReflections(GpuMaterialData materialData)
{
    return (materialData.materialFlags & GPU_MATERIAL_FLAG_TRACED_REFLECTIONS) != 0u;
}

// The traced reflection at this fragment, radiance in rgb and replacement weight in a, when this fragment is the surface
// the prepass kept in its pixel; zero otherwise, so the fragment keeps the sky's reflection.
float4 LoadTracedReflection(float4 position, uint instanceId, GpuMaterialData materialData)
{
    if (reflectionsEnabled == 0u || HasTracedReflections(materialData) == false)
    {
        return 0.0f.xxxx;
    }

    int3 pixel = int3(int2(position.xy), 0);
    float keptDepth = GetTexture(reflectionDepthHandle).Load(pixel).r;
    float keptInstance = GetTexture(reflectionMaterialHandle).Load(pixel).r;
    if (abs(keptInstance - float(instanceId)) > 0.5f || abs(keptDepth - position.z) > REFLECTION_DEPTH_MATCH)
    {
        return 0.0f.xxxx;
    }

    // Traced at the reflection resolution, which may be below the frame's.
    float2 uv = position.xy / float2(frameSizeX, frameSizeY);
    return GetTexture(reflectionRadianceHandle).SampleLevel(GetSampler(samplerHandle), uv, 0.0f);
}

// The share of the aerial perspective's in-scatter the sun puts on the path to this fragment; see
// ComputeViewRaySunVisibility.
float ComputeTransparentSunVisibility(float3 cameraRelativeWorldPos, float2 fragmentPosition)
{
    return ComputeViewRaySunVisibility(
        cameraRelativeWorldPos,
        uint2(fragmentPosition),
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
}

// The sky's specular reflection, or where a reflection was traced for this fragment, the traced one in its place by its
// weight, as deferred lighting does for opaque surfaces.
float3 EvaluateTransparentSpecular(SurfaceLightingInput surface, float3 viewDir, float4 traced)
{
    float3 specular = EvaluateSpecularImageBasedLighting(
        surface,
        viewDir,
        prefilteredHandle,
        brdfLutHandle,
        samplerHandle,
        IBL_EXPOSURE);
    if (traced.a <= 0.0f)
    {
        return specular;
    }

    float3 tracedSpecular = EvaluateSpecularImageBasedLightingFromRadiance(
        surface,
        viewDir,
        traced.rgb,
        brdfLutHandle,
        samplerHandle);
    float tracedWeight = saturate(traced.a);
    if (HasClearCoat(surface))
    {
        // The reflection was traced for the sharper layer.
        float tracedRoughness =
            GetTracedRoughness(surface.roughness, surface.clearCoat, surface.clearCoatRoughness);
        tracedWeight *= ClearCoatTraceReuse(surface.roughness, tracedRoughness);
    }

    return lerp(specular, tracedSpecular, tracedWeight);
}

// Indirect light on a transparent surface: diffuse and specular, under its clear coat if it has one.
float3 EvaluateTransparentIndirect(SurfaceLightingInput surface, float3 viewDir, float4 traced)
{
    float3 indirect = EvaluateDiffuseImageBasedLighting(surface, irradianceHandle, samplerHandle, IBL_EXPOSURE) +
        EvaluateTransparentSpecular(surface, viewDir, traced);
    if (HasClearCoat(surface) == false)
    {
        return indirect;
    }

    float3 reflectionDir = reflect(-viewDir, normalize(surface.normal));
    float3 coatRadiance =
        SamplePrefiltered(prefilteredHandle, samplerHandle, reflectionDir, surface.clearCoatRoughness) * IBL_EXPOSURE;
    float tracedRoughness = GetTracedRoughness(surface.roughness, surface.clearCoat, surface.clearCoatRoughness);
    coatRadiance = lerp(
        coatRadiance,
        traced.rgb,
        saturate(traced.a) * ClearCoatTraceReuse(surface.clearCoatRoughness, tracedRoughness));
    float reflectance = EvaluateClearCoatReflectance(surface, viewDir, brdfLutHandle, samplerHandle);
    return ApplyClearCoatToIndirect(surface, indirect, coatRadiance, reflectance);
}

// The standard model's shading normal: the normal map in the mesh's tangent frame, facing the viewer.
float3 ComputeStandardShadingNormal(VSOutput input, bool isFrontFace, GpuMaterialData materialData)
{
    SamplerState sampler = GetSampler(materialData.samplerHandle);
    float2 materialUv = input.uv * materialData.uvOffsetScale.zw + materialData.uvOffsetScale.xy;
    float3 tangentNormal = ApplyNormalMapScale(
        DecodeNormalMapSample(GetTexture(materialData.normalHandle).SampleBias(sampler, materialUv, materialMipBias)),
        materialData.metallicRoughness.w);

    // A double-sided lane rasterises back faces, whose interpolated normal still points away from the
    // viewer. Single-sided lanes cull them, so the flip only ever fires for geometry that asked for it.
    float3 N = normalize(input.normal) * (isFrontFace ? 1.0f : -1.0f);
    float3 T = ResolveSurfaceTangent(N, input.tangent.xyz);
    float3 B = normalize(cross(N, T) * input.tangent.w);
    return normalize(mul(tangentNormal, float3x3(T, B, N)));
}

#if defined(WOLF_WATER)
// The scene's linear view depth at a pixel of the refraction copy. Sky reads as far away.
float LoadWaterSceneDepth(int2 pixel)
{
    Texture2D<float4> depth = GetTexture(waterSceneDepthHandle);
    int2 clamped = clamp(pixel, int2(0, 0), int2(int(frameSizeX) - 1, int(frameSizeY) - 1));
    return depth.Load(int3(clamped, 0)).r;
}

float3 EvaluateWaterDirectionalLight(SurfaceLightingInput surface, float3 viewDir)
{
    DirectionalLightData shadedDirectionalLights[MAX_DIRECTIONAL_LIGHTS] = directionalLights;
    if (directionalLightCount > 0u)
    {
        shadedDirectionalLights[0].colorIntensity.rgb *= SampleCloudShadow(cloudComposite, samplerHandle, surface.worldPos);
    }

    return EvaluateDirectionalLights(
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

bool IsOceanFragment(VSOutput input)
{
    return abs(input.tangent.w) > 1.5f;
}

// The ocean is endless, so it runs under rivers and lakes above sea level too. Where the water map holds a higher
// surface, the ocean is not drawn, as the CPU query and under-water fog also take the higher surface.
void DiscardOceanUnderHigherWater(VSOutput input, WaterMapSample map)
{
    if (IsOceanFragment(input) && map.valid && map.height > input.worldPos.y + cameraPosition.y)
    {
        discard;
    }
}

// Where the water surface is and how it moves at a fragment: the rippled shading normal and the geometric one, both
// facing the viewer, the flow in UV space and the water map there. The reflection prepass takes its normal from here
// too, so traced reflections follow the same ripples.
struct WaterSurfaceFrame
{
    float3 normal;
    float3 geometricNormal;
    float2 uvFlow;
    WaterMapSample map;
};

WaterSurfaceFrame ComputeWaterSurfaceFrame(
    VSOutput input,
    bool isFrontFace,
    GpuMaterialData materialData,
    WaterMaterialParams water)
{
    WaterSurfaceFrame frame;
    SamplerState sampler = GetSampler(materialData.samplerHandle);
    float3 geometricNormal = normalize(input.normal);
    float3 tangent = normalize(input.tangent.xyz);
    float3 bitangent = normalize(cross(geometricNormal, tangent) * input.tangent.w);
    float3 absoluteWorldPos = input.worldPos + cameraPosition;
    frame.map = SampleWaterMap(waterMap, absoluteWorldPos.xz);
    frame.uvFlow = GetWaterUvFlow(frame.map.valid ? frame.map.flow : 0.0f.xx, geometricNormal, tangent, bitangent);

    float3 tangentNormal = SampleWaterFlowNormal(
        GetTexture(materialData.normalHandle),
        sampler,
        input.uv,
        frame.uvFlow,
        water,
        materialData.metallicRoughness.w,
        waterTimeSeconds,
        materialMipBias);
    float3x3 tbn = float3x3(tangent, bitangent, geometricNormal);
    float3 normal = normalize(mul(tangentNormal, tbn));
    float facing = isFrontFace ? 1.0f : -1.0f;
    frame.normal = normal * facing;
    frame.geometricNormal = geometricNormal * facing;
    return frame;
}

// What the surface reflects of its surroundings: the sky probe, or where a reflection was traced, the traced one by its
// weight, times water's Fresnel. Water is smooth, so this is the mirror's Fresnel, not the split-sum average over a
// rough lobe, which loses nearly all light at grazing angles and turned distant water black under a bright horizon.
float3 EvaluateWaterEnvironmentReflection(float3 normal, float3 viewDir, float roughness, float fresnel, float4 traced)
{
    float3 reflectionDir = reflect(-viewDir, normal);
    float3 radiance = SamplePrefiltered(prefilteredHandle, samplerHandle, reflectionDir, roughness) * IBL_EXPOSURE;
    if (traced.a > 0.0f)
    {
        radiance = lerp(radiance, traced.rgb, saturate(traced.a));
    }

    return radiance * fresnel;
}

// The water shading model: sky and sun reflected by the rippled surface, over what is under it refracted and absorbed
// on the way through the water and lit water scattered back, with foam on top. From below, the scene above shows
// through Snell's window and the rest reflects the water. See docs/water.md.
TransparentOutput ShadeWater(VSOutput input, bool isFrontFace, GpuMaterialData materialData)
{
    TransparentOutput output;

    // Without water bodies in the view the camera cannot be under water, so a back face is the far side of a closed
    // mesh, such as the material preview's sphere. The transparent pass writes no depth, so it would blend over the near side.
    if (isFrontFace == false && waterSceneValid == 0u)
    {
        discard;
    }

    WaterMaterialParams water = UnpackWaterMaterial(materialData);
    SamplerState sampler = GetSampler(materialData.samplerHandle);
    Texture2D<float4> foamTexture = GetTexture(materialData.albedoHandle);
    WaterSurfaceFrame frame = ComputeWaterSurfaceFrame(input, isFrontFace, materialData, water);
    DiscardOceanUnderHigherWater(input, frame.map);
    float3 normal = frame.normal;
    float3 geometricNormal = frame.geometricNormal;
    float2 uvFlow = frame.uvFlow;
    WaterMapSample map = frame.map;

    float surfaceDistance = length(input.worldPos);
    float3 viewDir = input.worldPos / max(surfaceDistance, 1e-4f) * -1.0f;
    float surfaceViewDepth = max(input.viewPos.z, nearPlane);
    float2 frameSize = float2(frameSizeX, frameSizeY);
    float2 screenUv = input.position.xy / frameSize;

    // Bend the view through the ripples, but not onto something in front of the water.
    float pathLength = 1.0e4f;
    float3 refracted = 0.0f.xxx;
    if (waterSceneValid != 0u)
    {
        float3 viewNormal = mul(float4(normal, 0.0f), viewMatrix).xyz;
        float sceneViewDepth = LoadWaterSceneDepth(int2(input.position.xy));
        pathLength = max(0.0f, surfaceDistance * (sceneViewDepth / surfaceViewDepth - 1.0f));
        float2 refractedUv = screenUv + float2(viewNormal.x, -viewNormal.y) * water.refractionStrength * saturate(pathLength * 0.5f);
        float refractedViewDepth = LoadWaterSceneDepth(int2(refractedUv * frameSize));
        if (refractedViewDepth < surfaceViewDepth)
        {
            refractedUv = screenUv;
        }
        else
        {
            sceneViewDepth = refractedViewDepth;
            pathLength = max(0.0f, surfaceDistance * (sceneViewDepth / surfaceViewDepth - 1.0f));
        }

        Texture2D<float4> sceneColor = GetTexture(waterSceneColorHandle);
        refracted = sceneColor.SampleLevel(sampler, refractedUv, 0.0f).rgb;
    }

    // Light reflected off the surface, alone: an albedo of zero leaves only the specular terms.
    SurfaceLightingInput surface = (SurfaceLightingInput)0;
    surface.worldPos = input.worldPos;
    surface.normal = normal;
    surface.albedo = 0.0f.xxx;
    surface.metallic = 0.0f;
    surface.roughness = saturate(materialData.metallicRoughness.y);
    surface.occlusion = 1.0f;
    surface.emissive = 0.0f.xxx;

    // Light arriving at the water, as a white rough surface would scatter it, for the water body and the foam.
    SurfaceLightingInput diffuse = surface;
    diffuse.normal = isFrontFace ? float3(0.0f, 1.0f, 0.0f) : float3(0.0f, -1.0f, 0.0f);
    diffuse.albedo = 1.0f.xxx;
    diffuse.roughness = 1.0f;
    float3 incoming = EvaluateWaterDirectionalLight(diffuse, viewDir) +
        EvaluateDiffuseImageBasedLighting(diffuse, irradianceHandle, samplerHandle, IBL_EXPOSURE);
    float3 scattered = materialData.baseColor.rgb * incoming;

    float cosView = dot(normal, viewDir);
    float fresnel = WaterFresnel(cosView, isFrontFace == false);
    float3 color;
    float alpha;
    if (isFrontFace)
    {
        float3 reflected = EvaluateWaterDirectionalLight(surface, viewDir) +
            EvaluateWaterEnvironmentReflection(
                normal,
                viewDir,
                surface.roughness,
                fresnel,
                LoadTracedReflection(input.position, input.instanceId, materialData));
        float3 transmittance = exp(-water.absorptionPerMeter * pathLength);
        float3 body = refracted * transmittance + scattered * (1.0f.xxx - transmittance);

        // The specular terms above carry their own Fresnel weight; the light through the surface loses its share.
        color = reflected + body * (1.0f - fresnel);

        float depthBelowSurface = pathLength * saturate(abs(dot(viewDir, geometricNormal)));
        float foam = GetWaterFoamCoverage(
            foamTexture,
            sampler,
            input.uv,
            uvFlow,
            map.valid ? map.foam : 0.0f,
            geometricNormal,
            depthBelowSurface,
            water,
            waterTimeSeconds,
            materialMipBias);
        color = lerp(color, incoming * 0.85f, foam);
        alpha = saturate(depthBelowSurface / water.shoreFadeMeters);
    }
    else
    {
        // Underneath, the underwater pass fogs the way to the surface; here the surface itself.
        float3 above = waterSceneValid != 0u ? refracted : scattered;
        color = above * (1.0f - fresnel) + scattered * fresnel;
        alpha = 1.0f;
    }

    if (isFrontFace && aerialPerspectiveEnabled != 0u)
    {
        float4 aerialPerspective = SampleAerialPerspective(aerialPerspectiveHandle, samplerHandle, screenUv, surfaceDistance);
        color = ApplyAerialPerspective(color, aerialPerspective, ComputeTransparentSunVisibility(input.worldPos, input.position.xy));
    }

    if (isFrontFace && fogEnabled != 0u)
    {
        float4 fog = SampleIntegratedFog(fogIntegratedHandle, samplerHandle, screenUv,
            input.viewPos.z, fogSliceCount, nearPlane, fogMaxDistance);
        color = color * fog.a + fog.rgb;
    }

    output.color = float4(color, alpha);
    output.reactive = float4(1.0f, 1.0f, 1.0f, alpha);
    return output;
}
#endif

#if defined(WOLF_REFLECTION_PREPASS)
// The reflection prepass: keeps the nearest surface of a material with traced reflections in each pixel, in front of
// the opaque scene, for the reflection pass to trace from. Back faces are left out: from below, water reflects itself,
// and the far side of glass is behind its near side.
ReflectionPrepassOutput fragmentShader(VSOutput input, bool isFrontFace : SV_IsFrontFace)
{
    ReflectionPrepassOutput output;
    if (input.instanceId == 0u || input.instanceId >= WOLF_MAX_INSTANCE_COUNT || isFrontFace == false)
    {
        discard;
    }

    GpuMaterialData materialData = ResolveFragmentMaterial(input.instanceId);
    if (HasTracedReflections(materialData) == false)
    {
        discard;
    }

    float opaqueDepth = GetTexture(reflectionOpaqueDepthHandle).Load(int3(int2(input.position.xy), 0)).r;
    if (input.position.z <= opaqueDepth)
    {
        discard;
    }

#if defined(WOLF_WATER)
    WaterSurfaceFrame frame = ComputeWaterSurfaceFrame(input, true, materialData, UnpackWaterMaterial(materialData));
    DiscardOceanUnderHigherWater(input, frame.map);
    float3 normal = frame.normal;
    float roughness = saturate(materialData.metallicRoughness.y);
#else
    float3 normal = ComputeStandardShadingNormal(input, true, materialData);
    SamplerState sampler = GetSampler(materialData.samplerHandle);
    float2 materialUv = input.uv * materialData.uvOffsetScale.zw + materialData.uvOffsetScale.xy;
    float4 ormSample = GetTexture(materialData.ormHandle).SampleBias(sampler, materialUv, materialMipBias);
    float roughness = saturate(ormSample.g * materialData.metallicRoughness.y);
    ClearCoat coat = GetMaterialClearCoat(materialData, ormSample.a);
    roughness = GetTracedRoughness(roughness, coat.strength, coat.roughness);
#endif

    output.normal = float4(normal * 0.5f + 0.5f, 1.0f);
    output.material = float4(float(input.instanceId), roughness, 0.0f, 0.0f);
    return output;
}
#else
TransparentOutput fragmentShader(VSOutput input, bool isFrontFace : SV_IsFrontFace)
{
    TransparentOutput output;
    if (input.instanceId >= WOLF_MAX_INSTANCE_COUNT)
    {
        output.color = float4(1.0f, 0.0f, 1.0f, 1.0f);
        output.reactive = 1.0f;
        return output;
    }

    GpuInstanceData instanceData = g_InstanceTable[input.instanceId];
    uint materialIndex = 0u;
    uint materialHandle = instanceData.materialHandle;
    if (IsPackedHandleValid(materialHandle))
    {
        uint candidateIndex = GetHandleIndex(materialHandle);
        uint candidateGeneration = GetHandleGeneration(materialHandle);
        if (candidateIndex < WOLF_MAX_MATERIAL_COUNT &&
            g_MaterialGenerations[candidateIndex] == candidateGeneration)
        {
            materialIndex = candidateIndex;
        }
    }

    GpuMaterialData materialData = g_MaterialTable[materialIndex];
#if defined(WOLF_WATER)
    return ShadeWater(input, isFrontFace, materialData);
#endif
    SamplerState sampler = GetSampler(materialData.samplerHandle);
    Texture2D<float4> albedoTex = GetTexture(materialData.albedoHandle);
    Texture2D<float4> ormTex = GetTexture(materialData.ormHandle);
    Texture2D<float4> emissiveTex = GetTexture(materialData.emissiveHandle);

    float2 materialUv = input.uv * materialData.uvOffsetScale.zw + materialData.uvOffsetScale.xy;
    float4 albedoSample = albedoTex.SampleBias(sampler, materialUv, materialMipBias);
    float4 ormSample = ormTex.SampleBias(sampler, materialUv, materialMipBias);
    float4 emissiveSample = emissiveTex.SampleBias(sampler, materialUv, materialMipBias);
    float3 emissive = emissiveSample.rgb * materialData.emissiveFactorIntensity.rgb * materialData.emissiveFactorIntensity.a;
    float3 normal = ComputeStandardShadingNormal(input, isFrontFace, materialData);

    ClearCoat coat = GetMaterialClearCoat(materialData, ormSample.a);
    SurfaceLightingInput surface = (SurfaceLightingInput)0;
    surface.worldPos = input.worldPos;
    surface.normal = normal;
    surface.albedo = (materialData.baseColor * albedoSample).rgb;
    surface.occlusion = saturate(ormSample.r);
    surface.roughness = saturate(ormSample.g * materialData.metallicRoughness.y);
    surface.metallic = saturate(ormSample.b * materialData.metallicRoughness.x);
    surface.emissive = emissive;
    surface.clearCoat = coat.strength;
    surface.clearCoatRoughness = coat.roughness;

    float3 viewDir = normalize(-input.worldPos);

    // The sun is the first directional light; the clouds shadow it.
    DirectionalLightData shadedDirectionalLights[MAX_DIRECTIONAL_LIGHTS] = directionalLights;
    if (directionalLightCount > 0u)
    {
        shadedDirectionalLights[0].colorIntensity.rgb *= SampleCloudShadow(cloudComposite, samplerHandle, input.worldPos);
    }

    float3 color = EvaluateDirectionalLights(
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

    uint2 pixel = uint2(input.position.xy);
    uint clusterIndex = ComputeClusterIndex(pixel, uint2(frameSizeX, frameSizeY), max(input.viewPos.z, nearPlane), nearPlane, farPlane);
    ClusterHeader header = g_ClusterHeaders[clusterIndex];

    uint pointLightIterations = min(header.count, CLUSTER_MAX_LIGHTS_PER_CLUSTER);
    for (uint i = 0u; i < pointLightIterations; ++i)
    {
        uint pointLightIndex = g_ClusterLightIndices[header.offset + i];
        color += EvaluatePointLight(surface, viewDir, g_PointLights[pointLightIndex]);
    }

    color += EvaluateTransparentIndirect(
        surface,
        viewDir,
        LoadTracedReflection(input.position, input.instanceId, materialData));
    color += EvaluateEmissive(surface, viewDir);

    // Atmosphere between the surface and the camera, then local fog in front of it.
    if (aerialPerspectiveEnabled != 0u)
    {
        float2 screenUv = input.position.xy / float2(frameSizeX, frameSizeY);
        float4 aerialPerspective = SampleAerialPerspective(aerialPerspectiveHandle, samplerHandle, screenUv, length(input.worldPos));
        color = ApplyAerialPerspective(color, aerialPerspective, ComputeTransparentSunVisibility(input.worldPos, input.position.xy));
    }

    if (fogEnabled != 0u)
    {
        float2 screenUv = input.position.xy / float2(frameSizeX, frameSizeY);
        float4 fog = SampleIntegratedFog(fogIntegratedHandle, samplerHandle, screenUv,
            input.viewPos.z, fogSliceCount, nearPlane, fogMaxDistance);
        color = color * fog.a + fog.rgb;
    }

    float alpha = saturate(materialData.baseColor.a * albedoSample.a);
    output.color = float4(color, alpha);
    // Alpha blending this white value produces accumulated transparent coverage.
    output.reactive = float4(1.0f, 1.0f, 1.0f, alpha);
    return output;
}
#endif
