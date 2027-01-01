import "constants.slang";
import "common_bindless.slang";

static const uint MAX_DIRECTIONAL_LIGHTS = 4;
static const float IBL_EXPOSURE = 0.75f;
static const uint CLUSTER_TILE_SIZE = 64;
static const uint CLUSTER_Z_SLICE_COUNT = 24;
static const uint CLUSTER_MAX_LIGHTS_PER_CLUSTER = 64;

struct DirectionalLightData
{
    float4 colorIntensity;
    float4 directionAndType;
};

struct PointLightData
{
    float4 colorIntensity;
    float4 worldPositionRange;
    float4 viewPositionRange;
};

struct ClusterHeader
{
    uint offset;
    uint count;
};

struct ClusterAabb
{
    float4 minPoint;
    float4 maxPoint;
};

struct SurfaceLightingInput
{
    float3 worldPos;
    float3 normal;
    float3 albedo;
    float metallic;
    float roughness;
    float occlusion;
    float3 emissive;
    // A clear coat over the surface, sharing its normal. Zero strength for none; see clear_coat.slang.
    float clearCoat;
    float clearCoatRoughness;
    // How much brighter than the smooth highlight the sun's is, less one: the glints of glints.slang. Zero for none.
    float sunGlint;
    // How much screen-space shadows darken the light that casts the shadow maps. Zero for none.
    float screenSpaceShadow;
    // How far the shadow maps have faded out for screen-space shadows to take over, from 0 to 1. Zero for not at all.
    float shadowMapFade;
};

// Reflectance at normal incidence of a coat with an index of refraction of 1.5, such as varnish or lacquer.
static const float CLEAR_COAT_F0 = 0.04f;

float3 DecodeNormal(float3 encoded)
{
    return normalize(encoded * 2.0f - 1.0f);
}

float2 DirToEnvUV(float3 dir)
{
    dir = normalize(dir);
    float u = atan2(dir.z, dir.x) / (2.0f * PI) + 0.5f;
    float v = acos(clamp(dir.y, -1.0f, 1.0f)) / PI;
    return float2(1.0f - u, v);
}

/// Inverse of DirToEnvUV: the world direction a sky texture stores at uv.
float3 EnvUVToDir(float2 uv)
{
    float phi = (1.0f - 2.0f * uv.x) * PI;
    float theta = uv.y * PI;
    float sinTheta = sin(theta);
    return float3(cos(phi) * sinTheta, cos(theta), sin(phi) * sinTheta);
}

float3 SampleEnvironment(uint environmentHandle, uint samplerHandle, float3 dir)
{
    float2 envUV = DirToEnvUV(dir);
    Texture2D<float4> environmentTex = GetTexture(environmentHandle);
    SamplerState linearSampler = GetSampler(samplerHandle);
    return environmentTex.SampleLevel(linearSampler, envUV, 0.0f).rgb;
}

float3 SamplePrefiltered(uint prefilteredHandle, uint samplerHandle, float3 dir, float roughness)
{
    const float sliceCount = 6.0f;
    float2 uv = DirToEnvUV(dir);
    float slice = saturate(roughness) * (sliceCount - 1.0f);
    float slice0 = floor(slice);
    float slice1 = min(slice0 + 1.0f, sliceCount - 1.0f);
    float t = slice - slice0;
    float sliceHeight = 1.0f / sliceCount;
    float v0 = (uv.y + slice0) * sliceHeight;
    float v1 = (uv.y + slice1) * sliceHeight;
    Texture2D<float4> prefilteredTex = GetTexture(prefilteredHandle);
    SamplerState linearSampler = GetSampler(samplerHandle);
    float3 p0 = prefilteredTex.SampleLevel(linearSampler, float2(uv.x, v0), 0.0f).rgb;
    float3 p1 = prefilteredTex.SampleLevel(linearSampler, float2(uv.x, v1), 0.0f).rgb;
    return lerp(p0, p1, t);
}

float3 FresnelSchlick(float cosTheta, float3 F0)
{
    float f = pow(1.0f - cosTheta, 5.0f);
    return F0 + (1.0f - F0) * f;
}

/// Whether a surface has a clear coat. The lighting passes compile coats out with WOLF_NO_CLEAR_COAT while no material
/// has one, because the code costs time even on pixels that skip it. See docs/clear-coat.md.
bool HasClearCoat(SurfaceLightingInput surface)
{
#ifdef WOLF_NO_CLEAR_COAT
    return false;
#else
    return surface.clearCoat > 0.0f;
#endif
}

/// The share of light a surface's coat reflects at an angle; the rest reaches the surface under it.
float ClearCoatFresnel(SurfaceLightingInput surface, float cosTheta)
{
    float f = pow(1.0f - cosTheta, 5.0f);
    return surface.clearCoat * (CLEAR_COAT_F0 + (1.0f - CLEAR_COAT_F0) * f);
}

float DistributionGGX(float NdotH, float alpha)
{
    float a2 = alpha * alpha;
    float denom = (NdotH * NdotH) * (a2 - 1.0f) + 1.0f;
    return a2 / max(PI * denom * denom, 1e-5f);
}

float GeometrySchlickGGX(float NdotV, float alpha)
{
    float k = (alpha + 1.0f);
    k = (k * k) / 8.0f;
    return NdotV / max(NdotV * (1.0f - k) + k, 1e-5f);
}

float GeometrySmith(float NdotV, float NdotL, float alpha)
{
    float ggxV = GeometrySchlickGGX(NdotV, alpha);
    float ggxL = GeometrySchlickGGX(NdotL, alpha);
    return ggxV * ggxL;
}

float BurleyDiffuse(float NdotV, float NdotL, float LdotH, float roughness)
{
    // Disney's Burley diffuse model. Its retro-reflection term keeps rough,
    // non-metallic surfaces from reading as perfectly Lambertian at grazing angles.
    float f90 = 0.5f + 2.0f * roughness * LdotH * LdotH;
    float lightScatter = 1.0f + (f90 - 1.0f) * pow(1.0f - NdotL, 5.0f);
    float viewScatter = 1.0f + (f90 - 1.0f) * pow(1.0f - NdotV, 5.0f);
    return lightScatter * viewScatter;
}

