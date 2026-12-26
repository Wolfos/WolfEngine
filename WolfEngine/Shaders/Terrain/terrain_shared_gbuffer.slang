#define WOLF_NO_RW_TEXTURES 1
import "../Common/common_bindless.slang";
import "../Common/draw_data.slang";
import "../Common/normal_decode.slang";
import "terrain_layer_blend.slang";
import "terrain_height_sampling.slang";
#ifdef WOLF_GLINTS
import "../Common/glints.slang";
#endif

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
    // Unused here: the G-buffer passes share one buffer.
    float4 windDirectionStrength;
    float4 windGustParams;
    float4 previousWindDirectionStrength;
    float4 previousWindGustParams;
    // The direction toward the sun, and one, or zero without a sun. The sun is the first directional light.
    float4 sunDirection;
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
#ifdef WOLF_GLINTS
    float3 cameraRelativePosition : TEXCOORD7;
#endif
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

// The size of the chunk's tile, from the chunk's extent and its share of the tile's uv.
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
#ifdef WOLF_GLINTS
        output.cameraRelativePosition = float3(0.0f, 0.0f, 0.0f);
#endif
        return output;
    }

    GpuInstanceData instanceData = g_InstanceTable[instanceId];
    uint materialIndex = ResolveMaterialIndex(instanceData.materialHandle);
    GpuTerrainMaterialData terrainData = g_TerrainMaterialTable[materialIndex];
    float2 terrainUv = GetTerrainUv(input.uv, instanceData);
    int2 homeTile = GetTerrainChunkTile(terrainData, instanceData.terrainChunkOriginSize);
    TerrainHeightNeighborhood heights = LoadTerrainHeightNeighborhood(g_TerrainLayerTable, terrainData, homeTile);
    float3 localPosition;
    localPosition.x = instanceData.terrainChunkOriginSize.x + input.position.x * instanceData.terrainChunkOriginSize.z;
    localPosition.y = ResolveTerrainVertexHeight(heights, terrainUv, input.position.y, instanceData);
    localPosition.z = instanceData.terrainChunkOriginSize.y + input.position.z * instanceData.terrainChunkOriginSize.w;
    // The vertex normal only carries the surface where the pixel shader's normal map is undersampled, far away. The map
    // gives it in one read; the heights take four around a sample and sixty-four off one.
    TerrainTileEntry homeEntry = LoadTerrainTileEntry(g_TerrainLayerTable, terrainData, homeTile);
    float3 localNormal;
    [branch]
    if (homeEntry.hasNormalMap)
    {
        float2 gradient = GetTexture(homeEntry.normalMapHandle).SampleLevel(
            GetSampler(terrainData.heightmapSamplerHandle),
            GetTerrainNormalMapUv(terrainUv, heights.width, heights.height),
            0.0f).rg;
        localNormal = TerrainNormalFromGradient(gradient, terrainData.heightScale, GetTerrainTileSize(terrainData));
    }
    else
    {
        localNormal = ComputeTerrainNormalTiled(heights, terrainUv, GetTerrainWorldSize(instanceData));
    }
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
#ifdef WOLF_GLINTS
    output.cameraRelativePosition = worldPosition.xyz;
#endif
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

