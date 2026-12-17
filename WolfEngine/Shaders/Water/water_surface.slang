// The water shading model's building blocks, used by transparent_forward.slang's WOLF_WATER variant. See
// docs/water.md.

import "../Common/draw_data.slang";
import "../Common/normal_decode.slang";

// Reflectance of water seen straight on, for an index of refraction of 1.33.
static const float WATER_F0 = 0.02f;
static const float WATER_IOR = 1.33f;

// How long one phase of the flow-map animation runs before it fades out and restarts, in seconds. Shorter shows
// less stretching; longer shows less pulsing.
static const float WATER_FLOW_PHASE_SECONDS = 1.6f;

// Steep stretches of a river froth: fully at this surface steepness (one minus the normal's up component) and not at
// all below the lower one.
static const float WATER_CASCADE_FOAM_START = 0.12f;
static const float WATER_CASCADE_FOAM_FULL = 0.45f;

// How fast water runs down a steep stretch, in metres per second at a vertical drop, on top of its own flow.
static const float WATER_CASCADE_SPEED = 6.0f;

// A water material's shading block. Mirrors GpuWaterMaterial in GpuDrawData.cs.
struct WaterMaterialParams
{
    float3 absorptionPerMeter;
    float foamAmount;
    float normalTilingMeters;
    float refractionStrength;
    float shoreFadeMeters;
    float flowNormalStrength;
};

bool IsWaterMaterial(GpuMaterialData material)
{
    return (material.materialFlags & GPU_MATERIAL_FLAG_WATER) != 0u;
}

float2 UnpackHalf2(uint packed)
{
    return float2(f16tof32(packed & 0xFFFFu), f16tof32(packed >> 16));
}

WaterMaterialParams UnpackWaterMaterial(GpuMaterialData material)
{
    float2 absorptionRG = UnpackHalf2(material.shadingWord0);
    float2 absorptionBFoam = UnpackHalf2(material.shadingWord1);

    WaterMaterialParams result;
    result.absorptionPerMeter = float3(absorptionRG, absorptionBFoam.x);
    result.foamAmount = absorptionBFoam.y;
    result.normalTilingMeters = max(material.shadingParams.x, 0.01f);
    result.refractionStrength = material.shadingParams.y;
    result.shoreFadeMeters = max(material.shadingParams.z, 0.001f);
    result.flowNormalStrength = saturate(material.shadingParams.w);
    return result;
}

// Schlick's approximation for water, from above or, with fromBelow, from inside it, where light beyond the critical
// angle is reflected entirely.
float WaterFresnel(float cosTheta, bool fromBelow)
{
    float c = saturate(cosTheta);
    if (fromBelow)
    {
        // Snell's law into air: sin(t) = IOR * sin(i). Past the critical angle nothing gets out.
        float sinTransmittedSquared = WATER_IOR * WATER_IOR * (1.0f - c * c);
        if (sinTransmittedSquared >= 1.0f)
        {
            return 1.0f;
        }

        c = sqrt(1.0f - sinTransmittedSquared);
    }

    float m = 1.0f - c;
    float m2 = m * m;
    return WATER_F0 + (1.0f - WATER_F0) * m2 * m2 * m;
}

// The water's flow in its UV space, in metres per second along U and V. The water map gives flow in world X and Z;
// steep stretches the map leaves out run downhill instead, faster the steeper they are.
float2 GetWaterUvFlow(float2 mapFlow, float3 geometricNormal, float3 tangent, float3 bitangent)
{
    float3 flow = float3(mapFlow.x, 0.0f, mapFlow.y);
    float steepness = 1.0f - saturate(abs(geometricNormal.y));
    float3 downhill = float3(0.0f, -1.0f, 0.0f) - geometricNormal * dot(float3(0.0f, -1.0f, 0.0f), geometricNormal);
    float downhillLength = length(downhill);
    if (downhillLength > 1e-4f)
    {
        flow += (downhill / downhillLength) * (WATER_CASCADE_SPEED * steepness);
    }

    return float2(dot(flow, tangent), dot(flow, bitangent));
}

