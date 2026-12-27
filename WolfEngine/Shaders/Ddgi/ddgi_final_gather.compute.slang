import "../Common/common.slang";
import "../Common/constants.slang";
import "../Common/common_bindless.slang";
import "../Common/common_lighting.slang";
import "../Common/sky_sampling.slang";
import "../Common/draw_data.slang";
import "../Common/normal_decode.slang";
import "../Common/packed_vertex.slang";
import "../Common/raytracing_common.slang";
import "../Common/rt_hit_surface.slang";
import "../Common/rt_shadow_cascades.slang";
import "ddgi_sample.slang";

// DDGI final gather: traces each pixel's first diffuse bounce and samples the probes where it lands,
// instead of interpolating probes at the visible surface. The probe grid is far coarser than the
// geometry, so probes on the far side of a wall still contribute at the shading point; a traced ray
// cannot pass through the wall, which is what removes the bleeding.
//
// Output is in the same units deferred lighting expects from EvaluateDdgiDiffuse, irradiance / PI,
// with albedo left out so the textures stay sharp under any later filtering. With cosine-weighted
// directions the PDF cancels the cosine and the 1 / PI, so one sample is just the incoming radiance.
// Alpha carries the hit distance for a future denoiser.

cbuffer BindlessHandles : register(b0)
{
    uint depthHandle;
    uint normalHandle;
    uint outputHandle;
    SkyEnvironment skyEnvironment;
    uint irradianceHandle;
    uint samplerHandle;
    uint errorTextureHandle;
    uint ddgiProbeSampleHandle;
    uint ddgiVisibilityHandle;
    uint ddgiProbeRelocationDecisionHandle;
    uint shadowMapHandle0;
    uint shadowMapHandle1;
    uint shadowMapHandle2;
};

cbuffer CameraParams : register(b1)
{
    CameraParams camera;
};

cbuffer FinalGatherSettings : register(b2)
{
    uint framebufferSizeX;
    uint framebufferSizeY;
    uint outputSizeX;
    uint outputSizeY;
    uint frameIndex;
    uint sidecarHitShadingAvailable;
    float maxRayDistance;
    float bias;
    float fireflyClamp;
    float3 directLightDirection;
    float3 directLightColorIntensity;
    float finalGatherPad0;
    float3 ddgiOrigin;
    float ddgiProbeSpacing;
    int ddgiStorageOffsetX;
    int ddgiStorageOffsetY;
    int ddgiStorageOffsetZ;
    uint ddgiProbeCountX;
    uint ddgiProbeCountY;
    uint ddgiProbeCountZ;
    uint ddgiProbeCount;
    uint ddgiAtlasColumns;
    uint ddgiAtlasRows;
    uint ddgiVisibilityTileInteriorSize;
    float ddgiViewBias;
    float ddgiHorizontalBlendDistance;
    float ddgiVerticalBlendDistance;
    RayHitShadowCascades sunShadowCascades;
};

RaytracingAccelerationStructure sceneTlas : register(t3);
StructuredBuffer<GpuInstanceData> g_InstanceTable : register(t4);
StructuredBuffer<GpuMaterialData> g_MaterialTable : register(t5);
StructuredBuffer<uint> g_InstanceIndexToInstanceHandle : register(t6);
StructuredBuffer<GpuMeshData> g_MeshTable : register(t7);
StructuredBuffer<PackedMeshVertex> g_PackedVertices : register(t8);
StructuredBuffer<uint> g_PackedIndices : register(t9);
StructuredBuffer<GpuTerrainMaterialData> g_TerrainMaterialTable : register(t10);
StructuredBuffer<GpuTerrainLayerData> g_TerrainLayerTable : register(t11);
StructuredBuffer<uint> g_InstanceIndexToTerrainRtResolution : register(t12);

