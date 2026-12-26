// Glints: the sparkle of separate flakes on a surface, such as metallic paint, sand or snow. A smooth highlight spreads
// the sun's reflection over every flake a pixel covers; here the flakes that face the light are counted instead, so a
// few of them flash and the rest stay dark. With many flakes in a pixel the count converges to the smooth highlight.
//
// After Deliot and Belcour, "Real-Time Rendering of Glinty Appearances using Distributed Binomial Laws on Anisotropic
// Grids" (2023). See docs/glints.md for the method and for what differs from the paper.
import "constants.slang";

struct Glints
{
    // The size of a flake in metres. Each flake has a square of this size to itself.
    float flakeSize;
    // How much brighter a flake is than the highlight of a polished surface. Zero for a surface without glints.
    float brightness;
};

/// What a pixel sees of a surface with glints. The parameterization can be any that is continuous over the surface; its
/// units do not matter, since flakes are sized in world space.
struct GlintSurface
{
    float2 position;
    float2 positionDdx;
    float2 positionDdy;
    float3 worldDdx;
    float3 worldDdy;
    float3 normal;
    float3 tangent;
    float3 viewDirection;
    float roughness;
};

// The sharpest highlight AccumulateLight draws, that of a polished surface, which brightness is relative to. A flake is a
// mirror whatever surface it lies in, so a grain in rough sand is as bright as one in smooth paint.
static const float GLINT_POLISHED_ALPHA = 0.04f;

// The most a flake can outshine the smooth highlight of its own surface, which the half floats of the G-buffer can hold.
static const float GLINT_MAX_RATIO = 60000.0f;

// Pixels stretched further than this, by perspective at grazing angles, are widened rather than undersampled.
static const float GLINT_MAX_ANISOTROPY = 64.0f;

// With this many flakes expected to face the light, their count is within about 3% of the smooth highlight, which then
// takes over.
static const float GLINT_SMOOTH_COUNT = 1000.0f;

// The spacing of a triangular lattice with one vertex per unit of area.
static const float GLINT_LATTICE_SPACING = 1.0745699f;

/// Unpacks a material's or a terrain layer's glints: half floats of the flake size in millimetres and the brightness.
/// Mirrors GpuGlints.Pack.
Glints UnpackGlints(uint packed)
{
    Glints glints;
    glints.flakeSize = f16tof32(packed & 0xffffu) * 0.001f;
    glints.brightness = f16tof32(packed >> 16u);
    return glints;
}

bool HasGlints(Glints glints)
{
    return glints.brightness > 0.0f && glints.flakeSize > 0.0f;
}

// PCG hashes, from Jarzynski and Olano, "Hash Functions for GPU Rendering" (2020).
uint2 HashGlint2(uint2 value)
{
    value = value * 1664525u + 1013904223u;
    value.x += value.y * 1664525u;
    value.y += value.x * 1664525u;
    value ^= value >> 16u;
    value.x += value.y * 1664525u;
    value.y += value.x * 1664525u;
    value ^= value >> 16u;
    return value;
}

uint3 HashGlint3(uint3 value)
{
    value = value * 1664525u + 1013904223u;
    value.x += value.y * value.z;
    value.y += value.z * value.x;
    value.z += value.x * value.y;
    value ^= value >> 16u;
    value.x += value.y * value.z;
    value.y += value.z * value.x;
    value.z += value.x * value.y;
    return value;
}

float2 GlintHashToUnit(uint2 hash)
{
    return float2(hash >> 8u) * (1.0f / 16777216.0f);
}

/// How many of a number of flakes face the light, as a random count: none, or a normally distributed number of them. The
/// two parameters come from the count's exact mean and variance, so the average does not depend on the number of flakes.
struct GlintCount
{
    float chanceOfAny;
    float mean;
    float deviation;
};

GlintCount MakeGlintCount(float flakes, float probability)
{
    // 1 - (1 - p)^n, written so that it keeps its precision for the tiny probabilities of a surface seen off its highlight.
    float logMiss = probability < 0.01f
        ? probability * (1.0f + probability * (0.5f + probability * 0.33333f))
        : -log(1.0f - probability);
    float exponent = flakes * logMiss;

    GlintCount count;
    count.chanceOfAny = exponent < 0.01f
        ? exponent * (1.0f - exponent * (0.5f - exponent * 0.16667f))
        : 1.0f - exp(-exponent);
    float expected = flakes * probability;
    count.mean = expected / max(count.chanceOfAny, 1e-20f);
    count.deviation = sqrt(max(count.mean * (1.0f - probability + expected - count.mean), 0.0f));
    return count;
}

