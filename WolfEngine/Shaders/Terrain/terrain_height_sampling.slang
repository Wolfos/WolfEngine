import "../Common/common_bindless.slang";
import "../Common/draw_data.slang";

// Terrain tiles: the indirection table, and height sampling across tile edges. Raster displacement, shadows, the
// terrain BLAS vertices, ray hits and detail foliage all sample heights through here, so they agree on the surface.
// See docs/terrain.md.
//
// A terrain's tiles are found only through its indirection table, which maps a tile coordinate to the bindless handles
// of the tile's textures and the level they hold (residentMip). Streaming changes what the table points at, not the
// shaders. Heights are vertex-centred and neighbouring tiles both store their shared edge, so sample (W - 1) of a tile
// is sample 0 of the tile after it; a bicubic tap past a tile's edge reads the neighbour. Without a neighbour the edge
// clamps, as a single heightmap always did.
//
// The height sampling chain, from ComputeTerrainNormalTiled down to IsTerrainNeighborPresent, is [ForceInline]. Left as
// calls, Metal gives each GPU thread a stack for them, and the driver reserves that stack for every thread the GPU can
// hold: on an M3 Max this cost up to 700 MB in each shader that samples terrain heights. Inlining only the outer
// functions is not enough, as the calls left inside them keep most of the stack. See docs/metal-shader-stack.md.

// One row of a terrain's indirection table.
struct TerrainTileEntry
{
    uint heightmapHandle;
    uint layerIndexMapHandle;
    uint layerWeightMapHandle;
    // The source level the textures' top mip holds; sample positions are scaled down by it.
    uint residentMip;
    bool present;
    // The tile's hole mask, sixteen cells to an R16 texel (see TerrainHoleMask.cs); 0 when the tile has no holes.
    uint holeMaskHandle;
    bool hasHoles;
    // The tile's normal map: one RG16F texel per heightmap sample holding ComputeTerrainHeightGradientAtSample, written by
    // terrain_normal_map.compute.slang. Until it has been written, shaders take normals from the heights instead.
    uint normalMapHandle;
    bool hasNormalMap;
};

// The indirection table shares the terrain layer table with the layers; GpuTerrainLayerUpdateData.ForTile in
// GpuDrawData.cs writes its rows into the layer row's first fields.
TerrainTileEntry LoadTerrainTileEntry(
    StructuredBuffer<GpuTerrainLayerData> layerTable,
    GpuTerrainMaterialData terrainData,
    int2 tile)
{
    TerrainTileEntry entry;
    entry.heightmapHandle = 0u;
    entry.layerIndexMapHandle = 0u;
    entry.layerWeightMapHandle = 0u;
    entry.residentMip = 0u;
    entry.present = false;
    entry.holeMaskHandle = 0u;
    entry.hasHoles = false;
    entry.normalMapHandle = 0u;
    entry.hasNormalMap = false;
    int2 cell = tile - int2(terrainData.tileGridMinX, terrainData.tileGridMinY);
    if (cell.x < 0 ||
        cell.y < 0 ||
        cell.x >= int(terrainData.tileGridWidth) ||
        cell.y >= int(terrainData.tileGridHeight))
    {
        return entry;
    }

    GpuTerrainLayerData row = layerTable[terrainData.tileTableStart + uint(cell.y) * terrainData.tileGridWidth + uint(cell.x)];
    entry.heightmapHandle = row.albedoHandle;
    entry.layerIndexMapHandle = row.normalHandle;
    entry.layerWeightMapHandle = row.ormHandle;
    entry.residentMip = row.heightHandle;
    entry.present = row.hasHeight != 0u;
    entry.holeMaskHandle = row.autoMaterial;
    entry.hasHoles = row.useMinimumSlope != 0u;
    entry.normalMapHandle = row.hasNormal;
    entry.hasNormalMap = row.hasOrm != 0u;
    return entry;
}

