// What the water surface shader and the screen-space water passes share: reading the water map window around the
// camera. See docs/water.md.

import "../Common/common_bindless.slang";

// Mirrors WaterMap.NoWaterThreshold: a stored height at or below it means no water.
static const float WATER_NO_WATER_THRESHOLD = -1.0e29f;

// The water map window as WaterViewState uploads it: an R32F texture of surface heights and an RGBA16F texture of
// (flow x, flow z, foam, look), rows along world X, the first texel's corner at the origin. Outside it there is no water.
// The textures are stored toroidally, so moving the window rewrites only the texels that came into view: see
// WaterWindowStorageTexel.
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

// Where the window's textures hold a global texel: at its coordinates modulo the window size. Mirrors
// WaterViewState.GetStorageTexel.
int2 WaterWindowStorageTexel(int2 globalTexel, int texels)
{
    return ((globalTexel % texels) + texels) % texels;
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
    // The origin is a whole number of texels, so rounding recovers it exactly.
    int2 originTexel = int2(round(window.originTexelSize.xy / texelSize));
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
            int2 storageTexel = WaterWindowStorageTexel(originTexel + texel, texels);
            float texelHeight = heights.Load(int3(storageTexel, 0)).r;
            if (weight <= 0.0f || texelHeight <= WATER_NO_WATER_THRESHOLD)
            {
                continue;
            }

            float4 texelSurface = surface.Load(int3(storageTexel, 0));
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

// Mirrors WaterOceanWaves.WaveCount and SampleIterations.
static const uint WATER_OCEAN_WAVE_COUNT = 8u;
static const uint WATER_OCEAN_SAMPLE_ITERATIONS = 4u;

// The ocean grid draws a wave at full height out to this many of its wavelengths from the camera, and fades it out
// by twice as far, where the grid is too coarse to draw it. See WaterOceanGrid.
static const float WATER_OCEAN_FADE_WAVELENGTHS = 4.0f;

// The frame's ocean, as WaterViewState.WriteOcean writes it: Gerstner waves, mirroring WaterOceanWaves. A point of the
// calm sea at x moves to x + direction * chop * cos(theta) and up by amplitude * sin(theta), where theta is
// wavenumber * dot(direction, x) - phase.
struct WaterOceanParams
{
    // Sea level, non-zero when there is an ocean, the most the waves raise the surface above sea level, and the look
    // under-water fog uses for it.
    float4 seaLevelEnabledMaxHeightLook;
    // Per wave: direction x and z, wavenumber in radians per metre, and amplitude in metres.
    float4 waveDirectionNumberAmplitude[WATER_OCEAN_WAVE_COUNT];
    // Per wave: how far it pushes the surface sideways, its phase at this frame's water time, its wavelength, and 0.
    float4 waveChopPhase[WATER_OCEAN_WAVE_COUNT];
};

bool IsOceanEnabled(WaterOceanParams ocean)
{
    return ocean.seaLevelEnabledMaxHeightLook.y > 0.5f;
}

struct OceanWaves
{
    // Where the rest point moves to, from its rest position at sea level.
    float3 offset;
    // How where it lands changes with the rest point: (dX/dx, dX/dz, dZ/dx, dZ/dz).
    float4 jacobian;
    float3 normal;
};

// The waves at a rest point of the calm sea. With fadeDistance above zero, each wave is faded by that distance from
// the camera as the grid draws it; at zero every wave is whole, as the CPU's WaterOceanWaves evaluates them.
OceanWaves EvaluateOceanWaves(WaterOceanParams ocean, float2 restPosition, float fadeDistance)
{
    float3 offset = 0.0f.xxx;
    float sxx = 0.0f;
    float sxz = 0.0f;
    float szz = 0.0f;
    float slopeX = 0.0f;
    float slopeZ = 0.0f;
    [unroll]
    for (uint i = 0u; i < WATER_OCEAN_WAVE_COUNT; i++)
    {
        float4 wave = ocean.waveDirectionNumberAmplitude[i];
        float4 chopPhase = ocean.waveChopPhase[i];
        float weight = 1.0f;
        if (fadeDistance > 0.0f)
        {
            weight = saturate(2.0f - fadeDistance / max(WATER_OCEAN_FADE_WAVELENGTHS * chopPhase.z, 1e-3f));
        }

        float amplitude = wave.w * weight;
        float chop = chopPhase.x * weight;
        float theta = wave.z * dot(wave.xy, restPosition) - chopPhase.y;
        float s = sin(theta);
        float c = cos(theta);
        offset.x += wave.x * chop * c;
        offset.z += wave.y * chop * c;
        offset.y += amplitude * s;

        float horizontal = wave.z * chop * s;
        sxx += horizontal * wave.x * wave.x;
        sxz += horizontal * wave.x * wave.y;
        szz += horizontal * wave.y * wave.y;

        float vertical = wave.z * amplitude * c;
        slopeX += vertical * wave.x;
        slopeZ += vertical * wave.y;
    }

    OceanWaves result;
    result.offset = offset;
    result.jacobian = float4(1.0f - sxx, -sxz, -sxz, 1.0f - szz);
    float3 tangentX = float3(1.0f - sxx, slopeX, -sxz);
    float3 tangentZ = float3(-sxz, slopeZ, 1.0f - szz);
    result.normal = normalize(cross(tangentZ, tangentX));
    return result;
}

// The ocean's surface height at a world XZ position, with every wave whole. The waves push the surface sideways, so
// this searches for the rest point that lands there by Newton's method. Mirrors WaterOceanWaves.Sample.
float SampleOceanHeight(WaterOceanParams ocean, float2 position)
{
    float2 rest = position;
    [unroll]
    for (uint iteration = 0u; iteration < WATER_OCEAN_SAMPLE_ITERATIONS; iteration++)
    {
        OceanWaves waves = EvaluateOceanWaves(ocean, rest, 0.0f);
        float2 error = rest + waves.offset.xz - position;
        float4 j = waves.jacobian;
        float determinant = j.x * j.w - j.y * j.z;
        if (abs(determinant) < 1e-4f)
        {
            rest -= error;
        }
        else
        {
            rest -= float2(j.w * error.x - j.y * error.y, j.x * error.y - j.z * error.x) / determinant;
        }
    }

    return ocean.seaLevelEnabledMaxHeightLook.x + EvaluateOceanWaves(ocean, rest, 0.0f).offset.y;
}

// The water surface at a world XZ position: the water map's, or the ocean's where it is higher. Points above the
// highest crest leave the ocean out without searching its waves, as nothing there can be under it; the margin keeps
// the waterline's dark line, which is drawn just above the surface too. Mirrors WaterSurface.
WaterMapSample SampleWaterSurface(WaterMapWindowParams window, WaterOceanParams ocean, float3 worldPosition)
{
    WaterMapSample sample = SampleWaterMap(window, worldPosition.xz);
    if (IsOceanEnabled(ocean) == false ||
        worldPosition.y > ocean.seaLevelEnabledMaxHeightLook.x + ocean.seaLevelEnabledMaxHeightLook.z + 0.1f)
    {
        return sample;
    }

    float oceanHeight = SampleOceanHeight(ocean, worldPosition.xz);
    if (sample.valid && sample.height >= oceanHeight)
    {
        return sample;
    }

    WaterMapSample result;
    result.valid = true;
    result.height = oceanHeight;
    result.flow = 0.0f.xx;
    result.foam = 0.0f;
    result.look = uint(ocean.seaLevelEnabledMaxHeightLook.w + 0.5f);
    return result;
}

// The ocean grid's vertex shader gives its tangent a sign of this size; every other mesh's is 1. Shading normalises the
// bitangent, so only the sign matters there, and the water lane's fragment shader tells the ocean by it.
static const float WATER_OCEAN_TANGENT_SIGN = 2.0f;

// Where an ocean grid vertex is drawn: see WaterOceanGrid for its layout.
struct OceanGridVertex
{
    float3 worldPosition;
    float3 normal;
    // Where on the calm sea the vertex comes from, which the surface's texture coordinates follow.
    float2 restPosition;
};

// A grid vertex's rest position: its offset from the camera snapped to the vertex's spacing, so it stays on the same
// point of the sea as the camera moves. Mirrors WaterOceanGrid.GetVertexPosition.
float2 OceanGridVertexPosition(float3 localPosition, float2 uv, float3 camera)
{
    float snap = uv.x;
    return floor(camera.xz / snap) * snap + localPosition.xz;
}

// How far a rest point is from the camera, as the grid's rings measure it: along whichever axis is further.
float OceanGridFadeDistance(float2 restPosition, float3 camera)
{
    float2 delta = abs(restPosition - camera.xz);
    return max(max(delta.x, delta.y), 1e-3f);
}

OceanGridVertex PlaceOceanGridVertex(
    WaterOceanParams ocean,
    float3 localPosition,
    float2 uv,
    float4 tangent,
    float seaLevel,
    float3 camera)
{
    float2 rest = OceanGridVertexPosition(localPosition, uv, camera);
    float3 offset;
    float3 normal;
    if (uv.y > 0.5f)
    {
        // Every other vertex of a ring's outer edge sits halfway between two of the next ring's, which draws the edge
        // straight between them, so it takes the average of their waves.
        float2 along = tangent.xz * tangent.w;
        float2 before = rest - along;
        float2 after = rest + along;
        OceanWaves a = EvaluateOceanWaves(ocean, before, OceanGridFadeDistance(before, camera));
        OceanWaves b = EvaluateOceanWaves(ocean, after, OceanGridFadeDistance(after, camera));
        offset = (a.offset + b.offset) * 0.5f;
        normal = normalize(a.normal + b.normal);
    }
    else
    {
        OceanWaves waves = EvaluateOceanWaves(ocean, rest, OceanGridFadeDistance(rest, camera));
        offset = waves.offset;
        normal = waves.normal;
    }

    OceanGridVertex vertex;
    vertex.worldPosition = float3(rest.x + offset.x, seaLevel + offset.y, rest.y + offset.z);
    vertex.normal = normal;
    vertex.restPosition = rest;
    return vertex;
}
