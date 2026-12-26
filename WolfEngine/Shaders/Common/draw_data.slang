// GPU draw data layouts for bindless/indirect rendering.

// Mirrors GpuDrawHandle in GpuDrawHandles.cs: a 20-bit index and a 12-bit generation.
static const uint WOLF_HANDLE_INDEX_MASK = 0xFFFFF;
static const uint WOLF_HANDLE_GEN_SHIFT = 20;

uint GetHandleIndex(uint handle)
{
    return handle & WOLF_HANDLE_INDEX_MASK;
}

uint GetHandleGeneration(uint handle)
{
    return handle >> WOLF_HANDLE_GEN_SHIFT;
}

bool IsPackedHandleValid(uint handle)
{
    return handle != 0 && GetHandleGeneration(handle) != 0;
}

struct GpuInstanceData
{
    row_major float4x4 previousWorld;
    row_major float4x4 world;
    float4 boundsCenterRadius;
    float4 terrainChunkOriginSize;
    float4 terrainHeightmapUvScaleOffset;
    uint materialHandle;
    uint meshHandle;
    uint drawKind;
    uint flags;
    // A LodGroup's bounds in world space, which a grouped instance's level is measured on.
    float4 lodSphere;
    // Packed as below; zero for an instance outside any group. See docs/mesh-lod.md.
    uint lodParams;
    uint lodPad0;
    uint lodPad1;
    uint lodPad2;
};

// Mirrors GpuDrawLodParams in GpuDrawData.cs.
static const uint LOD_PARAMS_GROUPED = 1u;
static const uint LOD_PARAMS_FIRST_LEVEL_SHIFT = 1u;
static const uint LOD_PARAMS_LAST_LEVEL_SHIFT = 4u;
static const uint LOD_PARAMS_THRESHOLD_SET_SHIFT = 7u;
static const uint LOD_PARAMS_LEVEL_MASK = 0x7u;

// Bits of GpuMaterialData.materialFlags. Mirrors GpuMaterialFlags in GpuDrawData.cs.
static const uint GPU_MATERIAL_FLAG_DOUBLE_SIDED = 1u << 0;
static const uint GPU_MATERIAL_FLAG_FOLIAGE = 1u << 1;
// Bits 2 and 3 hold the foliage normal mode; see foliage_shading.slang.
static const uint GPU_MATERIAL_FLAG_WATER = 1u << 4;
static const uint GPU_MATERIAL_FLAG_TRACED_REFLECTIONS = 1u << 5;
static const uint GPU_MATERIAL_FLAG_IMPOSTOR = 1u << 6;
static const uint GPU_MATERIAL_FLAG_CLEAR_COAT = 1u << 7;
static const uint GPU_MATERIAL_FLAG_GLINTS = 1u << 8;
static const uint GPU_MATERIAL_FOLIAGE_NORMAL_MODE_SHIFT = 2u;
static const uint GPU_MATERIAL_FOLIAGE_NORMAL_MODE_MASK = 0x3u;
// Mirrors FoliageNormalMode.
static const uint GPU_MATERIAL_FOLIAGE_NORMAL_MESH = 0u;
static const uint GPU_MATERIAL_FOLIAGE_NORMAL_SPHERICAL = 1u;
static const uint GPU_MATERIAL_FOLIAGE_NORMAL_UP = 2u;

// metallicRoughness is (metallic, roughness, alpha cutoff, normal scale). The cutoff is zero for materials
// that are not alpha tested.
struct GpuMaterialData
{
    float4 baseColor;
    float4 metallicRoughness;
    float4 emissiveFactorIntensity;
    float4 uvOffsetScale;
    uint albedoHandle;
    uint ormHandle;
    uint normalHandle;
    uint emissiveHandle;
    uint samplerHandle;
    uint materialFlags;
    // The shading model's parameters, zero for the standard surface model. Foliage: RGBA8 unorm healthy and dry tints,
    // and (translucency, normal blend, tint variation, 0); see foliage_shading.slang. Water: see water_surface.slang.
    // Impostor: frames per side and projection; see impostor_common.slang. The standard model keeps its glints in the
    // first word, see glints.slang, and its clear coat in (strength, roughness, 0, 0), see clear_coat.slang.
    uint shadingWord0;
    uint shadingWord1;
    float4 shadingParams;
    // WIND_MODE_ in wind.slang; zero for no wind.
    uint windMode;
    // Strength scale and flutter scale, as two halves.
    uint windScales;
    uint windPad0;
    uint windPad1;
};