// Whether the heightmap cell under a uv of a tile (0 to 1 across it) is a hole. Cell (x, y) is the square between
// samples x and x + 1, y and y + 1; bit (x % 16) of texel (x / 16, y) of the tile's hole mask is set for a hole. The
// mask is always resident at the top level. Tiles without holes cost one table read.
[ForceInline]
bool IsTerrainHoleAt(
    StructuredBuffer<GpuTerrainLayerData> layerTable,
    GpuTerrainMaterialData terrainData,
    int2 tile,
    float2 tileUv)
{
    TerrainTileEntry entry = LoadTerrainTileEntry(layerTable, terrainData, tile);
    if (entry.hasHoles == false)
    {
        return false;
    }

    int2 cells = int2(max(int(terrainData.heightmapWidth) - 1, 1), max(int(terrainData.heightmapHeight) - 1, 1));
    int2 cell = clamp(int2(floor(tileUv * float2(cells))), int2(0, 0), cells - 1);
    float packed = GetTexture(entry.holeMaskHandle).Load(int3(cell.x >> 4, cell.y, 0)).r;
    uint texel = uint(round(packed * 65535.0f));
    return ((texel >> uint(cell.x & 15)) & 1u) != 0u;
}

float2 GetTerrainTileSize(GpuTerrainMaterialData terrainData)
{
    return float2(max(terrainData.tileSizeX, 0.001f), max(terrainData.tileSizeZ, 0.001f));
}

// Tile (0, 0) is centred on the terrain's origin; tile (x, y) spans (x - 0.5, y - 0.5) to (x + 0.5, y + 0.5) tile sizes.
int2 GetTerrainTileAt(GpuTerrainMaterialData terrainData, float2 localPosition)
{
    return int2(floor(localPosition / GetTerrainTileSize(terrainData) + 0.5f));
}

float2 GetTerrainTileMinCorner(GpuTerrainMaterialData terrainData, int2 tile)
{
    return (float2(tile) - 0.5f) * GetTerrainTileSize(terrainData);
}

// A chunk never straddles a tile edge, so its centre names its tile.
int2 GetTerrainChunkTile(GpuTerrainMaterialData terrainData, float4 chunkOriginSize)
{
    return GetTerrainTileAt(terrainData, chunkOriginSize.xy + chunkOriginSize.zw * 0.5f);
}

// A tile's heightmap and its eight neighbours', which is everything a bicubic sample anywhere in the tile reads.
struct TerrainHeightNeighborhood
{
    // Indexed (dy + 1) * 3 + (dx + 1).
    uint heightmaps[9];
    uint residentMips[9];
    // Bit (dy + 1) * 3 + (dx + 1) is set for each neighbour that exists; bit 4, the tile itself, always is.
    uint presentMask;
    int width;
    int height;
    float heightScale;
};

TerrainHeightNeighborhood LoadTerrainHeightNeighborhood(
    StructuredBuffer<GpuTerrainLayerData> layerTable,
    GpuTerrainMaterialData terrainData,
    int2 homeTile)
{
    TerrainHeightNeighborhood neighborhood;
    neighborhood.presentMask = 0u;
    neighborhood.width = int(max(terrainData.heightmapWidth, 1u));
    neighborhood.height = int(max(terrainData.heightmapHeight, 1u));
    neighborhood.heightScale = terrainData.heightScale;
    [unroll]
    for (int index = 0; index < 9; index++)
    {
        int2 offset = int2(index % 3 - 1, index / 3 - 1);
        TerrainTileEntry entry = LoadTerrainTileEntry(layerTable, terrainData, homeTile + offset);
        neighborhood.heightmaps[index] = entry.heightmapHandle;
        neighborhood.residentMips[index] = entry.residentMip;
        if (entry.present)
        {
            neighborhood.presentMask |= 1u << uint(index);
        }
    }

    neighborhood.presentMask |= 1u << 4u;
    return neighborhood;
}

[ForceInline]
bool IsTerrainNeighborPresent(TerrainHeightNeighborhood neighborhood, int2 offset)
{
    uint index = uint((offset.y + 1) * 3 + offset.x + 1);
    return ((neighborhood.presentMask >> index) & 1u) != 0u;
}

[ForceInline]
float LoadTerrainNeighborHeight(TerrainHeightNeighborhood neighborhood, int2 offset, int2 sampleInTile)
{
    uint index = uint((offset.y + 1) * 3 + offset.x + 1);
    uint mip = neighborhood.residentMips[index];
    return GetTexture(neighborhood.heightmaps[index]).Load(int3(sampleInTile >> int(mip), 0)).r;
}

