// Shared DDGI probe addressing and irradiance sampling.
//
// Deliberately declares no cbuffer of its own. The DDGI parameters live in a
// different constant buffer in every consumer -- the probe update passes bind
// DdgiSettings at b1, deferred lighting inlines the same values into its
// LightingParams at b2 -- so a header that read a cbuffer directly could only
// ever be included by one of them. That is what produced the duplicate copies
// of this code in the first place. Callers fill DdgiSampleParams from whatever
// binding they have and pass it in.
import "../Common/common_bindless.slang";
import "ddgi_visibility.slang";

static const uint DDGI_TILE_BORDER_SIZE = 1u;
static const float DDGI_SH_BASIS_L0 = 0.28209479177f;
static const float DDGI_SH_BASIS_L1 = 0.48860251190f;
static const float DDGI_SH_DIRECTIONAL_LIMIT = 0.95f;

/// Everything the probe sampler needs that would otherwise come from a cbuffer.
struct DdgiSampleParams
{
    float3 origin;
    float probeSpacing;
    uint3 probeCount;
    uint totalProbeCount;
    // Each component is wrapped into [0, probeCount) by the scrolling probe grid.
    int3 storageOffset;
    uint atlasColumns;
    uint atlasRows;
    uint tileBorderSize;
    uint visibilityTileInteriorSize;
    float viewBias;
    float horizontalBlendDistance;
    float verticalBlendDistance;
    uint enabled;

    /// This frame's probes in the packed sampling layout; see DdgiStoreProbeSample.
    uint probeSampleHandle;
    uint visibilityHandle;
    uint relocationDecisionHandle;
    uint samplerHandle;
};

/// DdgiSampleParams as a pass binds it inside one of its own cbuffers, written by
/// DdgiProbeSamplingBinding on the CPU. Scalars only: Metal pads a float3 member to 16 bytes, so the
/// origin is spelled out per axis to keep the layout identical on every backend.
struct DdgiProbeSampling
{
    /// 0 when the view has no ray traced DDGI this frame; every other field is then meaningless.
    uint enabled;
    float originX;
    float originY;
    float originZ;
    float probeSpacing;
    int storageOffsetX;
    int storageOffsetY;
    int storageOffsetZ;
    uint probeCountX;
    uint probeCountY;
    uint probeCountZ;
    uint totalProbeCount;
    uint atlasColumns;
    uint atlasRows;
    uint visibilityTileInteriorSize;
    float viewBias;
    float horizontalBlendDistance;
    float verticalBlendDistance;
    uint probeSampleHandle;
    uint visibilityHandle;
    uint relocationDecisionHandle;
};

DdgiSampleParams DdgiMakeSampleParams(DdgiProbeSampling probes, uint samplerHandle)
{
    DdgiSampleParams params;
    params.origin = float3(probes.originX, probes.originY, probes.originZ);
    params.probeSpacing = probes.probeSpacing;
    params.probeCount = uint3(probes.probeCountX, probes.probeCountY, probes.probeCountZ);
    params.totalProbeCount = probes.totalProbeCount;
    params.storageOffset = int3(probes.storageOffsetX, probes.storageOffsetY, probes.storageOffsetZ);
    params.atlasColumns = probes.atlasColumns;
    params.atlasRows = probes.atlasRows;
    params.tileBorderSize = DDGI_TILE_BORDER_SIZE;
    params.visibilityTileInteriorSize = probes.visibilityTileInteriorSize;
    params.viewBias = probes.viewBias;
    params.horizontalBlendDistance = probes.horizontalBlendDistance;
    params.verticalBlendDistance = probes.verticalBlendDistance;
    params.enabled = probes.enabled;
    params.probeSampleHandle = probes.probeSampleHandle;
    params.visibilityHandle = probes.visibilityHandle;
    params.relocationDecisionHandle = probes.relocationDecisionHandle;
    params.samplerHandle = samplerHandle;
    return params;
}

struct DdgiShSample
{
    float3 coefficientL0;
    float3 coefficientLy;
    float3 coefficientLz;
    float3 coefficientLx;
    uint valid;

    /// Share of the trilinear weight of the usable probes that is left after the facing and visibility tests, from 0
    /// to 1. The coefficients are normalized, so they do not show how little the probes know about the point.
    float confidence;
};

