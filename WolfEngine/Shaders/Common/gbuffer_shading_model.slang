// How a G-buffer pixel says which shading model lights it. The normal target's alpha holds a base value for the model
// plus one parameter in 0 to 1:
//
//   1          the standard surface model
//   2 to 3     foliage, plus its translucency; see foliage_shading.slang
//   4 to 5     a clear coat over the standard model, plus the coat's strength; see clear_coat.slang
//   6 to 7     the same, for a coat rougher than the surface under it
//
// A coated pixel has two roughnesses. The material target holds the lower one, where a standard pixel holds its only
// one, and the albedo alpha holds the other. The reflection passes read the material target, so they trace, resolve and
// filter the sharper of the two reflections without knowing about coats.

static const float GBUFFER_FOLIAGE_NORMAL_ALPHA_BASE = 2.0f;
static const float GBUFFER_FOLIAGE_NORMAL_ALPHA_THRESHOLD = 1.5f;
static const float GBUFFER_CLEAR_COAT_NORMAL_ALPHA_BASE = 4.0f;
static const float GBUFFER_CLEAR_COAT_NORMAL_ALPHA_THRESHOLD = 3.5f;
static const float GBUFFER_ROUGH_CLEAR_COAT_NORMAL_ALPHA_BASE = 6.0f;
static const float GBUFFER_ROUGH_CLEAR_COAT_NORMAL_ALPHA_THRESHOLD = 5.5f;

// A coat fainter than this is left out, so the pixel stays a standard one.
static const float GBUFFER_CLEAR_COAT_MIN_STRENGTH = 1.0f / 255.0f;

/// Decodes the normal target's alpha; returns whether the pixel is foliage and, if so, its translucency.
bool DecodeGBufferFoliage(float normalAlpha, out float translucency)
{
    translucency = 0.0f;
    if (normalAlpha < GBUFFER_FOLIAGE_NORMAL_ALPHA_THRESHOLD || normalAlpha >= GBUFFER_CLEAR_COAT_NORMAL_ALPHA_THRESHOLD)
    {
        return false;
    }

    translucency = saturate(normalAlpha - GBUFFER_FOLIAGE_NORMAL_ALPHA_BASE);
    return true;
}

/// Reads a pixel's roughnesses, whichever way round the targets hold them; returns whether it has a clear coat and, if
/// so, the coat's strength and roughness. Shaders compiled with WOLF_NO_CLEAR_COAT find none.
bool DecodeGBufferClearCoat(
    float4 albedo,
    float normalAlpha,
    float4 material,
    out float surfaceRoughness,
    out float strength,
    out float coatRoughness)
{
    surfaceRoughness = material.g;
    strength = 0.0f;
    coatRoughness = 0.0f;
#ifndef WOLF_NO_CLEAR_COAT
    if (normalAlpha < GBUFFER_CLEAR_COAT_NORMAL_ALPHA_THRESHOLD)
    {
        return false;
    }

    if (normalAlpha < GBUFFER_ROUGH_CLEAR_COAT_NORMAL_ALPHA_THRESHOLD)
    {
        strength = saturate(normalAlpha - GBUFFER_CLEAR_COAT_NORMAL_ALPHA_BASE);
        coatRoughness = material.g;
        surfaceRoughness = albedo.a;
    }
    else
    {
        strength = saturate(normalAlpha - GBUFFER_ROUGH_CLEAR_COAT_NORMAL_ALPHA_BASE);
        coatRoughness = albedo.a;
    }

    return true;
#else
    return false;
#endif
}

/// The roughness a surface's reflection is traced for: the lower of its own and its coat's, if it has a coat.
float GetTracedRoughness(float surfaceRoughness, float strength, float coatRoughness)
{
    return strength < GBUFFER_CLEAR_COAT_MIN_STRENGTH ? surfaceRoughness : min(surfaceRoughness, coatRoughness);
}

/// Puts a clear coat on a pixel whose targets were filled in for the standard model. Leaves them as they are when the
/// coat is too faint to see.
void EncodeGBufferClearCoat(
    float strength,
    float coatRoughness,
    inout float4 albedo,
    inout float4 normal,
    inout float4 material)
{
    if (strength < GBUFFER_CLEAR_COAT_MIN_STRENGTH)
    {
        return;
    }

    float surfaceRoughness = material.g;
    float base = coatRoughness <= surfaceRoughness
        ? GBUFFER_CLEAR_COAT_NORMAL_ALPHA_BASE
        : GBUFFER_ROUGH_CLEAR_COAT_NORMAL_ALPHA_BASE;
    normal.a = base + saturate(strength);
    material.g = min(surfaceRoughness, coatRoughness);
    albedo.a = max(surfaceRoughness, coatRoughness);
}
