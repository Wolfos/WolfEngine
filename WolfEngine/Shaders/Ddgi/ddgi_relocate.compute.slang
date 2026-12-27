import "../Common/common_bindless.slang";
import "ddgi_common.slang";

RWStructuredBuffer<float4> g_FirstProbeRelocationDiagnostic : register(u2);

static const float DDGI_RELOCATION_MIN_TOLERANCE = 0.001f;
/// How far a probe's open rays must agree on a direction for it to be on a wall's surface rather than inside one. The
/// mean of a full hemisphere of directions has length 0.5. Mirrored by DdgiUtilities.RelocationOpenSideThreshold.
static const float DDGI_RELOCATION_OPEN_SIDE_THRESHOLD = 0.4f;
/// The smallest step away from a surface worth taking, as a share of the clearance. Every move restarts the probe's
/// visibility, and the few rays never agree exactly on where the middle of a gap is. Mirrored by
/// DdgiUtilities.RelocationMinimumStep.
static const float DDGI_RELOCATION_MIN_STEP = 0.1f;

float DdgiRelocationTolerance(float keepDistance)
{
    // Probe state is RGBA16F. Ignore corrections smaller than its worst-case
    // quantization step over the configured relocation range.
    return max(
        DDGI_RELOCATION_MIN_TOLERANCE,
        max(probeMaxRelocationDistance, keepDistance) / 1024.0f);
}

float3 DdgiClampProbeOffsetRadial(float3 offset)
{
    float maxOffset = max(probeMaxRelocationDistance, 0.0f);
    float offsetLength = length(offset);
    return offsetLength > maxOffset && offsetLength > 0.0f
        ? offset * (maxOffset / offsetLength)
        : offset;
}

void DdgiWriteRelocationDiagnostic(
    uint probeIndex,
    uint physicalProbeIndex,
    uint2 statePixel,
    float3 previousOffset,
    uint sourceStatus,
    float3 closestBackfaceDirection,
    float closestBackfaceDistance,
    float3 closestFrontfaceDirection,
    float closestFrontfaceDistance,
    uint backfaceHitCount,
    float3 targetOffset,
    uint decision,
    float3 resultOffset,
    uint resultStatus,
    bool enabled)
{
    if (debugFirstProbeRelocationReadback == 0u ||
        probeIndex != debugProbeRelocationReadbackIndex)
    {
        return;
    }

    uint record = min(relocationIteration, DDGI_RELOCATION_ITERATION_COUNT - 1u) * 9u;
    g_FirstProbeRelocationDiagnostic[record + 0u] = float4(previousOffset, float(probeIndex));
    g_FirstProbeRelocationDiagnostic[record + 1u] = float4(DdgiProbePosition(probeIndex), float(physicalProbeIndex));
    g_FirstProbeRelocationDiagnostic[record + 2u] = float4(closestBackfaceDirection, closestBackfaceDistance);
    g_FirstProbeRelocationDiagnostic[record + 3u] = float4(closestFrontfaceDirection, closestFrontfaceDistance);
    g_FirstProbeRelocationDiagnostic[record + 4u] = float4(targetOffset, float(decision));
    g_FirstProbeRelocationDiagnostic[record + 5u] = float4(resultOffset, float(frameIndex));
    g_FirstProbeRelocationDiagnostic[record + 6u] = float4(
        DdgiProbePosition(probeIndex) + previousOffset,
        float(sourceStatus));
    g_FirstProbeRelocationDiagnostic[record + 7u] = float4(
        float(statePixel.x),
        float(statePixel.y),
        enabled ? 1.0f : 0.0f,
        float(resultStatus));
    g_FirstProbeRelocationDiagnostic[record + 8u] = float4(
        float(backfaceHitCount),
        float(sourceStatus),
        float(relocationIteration),
        0.0f);
}

/// How far the probe can see within 45 degrees of a direction: the shortest relocation ray there.
float DdgiClearDistance(Texture2D<float4> traceVisibilityTex, uint probeIndex, float3 direction)
{
    float clearDistance = maxRayDistance;
    for (uint rayIndex = 0u; rayIndex < DDGI_RELOCATION_RAY_COUNT; rayIndex++)
    {
        if (dot(DdgiRelocationRayDirection(rayIndex), direction) < 0.707f)
        {
            continue;
        }

        uint2 samplePixel = DdgiRaySamplePixel(probeIndex, rayIndex, visibilityTileInteriorSize);
        float4 sampleValue = traceVisibilityTex.Load(int3(samplePixel, 0));
        if (sampleValue.z >= 0.5f)
        {
            clearDistance = min(clearDistance, max(sampleValue.x, 0.0f));
        }
    }
    return clearDistance;
}

