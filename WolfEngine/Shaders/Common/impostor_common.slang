// Octahedral impostor math, shared by the impostor G-buffer and shadow shaders. Mirrors ImpostorOctahedron.cs, which
// the baker uses, so a frame is looked up for the view direction it was baked from. See docs/impostors.md.
//
// An impostor's space is its card entity's local space, in which the baked object's bounding sphere is the unit
// sphere. Frame (i, j) of an N by N atlas was baked looking along -forward, with forward the direction decoded from
// (i, j) / (N - 1): frames sit on the grid's vertices, so the outer frames of a hemisphere look along the horizon.
// A frame's texel at plane coordinates (x, y) in [-1, 1] shows the surface at x * right + y * up + h * forward, where
// the normal-and-depth texture's alpha holds h * 0.5 + 0.5.
import "draw_data.slang";

// Mirrors ImpostorProjection.
static const uint IMPOSTOR_PROJECTION_HEMISPHERE = 0u;
static const uint IMPOSTOR_PROJECTION_SPHERE = 1u;

// Mirrors ImpostorShading.MaxFramesPerSide. Frame coordinates are packed in five bits each.
static const uint IMPOSTOR_MAX_FRAMES_PER_SIDE = 32u;

// Keeps lookups off the frame's outermost texels, so bilinear filtering never reads the neighbouring frame.
static const float IMPOSTOR_FRAME_EDGE_MARGIN = 0.002f;

struct ImpostorLayout
{
    uint framesPerSide;
    uint projection;
    // The fraction of each atlas side the frames fill; see ImpostorShading.AtlasCoverage.
    float atlasCoverage;
};

/// The impostor's frame layout, from its material's shading words; see GpuImpostorMaterial.
ImpostorLayout GetImpostorLayout(GpuMaterialData material)
{
    ImpostorLayout layout;
    layout.framesPerSide = clamp(material.shadingWord0, 2u, IMPOSTOR_MAX_FRAMES_PER_SIDE);
    layout.projection = material.shadingWord1;
    layout.atlasCoverage = material.shadingParams.x > 0.0f ? material.shadingParams.x : 1.0f;
    return layout;
}

float2 ImpostorSignNotZero(float2 value)
{
    return float2(value.x >= 0.0f ? 1.0f : -1.0f, value.y >= 0.0f ? 1.0f : -1.0f);
}

/// Maps a unit direction to [0, 1]^2. A hemisphere folds directions below the horizon onto it.
float2 EncodeImpostorDirection(float3 direction, uint projection)
{
    if (projection == IMPOSTOR_PROJECTION_HEMISPHERE)
    {
        direction.y = max(direction.y, 0.0f);
        float3 magnitude = abs(direction);
        float2 folded = direction.xz / max(magnitude.x + magnitude.y + magnitude.z, 1e-6f);
        return float2(folded.x + folded.y, folded.x - folded.y) * 0.5f + 0.5f;
    }

    float3 magnitude = abs(direction);
    float2 octahedral = direction.xz / max(magnitude.x + magnitude.y + magnitude.z, 1e-6f);
    if (direction.y < 0.0f)
    {
        octahedral = (1.0f - abs(octahedral.yx)) * ImpostorSignNotZero(octahedral);
    }

    return octahedral * 0.5f + 0.5f;
}

float3 DecodeImpostorDirection(float2 encoded, uint projection)
{
    float2 centred = encoded * 2.0f - 1.0f;
    if (projection == IMPOSTOR_PROJECTION_HEMISPHERE)
    {
        float2 folded = float2(centred.x + centred.y, centred.x - centred.y) * 0.5f;
        float height = max(1.0f - abs(folded.x) - abs(folded.y), 0.0f);
        return normalize(float3(folded.x, height, folded.y));
    }

    float3 direction = float3(centred.x, 1.0f - abs(centred.x) - abs(centred.y), centred.y);
    if (direction.y < 0.0f)
    {
        direction.xz = (1.0f - abs(direction.zx)) * ImpostorSignNotZero(direction.xz);
    }

    return normalize(direction);
}

/// The plane axes of a frame or card facing along forward.
void GetImpostorFrameBasis(float3 forward, out float3 right, out float3 up)
{
    float3 reference = abs(forward.y) > 0.999f ? float3(0.0f, 0.0f, 1.0f) : float3(0.0f, 1.0f, 0.0f);
    right = normalize(cross(reference, forward));
    up = cross(forward, right);
}

float3 GetImpostorFrameDirection(uint2 frame, ImpostorLayout layout)
{
    float2 encoded = float2(frame) / float(layout.framesPerSide - 1u);
    return DecodeImpostorDirection(encoded, layout.projection);
}

