import "../Common/common_bindless.slang";

// Both reflection tracers write radiance plus a replacement weight into the reflection
// buffer. Deferred lighting turns that radiance into specular light, so the tracers must
// not composite anything themselves.
static const uint REFLECTION_MAX_COLOR_PYRAMID_LEVELS = 8;

float ReflectionRoughnessFade(float roughness, float maxRoughness)
{
    return saturate(1.0f - roughness / max(maxRoughness, 1e-4f));
}

/// Fades a screen-space fetch out as it approaches the edge of the frame. Returns zero for uvs
/// outside the frame, so callers can use this in place of a bounds test and get a ramp instead
/// of a cliff.
float ReflectionScreenEdgeWeight(float2 uv, float edgeFade)
{
    float distanceToEdge = min(min(uv.x, 1.0f - uv.x), min(uv.y, 1.0f - uv.y));
    return saturate(distanceToEdge / max(edgeFade, 1e-4f));
}

/// Pyramid level needed to sample the reflected image without aliasing, from how far apart
/// neighbouring pixels land in the pyramid. Roughness alone is not enough: a mirror is roughness
/// zero, but a curved one compresses a wide swath of the scene into a few pixels, and fetching
/// that at full resolution aliases. The pattern is fixed while the camera is still and crawls
/// once it moves, which is the wobble.
float ReflectionFootprintLevel(
    float2 hitUv,
    float2 neighbourHitUvX,
    float2 neighbourHitUvY,
    uint2 framebufferSize)
{
    float2 deltaX = (neighbourHitUvX - hitUv) * float2(framebufferSize);
    float2 deltaY = (neighbourHitUvY - hitUv) * float2(framebufferSize);
    float spreadInPixels = max(length(deltaX), length(deltaY));
    return log2(max(spreadInPixels, 1.0f));
}

/// Reads spread along a stretched lobe's long axis. The pyramid level is raised until neighbouring
/// reads overlap, so a lobe longer than this many short-axis widths blurs more instead of banding.
static const uint REFLECTION_LOBE_TAP_COUNT = 4u;

/// The GGX lobe's blur around a hit, as an ellipse on screen in full-resolution pixels.
struct ReflectionLobeFootprint
{
    /// Half the long axis, in uv. Zero when the lobe could not be projected.
    float2 majorRadiusUv;
    float majorDiameterPixels;
    float minorDiameterPixels;
};

/// Projects the cone of directions a GGX surface reflects into to the hit, and measures the blur it
/// puts on the reflected image there. The pyramid holds the hit surface as the camera saw it, so a
/// cross-section of the cone at the hit, projected from the camera, is exactly the region of the
/// pyramid the reflection should average.
///
/// The cone's half-angle is where half the GGX half-vectors fall (tan = alpha), doubled by
/// reflection. Tilting the half-vector out of the plane of incidence turns the reflected direction
/// by only N.V as much as tilting it within the plane, so the cone is 1 / N.V times longer than it
/// is wide. That is what stretches reflections into streaks on floors seen at a grazing angle.
ReflectionLobeFootprint ComputeReflectionLobeFootprint(
    float3 cameraRelativeHit,
    float2 hitUv,
    float3 normal,
    float3 viewDirection,
    float3 reflectionDirection,
    float roughness,
    float hitDistance,
    float4x4 cameraRelativeViewProjection,
    uint2 framebufferSize)
{
    ReflectionLobeFootprint footprint;
    footprint.majorRadiusUv = 0.0f.xx;
    footprint.majorDiameterPixels = 0.0f;
    footprint.minorDiameterPixels = 0.0f;

    float alpha = saturate(roughness) * saturate(roughness);
    float halfAngle = min(2.0f * atan(alpha), 1.3f);
    float nDotV = max(dot(normal, viewDirection), 0.05f);
    float inPlaneRadius = hitDistance * tan(halfAngle);
    float acrossPlaneRadius = hitDistance * tan(halfAngle * nDotV);

    float3 inPlaneAxis = normal - reflectionDirection * dot(normal, reflectionDirection);
    if (dot(inPlaneAxis, inPlaneAxis) < 1e-6f)
    {
        // Looking straight down the normal: the cone is round, so any perpendicular will do.
        float3 helper = abs(reflectionDirection.y) < 0.99f ? float3(0.0f, 1.0f, 0.0f) : float3(1.0f, 0.0f, 0.0f);
        inPlaneAxis = cross(reflectionDirection, helper);
    }
    inPlaneAxis = normalize(inPlaneAxis);
    float3 acrossPlaneAxis = cross(reflectionDirection, inPlaneAxis);

    float4 inPlaneClip = mul(
        float4(cameraRelativeHit + inPlaneAxis * inPlaneRadius, 1.0f),
        cameraRelativeViewProjection);
    float4 acrossPlaneClip = mul(
        float4(cameraRelativeHit + acrossPlaneAxis * acrossPlaneRadius, 1.0f),
        cameraRelativeViewProjection);
    if (inPlaneClip.w <= 1e-5f || acrossPlaneClip.w <= 1e-5f)
    {
        return footprint;
    }

    float2 inPlaneUv = float2(inPlaneClip.x, -inPlaneClip.y) / inPlaneClip.w * 0.5f + 0.5f;
    float2 acrossPlaneUv = float2(acrossPlaneClip.x, -acrossPlaneClip.y) / acrossPlaneClip.w * 0.5f + 0.5f;
    float2 inPlaneRadiusUv = inPlaneUv - hitUv;
    float2 acrossPlaneRadiusUv = acrossPlaneUv - hitUv;
    float inPlaneDiameterPixels = 2.0f * length(inPlaneRadiusUv * float2(framebufferSize));
    float acrossPlaneDiameterPixels = 2.0f * length(acrossPlaneRadiusUv * float2(framebufferSize));

    bool inPlaneIsMajor = inPlaneDiameterPixels >= acrossPlaneDiameterPixels;
    footprint.majorRadiusUv = inPlaneIsMajor ? inPlaneRadiusUv : acrossPlaneRadiusUv;
    footprint.majorDiameterPixels = max(inPlaneDiameterPixels, acrossPlaneDiameterPixels);
    footprint.minorDiameterPixels = min(inPlaneDiameterPixels, acrossPlaneDiameterPixels);
    return footprint;
}