// Where sample p of the home tile's space lies along one axis: in which tile (-1, 0 or 1) and at which sample. A sample
// on the home tile's edge is also stored by the neighbour across that edge, which is the alternative.
[ForceInline]
void ResolveTerrainHeightAxis(int p, int size, out int tile, out int sample, out bool hasAlternative, out int alternativeTile, out int alternativeSample)
{
    int span = size - 1;
    hasAlternative = false;
    alternativeTile = 0;
    alternativeSample = 0;
    if (p < 0)
    {
        tile = -1;
        sample = clamp(p + span, 0, span);
        return;
    }

    if (p > span)
    {
        tile = 1;
        sample = clamp(p - span, 0, span);
        return;
    }

    tile = 0;
    sample = p;
    if (p == 0)
    {
        hasAlternative = true;
        alternativeTile = -1;
        alternativeSample = span;
    }
    else if (p == span)
    {
        hasAlternative = true;
        alternativeTile = 1;
        alternativeSample = 0;
    }
}

// One sample of the virtual heightfield, in the home tile's sample space (one tile beyond each edge at most). A sample
// in a missing tile clamps towards the home tile along each axis whose neighbour is missing.
[ForceInline]
float LoadTerrainVirtualHeight(TerrainHeightNeighborhood neighborhood, int2 p)
{
    int tileX;
    int sampleX;
    bool hasAlternativeX;
    int alternativeTileX;
    int alternativeSampleX;
    int tileY;
    int sampleY;
    bool hasAlternativeY;
    int alternativeTileY;
    int alternativeSampleY;
    ResolveTerrainHeightAxis(p.x, neighborhood.width, tileX, sampleX, hasAlternativeX, alternativeTileX, alternativeSampleX);
    ResolveTerrainHeightAxis(p.y, neighborhood.height, tileY, sampleY, hasAlternativeY, alternativeTileY, alternativeSampleY);
    if (IsTerrainNeighborPresent(neighborhood, int2(tileX, tileY)))
    {
        return LoadTerrainNeighborHeight(neighborhood, int2(tileX, tileY), int2(sampleX, sampleY));
    }

    // A sample on a shared edge is stored by the tiles on both sides, so a missing tile on one side can still be read
    // from the other. Both chunks along a shared edge then read the same samples, whichever tile each belongs to.
    if (hasAlternativeX && IsTerrainNeighborPresent(neighborhood, int2(alternativeTileX, tileY)))
    {
        return LoadTerrainNeighborHeight(neighborhood, int2(alternativeTileX, tileY), int2(alternativeSampleX, sampleY));
    }

    if (hasAlternativeY && IsTerrainNeighborPresent(neighborhood, int2(tileX, alternativeTileY)))
    {
        return LoadTerrainNeighborHeight(neighborhood, int2(tileX, alternativeTileY), int2(sampleX, alternativeSampleY));
    }

    if (hasAlternativeX && hasAlternativeY && IsTerrainNeighborPresent(neighborhood, int2(alternativeTileX, alternativeTileY)))
    {
        return LoadTerrainNeighborHeight(neighborhood, int2(alternativeTileX, alternativeTileY), int2(alternativeSampleX, alternativeSampleY));
    }

    int2 clamped = p;
    if (tileX != 0 && IsTerrainNeighborPresent(neighborhood, int2(tileX, 0)) == false)
    {
        clamped.x = clamp(p.x, 0, neighborhood.width - 1);
    }

    if (tileY != 0 && IsTerrainNeighborPresent(neighborhood, int2(0, tileY)) == false)
    {
        clamped.y = clamp(p.y, 0, neighborhood.height - 1);
    }

    ResolveTerrainHeightAxis(clamped.x, neighborhood.width, tileX, sampleX, hasAlternativeX, alternativeTileX, alternativeSampleX);
    ResolveTerrainHeightAxis(clamped.y, neighborhood.height, tileY, sampleY, hasAlternativeY, alternativeTileY, alternativeSampleY);
    if (IsTerrainNeighborPresent(neighborhood, int2(tileX, tileY)))
    {
        return LoadTerrainNeighborHeight(neighborhood, int2(tileX, tileY), int2(sampleX, sampleY));
    }

    int2 home = clamp(p, int2(0, 0), int2(neighborhood.width - 1, neighborhood.height - 1));
    return LoadTerrainNeighborHeight(neighborhood, int2(0, 0), home);
}

