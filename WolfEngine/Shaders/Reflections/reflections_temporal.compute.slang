import "../Common/common.slang";
import "../Common/common_bindless.slang";
import "../Common/common_lighting.slang";
import "reflections_common.slang";

// Temporal accumulation of resolved stochastic reflections, at full resolution.
//
// A reflection does not move with the surface that shows it: on a floor, the reflected pillar slides as the
// camera moves while the tiles stay put. Reprojecting through the surface's motion vector smears glossy
// reflections, so each pixel considers two histories:
//
//   surface  last frame's value where the surface was, through the motion vector. Validated against last
//            frame's depth and normal; if the surface was not visible, the pixel starts over.
//   virtual  last frame's value where the reflected image was. The image of a point hit-distance away in a
//            mirror sits that far behind the surface along the view ray, so that point is reprojected with
//            last frame's camera. Exact for planar mirrors, approximate for curved or rough ones.
//
// The one closer to this frame's 3x3 neighbourhood wins, which picks the virtual history on glossy surfaces
// and the surface history on rough ones without a roughness threshold. The winner is clamped to the
// neighbourhood's colour range in YCoCg, which bounds ghosting when neither history fits, then blended in
// with a history length that grows with roughness: glossy lobes are nearly noise-free and need to respond
// quickly, rough ones need many frames to average out.
//
// The neighbourhood is this frame's noisy resolve, so a clamp as tight as a fresh pixel needs would drag
// converged history around with the noise and it would never settle. The clamp widens as history builds
// up: tight right after a disocclusion, loose once the pixel has averaged many frames.
//
// Luminance moments accumulate alongside the colour, and their variance goes out in alpha for the a-trous
// filter that follows to steer by. A pixel with too little history for its moments to mean anything takes
// its neighbourhood's variance instead.

cbuffer BindlessHandles : register(b0)
{
    uint depthHandle;
    uint normalHandle;
    uint materialHandle;
    uint velocityHandle;
    uint resolvedHandle;
    uint colorHistoryReadHandle;
    uint momentsHistoryReadHandle;
    uint guideHistoryReadHandle;
    uint outputHandle;
    uint colorHistoryWriteHandle;
    uint momentsHistoryWriteHandle;
    uint guideHistoryWriteHandle;
};

cbuffer CameraParams : register(b1)
{
    CameraParams camera;
};

cbuffer TemporalSettings : register(b2)
{
    row_major float4x4 previousViewProjection;
    float previousCameraOriginX;
    float previousCameraOriginY;
    float previousCameraOriginZ;
    uint historyValid;
    uint fullResolutionX;
    uint fullResolutionY;
    float projZBias;
    float projZScale;
    float maxRoughness;
    float temporalPadding0;
    float temporalPadding1;
    float temporalPadding2;
};

static const float GUIDE_NORMAL_STEPS = 4095.0f;
static const float SURFACE_DEPTH_TOLERANCE = 0.03f;
static const float SURFACE_MIN_NORMAL_DOT = 0.8f;

/// The virtual history may land on a different part of the same reflector, so its depth test is looser;
/// it only has to keep the history from jumping onto another object.
static const float VIRTUAL_DEPTH_TOLERANCE = 0.15f;
static const float VIRTUAL_MIN_NORMAL_DOT = 0.9f;

/// Neighbourhood clamp width in standard deviations, for a fresh pixel and for one with a full history.
static const float CLAMP_SIGMA_FRESH = 1.25f;
static const float CLAMP_SIGMA_CONVERGED = 3.0f;
static const float CLAMP_WIDENING_FRAMES = 16.0f;

/// History length below which the moments' variance is replaced by the neighbourhood's.
static const float SPATIAL_VARIANCE_FRAMES = 4.0f;
static const float MIN_HISTORY_LENGTH = 6.0f;
static const float MAX_HISTORY_LENGTH = 32.0f;

