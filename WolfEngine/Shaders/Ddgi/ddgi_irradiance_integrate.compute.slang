import "../Common/common_bindless.slang";
import "ddgi_common.slang";
import "ddgi_sample.slang";

static const uint DDGI_DIRECTION_RESOLUTION = 8u;
static const uint DDGI_DIRECTION_COUNT = DDGI_DIRECTION_RESOLUTION * DDGI_DIRECTION_RESOLUTION;
// Each scheduled update is one stochastic observation. Keep its contribution
// bounded independently of the number of frames since the previous update.

struct DdgiVarianceData
{
    float3 mean;
    float3 shortMean;
    float3 variance;
    // Updates the mean averages, for the warm-up in DdgiWarmUpHistoryWeight.
    uint updateCount;
};

RWStructuredBuffer<uint4> g_IrradianceEstimator : register(u2);
groupshared uint g_FilteredRadiance[DDGI_DIRECTION_COUNT];
groupshared float3 g_TraceRadiance[DDGI_DIRECTION_COUNT];
groupshared float3 g_TraceDirections[DDGI_DIRECTION_COUNT];

/// rounding is what is added before the mantissa is cut, in units of its last bit.
uint PackRgbe(float3 rgb, float rounding)
{
    const float maxValue = asfloat(0x477F8000);
    const float minValue = asfloat(0x37800000);
    rgb = clamp(rgb, 0.0f.xxx, maxValue.xxx);
    float maxChannel = max(max(minValue, rgb.r), max(rgb.g, rgb.b));
    int exponent = clamp(int(floor(log2(maxChannel))) + 1, -15, 16);
    float mantissaScale = ldexp(1.0f, 9 - exponent);
    uint3 mantissa = min(uint3(rgb * mantissaScale + rounding.xxx), 511u.xxx);
    return (uint(exponent + 15) << 27u) | (mantissa.b << 18u) | (mantissa.g << 9u) | mantissa.r;
}

uint PackRgbe(float3 rgb)
{
    return PackRgbe(rgb, 0.5f);
}

float3 UnpackRgbe(uint packed)
{
    float3 rgb = float3(uint3(packed, packed >> 9u, packed >> 18u) & 0x1FFu);
    return ldexp(rgb, int(packed >> 27u) - 24);
}

DdgiVarianceData LoadVarianceData(uint index)
{
    uint4 packed = g_IrradianceEstimator[index];
    DdgiVarianceData data;
    data.mean = UnpackRgbe(packed.x);
    data.shortMean = UnpackRgbe(packed.y);
    float3 deviation = UnpackRgbe(packed.z);
    data.variance = deviation * deviation;
    data.updateCount = packed.w;

    return data;
}

/// rounding is a random number in [0, 1). A slow average moves by less than the 9-bit mantissa can hold, and plain
/// rounding would drop every small step down while keeping the rare large steps up, so the mean would drift brighter.
void StoreVarianceData(uint index, DdgiVarianceData data, float rounding)
{
    g_IrradianceEstimator[index] = uint4(
        PackRgbe(data.mean, rounding),
        PackRgbe(data.shortMean, rounding),
        // Squared low-light values underflow RGB9E5 long before radiance does.
        // Store deviation to retain the noise estimate throughout its range.
        PackRgbe(sqrt(max(0.0f.xxx, data.variance))),
        data.updateCount);
}

/// Updates before a probe's deviation estimate is good enough to call its light steady. Until then the warm-up average
/// already weighs every update evenly.
static const uint DDGI_STEADY_LIGHT_MINIMUM_UPDATES = 16u;

/// Scales down how fast the mean follows new samples while the light is steady.
///
/// A small sunlit patch is hit by a handful of a probe's rays, a different handful each update, and an average short
/// enough to follow a moving light passes that on as slowly drifting blotches. The short mean tells the two apart: from
/// noise it stays within a fraction of the samples' deviation of the mean, and a real change carries it further away.
float SteadyLightBlendScale(DdgiVarianceData data, float3 deviation)
{
    static const float STEADY_SCALE = 0.2f;
    static const float3 luminanceWeights = float3(0.2126f, 0.7152f, 0.0722f);
    float drift = abs(dot(data.shortMean - data.mean, luminanceWeights));
    float noise = max(dot(deviation, luminanceWeights), 1e-6f);
    return lerp(STEADY_SCALE, 1.0f, smoothstep(0.3f, 0.7f, drift / noise));
}

