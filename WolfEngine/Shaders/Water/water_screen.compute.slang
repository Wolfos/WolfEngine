// The water passes that work on the whole screen: copying the lit scene for the water surface to refract, and
// fogging what is seen under water. See docs/water.md.

import "../Common/common.slang";
import "../Common/common_bindless.slang";
import "water_common.slang";

// The linear view depth the refraction copy stores for the sky, far beyond any water's absorption.
static const float WATER_SKY_VIEW_DEPTH = 1.0e6f;

// Mirrors WaterRuntimeCache.MaxLooks.
static const uint WATER_MAX_LOOKS = 8u;

cbuffer WaterScreenParams : register(b0)
{
    row_major float4x4 invProjection;
    // Camera-relative: it reconstructs positions relative to the camera, as the G-buffer passes store them.
    row_major float4x4 invViewProjection;
    float4 cameraPosition;
    // Per look: absorption per metre in rgb, and the light the water scatters toward the camera, as radiance, in rgb.
    float4 lookAbsorption[WATER_MAX_LOOKS];
    float4 lookScatter[WATER_MAX_LOOKS];
    WaterMapWindowParams waterMap;
    WaterOceanParams waterOcean;
    uint lightingHandle;
    uint depthHandle;
    uint colorCopyHandle;
    uint depthCopyHandle;
    uint width;
    uint height;
    uint _pad0;
    uint _pad1;
};

float3 ReconstructCameraRelative(uint2 pixel, float depth)
{
    float2 ndc;
    ndc.x = (float(pixel.x) + 0.5f) / float(width) * 2.0f - 1.0f;
    ndc.y = -((float(pixel.y) + 0.5f) / float(height) * 2.0f - 1.0f);

    float4 position = mul(float4(ndc, depth, 1.0f), invViewProjection);
    return position.xyz / position.w;
}

// Copies the lit scene, and the scene's linear view depth, for the water lane to read while it draws over both.
[numthreads(8, 8, 1)]
void CSCopyRefraction(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= width || id.y >= height)
    {
        return;
    }

    Texture2D<float4> lighting = GetTexture(lightingHandle);
    Texture2D<float4> depth = GetTexture(depthHandle);
    RWTexture2D<float4> colorCopy = GetRWTexture(colorCopyHandle);
    RWTexture2D<float4> depthCopy = GetRWTexture(depthCopyHandle);

    colorCopy[id.xy] = lighting.Load(int3(id.xy, 0));

    float deviceDepth = depth.Load(int3(id.xy, 0)).r;
    float viewDepth = WATER_SKY_VIEW_DEPTH;
    if (IsBackgroundDepth(deviceDepth) == false)
    {
        viewDepth = abs(ReconstructViewPosition(id.xy, uint2(width, height), deviceDepth, invProjection).z);
    }

    depthCopy[id.xy] = float4(viewDepth, 0.0f, 0.0f, 0.0f);
}

// Fogs each pixel by the water between the camera and what the pixel shows. A pixel is under water when its point on
// the near plane is below the surface, so the waterline cuts across the screen when the camera is half submerged, and
// a thin dark line marks it. The way through the water ends at the scene or where the view comes out of the surface.
[numthreads(8, 8, 1)]
void CSUnderwater(uint3 id : SV_DispatchThreadID)
{
    if (id.x >= width || id.y >= height)
    {
        return;
    }

    float3 nearPoint = ReconstructCameraRelative(id.xy, WOLF_NEAR_DEPTH);
    float3 absoluteNear = nearPoint + cameraPosition.xyz;
    WaterMapSample map = SampleWaterSurface(waterMap, waterOcean, absoluteNear);
    if (map.valid == false)
    {
        return;
    }

    // How far the near plane moves per pixel row, so the waterline keeps a steady width on screen.
    float3 nextRowNear = ReconstructCameraRelative(uint2(id.x, min(id.y + 1u, height - 1u)), WOLF_NEAR_DEPTH);
    float rowStep = max(abs(nextRowNear.y - nearPoint.y), 1e-6f);
    float belowSurface = map.height - absoluteNear.y;
    float waterline = 1.0f - saturate(abs(belowSurface) / (rowStep * 1.5f));
    if (belowSurface <= 0.0f && waterline <= 0.0f)
    {
        return;
    }

    RWTexture2D<float4> lighting = GetRWTexture(lightingHandle);
    Texture2D<float4> depth = GetTexture(depthHandle);
    float4 color = lighting[id.xy];

    if (belowSurface > 0.0f)
    {
        float deviceDepth = depth.Load(int3(id.xy, 0)).r;
        float3 farPoint = ReconstructCameraRelative(id.xy, IsBackgroundDepth(deviceDepth) ? WOLF_FAR_DEPTH : deviceDepth);
        float3 ray = farPoint - nearPoint;
        float sceneDistance = length(ray);
        float3 direction = ray / max(sceneDistance, 1e-4f);
        float travel = IsBackgroundDepth(deviceDepth) ? WATER_SKY_VIEW_DEPTH : sceneDistance;

        // Looking up, the view leaves the water at the surface above the near point.
        if (direction.y > 1e-4f)
        {
            travel = min(travel, belowSurface / direction.y);
        }

        uint look = min(map.look, WATER_MAX_LOOKS - 1u);
        float3 transmittance = exp(-lookAbsorption[look].rgb * travel);
        color.rgb = color.rgb * transmittance + lookScatter[look].rgb * (1.0f.xxx - transmittance);
    }

    color.rgb *= 1.0f - waterline * 0.6f;
    lighting[id.xy] = color;
}