float LinearViewDepth(float deviceDepth)
{
    float denominator = deviceDepth - projZBias;
    if (abs(denominator) < 1e-12f)
    {
        denominator = denominator < 0.0f ? -1e-12f : 1e-12f;
    }
    return abs(projZScale / denominator);
}

float3 ReconstructCameraRelativePosition(float2 uv, float depth)
{
    float4 clip = float4(uv.x * 2.0f - 1.0f, -(uv.y * 2.0f - 1.0f), depth, 1.0f);
    float4 positionH = mul(clip, camera.invViewProjection);
    return positionH.xyz / positionH.w;
}

/// Packs a normal as the DDGI final gather's guide does: octahedral, 12 bits per axis, as an integer a
/// 32-bit float holds exactly.
float PackGuideNormal(float3 normal)
{
    uint2 quantised = uint2(round(saturate(ReflectionOctEncode(normal) * 0.5f + 0.5f) * GUIDE_NORMAL_STEPS));
    return float(quantised.x | (quantised.y << 12u));
}

float3 UnpackGuideNormal(float packed)
{
    uint bits = uint(packed);
    float2 quantised = float2(float(bits & 0xFFFu), float(bits >> 12u));
    return ReflectionOctDecode(quantised / GUIDE_NORMAL_STEPS * 2.0f - 1.0f);
}

float3 RgbToYCoCg(float3 rgb)
{
    return float3(
        0.25f * rgb.r + 0.5f * rgb.g + 0.25f * rgb.b,
        0.5f * rgb.r - 0.5f * rgb.b,
        -0.25f * rgb.r + 0.5f * rgb.g - 0.25f * rgb.b);
}

float3 YCoCgToRgb(float3 yCoCg)
{
    float temporary = yCoCg.x - yCoCg.z;
    return float3(temporary + yCoCg.y, yCoCg.x + yCoCg.z, temporary - yCoCg.y);
}

bool IsFiniteColor(float4 value)
{
    return all(value == value) && all(abs(value) < 65504.0f);
}

float Luminance(float3 color)
{
    return dot(color, float3(0.2126f, 0.7152f, 0.0722f));
}

struct HistorySample
{
    float3 color;
    float2 moments;
    float frames;
    bool found;
};

/// Last frame's accumulated value at a continuous pixel position, from the 2x2 bilinear footprint. Each tap
/// must have seen a surface at the expected depth facing the same way; a rejected tap's weight goes to the
/// others.
HistorySample SampleHistory(float2 previousPosition, float expectedDepth, float depthTolerance, float minNormalDot, float3 normal)
{
    HistorySample history;
    history.color = 0.0f.xxx;
    history.moments = 0.0f.xx;
    history.frames = 0.0f;
    history.found = false;

    int2 fullSize = int2(fullResolutionX, fullResolutionY);
    float2 tapPosition = previousPosition - 0.5f;
    int2 baseTap = int2(floor(tapPosition));
    float2 fraction = tapPosition - float2(baseTap);
    Texture2D<float4> colorHistory = GetTexture(colorHistoryReadHandle);
    Texture2D<float4> momentsHistory = GetTexture(momentsHistoryReadHandle);
    Texture2D<float4> guideHistory = GetTexture(guideHistoryReadHandle);
    float4 colorSum = 0.0f.xxxx;
    float2 momentsSum = 0.0f.xx;
    float weightSum = 0.0f;

    [unroll]
    for (int tapIndex = 0; tapIndex < 4; tapIndex++)
    {
        int2 tapOffset = int2(tapIndex & 1, tapIndex >> 1);
        int2 tap = baseTap + tapOffset;
        if (any(tap < 0) || any(tap >= fullSize))
        {
            continue;
        }

        float2 guide = guideHistory.Load(int3(tap, 0)).rg;
        if (guide.x <= 0.0f || abs(guide.x - expectedDepth) > expectedDepth * depthTolerance)
        {
            continue;
        }

        if (dot(UnpackGuideNormal(guide.y), normal) < minNormalDot)
        {
            continue;
        }

        float4 tapColor = colorHistory.Load(int3(tap, 0));
        if (IsFiniteColor(tapColor) == false || tapColor.a <= 0.0f)
        {
            continue;
        }

        float2 bilinear = lerp(1.0f.xx - fraction, fraction, float2(tapOffset));
        float weight = bilinear.x * bilinear.y;
        colorSum += tapColor * weight;
        momentsSum += momentsHistory.Load(int3(tap, 0)).rg * weight;
        weightSum += weight;
    }

    if (weightSum > 1e-4f)
    {
        history.color = colorSum.rgb / weightSum;
        history.moments = momentsSum / weightSum;
        history.frames = colorSum.a / weightSum;
        history.found = true;
    }

    return history;
}