bool IsMaterialDoubleSided(GpuMaterialData material)
{
    return (material.materialFlags & GPU_MATERIAL_FLAG_DOUBLE_SIDED) != 0u;
}

// A terrain's entry in the terrain material table. Mirrors GpuTerrainMaterialData in GpuDrawData.cs. Its tiles are
// found through its indirection table: tileGridWidth x tileGridHeight rows of the terrain layer table from
// tileTableStart, one per cell of the grid's bounding rectangle from (tileGridMinX, tileGridMinY). Read them with the
// helpers in Terrain/terrain_height_sampling.slang.
struct GpuTerrainMaterialData
{
    uint tileTableStart;
    uint tileGridWidth;
    uint tileGridHeight;
    uint hasLayerMaps;
    uint heightmapSamplerHandle;
    uint layerSamplerHandle;
    uint layerMapSamplerHandle;
    uint layerStart;
    uint layerCount;
    float heightBlendSharpness;
    float heightScale;
    float autoMaterialBlendDegrees;
    int tileGridMinX;
    int tileGridMinY;
    float tileSizeX;
    float tileSizeZ;
    // Height samples and layer-map texels per tile at the top level, edge samples included.
    uint heightmapWidth;
    uint heightmapHeight;
    uint layerMapWidth;
    uint layerMapHeight;
};

struct GpuTerrainLayerData
{
    uint albedoHandle;
    uint normalHandle;
    uint ormHandle;
    uint heightHandle;
    uint hasHeight;
    float scale;
    uint autoMaterial;
    uint useMinimumSlope;
    float minimumSlopeDegrees;
    uint hasNormal;
    uint hasOrm;
    // Packed as UnpackGlints in glints.slang reads it. Zero for a layer without glints.
    uint glints;
};

struct GpuMeshData
{
    uint vertexBufferHandle;
    uint indexBufferHandle;
    uint indexCount;
    uint indexFormat;
    uint baseVertex;
    uint startIndex;
    uint pad1;
    uint pad2;
};

// Indexed by instance index. batchIndex names the batch whose visible list culling appends the instance to: its
// level 0 batch when its mesh has levels of detail. lodLevel is the level the camera cull last picked, kept for
// hysteresis; see docs/mesh-lod.md.
struct GpuDrawCommand
{
    uint instanceHandle;
    uint batchIndex;
    uint flags;
    uint lodLevel;
};

// Indexed by batch index, which is also the draw index of the batch's records. A batch's visible instances live
// at [visibleOffset, visibleOffset + capacity) of each view's slice of the visible instance list. Capacity is
// zero for a batch with no members.
struct GpuDrawBatchData
{
    uint visibleOffset;
    uint capacity;
    uint laneIndex;
    uint pad0;
};

// Mirrors GpuDrawBatchLodData in GpuDrawData.cs. levelBatches[n] draws level n; screenSizes[n] is the threshold
// into level n + 1. Eight levels, packed four to a vector.
static const uint GPU_DRAW_MAX_LOD_LEVELS = 8;

struct GpuDrawBatchLodData
{
    uint levelCount;
    uint pad0;
    uint pad1;
    uint pad2;
    uint4 levelBatches[2];
    float4 screenSizes[2];
};

uint GetLodLevelBatch(GpuDrawBatchLodData lod, uint level)
{
    return lod.levelBatches[level / 4u][level % 4u];
}

float GetLodThreshold(GpuDrawBatchLodData lod, uint index)
{
    return lod.screenSizes[index / 4u][index % 4u];
}

// The fraction of the screen height a sphere's diameter covers, scaled by the bias. lodProjection is (projection
// vertical scale, clip W per unit distance, clip W at zero distance, bias), measured from the main camera.
float GetLodScreenSize(float3 relativeCenter, float radius, float4 lodProjection)
{
    float clipW = max(length(relativeCenter) * lodProjection.y + lodProjection.z, 1e-4f);
    return radius * lodProjection.x / clipW * lodProjection.w;
}