// Clamp on the receiver slope (tan of the angle between surface normal and light) used for the
// receiver-plane depth. Past this the surface is lit at under ~6 degrees and N.L has all but
// removed the light, so letting the plane depth run away there would only trade acne for leaks.
static const float ShadowMaxReceiverSlope = 10.0f;

// Depth of the receiver's own surface at the centre of each shadow-map texel, so that a texel is
// compared against the plane the receiver lies on rather than against the receiver's centre depth.
struct ShadowReceiverPlane
{
    float depth;
    float2 uv;
    // d(depth)/d(uv) of the receiver plane in shadow-map space.
    float2 depthGradient;
};

float ShadowCompare(float shadowMapDepth, int2 texel, int2 shadowMapSize, ShadowReceiverPlane receiver)
{
    if (texel.x < 0 || texel.y < 0 || texel.x >= shadowMapSize.x || texel.y >= shadowMapSize.y)
    {
        return 1.0f;
    }

    float2 texelCenterUv = (float2(texel) + 0.5f) / float2(shadowMapSize);
    float receiverDepth = receiver.depth + dot(receiver.depthGradient, texelCenterUv - receiver.uv);
    return receiverDepth <= shadowMapDepth ? 1.0f : 0.0f;
}

/// Bilinearly filtered shadow test against the receiver plane. The 2x2 footprint is read with one
/// gather instead of four loads, which roughly halves the cost of the 9-tap filter. The gather is
/// taken at the footprint's shared corner so it selects exactly the texels the weights assume, and
/// texels outside the map are lit by the bounds test, so the sampler's address mode does not matter.
float SampleShadowBilinearPCF(Texture2D<float4> shadowMap, SamplerState gatherSampler, float2 sampleUV, int2 shadowMapSize, ShadowReceiverPlane receiver)
{
    float2 texelPos = sampleUV * float2(shadowMapSize) - 0.5f;
    int2 texel00 = int2(floor(texelPos));
    float2 fracPos = saturate(texelPos - float2(texel00));

    // Gather order: x = (0, 1), y = (1, 1), z = (1, 0), w = (0, 0).
    float2 gatherUv = (float2(texel00) + 1.0f) / float2(shadowMapSize);
    float4 depths = shadowMap.GatherRed(gatherSampler, gatherUv);

    float s00 = ShadowCompare(depths.w, texel00, shadowMapSize, receiver);
    float s10 = ShadowCompare(depths.z, texel00 + int2(1, 0), shadowMapSize, receiver);
    float s01 = ShadowCompare(depths.x, texel00 + int2(0, 1), shadowMapSize, receiver);
    float s11 = ShadowCompare(depths.y, texel00 + int2(1, 1), shadowMapSize, receiver);

    float sx0 = lerp(s00, s10, fracPos.x);
    float sx1 = lerp(s01, s11, fracPos.x);
    return lerp(sx0, sx1, fracPos.y);
}

// The receiver plane's depth gradient in shadow-map UV space, derived from the surface normal.
// Deferred lighting runs in compute and has no screen-space derivatives to take it from, and
// the normal gives the same answer for a flat receiver without the edge noise derivatives have.
float2 ComputeShadowReceiverDepthGradient(float3 normal, float3 lightDirection, float4x4 shadowViewProjection)
{
    float cosTheta = abs(dot(normal, lightDirection));
    float sinTheta = sqrt(saturate(1.0f - cosTheta * cosTheta));
    if (sinTheta <= 1e-4f)
    {
        return 0.0f.xx;
    }

    float3 tangent = normalize(cross(normal, abs(normal.y) < 0.99f ? float3(0.0f, 1.0f, 0.0f) : float3(1.0f, 0.0f, 0.0f)));
    float3 bitangent = cross(normal, tangent);
    float3 tangentClip = mul(float4(tangent, 0.0f), shadowViewProjection).xyz;
    float3 bitangentClip = mul(float4(bitangent, 0.0f), shadowViewProjection).xyz;
    // Clip XY to UV: u = x/2 + 1/2, v = 1/2 - y/2.
    float2 tangentUv = float2(0.5f, -0.5f) * tangentClip.xy;
    float2 bitangentUv = float2(0.5f, -0.5f) * bitangentClip.xy;

    // Solve dot(gradient, tangentUv) = tangentClip.z and dot(gradient, bitangentUv) = bitangentClip.z.
    float determinant = tangentUv.x * bitangentUv.y - tangentUv.y * bitangentUv.x;
    if (abs(determinant) <= 1e-20f)
    {
        return 0.0f.xx;
    }

    float2 gradient = float2(
        tangentClip.z * bitangentUv.y - tangentUv.y * bitangentClip.z,
        tangentUv.x * bitangentClip.z - tangentClip.z * bitangentUv.x) / determinant;
    // The gradient's magnitude is proportional to tan(theta); clamp that slope.
    float slope = sinTheta / max(cosTheta, 1e-4f);
    return gradient * min(1.0f, ShadowMaxReceiverSlope / slope);
}

// Fixed disk offsets in light space keep the pattern independent of camera jitter and frame number.
static const float2 ShadowDisk[12] =
{
    float2( 0.204124f,  0.000000f),
    float2(-0.260699f,  0.238822f),
    float2( 0.039904f, -0.454688f),
    float2( 0.328595f,  0.428593f),
    float2(-0.603011f, -0.106664f),
    float2( 0.571225f, -0.363367f),
    float2(-0.191063f,  0.710747f),
    float2(-0.364380f, -0.701589f),
    float2( 0.790557f,  0.288709f),
    float2(-0.822442f,  0.339494f),
    float2( 0.396470f, -0.847238f),
    float2( 0.292985f,  0.934073f)
};

