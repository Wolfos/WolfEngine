import "../Common/common.slang";
import "../Common/constants.slang";
import "../Common/common_bindless.slang";
import "../Common/common_lighting.slang";
import "../Common/sky_sampling.slang";
import "../Common/draw_data.slang";
import "../Common/packed_vertex.slang";
import "../Common/raytracing_common.slang";
import "../Common/rt_hit_surface.slang";
import "ddgi_gather_common.slang";

// The indirect diffuse light the DDGI probes and the final gather approximate, by brute force: one full path per pixel
// per frame, averaged for as long as nothing moves. It takes no shortcut they take, so it uses no probes, no denoiser, no
// firefly clamp, no shadow maps and no limit on ray length. Only the path traced reference debug view runs it.
//
// It lights with what they light with, the primary directional light, the sky and emissive surfaces, so a difference is
// an error of theirs and not a missing light. Output is irradiance / PI without albedo, as deferred lighting expects.

cbuffer BindlessHandles : register(b0)
{
    uint depthHandle;
    uint normalHandle;
    uint outputHandle;
    SkyEnvironment skyEnvironment;
    uint samplerHandle;
    uint errorTextureHandle;
    uint accumulationRedGreenReadHandle;
    uint accumulationBlueCountReadHandle;
    uint accumulationRedGreenWriteHandle;
    uint accumulationBlueCountWriteHandle;
};

cbuffer CameraParams : register(b1)
{
    CameraParams camera;
};

cbuffer ReferenceSettings : register(b2)
{
    uint framebufferSizeX;
    uint framebufferSizeY;
    /// Zero restarts the average.
    uint accumulationValid;
    uint referencePad0;
    /// Direction the light travels in xyz.
    float4 directLightDirection;
    float4 directLightColorIntensity;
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

static const uint MAX_BOUNCES = 16u;

/// Bounces after which paths that carry little light end at random. The survivors are weighted up to make up for it.
static const uint GUARANTEED_BOUNCES = 4u;

/// Long enough to leave any scene.
static const float RAY_DISTANCE = 10000.0f;

/// Offset of a bounce ray from the surface it leaves.
static const float SURFACE_OFFSET = 0.002f;

RtSceneTables ReferenceSceneTables()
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

float3 ReconstructCameraRelativePosition(float2 uv, float depth)
{
    float4 clip = float4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, depth, 1.0f);
    float4 positionH = mul(clip, camera.invViewProjection);
    return positionH.xyz / positionH.w;
}

uint ReferenceHash(uint value)
{
    value ^= value >> 16u;
    value *= 0x7FEB352Du;
    value ^= value >> 15u;
    value *= 0x846CA68Bu;
    value ^= value >> 16u;
    return value;
}

/// The next number in [0, 1) of a PCG sequence.
float NextRandom(inout uint state)
{
    state = state * 747796405u + 2891336453u;
    uint word = ((state >> ((state >> 28u) + 4u)) ^ state) * 277803737u;
    word = (word >> 22u) ^ word;
    return float(word >> 8u) / 16777216.0f;
}

float3 NextBounceDirection(float3 normal, inout uint state)
{
    float u = NextRandom(state);
    float v = NextRandom(state);
    return CosineHemisphereDirection(normal, float2(u, v));
}

/// Sunlight reflected by a surface, without its albedo.
float3 SampleSun(RtHitSurface surface)
{
    if (dot(directLightColorIntensity.rgb, directLightColorIntensity.rgb) <= 1e-10f)
    {
        return 0.0f.xxx;
    }

    float3 toLight = -normalize(directLightDirection.xyz);
    float nDotL = saturate(dot(surface.worldNormal, toLight));
    if (nDotL <= 0.0f)
    {
        return 0.0f.xxx;
    }

    RayDesc ray;
    ray.Origin = surface.worldPosition + surface.worldGeometricNormal * SURFACE_OFFSET;
    ray.Direction = toLight;
    ray.TMin = 0.0f;
    ray.TMax = RAY_DISTANCE;
    bool shadowed = WolfTraceAnyAlphaTested(sceneTlas, ray, 0xFF, RtCreateAlphaTest(ReferenceSceneTables())).hit;
    return shadowed ? 0.0f.xxx : directLightColorIntensity.rgb * nDotL / PI;
}