/// Debug channels produced alongside a sample. Filled only when the caller asks
/// for them; every field is zeroed otherwise.
struct DdgiProbeDebug
{
    float baseWeight;
    float weightedVisibility;
    float3 dominantProbe;
    float3 dominantProbeCoord;
    float3 probeRelocation;
    float3 probeRelocationDecision;
};

DdgiProbeDebug DdgiMakeEmptyProbeDebug()
{
    DdgiProbeDebug debug;
    debug.baseWeight = 0.0f;
    debug.weightedVisibility = 0.0f;
    debug.dominantProbe = 0.0f.xxx;
    debug.dominantProbeCoord = 0.0f.xxx;
    debug.probeRelocation = 0.0f.xxx;
    debug.probeRelocationDecision = 0.0f.xxx;
    return debug;
}

int DdgiPositiveModulo(int value, int modulus)
{
    int remainder = value % max(modulus, 1);
    return remainder < 0 ? remainder + modulus : remainder;
}

float3 DdgiOctDecode(float2 f)
{
    float3 n = float3(f.x, f.y, 1.0f - abs(f.x) - abs(f.y));
    float t = saturate(-n.z);
    n.xy += select(n.xy >= 0.0f, -t.xx, t.xx);
    return normalize(n);
}

float2 DdgiOctEncode(float3 n)
{
    n /= abs(n.x) + abs(n.y) + abs(n.z);
    float2 enc = n.xy;
    if (n.z < 0.0f)
    {
        enc = (1.0f - abs(enc.yx)) * select(enc.xy >= 0.0f, 1.0f.xx, -1.0f.xx);
    }
    return enc;
}

/// Texels per probe in the probe sample texture, side by side in a row: the probe's slot at
/// (physical % columns, physical / columns) in the probe-state layout becomes texels
/// (slot.x * DDGI_PROBE_SAMPLE_TEXELS + i, slot.y).
static const uint DDGI_PROBE_SAMPLE_TEXELS = 4u;

/// What sampling needs from one probe, gathered from the classify, relocation and irradiance
/// outputs into one texture, so a shading point reads four adjacent texels per probe instead of
/// six textures.
struct DdgiProbeSample
{
    /// Whether the probe is active and stable this frame. An unusable probe stores zeroes in
    /// every other field.
    bool usable;
    /// World-space relocation offset, already zero when relocation is disabled.
    float3 relocationOffset;
    float3 coefficientL0;
    float3 coefficientLy;
    float3 coefficientLz;
    float3 coefficientLx;
};

/// Writes a probe in the packed layout, all half-precision like its sources:
///   0: relocation offset xyz, usable (0 or 1)
///   1: L0 rgb, Ly r
///   2: Ly gb, Lz rg
///   3: Lz b, Lx rgb
void DdgiStoreProbeSample(RWTexture2D<float4> target, uint2 probeSlot, DdgiProbeSample sample)
{
    uint2 texel = uint2(probeSlot.x * DDGI_PROBE_SAMPLE_TEXELS, probeSlot.y);
    target[texel] = float4(sample.relocationOffset, sample.usable ? 1.0f : 0.0f);
    target[texel + uint2(1u, 0u)] = float4(sample.coefficientL0, sample.coefficientLy.r);
    target[texel + uint2(2u, 0u)] = float4(sample.coefficientLy.gb, sample.coefficientLz.rg);
    target[texel + uint2(3u, 0u)] = float4(sample.coefficientLz.b, sample.coefficientLx);
}

DdgiProbeSample DdgiLoadProbeSample(Texture2D<float4> source, uint2 probeSlot)
{
    int2 texel = int2(probeSlot.x * DDGI_PROBE_SAMPLE_TEXELS, probeSlot.y);
    float4 texel0 = source.Load(int3(texel, 0));
    float4 texel1 = source.Load(int3(texel + int2(1, 0), 0));
    float4 texel2 = source.Load(int3(texel + int2(2, 0), 0));
    float4 texel3 = source.Load(int3(texel + int2(3, 0), 0));

    DdgiProbeSample sample;
    sample.usable = texel0.w > 0.5f;
    sample.relocationOffset = texel0.xyz;
    sample.coefficientL0 = texel1.rgb;
    sample.coefficientLy = float3(texel1.a, texel2.rg);
    sample.coefficientLz = float3(texel2.ba, texel3.r);
    sample.coefficientLx = texel3.gba;
    return sample;
}