// Accumulate separation and blocker coverage with bilinear weights. This keeps the estimated
// penumbra continuous as a sample crosses a texel boundary on a sloped receiver.
float2 ShadowBlockerSample(Texture2D<float4> shadowMap, SamplerState shadowSampler,
    float2 uv, float2 size, ShadowReceiverPlane receiver)
{
    float2 pos = uv * size - 0.5f;
    float2 base = floor(pos);
    float2 f = pos - base;
    float2 corner = (base + 1.0f) / size;
    float4 depths = shadowMap.GatherRed(shadowSampler, corner);

    // Gather order is lower left, lower right, upper right, upper left.
    float4 x = base.x + float4(0, 1, 1, 0);
    float4 y = base.y + float4(1, 1, 0, 0);
    float4 separation = receiver.depth - depths
        + receiver.depthGradient.x * ((x + 0.5f) / size.x - receiver.uv.x)
        + receiver.depthGradient.y * ((y + 0.5f) / size.y - receiver.uv.y);
    float4 weights = float4(1 - f.x, f.x, f.x, 1 - f.x) * float4(f.y, f.y, 1 - f.y, 1 - f.y);
    weights *= float4((x >= 0) & (x < size.x) & (y >= 0) & (y < size.y) & (separation > 0) & (depths < 1));
    return float2(dot(separation, weights), dot(weights, 1.0f.xxxx));
}

float SampleDirectionalPCSS(Texture2D<float4> shadowMap, SamplerState shadowSampler,
    int2 mapSize, ShadowReceiverPlane receiver, float depthToRadius, float maxRadius)
{
    float2 size = float2(mapSize);
    float searchRadius = clamp(receiver.depth * depthToRadius, 0.0f, maxRadius);
    if (searchRadius <= 0.5f)
    {
        return SampleShadowBilinearPCF(shadowMap, shadowSampler, receiver.uv, mapSize, receiver);
    }

    float2 blockers = ShadowBlockerSample(shadowMap, shadowSampler, receiver.uv, size, receiver);
    [unroll]
    for (int i = 0; i < 6; ++i)
    {
        float2 uv = receiver.uv + ShadowDisk[i * 2] * searchRadius / size;
        blockers += ShadowBlockerSample(shadowMap, shadowSampler, uv, size, receiver);
    }

    if (blockers.y <= 0.0f) return 1.0f;

    float radius = min(maxRadius, depthToRadius * blockers.x / blockers.y);
    // A subtexel penumbra is already covered by one bilinear comparison.
    if (radius < 0.25f)
    {
        return SampleShadowBilinearPCF(shadowMap, shadowSampler, receiver.uv, mapSize, receiver);
    }

    float visibility = 0.0f;
    [unroll]
    for (int i = 0; i < 12; ++i)
    {
        float2 uv = receiver.uv + ShadowDisk[i] * radius / size;
        visibility += SampleShadowBilinearPCF(shadowMap, shadowSampler, uv, mapSize, receiver);
    }

    return visibility / 12.0f;
}

float ComputeDirectionalShadow(
    float3 worldPos,
    float3 receiverNormal,
    float3 lightDirection,
    float4x4 shadowViewProjection,
    uint shadowMapHandle,
    uint shadowSamplerHandle,
    float2 shadowTexelSize,
    float depthBias,
    float normalOffset,
    float2 pcss)
{
    // Normal offset: look the receiver up slightly off its surface, by more the more grazing the
    // light. This replaces most of a depth bias without moving the shadow away from its caster,
    // which a depth bias does by depthBias / tan(theta) along the receiver.
    float nDotL = dot(receiverNormal, lightDirection);
    float3 shadowWorldPos = worldPos + receiverNormal * (normalOffset * saturate(1.0f - nDotL));

    float4 shadowPosH = mul(float4(shadowWorldPos, 1.0f), shadowViewProjection);
    if (shadowPosH.w <= 0.0f)
    {
        return 1.0f;
    }

    float3 shadowPos = shadowPosH.xyz / shadowPosH.w;
    float2 uv = float2(shadowPos.x * 0.5f + 0.5f, 1.0f - (shadowPos.y * 0.5f + 0.5f));
    if (uv.x <= 0.0f || uv.x >= 1.0f || uv.y <= 0.0f || uv.y >= 1.0f)
    {
        return 1.0f;
    }

    if (shadowPos.z <= 0.0f || shadowPos.z >= 1.0f)
    {
        return 1.0f;
    }

    Texture2D<float4> shadowMap = GetTexture(shadowMapHandle);
    SamplerState shadowSampler = GetSampler(shadowSamplerHandle);
    uint shadowWidth, shadowHeight;
    shadowMap.GetDimensions(shadowWidth, shadowHeight);
    int2 shadowMapSizeInt = int2(max(int(shadowWidth), 1), max(int(shadowHeight), 1));

    ShadowReceiverPlane receiver;
    receiver.depth = shadowPos.z - depthBias;
    receiver.uv = uv;
    receiver.depthGradient = ComputeShadowReceiverDepthGradient(receiverNormal, lightDirection, shadowViewProjection);

    if (pcss.y > 0.0f)
    {
        return SampleDirectionalPCSS(shadowMap, shadowSampler, shadowMapSizeInt, receiver, pcss.x, pcss.y);
    }

    float2 shadowMapSize = 1.0f / max(shadowTexelSize, 1e-6f.xx);
    float2 texelPos = uv * shadowMapSize + 0.5f;
    float2 baseTexel = floor(texelPos);
    float2 s = texelPos - baseTexel;

    float uw0 = 4.0f - 3.0f * s.x;
    float uw1 = 7.0f;
    float uw2 = 1.0f + 3.0f * s.x;
    float u0 = (3.0f - 2.0f * s.x) / uw0 - 2.0f;
    float u1 = (3.0f + s.x) / uw1;
    float u2 = s.x / uw2 + 2.0f;

    float vw0 = 4.0f - 3.0f * s.y;
    float vw1 = 7.0f;
    float vw2 = 1.0f + 3.0f * s.y;
    float v0 = (3.0f - 2.0f * s.y) / vw0 - 2.0f;
    float v1 = (3.0f + s.y) / vw1;
    float v2 = s.y / vw2 + 2.0f;

    float visibility = 0.0f;

    float2 sampleUV00 = (baseTexel + float2(u0, v0) - 0.5f) * shadowTexelSize;
    float2 sampleUV10 = (baseTexel + float2(u1, v0) - 0.5f) * shadowTexelSize;
    float2 sampleUV20 = (baseTexel + float2(u2, v0) - 0.5f) * shadowTexelSize;
    float2 sampleUV01 = (baseTexel + float2(u0, v1) - 0.5f) * shadowTexelSize;
    float2 sampleUV11 = (baseTexel + float2(u1, v1) - 0.5f) * shadowTexelSize;
    float2 sampleUV21 = (baseTexel + float2(u2, v1) - 0.5f) * shadowTexelSize;
    float2 sampleUV02 = (baseTexel + float2(u0, v2) - 0.5f) * shadowTexelSize;
    float2 sampleUV12 = (baseTexel + float2(u1, v2) - 0.5f) * shadowTexelSize;
    float2 sampleUV22 = (baseTexel + float2(u2, v2) - 0.5f) * shadowTexelSize;

    float w00 = uw0 * vw0;
    float w10 = uw1 * vw0;
    float w20 = uw2 * vw0;
    float w01 = uw0 * vw1;
    float w11 = uw1 * vw1;
    float w21 = uw2 * vw1;
    float w02 = uw0 * vw2;
    float w12 = uw1 * vw2;
    float w22 = uw2 * vw2;

    visibility += SampleShadowBilinearPCF(shadowMap, shadowSampler, sampleUV00, shadowMapSizeInt, receiver) * w00;
    visibility += SampleShadowBilinearPCF(shadowMap, shadowSampler, sampleUV10, shadowMapSizeInt, receiver) * w10;
    visibility += SampleShadowBilinearPCF(shadowMap, shadowSampler, sampleUV20, shadowMapSizeInt, receiver) * w20;
    visibility += SampleShadowBilinearPCF(shadowMap, shadowSampler, sampleUV01, shadowMapSizeInt, receiver) * w01;
    visibility += SampleShadowBilinearPCF(shadowMap, shadowSampler, sampleUV11, shadowMapSizeInt, receiver) * w11;
    visibility += SampleShadowBilinearPCF(shadowMap, shadowSampler, sampleUV21, shadowMapSizeInt, receiver) * w21;
    visibility += SampleShadowBilinearPCF(shadowMap, shadowSampler, sampleUV02, shadowMapSizeInt, receiver) * w02;
    visibility += SampleShadowBilinearPCF(shadowMap, shadowSampler, sampleUV12, shadowMapSizeInt, receiver) * w12;
    visibility += SampleShadowBilinearPCF(shadowMap, shadowSampler, sampleUV22, shadowMapSizeInt, receiver) * w22;

    float weightSum = w00 + w10 + w20 + w01 + w11 + w21 + w02 + w12 + w22;
    return weightSum > 0.0f ? visibility / weightSum : 1.0f;
}