/// The light one path brings back to a point: irradiance / PI once averaged over many.
float3 TracePath(float3 origin, float3 normal, inout uint state)
{
    float3 radiance = 0.0f.xxx;
    float3 throughput = 1.0f.xxx;
    float3 direction = NextBounceDirection(normal, state);
    for (uint bounce = 0u; bounce < MAX_BOUNCES; bounce++)
    {
        RayDesc ray;
        ray.Origin = origin;
        ray.Direction = direction;
        ray.TMin = 0.0f;
        ray.TMax = RAY_DISTANCE;
        WolfRayHit hit = WolfTraceClosestAlphaTested(sceneTlas, ray, 0xFF, RtCreateAlphaTest(ReferenceSceneTables()));
        if (hit.hit == false)
        {
            radiance += throughput * SampleSky(skyEnvironment, samplerHandle, direction, 0.0f) * IBL_EXPOSURE;
            break;
        }

        RtHitSurface surface;
        bool resolved = RtTryResolveHitSurface(
            ReferenceSceneTables(),
            hit.instanceIndex,
            hit.primitiveIndex,
            hit.barycentrics,
            hit.distance,
            origin,
            direction,
            0.0f,
            surface);

        // The back of a closed mesh is unlit, as it is for the probes and the final gather.
        if (resolved == false || dot(surface.worldGeometricNormal, direction) > 0.0f)
        {
            break;
        }

        radiance += throughput * (surface.albedo * SampleSun(surface) + surface.emissive);
        throughput *= surface.albedo;
        if (bounce >= GUARANTEED_BOUNCES)
        {
            float survival = clamp(max(throughput.r, max(throughput.g, throughput.b)), 0.05f, 1.0f);
            if (NextRandom(state) >= survival)
            {
                break;
            }
            throughput /= survival;
        }

        origin = surface.worldPosition + surface.worldGeometricNormal * SURFACE_OFFSET;
        direction = NextBounceDirection(surface.worldNormal, state);
    }
    return radiance;
}

[numthreads(8, 8, 1)]
void PathTracedReferenceCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 pixel = dispatchThreadId.xy;
    uint2 size = uint2(framebufferSizeX, framebufferSizeY);
    if (any(pixel >= size))
    {
        return;
    }

    float4 average = 0.0f.xxxx;
    if (accumulationValid != 0u)
    {
        average = float4(
            GetTexture(accumulationRedGreenReadHandle).Load(int3(pixel, 0)).rg,
            GetTexture(accumulationBlueCountReadHandle).Load(int3(pixel, 0)).rg);
    }

    float depth = GetTexture(depthHandle).Load(int3(pixel, 0)).r;
    if (IsBackgroundDepth(depth) == false)
    {
        float2 uv = (float2(pixel) + 0.5f) / float2(size);
        float3 cameraRelativePosition = ReconstructCameraRelativePosition(uv, depth);
        float3 normal = GatherDecodeNormal(GetTexture(normalHandle).Load(int3(pixel, 0)).xyz);

        // Far away the depth buffer places the surface less exactly, so step off it by about a pixel's width.
        float2 nextPixelUv = uv + float2(1.0f / float(size.x), 0.0f);
        float pixelFootprint = length(ReconstructCameraRelativePosition(nextPixelUv, depth) - cameraRelativePosition);
        float surfaceOffset = max(SURFACE_OFFSET, pixelFootprint * 1.5f);
        float3 origin = cameraRelativePosition + camera.cameraOrigin + normal * surfaceOffset;

        uint state = ReferenceHash(pixel.x + ReferenceHash(pixel.y + ReferenceHash(uint(average.a))));
        float3 radiance = TracePath(origin, normal, state);
        if (GatherIsFinite(float4(radiance, 0.0f)))
        {
            average.a += 1.0f;
            average.rgb += (radiance - average.rgb) / average.a;
        }
    }

    GetRWTexture(accumulationRedGreenWriteHandle)[pixel] = float4(average.rg, 0.0f, 0.0f);
    GetRWTexture(accumulationBlueCountWriteHandle)[pixel] = float4(average.ba, 0.0f, 0.0f);
    GetRWTexture(outputHandle)[pixel] = float4(average.rgb, 1.0f);
}