float3 SampleColorPyramidLevel(
    uint colorPyramidHandles[REFLECTION_MAX_COLOR_PYRAMID_LEVELS],
    SamplerState linearSampler,
    float2 uv,
    uint lowLevel,
    uint highLevel,
    float levelBlend)
{
    float3 low = GetTexture(colorPyramidHandles[lowLevel]).SampleLevel(linearSampler, uv, 0.0f).rgb;
    float3 high = GetTexture(colorPyramidHandles[highLevel]).SampleLevel(linearSampler, uv, 0.0f).rgb;
    return lerp(low, high, levelBlend);
}

/// Fetches shaded radiance for a screen-space hit from the previous frame's color pyramid.
/// The hit is reprojected through its own motion vector, and the lobe's footprint picks the pyramid
/// level, so glossy lobes read pre-filtered color instead of a single tap. A stretched lobe reads
/// several taps along its long axis at the level its short axis needs.
/// Confidence ramps down as the reprojection leaves the frame rather than cutting off, because
/// a per-pixel binary decision here reads as a crawling, wobbling seam once the camera moves.
float3 SampleReflectionColorPyramid(
    uint colorPyramidHandles[REFLECTION_MAX_COLOR_PYRAMID_LEVELS],
    uint colorPyramidLevelCount,
    uint samplerHandle,
    uint velocityHandle,
    uint2 framebufferSize,
    float2 hitUv,
    ReflectionLobeFootprint lobe,
    float edgeFade,
    float footprintLevel,
    float reprojectionStrength,
    out float confidence)
{
    confidence = 0.0f;
    uint levelCount = clamp(colorPyramidLevelCount, 1u, REFLECTION_MAX_COLOR_PYRAMID_LEVELS);
    uint2 hitPixel = min(uint2(saturate(hitUv) * float2(framebufferSize)), framebufferSize - 1u);
    float2 velocity = GetTexture(velocityHandle).Load(int3(hitPixel, 0)).xy;
    float2 historyUv = hitUv + velocity * reprojectionStrength / float2(framebufferSize);
    float historyEdgeWeight = ReflectionScreenEdgeWeight(historyUv, edgeFade);
    if (historyEdgeWeight <= 0.0f)
    {
        // The hit surface was off screen last frame, so there is no shaded color to reuse.
        return 0.0f.xxx;
    }

    // Below this aspect a round fetch at the long axis's level is indistinguishable from taps.
    bool stretched = lobe.majorDiameterPixels > lobe.minorDiameterPixels * 1.5f;
    float lobeDiameterPixels = stretched
        ? max(lobe.minorDiameterPixels, lobe.majorDiameterPixels / float(REFLECTION_LOBE_TAP_COUNT))
        : lobe.majorDiameterPixels;
    float level = clamp(
        max(log2(max(lobeDiameterPixels, 1.0f)), footprintLevel),
        0.0f,
        float(levelCount - 1u));
    uint lowLevel = uint(floor(level));
    uint highLevel = min(lowLevel + 1u, levelCount - 1u);
    float levelBlend = level - float(lowLevel);
    SamplerState linearSampler = GetSampler(samplerHandle);
    confidence = historyEdgeWeight;
    if (stretched == false)
    {
        float3 color = SampleColorPyramidLevel(colorPyramidHandles, linearSampler, historyUv, lowLevel, highLevel, levelBlend);
        return max(color, 0.0f.xxx);
    }

    float3 sum = 0.0f.xxx;
    [unroll]
    for (uint tap = 0u; tap < REFLECTION_LOBE_TAP_COUNT; tap++)
    {
        // Centres of equal segments across the long axis, from -1 to 1.
        float position = (float(tap) + 0.5f) / float(REFLECTION_LOBE_TAP_COUNT) * 2.0f - 1.0f;
        float2 tapUv = historyUv + lobe.majorRadiusUv * position;
        sum += SampleColorPyramidLevel(colorPyramidHandles, linearSampler, tapUv, lowLevel, highLevel, levelBlend);
    }

    return max(sum / float(REFLECTION_LOBE_TAP_COUNT), 0.0f.xxx);
}
