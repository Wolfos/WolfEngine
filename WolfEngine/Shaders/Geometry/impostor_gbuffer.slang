// The G-buffer pass for octahedral impostors: each instance's card is rebuilt facing the camera, the three frames
// nearest the view direction are traced with a parallax step and blended, and the pixel takes the baked surface's
// depth, so impostors are lit, shadowed and occluded like the meshes they replace. Bindings match gbuffer.slang, whose
// lane machinery draws both. See docs/impostors.md.
#define WOLF_NO_RW_TEXTURES 1
import "../Common/common_bindless.slang";
import "../Common/draw_data.slang";
import "../Common/foliage_shading.slang";
import "../Common/gbuffer_shading_model.slang";
import "../Common/impostor_common.slang";

#define WOLF_MAX_INSTANCE_COUNT 1048576
#define WOLF_MAX_MATERIAL_COUNT 1048576

StructuredBuffer<GpuInstanceData> g_InstanceTable : register(t10);
StructuredBuffer<GpuMaterialData> g_MaterialTable : register(t11);
StructuredBuffer<GpuDrawArgs> g_DrawArgsTable : register(t12);
StructuredBuffer<uint> g_MaterialGenerations : register(t13);
// Instance ids of each batch's visible members, from the batch's draw args start onwards.
StructuredBuffer<uint> g_VisibleInstances : register(t9);

// Written per indirect command by the command signature's root constant rather than by any binding
// call, so each draw can find its own entry in the draw args table.
cbuffer DrawIndexParams : register(b1)
{
    uint drawIndex;
};

// The G-buffer camera constants; keep in step with gbuffer.slang.
cbuffer CameraParams : register(b2)
{
    row_major float4x4 viewProjection;
    float3 cameraPosition;
    float currentJitterPixelsX;
    float3 previousCameraPosition;
    float currentJitterPixelsY;
    row_major float4x4 unjitteredViewProjection;
    row_major float4x4 previousViewProjection;
    float2 currentJitterNdc;
    uint frameSizeX;
    uint frameSizeY;
    row_major float4x4 viewMatrix;
    float nearPlane;
    float farPlane;
    float materialMipBias;
    float _cameraPadding;
    float4 windDirectionStrength;
    float4 windGustParams;
    float4 previousWindDirectionStrength;
    float4 previousWindGustParams;
};

// Laid out as gbuffer.slang's, since Metal matches vertex attributes by index. Only the UV, which names the card
// corner, is read.
struct VSInput
{
    float3 position : POSITION;
    float3 normal : NORMAL;
    float2 uv : TEXCOORD0;
    float4 tangent : TANGENT;
    uint instanceId : SV_InstanceID;
    uint vertexId : SV_VertexID;
};

struct VSOutput
{
#if defined(WOLF_TARGET_D3D12)
    // DXIL validation requires noperspective centroid on the position input of a pixel shader that writes
    // SV_DepthLessEqual without running per sample. Position is already noperspective, and Slang rejects
    // naming both modifiers.
    centroid float4 position : SV_Position;
#else
    float4 position : SV_Position;
#endif
    // The pixel's view ray, in impostor space; see ImpostorCardVertex.
    float3 rayOrigin : TEXCOORD0;
    float3 rayDirection : TEXCOORD1;
    nointerpolation uint instanceId : TEXCOORD2;
    nointerpolation uint packedFrames : TEXCOORD3;
    nointerpolation float3 weights : TEXCOORD4;
    // The same ray in each selected frame's basis.
    float3 frameOrigin0 : TEXCOORD5;
    float3 frameOrigin1 : TEXCOORD6;
    float3 frameOrigin2 : TEXCOORD7;
    float3 frameRay0 : TEXCOORD8;
    float3 frameRay1 : TEXCOORD9;
    float3 frameRay2 : TEXCOORD10;
};

uint ResolveMaterialIndex(uint materialHandle)
{
    if (IsPackedHandleValid(materialHandle))
    {
        uint candidateIndex = GetHandleIndex(materialHandle);
        uint candidateGeneration = GetHandleGeneration(materialHandle);
        if (candidateIndex < WOLF_MAX_MATERIAL_COUNT &&
            g_MaterialGenerations[candidateIndex] == candidateGeneration)
        {
            return candidateIndex;
        }
    }

    return 0;
}

