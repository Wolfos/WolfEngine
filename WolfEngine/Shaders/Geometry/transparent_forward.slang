#define WOLF_NO_RW_TEXTURES 1
import "../Common/common_bindless.slang";
import "../Common/draw_data.slang";
import "../Common/wind.slang";
import "../Common/common_lighting.slang";
import "../Common/normal_decode.slang";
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
    /// The lit scene and its linear view depth as they were before transparents, for refraction and absorption.
    uint waterSceneColorHandle;
    uint waterSceneDepthHandle;
    float waterTimeSeconds;
    /// Non-zero when the scene copies exist. A view without water bodies, such as a material preview, has none, and
    /// water drawn there shades as deep water with nothing seen through it.
    uint waterSceneValid;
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
        shadowTexelSizeBiasStrength.w,
        shadowsEnabled,
        shadowMaxDistance);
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
    Texture2D<float4> normalTexture = GetTexture(materialData.normalHandle);

    float3 geometricNormal = normalize(input.normal);
    float3 tangent = normalize(input.tangent.xyz);
    float3 bitangent = normalize(cross(geometricNormal, tangent) * input.tangent.w);
    float3 absoluteWorldPos = input.worldPos + cameraPosition;
    WaterMapSample map = SampleWaterMap(waterMap, absoluteWorldPos.xz);
    float2 uvFlow = GetWaterUvFlow(map.valid ? map.flow : 0.0f.xx, geometricNormal, tangent, bitangent);

    float3 tangentNormal = SampleWaterFlowNormal(
        normalTexture,
        sampler,
        input.uv,
        uvFlow,
        water,
        materialData.metallicRoughness.w,
        waterTimeSeconds,
        materialMipBias);
    float3x3 tbn = float3x3(tangent, bitangent, geometricNormal);
    float3 normal = normalize(mul(tangentNormal, tbn));
    if (isFrontFace == false)
    {
        normal = -normal;
        geometricNormal = -geometricNormal;
    }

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
    SurfaceLightingInput surface;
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
            EvaluateSpecularImageBasedLighting(surface, viewDir, prefilteredHandle, brdfLutHandle, samplerHandle, IBL_EXPOSURE);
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
        color = ApplyAerialPerspective(color, aerialPerspective);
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
    // A double-sided lane rasterises back faces, whose interpolated normal still points away from the
    // viewer. Single-sided lanes cull them, so the flip only ever fires for geometry that asked for it.
    float3 normal = normalize(input.normal) * (isFrontFace ? 1.0f : -1.0f);

    SamplerState sampler = GetSampler(materialData.samplerHandle);
    Texture2D<float4> albedoTex = GetTexture(materialData.albedoHandle);
    Texture2D<float4> ormTex = GetTexture(materialData.ormHandle);
    Texture2D<float4> normalTex = GetTexture(materialData.normalHandle);
    Texture2D<float4> emissiveTex = GetTexture(materialData.emissiveHandle);

    float2 materialUv = input.uv * materialData.uvOffsetScale.zw + materialData.uvOffsetScale.xy;
    float4 albedoSample = albedoTex.SampleBias(sampler, materialUv, materialMipBias);
    float4 ormSample = ormTex.SampleBias(sampler, materialUv, materialMipBias);
    float3 tangentNormal = ApplyNormalMapScale(
        DecodeNormalMapSample(normalTex.SampleBias(sampler, materialUv, materialMipBias)),
        materialData.metallicRoughness.w);
    float4 emissiveSample = emissiveTex.SampleBias(sampler, materialUv, materialMipBias);
    float3 emissive = emissiveSample.rgb * materialData.emissiveFactorIntensity.rgb * materialData.emissiveFactorIntensity.a;

    float3 N = normal;
    float3 T = normalize(input.tangent.xyz);
    float3 B = normalize(cross(N, T) * input.tangent.w);
    float3x3 TBN = float3x3(T, B, N);
    normal = normalize(mul(tangentNormal, TBN));

    SurfaceLightingInput surface;
    surface.worldPos = input.worldPos;
    surface.normal = normal;
    surface.albedo = (materialData.baseColor * albedoSample).rgb;
    surface.occlusion = saturate(ormSample.r);
    surface.roughness = saturate(ormSample.g * materialData.metallicRoughness.y);
    surface.metallic = saturate(ormSample.b * materialData.metallicRoughness.x);
    surface.emissive = emissive;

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

    color += EvaluateImageBasedLighting(
        surface,
        viewDir,
        irradianceHandle,
        prefilteredHandle,
        brdfLutHandle,
        samplerHandle,
        IBL_EXPOSURE);
    color += surface.emissive;

    // Atmosphere between the surface and the camera, then local fog in front of it.
    if (aerialPerspectiveEnabled != 0u)
    {
        float2 screenUv = input.position.xy / float2(frameSizeX, frameSizeY);
        float4 aerialPerspective = SampleAerialPerspective(aerialPerspectiveHandle, samplerHandle, screenUv, length(input.worldPos));
        color = ApplyAerialPerspective(color, aerialPerspective);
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