[ForceInline]
float TerrainHeightCubicHermite(float a, float b, float c, float d, float t)
{
    return b + 0.5f * t * (c - a + t * (2.0f * a - 5.0f * b + 4.0f * c - d + t * (3.0f * (b - c) + d - a)));
}

// The surface height, in metres, at a uv of the home tile (0 to 1 across it). Positions up to one tile past an edge
// read the neighbour; past an edge without a neighbour they clamp to the edge.
[ForceInline]
float SampleTerrainHeightTiled(TerrainHeightNeighborhood neighborhood, float2 tileUv)
{
    if (neighborhood.width <= 1 || neighborhood.height <= 1)
    {
        return LoadTerrainNeighborHeight(neighborhood, int2(0, 0), int2(0, 0)) * neighborhood.heightScale;
    }

    float2 span = float2(neighborhood.width - 1, neighborhood.height - 1);
    float2 samplePosition = clamp(tileUv, -1.0f, 2.0f) * span;
    if (samplePosition.x < 0.0f && IsTerrainNeighborPresent(neighborhood, int2(-1, 0)) == false)
    {
        samplePosition.x = 0.0f;
    }

    if (samplePosition.x > span.x && IsTerrainNeighborPresent(neighborhood, int2(1, 0)) == false)
    {
        samplePosition.x = span.x;
    }

    if (samplePosition.y < 0.0f && IsTerrainNeighborPresent(neighborhood, int2(0, -1)) == false)
    {
        samplePosition.y = 0.0f;
    }

    if (samplePosition.y > span.y && IsTerrainNeighborPresent(neighborhood, int2(0, 1)) == false)
    {
        samplePosition.y = span.y;
    }

    int2 baseSample = int2(floor(samplePosition));
    float2 fraction = samplePosition - float2(baseSample);
    // On a sample the spline below returns that sample, so read it alone. Chunk meshes whose quads divide the heightmap
    // put every vertex, and every central difference of a vertex normal, on a sample: there this one load stands in for
    // sixteen, which made height sampling most of the terrain's g-buffer and shadow cost.
    [branch]
    if (fraction.x == 0.0f && fraction.y == 0.0f)
    {
        return saturate(LoadTerrainVirtualHeight(neighborhood, baseSample)) * neighborhood.heightScale;
    }

    float rows[4];
    [unroll]
    for (int row = 0; row < 4; row++)
    {
        float samples[4];
        [unroll]
        for (int column = 0; column < 4; column++)
        {
            samples[column] = LoadTerrainVirtualHeight(neighborhood, baseSample + int2(column - 1, row - 1));
        }

        rows[row] = TerrainHeightCubicHermite(samples[0], samples[1], samples[2], samples[3], fraction.x);
    }

    return saturate(TerrainHeightCubicHermite(rows[0], rows[1], rows[2], rows[3], fraction.y)) * neighborhood.heightScale;
}

// The surface normal in the terrain's local space, from central differences one sample apart; across a tile edge the
// differences read the neighbour, so both sides of a shared edge are lit alike.
[ForceInline]
float3 ComputeTerrainNormalTiled(TerrainHeightNeighborhood neighborhood, float2 tileUv, float2 tileSizeMeters)
{
    float2 texel = float2(
        neighborhood.width > 1 ? 1.0f / float(neighborhood.width - 1) : 0.0f,
        neighborhood.height > 1 ? 1.0f / float(neighborhood.height - 1) : 0.0f);
    float left = SampleTerrainHeightTiled(neighborhood, tileUv - float2(texel.x, 0.0f));
    float right = SampleTerrainHeightTiled(neighborhood, tileUv + float2(texel.x, 0.0f));
    float down = SampleTerrainHeightTiled(neighborhood, tileUv - float2(0.0f, texel.y));
    float up = SampleTerrainHeightTiled(neighborhood, tileUv + float2(0.0f, texel.y));
    float spacingX = tileSizeMeters.x / max(neighborhood.width - 1, 1);
    float spacingZ = tileSizeMeters.y / max(neighborhood.height - 1, 1);
    float3 tangentX = float3(max(spacingX * 2.0f, 0.001f), right - left, 0.0f);
    float3 tangentZ = float3(0.0f, up - down, max(spacingZ * 2.0f, 0.001f));
    float3 normal = cross(tangentZ, tangentX);
    return dot(normal, normal) > 1e-20f ? normalize(normal) : float3(0.0f, 1.0f, 0.0f);
}

