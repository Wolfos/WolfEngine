static const float DDGI_VISIBILITY_VARIANCE_FLOOR = 0.000001f;

/// Probe spacings that visibility distances cover. The farthest a receiver can be from a probe that lights it is the
/// diagonal of a grid cell plus the probe's relocation and the receiver's bias, so nothing beyond this can change the
/// visibility test.
static const float DDGI_VISIBILITY_RANGE_IN_SPACINGS = 2.6f;

/// The distance that normalizes the visibility moments, and the length of the rays that measure them. A direction that
/// grazes the edge of a wall averages the wall's distance with whatever is behind it. Clamping that background to just
/// past the receivers keeps the variance of such a mix small; with sky many meters away in the average, the variance is
/// so large that the Chebyshev test passes light straight through the wall.
float DdgiVisibilityRange(float probeSpacing)
{
    return max(probeSpacing, 0.001f) * DDGI_VISIBILITY_RANGE_IN_SPACINGS;
}

float2 DdgiBlendVisibilityMoments(float2 allMoments, float2 hitMoments, float hitCoverage)
{
    // A thin wall and a sky miss form two depth populations. Blending their raw
    // moments introduces a large between-population variance, which makes the
    // Chebyshev visibility test accept light from probes across the wall. Blend
    // the means and within-population variances instead.
    float blend = smoothstep(0.15f, 0.5f, saturate(hitCoverage));
    float allVariance = max(allMoments.y - allMoments.x * allMoments.x, 0.0f);
    float hitVariance = max(hitMoments.y - hitMoments.x * hitMoments.x, 0.0f);
    float meanDistance = lerp(allMoments.x, hitMoments.x, blend);
    float variance = lerp(allVariance, hitVariance, blend);
    return float2(meanDistance, meanDistance * meanDistance + variance);
}

float DdgiEvaluateVisibility(float meanDistance, float meanDistanceSquared, float receiverDistance)
{
    if (receiverDistance <= meanDistance)
    {
        return 1.0f;
    }

    float variance = max(meanDistanceSquared - meanDistance * meanDistance, DDGI_VISIBILITY_VARIANCE_FLOOR);
    float distanceDelta = receiverDistance - meanDistance;
    float chebyshevVisibility = variance / (variance + distanceDelta * distanceDelta);
    return saturate(chebyshevVisibility * chebyshevVisibility * chebyshevVisibility);
}

/// Below this a probe's weight falls off with its cube, so a probe that is almost rejected is rejected in effect.
static const float DDGI_WEIGHT_CRUSH_THRESHOLD = 0.2f;

/// The least total weight that still normalizes safely. Deep in a corner every probe can be nearly rejected; the one
/// that is least so then lights the corner, which is right, where a higher limit would leave a black hole.
static const float DDGI_MIN_WEIGHT_SUM = 1e-20f;

/// How much a probe says about a surface point: whether it stands in front of the surface and whether it sees it.
/// Multiplied by the trilinear weight to blend the probes around the point.
///
/// Probes outside a building are easily a thousand times brighter than a room inside it, so the small weights the two
/// tests leave them still add up to a visible glow along walls and corners. Crushing small weights removes that and
/// leaves the probes that do see the surface alone.
float DdgiProbeWeight(
    float3 surfacePosition,
    float3 surfaceNormal,
    float3 probePosition,
    float2 visibilityMoments,
    float normalizedDistance)
{
    // Measured from the surface itself: from the biased point, a probe closer to the wall than the bias would count as
    // behind it, and leave a dark dot on the wall.
    float3 surfaceToProbe = probePosition - surfacePosition;
    float cosine = dot(surfaceNormal, surfaceToProbe) * rcp(max(length(surfaceToProbe), 1e-4f));

    // A wrapped cosine keeps nearby tangent probes available while strongly rejecting probes on the back side.
    float wrappedCosine = saturate(cosine * 0.5f + 0.5f);
    float visibility = DdgiEvaluateVisibility(visibilityMoments.x, visibilityMoments.y, normalizedDistance);
    float weight = max(wrappedCosine * wrappedCosine * visibility, 1e-6f);
    if (weight < DDGI_WEIGHT_CRUSH_THRESHOLD)
    {
        weight *= weight * weight / (DDGI_WEIGHT_CRUSH_THRESHOLD * DDGI_WEIGHT_CRUSH_THRESHOLD);
    }
    return weight;
}
