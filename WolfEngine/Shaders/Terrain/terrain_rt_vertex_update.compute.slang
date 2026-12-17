import "../Common/common_bindless.slang";
import "terrain_height_sampling.slang";

RWByteAddressBuffer g_TerrainRtVertices : register(u0);

// The chunk's tile and its eight neighbours, as the indirection table holds them, so BLAS vertices along a tile edge
// read the neighbour exactly as the raster shader does. Neighbour n is (dx, dy) = (n % 3 - 1, n / 3 - 1); scalars
// rather than arrays, which constant buffers pad to 16 bytes an element.
cbuffer TerrainRtVertexUpdateParams : register(b11)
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
    uint resolutionInQuads;
    uint heightmapWidth;
    uint heightmapHeight;
    float heightScale;
    uint _pad0;
    uint _pad1;
    uint _pad2;
    float4 chunkOriginSize;
    float4 heightmapUvScaleOffset;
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
    neighborhood.heightScale = heightScale;
    return neighborhood;
}

[numthreads(64, 1, 1)]
void TerrainRayTracingVertexUpdateCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint vertsPerAxis = resolutionInQuads + 1u;
    uint vertexCount = vertsPerAxis * vertsPerAxis;
    uint vertexIndex = dispatchThreadId.x;
    if (vertexIndex >= vertexCount)
    {
        return;
    }

    uint x = vertexIndex % vertsPerAxis;
    uint z = vertexIndex / vertsPerAxis;
    float2 baseUv = resolutionInQuads > 0u
        ? float2(float(x), float(z)) / float(resolutionInQuads)
        : float2(0.0f, 0.0f);
    float2 terrainUv = heightmapUvScaleOffset.zw + baseUv * heightmapUvScaleOffset.xy;
    float height = SampleTerrainHeightTiled(LoadNeighborhood(), terrainUv);

    float localX = chunkOriginSize.x + baseUv.x * chunkOriginSize.z;
    float localZ = chunkOriginSize.y + baseUv.y * chunkOriginSize.w;
    uint byteOffset = vertexIndex * 12u;
    g_TerrainRtVertices.Store(byteOffset + 0u, asuint(localX));
    g_TerrainRtVertices.Store(byteOffset + 4u, asuint(height));
    g_TerrainRtVertices.Store(byteOffset + 8u, asuint(localZ));
}