uint3 DdgiLogicalCoordFromIndex(uint logicalProbeIndex, uint3 probeCount)
{
    uint x = logicalProbeIndex % max(probeCount.x, 1u);
    uint yz = logicalProbeIndex / max(probeCount.x, 1u);
    uint y = yz % max(probeCount.y, 1u);
    uint z = yz / max(probeCount.y, 1u);
    return uint3(x, y, z);
}

/// Maps a logical probe index to its slot in the scrolling atlas.
uint DdgiPhysicalProbeIndexFromLayout(uint logicalProbeIndex, uint3 probeCount, int3 storageOffset)
{
    uint3 logical = DdgiLogicalCoordFromIndex(logicalProbeIndex, probeCount);
    uint3 physical = uint3(
        DdgiPositiveModulo(int(logical.x) + storageOffset.x, int(probeCount.x)),
        DdgiPositiveModulo(int(logical.y) + storageOffset.y, int(probeCount.y)),
        DdgiPositiveModulo(int(logical.z) + storageOffset.z, int(probeCount.z)));
    return physical.x +
        physical.y * probeCount.x +
        physical.z * probeCount.x * probeCount.y;
}

uint DdgiPhysicalProbeIndex(DdgiSampleParams params, uint logicalProbeIndex)
{
    return DdgiPhysicalProbeIndexFromLayout(logicalProbeIndex, params.probeCount, params.storageOffset);
}

float2 DdgiProbeAtlasUvFromTile(
    uint2 probeTile,
    float3 direction,
    uint interiorSize,
    uint borderSize,
    uint atlasColumns,
    uint atlasRows)
{
    uint tileSize = interiorSize + borderSize * 2u;
    float2 interiorUv = DdgiOctEncode(normalize(direction)) * 0.5f + 0.5f;
    float2 atlasPixel = float2(probeTile * tileSize + borderSize) +
        interiorUv * float(interiorSize - 1u) + 0.5f.xx;
    return atlasPixel / float2(atlasColumns * tileSize, atlasRows * tileSize);
}

/// Octahedral atlas lookup for an already-resolved physical probe slot.
float2 DdgiProbeAtlasUvFromLayout(
    uint physicalProbeIndex,
    float3 direction,
    uint interiorSize,
    uint borderSize,
    uint atlasColumns,
    uint atlasRows)
{
    uint columns = max(atlasColumns, 1u);
    uint2 probeTile = uint2(physicalProbeIndex % columns, physicalProbeIndex / columns);
    return DdgiProbeAtlasUvFromTile(probeTile, direction, interiorSize, borderSize, atlasColumns, atlasRows);
}

float2 DdgiProbeAtlasUv(DdgiSampleParams params, uint logicalProbeIndex, float3 direction, uint interiorSize)
{
    return DdgiProbeAtlasUvFromLayout(
        DdgiPhysicalProbeIndex(params, logicalProbeIndex),
        direction,
        interiorSize,
        params.tileBorderSize,
        params.atlasColumns,
        params.atlasRows);
}

float3 DdgiProbePosition(DdgiSampleParams params, uint3 probeCoord)
{
    return params.origin + float3(probeCoord) * params.probeSpacing;
}

uint2 DdgiCoefficientPixel(DdgiSampleParams params, uint physicalProbeIndex)
{
    uint columns = max(params.atlasColumns, 1u);
    return uint2(physicalProbeIndex % columns, physicalProbeIndex / columns);
}

/// Fades the probe volume out near its boundary so surfaces leaving the grid do
/// not pop between probe lighting and the sky fallback.
float DdgiGridInfluence(DdgiSampleParams params, float3 worldPos)
{
    if (params.enabled == 0u || params.totalProbeCount == 0u)
    {
        return 0.0f;
    }

    float spacing = max(params.probeSpacing, 0.001f);
    float3 probeMin = params.origin;
    float3 probeMax = params.origin + float3(
        max(params.probeCount.x, 1u) - 1u,
        max(params.probeCount.y, 1u) - 1u,
        max(params.probeCount.z, 1u) - 1u) * spacing;
    float3 volumeMin = probeMin - 0.5f.xxx * spacing;
    float3 volumeMax = probeMax + 0.5f.xxx * spacing;
    float3 distanceInsideGrid = min(worldPos - volumeMin, volumeMax - worldPos);
    if (any(distanceInsideGrid < 0.0f.xxx))
    {
        return 0.0f;
    }

    float horizontalDistanceToBoundary = min(distanceInsideGrid.x, distanceInsideGrid.z);
    float horizontalInfluence = smoothstep(
        0.0f,
        max(params.horizontalBlendDistance, 0.001f),
        horizontalDistanceToBoundary);
    float verticalDistanceToTopBoundary = volumeMax.y - worldPos.y;
    float verticalInfluence = smoothstep(
        0.0f,
        max(params.verticalBlendDistance, 0.001f),
        verticalDistanceToTopBoundary);
    return min(horizontalInfluence, verticalInfluence);
}

