#define WOLF_NO_RW_TEXTURES 1
import "../Common/common_bindless.slang";
import "../Common/draw_data.slang";
import "../Common/normal_decode.slang";
import "terrain_layer_blend.slang";
import "terrain_height_sampling.slang";

#define WOLF_MAX_INSTANCE_COUNT 1048576
#define WOLF_MAX_MATERIAL_COUNT 1048576

StructuredBuffer<GpuInstanceData> g_InstanceTable : register(t10);
StructuredBuffer<GpuMaterialData> g_MaterialTable : register(t11);
StructuredBuffer<GpuDrawArgs> g_DrawArgsTable : register(t12);
StructuredBuffer<uint> g_MaterialGenerations : register(t13);
// Instance ids of each batch's visible members, from the batch's draw args start onwards.
StructuredBuffer<uint> g_VisibleInstances : register(t9);
StructuredBuffer<GpuTerrainMaterialData> g_TerrainMaterialTable : register(t14);
StructuredBuffer<GpuTerrainLayerData> g_TerrainLayerTable : register(t15);

// Written per indirect command by the command signature's root constant rather than by any binding
// call, so each draw can find its own entry in the draw args table.
cbuffer DrawIndexParams : register(b1)
{
    uint drawIndex;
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
    float3 normal : TEXCOORD0;
    float2 uv : TEXCOORD1;
    float4 tangent : TEXCOORD2;
    uint instanceId : TEXCOORD3;
    float4 currentClip : TEXCOORD4;
    float4 previousClip : TEXCOORD5;
    float3 worldPosition : TEXCOORD6;
};

struct PSOutput
{
    float4 albedo : SV_Target0;
    float4 normal : SV_Target1;
    float4 material : SV_Target2;
    float4 emissive : SV_Target3;
    float4 velocity : SV_Target4;
};

struct LayerSample
{
    float4 albedo;
    float3 normal;
    float metallic;
    float roughness;
    float occlusion;
    float height;
};

float2 GetTerrainUv(float2 baseUv, GpuInstanceData instanceData)
{
    return instanceData.terrainHeightmapUvScaleOffset.zw + baseUv * instanceData.terrainHeightmapUvScaleOffset.xy;
}

float2 GetTerrainWorldSize(GpuInstanceData instanceData)
{
    float sizeX = abs(instanceData.terrainHeightmapUvScaleOffset.x) > 1e-5f
        ? instanceData.terrainChunkOriginSize.z / instanceData.terrainHeightmapUvScaleOffset.x
        : instanceData.terrainChunkOriginSize.z;
    float sizeZ = abs(instanceData.terrainHeightmapUvScaleOffset.y) > 1e-5f
        ? instanceData.terrainChunkOriginSize.w / instanceData.terrainHeightmapUvScaleOffset.y
        : instanceData.terrainChunkOriginSize.w;
    return float2(max(sizeX, 0.001f), max(sizeZ, 0.001f));
}

float SampleTerrainHeight(float2 uv, GpuTerrainMaterialData terrainData)
{
    Texture2D<float4> heightmap = GetTexture(terrainData.heightmapHandle);
    uint width = 1;
    uint height = 1;
    heightmap.GetDimensions(width, height);
    return SampleTerrainHeightBicubic(heightmap, width, height, uv, terrainData.heightScale);
}

