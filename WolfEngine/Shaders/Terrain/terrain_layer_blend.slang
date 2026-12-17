import "../Common/common_bindless.slang";
import "../Common/draw_data.slang";
import "terrain_height_sampling.slang";

// Terrain layer resolution shared by the g-buffer pass and the DDGI trace. Both turn layer-map
// texels into the same four-slot blend and they have to agree: when they drift apart a slope is lit
// as rock while its bounce lighting is gathered from sand. The layer table and the layer maps are
// parameters because each pass binds them to its own registers.

struct TerrainLayerBlend
{
    uint4 indices;
    float4 weights;
};

// Triplanar projections whose share falls under this cutoff are dropped and the rest renormalised.
// Subtracting the cutoff instead of clamping at it keeps every weight continuous, so a projection
// fades out rather than popping at a threshold. On slopes up to roughly 25 degrees only the top-down
// projection survives, which is what lets the samplers skip the other two.
static const float TERRAIN_TRIPLANAR_WEIGHT_CUTOFF = 0.05f;

// Shared by the g-buffer pass and the ray-traced hit shading so both read the same projections.
float3 ComputeTerrainTriplanarWeights(float3 worldNormal)
{
    float3 weights = pow(abs(worldNormal), 4.0f);
    float sum = weights.x + weights.y + weights.z;
    if (sum <= 1e-5f)
    {
        return float3(0.0f, 1.0f, 0.0f);
    }

    // The largest share is at least a third, so something always survives the cutoff.
    weights = max(weights / sum - TERRAIN_TRIPLANAR_WEIGHT_CUTOFF, 0.0f);
    return weights / (weights.x + weights.y + weights.z);
}

void AddTerrainLayerContribution(inout TerrainLayerBlend blend, uint layerIndex, float contribution)
{
    if (contribution <= 0.0f)
    {
        return;
    }

    [unroll]
    for (uint slot = 0u; slot < 4u; slot++)
    {
        if (blend.weights[slot] > 0.0f && blend.indices[slot] == layerIndex)
        {
            blend.weights[slot] += contribution;
            return;
        }
    }

    uint minSlot = 0u;
    float minWeight = blend.weights.x;
    [unroll]
    for (uint slot = 0u; slot < 4u; slot++)
    {
        if (blend.weights[slot] <= 0.0f)
        {
            blend.indices[slot] = layerIndex;
            blend.weights[slot] = contribution;
            return;
        }

        if (blend.weights[slot] < minWeight)
        {
            minWeight = blend.weights[slot];
            minSlot = slot;
        }
    }

    // Only four layers fit; the weakest one loses its slot to anything stronger.
    if (contribution > minWeight)
    {
        blend.indices[minSlot] = layerIndex;
        blend.weights[minSlot] = contribution;
    }
}

// An auto layer fades in across a band centred on its minimum slope instead of switching at the
// exact threshold, so the transition reads like a hand-painted stroke and leaves neighbouring layers
// weighted for the height blend the callers apply.
float ComputeTerrainAutoLayerActivation(float slopeDegrees, float minimumSlopeDegrees, float blendDegrees)
{
    if (minimumSlopeDegrees <= 0.0f)
    {
        return 1.0f;
    }

    if (blendDegrees <= 1e-4f)
    {
        return slopeDegrees >= minimumSlopeDegrees ? 1.0f : 0.0f;
    }

    return smoothstep(minimumSlopeDegrees - blendDegrees, minimumSlopeDegrees + blendDegrees, slopeDegrees);
}

void AddTerrainAutoLayerContributions(
    inout TerrainLayerBlend blend,
    StructuredBuffer<GpuTerrainLayerData> layerTable,
    float contribution,
    float3 terrainNormal,
    GpuTerrainMaterialData terrainData)
{
    uint layerCount = max(terrainData.layerCount, 1u);
    float slopeDegrees = degrees(acos(saturate(normalize(terrainNormal).y)));
    float blendDegrees = max(terrainData.autoMaterialBlendDegrees, 0.0f);

    uint isAuto[4];
    float minimumSlopes[4];
    float activations[4];
    [unroll]
    for (uint layerIndex = 0u; layerIndex < 4u; layerIndex++)
    {
        isAuto[layerIndex] = 0u;
        minimumSlopes[layerIndex] = 0.0f;
        activations[layerIndex] = 0.0f;
        if (layerIndex >= layerCount)
        {
            continue;
        }

        GpuTerrainLayerData layer = layerTable[terrainData.layerStart + layerIndex];
        if (layer.autoMaterial == 0u)
        {
            continue;
        }

        isAuto[layerIndex] = 1u;
        minimumSlopes[layerIndex] = layer.useMinimumSlope != 0u ? clamp(layer.minimumSlopeDegrees, 0.0f, 90.0f) : 0.0f;
        activations[layerIndex] = ComputeTerrainAutoLayerActivation(slopeDegrees, minimumSlopes[layerIndex], blendDegrees);
    }

    // Composite steepest-first: each layer only keeps the coverage the steeper layers leave behind,
    // which sums to one without having to sort the layers by threshold.
    float assigned = 0.0f;
    [unroll]
    for (uint layerIndex = 0u; layerIndex < 4u; layerIndex++)
    {
        if (isAuto[layerIndex] == 0u)
        {
            continue;
        }

        float layerWeight = activations[layerIndex];
        [unroll]
        for (uint otherIndex = 0u; otherIndex < 4u; otherIndex++)
        {
            if (otherIndex == layerIndex || isAuto[otherIndex] == 0u)
            {
                continue;
            }

            if (minimumSlopes[otherIndex] > minimumSlopes[layerIndex])
            {
                layerWeight *= 1.0f - activations[otherIndex];
            }
            else if (minimumSlopes[otherIndex] == minimumSlopes[layerIndex] && otherIndex < layerIndex)
            {
                // Layers sharing a threshold cannot be ordered, so the first one still wins outright.
                layerWeight = 0.0f;
            }
        }

        AddTerrainLayerContribution(blend, layerIndex, layerWeight * contribution);
        assigned += layerWeight;
    }

    // Slopes below every auto threshold, and layer sets without any auto layer at all, fall back to
    // layer zero.
    float residual = saturate(1.0f - assigned);
    AddTerrainLayerContribution(blend, 0u, residual * contribution);
}