void MultiscaleMeanEstimator(float3 sampleValue, inout DdgiVarianceData data)
{
    float shortBlend = clamp(irradianceTemporalBlendSpeed, 1.0f / 256.0f, 0.5f);
    float meanBlend = clamp(irradianceTemporalBlendSpeed * 0.5f, 0.01f, 0.1f);
    meanBlend = 1.0f - DdgiWarmUpHistoryWeight(1.0f - meanBlend, data.updateCount);
    float3 deviation = sqrt(max(0.0f.xxx, data.variance));
    if (data.updateCount >= DDGI_STEADY_LIGHT_MINIMUM_UPDATES)
    {
        meanBlend *= SteadyLightBlendScale(data, deviation);
    }

    // Track the raw observation in a short window so a sustained light change
    // can lift the envelope. Only the clipped sample enters the cached result;
    // one bright recursive ray cannot immediately become a probe firefly.
    float3 highThreshold = max(data.mean, data.shortMean) * 1.5f +
        max(0.005f.xxx, deviation * 6.0f);
    float3 filteredSample = min(sampleValue, highThreshold);
    // Around the short mean, not the mean: after a light change the mean lags behind, and that lag must not pass for
    // noise in SteadyLightBlendScale.
    float3 residual = filteredSample - data.shortMean;
    data.variance = lerp(data.variance, residual * residual, shortBlend);
    data.shortMean = lerp(data.shortMean, sampleValue, shortBlend);
    data.mean = lerp(data.mean, filteredSample, meanBlend);
    data.updateCount = DdgiNextWarmUpUpdateCount(data.updateCount);
}

float3 IntegrateDirection(float3 direction, uint rayCount)
{
    float3 radiance = 0.0f.xxx;
    float weightSum = 0.0f;
    for (uint rayIndex = 0u; rayIndex < rayCount; rayIndex++)
    {
        float weight = saturate(dot(direction, g_TraceDirections[rayIndex]));
        radiance += g_TraceRadiance[rayIndex] * weight;
        weightSum += weight;
    }
    return weightSum > 1e-5f ? radiance / weightSum : 0.0f.xxx;
}

void CopyHistory(uint probeIndex)
{
    uint2 pixel = DdgiProbeStatePixel(probeIndex);
    Texture2D<float4> historyL0 = GetTexture(irradianceL0HistoryReadHandle);
    Texture2D<float4> historyLy = GetTexture(irradianceLyHistoryReadHandle);
    Texture2D<float4> historyLz = GetTexture(irradianceLzHistoryReadHandle);
    Texture2D<float4> historyLx = GetTexture(irradianceLxHistoryReadHandle);
    RWTexture2D<float4> outputL0 = GetRWTexture(irradianceL0HistoryWriteHandle);
    RWTexture2D<float4> outputLy = GetRWTexture(irradianceLyHistoryWriteHandle);
    RWTexture2D<float4> outputLz = GetRWTexture(irradianceLzHistoryWriteHandle);
    RWTexture2D<float4> outputLx = GetRWTexture(irradianceLxHistoryWriteHandle);
    outputL0[pixel] = historyL0.Load(int3(pixel, 0));
    outputLy[pixel] = historyLy.Load(int3(pixel, 0));
    outputLz[pixel] = historyLz.Load(int3(pixel, 0));
    outputLx[pixel] = historyLx.Load(int3(pixel, 0));
}