uint PackImpostorFrame(uint2 frame)
{
    return frame.x | (frame.y << 5u);
}

uint2 UnpackImpostorFrame(uint packed)
{
    return uint2(packed & 0x1Fu, (packed >> 5u) & 0x1Fu);
}

/// The three frames around a view direction, packed ten bits each, and their barycentric weights.
void SelectImpostorFrames(float3 toViewer, ImpostorLayout layout, out uint packedFrames, out float3 weights)
{
    float lastFrame = float(layout.framesPerSide - 1u);
    float2 grid = EncodeImpostorDirection(toViewer, layout.projection) * lastFrame;
    float2 cell = clamp(floor(grid), 0.0f, lastFrame - 1.0f);
    float2 fraction = saturate(grid - cell);
    uint2 baseFrame = uint2(cell);
    uint2 middleFrame;
    if (fraction.x > fraction.y)
    {
        middleFrame = baseFrame + uint2(1u, 0u);
        weights = float3(1.0f - fraction.x, fraction.x - fraction.y, fraction.y);
    }
    else
    {
        middleFrame = baseFrame + uint2(0u, 1u);
        weights = float3(1.0f - fraction.y, fraction.y - fraction.x, fraction.x);
    }

    packedFrames = PackImpostorFrame(baseFrame) |
        (PackImpostorFrame(middleFrame) << 10u) |
        (PackImpostorFrame(baseFrame + uint2(1u, 1u)) << 20u);
}

uint2 GetSelectedImpostorFrame(uint packedFrames, uint index)
{
    return UnpackImpostorFrame(packedFrames >> (index * 10u));
}

/// Atlas coordinates of a point on a frame's plane, given in [-1, 1] with y up.
float2 GetImpostorAtlasUv(uint2 frame, float2 planePosition, ImpostorLayout layout)
{
    float2 local = float2(planePosition.x * 0.5f + 0.5f, 0.5f - planePosition.y * 0.5f);
    local = clamp(local, IMPOSTOR_FRAME_EDGE_MARGIN, 1.0f - IMPOSTOR_FRAME_EDGE_MARGIN);
    return (float2(frame) + local) * (layout.atlasCoverage / float(layout.framesPerSide));
}

/// The inverse of a transform's 3x3 part, for row vectors: a world offset times it is the local offset.
float3x3 InvertImpostorBasis(float3x3 basis)
{
    float3 cofactor0 = cross(basis[1], basis[2]);
    float3 cofactor1 = cross(basis[2], basis[0]);
    float3 cofactor2 = cross(basis[0], basis[1]);
    float determinant = dot(basis[0], cofactor0);
    float inverseDeterminant = abs(determinant) > 1e-20f ? 1.0f / determinant : 0.0f;
    return transpose(float3x3(cofactor0, cofactor1, cofactor2)) * inverseDeterminant;
}

/// What a card vertex hands its pixels: the card point, and per selected frame where the view ray through it meets the
/// frame's plane and how depth moves along the ray.
struct ImpostorCardVertex
{
    // The vertex on the card, in impostor space.
    float3 localPosition;
    // Unit direction toward the viewer, in impostor space.
    float3 toViewer;
    uint packedFrames;
    float3 weights;
    // Plane coordinates of the view ray's crossing of each frame's plane.
    float2 framePlane0;
    float2 framePlane1;
    float2 framePlane2;
    // How far along the ray toward the viewer each frame's plane lies from the card point.
    float3 planeDistance;
    // 1 / dot(toViewer, frame direction): how far the ray moves per unit of a frame's depth.
    float3 inverseFacing;
    // Plane offset per unit of a frame's depth, for the parallax lookup.
    float4 parallax01;
    float2 parallax2;
};

void ProjectOntoImpostorFrame(
    float3 cardPoint,
    float3 toViewer,
    float3 frameDirection,
    out float2 planePosition,
    out float planeDistance,
    out float inverseFacing,
    out float2 parallax)
{
    float3 right;
    float3 up;
    GetImpostorFrameBasis(frameDirection, right, up);
    float facing = max(dot(toViewer, frameDirection), 0.05f);
    inverseFacing = 1.0f / facing;
    planeDistance = dot(cardPoint, frameDirection) * inverseFacing;
    float3 onPlane = cardPoint - toViewer * planeDistance;
    planePosition = float2(dot(onPlane, right), dot(onPlane, up));
    parallax = float2(dot(toViewer, right), dot(toViewer, up)) * inverseFacing;
}

