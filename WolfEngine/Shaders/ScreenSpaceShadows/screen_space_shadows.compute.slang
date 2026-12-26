// Sun shadows found by marching from each pixel toward the sun through the depth buffer. They add the fine shadows that
// shadow maps leave out, such as those between grass blades, and take over where the shadow maps end. The target holds
// the sun's visibility with the strength already applied. See docs/screen-space-shadows.md.
import "../Common/common.slang";
import "../Common/common_bindless.slang";
import "../Common/common_lighting.slang";
import "../Common/gbuffer_shading_model.slang";

cbuffer BindlessHandles : register(b0)
{
    uint depthHandle;
    uint normalHandle;
    uint outputHandle;
};

cbuffer ScreenSpaceShadowSettings : register(b1)
{
    row_major float4x4 projection;
    row_major float4x4 inverseProjection;
    row_major float4x4 viewMatrix;
    /// World-space direction toward the sun in xyz.
    float4 directionToLight;
    uint frameSizeX;
    uint frameSizeY;
    uint stepCount;
    uint jitterIndex;
    float nearStrength;
    float farStrength;
    float shadowMapFadeStart;
    float shadowMapMaxDistance;
    /// The ray's length as a fraction of the height of the view at the pixel's depth.
    float rayLength;
    /// How deep surfaces are assumed to be behind what the depth buffer shows, as a fraction of the ray's length.
    float thickness;
    float nearPlane;
};

float InterleavedGradientNoise(float2 pixel)
{
    return frac(52.9829189f * frac(dot(pixel, float2(0.06711056f, 0.00583715f))));
}

/// Projects a view-space position to UV in xy and one over its view depth in z. All three are linear along a
/// screen-space line.
float3 ProjectToScreen(float3 viewPosition)
{
    float4 clip = mul(float4(viewPosition, 1.0f), projection);
    float2 ndc = clip.xy / clip.w;
    return float3(ndc.x * 0.5f + 0.5f, 0.5f - ndc.y * 0.5f, 1.0f / viewPosition.z);
}

/// How much of the sun is blocked along the ray, from 0 to 1.
float TraceOcclusion(uint2 pixel, uint2 size, float3 viewPosition, float3 normal, float3 toLight)
{
    float viewHeight = 2.0f * viewPosition.z / projection[1][1];
    float pixelSize = viewHeight / float(size.y);
    float worldLength = rayLength * viewHeight;

    float3 start = viewPosition + normal * pixelSize;
    if (start.z + toLight.z * worldLength < nearPlane)
    {
        // The sun is behind the camera: stop the ray before it passes the near plane, where it cannot be projected.
        worldLength = max((nearPlane - start.z) / toLight.z, 0.0f);
    }

    float3 screenStart = ProjectToScreen(start);
    float3 screenEnd = ProjectToScreen(start + toLight * worldLength);
    float2 pixelDelta = (screenEnd.xy - screenStart.xy) * float2(size);
    float pixelLength = max(abs(pixelDelta.x), abs(pixelDelta.y));
    if (pixelLength < 1.0f)
    {
        return 0.0f;
    }

    // More than one step per pixel would test the same texel again.
    uint steps = min(stepCount, uint(ceil(pixelLength)));
    float jitter = InterleavedGradientNoise(float2(pixel) + 5.588238f * float(jitterIndex & 63u));
    float maxGap = max(thickness * rayLength * viewHeight, pixelSize);
    Texture2D<float4> depthTexture = GetTexture(depthHandle);

    for (uint i = 0u; i < steps; ++i)
    {
        float t = (float(i) + jitter) / float(steps);
        float3 rayPoint = lerp(screenStart, screenEnd, t);
        if (any(rayPoint.xy < 0.0f) || any(rayPoint.xy >= 1.0f))
        {
            break;
        }

        uint2 samplePixel = uint2(rayPoint.xy * float2(size));
        if (all(samplePixel == pixel))
        {
            continue;
        }

        float sampleDepth = depthTexture.Load(int3(samplePixel, 0)).r;
        if (IsBackgroundDepth(sampleDepth))
        {
            continue;
        }

        float3 samplePosition = ReconstructViewPosition(samplePixel, size, sampleDepth, inverseProjection);
        float gap = 1.0f / rayPoint.z - samplePosition.z;

        // The occluder must also stand above the receiver's own plane. On a surface seen at a grazing angle the depth
        // changes by more than the gap within a pixel, and the surface would shadow itself without this.
        float height = dot(samplePosition - viewPosition, normal);
        if (gap > pixelSize && gap < maxGap && height > pixelSize)
        {
            // Fade the end of the ray, so a shadow longer than it does not stop at a hard edge.
            return 1.0f - smoothstep(0.7f, 1.0f, t);
        }
    }

    return 0.0f;
}

[numthreads(8, 8, 1)]
void ScreenSpaceShadowsCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 size = uint2(frameSizeX, frameSizeY);
    uint2 pixel = dispatchThreadId.xy;
    if (any(pixel >= size))
    {
        return;
    }

    RWTexture2D<float4> output = GetRWTexture(outputHandle);
    float depth = GetTexture(depthHandle).Load(int3(pixel, 0)).r;
    if (IsBackgroundDepth(depth))
    {
        output[pixel] = float4(1.0f, 1.0f, 1.0f, 1.0f);
        return;
    }

    float3 viewPosition = ReconstructViewPosition(pixel, size, depth, inverseProjection);
    float farBlend = ComputeShadowMapFade(length(viewPosition), shadowMapFadeStart, shadowMapMaxDistance);
    float strength = lerp(nearStrength, farStrength, farBlend);

    float4 normalSample = GetTexture(normalHandle).Load(int3(pixel, 0));
    float3 normal = DecodeNormal(normalSample.xyz);
    float facing = dot(normal, directionToLight.xyz);
    float translucency;
    bool isFoliage = DecodeGBufferFoliage(normalSample.w, translucency);
    if (strength <= 0.0f || (facing <= 0.0f && isFoliage == false))
    {
        output[pixel] = float4(1.0f, 1.0f, 1.0f, 1.0f);
        return;
    }

    // Light coming through a leaf leaves from the side the sun is on, as in the shadow map lookup.
    normal = facing < 0.0f ? -normal : normal;
    float3 viewNormal = normalize(mul(float4(normal, 0.0f), viewMatrix).xyz);
    float3 viewToLight = normalize(mul(float4(directionToLight.xyz, 0.0f), viewMatrix).xyz);
    float visibility = 1.0f - strength * TraceOcclusion(pixel, size, viewPosition, viewNormal, viewToLight);
    output[pixel] = float4(visibility, visibility, visibility, 1.0f);
}
