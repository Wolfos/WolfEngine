import "../Common/draw_data.slang";

#define WOLF_MAX_MATERIAL_COUNT 1048576

static const uint HARDEN_COUNTER_STALE_REJECT = 0;

cbuffer UpdateParams : register(b11)
{
    uint updateCount;
    uint pad0;
    uint pad1;
    uint pad2;
};

RWStructuredBuffer<GpuTerrainMaterialUpdateData> g_Updates : register(u0);
RWStructuredBuffer<GpuTerrainMaterialData> g_TerrainMaterialTable : register(u1);
RWStructuredBuffer<uint> g_MaterialGenerations : register(u2);
RWStructuredBuffer<uint> g_Diagnostics : register(u3);

[numthreads(64, 1, 1)]
void CSUpdateTerrainMaterial(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint index = dispatchThreadId.x;
    if (index >= updateCount)
    {
        return;
    }

    GpuTerrainMaterialUpdateData update = g_Updates[index];
    if (!IsPackedHandleValid(update.materialHandle))
    {
        InterlockedAdd(g_Diagnostics[HARDEN_COUNTER_STALE_REJECT], 1);
        return;
    }

    uint materialIndex = GetHandleIndex(update.materialHandle);
    uint materialGeneration = GetHandleGeneration(update.materialHandle);
    if (materialIndex == 0 || materialIndex >= WOLF_MAX_MATERIAL_COUNT)
    {
        InterlockedAdd(g_Diagnostics[HARDEN_COUNTER_STALE_REJECT], 1);
        return;
    }

    GpuTerrainMaterialData terrainData = (GpuTerrainMaterialData)0;
    terrainData.tileTableStart = update.tileTableStart;
    terrainData.tileGridWidth = update.tileGridWidth;
    terrainData.tileGridHeight = update.tileGridHeight;
    terrainData.hasLayerMaps = update.hasLayerMaps;
    terrainData.heightmapSamplerHandle = update.heightmapSamplerHandle;
    terrainData.layerSamplerHandle = update.layerSamplerHandle;
    terrainData.layerMapSamplerHandle = update.layerMapSamplerHandle;
    terrainData.layerStart = update.layerStart;
    terrainData.layerCount = update.layerCount;
    terrainData.heightBlendSharpness = update.heightBlendSharpness;
    terrainData.heightScale = update.heightScale;
    terrainData.autoMaterialBlendDegrees = update.autoMaterialBlendDegrees;
    terrainData.tileGridMinX = update.tileGridMinX;
    terrainData.tileGridMinY = update.tileGridMinY;
    terrainData.tileSizeX = update.tileSizeX;
    terrainData.tileSizeZ = update.tileSizeZ;
    terrainData.heightmapWidth = update.heightmapWidth;
    terrainData.heightmapHeight = update.heightmapHeight;
    terrainData.layerMapWidth = update.layerMapWidth;
    terrainData.layerMapHeight = update.layerMapHeight;
    g_TerrainMaterialTable[materialIndex] = terrainData;
    g_MaterialGenerations[materialIndex] = materialGeneration;
}