/// Trilinearly blends the eight surrounding probes, rejecting probes that are
/// disabled, inside geometry, or occluded from the shading point.
DdgiShSample SampleDdgiSh(
    DdgiSampleParams params,
    float3 worldPos,
    float3 normal,
    float gridInfluence,
    uint probeDebugEnabled,
    out DdgiProbeDebug debug)
{
    DdgiShSample result = (DdgiShSample)0;
    debug = DdgiMakeEmptyProbeDebug();
    if (gridInfluence <= 0.0f)
    {
        return result;
    }

    float3 biasedPos = worldPos + normal * params.viewBias;
    float3 grid = (biasedPos - params.origin) / max(params.probeSpacing, 0.001f);
    float3 gridMax = float3(
        max(params.probeCount.x, 1u) - 1u,
        max(params.probeCount.y, 1u) - 1u,
        max(params.probeCount.z, 1u) - 1u);
    float3 sampleGrid = clamp(grid, 0.0f.xxx, gridMax);
    float3 baseFloat = floor(sampleGrid);
    float3 fracPart = saturate(sampleGrid - baseFloat);
    int3 baseCoord = int3(baseFloat);
    Texture2D<float4> probeSampleTex = GetTexture(params.probeSampleHandle);
    Texture2D<float4> visibilityTex = GetTexture(params.visibilityHandle);
    Texture2D<float4> relocationDecisionTex = GetTexture(params.relocationDecisionHandle);
    SamplerState linearSampler = GetSampler(params.samplerHandle);

    // The physical slot of the base probe, wrapped once. Its neighbours are at most one past it on
    // each axis, so they wrap with a compare instead of three integer modulos and the divisions that
    // turning a logical index back into a coordinate costs, which on Apple GPUs is emulated.
    int3 probeCount = int3(params.probeCount);
    int3 physicalBaseCoord = int3(
        DdgiPositiveModulo(baseCoord.x + params.storageOffset.x, probeCount.x),
        DdgiPositiveModulo(baseCoord.y + params.storageOffset.y, probeCount.y),
        DdgiPositiveModulo(baseCoord.z + params.storageOffset.z, probeCount.z));
    float3 coefficientL0 = 0.0f.xxx;
    float3 coefficientLy = 0.0f.xxx;
    float3 coefficientLz = 0.0f.xxx;
    float3 coefficientLx = 0.0f.xxx;
    float baseWeightSum = 0.0f;
    float weightSum = 0.0f;
    float dominantProbeWeight = 0.0f;
    uint dominantProbeIndex = 0u;
    float3 dominantProbeCoord = 0.0f.xxx;
    float3 relocationDebugSum = 0.0f.xxx;
    float3 relocationDecisionDebugSum = 0.0f.xxx;
    for (uint z = 0u; z <= 1u; z++)
    {
        for (uint y = 0u; y <= 1u; y++)
        {
            for (uint x = 0u; x <= 1u; x++)
            {
                int3 coord = baseCoord + int3(x, y, z);
                if (coord.x < 0 || coord.y < 0 || coord.z < 0 ||
                    coord.x >= int(params.probeCount.x) ||
                    coord.y >= int(params.probeCount.y) ||
                    coord.z >= int(params.probeCount.z))
                {
                    continue;
                }

                float3 tri = lerp(1.0f.xxx - fracPart, fracPart, float3(x, y, z));
                float trilinearWeight = tri.x * tri.y * tri.z;
                int3 physicalCoord = physicalBaseCoord + int3(x, y, z);
                physicalCoord = select(physicalCoord >= probeCount, physicalCoord - probeCount, physicalCoord);
                uint physicalProbeIndex = uint(physicalCoord.x) +
                    uint(physicalCoord.y) * params.probeCount.x +
                    uint(physicalCoord.z) * params.probeCount.x * params.probeCount.y;
                uint2 probePixel = DdgiCoefficientPixel(params, physicalProbeIndex);

                // All four texels are fetched before any is tested, so they are in flight at once. A
                // rejected probe stores zeroes, and its weight is dropped with a select rather than a
                // branch.
                DdgiProbeSample probe = DdgiLoadProbeSample(probeSampleTex, probePixel);
                bool probeUsable = probe.usable;
                float3 relocationOffset = probe.relocationOffset;
                float3 probePosition = DdgiProbePosition(params, uint3(coord)) + relocationOffset;
                float3 toSurface = biasedPos - probePosition;
                float distanceToProbe = length(toSurface);
                float3 direction = distanceToProbe > 1e-4f ? toSurface / distanceToProbe : normal;
                float2 visibilityUv = DdgiProbeAtlasUvFromTile(
                    probePixel,
                    direction,
                    params.visibilityTileInteriorSize,
                    params.tileBorderSize,
                    params.atlasColumns,
                    params.atlasRows);
                float2 moments = visibilityTex.SampleLevel(linearSampler, visibilityUv, 0.0f).rg;
                float normalizedDistance = saturate(distanceToProbe / DdgiVisibilityRange(params.probeSpacing));
                float probeWeight = probeUsable
                    ? trilinearWeight * DdgiProbeWeight(worldPos, normal, probePosition, moments, normalizedDistance)
                    : 0.0f;
                baseWeightSum += probeUsable ? trilinearWeight : 0.0f;
                if (probeDebugEnabled != 0u && probeUsable && probeWeight > dominantProbeWeight)
                {
                    dominantProbeWeight = probeWeight;
                    dominantProbeIndex = physicalProbeIndex;
                    dominantProbeCoord = float3(coord.x, coord.y, coord.z);
                }
                if (probeDebugEnabled != 0u && probeUsable)
                {
                    relocationDebugSum += relocationOffset * probeWeight;
                    relocationDecisionDebugSum +=
                        relocationDecisionTex.Load(int3(probePixel, 0)).rgb * probeWeight;
                }
                coefficientL0 += probe.coefficientL0 * probeWeight;
                coefficientLy += probe.coefficientLy * probeWeight;
                coefficientLz += probe.coefficientLz * probeWeight;
                coefficientLx += probe.coefficientLx * probeWeight;
                weightSum += probeWeight;
            }
        }
    }

    if (weightSum <= DDGI_MIN_WEIGHT_SUM)
    {
        if (probeDebugEnabled != 0u)
        {
            debug.baseWeight = saturate(baseWeightSum);
        }
        return result;
    }

    float inverseWeight = rcp(weightSum);
    if (probeDebugEnabled != 0u)
    {
        debug.baseWeight = saturate(baseWeightSum);
        debug.weightedVisibility = saturate(weightSum / max(baseWeightSum, 1e-5f));
        uint probeHash = dominantProbeIndex * 747796405u + 2891336453u;
        probeHash = ((probeHash >> ((probeHash >> 28u) + 4u)) ^ probeHash) * 277803737u;
        probeHash = (probeHash >> 22u) ^ probeHash;
        float3 probeColor = float3(
            float(probeHash & 0xffu),
            float((probeHash >> 8u) & 0xffu),
            float((probeHash >> 16u) & 0xffu)) / 255.0f;
        probeColor = 0.25f.xxx + 0.75f * probeColor;
        debug.dominantProbe = probeColor * saturate(dominantProbeWeight / weightSum);
        float3 probeCoordMax = max(float3(
            params.probeCount.x,
            params.probeCount.y,
            params.probeCount.z) - 1.0f.xxx, 1.0f.xxx);
        debug.dominantProbeCoord = saturate(dominantProbeCoord / probeCoordMax);

        float3 averageRelocationOffset = relocationDebugSum * inverseWeight;
        float signedVerticalRelocation =
            averageRelocationOffset.y / max(params.probeSpacing, 0.001f) * 0.5f + 0.5f;
        debug.probeRelocation = float3(0.5f, signedVerticalRelocation, 0.5f);
        debug.probeRelocationDecision = relocationDecisionDebugSum * inverseWeight;
    }
    result.coefficientL0 = coefficientL0 * inverseWeight;
    result.coefficientLy = coefficientLy * inverseWeight;
    result.coefficientLz = coefficientLz * inverseWeight;
    result.coefficientLx = coefficientLx * inverseWeight;
    result.valid = 1u;
    result.confidence = saturate(weightSum / max(baseWeightSum, 1e-5f));
    return result;
}