float SampleGlintCount(GlintCount count, float2 random)
{
    if (random.x >= count.chanceOfAny)
    {
        return 0.0f;
    }

    // The logistic distribution with unit variance stands in for the normal one: it needs one logarithm to sample.
    float unit = clamp(random.y, 1e-4f, 1.0f - 1e-4f);
    float deviate = 0.5513289f * log(unit / (1.0f - unit));
    return max(count.mean + count.deviation * deviate, 0.0f);
}

uint GetGlintOrientationCount(uint ratioLevel)
{
    return ratioLevel == 0u ? 1u : 2u << ratioLevel;
}

/// Counts the flakes that face the light around a position in one grid, whose cells are 2^scaleLevel across and
/// 2^ratioLevel times longer along the grid's orientation.
float SampleGlintGrid(
    float2 position,
    int scaleLevel,
    uint ratioLevel,
    uint orientation,
    GlintCount count,
    float2 angularPosition)
{
    float angle = PI * float(orientation) / float(GetGlintOrientationCount(ratioLevel));
    float2 along = float2(cos(angle), sin(angle));
    float2 cellPosition = float2(
        dot(position, along) * exp2(-float(scaleLevel + int(ratioLevel))),
        dot(position, float2(-along.y, along.x)) * exp2(-float(scaleLevel)));

    // Blending over triangles needs three corners rather than four, and makes glints rounder.
    cellPosition /= GLINT_LATTICE_SPACING;
    float2 lattice = float2(cellPosition.x - cellPosition.y * 0.5773503f, cellPosition.y * 1.1547005f);
    int2 cell = int2(floor(lattice));
    float2 fraction = lattice - float2(cell);
    bool upper = fraction.x + fraction.y > 1.0f;
    float3 cornerWeights = upper
        ? float3(fraction.x + fraction.y - 1.0f, 1.0f - fraction.y, 1.0f - fraction.x)
        : float3(1.0f - fraction.x - fraction.y, fraction.x, fraction.y);
    int2 corners[3] =
    {
        cell + (upper ? int2(1, 1) : int2(0, 0)),
        cell + int2(1, 0),
        cell + int2(0, 1)
    };

    uint gridSeed = (uint(scaleLevel + 1024) << 16u) | (ratioLevel << 10u) | orientation;
    float total = 0.0f;
    [unroll]
    for (uint i = 0u; i < 3u; ++i)
    {
        uint3 seed = HashGlint3(uint3(asuint(corners[i].x), asuint(corners[i].y), gridSeed));

        // Flakes face the light over a small angle, so counts are blended between cells of half vectors too. Each corner
        // shifts those cells, or every flake on a flat surface would change at once as the camera turns.
        float2 shifted = angularPosition + GlintHashToUnit(seed.xy);
        int2 angularCell = int2(floor(shifted));
        float2 angularFraction = shifted - float2(angularCell);
        float cornerTotal = 0.0f;
        [unroll]
        for (uint j = 0u; j < 4u; ++j)
        {
            int2 offset = int2(int(j & 1u), int(j >> 1u));
            float2 weights = lerp(1.0f - angularFraction, angularFraction, float2(offset));
            uint2 angularSeed = uint2(asuint(angularCell.x + offset.x), asuint(angularCell.y + offset.y));
            float2 random = GlintHashToUnit(HashGlint2(seed.yz ^ (angularSeed * uint2(2654435761u, 2246822519u))));
            cornerTotal += weights.x * weights.y * SampleGlintCount(count, random);
        }

        total += cornerWeights[i] * cornerTotal;
    }

    return total;
}