float3 ComputeTerrainLocalNormal(float2 uv, GpuInstanceData instanceData, GpuTerrainMaterialData terrainData)
{
    Texture2D<float4> heightmap = GetTexture(terrainData.heightmapHandle);
    uint width = 1;
    uint height = 1;
    heightmap.GetDimensions(width, height);
    float2 texel = float2(
        width > 1 ? 1.0f / (width - 1) : 0.0f,
        height > 1 ? 1.0f / (height - 1) : 0.0f);
    float left = SampleTerrainHeight(uv - float2(texel.x, 0.0f), terrainData);
    float right = SampleTerrainHeight(uv + float2(texel.x, 0.0f), terrainData);
    float down = SampleTerrainHeight(uv - float2(0.0f, texel.y), terrainData);
    float up = SampleTerrainHeight(uv + float2(0.0f, texel.y), terrainData);
    float2 terrainWorldSize = GetTerrainWorldSize(instanceData);
    float spacingX = terrainWorldSize.x / max(width - 1, 1);
    float spacingZ = terrainWorldSize.y / max(height - 1, 1);
    float3 tangentX = float3(max(spacingX * 2.0f, 0.001f), right - left, 0.0f);
    float3 tangentZ = float3(0.0f, up - down, max(spacingZ * 2.0f, 0.001f));
    return normalize(cross(tangentZ, tangentX));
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
        output.normal = float3(0.0f, 1.0f, 0.0f);
        output.uv = float2(0.0f, 0.0f);
        output.tangent = float4(1.0f, 0.0f, 0.0f, 1.0f);
        output.instanceId = 0;
        output.currentClip = output.position;
        output.previousClip = output.position;
        output.worldPosition = float3(0.0f, 0.0f, 0.0f);
        return output;
    }

    GpuInstanceData instanceData = g_InstanceTable[instanceId];
    uint materialIndex = ResolveMaterialIndex(instanceData.materialHandle);
    GpuTerrainMaterialData terrainData = g_TerrainMaterialTable[materialIndex];
    float2 terrainUv = GetTerrainUv(input.uv, instanceData);
    float3 localPosition;
    localPosition.x = instanceData.terrainChunkOriginSize.x + input.position.x * instanceData.terrainChunkOriginSize.z;
    localPosition.y = SampleTerrainHeight(terrainUv, terrainData) + input.position.y;
    localPosition.z = instanceData.terrainChunkOriginSize.y + input.position.z * instanceData.terrainChunkOriginSize.w;
    float3 localNormal = ComputeTerrainLocalNormal(terrainUv, instanceData, terrainData);
    float3 localTangent = float3(1.0f, 0.0f, 0.0f);
    float4 absoluteWorldPosition = mul(float4(localPosition, 1.0f), instanceData.world);
    float4 worldPosition = absoluteWorldPosition;
    float4 previousWorldPosition = mul(float4(localPosition, 1.0f), instanceData.previousWorld);
    worldPosition.xyz -= cameraPosition;
    previousWorldPosition.xyz -= previousCameraPosition;
    float4 worldNormal = mul(float4(localNormal, 0.0f), instanceData.world);
    float3 worldTangent = mul(float4(localTangent, 0.0f), instanceData.world).xyz;

    output.position = mul(worldPosition, viewProjection);
    output.currentClip = mul(worldPosition, unjitteredViewProjection);
    output.previousClip = mul(previousWorldPosition, previousViewProjection);
    output.normal = normalize(worldNormal.xyz);
    output.uv = terrainUv;
    output.tangent = float4(normalize(worldTangent), input.tangent.w);
    output.instanceId = instanceId;
    output.worldPosition = absoluteWorldPosition.xyz;
    return output;
}

float2 ClipToPixel(float4 clipPosition, uint2 frameSize)
{
    float invW = abs(clipPosition.w) > 1e-5f ? rcp(clipPosition.w) : 0.0f;
    float2 ndc = clipPosition.xy * invW;
    return float2(
        (ndc.x * 0.5f + 0.5f) * frameSize.x,
        (-ndc.y * 0.5f + 0.5f) * frameSize.y);
}

/// View-space depth of a clip position: clip w, for a left-handed perspective projection. The velocity
/// target is a half float, so it stores the previous frame's view depth rather than device depth: view depth
/// keeps its relative precision at any distance, where device depth near 1 cannot tell surfaces metres apart.
float ClipToViewDepth(float4 clipPosition)
{
    return clipPosition.w;
}

uint ResolveMaterialIndex(uint materialHandle)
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

// World-position derivatives taken once at the top of the pixel shader, in uniform control flow, and
// scaled so that sampling with them picks the same mip SampleBias(materialMipBias) would. Each
// projection's UV is linear in world position, so its UV gradients are the same projection of these.
// Explicit gradients are what make it legal to branch around projections and layers.
struct TriplanarGradients
{
    float3 dPdx;
    float3 dPdy;
};

TriplanarGradients ComputeTriplanarGradients(float3 worldPosition)
{
    float mipScale = exp2(materialMipBias);
    TriplanarGradients gradients;
    gradients.dPdx = ddx(worldPosition) * mipScale;
    gradients.dPdy = ddy(worldPosition) * mipScale;
    return gradients;
}

float2 GetTriplanarUvX(float3 worldPosition, float layerScale)
{
    return worldPosition.zy / max(layerScale, 0.001f);
}

float2 GetTriplanarUvY(float3 worldPosition, float layerScale)
{
    return worldPosition.xz / max(layerScale, 0.001f);
}

float2 GetTriplanarUvZ(float3 worldPosition, float layerScale)
{
    return worldPosition.xy / max(layerScale, 0.001f);
}

float4 SampleTriplanarProjectionX(Texture2D<float4> texture, SamplerState samplerState, float3 worldPosition, TriplanarGradients gradients, float layerScale)
{
    return texture.SampleGrad(samplerState, GetTriplanarUvX(worldPosition, layerScale),
        GetTriplanarUvX(gradients.dPdx, layerScale), GetTriplanarUvX(gradients.dPdy, layerScale));
}