/// Confidence at and below which a probe sample says nothing about the point, and from which it counts in full.
/// Mirrored by DdgiUtilities.ProbeSampleUntrustedConfidence and ProbeSampleTrustedConfidence.
static const float DDGI_UNTRUSTED_CONFIDENCE = 0.05f;
static const float DDGI_TRUSTED_CONFIDENCE = 0.2f;

/// How far to trust a probe sample, from 0 to 1.
///
/// In a gap narrower than the probe grid, such as between a shelf and the wall behind it, every probe is rejected.
/// Normalizing what is left of the weights then lights the gap with the least rejected probe at full strength, and that
/// one may stand outside the building. Scaling the light by this leaves such a gap dark instead.
float DdgiSampleTrust(DdgiShSample sample)
{
    return smoothstep(DDGI_UNTRUSTED_CONFIDENCE, DDGI_TRUSTED_CONFIDENCE, sample.confidence);
}

/// Reconstructs cosine-filtered irradiance / PI for a direction from the L1 coefficients of a blended probe sample.
///
/// Evaluating the two bands linearly cannot represent light that comes from one side: it loses a quarter of it on the
/// surface facing the light and goes negative behind, and every recursive bounce loses it again. This fits a lobe
/// a + b * cos^p(theta / 2) to the same average and first moment instead, which matches uniform light and light from a
/// single direction, is never negative, and preserves the average (Hazel, "Reconstructing Diffuse Lighting from Spherical
/// Harmonic Data", 2015).
float3 EvaluateDdgiSh(DdgiShSample sample, float3 direction)
{
    float3 average = max(sample.coefficientL0 * DDGI_SH_BASIS_L0, 0.0f.xxx);
    float3 momentX = sample.coefficientLx * DDGI_SH_BASIS_L1;
    float3 momentY = sample.coefficientLy * DDGI_SH_BASIS_L1;
    float3 momentZ = sample.coefficientLz * DDGI_SH_BASIS_L1;
    float3 momentLength = sqrt(momentX * momentX + momentY * momentY + momentZ * momentZ);

    // Per channel: how one-sided the light is, from 0 for uniform to 1 for a single direction. The linear band of
    // cosine-filtered light from a single direction peaks at twice its average.
    float3 directionality = clamp(
        momentLength / max(2.0f * average, 1e-7f.xxx),
        0.0f.xxx,
        DDGI_SH_DIRECTIONAL_LIMIT.xxx);
    float3 cosine = (momentX * direction.x + momentY * direction.y + momentZ * direction.z) /
        max(momentLength, 1e-7f.xxx);
    float3 lobeExponent = 1.0f.xxx + 2.0f * directionality;
    float3 uniformShare = (1.0f.xxx - directionality) / (1.0f.xxx + directionality);
    float3 lobe = pow(saturate(0.5f * cosine + 0.5f), lobeExponent);
    return average * (uniformShare + (1.0f.xxx - uniformShare) * (lobeExponent + 1.0f.xxx) * lobe);
}