[numthreads(8, 8, 1)]
void DdgiIrradianceIntegrateCS(
    uint3 groupId : SV_GroupID,
    uint3 groupThreadId : SV_GroupThreadID,
    uint groupIndex : SV_GroupIndex)
{
    uint probeIndex = groupId.x;
    if (probeIndex >= probeCount)
    {
        return;
    }

    if (!DdgiIsProbeUpdateActive(probeIndex))
    {
        if (groupIndex == 0u)
        {
            CopyHistory(probeIndex);
        }
        return;
    }

    uint rayCount = DdgiRaySampleCount(irradianceTileInteriorSize);
    if (groupIndex < rayCount)
    {
        uint2 samplePixel = DdgiRaySamplePixel(
            probeIndex,
            groupIndex,
            irradianceTileInteriorSize);
        g_TraceRadiance[groupIndex] =
            GetTexture(traceIrradianceReadHandle).Load(int3(samplePixel, 0)).rgb;
        g_TraceDirections[groupIndex] =
            DdgiRayDirection(groupIndex, rayCount, probeIndex);
    }
    GroupMemoryBarrierWithGroupSync();

    float2 octUv = ((float2(groupThreadId.xy) + 0.5f) / float(DDGI_DIRECTION_RESOLUTION)) * 2.0f - 1.0f;
    float3 direction = DdgiOctDecode(octUv);
    float3 currentRadiance = IntegrateDirection(direction, rayCount);
    uint estimatorIndex = DdgiPhysicalProbeIndex(probeIndex) * DDGI_DIRECTION_COUNT + groupIndex;
    DdgiVarianceData varianceData;
    // Relocation refreshes visibility moments but keeps irradiance history.
    // Replacing it with a single low-ray-count observation causes a pop as a
    // moving object crosses a probe.
    if (!DdgiProbeHasUsableHistory(probeIndex))
    {
        varianceData = (DdgiVarianceData)0;
        varianceData.mean = currentRadiance;
        varianceData.shortMean = currentRadiance;
    }
    else
    {
        varianceData = LoadVarianceData(estimatorIndex);
    }
    MultiscaleMeanEstimator(currentRadiance, varianceData);
    StoreVarianceData(estimatorIndex, varianceData, DdgiHashFloat(estimatorIndex, 0x5bd1e995u, frameIndex));
    g_FilteredRadiance[groupIndex] = PackRgbe(varianceData.mean);

    GroupMemoryBarrierWithGroupSync();
    if (groupIndex != 0u)
    {
        return;
    }

    float3 coefficientL0 = 0.0f.xxx;
    float3 coefficientLy = 0.0f.xxx;
    float3 coefficientLz = 0.0f.xxx;
    float3 coefficientLx = 0.0f.xxx;
    float solidAngleWeightSum = 0.0f;
    for (uint sampleIndex = 0u; sampleIndex < DDGI_DIRECTION_COUNT; sampleIndex++)
    {
        uint2 sampleCoord = uint2(sampleIndex % DDGI_DIRECTION_RESOLUTION, sampleIndex / DDGI_DIRECTION_RESOLUTION);
        float2 sampleUv = ((float2(sampleCoord) + 0.5f) / float(DDGI_DIRECTION_RESOLUTION)) * 2.0f - 1.0f;
        float3 sampleDirection = DdgiOctDecode(sampleUv);
        float3 sampleRadiance = UnpackRgbe(g_FilteredRadiance[sampleIndex]);
        float3 unnormalizedDirection = float3(
            sampleUv.x,
            sampleUv.y,
            1.0f - abs(sampleUv.x) - abs(sampleUv.y));
        float solidAngleWeight = rcp(max(
            dot(unnormalizedDirection, unnormalizedDirection) *
            length(unnormalizedDirection),
            1e-5f));
        coefficientL0 += sampleRadiance * (DDGI_SH_BASIS_L0 * solidAngleWeight);
        coefficientLy += sampleRadiance * (DDGI_SH_BASIS_L1 * sampleDirection.y * solidAngleWeight);
        coefficientLz += sampleRadiance * (DDGI_SH_BASIS_L1 * sampleDirection.z * solidAngleWeight);
        coefficientLx += sampleRadiance * (DDGI_SH_BASIS_L1 * sampleDirection.x * solidAngleWeight);
        solidAngleWeightSum += solidAngleWeight;
    }

    float projectionScale = 4.0f * WOLF_PI / max(solidAngleWeightSum, 1e-5f);
    uint2 outputPixel = DdgiProbeStatePixel(probeIndex);
    RWTexture2D<float4> outputL0 = GetRWTexture(irradianceL0HistoryWriteHandle);
    RWTexture2D<float4> outputLy = GetRWTexture(irradianceLyHistoryWriteHandle);
    RWTexture2D<float4> outputLz = GetRWTexture(irradianceLzHistoryWriteHandle);
    RWTexture2D<float4> outputLx = GetRWTexture(irradianceLxHistoryWriteHandle);
    outputL0[outputPixel] = float4(coefficientL0 * projectionScale, 0.0f);
    outputLy[outputPixel] = float4(coefficientLy * projectionScale, 0.0f);
    outputLz[outputPixel] = float4(coefficientLz * projectionScale, 0.0f);
    outputLx[outputPixel] = float4(coefficientLx * projectionScale, 0.0f);
}