// Layer-map texels store "layer index + 1" so that zero can mean "let the slope rules decide".
void AddResolvedTerrainLayerContribution(
    inout TerrainLayerBlend blend,
    StructuredBuffer<GpuTerrainLayerData> layerTable,
    uint storedIndex,
    float contribution,
    float3 terrainNormal,
    GpuTerrainMaterialData terrainData)
{
    if (contribution <= 0.0f)
    {
        return;
    }

    if (storedIndex != 0u)
    {
        uint layerCount = max(terrainData.layerCount, 1u);
        AddTerrainLayerContribution(blend, min(storedIndex - 1u, layerCount - 1u), contribution);
        return;
    }

    AddTerrainAutoLayerContributions(blend, layerTable, contribution, terrainNormal, terrainData);
}

void AccumulateTerrainLayerMapTexel(
    inout TerrainLayerBlend blend,
    Texture2D<float4> indexMap,
    Texture2D<float4> weightMap,
    StructuredBuffer<GpuTerrainLayerData> layerTable,
    uint2 texel,
    float bilinearWeight,
    float3 terrainNormal,
    GpuTerrainMaterialData terrainData)
{
    float4 indexSample = indexMap.Load(int3(texel, 0));
    float4 weightSample = saturate(weightMap.Load(int3(texel, 0))) * bilinearWeight;
    uint4 texelIndices = uint4(round(saturate(indexSample) * 255.0f));
    AddResolvedTerrainLayerContribution(blend, layerTable, texelIndices.x, weightSample.x, terrainNormal, terrainData);
    AddResolvedTerrainLayerContribution(blend, layerTable, texelIndices.y, weightSample.y, terrainNormal, terrainData);
    AddResolvedTerrainLayerContribution(blend, layerTable, texelIndices.z, weightSample.z, terrainNormal, terrainData);
    AddResolvedTerrainLayerContribution(blend, layerTable, texelIndices.w, weightSample.w, terrainNormal, terrainData);
}

// One texel of the terrain's virtual layer map, in the home tile's texel space, added to a blend. Layer maps are
// texel-centred and not duplicated between tiles, so a texel past the home tile's edge is the neighbour's first or
// last one. Without the neighbour it clamps to the home tile, as a single layer map did.
void AccumulateTerrainLayerTexelTiled(
    inout TerrainLayerBlend blend,
    StructuredBuffer<GpuTerrainLayerData> layerTable,
    GpuTerrainMaterialData terrainData,
    int2 homeTile,
    TerrainTileEntry homeEntry,
    int2 texel,
    float bilinearWeight,
    float3 terrainNormal)
{
    int2 size = int2(max(terrainData.layerMapWidth, 1u), max(terrainData.layerMapHeight, 1u));
    int2 tileOffset = int2(
        texel.x < 0 ? -1 : (texel.x >= size.x ? 1 : 0),
        texel.y < 0 ? -1 : (texel.y >= size.y ? 1 : 0));
    if (tileOffset.x != 0 && LoadTerrainTileEntry(layerTable, terrainData, homeTile + int2(tileOffset.x, 0)).present == false)
    {
        texel.x = clamp(texel.x, 0, size.x - 1);
        tileOffset.x = 0;
    }

    if (tileOffset.y != 0 && LoadTerrainTileEntry(layerTable, terrainData, homeTile + int2(0, tileOffset.y)).present == false)
    {
        texel.y = clamp(texel.y, 0, size.y - 1);
        tileOffset.y = 0;
    }

    TerrainTileEntry entry = homeEntry;
    if (tileOffset.x != 0 || tileOffset.y != 0)
    {
        entry = LoadTerrainTileEntry(layerTable, terrainData, homeTile + tileOffset);
        if (entry.present == false)
        {
            entry = homeEntry;
            tileOffset = int2(0, 0);
            texel = clamp(texel, int2(0, 0), size - 1);
        }
    }

    int2 texelInTile = (texel - tileOffset * size) >> int(entry.residentMip);
    AccumulateTerrainLayerMapTexel(
        blend,
        GetTexture(entry.layerIndexMapHandle),
        GetTexture(entry.layerWeightMapHandle),
        layerTable,
        uint2(texelInTile),
        bilinearWeight,
        terrainNormal,
        terrainData);
}

