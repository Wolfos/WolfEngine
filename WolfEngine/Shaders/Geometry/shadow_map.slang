#define WOLF_NO_RW_TEXTURES 1
import "../Common/common_bindless.slang";
import "../Common/draw_data.slang";
import "../Common/foliage_shading.slang";
import "../Common/wind.slang";
import "../Terrain/terrain_height_sampling.slang";

#define WOLF_MAX_INSTANCE_COUNT 1048576
#define WOLF_MAX_MATERIAL_COUNT 1048576

StructuredBuffer<GpuInstanceData> g_InstanceTable : register(t10);
StructuredBuffer<GpuMaterialData> g_MaterialTable : register(t11);
StructuredBuffer<GpuDrawArgs> g_DrawArgsTable : register(t12);
StructuredBuffer<uint> g_MaterialGenerations : register(t13);
// Instance ids of each batch's visible members, from the batch's draw args start onwards.
StructuredBuffer<uint> g_VisibleInstances : register(t9);
#ifdef WOLF_SHADOW_TERRAIN
StructuredBuffer<GpuTerrainMaterialData> g_TerrainMaterialTable : register(t14);
// Holds each terrain's tile indirection table after its layers.
StructuredBuffer<GpuTerrainLayerData> g_TerrainLayerTable : register(t15);
#endif

// Written per indirect command by the command signature's root constant rather than by any binding
// call, so each draw can find its own entry in the draw args table.
cbuffer DrawIndexParams : register(b1)
{
    uint drawIndex;
};

// Deliberately not b16: the graphics binding path resolves a register to an SRV before a CBV, and
// registers 10-16 are SRV registers, so a constant buffer declared there is bound as t16 and never
// reaches the shader. See D3D12RootBindings.
cbuffer CameraParams : register(b4)
{
    row_major float4x4 viewProjection0;
    row_major float4x4 viewProjection1;
    row_major float4x4 viewProjection2;
    float3 cameraPosition;
    float padding;
    // This frame's wind; see wind.slang.
    float4 windDirectionStrength;
    float4 windGustParams;
};

#ifndef WOLF_SHADOW_CASCADE_INDEX
#define WOLF_SHADOW_CASCADE_INDEX 0
#endif

struct VSInput
{
    // Keep UV at material attribute index 2 on Metal. Unused inputs are optimized out.
    float3 position : POSITION;
    float3 normal : NORMAL;
    float2 uv : TEXCOORD0;
    float4 tangent : TANGENT;
    uint instanceId : SV_InstanceID;
};

struct VSOutput
{
    float4 position : SV_Position;
#ifdef WOLF_ALPHA_CLIP
    float2 uv : TEXCOORD0;
    uint instanceId : TEXCOORD1;
#endif
};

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

#ifdef WOLF_SHADOW_TERRAIN
float2 GetTerrainUv(float2 baseUv, GpuInstanceData instanceData)
{
    return instanceData.terrainHeightmapUvScaleOffset.zw + baseUv * instanceData.terrainHeightmapUvScaleOffset.xy;
}

#endif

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
#ifdef WOLF_ALPHA_CLIP
        output.uv = float2(0.0f, 0.0f);
        output.instanceId = 0;
#endif
        return output;
    }

    GpuInstanceData instanceData = g_InstanceTable[instanceId];
#ifdef WOLF_ALPHA_CLIP
    float2 uv = input.uv;
#endif
    float3 localPosition = input.position;
#ifdef WOLF_SHADOW_TERRAIN
    {
        // The execution lane selects this variant; no per-vertex draw-kind branch is needed.
        uint materialIndex = ResolveMaterialIndex(instanceData.materialHandle);
        GpuTerrainMaterialData terrainData = g_TerrainMaterialTable[materialIndex];
        float2 terrainUv = GetTerrainUv(input.uv, instanceData);
#ifdef WOLF_ALPHA_CLIP
        uv = terrainUv;
#endif
        localPosition.x = instanceData.terrainChunkOriginSize.x + input.position.x * instanceData.terrainChunkOriginSize.z;
        int2 homeTile = GetTerrainChunkTile(terrainData, instanceData.terrainChunkOriginSize);
        TerrainHeightNeighborhood heights = LoadTerrainHeightNeighborhood(g_TerrainLayerTable, terrainData, homeTile);
        localPosition.y = ResolveTerrainVertexHeight(heights, terrainUv, input.position.y, instanceData);
        localPosition.z = instanceData.terrainChunkOriginSize.y + input.position.z * instanceData.terrainChunkOriginSize.w;
    }
#endif

    float4 worldPosition = mul(float4(localPosition, 1.0f), instanceData.world);
#ifndef WOLF_SHADOW_TERRAIN
    {
        GpuMaterialData vertexMaterial = g_MaterialTable[ResolveMaterialIndex(instanceData.materialHandle)];
        worldPosition.xyz += EvaluateWindOffset(
            worldPosition.xyz,
            GetWindInstanceOrigin(instanceData.world),
            GetMaterialWindMode(vertexMaterial),
            GetMaterialWindScales(vertexMaterial),
            MakeWindFrame(windDirectionStrength, windGustParams));
    }
#endif
    worldPosition.xyz -= cameraPosition;

    row_major float4x4 viewProjection = viewProjection0;
#if WOLF_SHADOW_CASCADE_INDEX == 1
    viewProjection = viewProjection1;
#elif WOLF_SHADOW_CASCADE_INDEX == 2
    viewProjection = viewProjection2;
#endif
    output.position = mul(worldPosition, viewProjection);
#ifdef WOLF_ALPHA_CLIP
    output.uv = uv;
    output.instanceId = instanceId;
#endif
    return output;
}

void fragmentShader(VSOutput input)
{
#ifdef WOLF_ALPHA_CLIP
    if (input.instanceId >= WOLF_MAX_INSTANCE_COUNT)
    {
        discard;
    }

    GpuInstanceData instanceData = g_InstanceTable[input.instanceId];
#ifdef WOLF_SHADOW_TERRAIN
    // A terrain chunk in the alpha-test lane has holes; the hole cells cast no shadow.
    GpuTerrainMaterialData terrainData = g_TerrainMaterialTable[ResolveMaterialIndex(instanceData.materialHandle)];
    if (IsTerrainHoleAt(
        g_TerrainLayerTable,
        terrainData,
        GetTerrainChunkTile(terrainData, instanceData.terrainChunkOriginSize),
        input.uv))
    {
        discard;
    }
#else
    uint materialIndex = 0;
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
    SamplerState sampler = GetSampler(materialData.samplerHandle);
    Texture2D<float4> albedoTex = GetTexture(materialData.albedoHandle);
    float2 materialUv = input.uv * materialData.uvOffsetScale.zw + materialData.uvOffsetScale.xy;
    float alpha = albedoTex.Sample(sampler, materialUv).a * materialData.baseColor.a;
    if (IsMaterialFoliage(materialData))
    {
        float coverage = albedoTex.SampleBias(sampler, materialUv, 2.0f).a * materialData.baseColor.a;
        alpha = FoliageShadowCoverage(alpha, coverage, materialData.shadingParams.x);
    }

    if (alpha < materialData.metallicRoughness.z)
    {
        discard;
    }
#endif
#endif
}
