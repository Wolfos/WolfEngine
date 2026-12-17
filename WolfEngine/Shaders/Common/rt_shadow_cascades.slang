import "common_bindless.slang";
import "common_lighting.slang";

static const float SHADOW_MAP_NOT_COVERED = -1.0f;

struct RayHitShadowCascades
{
    row_major float4x4 cameraViewProjection;
    row_major float4x4 viewProjection0;
    row_major float4x4 viewProjection1;
    row_major float4x4 viewProjection2;
    float4 splitsEnabled;
    float4 depthBiases;
    float4 normalOffsets;
};

/// The cascades only guarantee caster coverage for receivers inside the unjittered camera frustum
/// and within each split. A hit outside that volume must use a shadow ray.
float ShadowMapSunVisibility(
    RayHitShadowCascades cascades,
    uint3 shadowMapHandles,
    SamplerState gatherSampler,
    float3 relativePosition,
    float3 geometricNormal,
    float3 lightDirection)
{
    if (cascades.splitsEnabled.w < 0.5f)
    {
        return SHADOW_MAP_NOT_COVERED;
    }

    float4 clip = mul(float4(relativePosition, 1.0f), cascades.cameraViewProjection);
    if (clip.w <= 0.0f || any(abs(clip.xy) > clip.w))
    {
        return SHADOW_MAP_NOT_COVERED;
    }

    // Radial distance is at least the view depth used for caster culling.
    float receiverDistance = length(relativePosition);
    float4x4 shadowViewProjection;
    uint cascadeIndex;
    if (receiverDistance <= cascades.splitsEnabled.x)
    {
        shadowViewProjection = cascades.viewProjection0;
        cascadeIndex = 0u;
    }
    else if (receiverDistance <= cascades.splitsEnabled.y)
    {
        shadowViewProjection = cascades.viewProjection1;
        cascadeIndex = 1u;
    }
    else if (receiverDistance <= cascades.splitsEnabled.z)
    {
        shadowViewProjection = cascades.viewProjection2;
        cascadeIndex = 2u;
    }
    else
    {
        return SHADOW_MAP_NOT_COVERED;
    }

    float nDotL = dot(geometricNormal, lightDirection);
    float normalOffset = cascades.normalOffsets[cascadeIndex];
    float3 shadowPosition = relativePosition + geometricNormal * (normalOffset * saturate(1.0f - nDotL));
    float4 shadowPositionH = mul(float4(shadowPosition, 1.0f), shadowViewProjection);
    if (shadowPositionH.w <= 0.0f)
    {
        return SHADOW_MAP_NOT_COVERED;
    }

    float3 shadowNdc = shadowPositionH.xyz / shadowPositionH.w;
    float2 shadowUv = float2(shadowNdc.x * 0.5f + 0.5f, 0.5f - shadowNdc.y * 0.5f);
    if (any(shadowUv <= 0.0f.xx) || any(shadowUv >= 1.0f.xx) ||
        shadowNdc.z <= 0.0f || shadowNdc.z >= 1.0f)
    {
        return SHADOW_MAP_NOT_COVERED;
    }

    Texture2D<float4> shadowMap = GetTexture(shadowMapHandles[cascadeIndex]);
    uint shadowWidth;
    uint shadowHeight;
    shadowMap.GetDimensions(shadowWidth, shadowHeight);
    int2 shadowMapSize = int2(max(int(shadowWidth), 1), max(int(shadowHeight), 1));

    // Ray hits use a single bilinear comparison footprint.
    ShadowReceiverPlane receiver;
    receiver.depth = shadowNdc.z - cascades.depthBiases[cascadeIndex];
    receiver.uv = shadowUv;
    receiver.depthGradient = ComputeShadowReceiverDepthGradient(geometricNormal, lightDirection, shadowViewProjection);
    return SampleShadowBilinearPCF(shadowMap, gatherSampler, shadowUv, shadowMapSize, receiver);
}