// The slope of the heightfield at sample p of the home tile, as the change of the 0-to-1 height per unit of tile uv along
// x and z: the central differences ComputeTerrainNormalTiled takes at a sample, without the height scale or the tile
// size, so a tile's normal map survives either changing. Per unit of uv rather than per metre keeps gentle slopes out of
// the half float's denormals. TerrainNormalFromGradient turns it back into that normal.
[ForceInline]
float2 ComputeTerrainHeightGradientAtSample(TerrainHeightNeighborhood neighborhood, int2 p)
{
    float left = LoadTerrainVirtualHeight(neighborhood, p - int2(1, 0));
    float right = LoadTerrainVirtualHeight(neighborhood, p + int2(1, 0));
    float down = LoadTerrainVirtualHeight(neighborhood, p - int2(0, 1));
    float up = LoadTerrainVirtualHeight(neighborhood, p + int2(0, 1));
    float2 span = float2(max(neighborhood.width - 1, 1), max(neighborhood.height - 1, 1));
    return float2(saturate(right) - saturate(left), saturate(up) - saturate(down)) * 0.5f * span;
}

// The terrain-local normal of a gradient from ComputeTerrainHeightGradientAtSample.
float3 TerrainNormalFromGradient(float2 gradient, float heightScale, float2 tileSizeMeters)
{
    float2 slope = gradient * heightScale / max(tileSizeMeters, float2(0.001f, 0.001f));
    return normalize(float3(-slope.x, 1.0f, -slope.y));
}

// The uv in a tile's normal map at a uv of the tile. The map holds one texel per heightmap sample, and samples sit on the
// tile's grid lines rather than at texel centres, so bilinear filtering of the map interpolates between samples.
float2 GetTerrainNormalMapUv(float2 tileUv, int width, int height)
{
    float2 size = float2(max(width, 1), max(height, 1));
    return (saturate(tileUv) * (size - 1.0f) + 0.5f) / size;
}

// The height of a vertex of a shared terrain chunk mesh, in the terrain's local space. Surface vertices sit on the
// heightmap. Skirt vertices, which the mesh marks with a negative y holding its vertex step (1 / quads per axis, in
// chunk uv), hang below the chunk's edge far enough to hide the crack where it meets a neighbour one level of detail
// coarser or finer.
//
// Between two of this chunk's vertices a coarser neighbour's edge is a straight line through vertices one step to either
// side, and a finer neighbour's edge bends at most down to its vertices half a step to either side. Hanging the skirt to
// the lowest of those heights covers both, so the skirt is only as deep as the ground around it is rough. Both axes are
// sampled because a corner vertex belongs to two edges. A fixed depth had to suit the steepest cliff in the world, and
// at tens of metres those skirts hung as walls into anything under the surface, such as a cave below a terrain hole.
[ForceInline]
float ResolveTerrainVertexHeight(
    TerrainHeightNeighborhood neighborhood,
    float2 terrainUv,
    float meshVertexY,
    GpuInstanceData instanceData)
{
    float surfaceHeight = SampleTerrainHeightTiled(neighborhood, terrainUv);
    if (meshVertexY >= 0.0f)
    {
        return surfaceHeight;
    }

    float vertexStep = -meshVertexY;
    float2 stepUv = vertexStep * instanceData.terrainHeightmapUvScaleOffset.xy;
    float lowest = surfaceHeight;
    [loop]
    for (int i = 0; i < 8; i++)
    {
        float distance = (i & 2) == 0 ? 0.5f : 1.0f;
        float direction = (i & 1) == 0 ? -1.0f : 1.0f;
        float2 offset = (i & 4) == 0
            ? float2(stepUv.x, 0.0f)
            : float2(0.0f, stepUv.y);
        lowest = min(lowest, SampleTerrainHeightTiled(neighborhood, terrainUv + offset * distance * direction));
    }

    // A little more than the ground needs, so rasterisation never leaves a pixel gap along the seam.
    float chunkSize = max(instanceData.terrainChunkOriginSize.z, instanceData.terrainChunkOriginSize.w);
    float margin = 0.25f * vertexStep * chunkSize;

    return lowest - margin;
}
