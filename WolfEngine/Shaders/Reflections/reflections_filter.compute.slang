import "../Common/common.slang";
import "../Common/common_bindless.slang";
import "../Common/common_lighting.slang";
import "reflections_common.slang";

// Edge-avoiding a-trous wavelet filter for accumulated stochastic reflections (after SVGF, Schied et al.
// 2017). Each dispatch is one level: a 3x3 B-spline kernel whose taps sit stepSize pixels apart, the step
// doubling from level to level. The levels run on full-resolution radiance with its variance in alpha.
//
// A tap is weighted by how much it is the same surface (distance from this pixel's tangent plane, normal,
// roughness), by luminance difference relative to the local noise (the variance from accumulation, so
// converged pixels are left alone and fresh ones are smoothed hard), and by the reflection-specific term:
// the GGX lobe's footprint on screen. A mirror reflects a point to a point, so neighbouring pixels see
// different things and must not be averaged; a rough lobe blurs the reflected image over a region whose
// size follows from the hit distance. That footprint is the spread of the lobe's cone at the hit, seen
// through the mirror from the camera, so the filter blurs exactly as much as the material does and no
// more, whatever the noise.

cbuffer BindlessHandles : register(b0)
{
    uint depthHandle;
    uint normalHandle;
    uint materialHandle;
    uint resolvedHandle;
    uint sourceHandle;
    uint outputHandle;
};

cbuffer CameraParams : register(b1)
{
    CameraParams camera;
};

cbuffer FilterSettings : register(b2)
{
    uint fullResolutionX;
    uint fullResolutionY;
    uint stepSize;
    uint finalLevel;
    float maxRoughness;
    float pixelsPerUnitAtUnitDistance;
    float filterPadding0;
    float filterPadding1;
};

static const float SIGMA_LUMINANCE = 4.0f;
static const float NORMAL_POWER = 32.0f;
static const float PLANE_SHARPNESS = 16.0f;
static const float ROUGHNESS_TOLERANCE = 0.2f;

/// Lobe footprints narrower than this many pixels count as a mirror: neighbours one pixel away weigh
/// under 2% of the centre.
static const float MIN_FOOTPRINT_PIXELS = 0.35f;
static const float MAX_FOOTPRINT_PIXELS = 64.0f;

float3 ReconstructCameraRelativePosition(float2 uv, float depth)
{
    float4 clip = float4(uv.x * 2.0f - 1.0f, -(uv.y * 2.0f - 1.0f), depth, 1.0f);
    float4 positionH = mul(clip, camera.invViewProjection);
    return positionH.xyz / positionH.w;
}

float FilterLuminance(float3 color)
{
    return dot(color, float3(0.2126f, 0.7152f, 0.0722f));
}

/// Radius in pixels over which the lobe blurs the reflected image. The cone's half-angle matches the
/// mirror tracer's footprint (ComputeReflectionLobeFootprint); its radius at the hit is seen by the camera
/// as the mirror image, view distance plus hit distance away.
float LobeFootprintPixels(float roughness, float hitDistance, float viewDistance)
{
    float alpha = saturate(roughness) * saturate(roughness);
    float halfAngle = min(2.0f * atan(alpha), 1.3f);
    float worldRadius = max(hitDistance, 0.0f) * tan(halfAngle);
    float pixels = worldRadius * pixelsPerUnitAtUnitDistance / max(viewDistance + max(hitDistance, 0.0f), 1e-3f);
    return clamp(pixels, MIN_FOOTPRINT_PIXELS, MAX_FOOTPRINT_PIXELS);
}

