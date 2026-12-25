struct CameraParams
{
    // ShaderPropertyWriter uploads System.Numerics.Matrix4x4 values in
    // row-major memory order. Keep the D3D12 constant-buffer interpretation
    // explicit so position reconstruction does not transpose these matrices.
    row_major float4x4 invProjection;
    row_major float4x4 invViewProjection;
    float3 cameraOrigin; // world-space origin if needed
    float padding; // align to 16 bytes
    row_major float4x4 viewMatrix;
    float nearPlane;
    float farPlane;
    uint frameSizeX;
    uint frameSizeY;
};

// Scene depth is reversed: 1 at the near plane, 0 at the far plane and where nothing was drawn. A larger depth is a
// nearer surface. Shadow maps are not reversed. Mirrors SceneDepth.cs.
static const float WOLF_NEAR_DEPTH = 1.0f;
static const float WOLF_FAR_DEPTH = 0.0f;

float3 ReconstructViewPosition(uint2 pixel, uint2 size, float depth, float4x4 invProjection)
{
    // Map pixel center to NDC [-1,1], Y flipped for typical render target orientation
    float2 ndc;
    ndc.x = (float(pixel.x) + 0.5f) / float(size.x) * 2.0f - 1.0f;
    ndc.y = -((float(pixel.y) + 0.5f) / float(size.y) * 2.0f - 1.0f);

    float4 clip = float4(ndc, depth, 1.0f);
    float4 viewPosH = mul(clip, invProjection);
    return viewPosH.xyz / viewPosH.w;
}

float3 ReconstructWorldDirection(uint2 pixel, uint2 size, float depth, float4x4 invViewProjection)
{
    float2 ndc;
    ndc.x = (float(pixel.x) + 0.5f) / float(size.x) * 2.0f - 1.0f;
    ndc.y = -((float(pixel.y) + 0.5f) / float(size.y) * 2.0f - 1.0f);

    float4 clip = float4(ndc, depth, 1.0f);
    float4 worldPosH = mul(clip, invViewProjection);
    float3 worldPos = worldPosH.xyz / worldPosH.w;
    return normalize(worldPos);
}

float3 ComputeViewDir(float3 viewPos)
{
    return normalize(-viewPos);
}

float3 ViewToWorld(float3 viewPos, float3 cameraOrigin)
{
    return viewPos + cameraOrigin;
}

bool IsBackgroundDepth(float depth)
{
    return depth <= WOLF_FAR_DEPTH;
}
