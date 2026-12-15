import "../Common/common.slang";
import "../Common/common_bindless.slang";
import "../Common/common_lighting.slang";
import "../Common/constants.slang";
import "reflections_common.slang";

// Resolves stochastically sampled reflections at full resolution with a ratio estimator (Stachowiak,
// "Stochastic Screen-Space Reflections", 2015). Every trace pixel holds one ray drawn from its own GGX
// lobe. A full-resolution pixel gathers the rays around it, re-aims each from its own position at that
// ray's hit point, and weights it by its own lobe over the density the ray was drawn with:
//
//     radiance = sum(L_j * w_j) / sum(w_j),   w_j = lobe(V, L_j) / pdf_j
//
// The result is the lobe-weighted incident radiance deferred lighting expects; Fresnel and the lobe's
// integral are applied there through the split-sum lookup. Normalising by the weight sum keeps the
// estimate bounded however unevenly the neighbours sampled, and a mirror-like pixel weights every
// neighbour's ray to nothing but its own, so it stays sharp.

cbuffer BindlessHandles : register(b0)
{
    uint depthHandle;
    uint normalHandle;
    uint materialHandle;
    uint traceRadianceHandle;
    uint rayDataHandle;
    uint outputHandle;
};

cbuffer CameraParams : register(b1)
{
    CameraParams camera;
};

cbuffer ResolveSettings : register(b2)
{
    uint fullResolutionX;
    uint fullResolutionY;
    uint traceResolutionX;
    uint traceResolutionY;
    float maxRoughness;
    float sharpness;
    uint frameIndex;
    // 1 with temporal accumulation: alpha then carries the lobe-weighted distance to what the pixel
    // reflects, which accumulation needs to reproject the reflected image, and it applies the roughness
    // fade itself. 0: alpha is the fade deferred lighting reads.
    uint outputHitDistance;
};

/// Reflected distance a miss counts as: far enough that reprojecting the sky follows camera rotation
/// only, as a reflection of something at infinity should.
static const float RESOLVE_MISS_DISTANCE = 1000.0f;

/// Rays gathered per pixel: the trace pixel under it plus a disk around it.
static const uint RESOLVE_DISK_SAMPLE_COUNT = 8u;
static const float GOLDEN_ANGLE = 2.39996323f;

float3 ReconstructCameraRelativePosition(float2 uv, float depth)
{
    float4 clip = float4(uv.x * 2.0f - 1.0f, -(uv.y * 2.0f - 1.0f), depth, 1.0f);
    float4 positionH = mul(clip, camera.invViewProjection);
    return positionH.xyz / positionH.w;
}

int2 ClampTracePixel(int2 pixel, uint2 traceSize)
{
    return clamp(pixel, int2(0, 0), int2(traceSize) - 1);
}

/// The full-resolution pixel a trace pixel took its ray from; matches ReflectionsRayTracedCS.
uint2 TraceOriginPixel(int2 tracePixel, uint2 traceSize, uint2 fullSize)
{
    float2 position = (float2(tracePixel) + 0.5f) * float2(fullSize) / float2(traceSize);
    return min(uint2(position), fullSize - 1u);
}

/// Disk radius in trace pixels. Glossier lobes accept almost no neighbour's ray, so spreading their
/// gather wide only wastes fetches; rough lobes accept many and need the spread to average out noise.
float ResolveRadius(float roughness)
{
    return lerp(1.0f, 4.0f, saturate(roughness * 1.5f));
}

struct ResolveAccumulator
{
    float3 radianceSum;
    float distanceSum;
    float weightSum;
};

void AccumulateRay(
    inout ResolveAccumulator accumulator,
    int2 tracePixel,
    uint2 traceSize,
    uint2 fullSize,
    float3 position,
    float3 normal,
    float3 viewDirection,
    float nDotV,
    float alpha,
    float viewDistance)
{
    float4 radiance = GetTexture(traceRadianceHandle).Load(int3(tracePixel, 0));
    if (radiance.a <= 0.0f)
    {
        return;
    }

    uint2 originPixel = TraceOriginPixel(tracePixel, traceSize, fullSize);
    float originDepth = GetTexture(depthHandle).Load(int3(originPixel, 0)).r;
    if (IsBackgroundDepth(originDepth))
    {
        return;
    }

    float2 originUv = (float2(originPixel) + 0.5f) / float2(fullSize);
    float3 origin = ReconstructCameraRelativePosition(originUv, originDepth);

    // A ray launched from another surface saw a different scene; keep it off this one. Distance from
    // this pixel's tangent plane rejects other surfaces without rejecting a slope's own neighbours.
    float planeDistance = abs(dot(origin - position, normal));
    float planeWeight = exp2(-planeDistance * sharpness / max(viewDistance, 1e-3f));
    float3 originNormal = DecodeNormal(GetTexture(normalHandle).Load(int3(originPixel, 0)).xyz);
    float normalAgreement = saturate(dot(normal, originNormal));
    float normalWeight = normalAgreement * normalAgreement * normalAgreement * normalAgreement;
    float geometryWeight = planeWeight * normalWeight;
    if (geometryWeight <= 1e-4f)
    {
        return;
    }

    float4 ray = GetTexture(rayDataHandle).Load(int3(tracePixel, 0));
    float3 rayDirection = ReflectionOctDecode(ray.xy);
    float hitDistance = ray.z;

    // Re-aim at the hit point from here. A miss saw the sky, which is at infinity from anywhere.
    float3 toHit = hitDistance < 0.0f
        ? rayDirection
        : origin + rayDirection * hitDistance - position;
    float3 lightDirection = normalize(toHit);
    float nDotL = dot(normal, lightDirection);
    if (nDotL <= 0.0f)
    {
        return;
    }

    float nDotH = saturate(dot(normal, normalize(viewDirection + lightDirection)));
    float lobe = ReflectionGgxLobe(nDotV, nDotL, nDotH, alpha);

    // Down-weighting each ray by its own brightness (Karis) keeps the few rays that found the sun-lit
    // wall or the sky from swamping their neighbours, which is most of what reads as sparkle. It biases
    // the average slightly towards the darker rays, far less visibly than the noise it removes.
    float brightnessWeight = rcp(1.0f + dot(radiance.rgb, float3(0.2126f, 0.7152f, 0.0722f)));
    float weight = lobe * exp2(-ray.w) * geometryWeight * brightnessWeight;
    accumulator.radianceSum += radiance.rgb * weight;
    accumulator.distanceSum += (hitDistance < 0.0f ? RESOLVE_MISS_DISTANCE : length(toHit)) * weight;
    accumulator.weightSum += weight;
}