[numthreads(8, 8, 1)]
void DdgiRelocationSolveCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 statePixel = dispatchThreadId.xy;
    if (statePixel.x >= atlasColumns || statePixel.y >= atlasRows)
    {
        return;
    }

    uint physicalProbeIndex = statePixel.y * atlasColumns + statePixel.x;
    RWTexture2D<float4> stateWriteTex = GetRWTexture(probeStateWriteHandle);
    RWTexture2D<float4> decisionWriteTex = GetRWTexture(probeRelocationDecisionHandle);
    if (physicalProbeIndex >= probeCount)
    {
        stateWriteTex[statePixel] = float4(0.0f.xxx, float(DDGI_PROBE_STATE_DISABLED));
        decisionWriteTex[statePixel] = 0.0f.xxxx;
        return;
    }

    uint probeIndex = DdgiLogicalProbeIndexFromPhysical(physicalProbeIndex);
    bool sourceAvailable = DdgiProbeHasHistory(probeIndex);
    float4 sourceState = sourceAvailable
        ? DdgiLoadProbeState(probeRelocationStateReadHandle, probeIndex)
        : float4(0.0f.xxx, float(DDGI_PROBE_STATE_STABLE));
    float3 previousOffset = probeRelocationEnabled != 0u
        ? DdgiClampProbeOffsetRadial(sourceState.xyz)
        : 0.0f.xxx;
    uint sourceStatus = sourceAvailable
        ? DdgiDecodeProbeState(sourceState.w)
        : DDGI_PROBE_STATE_STABLE;
    bool enabled = DdgiIsProbeEnabled(probeIndex);

    if (!enabled)
    {
        stateWriteTex[statePixel] = float4(0.0f.xxx, float(DDGI_PROBE_STATE_DISABLED));
        decisionWriteTex[statePixel] = 0.0f.xxxx;
        DdgiWriteRelocationDiagnostic(
            probeIndex, physicalProbeIndex, statePixel, previousOffset, sourceStatus,
            0.0f.xxx, maxRayDistance, 0.0f.xxx, maxRayDistance, 0u,
            0.0f.xxx, 0u, 0.0f.xxx, DDGI_PROBE_STATE_DISABLED, false);
        return;
    }

    if (probeRelocationEnabled == 0u)
    {
        stateWriteTex[statePixel] = float4(0.0f.xxx, float(DDGI_PROBE_STATE_STABLE));
        decisionWriteTex[statePixel] = float4(0.0f, 0.0f, 1.0f, 1.0f);
        DdgiWriteRelocationDiagnostic(
            probeIndex, physicalProbeIndex, statePixel, previousOffset, sourceStatus,
            0.0f.xxx, maxRayDistance, 0.0f.xxx, maxRayDistance, 0u,
            0.0f.xxx, 0u, 0.0f.xxx, DDGI_PROBE_STATE_STABLE, true);
        return;
    }

    if (!DdgiIsProbeRelocationActive(probeIndex))
    {
        stateWriteTex[statePixel] = float4(previousOffset, float(sourceStatus));
        decisionWriteTex[statePixel] = float4(0.0f, 0.0f, 1.0f, 1.0f);
        DdgiWriteRelocationDiagnostic(
            probeIndex, physicalProbeIndex, statePixel, previousOffset, sourceStatus,
            0.0f.xxx, maxRayDistance, 0.0f.xxx, maxRayDistance, 0u,
            previousOffset, 0u, previousOffset, sourceStatus, true);
        return;
    }

    Texture2D<float4> traceVisibilityTex = GetTexture(traceVisibilityReadHandle);
    uint backfaceHitCount = 0u;
    float closestBackfaceDistance = maxRayDistance;
    float3 closestBackfaceDirection = 0.0f.xxx;
    float closestFrontfaceDistance = maxRayDistance;
    float3 closestFrontfaceDirection = 0.0f.xxx;
    float3 openDirectionSum = 0.0f.xxx;

    [unroll]
    for (uint rayIndex = 0u; rayIndex < DDGI_RELOCATION_RAY_COUNT; rayIndex++)
    {
        uint2 samplePixel = DdgiRaySamplePixel(probeIndex, rayIndex, visibilityTileInteriorSize);
        float4 sampleValue = traceVisibilityTex.Load(int3(samplePixel, 0));
        bool hit = sampleValue.z >= 0.5f;
        bool backface = hit && sampleValue.w >= 0.5f;
        float distance = hit ? max(sampleValue.x, 0.0f) : maxRayDistance;
        float3 direction = DdgiRelocationRayDirection(rayIndex);
        if (backface)
        {
            backfaceHitCount++;
            if (distance < closestBackfaceDistance)
            {
                closestBackfaceDistance = distance;
                closestBackfaceDirection = direction;
            }
        }
        else
        {
            if (distance < closestFrontfaceDistance)
            {
                closestFrontfaceDistance = distance;
                closestFrontfaceDirection = direction;
            }
            openDirectionSum += direction;
        }
    }

    float keepDistance = max(probeMinFrontfaceDistance, 0.0f);
    float relocationTolerance = DdgiRelocationTolerance(keepDistance);
    float backfaceFraction = float(backfaceHitCount) / float(DDGI_RELOCATION_RAY_COUNT);
    bool insideGeometry = backfaceFraction > saturate(probeBackfaceThreshold);
    float3 correction = 0.0f.xxx;
    uint decision = 0u;
    bool hasCandidate = false;

    if (insideGeometry)
    {
        // Leave through the closest wall. A probe lying on a wall's surface sees out over half its rays and the far
        // side of the wall over the other half; stepping off the surface is then the shorter way out.
        correction = closestBackfaceDirection * (closestBackfaceDistance + keepDistance * 0.5f);
        float openDirectionLength = length(openDirectionSum);
        float openRayCount = float(DDGI_RELOCATION_RAY_COUNT - backfaceHitCount);
        if (openDirectionLength > openRayCount * DDGI_RELOCATION_OPEN_SIDE_THRESHOLD &&
            keepDistance < length(correction))
        {
            correction = openDirectionSum / openDirectionLength * keepDistance;
        }
        decision = 1u;
        hasCandidate = true;
    }
    else if (closestFrontfaceDistance + relocationTolerance < keepDistance)
    {
        // Back away from the closest surface, but no further than the middle of the gap to whatever is behind the probe.
        // Past the middle the other surface is the closer one, and the probe would move back on its next update.
        float3 awayDirection = -closestFrontfaceDirection;
        float clearDistance = DdgiClearDistance(traceVisibilityTex, probeIndex, awayDirection);
        float distanceToMiddle = (clearDistance - closestFrontfaceDistance) * 0.5f;
        float step = min(keepDistance - closestFrontfaceDistance, distanceToMiddle);
        if (step > keepDistance * DDGI_RELOCATION_MIN_STEP)
        {
            correction = awayDirection * step;
            decision = 2u;
            hasCandidate = true;
        }
    }
    // Once clear, keep the offset. Sparse rays at the relocated origin cannot
    // prove the lattice position is clear; returning toward it recreates the
    // same penetration and produces a perpetual relocate/return limit cycle.

    float acceptanceRadius = min(
        max(probeMaxRelocationDistance, 0.0f),
        max(probeSpacing, 0.001f) * 0.45f);
    float3 targetOffset = previousOffset + correction;
    bool accepted = hasCandidate &&
        dot(targetOffset, targetOffset) < acceptanceRadius * acceptanceRadius;
    if (accepted == false)
    {
        targetOffset = previousOffset;
    }

    // A probe that found a way out is judged by its next trace, from where it now stands.
    uint resultStatus = insideGeometry && accepted == false
        ? DDGI_PROBE_STATE_INSIDE_GEOMETRY
        : DDGI_PROBE_STATE_STABLE;
    stateWriteTex[statePixel] = float4(targetOffset, float(resultStatus));
    float3 decisionColor =
        decision == 1u ? float3(1.0f, 0.0f, 0.0f) :
        decision == 2u ? float3(0.0f, 1.0f, 0.0f) :
        decision == 3u ? float3(0.0f, 0.5f, 1.0f) :
        float3(0.0f, 0.0f, 1.0f);
    decisionWriteTex[statePixel] = float4(decisionColor, 1.0f);
    DdgiWriteRelocationDiagnostic(
        probeIndex, physicalProbeIndex, statePixel, previousOffset, sourceStatus,
        closestBackfaceDirection, closestBackfaceDistance,
        closestFrontfaceDirection, closestFrontfaceDistance, backfaceHitCount,
        targetOffset, decision, targetOffset, resultStatus, true);
}