float SampleDirectionalShadowCascade(
    float3 worldPos,
    float3 receiverNormal,
    float3 lightDirection,
    uint cascadeIndex,
    float4x4 shadowViewProjection0,
    float4x4 shadowViewProjection1,
    float4x4 shadowViewProjection2,
    uint shadowMapHandle0,
    uint shadowMapHandle1,
    uint shadowMapHandle2,
    uint shadowSamplerHandle,
    float2 shadowTexelSize,
    float3 shadowDepthBiases,
    float3 shadowNormalOffsets,
    float4 pcssParameters)
{
    if (cascadeIndex == 0u)
    {
        return ComputeDirectionalShadow(worldPos, receiverNormal, lightDirection, shadowViewProjection0, shadowMapHandle0,
            shadowSamplerHandle, shadowTexelSize, shadowDepthBiases.x, shadowNormalOffsets.x,
            float2(pcssParameters.x, pcssParameters.w));
    }

    if (cascadeIndex == 1u)
    {
        return ComputeDirectionalShadow(worldPos, receiverNormal, lightDirection, shadowViewProjection1, shadowMapHandle1,
            shadowSamplerHandle, shadowTexelSize, shadowDepthBiases.y, shadowNormalOffsets.y,
            float2(pcssParameters.y, pcssParameters.w));
    }

    return ComputeDirectionalShadow(worldPos, receiverNormal, lightDirection, shadowViewProjection2, shadowMapHandle2,
        shadowSamplerHandle, shadowTexelSize, shadowDepthBiases.z, shadowNormalOffsets.z,
        float2(pcssParameters.z, pcssParameters.w));
}

float ComputeCascadedDirectionalShadow(
    float3 worldPos,
    float3 receiverNormal,
    float3 lightDirection,
    float receiverDistance,
    float4x4 shadowViewProjection0,
    float4x4 shadowViewProjection1,
    float4x4 shadowViewProjection2,
    uint shadowMapHandle0,
    uint shadowMapHandle1,
    uint shadowMapHandle2,
    uint shadowSamplerHandle,
    float3 shadowSplits,
    float shadowCascadeBlendDistance,
    float2 shadowTexelSize,
    float3 shadowDepthBiases,
    float3 shadowNormalOffsets,
    float4 pcssParameters)
{
    uint cascadeIndex = 2u;
    if (receiverDistance <= shadowSplits.x)
    {
        cascadeIndex = 0u;
    }
    else if (receiverDistance <= shadowSplits.y)
    {
        cascadeIndex = 1u;
    }
    float3 normal = normalize(receiverNormal);
    float3 light = normalize(lightDirection);

    float primary = SampleDirectionalShadowCascade(
        worldPos,
        normal,
        light,
        cascadeIndex,
        shadowViewProjection0,
        shadowViewProjection1,
        shadowViewProjection2,
        shadowMapHandle0,
        shadowMapHandle1,
        shadowMapHandle2,
        shadowSamplerHandle,
        shadowTexelSize,
        shadowDepthBiases,
        shadowNormalOffsets,
        pcssParameters);

    if (shadowCascadeBlendDistance <= 0.0f)
    {
        return primary;
    }

    if (cascadeIndex < 2u)
    {
        float boundary = cascadeIndex == 0u ? shadowSplits.x : shadowSplits.y;
        if (abs(receiverDistance - boundary) <= shadowCascadeBlendDistance)
        {
            float nextShadow = SampleDirectionalShadowCascade(
                worldPos,
                normal,
                light,
                cascadeIndex + 1u,
                shadowViewProjection0,
                shadowViewProjection1,
                shadowViewProjection2,
                shadowMapHandle0,
                shadowMapHandle1,
                shadowMapHandle2,
                shadowSamplerHandle,
                shadowTexelSize,
                shadowDepthBiases,
                shadowNormalOffsets,
                pcssParameters);
            float blendRange = max(shadowCascadeBlendDistance * 2.0f, 1e-6f);
            float t = saturate((receiverDistance - (boundary - shadowCascadeBlendDistance)) / blendRange);
            // The finer cascade ends at the split. Finish the PCSS transition there so that
            // a change in the texel radius cap cannot cause a step in softness at the split.
            if (pcssParameters.w > 0.0f)
            {
                t = saturate(2.0f * t);
            }
            return lerp(primary, nextShadow, t);
        }
    }

    return primary;
}