RtSceneTables FinalGatherSceneTables()
{
    RtSceneTables tables;
    tables.instances = g_InstanceTable;
    tables.materials = g_MaterialTable;
    tables.instanceIndexToInstanceHandle = g_InstanceIndexToInstanceHandle;
    tables.meshes = g_MeshTable;
    tables.packedVertices = g_PackedVertices;
    tables.packedIndices = g_PackedIndices;
    tables.terrainMaterials = g_TerrainMaterialTable;
    tables.terrainLayers = g_TerrainLayerTable;
    tables.instanceIndexToTerrainRtResolution = g_InstanceIndexToTerrainRtResolution;
    tables.errorTextureHandle = errorTextureHandle;
    return tables;
}

DdgiSampleParams MakeDdgiSampleParams()
{
    DdgiSampleParams params;
    params.origin = ddgiOrigin;
    params.probeSpacing = ddgiProbeSpacing;
    params.probeCount = uint3(ddgiProbeCountX, ddgiProbeCountY, ddgiProbeCountZ);
    params.totalProbeCount = ddgiProbeCount;
    params.storageOffset = int3(ddgiStorageOffsetX, ddgiStorageOffsetY, ddgiStorageOffsetZ);
    params.atlasColumns = ddgiAtlasColumns;
    params.atlasRows = ddgiAtlasRows;
    params.tileBorderSize = DDGI_TILE_BORDER_SIZE;
    params.visibilityTileInteriorSize = ddgiVisibilityTileInteriorSize;
    params.viewBias = ddgiViewBias;
    params.horizontalBlendDistance = ddgiHorizontalBlendDistance;
    params.verticalBlendDistance = ddgiVerticalBlendDistance;
    params.enabled = 1u;
    params.probeSampleHandle = ddgiProbeSampleHandle;
    params.visibilityHandle = ddgiVisibilityHandle;
    params.relocationDecisionHandle = ddgiProbeRelocationDecisionHandle;
    params.samplerHandle = samplerHandle;
    return params;
}

float3 ReconstructCameraRelativePosition(float2 uv, float depth)
{
    float4 clip = float4(uv.x * 2.0f - 1.0f, -(uv.y * 2.0f - 1.0f), depth, 1.0f);
    float4 positionH = mul(clip, camera.invViewProjection);
    return positionH.xyz / positionH.w;
}

/// The full-resolution pixel a trace pixel samples: the one under its centre.
uint2 FinalGatherRepresentativePixel(uint2 tracePixel, uint2 traceSize, uint2 fullSize)
{
    float2 fullPixelPosition = (float2(tracePixel) + 0.5f) * float2(fullSize) / float2(traceSize);
    return min(uint2(fullPixelPosition), fullSize - 1u);
}

/// Decodes a g-buffer normal. A pixel whose normal was never written decodes to a zero vector, which
/// plain normalize would turn into NaN; those get an arbitrary but valid up vector instead.
float3 FinalGatherDecodeNormal(float3 encoded)
{
    float3 normal = encoded * 2.0f - 1.0f;
    float lengthSquared = dot(normal, normal);
    return lengthSquared > 1e-8f ? normal * rsqrt(lengthSquared) : float3(0.0f, 1.0f, 0.0f);
}

/// False for NaN or infinity in any channel. Tests the exponent bits rather than calling isfinite,
/// which fast-math shader compilation is free to fold to true.
bool FinalGatherIsFinite(float4 value)
{
    uint4 exponent = asuint(value) & 0x7F800000u;
    return all(exponent != 0x7F800000u.xxxx);
}

/// Angle by which a gather ray's texture-filtering cone widens per unit of distance. A gather sample stands for
/// one of the many directions the denoiser averages at a pixel, at most 64 frames of them; this is the solid
/// angle one of 64 directions covers on the hemisphere, sqrt(2 pi / 64). Texture detail finer than that cone is
/// averaged away by the filter anyway, so sampling it only costs bandwidth and adds noise.
static const float FINAL_GATHER_CONE_SPREAD_ANGLE = 0.3133f;

/// Relative device-depth change used to measure how far one step of depth precision moves a reconstructed
/// position: a few ulps of 32-bit float, whose precision is relative over the whole reversed depth range.
static const float DEPTH_PRECISION_STEP = 8.0e-7f;