/// The three grids whose cells enclose a pixel's shape, as anisotropy levels, orientations and weights. Orientations
/// double with each level, since a longer footprint needs a closer one. The order of the three depends only on the grids,
/// so neighbouring triangles of grids split the scale levels between them the same way.
void SelectGlintGrids(
    float ratioLevel,
    float orientation,
    out uint3 levels,
    out uint3 orientations,
    out float3 weights)
{
    uint inner = uint(ratioLevel);
    float outerWeight = ratioLevel - float(inner);
    uint innerCount = GetGlintOrientationCount(inner);
    uint outerCount = GetGlintOrientationCount(inner + 1u);

    if (inner == 0u)
    {
        // Without anisotropy there is one grid, whatever the orientation.
        float turn = min(orientation, 0.999999f) * float(outerCount);
        uint first = uint(turn);
        uint second = (first + 1u) % outerCount;
        float secondWeight = turn - float(first);
        bool firstIsEven = (first & 1u) == 0u;
        levels = uint3(0u, 1u, 1u);
        orientations = firstIsEven ? uint3(0u, first, second) : uint3(0u, second, first);
        weights = firstIsEven
            ? float3(1.0f - outerWeight, outerWeight * (1.0f - secondWeight), outerWeight * secondWeight)
            : float3(1.0f - outerWeight, outerWeight * secondWeight, outerWeight * (1.0f - secondWeight));
        return;
    }

    float innerTurn = min(orientation, 0.999999f) * float(innerCount);
    uint innerFirst = uint(innerTurn);
    uint innerSecond = (innerFirst + 1u) % innerCount;
    float across = innerTurn - float(innerFirst);
    uint middle = innerFirst * 2u + 1u;
    if (across < outerWeight * 0.5f)
    {
        levels = uint3(inner, inner + 1u, inner + 1u);
        orientations = uint3(innerFirst, innerFirst * 2u, middle);
        weights = float3(1.0f - outerWeight, outerWeight - 2.0f * across, 2.0f * across);
        return;
    }

    float acrossBack = 1.0f - across;
    if (acrossBack < outerWeight * 0.5f)
    {
        levels = uint3(inner, inner + 1u, inner + 1u);
        orientations = uint3(innerSecond, (innerFirst * 2u + 2u) % outerCount, middle);
        weights = float3(1.0f - outerWeight, outerWeight - 2.0f * acrossBack, 2.0f * acrossBack);
        return;
    }

    float innerSecondWeight = across - outerWeight * 0.5f;
    float innerFirstWeight = 1.0f - outerWeight - innerSecondWeight;
    bool innerFirstIsEven = (innerFirst & 1u) == 0u;
    levels = uint3(inner, inner, inner + 1u);
    orientations = innerFirstIsEven
        ? uint3(innerFirst, innerSecond, middle)
        : uint3(innerSecond, innerFirst, middle);
    weights = innerFirstIsEven
        ? float3(innerFirstWeight, innerSecondWeight, outerWeight)
        : float3(innerSecondWeight, innerFirstWeight, outerWeight);
}

