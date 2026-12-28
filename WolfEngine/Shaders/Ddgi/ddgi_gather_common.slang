// What the final gather and the path traced reference share: reading the surface under a pixel and choosing a diffuse
// bounce from it.

/// Decodes a g-buffer normal. A pixel whose normal was never written decodes to a zero vector, which
/// plain normalize would turn into NaN; those get an arbitrary but valid up vector instead.
float3 GatherDecodeNormal(float3 encoded)
{
    float3 normal = encoded * 2.0f - 1.0f;
    float lengthSquared = dot(normal, normal);
    return lengthSquared > 1e-8f ? normal * rsqrt(lengthSquared) : float3(0.0f, 1.0f, 0.0f);
}

/// False for NaN or infinity in any channel. Tests the exponent bits rather than calling isfinite,
/// which fast-math shader compilation is free to fold to true.
bool GatherIsFinite(float4 value)
{
    uint4 exponent = asuint(value) & 0x7F800000u;
    return all(exponent != 0x7F800000u.xxxx);
}

/// A cosine-weighted direction on the hemisphere around a normal, from two uniform random numbers.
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