/// Position of a pixel along the Hilbert curve that fills its 64x64 tile. Pixels close together on the curve are close
/// together on the screen.
uint FinalGatherHilbertIndex(uint2 position)
{
    uint index = 0u;
    for (uint level = 32u; level > 0u; level /= 2u)
    {
        uint regionX = (position.x & level) > 0u ? 1u : 0u;
        uint regionY = (position.y & level) > 0u ? 1u : 0u;
        index += level * level * ((3u * regionX) ^ regionY);
        if (regionY == 0u)
        {
            if (regionX == 1u)
            {
                position = 63u.xx - position;
            }
            position = position.yx;
        }
    }
    return index;
}

/// One 2D sample per pixel per frame, from the R2 low-discrepancy sequence. Walking the sequence along a Hilbert curve
/// gives every block of neighbouring pixels a stretch of it that covers the hemisphere evenly, and each frame moves on
/// by more than one block. The denoiser averages over such blocks and frames, so what it averages has no clumps or gaps;
/// a random offset per pixel leaves both, and they come out of the filter as blotches.
float2 FinalGatherSample(uint2 pixel, uint frame)
{
    static const uint FRAME_PERIOD = 64u;
    static const uint INDICES_PER_FRAME = 288u;
    // The R2 multipliers as fractions of 2^32, so the products wrap exactly instead of losing precision.
    static const uint2 R2_MULTIPLIERS = uint2(3242174889u, 2447445414u);

    uint index = FinalGatherHilbertIndex(pixel & 63u) + INDICES_PER_FRAME * (frame % FRAME_PERIOD);
    uint2 value = index * R2_MULTIPLIERS + 0x80000000u;
    return float2(value >> 8u) / 16777216.0f;
}

float3 CosineHemisphereDirection(float3 normal, float2 u)
{
    // Orthonormal basis without a branch on the normal's orientation (Duff et al. 2017).
    float signZ = normal.z >= 0.0f ? 1.0f : -1.0f;
    float a = -1.0f / (signZ + normal.z);
    float b = normal.x * normal.y * a;
    float3 tangent = float3(1.0f + signZ * normal.x * normal.x * a, signZ * b, -signZ * normal.x);
    float3 bitangent = float3(b, signZ + normal.y * normal.y * a, -normal.y);

    float radius = sqrt(u.x);
    float angle = 6.28318530718f * u.y;
    float3 local = float3(radius * cos(angle), radius * sin(angle), sqrt(max(1.0f - u.x, 0.0f)));
    return normalize(tangent * local.x + bitangent * local.y + normal * local.z);
}

float3 SampleSkyRadiance(float3 direction)
{
    return SampleSky(skyEnvironment, samplerHandle, direction, 0.0f) * IBL_EXPOSURE;
}

/// Irradiance / PI the sky delivers to a surface with this normal, ignoring everything in between.
float3 SampleSkyIrradiance(float3 normal)
{
    return GetTexture(irradianceHandle)
        .SampleLevel(GetSampler(samplerHandle), DirToEnvUV(normal), 0.0f).rgb * IBL_EXPOSURE / PI;
}

/// Light arriving along a gather ray that reached the end of its range without hitting anything.
///
/// The probes there know how much of the sky is blocked further along the ray, but only at low frequency: their radiance
/// is what the sky's irradiance map would hold in the open. Their ratio scales the sharp sky radiance down, which keeps
/// the bright horizon seen through a doorway, and whatever the probes see beyond the sky's own light is added on top.
float3 SampleGatherMiss(float3 probeRadiance, float3 rayDirection)
{
    float3 openSkyIrradiance = SampleSkyIrradiance(rayDirection);
    float3 skyVisibility = DdgiSkySpecularOcclusion(probeRadiance, openSkyIrradiance);
    return SampleSkyRadiance(rayDirection) * skyVisibility + max(probeRadiance - openSkyIrradiance, 0.0f.xxx);
}