float4 SampleTriplanarProjectionY(Texture2D<float4> texture, SamplerState samplerState, float3 worldPosition, TriplanarGradients gradients, float layerScale)
{
    return texture.SampleGrad(samplerState, GetTriplanarUvY(worldPosition, layerScale),
        GetTriplanarUvY(gradients.dPdx, layerScale), GetTriplanarUvY(gradients.dPdy, layerScale));
}

float4 SampleTriplanarProjectionZ(Texture2D<float4> texture, SamplerState samplerState, float3 worldPosition, TriplanarGradients gradients, float layerScale)
{
    return texture.SampleGrad(samplerState, GetTriplanarUvZ(worldPosition, layerScale),
        GetTriplanarUvZ(gradients.dPdx, layerScale), GetTriplanarUvZ(gradients.dPdy, layerScale));
}

// Projections the weights dropped are not sampled at all; see ComputeTerrainTriplanarWeights.
float4 SampleTriplanarFloat4(uint textureHandle, SamplerState samplerState, float3 worldPosition, float3 weights, TriplanarGradients gradients, float layerScale)
{
    Texture2D<float4> texture = GetTexture(textureHandle);
    float4 result = 0.0f.xxxx;
    [branch]
    if (weights.x > 0.0f)
    {
        result += SampleTriplanarProjectionX(texture, samplerState, worldPosition, gradients, layerScale) * weights.x;
    }
    [branch]
    if (weights.y > 0.0f)
    {
        result += SampleTriplanarProjectionY(texture, samplerState, worldPosition, gradients, layerScale) * weights.y;
    }
    [branch]
    if (weights.z > 0.0f)
    {
        result += SampleTriplanarProjectionZ(texture, samplerState, worldPosition, gradients, layerScale) * weights.z;
    }
    return result;
}

float NonZeroSign(float value)
{
    return value < 0.0f ? -1.0f : 1.0f;
}

float3 DecodeTriplanarNormal(uint normalHandle, SamplerState samplerState, float3 worldPosition, float3 geometryNormal, float3 weights, TriplanarGradients gradients, float layerScale)
{
    Texture2D<float4> texture = GetTexture(normalHandle);
    float3 axisSign = float3(
        NonZeroSign(geometryNormal.x),
        NonZeroSign(geometryNormal.y),
        NonZeroSign(geometryNormal.z));
    float3 result = 0.0f.xxx;
    [branch]
    if (weights.x > 0.0f)
    {
        float3 normalX = DecodeNormalMapSample(SampleTriplanarProjectionX(texture, samplerState, worldPosition, gradients, layerScale));
        result += normalize(float3(normalX.z * axisSign.x, normalX.y, normalX.x)) * weights.x;
    }
    [branch]
    if (weights.y > 0.0f)
    {
        float3 normalY = DecodeNormalMapSample(SampleTriplanarProjectionY(texture, samplerState, worldPosition, gradients, layerScale));
        result += normalize(float3(normalY.x, normalY.z * axisSign.y, normalY.y)) * weights.y;
    }
    [branch]
    if (weights.z > 0.0f)
    {
        float3 normalZ = DecodeNormalMapSample(SampleTriplanarProjectionZ(texture, samplerState, worldPosition, gradients, layerScale));
        result += normalize(float3(normalZ.x, normalZ.y, normalZ.z * axisSign.z)) * weights.z;
    }
    return normalize(result);
}

// geometryNormal must already be normalised; triplanarWeights come from it.
LayerSample SampleTriplanarLayer(
    float3 worldPosition,
    float3 geometryNormal,
    float3 triplanarWeights,
    TriplanarGradients gradients,
    uint albedoHandle,
    uint normalHandle,
    uint ormHandle,
    uint heightHandle,
    uint hasHeightMap,
    uint hasNormalMap,
    uint hasOrmMap,
    float layerScale,
    GpuTerrainMaterialData terrainData)
{
    SamplerState samplerState = GetSampler(terrainData.layerSamplerHandle);
    LayerSample sample;
    sample.albedo = SampleTriplanarFloat4(albedoHandle, samplerState, worldPosition, triplanarWeights, gradients, layerScale);
    float4 orm = hasOrmMap != 0u
        ? SampleTriplanarFloat4(ormHandle, samplerState, worldPosition, triplanarWeights, gradients, layerScale)
        : float4(0.0f, 1.0f, 0.0f, 1.0f);
    float heightValue = 0.5f;
    if (hasHeightMap != 0)
    {
        heightValue = SampleTriplanarFloat4(heightHandle, samplerState, worldPosition, triplanarWeights, gradients, layerScale).r;
    }

    sample.normal = hasNormalMap != 0u
        ? DecodeTriplanarNormal(normalHandle, samplerState, worldPosition, geometryNormal, triplanarWeights, gradients, layerScale)
        : geometryNormal;
    sample.occlusion = saturate(orm.r);
    sample.roughness = saturate(orm.g);
    sample.metallic = saturate(orm.b);
    sample.height = saturate(heightValue);
    return sample;
}