/// Builds a corner of a card facing the viewer that covers the unit sphere, on the sphere's near side: every baked
/// surface then lies at or behind the card, so the pixel's depth only grows and the depth test can still reject
/// hidden pixels before they shade. viewerOffset is the viewer's position for a perspective view, or the direction
/// toward it for an orthographic one, in impostor space.
ImpostorCardVertex BuildImpostorCardVertex(float3 viewerOffset, bool perspective, float2 cornerUv, ImpostorLayout layout)
{
    ImpostorCardVertex vertex;
    float distance = length(viewerOffset);
    vertex.toViewer = distance > 1e-5f ? viewerOffset / distance : float3(0.0f, 1.0f, 0.0f);

    float nearSide = 1.0f;
    float expand = 1.0f;
    if (perspective)
    {
        // Stay in front of the viewer, and grow to cover the sphere's silhouette, which on a plane d from the viewer
        // has radius d / sqrt(distance^2 - 1).
        nearSide = min(1.0f, distance * 0.5f);
        float planeDistance = distance - nearSide;
        expand = clamp(planeDistance * rsqrt(max(distance * distance - 1.0f, 1e-4f)), 1.0f, 5.0f);
    }

    float3 right;
    float3 up;
    GetImpostorFrameBasis(vertex.toViewer, right, up);
    float2 corner = cornerUv * 2.0f - 1.0f;
    vertex.localPosition = (right * corner.x + up * corner.y) * expand + vertex.toViewer * nearSide;

    SelectImpostorFrames(vertex.toViewer, layout, vertex.packedFrames, vertex.weights);

    float2 parallax0;
    float2 parallax1;
    ProjectOntoImpostorFrame(
        vertex.localPosition,
        vertex.toViewer,
        GetImpostorFrameDirection(GetSelectedImpostorFrame(vertex.packedFrames, 0u), layout),
        vertex.framePlane0,
        vertex.planeDistance.x,
        vertex.inverseFacing.x,
        parallax0);
    ProjectOntoImpostorFrame(
        vertex.localPosition,
        vertex.toViewer,
        GetImpostorFrameDirection(GetSelectedImpostorFrame(vertex.packedFrames, 1u), layout),
        vertex.framePlane1,
        vertex.planeDistance.y,
        vertex.inverseFacing.y,
        parallax1);
    ProjectOntoImpostorFrame(
        vertex.localPosition,
        vertex.toViewer,
        GetImpostorFrameDirection(GetSelectedImpostorFrame(vertex.packedFrames, 2u), layout),
        vertex.framePlane2,
        vertex.planeDistance.z,
        vertex.inverseFacing.z,
        vertex.parallax2);
    vertex.parallax01 = float4(parallax0, parallax1);
    return vertex;
}

/// Where on a frame the view ray meets the baked surface, after one parallax step: the depth where the ray crosses
/// the frame's plane moves the look-up along the ray.
float2 TraceImpostorFrame(
    Texture2D<float4> normalDepthTexture,
    SamplerState sampler,
    float mipBias,
    uint2 frame,
    float2 framePlane,
    float2 parallax,
    ImpostorLayout layout)
{
    float height = normalDepthTexture.SampleBias(sampler, GetImpostorAtlasUv(frame, framePlane, layout), mipBias).a * 2.0f - 1.0f;
    return GetImpostorAtlasUv(frame, framePlane + parallax * height, layout);
}

/// How far along the view ray, away from the viewer, the card point's surface lies, given the frame's depth there.
float GetImpostorRayDepth(float encodedDepth, float planeDistance, float inverseFacing)
{
    return planeDistance - (encodedDepth * 2.0f - 1.0f) * inverseFacing;
}

/// The albedo atlas holds sRGB-encoded colour in a texture sampled as linear, which keeps dark foliage greens from
/// banding in eight bits; this decodes it after filtering.
float3 DecodeImpostorAlbedo(float3 encoded)
{
    float3 low = encoded / 12.92f;
    float3 high = pow((encoded + 0.055f) / 1.055f, 2.4f);
    return float3(
        encoded.r <= 0.04045f ? low.r : high.r,
        encoded.g <= 0.04045f ? low.g : high.g,
        encoded.b <= 0.04045f ? low.b : high.b);
}

// The ORM texture's alpha: zero for a standard surface, otherwise (1 + 254 * translucency) / 255 for foliage.
bool DecodeImpostorFoliage(float encoded, out float translucency)
{
    translucency = saturate((encoded * 255.0f - 1.0f) / 254.0f);
    return encoded * 255.0f >= 0.5f;
}