/// At a hit, evaluate diffuse irradiance. A miss samples incoming radiance along the ray
/// at the end of its range, with the probe bias facing back toward the ray origin.
float3 SampleGatherIndirect(
    DdgiSampleParams params, float3 worldPosition, float3 normal, float3 rayDirection, bool hit)
{
    float gridInfluence = DdgiGridInfluence(params, worldPosition);
    float3 probeLighting = 0.0f.xxx;
    if (gridInfluence > 0.0f)
    {
        DdgiProbeDebug debug;
        DdgiShSample sample = SampleDdgiSh(params, worldPosition, normal, gridInfluence, 0u, debug);
        probeLighting = hit
            ? EvaluateDdgiDiffuse(sample, normal)
            : SampleGatherMiss(EvaluateDdgiRadiance(sample, rayDirection), rayDirection);
        if (gridInfluence >= 1.0f)
        {
            return probeLighting;
        }
    }

    float3 skyLighting = hit ? SampleSkyIrradiance(normal) : SampleSkyRadiance(rayDirection);
    return lerp(skyLighting, probeLighting, gridInfluence);
}

float TraceDirectionalVisibility(float3 worldPosition, float3 geometricNormal, float3 lightDirection)
{
    RayDesc ray;
    ray.Origin = worldPosition + geometricNormal * max(bias, 0.001f);
    ray.Direction = lightDirection;
    ray.TMin = 0.001f;
    ray.TMax = 10000.0f;
    return WolfTraceAnyAlphaTested(sceneTlas, ray, 0xFF, RtCreateAlphaTest(FinalGatherSceneTables())).hit ? 0.0f : 1.0f;
}

/// Direct irradiance / PI from the primary light, using a shadow ray where the cascades do not cover the hit.
float3 SampleGatherDirect(RtHitSurface surface)
{
    float3 direct = 0.0f.xxx;
    if (dot(directLightColorIntensity, directLightColorIntensity) > 1e-10f)
    {
        float3 lightDirection = -normalize(directLightDirection);
        float nDotL = saturate(dot(surface.worldNormal, lightDirection));
        if (nDotL > 0.0f)
        {
            float visibility = ShadowMapSunVisibility(
                sunShadowCascades,
                uint3(shadowMapHandle0, shadowMapHandle1, shadowMapHandle2),
                GetSampler(samplerHandle),
                surface.worldPosition - camera.cameraOrigin,
                surface.worldGeometricNormal,
                lightDirection);
            if (visibility == SHADOW_MAP_NOT_COVERED)
            {
                visibility = TraceDirectionalVisibility(
                    surface.worldPosition,
                    surface.worldGeometricNormal,
                    lightDirection);
            }
            direct = directLightColorIntensity * nDotL * visibility / PI;
        }
    }

    return direct;
}