// Steps from the level an instance had towards the one its screen size asks for. A level changes only once the size
// passes its threshold by the hysteresis margin, so an object resting on a threshold keeps its level. Gives the same
// answer when fed its own result, which lets shadow culls repeat the camera's choice without storing it.
uint SelectLodLevel(GpuDrawBatchLodData lod, uint previousLevel, float screenSize, float hysteresis)
{
    uint level = min(previousLevel, lod.levelCount - 1u);
    while (level + 1u < lod.levelCount &&
           screenSize < GetLodThreshold(lod, level) * (1.0f - hysteresis))
    {
        level++;
    }

    while (level > 0u &&
           screenSize > GetLodThreshold(lod, level - 1u) * (1.0f + hysteresis))
    {
        level--;
    }

    return level;
}

struct GpuDrawArgs
{
    uint indexCount;
    uint instanceCount;
    uint startIndex;
    int baseVertex;
    uint startInstance;
    uint pad0;
    uint pad1;
    uint pad2;
};

struct GpuDrawInstanceUpdateData
{
    row_major float4x4 previousWorld;
    row_major float4x4 world;
    float4 boundsCenterRadius;
    float4 terrainChunkOriginSize;
    float4 terrainHeightmapUvScaleOffset;
    uint32_t type;
    uint32_t batchIndex;
    uint32_t instanceHandle;
    uint32_t drawKind;
    uint32_t meshHandle;
    uint32_t materialHandle;
    uint32_t drawFlags;
    uint32_t pad0;
    float4 lodSphere;
    uint32_t lodParams;
    uint32_t lodPad0;
    uint32_t lodPad1;
    uint32_t lodPad2;
};

struct GpuDrawMeshUpdateData
{
    uint32_t meshHandle;
    uint32_t vertexBufferHandle;
    uint32_t indexBufferHandle;
    uint32_t indexCount;
    uint32_t indexFormat;
    int32_t baseVertex;
    uint32_t startIndex;
    uint32_t pad1;
};

struct GpuDrawMaterialUpdateData
{
    uint32_t materialHandle;
    uint32_t pad0;
    uint32_t pad1;
    uint32_t pad2;
    float4 baseColor;
    float4 metallicRoughness;
    float4 emissiveFactorIntensity;
    float4 uvOffsetScale;
    uint32_t albedoHandle;
    uint32_t ormHandle;
    uint32_t normalHandle;
    uint32_t emissiveHandle;
    uint32_t samplerHandle;
    uint32_t materialFlags;
    uint32_t shadingWord0;
    uint32_t shadingWord1;
    float4 shadingParams;
    uint32_t windMode;
    uint32_t windScales;
    uint32_t windPad0;
    uint32_t windPad1;
};

struct GpuTerrainMaterialUpdateData
{
    uint32_t materialHandle;
    uint32_t tileTableStart;
    uint32_t tileGridWidth;
    uint32_t tileGridHeight;
    uint32_t hasLayerMaps;
    uint32_t heightmapSamplerHandle;
    uint32_t layerSamplerHandle;
    uint32_t layerMapSamplerHandle;
    uint32_t layerStart;
    uint32_t layerCount;
    float heightBlendSharpness;
    float heightScale;
    float autoMaterialBlendDegrees;
    int tileGridMinX;
    int tileGridMinY;
    float tileSizeX;
    float tileSizeZ;
    uint32_t heightmapWidth;
    uint32_t heightmapHeight;
    uint32_t layerMapWidth;
    uint32_t layerMapHeight;
    uint32_t pad0;
    uint32_t pad1;
    uint32_t pad2;
};

struct GpuTerrainLayerUpdateData
{
    uint32_t materialHandle;
    uint32_t layerStart;
    uint32_t layerIndex;
    uint32_t albedoHandle;
    uint32_t normalHandle;
    uint32_t ormHandle;
    uint32_t heightHandle;
    uint32_t hasHeight;
    float scale;
    uint32_t autoMaterial;
    uint32_t useMinimumSlope;
    float minimumSlopeDegrees;
    uint32_t hasNormal;
    uint32_t hasOrm;
    uint32_t glints;
    uint32_t pad3;
};

struct GpuDecalProjectorData
{
    row_major float4x4 localToWorld;
    row_major float4x4 worldToLocal;
    float4 uvScaleOffset;
    float4 tint;
    float4 opacities;
    float4 materialFactorsEmissive;
    uint channelMask;
    uint albedoHandle;
    uint normalHandle;
    uint materialHandle;
    uint emissiveHandle;
    uint samplerHandle;
    uint pad0;
    uint pad1;
    uint pad2;
};