VSOutput vertexShader(VSInput input)
{
    VSOutput output = (VSOutput)0;
    GpuDrawArgs drawArgs = g_DrawArgsTable[drawIndex];
    // A record executed without compaction draws its batch's full capacity; instances past the visible count
    // are discarded here.
    uint instanceId = 0;
    if (input.instanceId < drawArgs.instanceCount)
    {
        instanceId = g_VisibleInstances[drawArgs.startInstance + input.instanceId];
    }

    if (instanceId == 0 || instanceId >= WOLF_MAX_INSTANCE_COUNT)
    {
        // Emit a guaranteed clipped position for inactive commands.
        output.position = float4(2.0f, 2.0f, 2.0f, 1.0f);
        output.instanceId = 0;
        return output;
    }

    GpuInstanceData instanceData = g_InstanceTable[instanceId];
    GpuMaterialData material = g_MaterialTable[ResolveMaterialIndex(instanceData.materialHandle)];
    ImpostorLayout layout = GetImpostorLayout(material);
    float3x3 basis = (float3x3)instanceData.world;
    float3 origin = instanceData.world[3].xyz;
    float3 viewerLocal = mul(cameraPosition - origin, InvertImpostorBasis(basis));
    ImpostorCardVertex card = BuildImpostorCardVertex(viewerLocal, true, input.uv, layout);

    float4 worldPosition = mul(float4(card.rayOrigin, 1.0f), instanceData.world);
    worldPosition.xyz -= cameraPosition;
    float4 clip = mul(worldPosition, unjitteredViewProjection);
    output.position = clip;
    // Left-handed perspective projection: view-space Z equals clip W.
    output.position.xy += currentJitterNdc * clip.w;
    output.rayOrigin = card.rayOrigin;
    output.rayDirection = card.rayDirection;
    output.instanceId = instanceId;
    output.packedFrames = card.packedFrames;
    output.weights = card.weights;
    output.frameOrigin0 = card.frameOrigin0;
    output.frameOrigin1 = card.frameOrigin1;
    output.frameOrigin2 = card.frameOrigin2;
    output.frameRay0 = card.frameRay0;
    output.frameRay1 = card.frameRay1;
    output.frameRay2 = card.frameRay2;
    return output;
}

struct PSOutput
{
    float4 albedo : SV_Target0;
    float4 normal : SV_Target1;
    float4 material : SV_Target2;
    float4 emissive : SV_Target3;
    float4 velocity : SV_Target4;
    // The baked surface lies at or behind the card, and depth is reversed, which keeps early depth rejection.
    float depth : SV_DepthLessEqual;
};

float2 ClipToPixel(float4 clipPosition, uint2 frameSize)
{
    float invW = abs(clipPosition.w) > 1e-5f ? rcp(clipPosition.w) : 0.0f;
    float2 ndc = clipPosition.xy * invW;
    return float2(
        (ndc.x * 0.5f + 0.5f) * frameSize.x,
        (-ndc.y * 0.5f + 0.5f) * frameSize.y);
}

