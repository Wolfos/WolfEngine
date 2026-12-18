import "../Common/common_bindless.slang";
import "terrain_height_sampling.slang";

// Writes a terrain tile's normal map: at each heightmap sample, the height gradient ComputeTerrainHeightGradientAtSample
// takes, across tile edges through the neighbours exactly as the raster shaders read heights. The g-buffer samples it per
// pixel instead of deriving a normal at every vertex from the heights around it, and per-pixel normals no longer change
// with a chunk's level of detail. See docs/terrain.md.

// The tile and its eight neighbours, as in terrain_rt_vertex_update: neighbour n is (dx, dy) = (n % 3 - 1, n / 3 - 1).
cbuffer TerrainNormalMapParams : register(b11)
{
    uint neighborHeightmap0;
    uint neighborHeightmap1;
    uint neighborHeightmap2;
    uint neighborHeightmap3;
    uint neighborHeightmap4;
    uint neighborHeightmap5;
    uint neighborHeightmap6;
    uint neighborHeightmap7;
    uint neighborHeightmap8;
    uint neighborResidentMip0;
    uint neighborResidentMip1;
    uint neighborResidentMip2;
    uint neighborResidentMip3;
    uint neighborResidentMip4;
    uint neighborResidentMip5;
    uint neighborResidentMip6;
    uint neighborResidentMip7;
    uint neighborResidentMip8;
    // Bit n is set for each neighbour that exists.
    uint neighborPresentMask;
    uint heightmapWidth;
    uint heightmapHeight;
    uint outputHandle;
};

TerrainHeightNeighborhood LoadNeighborhood()
{
    TerrainHeightNeighborhood neighborhood;
    neighborhood.heightmaps[0] = neighborHeightmap0;
    neighborhood.heightmaps[1] = neighborHeightmap1;
    neighborhood.heightmaps[2] = neighborHeightmap2;
    neighborhood.heightmaps[3] = neighborHeightmap3;
    neighborhood.heightmaps[4] = neighborHeightmap4;
    neighborhood.heightmaps[5] = neighborHeightmap5;
    neighborhood.heightmaps[6] = neighborHeightmap6;
    neighborhood.heightmaps[7] = neighborHeightmap7;
    neighborhood.heightmaps[8] = neighborHeightmap8;
    neighborhood.residentMips[0] = neighborResidentMip0;
    neighborhood.residentMips[1] = neighborResidentMip1;
    neighborhood.residentMips[2] = neighborResidentMip2;
    neighborhood.residentMips[3] = neighborResidentMip3;
    neighborhood.residentMips[4] = neighborResidentMip4;
    neighborhood.residentMips[5] = neighborResidentMip5;
    neighborhood.residentMips[6] = neighborResidentMip6;
    neighborhood.residentMips[7] = neighborResidentMip7;
    neighborhood.residentMips[8] = neighborResidentMip8;
    neighborhood.presentMask = neighborPresentMask | (1u << 4u);
    neighborhood.width = int(max(heightmapWidth, 1u));
    neighborhood.height = int(max(heightmapHeight, 1u));
    // Gradients are of the 0-to-1 height, so the scale does not enter.
    neighborhood.heightScale = 1.0f;
    return neighborhood;
}

[numthreads(8, 8, 1)]
void TerrainNormalMapCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    if (dispatchThreadId.x >= heightmapWidth || dispatchThreadId.y >= heightmapHeight)
    {
        return;
    }

    float2 gradient = ComputeTerrainHeightGradientAtSample(LoadNeighborhood(), int2(dispatchThreadId.xy));
    RWTexture2D<float4> output = GetRWTexture(outputHandle);
    output[dispatchThreadId.xy] = float4(gradient, 0.0f, 0.0f);
}