// The ripple normal in tangent space, moved along the flow by the two-phase flow-map method: two copies of the
// normal texture are pushed along the flow, each restarting while the other is at full weight, so the surface moves
// at the flow's speed without stretching forever.
float3 SampleWaterFlowNormal(
    Texture2D<float4> normalTexture,
    SamplerState samplerState,
    float2 uvMeters,
    float2 uvFlow,
    WaterMaterialParams water,
    float normalScale,
    float timeSeconds,
    float mipBias)
{
    float2 uv = uvMeters / water.normalTilingMeters;
    float2 flowUv = uvFlow / water.normalTilingMeters;
    float phase0 = frac(timeSeconds / WATER_FLOW_PHASE_SECONDS);
    float phase1 = frac(phase0 + 0.5f);
    float weight0 = 1.0f - abs(1.0f - 2.0f * phase0);
    float weight1 = 1.0f - weight0;

    // Each phase starts from a different place, so the restart of one is not seen as the same pattern jumping back.
    float2 uv0 = uv - flowUv * (phase0 * WATER_FLOW_PHASE_SECONDS);
    float2 uv1 = uv - flowUv * (phase1 * WATER_FLOW_PHASE_SECONDS) + float2(0.37f, 0.21f);
    float3 normal0 = DecodeNormalMapSample(normalTexture.SampleBias(samplerState, uv0, mipBias));
    float3 normal1 = DecodeNormalMapSample(normalTexture.SampleBias(samplerState, uv1, mipBias));

    // A slow, larger second octave drifting across the first, so still water is not one repeating tile.
    float2 driftUv = uv * 0.37f + float2(timeSeconds * 0.011f, -timeSeconds * 0.007f) + flowUv * 0.2f;
    float3 drift = DecodeNormalMapSample(normalTexture.SampleBias(samplerState, driftUv, mipBias));

    float2 slope = normal0.xy * weight0 + normal1.xy * weight1 + drift.xy * 0.5f;

    // Fast water is rougher.
    float speed = length(uvFlow);
    float strength = normalScale * (1.0f + water.flowNormalStrength * saturate(speed * 0.5f));
    slope *= strength;
    return normalize(float3(slope, 1.0f));
}

// How much of a pixel is foam, from 0 to 1: the water map's foam, steep stretches and the shoreline, broken up by the
// foam texture moving with the flow.
float GetWaterFoamCoverage(
    Texture2D<float4> foamTexture,
    SamplerState samplerState,
    float2 uvMeters,
    float2 uvFlow,
    float mapFoam,
    float3 geometricNormal,
    float depthBelowSurface,
    WaterMaterialParams water,
    float timeSeconds,
    float mipBias)
{
    float steepness = 1.0f - saturate(abs(geometricNormal.y));
    float cascade = smoothstep(WATER_CASCADE_FOAM_START, WATER_CASCADE_FOAM_FULL, steepness);
    // A thin line where the water meets the bank, no wider than the band the edge fades in over; a shallow stream is
    // not foam from bank to bank.
    float shore = 1.0f - saturate(depthBelowSurface / (water.shoreFadeMeters * 1.5f));
    float amount = saturate(mapFoam + cascade + shore * 0.25f) * water.foamAmount;
    if (amount <= 0.0f)
    {
        return 0.0f;
    }

    float2 uv = uvMeters / max(water.normalTilingMeters * 0.5f, 0.01f);
    float2 flowUv = uvFlow / max(water.normalTilingMeters * 0.5f, 0.01f);
    float phase0 = frac(timeSeconds / WATER_FLOW_PHASE_SECONDS);
    float phase1 = frac(phase0 + 0.5f);
    float weight0 = 1.0f - abs(1.0f - 2.0f * phase0);
    float pattern0 = foamTexture.SampleBias(samplerState, uv - flowUv * (phase0 * WATER_FLOW_PHASE_SECONDS), mipBias).r;
    float pattern1 = foamTexture.SampleBias(
        samplerState,
        uv - flowUv * (phase1 * WATER_FLOW_PHASE_SECONDS) + float2(0.53f, 0.17f),
        mipBias).r;
    float pattern = lerp(pattern1, pattern0, weight0);

    // More foam lets more of the pattern through, from its brightest specks up to all of it.
    float threshold = 1.0f - saturate(amount);
    return saturate((pattern - threshold) / max(1.0f - threshold, 0.05f)) * saturate(amount * 2.0f);
}
