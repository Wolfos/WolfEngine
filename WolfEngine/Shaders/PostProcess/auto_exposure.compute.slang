import "../Common/common_bindless.slang";

// Histogram-based auto exposure (docs/auto-exposure.md). AutoExposureClearCS zeroes the histogram,
// AutoExposureHistogramCS bins the scene's log luminance, and AutoExposureAdaptCS meters it and eases the view's
// exposure toward the result, writing the 1x1 exposure texture tonemapping, bloom and FSR3 read:
//   .x linear exposure multiplier   .y adapted EV100   .z metered EV100 this frame   .w 1 when metered
// In manual mode only AutoExposureAdaptCS runs, writing the manual exposure, so every consumer reads one texture.

static const uint HISTOGRAM_BIN_COUNT = 256u;

// log2(100 / 12.5): the EV100 of a scene whose average luminance is one. Matches ExposureMath on the CPU.
static const float EV100_AT_UNIT_LUMINANCE = 3.0f;

cbuffer BindlessHandles : register(b0)
{
    uint inputHandle;
    uint histogramHandle;
    uint previousExposureHandle;
    uint exposureHandle;
};

// Scalars only, so the layout is the same on D3D12 and Metal.
cbuffer AutoExposureSettings : register(b1)
{
    uint inputSizeX;
    uint inputSizeY;
    uint autoExposureEnabled;
    uint historyValid;
    float manualExposure;
    // log2 luminance at the bottom of bin 1, and the log2 range bins 1..255 span. Bin 0 holds black pixels.
    float histogramMinLog2;
    float histogramLog2Range;
    float deltaSeconds;
    float minEv100;
    float maxEv100;
    float compensation;
    float lowPercentile;
    float highPercentile;
    float adaptationSpeedUp;
    float adaptationSpeedDown;
    uint writeReadback;
};

// The adapt kernel's result, copied to a staging buffer when automation asks for it.
// u2, after the two constant buffers: Metal maps cbuffers and UAV buffers onto one set of buffer slots.
RWStructuredBuffer<float4> g_ExposureReadback : register(u2);

groupshared uint g_Bins[HISTOGRAM_BIN_COUNT];

float Ev100ToExposure(float ev100)
{
    return 1.0f / (1.2f * exp2(ev100));
}

float ExposureToEv100(float exposure)
{
    return -log2(1.2f * max(exposure, 1e-12f));
}

uint LuminanceToBin(float luminance)
{
    // NaN fails both comparisons and lands in bin 0; +inf, such as an overflowing sun disc, saturates to the top.
    if ((luminance > 1e-12f) == false)
    {
        return 0u;
    }

    float normalized = saturate((log2(luminance) - histogramMinLog2) / histogramLog2Range);

    return 1u + uint(normalized * float(HISTOGRAM_BIN_COUNT - 2u) + 0.5f);
}

float BinToLog2Luminance(uint bin)
{
    if (bin == 0u)
    {
        return histogramMinLog2;
    }

    float normalized = float(bin - 1u) / float(HISTOGRAM_BIN_COUNT - 2u);

    return histogramMinLog2 + normalized * histogramLog2Range;
}

[numthreads(256, 1, 1)]
void AutoExposureClearCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    RWTexture2D<uint> histogram = GetRWTextureUint(histogramHandle);
    histogram[uint2(dispatchThreadId.x, 0u)] = 0u;
}

[numthreads(16, 16, 1)]
void AutoExposureHistogramCS(uint3 dispatchThreadId : SV_DispatchThreadID, uint groupIndex : SV_GroupIndex)
{
    g_Bins[groupIndex] = 0u;
    GroupMemoryBarrierWithGroupSync();

    if (dispatchThreadId.x < inputSizeX && dispatchThreadId.y < inputSizeY)
    {
        Texture2D<float4> input = GetTexture(inputHandle);
        float3 color = input.Load(int3(int2(dispatchThreadId.xy), 0)).rgb;
        float luminance = dot(color, float3(0.2126f, 0.7152f, 0.0722f));
        InterlockedAdd(g_Bins[LuminanceToBin(luminance)], 1u);
    }

    GroupMemoryBarrierWithGroupSync();

    uint count = g_Bins[groupIndex];
    if (count > 0u)
    {
        RWTexture2D<uint> histogram = GetRWTextureUint(histogramHandle);
        InterlockedAdd(histogram[uint2(groupIndex, 0u)], count);
    }
}