// The four-layer blend at a uv of the home tile, bilinear across tile edges through the indirection table. Matches
// SampleTerrainLayerBlend on a terrain of one tile.
TerrainLayerBlend SampleTerrainLayerBlendTiled(
    StructuredBuffer<GpuTerrainLayerData> layerTable,
    GpuTerrainMaterialData terrainData,
    int2 homeTile,
    float2 tileUv,
    float3 terrainNormal)
{
    TerrainLayerBlend blend;
    blend.indices = uint4(0, 0, 0, 0);
    blend.weights = float4(0.0f, 0.0f, 0.0f, 0.0f);

    TerrainTileEntry homeEntry = LoadTerrainTileEntry(layerTable, terrainData, homeTile);
    if (terrainData.hasLayerMaps == 0 || homeEntry.present == false)
    {
        AddTerrainAutoLayerContributions(blend, layerTable, 1.0f, terrainNormal, terrainData);
        return blend;
    }

    int2 size = int2(max(terrainData.layerMapWidth, 1u), max(terrainData.layerMapHeight, 1u));
    float2 samplePosition = saturate(tileUv) * float2(size) - 0.5f;
    float2 basePosition = floor(samplePosition);
    float2 fraction = saturate(samplePosition - basePosition);
    int2 baseTexel = int2(basePosition);
    // A single layer map clamped the base texel before stepping to the next one; without a neighbour on that side,
    // keep doing so, so a terrain of one tile blends exactly as before.
    if (baseTexel.x < 0 && LoadTerrainTileEntry(layerTable, terrainData, homeTile + int2(-1, 0)).present == false)
    {
        baseTexel.x = 0;
    }

    if (baseTexel.y < 0 && LoadTerrainTileEntry(layerTable, terrainData, homeTile + int2(0, -1)).present == false)
    {
        baseTexel.y = 0;
    }

    AccumulateTerrainLayerTexelTiled(blend, layerTable, terrainData, homeTile, homeEntry, baseTexel, (1.0f - fraction.x) * (1.0f - fraction.y), terrainNormal);
    AccumulateTerrainLayerTexelTiled(blend, layerTable, terrainData, homeTile, homeEntry, baseTexel + int2(1, 0), fraction.x * (1.0f - fraction.y), terrainNormal);
    AccumulateTerrainLayerTexelTiled(blend, layerTable, terrainData, homeTile, homeEntry, baseTexel + int2(0, 1), (1.0f - fraction.x) * fraction.y, terrainNormal);
    AccumulateTerrainLayerTexelTiled(blend, layerTable, terrainData, homeTile, homeEntry, baseTexel + int2(1, 1), fraction.x * fraction.y, terrainNormal);
    return blend;
}

float4 NormalizeTerrainLayerWeights(float4 weights)
{
    float sum = weights.x + weights.y + weights.z + weights.w;
    if (sum <= 1e-5f)
    {
        return float4(1.0f, 0.0f, 0.0f, 0.0f);
    }

    return weights / sum;
}

float4 ResolveTerrainHeightBlendWeights(float4 controlWeights, float4 heights, float sharpness)
{
    // Include painted coverage in the height comparison so a vanishingly small control weight cannot
    // win solely because its height texel is bright while the dominant layer's texel is dark. The
    // previous weight * pow(height, sharpness) formulation allowed that ratio to reach 10,000:1,
    // exposing 1/255 quantization values as faint lines inside otherwise smooth painted blends.
    float4 scores = saturate(heights) + controlWeights;
    scores.x = controlWeights.x > 0.0f ? scores.x : -2.0f;
    scores.y = controlWeights.y > 0.0f ? scores.y : -2.0f;
    scores.z = controlWeights.z > 0.0f ? scores.z : -2.0f;
    scores.w = controlWeights.w > 0.0f ? scores.w : -2.0f;

    float maximumScore = max(max(scores.x, scores.y), max(scores.z, scores.w));
    float transition = rcp(max(sharpness, 0.0001f));
    float4 heightWeights = max(scores - maximumScore + transition, 0.0f) * controlWeights;
    return NormalizeTerrainLayerWeights(heightWeights);
}

float4 MaskInactiveTerrainLayers(float4 weights, uint activeLayerCount)
{
    float4 masked = weights;
    if (activeLayerCount < 4) masked.w = 0.0f;
    if (activeLayerCount < 3) masked.z = 0.0f;
    if (activeLayerCount < 2) masked.y = 0.0f;
    return masked;
}