/// Blends each projection's normal map onto the ground's normal by adding their slopes (whiteout blending). The map
/// alone would point the normal along the projection's axis whatever the slope, so hills would shade as flat ground and
/// their specular would switch off above eye level, in a hard line at the horizon. A flat map returns geometryNormal.
float3 DecodeTriplanarNormal(uint normalHandle, SamplerState samplerState, float3 worldPosition, float3 geometryNormal, float3 weights, TriplanarGradients gradients, float layerScale)
{
    Texture2D<float4> texture = GetTexture(normalHandle);
    float3 result = 0.0f.xxx;
    [branch]
    if (weights.x > 0.0f)
    {
        float3 normalX = DecodeNormalMapSample(SampleTriplanarProjectionX(texture, samplerState, worldPosition, gradients, layerScale));
        result += normalize(float3(
            normalX.z * geometryNormal.x,
            normalX.y + geometryNormal.y,
            normalX.x + geometryNormal.z)) * weights.x;
    }
    [branch]
    if (weights.y > 0.0f)
    {
        float3 normalY = DecodeNormalMapSample(SampleTriplanarProjectionY(texture, samplerState, worldPosition, gradients, layerScale));
        result += normalize(float3(
            normalY.x + geometryNormal.x,
            normalY.z * geometryNormal.y,
            normalY.y + geometryNormal.z)) * weights.y;
    }
    [branch]
    if (weights.z > 0.0f)
    {
        float3 normalZ = DecodeNormalMapSample(SampleTriplanarProjectionZ(texture, samplerState, worldPosition, gradients, layerScale));
        result += normalize(float3(
            normalZ.x + geometryNormal.x,
            normalZ.y + geometryNormal.y,
            normalZ.z * geometryNormal.z)) * weights.z;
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
    // A layer without an ORM map is unoccluded, fully rough and not metallic. Occlusion 0 here would take every bit
    // of sky and bounce light off the terrain and leave its shadows black.
    float4 orm = hasOrmMap != 0u
        ? SampleTriplanarFloat4(ormHandle, samplerState, worldPosition, triplanarWeights, gradients, layerScale)
        : float4(1.0f, 1.0f, 0.0f, 1.0f);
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

#ifdef WOLF_GLINTS
/// The sun's glints on the terrain, as EvaluateGlints returns them. Of the layers with glints, the one that covers the
/// most of the pixel sets their flakes, and what all of them cover sets how far they show.
float EvaluateTerrainGlints(
    VSOutput input,
    GpuTerrainMaterialData terrainData,
    TerrainLayerBlend blend,
    float4 weights,
    float3 geometryNormal,
    float3 normal,
    float roughness)
{
    // Taken before any branch, where every pixel of a quad takes them.
    float3 worldDdx = ddx(input.cameraRelativePosition);
    float3 worldDdy = ddy(input.cameraRelativePosition);

    float coverage = 0.0f;
    float largestWeight = 0.0f;
    uint packed = 0u;
    [unroll]
    for (uint i = 0u; i < 4u; ++i)
    {
        if (weights[i] <= 0.0f || blend.indices[i] >= terrainData.layerCount)
        {
            continue;
        }

        uint layerGlints = g_TerrainLayerTable[terrainData.layerStart + blend.indices[i]].glints;
        if (layerGlints == 0u)
        {
            continue;
        }

        coverage += weights[i];
        if (weights[i] > largestWeight)
        {
            largestWeight = weights[i];
            packed = layerGlints;
        }
    }

    [branch]
    if (coverage <= 0.0f || sunDirection.w <= 0.0f)
    {
        return 1.0f;
    }

    // Flakes lie on the axis plane the surface faces most. Where that plane changes the pattern does too, which does not
    // show in noise. Positions within the tile stay precise far from the world's origin.
    float2 tilePosition = input.uv * GetTerrainTileSize(terrainData);
    float3 facing = abs(geometryNormal);
    GlintSurface surface;
    if (facing.y >= facing.x && facing.y >= facing.z)
    {
        surface.position = tilePosition;
        surface.positionDdx = worldDdx.xz;
        surface.positionDdy = worldDdy.xz;
    }
    else if (facing.x >= facing.z)
    {
        surface.position = float2(tilePosition.y, input.worldPosition.y);
        surface.positionDdx = worldDdx.zy;
        surface.positionDdy = worldDdy.zy;
    }
    else
    {
        surface.position = float2(tilePosition.x, input.worldPosition.y);
        surface.positionDdx = worldDdx.xy;
        surface.positionDdy = worldDdy.xy;
    }

    float3 tangent = abs(normal.x) < 0.9f ? float3(1.0f, 0.0f, 0.0f) : float3(0.0f, 0.0f, 1.0f);
    surface.worldDdx = worldDdx;
    surface.worldDdy = worldDdy;
    surface.normal = normal;
    surface.tangent = normalize(tangent - normal * dot(tangent, normal));
    surface.viewDirection = -normalize(input.cameraRelativePosition);
    surface.roughness = roughness;
    return lerp(1.0f, EvaluateGlints(UnpackGlints(packed), surface, sunDirection.xyz), saturate(coverage));
}
#endif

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
    int2 homeTile = GetTerrainChunkTile(terrainData, instanceData.terrainChunkOriginSize);
#ifdef WOLF_ALPHA_CLIP
    // Only chunks with a hole in them draw in the alpha-test lane, so the rest of the terrain keeps early depth testing.
    if (IsTerrainHoleAt(g_TerrainLayerTable, terrainData, homeTile, input.uv))
    {
        discard;
    }
#endif

    // Everything that needs derivatives is computed here, before the normal map, per-layer and per-projection
    // branches below.
    TriplanarGradients gradients = ComputeTriplanarGradients(input.worldPosition);
    float2 heightmapSpan = float2(max(terrainData.heightmapWidth, 2u) - 1u, max(terrainData.heightmapHeight, 2u) - 1u);
    float2 sampleUv = input.uv * heightmapSpan;
    float samplesPerPixel = max(length(ddx(sampleUv)), length(ddy(sampleUv)));

    float3 geometryNormal = normalize(input.normal);
    TerrainTileEntry homeEntry = LoadTerrainTileEntry(g_TerrainLayerTable, terrainData, homeTile);
    // The normal map has no mips, so it is only taken where a heightmap sample covers about a pixel or more, which at
    // 1080p is the first kilometre or so of a terrain with a sample a metre. Further out it would shimmer, and the
    // normal fades to the vertex's, which there reads the same map at vertices spread wider than pixels.
    float normalMapWeight = saturate((3.0f - samplesPerPixel) * 0.5f);
    [branch]
    if (homeEntry.hasNormalMap && normalMapWeight > 0.0f)
    {
        float2 normalGradient = GetTexture(homeEntry.normalMapHandle).SampleLevel(
            GetSampler(terrainData.heightmapSamplerHandle),
            GetTerrainNormalMapUv(input.uv, int(terrainData.heightmapWidth), int(terrainData.heightmapHeight)),
            0.0f).rg;
        float3 localNormal = TerrainNormalFromGradient(normalGradient, terrainData.heightScale, GetTerrainTileSize(terrainData));
        float3 pixelNormal = normalize(mul(float4(localNormal, 0.0f), instanceData.world).xyz);
        geometryNormal = normalize(lerp(geometryNormal, pixelNormal, normalMapWeight));
    }

    TerrainLayerBlend blend = SampleTerrainLayerBlendTiled(
        g_TerrainLayerTable,
        terrainData,
        homeTile,
        input.uv,
        geometryNormal);
    blend.weights = MaskInactiveTerrainLayers(blend.weights, terrainData.layerCount);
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
#ifdef WOLF_GLINTS
    output.emissive.a = EvaluateTerrainGlints(input, terrainData, blend, weights, geometryNormal, normal, roughness);
#endif

    uint2 frameSize = uint2(max(frameSizeX, 1u), max(frameSizeY, 1u));
    float2 currentPixel = ClipToPixel(input.currentClip, frameSize);
    float2 previousPixel = ClipToPixel(input.previousClip, frameSize);
    float previousViewDepth = ClipToViewDepth(input.previousClip);
    output.velocity = float4(previousPixel - currentPixel, previousViewDepth, 1.0f);
    return output;
}