[numthreads(8, 8, 1)]
void DdgiFinalGatherCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 outputPixel = dispatchThreadId.xy;
    uint2 outputSize = uint2(outputSizeX, outputSizeY);
    if (any(outputPixel >= outputSize))
    {
        return;
    }

    uint2 size = uint2(framebufferSizeX, framebufferSizeY);
    uint2 pixel = FinalGatherRepresentativePixel(outputPixel, outputSize, size);

    RWTexture2D<float4> outputTexture = GetRWTexture(outputHandle);
    float depth = GetTexture(depthHandle).Load(int3(pixel, 0)).r;
    if (IsBackgroundDepth(depth))
    {
        outputTexture[outputPixel] = 0.0f.xxxx;
        return;
    }

    float2 screenUv = (float2(pixel) + 0.5f) / float2(size);
    float3 cameraRelativePosition = ReconstructCameraRelativePosition(screenUv, depth);
    float3 worldPosition = cameraRelativePosition + camera.cameraOrigin;
    float3 normal = FinalGatherDecodeNormal(GetTexture(normalHandle).Load(int3(pixel, 0)).xyz);
    float3 direction = CosineHemisphereDirection(normal, FinalGatherSample(outputPixel, frameIndex));

    // A fixed bias only holds up close to the camera. Far away, the position rebuilt from the depth buffer
    // is only as exact as the depth format at that range, and can land behind the surface it came from;
    // a ray launched from there starts inside the geometry and reads as black. Push the origin off the
    // surface by at least a pixel's width, and back toward the camera, along which the depth error lies,
    // by a few depth steps.
    float2 pixelStepUv = float2(1.0f / float(size.x), 0.0f);
    float pixelFootprint = length(ReconstructCameraRelativePosition(screenUv + pixelStepUv, depth) - cameraRelativePosition);
    float depthStep = length(ReconstructCameraRelativePosition(screenUv, depth * (1.0f - DEPTH_PRECISION_STEP)) - cameraRelativePosition);
    float surfaceOffset = max(bias, max(pixelFootprint * 1.5f, 0.001f));
    float viewOffset = depthStep * 2.0f;
    float3 toCamera = normalize(-cameraRelativePosition);
    RayDesc ray;
    ray.Origin = worldPosition + normal * surfaceOffset + toCamera * viewOffset;
    ray.Direction = direction;
    ray.TMin = 0.0f;
    ray.TMax = maxRayDistance;
    float selfHitDistance = (surfaceOffset + viewOffset) * 4.0f;
    WolfRayHit hit = WolfTraceClosestAlphaTested(sceneTlas, ray, 0xFF, RtCreateAlphaTest(FinalGatherSceneTables()));

    // The cone starts as wide as the trace pixel it was launched from, not the full-resolution pixel the
    // origin was reconstructed at.
    float tracePixelScale = float(size.x) / float(outputSize.x);
    float coneWidthAtOrigin = pixelFootprint * max(tracePixelScale, 1.0f);

    float hitDistance = hit.hit ? hit.distance : maxRayDistance;
    float3 probePosition = ray.Origin + direction * hitDistance;
    float3 probeNormal = -direction;
    float3 albedo = 1.0f.xxx;
    float3 emissive = 0.0f.xxx;
    float3 direct = 0.0f.xxx;
    if (hit.hit)
    {
        RtHitSurface surface;
        bool resolved = sidecarHitShadingAvailable != 0u && RtTryResolveHitSurface(
            FinalGatherSceneTables(),
            hit.instanceIndex,
            hit.primitiveIndex,
            hit.barycentrics,
            hit.distance,
            ray.Origin,
            direction,
            coneWidthAtOrigin + hit.distance * FINAL_GATHER_CONE_SPREAD_ANGLE,
            surface);
        if (resolved == false)
        {
            // Geometry without a resolvable material still blocks the ray. Treat it as a mid-grey
            // diffuser lit by the probes so it neither leaks nor punches a black hole.
            albedo = 0.5f.xxx;
        }
        else if (dot(surface.worldGeometricNormal, direction) > 0.0f)
        {
            // A back face right at the origin means the launch point is still inside the surface it
            // left, which says nothing about the light there; take the probes' estimate for this point
            // instead. Further away, the ray reached the back of a closed mesh and nothing lit can be
            // seen from there. The probe trace makes the same call.
            if (hit.distance < selfHitDistance)
            {
                probePosition = worldPosition;
                probeNormal = normal;
            }
            else
            {
                outputTexture[outputPixel] = float4(0.0f.xxx, hitDistance);
                return;
            }
        }
        else
        {
            probePosition = surface.worldPosition;
            probeNormal = surface.worldNormal;
            albedo = surface.albedo;
            emissive = surface.emissive;
            direct = SampleGatherDirect(surface);
        }
    }

    // Resolve all outcomes first so the shader emits one probe lookup for hits and misses.
    float3 indirect = SampleGatherIndirect(MakeDdgiSampleParams(), probePosition, probeNormal, direction, hit.hit);
    float3 radiance = albedo * indirect + emissive;
    if (fireflyClamp > 0.0f && hit.hit)
    {
        float luminance = dot(radiance, float3(0.2126f, 0.7152f, 0.0722f));
        if (luminance > fireflyClamp)
        {
            radiance *= fireflyClamp / luminance;
        }
    }

    // Sunlight off the hit, like sky light from a ray that hit nothing, is the main light of most interiors and is
    // bounded by the brightness of the sun and the sky, so it is never a firefly.
    radiance += albedo * direct;
    radiance = FinalGatherIsFinite(float4(radiance, 0.0f)) ? max(radiance, 0.0f.xxx) : 0.0f.xxx;

    outputTexture[outputPixel] = float4(radiance, hitDistance);
}