/// How bright a light's highlight on a surface is with glints, relative to the smooth highlight: 1 on average, 0 where no
/// flake in the pixel faces the light, and well above 1 where one does. lightDirection points toward the light.
float EvaluateGlints(Glints glints, GlintSurface surface, float3 lightDirection)
{
    if (dot(surface.normal, lightDirection) <= 0.0f)
    {
        return 1.0f;
    }

    // The chance that a flake faces the light, from the same distribution of normals the highlight is lit with; see
    // AccumulateLight. Flakes are rarer by as much as they are brighter than that highlight.
    float3 halfVector = normalize(surface.viewDirection + lightDirection);
    float normalDotHalf = saturate(dot(surface.normal, halfVector));
    float alpha = max(surface.roughness * surface.roughness, GLINT_POLISHED_ALPHA);
    float alphaSquared = alpha * alpha;
    float falloff = alphaSquared / (normalDotHalf * normalDotHalf * (alphaSquared - 1.0f) + 1.0f);
    float relativeBrightness = clamp(
        glints.brightness * alphaSquared / (GLINT_POLISHED_ALPHA * GLINT_POLISHED_ALPHA),
        1.0f,
        GLINT_MAX_RATIO);
    float highlight = falloff * falloff;
    float probability = highlight / relativeBrightness;

    // The parameterization's scale here, in metres per unit.
    float worldArea = length(cross(surface.worldDdx, surface.worldDdy));
    float positionArea = abs(surface.positionDdx.x * surface.positionDdy.y - surface.positionDdx.y * surface.positionDdy.x);
    if (highlight < 1e-5f || worldArea <= 0.0f || positionArea <= 0.0f)
    {
        return 1.0f;
    }

    // The ellipse the pixel covers: its width, its length and the direction it is stretched in.
    float metresPerUnit = sqrt(worldArea / positionArea);
    float xx = dot(float2(surface.positionDdx.x, surface.positionDdy.x), float2(surface.positionDdx.x, surface.positionDdy.x));
    float xy = dot(float2(surface.positionDdx.x, surface.positionDdy.x), float2(surface.positionDdx.y, surface.positionDdy.y));
    float yy = dot(float2(surface.positionDdx.y, surface.positionDdy.y), float2(surface.positionDdx.y, surface.positionDdy.y));
    float halfDifference = (xx - yy) * 0.5f;
    float radius = sqrt(halfDifference * halfDifference + xy * xy);
    float centre = (xx + yy) * 0.5f;
    float footprintLength = sqrt(centre + radius);
    // The product of the axes is the area, which stays precise where the narrow axis nearly cancels out.
    float footprintWidth = positionArea / footprintLength;

    // A pixel closer than the size of a flake sees one flake, not a fraction of one.
    float flakeSize = glints.flakeSize / metresPerUnit;
    footprintLength = max(footprintLength, flakeSize);
    footprintWidth = max(footprintWidth, max(flakeSize, footprintLength / GLINT_MAX_ANISOTROPY));

    float flakesPerUnitArea = 1.0f / (flakeSize * flakeSize);
    float expected = flakesPerUnitArea * footprintLength * footprintWidth * probability;
    if (expected >= GLINT_SMOOTH_COUNT)
    {
        return 1.0f;
    }

    float orientation = radius > centre * 1e-4f
        ? frac(atan2(xy, halfDifference) * (0.5f / PI) + 1.0f)
        : 0.0f;
    uint3 levels;
    uint3 orientations;
    float3 gridWeights;
    SelectGlintGrids(
        log2(footprintLength / footprintWidth),
        orientation,
        levels,
        orientations,
        gridWeights);

    // The three grids at two scales make a prism of six. A pixel's flakes are divided over the corners of the tetrahedron
    // it falls in, which are four: the first grids at the lower scale and the last ones at the higher.
    float scale = log2(footprintWidth);
    int scaleLevel = int(floor(scale));
    float upper = scale - float(scaleLevel);
    uint4 corner;
    uint4 raised;
    float4 weights;
    if (upper <= gridWeights.z)
    {
        corner = uint4(0u, 1u, 2u, 2u);
        raised = uint4(0u, 0u, 0u, 1u);
        weights = float4(gridWeights.x, gridWeights.y, gridWeights.z - upper, upper);
    }
    else if (upper <= gridWeights.z + gridWeights.y)
    {
        corner = uint4(0u, 1u, 1u, 2u);
        raised = uint4(0u, 0u, 1u, 1u);
        weights = float4(
            gridWeights.x,
            gridWeights.y + gridWeights.z - upper,
            upper - gridWeights.z,
            gridWeights.z);
    }
    else
    {
        corner = uint4(0u, 0u, 1u, 2u);
        raised = uint4(0u, 1u, 1u, 1u);
        weights = float4(1.0f - upper, upper - gridWeights.y - gridWeights.z, gridWeights.y, gridWeights.z);
    }

    // The angle over which a flake faces the light. A cell of half vectors this wide holds exactly the share of flakes
    // that probability asks for, so the size follows from the brightness.
    float angularSize = alpha * sqrt(PI / relativeBrightness);
    float3 bitangent = cross(surface.normal, surface.tangent);
    float2 angularPosition = float2(dot(halfVector, surface.tangent), dot(halfVector, bitangent)) / angularSize;

    float facing = 0.0f;
    float flakes = 0.0f;
    [unroll]
    for (uint i = 0u; i < 4u; ++i)
    {
        if (weights[i] <= 1e-4f)
        {
            continue;
        }

        uint ratioLevel = levels[corner[i]];
        int level = scaleLevel + int(raised[i]);
        float cellFlakes = weights[i] * flakesPerUnitArea * exp2(float(2 * level + int(ratioLevel)));
        facing += SampleGlintGrid(
            surface.position,
            level,
            ratioLevel,
            orientations[corner[i]],
            MakeGlintCount(cellFlakes, probability),
            angularPosition);
        flakes += cellFlakes;
    }

    float ratio = facing / max(flakes * probability, 1e-20f);
    float smoothWeight = saturate(expected * (2.0f / GLINT_SMOOTH_COUNT) - 1.0f);
    return min(lerp(ratio, 1.0f, smoothWeight), GLINT_MAX_RATIO);
}