/// specularScale scales the surface's own highlight, but not its coat's.
float3 AccumulateLight(
    SurfaceLightingInput surface,
    float3 viewDir,
    float3 lightColor,
    float3 lightDirection,
    float attenuation,
    float shadowFactor,
    float specularScale = 1.0f)
{
    float3 normal = normalize(surface.normal);
    float3 H = normalize(lightDirection + viewDir);
    float NdotL = max(dot(normal, lightDirection), 0.0f);
    float NdotV = max(dot(normal, viewDir), 0.0f);
    float NdotH = max(dot(normal, H), 0.0f);
    float VdotH = max(dot(viewDir, H), 0.0f);
    float LdotH = max(dot(lightDirection, H), 0.0f);

    float alpha = max(surface.roughness * surface.roughness, 0.04f);
    float3 F0 = lerp(float3(0.04f, 0.04f, 0.04f), surface.albedo, surface.metallic);
    float3 F = FresnelSchlick(VdotH, F0);
    float D = DistributionGGX(NdotH, alpha);
    float G = GeometrySmith(NdotV, NdotL, alpha);

    float3 specular = (D * G * F) / max(4.0f * NdotV * NdotL, 1e-5f);
    float3 kS = F;
    float3 kD = (1.0f - kS) * (1.0f - surface.metallic);
    float3 diffuse = kD * surface.albedo / PI * BurleyDiffuse(NdotV, NdotL, LdotH, surface.roughness);
    float3 reflected = diffuse + specular * specularScale;
    if (HasClearCoat(surface))
    {
        // The layering of glTF's KHR_materials_clearcoat: the coat reflects its Fresnel share, the surface the rest.
        float coatAlpha = max(surface.clearCoatRoughness * surface.clearCoatRoughness, 0.04f);
        float coatD = DistributionGGX(NdotH, coatAlpha);
        float coatG = GeometrySmith(NdotV, NdotL, coatAlpha);
        float coatLobe = (coatD * coatG) / max(4.0f * NdotV * NdotL, 1e-5f);
        reflected = lerp(reflected, coatLobe.xxx, ClearCoatFresnel(surface, VdotH));
    }

    return reflected * lightColor * attenuation * NdotL * shadowFactor;
}

/// The light a surface emits toward the viewer, less the share its coat reflects back.
float3 EvaluateEmissive(SurfaceLightingInput surface, float3 viewDir)
{
    if (HasClearCoat(surface) == false)
    {
        return surface.emissive;
    }

    float NdotV = saturate(dot(normalize(surface.normal), viewDir));
    return surface.emissive * (1.0f - ClearCoatFresnel(surface, NdotV));
}

/// How far the shadow maps have faded out at a distance from the camera: 0 up to fadeStart, 1 from maxDistance on.
float ComputeShadowMapFade(float receiverDistance, float fadeStart, float maxDistance)
{
    return saturate((receiverDistance - fadeStart) / max(maxDistance - fadeStart, 1e-3f));
}

/// Combines the shadow maps with the surface's screen-space shadow. The darker one counts, because both find the same
/// occluders and multiplying them would darken those twice.
float ApplyScreenSpaceShadow(SurfaceLightingInput surface, float shadow)
{
    return min(lerp(shadow, 1.0f, surface.shadowMapFade), 1.0f - surface.screenSpaceShadow);
}

/// The shadow factor of directional light lightIndex at worldPos: 1 unless it is the shadow-casting light
/// and the receiver is within the shadow distance. shadowNormal sets the side of the surface the shadow map
/// is looked up from.
float EvaluateDirectionalShadow(
    float3 worldPos,
    float3 shadowNormal,
    float3 L,
    uint lightIndex,
    float4x4 shadowViewProjection0,
    float4x4 shadowViewProjection1,
    float4x4 shadowViewProjection2,
    uint shadowMapHandle0,
    uint shadowMapHandle1,
    uint shadowMapHandle2,
    uint shadowSamplerHandle,
    float3 shadowSplits,
    float shadowCascadeBlendDistance,
    uint shadowLightIndex,
    float2 shadowTexelSize,
    float3 shadowDepthBiases,
    float3 shadowNormalOffsets,
    float4 pcssParameters,
    float shadowStrength,
    uint shadowsEnabled,
    float shadowMaxDistance)
{
    if (shadowsEnabled == 0u || lightIndex != shadowLightIndex)
    {
        return 1.0f;
    }

    float maxShadowDistanceSq = shadowMaxDistance * shadowMaxDistance;
    float receiverDistanceSq = dot(worldPos, worldPos);
    if (shadowMaxDistance > 0.0f && receiverDistanceSq > maxShadowDistanceSq)
    {
        return 1.0f;
    }

    float pcf = ComputeCascadedDirectionalShadow(
        worldPos,
        shadowNormal,
        L,
        sqrt(receiverDistanceSq),
        shadowViewProjection0,
        shadowViewProjection1,
        shadowViewProjection2,
        shadowMapHandle0,
        shadowMapHandle1,
        shadowMapHandle2,
        shadowSamplerHandle,
        shadowSplits,
        shadowCascadeBlendDistance,
        shadowTexelSize,
        shadowDepthBiases,
        shadowNormalOffsets,
        pcssParameters);

    return lerp(1.0f, pcf, saturate(shadowStrength));
}

