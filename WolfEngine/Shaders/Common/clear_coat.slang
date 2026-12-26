// A clear coat's material terms, shared by the G-buffer pass, transparent surfaces and ray-traced hits so a coated
// surface is the same seen directly and in a reflection. The coat is lit in common_lighting.slang. See
// docs/clear-coat.md.
import "draw_data.slang";

struct ClearCoat
{
    // Zero when the surface has no coat.
    float strength;
    float roughness;
};

/// The clear coat of a material at a texel. ormAlpha, the ORM texture's alpha, masks the coat. Shaders compiled with
/// WOLF_NO_CLEAR_COAT find none.
ClearCoat GetMaterialClearCoat(GpuMaterialData material, float ormAlpha)
{
    ClearCoat coat;
    coat.strength = 0.0f;
    coat.roughness = 0.0f;
#ifndef WOLF_NO_CLEAR_COAT
    if ((material.materialFlags & GPU_MATERIAL_FLAG_CLEAR_COAT) != 0u)
    {
        coat.strength = saturate(material.shadingParams.x * ormAlpha);
        coat.roughness = saturate(material.shadingParams.y);
    }
#endif

    return coat;
}