// Average log2 luminance of the pixels between the low and high percentiles. False when the histogram is empty.
bool TryMeterLog2Luminance(out float averageLog2)
{
    averageLog2 = 0.0f;
    float total = 0.0f;
    for (uint bin = 0u; bin < HISTOGRAM_BIN_COUNT; bin++)
    {
        total += float(g_Bins[bin]);
    }

    if (total <= 0.0f)
    {
        return false;
    }

    float low = total * lowPercentile;
    float high = total * max(highPercentile, lowPercentile);
    float weightSum = 0.0f;
    float weightedLog2 = 0.0f;
    float cumulative = 0.0f;
    for (uint bin = 0u; bin < HISTOGRAM_BIN_COUNT; bin++)
    {
        float start = cumulative;
        cumulative += float(g_Bins[bin]);
        float weight = max(min(cumulative, high) - max(start, low), 0.0f);
        weightSum += weight;
        weightedLog2 += weight * BinToLog2Luminance(bin);
    }

    if (weightSum <= 0.0f)
    {
        // The percentile window fell inside one bin's rounding; meter the whole frame instead.
        for (uint bin = 0u; bin < HISTOGRAM_BIN_COUNT; bin++)
        {
            weightSum += float(g_Bins[bin]);
            weightedLog2 += float(g_Bins[bin]) * BinToLog2Luminance(bin);
        }
    }

    averageLog2 = weightedLog2 / weightSum;
    return true;
}

[numthreads(256, 1, 1)]
void AutoExposureAdaptCS(uint3 dispatchThreadId : SV_DispatchThreadID, uint groupIndex : SV_GroupIndex)
{
    if (autoExposureEnabled != 0u)
    {
        RWTexture2D<uint> histogram = GetRWTextureUint(histogramHandle);
        g_Bins[groupIndex] = histogram[uint2(groupIndex, 0u)];
    }

    GroupMemoryBarrierWithGroupSync();

    if (groupIndex != 0u)
    {
        return;
    }

    float4 previous = float4(1.0f, ExposureToEv100(1.0f), 0.0f, 0.0f);
    if (historyValid != 0u)
    {
        previous = GetTexture(previousExposureHandle).Load(int3(0, 0, 0));
    }

    float4 result;
    if (autoExposureEnabled == 0u)
    {
        float exposure = max(manualExposure, 0.0f);
        result = float4(exposure, ExposureToEv100(exposure), ExposureToEv100(exposure), 0.0f);
    }
    else
    {
        float averageLog2;
        float targetEv100 = previous.y;
        bool metered = TryMeterLog2Luminance(averageLog2);
        if (metered)
        {
            targetEv100 = clamp(averageLog2 + EV100_AT_UNIT_LUMINANCE, minEv100, maxEv100);
        }

        float ev100 = targetEv100;
        if (historyValid != 0u && isfinite(previous.y))
        {
            // A brighter scene has a higher EV100: eyes adapt to light faster than to dark.
            float delta = targetEv100 - previous.y;
            float speed = delta > 0.0f ? adaptationSpeedUp : adaptationSpeedDown;
            ev100 = previous.y + delta * (1.0f - exp(-max(deltaSeconds, 0.0f) * speed));
        }

        float exposure = Ev100ToExposure(ev100) * exp2(compensation);
        result = float4(exposure, ev100, targetEv100, metered ? 1.0f : 0.0f);
    }

    RWTexture2D<float4> output = GetRWTexture(exposureHandle);
    output[uint2(0u, 0u)] = result;
    if (writeReadback != 0u)
    {
        g_ExposureReadback[0] = result;
    }
}