/// Where the reflected image of this pixel was last frame, as a continuous pixel position.
bool ProjectVirtualPoint(float3 cameraRelativePosition, float hitDistance, out float2 previousPosition)
{
    previousPosition = 0.0f.xx;
    float3 viewRay = normalize(cameraRelativePosition);
    float3 virtualPoint = cameraRelativePosition + viewRay * hitDistance;
    float3 previousCameraOrigin = float3(previousCameraOriginX, previousCameraOriginY, previousCameraOriginZ);
    float3 previousRelative = virtualPoint + camera.cameraOrigin - previousCameraOrigin;
    float4 clip = mul(float4(previousRelative, 1.0f), previousViewProjection);
    if (clip.w <= 1e-5f)
    {
        return false;
    }

    float2 ndc = clip.xy / clip.w;
    previousPosition = float2(ndc.x * 0.5f + 0.5f, -ndc.y * 0.5f + 0.5f) * float2(fullResolutionX, fullResolutionY);
    return true;
}

[numthreads(8, 8, 1)]
void ReflectionsTemporalCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 fullSize = uint2(fullResolutionX, fullResolutionY);
    uint2 pixel = dispatchThreadId.xy;
    if (any(pixel >= fullSize))
    {
        return;
    }

    RWTexture2D<float4> output = GetRWTexture(outputHandle);
    RWTexture2D<float4> colorHistoryWrite = GetRWTexture(colorHistoryWriteHandle);
    RWTexture2D<float4> momentsHistoryWrite = GetRWTexture(momentsHistoryWriteHandle);
    RWTexture2D<float4> guideHistoryWrite = GetRWTexture(guideHistoryWriteHandle);

    // Negative alpha tells the filter there is no reflection here.
    float4 noReflection = float4(0.0f, 0.0f, 0.0f, -1.0f);
    float deviceDepth = GetTexture(depthHandle).Load(int3(pixel, 0)).r;
    if (IsBackgroundDepth(deviceDepth))
    {
        output[pixel] = noReflection;
        colorHistoryWrite[pixel] = 0.0f.xxxx;
        momentsHistoryWrite[pixel] = 0.0f.xxxx;
        guideHistoryWrite[pixel] = 0.0f.xxxx;
        return;
    }

    float viewDepth = LinearViewDepth(deviceDepth);
    float3 normal = DecodeNormal(GetTexture(normalHandle).Load(int3(pixel, 0)).xyz);
    guideHistoryWrite[pixel] = float4(viewDepth, PackGuideNormal(normal), 0.0f, 0.0f);

    Texture2D<float4> resolved = GetTexture(resolvedHandle);
    float4 current = resolved.Load(int3(pixel, 0));
    float roughness = GetTexture(materialHandle).Load(int3(pixel, 0)).g;
    float roughnessFade = ReflectionRoughnessFade(roughness, maxRoughness);
    if (current.a <= 0.0f || roughnessFade <= 0.0f || IsFiniteColor(current) == false)
    {
        // No reflection this frame: hand the pixel to the probe and sky fallback and start over next time.
        output[pixel] = noReflection;
        colorHistoryWrite[pixel] = 0.0f.xxxx;
        momentsHistoryWrite[pixel] = 0.0f.xxxx;
        return;
    }

    // This frame's neighbourhood, for choosing between histories and clamping the winner.
    float3 mean = 0.0f.xxx;
    float3 meanSquares = 0.0f.xxx;
    float neighbourCount = 0.0f;
    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            int2 neighbour = clamp(int2(pixel) + int2(x, y), int2(0, 0), int2(fullSize) - 1);
            float4 neighbourValue = resolved.Load(int3(neighbour, 0));
            if (neighbourValue.a <= 0.0f || IsFiniteColor(neighbourValue) == false)
            {
                continue;
            }

            float3 yCoCg = RgbToYCoCg(neighbourValue.rgb);
            mean += yCoCg;
            meanSquares += yCoCg * yCoCg;
            neighbourCount += 1.0f;
        }
    }
    mean /= neighbourCount;
    float3 deviation = sqrt(max(meanSquares / neighbourCount - mean * mean, 0.0f.xxx));

    float3 currentYCoCg = RgbToYCoCg(current.rgb);
    float currentLuminance = Luminance(current.rgb);
    float3 accumulated = current.rgb;
    float2 moments = float2(currentLuminance, currentLuminance * currentLuminance);
    float historyLength = 0.0f;
    float4 velocity = GetTexture(velocityHandle).Load(int3(pixel, 0));
    if (historyValid != 0u && velocity.w > 0.0f)
    {
        float expectedDepth = velocity.z;
        HistorySample surfaceHistory = SampleHistory(
            float2(pixel) + 0.5f + velocity.xy,
            expectedDepth,
            SURFACE_DEPTH_TOLERANCE,
            SURFACE_MIN_NORMAL_DOT,
            normal);

        // Only a surface that was visible last frame has a reflection history at all; a disocclusion
        // starts over even if the reflected image happens to project onto something.
        if (surfaceHistory.found)
        {
            HistorySample chosen = surfaceHistory;
            float2 uv = (float2(pixel) + 0.5f) / float2(fullSize);
            float3 position = ReconstructCameraRelativePosition(uv, deviceDepth);
            float2 virtualPosition;
            if (ProjectVirtualPoint(position, current.a, virtualPosition))
            {
                HistorySample virtualHistory = SampleHistory(
                    virtualPosition,
                    expectedDepth,
                    VIRTUAL_DEPTH_TOLERANCE,
                    VIRTUAL_MIN_NORMAL_DOT,
                    normal);
                if (virtualHistory.found)
                {
                    float3 scale = rcp(max(deviation, 1e-4f.xxx));
                    float surfaceDistance = length((RgbToYCoCg(surfaceHistory.color) - mean) * scale);
                    float virtualDistance = length((RgbToYCoCg(virtualHistory.color) - mean) * scale);
                    if (virtualDistance < surfaceDistance)
                    {
                        chosen = virtualHistory;
                    }
                }
            }

            float clampSigma = lerp(
                CLAMP_SIGMA_FRESH,
                CLAMP_SIGMA_CONVERGED,
                saturate((chosen.frames - 1.0f) / CLAMP_WIDENING_FRAMES));
            float3 clampedYCoCg = clamp(
                RgbToYCoCg(chosen.color),
                mean - deviation * clampSigma,
                mean + deviation * clampSigma);
            float maxLength = lerp(MIN_HISTORY_LENGTH, MAX_HISTORY_LENGTH, saturate(roughness * 2.0f));
            historyLength = min(chosen.frames + 1.0f, maxLength);
            float blend = 1.0f / historyLength;
            accumulated = max(YCoCgToRgb(lerp(clampedYCoCg, currentYCoCg, blend)), 0.0f.xxx);
            moments = lerp(chosen.moments, moments, blend);
        }
    }

    historyLength = max(historyLength, 1.0f);
    float variance = historyLength < SPATIAL_VARIANCE_FRAMES
        ? deviation.x * deviation.x
        : max(moments.y - moments.x * moments.x, 0.0f);
    output[pixel] = float4(accumulated, variance);
    colorHistoryWrite[pixel] = float4(accumulated, historyLength);
    momentsHistoryWrite[pixel] = float4(moments, 0.0f, 0.0f);
}