PSOutput fragmentShader(VSOutput input)
{
    PSOutput output;
    if (input.instanceId >= WOLF_MAX_INSTANCE_COUNT)
    {
        output.albedo = float4(1.0f, 0.0f, 1.0f, 1.0f);
        output.normal = float4(0.5f, 0.5f, 1.0f, 1.0f);
        output.material = float4(0.0f, 1.0f, 1.0f, 1.0f);
        output.emissive = float4(0.0f, 0.0f, 0.0f, 1.0f);
        output.velocity = float4(0.0f, 0.0f, ClipToViewDepth(input.currentClip), 1.0f);
        return output;
    }

    GpuInstanceData instanceData = g_InstanceTable[input.instanceId];
    uint materialIndex = ResolveMaterialIndex(instanceData.materialHandle);
    GpuTerrainMaterialData terrainData = g_TerrainMaterialTable[materialIndex];

    TerrainLayerBlend blend = SampleTerrainLayerBlend(
        GetTexture(terrainData.layerIndexMapHandle),
        GetTexture(terrainData.layerWeightMapHandle),
        g_TerrainLayerTable,
        input.uv,
        input.normal,
        terrainData);
    blend.weights = MaskInactiveTerrainLayers(blend.weights, terrainData.layerCount);
    // Everything that needs derivatives is computed here, before the per-layer and per-projection
    // branches below.
    TriplanarGradients gradients = ComputeTriplanarGradients(input.worldPosition);
    float3 geometryNormal = normalize(input.normal);
    float3 triplanarWeights = ComputeTerrainTriplanarWeights(geometryNormal);
    LayerSample layerSamples[4];
    [unroll]
    for (uint i = 0; i < 4; i++)
    {
        layerSamples[i] = (LayerSample)0;
        uint layerIndex = min(blend.indices[i], max(terrainData.layerCount, 1u) - 1u);
        if (blend.weights[i] <= 0.0f || layerIndex >= terrainData.layerCount)
        {
            continue;
        }

        GpuTerrainLayerData layerData = g_TerrainLayerTable[terrainData.layerStart + layerIndex];
        layerSamples[i] = SampleTriplanarLayer(
            input.worldPosition,
            geometryNormal,
            triplanarWeights,
            gradients,
            layerData.albedoHandle,
            layerData.normalHandle,
            layerData.ormHandle,
            layerData.heightHandle,
            layerData.hasHeight,
            layerData.hasNormal,
            layerData.hasOrm,
            layerData.scale,
            terrainData);
    }

    float4 heights = float4(
        layerSamples[0].height,
        layerSamples[1].height,
        layerSamples[2].height,
        layerSamples[3].height);
    float4 weights = ResolveTerrainHeightBlendWeights(
        blend.weights,
        heights,
        terrainData.heightBlendSharpness);

    float4 albedo = layerSamples[0].albedo * weights.x +
                    layerSamples[1].albedo * weights.y +
                    layerSamples[2].albedo * weights.z +
                    layerSamples[3].albedo * weights.w;
    float3 normal = normalize(layerSamples[0].normal * weights.x +
                              layerSamples[1].normal * weights.y +
                              layerSamples[2].normal * weights.z +
                              layerSamples[3].normal * weights.w);
    float metallic = saturate(layerSamples[0].metallic * weights.x +
                              layerSamples[1].metallic * weights.y +
                              layerSamples[2].metallic * weights.z +
                              layerSamples[3].metallic * weights.w);
    float roughness = saturate(layerSamples[0].roughness * weights.x +
                               layerSamples[1].roughness * weights.y +
                               layerSamples[2].roughness * weights.z +
                               layerSamples[3].roughness * weights.w);
    float occlusion = saturate(layerSamples[0].occlusion * weights.x +
                               layerSamples[1].occlusion * weights.y +
                               layerSamples[2].occlusion * weights.z +
                               layerSamples[3].occlusion * weights.w);

    output.albedo = albedo;
    output.normal = float4(normal * 0.5f + 0.5f, 1.0f);
    output.material = float4(occlusion, roughness, metallic, 0.0f);
    output.emissive = float4(0.0f, 0.0f, 0.0f, 1.0f);

    uint2 frameSize = uint2(max(frameSizeX, 1u), max(frameSizeY, 1u));
    float2 currentPixel = ClipToPixel(input.currentClip, frameSize);
    float2 previousPixel = ClipToPixel(input.previousClip, frameSize);
    float previousViewDepth = ClipToViewDepth(input.previousClip);
    output.velocity = float4(previousPixel - currentPixel, previousViewDepth, 1.0f);
    return output;
}