[numthreads(8, 8, 1)]
void ReflectionsFilterCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    int2 fullSize = int2(fullResolutionX, fullResolutionY);
    int2 pixel = int2(dispatchThreadId.xy);
    if (any(pixel >= fullSize))
    {
        return;
    }

    RWTexture2D<float4> output = GetRWTexture(outputHandle);
    float4 noReflection = finalLevel != 0u ? 0.0f.xxxx : float4(0.0f, 0.0f, 0.0f, -1.0f);
    Texture2D<float4> source = GetTexture(sourceHandle);
    float4 center = source.Load(int3(pixel, 0));
    if (center.a < 0.0f)
    {
        output[pixel] = noReflection;
        return;
    }

    Texture2D<float4> depthTexture = GetTexture(depthHandle);
    Texture2D<float4> normalTexture = GetTexture(normalHandle);
    Texture2D<float4> materialTexture = GetTexture(materialHandle);
    float depth = depthTexture.Load(int3(pixel, 0)).r;
    float2 uv = (float2(pixel) + 0.5f) / float2(fullSize);
    float3 position = ReconstructCameraRelativePosition(uv, depth);
    float viewDistance = length(position);
    float3 normal = DecodeNormal(normalTexture.Load(int3(pixel, 0)).xyz);
    float roughness = materialTexture.Load(int3(pixel, 0)).g;
    float hitDistance = GetTexture(resolvedHandle).Load(int3(pixel, 0)).a;
    float footprint = LobeFootprintPixels(roughness, hitDistance, viewDistance);
    float footprintFalloff = -0.5f / (footprint * footprint);

    // The variance steering the luminance test, smoothed over the immediate neighbours as SVGF does: a
    // single pixel's variance estimate is itself noisy.
    float varianceSum = 0.0f;
    float varianceWeight = 0.0f;
    [unroll]
    for (int vy = -1; vy <= 1; vy++)
    {
        [unroll]
        for (int vx = -1; vx <= 1; vx++)
        {
            int2 neighbour = clamp(pixel + int2(vx, vy), int2(0, 0), fullSize - 1);
            float neighbourVariance = source.Load(int3(neighbour, 0)).a;
            if (neighbourVariance < 0.0f)
            {
                continue;
            }

            float kernel = (vx == 0 ? 0.5f : 0.25f) * (vy == 0 ? 0.5f : 0.25f);
            varianceSum += neighbourVariance * kernel;
            varianceWeight += kernel;
        }
    }
    float filteredVariance = varianceSum / max(varianceWeight, 1e-6f);
    float luminanceScale = rcp(SIGMA_LUMINANCE * sqrt(max(filteredVariance, 0.0f)) + 1e-4f);
    float centerLuminance = FilterLuminance(center.rgb);

    float3 colorSum = 0.0f.xxx;
    float varianceOut = 0.0f;
    float weightSum = 0.0f;
    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            int2 offset = int2(x, y) * int(stepSize);
            int2 tap = pixel + offset;
            if (any(tap < 0) || any(tap >= fullSize))
            {
                continue;
            }

            float4 tapValue = source.Load(int3(tap, 0));
            if (tapValue.a < 0.0f)
            {
                continue;
            }

            float kernel = (x == 0 ? 0.5f : 0.25f) * (y == 0 ? 0.5f : 0.25f);
            float weight = kernel;
            if (x != 0 || y != 0)
            {
                float tapDepth = depthTexture.Load(int3(tap, 0)).r;
                float2 tapUv = (float2(tap) + 0.5f) / float2(fullSize);
                float3 tapPosition = ReconstructCameraRelativePosition(tapUv, tapDepth);
                float planeDistance = abs(dot(tapPosition - position, normal));
                float planeWeight = exp2(-planeDistance * PLANE_SHARPNESS / max(viewDistance, 1e-3f));
                float3 tapNormal = DecodeNormal(normalTexture.Load(int3(tap, 0)).xyz);
                float normalWeight = pow(saturate(dot(normal, tapNormal)), NORMAL_POWER);
                float tapRoughness = materialTexture.Load(int3(tap, 0)).g;
                float roughnessWeight = saturate(1.0f - abs(tapRoughness - roughness) / ROUGHNESS_TOLERANCE);
                float luminanceWeight = exp(-abs(FilterLuminance(tapValue.rgb) - centerLuminance) * luminanceScale);
                float offsetPixels2 = float(dot(offset, offset));
                float footprintWeight = exp(offsetPixels2 * footprintFalloff);
                weight *= planeWeight * normalWeight * roughnessWeight * luminanceWeight * footprintWeight;
            }

            colorSum += tapValue.rgb * weight;
            varianceOut += tapValue.a * weight * weight;
            weightSum += weight;
        }
    }

    float3 filtered = colorSum / weightSum;
    if (finalLevel != 0u)
    {
        output[pixel] = float4(filtered, ReflectionRoughnessFade(roughness, maxRoughness));
        return;
    }

    output[pixel] = float4(filtered, varianceOut / (weightSum * weightSum));
}