/// Shadow-map samples taken along each view ray by ComputeViewRaySunVisibility.
static const uint VIEW_RAY_SUN_VISIBILITY_SAMPLE_COUNT = 8u;

/// One unfiltered shadow test of a point in the medium. The four texels of a gather are averaged,
/// which is enough for a value that is itself averaged along a ray, at a fraction of the cost of
/// the surface filter. A point outside the cascade is lit.
float SampleMediumShadow(
    float3 position,
    float4x4 shadowViewProjection,
    uint shadowMapHandle,
    uint shadowSamplerHandle,
    float depthBias)
{
    float4 shadowPosH = mul(float4(position, 1.0f), shadowViewProjection);
    if (shadowPosH.w <= 0.0f)
    {
        return 1.0f;
    }

    float3 shadowPos = shadowPosH.xyz / shadowPosH.w;
    float2 uv = float2(shadowPos.x * 0.5f + 0.5f, 1.0f - (shadowPos.y * 0.5f + 0.5f));
    if (uv.x <= 0.0f || uv.x >= 1.0f || uv.y <= 0.0f || uv.y >= 1.0f)
    {
        return 1.0f;
    }

    if (shadowPos.z <= 0.0f || shadowPos.z >= 1.0f)
    {
        return 1.0f;
    }

    Texture2D<float4> shadowMap = GetTexture(shadowMapHandle);
    float4 casterDepths = shadowMap.GatherRed(GetSampler(shadowSamplerHandle), uv);
    float receiverDepth = shadowPos.z - depthBias;
    float4 lit = step(receiverDepth.xxxx, casterDepths);

    return dot(lit, 0.25f.xxxx);
}

/// The fraction of the path from the camera to cameraRelativeEnd that the sun reaches, for
/// scaling light the atmosphere scatters toward the camera along that path. The aerial
/// perspective volume is integrated without the shadow map, so without this a ray that ends on
/// an interior wall still collects the full sunlit in-scatter, and the sun's forward-scattering
/// glow shows through roofs and walls.
///
/// The path is marched up to the shadow distance and the rest counts as lit. In-scatter is
/// weighted evenly along the path, which holds while the path is short next to the atmosphere's
/// scale height, the range where the shadow map exists at all. Only the first directional light
/// is the atmosphere's sun, so another shadow-casting light leaves the path lit.
float ComputeViewRaySunVisibility(
    float3 cameraRelativeEnd,
    uint2 pixel,
    float4x4 shadowViewProjection0,
    float4x4 shadowViewProjection1,
    float4x4 shadowViewProjection2,
    uint shadowMapHandle0,
    uint shadowMapHandle1,
    uint shadowMapHandle2,
    uint shadowSamplerHandle,
    float3 shadowSplits,
    float3 shadowDepthBiases,
    float shadowStrength,
    uint shadowLightIndex,
    uint shadowsEnabled,
    float shadowMaxDistance)
{
    if (shadowsEnabled == 0u || shadowLightIndex != 0u)
    {
        return 1.0f;
    }

    float pathLength = length(cameraRelativeEnd);
    if (pathLength <= 1e-4f)
    {
        return 1.0f;
    }

    float marchLength = shadowMaxDistance > 0.0f
        ? min(pathLength, shadowMaxDistance)
        : pathLength;
    float3 direction = cameraRelativeEnd / pathLength;

    // Interleaved gradient noise staggers the samples between neighbouring pixels, which turns
    // the banding of a short march into fine noise.
    float jitter = frac(52.9829189f * frac(dot(float2(pixel) + 0.5f, float2(0.06711056f, 0.00583715f))));
    float stepLength = marchLength / float(VIEW_RAY_SUN_VISIBILITY_SAMPLE_COUNT);
    float visibilitySum = 0.0f;

    for (uint i = 0u; i < VIEW_RAY_SUN_VISIBILITY_SAMPLE_COUNT; ++i)
    {
        float distance = (float(i) + jitter) * stepLength;
        float3 position = direction * distance;

        if (distance <= shadowSplits.x)
        {
            visibilitySum += SampleMediumShadow(position, shadowViewProjection0, shadowMapHandle0, shadowSamplerHandle, shadowDepthBiases.x);
        }
        else if (distance <= shadowSplits.y)
        {
            visibilitySum += SampleMediumShadow(position, shadowViewProjection1, shadowMapHandle1, shadowSamplerHandle, shadowDepthBiases.y);
        }
        else
        {
            visibilitySum += SampleMediumShadow(position, shadowViewProjection2, shadowMapHandle2, shadowSamplerHandle, shadowDepthBiases.z);
        }
    }

    float marchedVisibility = visibilitySum / float(VIEW_RAY_SUN_VISIBILITY_SAMPLE_COUNT);
    marchedVisibility = lerp(1.0f, marchedVisibility, saturate(shadowStrength));

    return (marchedVisibility * marchLength + (pathLength - marchLength)) / pathLength;
}

float3 EvaluateDirectionalLights(
    SurfaceLightingInput surface,
    float3 viewDir,
    uint directionalLightCount,
    DirectionalLightData directionalLights[MAX_DIRECTIONAL_LIGHTS],
    float4x4 shadowViewProjection0,
    float4x4 shadowViewProjection1,
    float4x4 shadowViewProjection2,
    uint shadowMapHandle0,
    uint shadowMapHandle1,
    uint shadowMapHandle2,
    uint shadowSamplerHandle,
    float3 shadowSplits,
    float shadowCascadeBlendDistance,
    uint shadowLightIndex,
    float2 shadowTexelSize,
    float3 shadowDepthBiases,
    float3 shadowNormalOffsets,
    float4 pcssParameters,
    float shadowStrength,
    uint shadowsEnabled,
    float shadowMaxDistance)
{
    float3 normal = normalize(surface.normal);
    float3 color = 0.0f.xxx;
    [unroll]
    for (uint i = 0; i < directionalLightCount && i < MAX_DIRECTIONAL_LIGHTS; ++i)
    {
        DirectionalLightData light = directionalLights[i];
        float3 L = -normalize(light.directionAndType.xyz);

        // A surface facing away from the light gets nothing from it, so it skips the shadow lookup.
        if (dot(normal, L) <= 0.0f)
        {
            continue;
        }

        float3 lightColor = light.colorIntensity.rgb * light.colorIntensity.a;
        float shadow = EvaluateDirectionalShadow(
                surface.worldPos,
                surface.normal,
                L,
                i,
                shadowViewProjection0,
                shadowViewProjection1,
                shadowViewProjection2,
                shadowMapHandle0,
                shadowMapHandle1,
                shadowMapHandle2,
                shadowSamplerHandle,
                shadowSplits,
                shadowCascadeBlendDistance,
                shadowLightIndex,
                shadowTexelSize,
                shadowDepthBiases,
                shadowNormalOffsets,
                pcssParameters,
                shadowStrength,
                shadowsEnabled,
                shadowMaxDistance);
        if (i == shadowLightIndex)
        {
            shadow = ApplyScreenSpaceShadow(surface, shadow);
        }

        // The sun is the first directional light.
        float specularScale = i == 0u ? 1.0f + surface.sunGlint : 1.0f;
        color += AccumulateLight(surface, viewDir, lightColor, L, 1.0f, shadow, specularScale);
    }

    return color;
}

