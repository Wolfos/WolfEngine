// What the water surface shader and the screen-space water passes share: reading the water map window around the
// camera. See docs/water.md.

import "../Common/common_bindless.slang";

// Mirrors WaterMap.NoWaterThreshold: a stored height at or below it means no water.
static const float WATER_NO_WATER_THRESHOLD = -1.0e29f;

// The water map window as WaterViewState uploads it: an R32F texture of surface heights and an RGBA16F texture of
// (flow x, flow z, foam, look), rows along world X, the first texel's corner at the origin. Outside it there is no water.
struct WaterMapWindowParams
{
    // Origin X and Z in world metres, texel size in metres, and texels per side.
    float4 originTexelSize;
    uint heightHandle;
    uint surfaceHandle;
    // Non-zero when the window holds any water.
    uint enabled;
    uint pad0;
};

struct WaterMapSample
{
    bool valid;
    float height;
    float2 flow;
    float foam;
    // The WaterMapShape.Look of the nearest texel with water.
    uint look;
};

WaterMapSample MakeDryWaterMapSample()
{
    WaterMapSample sample;
    sample.valid = false;
    sample.height = WATER_NO_WATER_THRESHOLD;
    sample.flow = 0.0f.xx;
    sample.foam = 0.0f;
    sample.look = 0u;
    return sample;
}

// The surface at a world XZ position, filtered from the four nearest texels that hold water, so a bank does not blend
// the surface with the no-water sentinel. Mirrors WaterMap.TrySample.
WaterMapSample SampleWaterMap(WaterMapWindowParams window, float2 worldXZ)
{
    WaterMapSample result = MakeDryWaterMapSample();
    if (window.enabled == 0u)
    {
        return result;
    }

    float texelSize = window.originTexelSize.z;
    int texels = int(window.originTexelSize.w);
    float2 texelPosition = (worldXZ - window.originTexelSize.xy) / texelSize - 0.5f;
    int2 base = int2(floor(texelPosition));
    float2 t = texelPosition - float2(base);

    Texture2D<float4> heights = GetTexture(window.heightHandle);
    Texture2D<float4> surface = GetTexture(window.surfaceHandle);
    float weightSum = 0.0f;
    float height = 0.0f;
    float2 flow = 0.0f.xx;
    float foam = 0.0f;
    float lookWeight = 0.0f;
    uint look = 0u;
    [unroll]
    for (int dz = 0; dz < 2; dz++)
    {
        [unroll]
        for (int dx = 0; dx < 2; dx++)
        {
            int2 texel = base + int2(dx, dz);
            if (any(texel < 0) || any(texel >= texels))
            {
                continue;
            }

            float weight = (dx == 0 ? 1.0f - t.x : t.x) * (dz == 0 ? 1.0f - t.y : t.y);
            float texelHeight = heights.Load(int3(texel, 0)).r;
            if (weight <= 0.0f || texelHeight <= WATER_NO_WATER_THRESHOLD)
            {
                continue;
            }

            float4 texelSurface = surface.Load(int3(texel, 0));
            weightSum += weight;
            height += texelHeight * weight;
            flow += texelSurface.xy * weight;
            foam += texelSurface.z * weight;
            if (weight > lookWeight)
            {
                lookWeight = weight;
                look = uint(texelSurface.w + 0.5f);
            }
        }
    }

    if (weightSum <= 0.0f)
    {
        return result;
    }

    result.valid = true;
    result.height = height / weightSum;
    result.flow = flow / weightSum;
    result.foam = foam / weightSum;
    result.look = look;
    return result;
}