[numthreads(8, 8, 1)]
void ReflectionsResolveCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 fullSize = uint2(fullResolutionX, fullResolutionY);
    uint2 fullPixel = dispatchThreadId.xy;
    if (any(fullPixel >= fullSize))
    {
        return;
    }

    RWTexture2D<float4> outputTexture = GetRWTexture(outputHandle);
    // Either way, a zero or negative alpha means no resolved reflection here.
    float4 noReflection = float4(0.0f, 0.0f, 0.0f, outputHitDistance != 0u ? -1.0f : 0.0f);
    float depth = GetTexture(depthHandle).Load(int3(fullPixel, 0)).r;
    if (IsBackgroundDepth(depth))
    {
        outputTexture[fullPixel] = noReflection;
        return;
    }

    float roughness = GetTexture(materialHandle).Load(int3(fullPixel, 0)).g;
    float roughnessFade = ReflectionRoughnessFade(roughness, maxRoughness);
    if (roughnessFade <= 0.0f)
    {
        outputTexture[fullPixel] = noReflection;
        return;
    }

    float2 uv = (float2(fullPixel) + 0.5f) / float2(fullSize);
    float3 position = ReconstructCameraRelativePosition(uv, depth);
    float viewDistance = length(position);
    float3 viewDirection = normalize(-position);
    float3 normal = DecodeNormal(GetTexture(normalHandle).Load(int3(fullPixel, 0)).xyz);
    float nDotV = max(dot(normal, viewDirection), 1e-4f);
    float alpha = ReflectionGgxAlpha(roughness);

    uint2 traceSize = uint2(traceResolutionX, traceResolutionY);
    float2 tracePosition = uv * float2(traceSize) - 0.5f;
    int2 nearestTracePixel = ClampTracePixel(int2(round(tracePosition)), traceSize);

    ResolveAccumulator accumulator;
    accumulator.radianceSum = 0.0f.xxx;
    accumulator.distanceSum = 0.0f;
    accumulator.weightSum = 0.0f;
    AccumulateRay(
        accumulator,
        nearestTracePixel,
        traceSize,
        fullSize,
        position,
        normal,
        viewDirection,
        nDotV,
        alpha,
        viewDistance);

    // A Vogel disk, rotated per pixel and per frame so the gather pattern does not imprint on the image
    // and temporal accumulation sees different neighbours each frame.
    float radius = ResolveRadius(roughness);
    float rotation = float(ReflectionHash(fullPixel.x * 7919u + ReflectionHash(fullPixel.y * 104729u + frameIndex)) & 0xFFFFu) /
        65536.0f * 2.0f * PI;
    [unroll]
    for (uint sampleIndex = 0u; sampleIndex < RESOLVE_DISK_SAMPLE_COUNT; sampleIndex++)
    {
        float sampleRadius = radius * sqrt((float(sampleIndex) + 0.5f) / float(RESOLVE_DISK_SAMPLE_COUNT));
        float angle = float(sampleIndex) * GOLDEN_ANGLE + rotation;
        int2 tracePixel = ClampTracePixel(
            int2(round(tracePosition + float2(cos(angle), sin(angle)) * sampleRadius)),
            traceSize);
        AccumulateRay(
            accumulator,
            tracePixel,
            traceSize,
            fullSize,
            position,
            normal,
            viewDirection,
            nDotV,
            alpha,
            viewDistance);
    }

    if (accumulator.weightSum <= 1e-8f)
    {
        // No usable ray nearby: hand the pixel back to the probe and sky fallback.
        outputTexture[fullPixel] = noReflection;
        return;
    }

    float3 radiance = accumulator.radianceSum / accumulator.weightSum;
    float hitDistance = accumulator.distanceSum / accumulator.weightSum;
    outputTexture[fullPixel] = float4(radiance, outputHitDistance != 0u ? max(hitDistance, 1e-3f) : roughnessFade);
}