/// Direct sunlight on a thin foliage surface plus the light transmitted through it from behind: the back
/// face's diffuse term and a forward-scattering lobe toward a viewer looking into the light, tinted by albedo
/// and scaled by translucency.
///
/// Both terms share one shadow lookup per light, taken from the side of the leaf the light reaches: the
/// front for direct light, the back for light coming through. So the leaf does not shadow its own
/// transmission, while leaves between it and the sun still do. Where the light reaches the front, the
/// back-face term is zero and only the forward-scattering lobe uses that front-side shadow.
float3 EvaluateDirectionalLightsWithTransmission(
    SurfaceLightingInput surface,
    float3 viewDir,
    float translucency,
    uint directionalLightCount,
    DirectionalLightData directionalLights[MAX_DIRECTIONAL_LIGHTS],
    float4x4 shadowViewProjection0,
    float4x4 shadowViewProjection1,
    float4x4 shadowViewProjection2,
    uint shadowMapHandle0,
    uint shadowMapHandle1,
    uint shadowMapHandle2,
    uint shadowSamplerHandle,
    float3 shadowSplits,
    float shadowCascadeBlendDistance,
    uint shadowLightIndex,
    float2 shadowTexelSize,
    float3 shadowDepthBiases,
    float3 shadowNormalOffsets,
    float4 pcssParameters,
    float shadowStrength,
    uint shadowsEnabled,
    float shadowMaxDistance)
{
    float3 normal = normalize(surface.normal);
    float transmissionScale = max(translucency, 0.0f) * (1.0f - surface.metallic) / PI;
    float3 color = 0.0f.xxx;
    [unroll]
    for (uint i = 0; i < directionalLightCount && i < MAX_DIRECTIONAL_LIGHTS; ++i)
    {
        DirectionalLightData light = directionalLights[i];
        float3 L = -normalize(light.directionAndType.xyz);
        float NdotL = dot(normal, L);
        float backNdotL = saturate(-NdotL);
        float forwardScatter = pow(saturate(dot(viewDir, -L)), 8.0f);
        // Thin leaves scatter light forward strongly; the lobe still needs light on the back face to exist.
        float transmittance = transmissionScale > 0.0f
            ? backNdotL + forwardScatter * saturate(backNdotL + 0.5f) * 2.0f
            : 0.0f;
        if (NdotL <= 0.0f && transmittance <= 0.0f)
        {
            continue;
        }

        float3 shadowNormal = NdotL >= 0.0f ? normal : -normal;
        float shadow = EvaluateDirectionalShadow(
                surface.worldPos,
                shadowNormal,
                L,
                i,
                shadowViewProjection0,
                shadowViewProjection1,
                shadowViewProjection2,
                shadowMapHandle0,
                shadowMapHandle1,
                shadowMapHandle2,
                shadowSamplerHandle,
                shadowSplits,
                shadowCascadeBlendDistance,
                shadowLightIndex,
                shadowTexelSize,
                shadowDepthBiases,
                shadowNormalOffsets,
                pcssParameters,
                shadowStrength,
                shadowsEnabled,
                shadowMaxDistance);
        if (i == shadowLightIndex)
        {
            shadow = ApplyScreenSpaceShadow(surface, shadow);
        }

        float3 lightColor = light.colorIntensity.rgb * light.colorIntensity.a;
        if (NdotL > 0.0f)
        {
            color += AccumulateLight(surface, viewDir, lightColor, L, 1.0f, shadow);
        }

        color += surface.albedo * transmissionScale * lightColor * transmittance * shadow;
    }

    return color;
}

float3 EvaluatePointLight(
    SurfaceLightingInput surface,
    float3 viewDir,
    PointLightData light)
{
    float3 toLight = light.worldPositionRange.xyz - surface.worldPos;
    float distSq = dot(toLight, toLight);
    float dist = sqrt(distSq);
    float range = max(light.worldPositionRange.w, 0.001f);
    float3 L = dist > 0.0f ? toLight / dist : float3(0.0f, 1.0f, 0.0f);
    float falloff = saturate(1.0f - dist / range);
    float attenuation = falloff * falloff;
    float3 lightColor = light.colorIntensity.rgb * light.colorIntensity.a;
    return AccumulateLight(surface, viewDir, lightColor, L, attenuation, 1.0f);
}

uint ComputeClusterZSlice(float viewDepth, float nearPlane, float farPlane)
{
    float safeDepth = max(viewDepth, nearPlane);
    float logDepth = log2(max(safeDepth / max(nearPlane, 1e-5f), 1.0f));
    float logRange = max(log2(max(farPlane / max(nearPlane, 1e-5f), 1.0f)), 1e-5f);
    float slice = floor((logDepth / logRange) * float(CLUSTER_Z_SLICE_COUNT));
    return min((uint)max(slice, 0.0f), CLUSTER_Z_SLICE_COUNT - 1u);
}