PSOutput fragmentShader(VSOutput input)
{
    PSOutput output;
    if (input.instanceId == 0 || input.instanceId >= WOLF_MAX_INSTANCE_COUNT)
    {
        discard;
    }

    GpuInstanceData instanceData = g_InstanceTable[input.instanceId];
    GpuMaterialData materialData = g_MaterialTable[ResolveMaterialIndex(instanceData.materialHandle)];
    ImpostorLayout layout = GetImpostorLayout(materialData);
    SamplerState sampler = GetSampler(materialData.samplerHandle);
    Texture2D<float4> albedoTexture = GetTexture(materialData.albedoHandle);
    Texture2D<float4> normalDepthTexture = GetTexture(materialData.normalHandle);
    Texture2D<float4> ormTexture = GetTexture(materialData.ormHandle);

    // Every frame is traced, whatever its weight, so texture derivatives stay defined.
    uint2 frames[3] = {
        GetSelectedImpostorFrame(input.packedFrames, 0u),
        GetSelectedImpostorFrame(input.packedFrames, 1u),
        GetSelectedImpostorFrame(input.packedFrames, 2u)
    };
    ImpostorFrameRay rays[3] = {
        IntersectImpostorFrame(input.frameOrigin0, input.frameRay0),
        IntersectImpostorFrame(input.frameOrigin1, input.frameRay1),
        IntersectImpostorFrame(input.frameOrigin2, input.frameRay2)
    };
    float weights[3] = { input.weights.x, input.weights.y, input.weights.z };
    float2 atlasUvs[3];
    float4 albedo = float4(0.0f, 0.0f, 0.0f, 0.0f);
    float coverage[3];
    for (uint i = 0u; i < 3u; i++)
    {
        atlasUvs[i] = TraceImpostorFrame(
            normalDepthTexture,
            sampler,
            materialMipBias,
            frames[i],
            rays[i],
            layout);
        float4 albedoSample = albedoTexture.SampleBias(sampler, atlasUvs[i], materialMipBias);
        albedo += albedoSample * weights[i];
        coverage[i] = albedoSample.a;
    }

    // Most of a card is empty: leave before the normal and material look-ups.
    float cutoff = materialData.metallicRoughness.z;
    float alpha = albedo.a * materialData.baseColor.a;
    if (alpha < cutoff)
    {
        discard;
    }

    float3 localNormal = float3(0.0f, 0.0f, 0.0f);
    float3 orm = float3(0.0f, 0.0f, 0.0f);
    float rayParameter = 0.0f;
    float rayParameterWeight = 0.0f;
    float strongestWeight = -1.0f;
    float shadingCode = 0.0f;
    for (uint j = 0u; j < 3u; j++)
    {
        float4 normalSample = normalDepthTexture.SampleBias(sampler, atlasUvs[j], materialMipBias);
        float4 ormSample = ormTexture.SampleBias(sampler, atlasUvs[j], materialMipBias);
        localNormal += (normalSample.rgb * 2.0f - 1.0f) * weights[j];
        orm += ormSample.rgb * weights[j];
        float coverageWeight = weights[j] * coverage[j];
        rayParameter += GetImpostorRayParameter(normalSample.a, rays[j]) * coverageWeight;
        rayParameterWeight += coverageWeight;
        if (weights[j] > strongestWeight)
        {
            strongestWeight = weights[j];
            shadingCode = ormSample.a;
        }
    }

    rayParameter = rayParameterWeight > 1e-5f ? rayParameter / rayParameterWeight : 0.0f;
    float3 surfaceLocal = input.rayOrigin + input.rayDirection * rayParameter;
    float3 surfaceWorld = mul(float4(surfaceLocal, 1.0f), instanceData.world).xyz;
    float3 previousSurfaceWorld = mul(float4(surfaceLocal, 1.0f), instanceData.previousWorld).xyz;
    float4 currentClip = mul(float4(surfaceWorld - cameraPosition, 1.0f), unjitteredViewProjection);
    float4 previousClip = mul(float4(previousSurfaceWorld - previousCameraPosition, 1.0f), previousViewProjection);

    // Normals were baked in impostor space; the inverse transpose keeps them perpendicular under non-uniform scale.
    float3x3 inverseBasis = InvertImpostorBasis((float3x3)instanceData.world);
    float3 normal = normalize(mul(inverseBasis, normalize(localNormal + float3(0.0f, 1e-5f, 0.0f))));

    float translucency;
    bool isFoliage = DecodeImpostorFoliage(shadingCode, translucency);

    // The albedo atlas imports as sRGB, so sampling already decoded it to linear.
    output.albedo = float4(saturate(albedo.rgb) * materialData.baseColor.rgb, 1.0f);
    output.normal = float4(
        normal * 0.5f + 0.5f,
        isFoliage ? GBUFFER_FOLIAGE_NORMAL_ALPHA_BASE + translucency : 1.0f);
    output.material = float4(
        saturate(orm.r),
        saturate(orm.g * materialData.metallicRoughness.y),
        saturate(orm.b * materialData.metallicRoughness.x),
        saturate(1.0f - alpha));
    output.emissive = float4(0.0f, 0.0f, 0.0f, 1.0f);
    uint2 frameSize = uint2(max(frameSizeX, 1u), max(frameSizeY, 1u));
    float2 currentPixel = ClipToPixel(currentClip, frameSize);
    float2 previousPixel = ClipToPixel(previousClip, frameSize);
    output.velocity = float4(previousPixel - currentPixel, previousClip.w, 1.0f);
    output.depth = clamp(currentClip.z / max(currentClip.w, 1e-6f), 0.0f, input.position.z);
    return output;
}
