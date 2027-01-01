// The shadow pass for octahedral impostors: each card faces the light, the frame nearest the light's direction is
// traced with a parallax step and alpha tested, and the pixel takes the baked surface's depth, so a camera-facing
// impostor does not shadow itself where its baked surface is lit. Bindings match shadow_map.slang. See
// docs/impostors.md.
#define WOLF_NO_RW_TEXTURES 1
import "../Common/common_bindless.slang";
import "../Common/draw_data.slang";
import "../Common/foliage_shading.slang";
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

// The shadow camera constants; keep in step with shadow_map.slang.
cbuffer CameraParams : register(b4)
{
    row_major float4x4 viewProjection0;
    row_major float4x4 viewProjection1;
    row_major float4x4 viewProjection2;
    float3 cameraPosition;
    float padding;
    float4 windDirectionStrength;
    float4 windGustParams;
};

#ifndef WOLF_SHADOW_CASCADE_INDEX
#define WOLF_SHADOW_CASCADE_INDEX 0
#endif

// Laid out as shadow_map.slang's, since Metal matches vertex attributes by index. Only the UV, which names the card
// corner, is read.
struct VSInput
{
    float3 position : POSITION;
    float3 normal : NORMAL;
    float2 uv : TEXCOORD0;
    float4 tangent : TANGENT;
    uint instanceId : SV_InstanceID;
};

struct VSOutput
{
#if defined(WOLF_TARGET_D3D12)
    // DXIL validation requires noperspective centroid on the position input of a pixel shader that writes
    // SV_DepthGreaterEqual without running per sample. Position is already noperspective, and Slang rejects
    // naming both modifiers.
    centroid float4 position : SV_Position;
#else
    float4 position : SV_Position;
#endif
    // The pixel's ray from the light, in impostor space and in the strongest frame's basis; see ImpostorCardVertex.
    float3 rayOrigin : TEXCOORD0;
    nointerpolation float3 rayDirection : TEXCOORD1;
    nointerpolation uint instanceId : TEXCOORD2;
    nointerpolation uint frame : TEXCOORD3;
    float3 frameOrigin : TEXCOORD4;
    nointerpolation float3 frameRay : TEXCOORD5;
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

float4x4 GetCascadeViewProjection()
{
    float4x4 viewProjection = viewProjection0;
#if WOLF_SHADOW_CASCADE_INDEX == 1
    viewProjection = viewProjection1;
#elif WOLF_SHADOW_CASCADE_INDEX == 2
    viewProjection = viewProjection2;
#endif
    return viewProjection;
}

VSOutput vertexShader(VSInput input)
{
    VSOutput output = (VSOutput)0;
    GpuDrawArgs drawArgs = g_DrawArgsTable[drawIndex];
    uint instanceId = 0;
    if (input.instanceId < drawArgs.instanceCount)
    {
        instanceId = g_VisibleInstances[drawArgs.startInstance + input.instanceId];
    }

    if (instanceId == 0 || instanceId >= WOLF_MAX_INSTANCE_COUNT)
    {
        output.position = float4(2.0f, 2.0f, 2.0f, 1.0f);
        output.instanceId = 0;
        return output;
    }

    GpuInstanceData instanceData = g_InstanceTable[instanceId];
    GpuMaterialData material = g_MaterialTable[ResolveMaterialIndex(instanceData.materialHandle)];
    ImpostorLayout layout = GetImpostorLayout(material);
    float4x4 cascadeViewProjection = GetCascadeViewProjection();
    // An orthographic light view: depth grows along the light's travel, so the light lies against its gradient.
    float3 towardLightWorld = -normalize(float3(
        cascadeViewProjection[0][2],
        cascadeViewProjection[1][2],
        cascadeViewProjection[2][2]));
    float3 towardLightLocal = mul(towardLightWorld, InvertImpostorBasis((float3x3)instanceData.world));
    ImpostorCardVertex card = BuildImpostorCardVertex(towardLightLocal, false, input.uv, layout);

    float4 worldPosition = mul(float4(card.rayOrigin, 1.0f), instanceData.world);
    worldPosition.xyz -= cameraPosition;
    output.position = mul(worldPosition, cascadeViewProjection);
    // The light's rays are parallel, so the direction is the same at every corner.
    output.rayOrigin = card.rayOrigin;
    output.rayDirection = card.rayDirection;
    output.instanceId = instanceId;

    // Shadows use the strongest frame alone.
    if (card.weights.x >= card.weights.y && card.weights.x >= card.weights.z)
    {
        output.frame = card.packedFrames & 0x3FFu;
        output.frameOrigin = card.frameOrigin0;
        output.frameRay = card.frameRay0;
    }
    else if (card.weights.y >= card.weights.z)
    {
        output.frame = (card.packedFrames >> 10u) & 0x3FFu;
        output.frameOrigin = card.frameOrigin1;
        output.frameRay = card.frameRay1;
    }
    else
    {
        output.frame = (card.packedFrames >> 20u) & 0x3FFu;
        output.frameOrigin = card.frameOrigin2;
        output.frameRay = card.frameRay2;
    }

    return output;
}

struct PSOutput
{
    // The baked surface lies at or behind the card, which keeps early depth rejection. A depth semantic on the
    // function's return value instead compiles to no depth output on Metal, and the card's own depth, a disc on the
    // sphere's light-facing side, shadowed everything behind it.
    float depth : SV_DepthGreaterEqual;
};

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
    uint2 frame = UnpackImpostorFrame(input.frame);
    ImpostorFrameRay ray = IntersectImpostorFrame(input.frameOrigin, input.frameRay);
    float2 atlasUv = TraceImpostorFrame(
        normalDepthTexture,
        sampler,
        0.0f,
        frame,
        ray,
        layout);
    float alpha = albedoTexture.Sample(sampler, atlasUv).a * materialData.baseColor.a;
    float coverage = albedoTexture.SampleBias(sampler, atlasUv, 2.0f).a * materialData.baseColor.a;
    float shadingCode = GetTexture(materialData.ormHandle).SampleLevel(sampler, atlasUv, 0.0f).a;
    float translucency;
    if (DecodeImpostorFoliage(shadingCode, translucency))
    {
        alpha = FoliageShadowCoverage(alpha, coverage, translucency);
    }

    if (alpha < materialData.metallicRoughness.z)
    {
        discard;
    }

    float rayParameter = GetImpostorRayParameter(normalDepthTexture.Sample(sampler, atlasUv).a, ray);
    float3 surfaceLocal = input.rayOrigin + input.rayDirection * rayParameter;
    float3 surfaceWorld = mul(float4(surfaceLocal, 1.0f), instanceData.world).xyz;
    float4 clip = mul(float4(surfaceWorld - cameraPosition, 1.0f), GetCascadeViewProjection());
    output.depth = clamp(clip.z / clip.w, input.position.z, 1.0f);
    return output;
}