uint ComputeClusterIndex(uint2 pixel, uint2 framebufferSize, float viewDepth, float nearPlane, float farPlane)
{
    uint clusterCountX = max((framebufferSize.x + CLUSTER_TILE_SIZE - 1u) / CLUSTER_TILE_SIZE, 1u);
    uint clusterCountY = max((framebufferSize.y + CLUSTER_TILE_SIZE - 1u) / CLUSTER_TILE_SIZE, 1u);
    uint clusterX = min(pixel.x / CLUSTER_TILE_SIZE, clusterCountX - 1u);
    uint clusterY = min(pixel.y / CLUSTER_TILE_SIZE, clusterCountY - 1u);
    uint clusterZ = ComputeClusterZSlice(viewDepth, nearPlane, farPlane);
    return clusterX + (clusterY * clusterCountX) + (clusterZ * clusterCountX * clusterCountY);
}

float3 EvaluateDiffuseImageBasedLighting(
    SurfaceLightingInput surface,
    uint irradianceHandle,
    uint samplerHandle,
    float iblExposure)
{
    float3 normal = normalize(surface.normal);
    float3 albedo = surface.albedo;
    float metallic = surface.metallic;
    float occlusion = surface.occlusion;

    SamplerState linearSampler = GetSampler(samplerHandle);
    Texture2D<float4> irradianceTex = GetTexture(irradianceHandle);
    float3 envIrradiance = irradianceTex.SampleLevel(linearSampler, DirToEnvUV(normal), 0.0f).rgb * iblExposure;
    float3 F0 = lerp(float3(0.04f, 0.04f, 0.04f), albedo, metallic);
    float3 kD = (1.0f - metallic) * (1.0f - F0);
    return envIrradiance * kD * albedo / PI * occlusion;
}

float3 EvaluateSpecularImageBasedLightingFromRadiance(
    SurfaceLightingInput surface,
    float3 viewDir,
    float3 environmentRadiance,
    uint brdfLutHandle,
    uint samplerHandle)
{
    float3 normal = normalize(surface.normal);
    float3 albedo = surface.albedo;
    float metallic = surface.metallic;
    float roughness = surface.roughness;
    float occlusion = surface.occlusion;
    float3 F0 = lerp(float3(0.04f, 0.04f, 0.04f), albedo, metallic);

    float cosTheta = saturate(dot(normal, viewDir));
    SamplerState linearSampler = GetSampler(samplerHandle);
    Texture2D<float4> brdfLutTex = GetTexture(brdfLutHandle);
    float2 brdf = brdfLutTex.SampleLevel(linearSampler, float2(cosTheta, roughness), 0.0f).rg;
    // The LUT integrates Schlick Fresnel into A and B: F0 * A + F90 * B (F90 = 1).
    // Applying FresnelSchlick(NdotV, F0) here again exaggerates grazing reflections,
    // including on fully rough dielectrics.
    float3 specular = environmentRadiance * (F0 * brdf.x + brdf.y);
    return specular * occlusion;
}

/// The share of its surroundings a surface's coat reflects toward the viewer: the split-sum integral of the coat's lobe.
/// Zero without a coat.
float EvaluateClearCoatReflectance(
    SurfaceLightingInput surface,
    float3 viewDir,
    uint brdfLutHandle,
    uint samplerHandle)
{
    if (HasClearCoat(surface) == false)
    {
        return 0.0f;
    }

    float cosTheta = saturate(dot(normalize(surface.normal), viewDir));
    float2 brdf = GetTexture(brdfLutHandle)
        .SampleLevel(GetSampler(samplerHandle), float2(cosTheta, surface.clearCoatRoughness), 0.0f).rg;
    return surface.clearCoat * (CLEAR_COAT_F0 * brdf.x + brdf.y);
}

/// Lays a surface's coat over its indirect light. coatRadiance is what the coat's lobe sees of the surroundings and
/// reflectance comes from EvaluateClearCoatReflectance.
float3 ApplyClearCoatToIndirect(
    SurfaceLightingInput surface,
    float3 indirect,
    float3 coatRadiance,
    float reflectance)
{
    return indirect * (1.0f - reflectance) + coatRadiance * reflectance * surface.occlusion;
}

/// How far the coat or the surface under it may use a coated surface's traced reflection, from 0 to 1. The reflection is
/// traced for the sharper of the two layers, so it is far too sharp for a layer that is much rougher.
float ClearCoatTraceReuse(float layerRoughness, float tracedRoughness)
{
    return 1.0f - smoothstep(0.05f, 0.25f, layerRoughness - tracedRoughness);
}

float3 EvaluateSpecularImageBasedLighting(
    SurfaceLightingInput surface,
    float3 viewDir,
    uint prefilteredHandle,
    uint brdfLutHandle,
    uint samplerHandle,
    float iblExposure)
{
    float3 normal = normalize(surface.normal);
    float3 reflectionDir = reflect(-viewDir, normal);
    float3 environmentRadiance =
        SamplePrefiltered(prefilteredHandle, samplerHandle, reflectionDir, surface.roughness) * iblExposure;
    return EvaluateSpecularImageBasedLightingFromRadiance(
        surface,
        viewDir,
        environmentRadiance,
        brdfLutHandle,
        samplerHandle);
}

float3 EvaluateImageBasedLighting(
    SurfaceLightingInput surface,
    float3 viewDir,
    uint irradianceHandle,
    uint prefilteredHandle,
    uint brdfLutHandle,
    uint samplerHandle,
    float iblExposure)
{
    float3 indirect = EvaluateDiffuseImageBasedLighting(surface, irradianceHandle, samplerHandle, iblExposure) +
        EvaluateSpecularImageBasedLighting(surface, viewDir, prefilteredHandle, brdfLutHandle, samplerHandle, iblExposure);
    if (HasClearCoat(surface) == false)
    {
        return indirect;
    }

    float3 reflectionDir = reflect(-viewDir, normalize(surface.normal));
    float3 coatRadiance =
        SamplePrefiltered(prefilteredHandle, samplerHandle, reflectionDir, surface.clearCoatRoughness) * iblExposure;
    float reflectance = EvaluateClearCoatReflectance(surface, viewDir, brdfLutHandle, samplerHandle);
    return ApplyClearCoatToIndirect(surface, indirect, coatRadiance, reflectance);
}