float3 EvaluateDdgiDiffuse(DdgiShSample sample, float3 normal)
{
    return EvaluateDdgiSh(sample, normal);
}

/// How much of the sky's specular reflection a point inside the probe volume receives, per channel.
///
/// The prefiltered sky assumes nothing stands between a surface and the sky, so a glossy floor under an overhang
/// reflects open blue sky where it should reflect the ceiling. The probes know what is there, but only at low
/// frequency: their radiance in the reflection direction (EvaluateDdgiRadiance) is cosine-filtered irradiance / PI,
/// the same quantity as the sky's irradiance map read in that direction. Their ratio scales the sharp sky reflection
/// down and tints it toward what the probes see, and leaves open sky, where the two agree, untouched.
///
/// Clamped to 1, so it only takes light away. Light the probes see beyond the sky's, such as a sunlit floor, is left
/// to the roughness blend toward probe specular.
float3 DdgiSkySpecularOcclusion(float3 probeRadiance, float3 skyIrradianceOverPi)
{
    return saturate(probeRadiance / max(skyIrradianceOverPi, 1e-4f.xxx));
}

/// The probes' cosine-filtered radiance along a direction, for rough reflections and gather rays that hit nothing.
float3 EvaluateDdgiRadiance(DdgiShSample sample, float3 direction)
{
    direction = length(direction) > 1e-5f ? normalize(direction) : float3(0.0f, 0.0f, 1.0f);
    return EvaluateDdgiSh(sample, direction);
}
