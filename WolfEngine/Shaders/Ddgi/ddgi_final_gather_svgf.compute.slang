import "../Common/common.slang";
import "../Common/common_bindless.slang";
import "ddgi_sample.slang";

// Spatiotemporal variance-guided filtering (Schied et al., HPG 2017) of the DDGI final gather, at trace
// resolution. The signal is already demodulated: the trace stores irradiance / PI, and deferred lighting
// multiplies the albedo back in. Three entry points run in order each frame:
//
//   DdgiSvgfTemporalCS  Reprojects last frame's history through the motion vectors with a 2x2 bilinear
//                       tap set, keeps only the taps on the same surface (falling back to 3x3 for thin
//                       geometry), and blends this frame's sample in with an exponential moving average.
//                       Luminance moments accumulate the same way. A pixel without history starts from
//                       the DDGI probes instead of from its first sample.
//   DdgiSvgfVarianceCS  Turns the moments into a luminance variance, pooled over a sparse bilateral
//                       neighbourhood rather than taken from the pixel's own moments alone.
//   DdgiSvgfFilterCS    One level of the edge-avoiding a-trous wavelet transform, with depth, normal and
//                       variance-normalised luminance edge stopping, also filtering the variance. Run once
//                       per level with the step size doubling. The first level's output is the color
//                       history the next frame's temporal pass reads.
//
// The edge-stopping parameters are the paper's; it reports they work across scenes and does not expose them. The
// probe start, the pooled variance and the symmetric luminance weight are not in the paper: they are for a gather of one
// ray per pixel in rooms where a ray in a hundred, or in a thousand, brings most of the light.

cbuffer BindlessHandles : register(b0)
{
    uint depthHandle;
    uint normalHandle;
    uint velocityHandle;
    uint traceHandle;
    uint colorHistoryHandle;
    uint momentsHistoryHandle;
    uint guideHistoryHandle;
    uint integratedHandle;
    uint momentsHandle;
    uint guideHandle;
    uint sourceHandle;
    uint outputHandle;
};

cbuffer SvgfSettings : register(b1)
{
    uint framebufferSizeX;
    uint framebufferSizeY;
    uint traceSizeX;
    uint traceSizeY;
    float projZBias;
    float projZScale;
    uint historyValid;
    float colorAlpha;
    float momentsAlpha;
    uint stepSize;
};

/// What the temporal pass needs to sample the DDGI probes at a pixel. Only DdgiSvgfTemporalCS reads it.
cbuffer SvgfProbes : register(b2)
{
    row_major float4x4 invViewProjection;
    /// World-space origin of the camera-relative positions in xyz.
    float4 cameraOrigin;
    uint probeSamplerHandle;
    uint svgfProbesPad0;
    uint svgfProbesPad1;
    uint svgfProbesPad2;
    DdgiProbeSampling ddgiProbes;
};

static const float SIGMA_DEPTH = 1.0f;
static const float SIGMA_NORMAL = 128.0f;
static const float SIGMA_LUMINANCE = 4.0f;

/// Frames of samples the probes' light counts for in a pixel that has no history. More hides the noise of the first
/// samples better; fewer lets the traced light replace the probes' coarser light sooner.
static const float PROBE_START_FRAMES = 4.0f;

/// Frames a pixel must have sampled before its own moments say anything about its variance.
static const float TEMPORAL_VARIANCE_MIN_SAMPLES = 4.0f;

/// Distance in trace pixels between the 3x3 pixels the variance is pooled over.
static const int VARIANCE_POOL_STEP = 4;

/// History length is stored, not used beyond the moving-average floor, so it only needs to count past that.
static const float MAX_HISTORY_LENGTH = 64.0f;

/// Reprojection consistency: relative depth difference allowed on a surface facing the camera, widened by the
/// local depth slope, and the least normal agreement between a history tap and this frame's surface.
static const float REPROJECTION_DEPTH_TOLERANCE = 0.02f;
static const float REPROJECTION_MIN_NORMAL_DOT = 0.8f;

/// Depth edge stopping divides by the expected depth change along the offset; this floor, relative to the
/// pixel's depth, keeps surfaces facing the camera (zero slope) from rejecting their own depth noise.
static const float DEPTH_EPSILON_RELATIVE = 1.0e-3f;
static const float LUMINANCE_EPSILON = 1.0e-10f;

uint2 TraceSize()
{
    return uint2(traceSizeX, traceSizeY);
}

/// The full-resolution pixel a trace pixel samples. Must match the trace pass.
uint2 RepresentativePixel(uint2 tracePixel)
{
    uint2 fullSize = uint2(framebufferSizeX, framebufferSizeY);
    float2 fullPixelPosition = (float2(tracePixel) + 0.5f) * float2(fullSize) / float2(TraceSize());
    return min(uint2(fullPixelPosition), fullSize - 1u);
}

/// Positive view-space distance along the camera axis. projZBias and projZScale are the projection's M33 and M43.
float LinearDepth(float deviceDepth)
{
    float denominator = deviceDepth - projZBias;
    if (abs(denominator) < 1e-12f)
    {
        denominator = denominator < 0.0f ? -1e-12f : 1e-12f;
    }
    return abs(projZScale / denominator);
}

float3 DecodeGBufferNormal(float3 encoded)
{
    float3 normal = encoded * 2.0f - 1.0f;
    float lengthSquared = dot(normal, normal);
    return lengthSquared > 1e-8f ? normal * rsqrt(lengthSquared) : float3(0.0f, 1.0f, 0.0f);
}

/// False for NaN or infinity in any channel. Tests the exponent bits because fast-math compilation may fold
/// isfinite to true. One bad value would otherwise spread through every filter level and live on in history.
bool IsFinite(float4 value)
{
    uint4 exponent = asuint(value) & 0x7F800000u;
    return all(exponent != 0x7F800000u.xxxx);
}

float Luminance(float3 color)
{
    return dot(color, float3(0.2126f, 0.7152f, 0.0722f));
}

float2 OctEncode(float3 n)
{
    n /= abs(n.x) + abs(n.y) + abs(n.z);
    float2 encoded = n.xy;
    if (n.z < 0.0f)
    {
        float2 signs = float2(n.x >= 0.0f ? 1.0f : -1.0f, n.y >= 0.0f ? 1.0f : -1.0f);
        encoded = (1.0f - abs(n.yx)) * signs;
    }
    return encoded;
}

float3 OctDecode(float2 encoded)
{
    float3 n = float3(encoded, 1.0f - abs(encoded.x) - abs(encoded.y));
    float t = saturate(-n.z);
    n.x += n.x >= 0.0f ? -t : t;
    n.y += n.y >= 0.0f ? -t : t;
    return normalize(n);
}

/// Quantisation of each octahedral normal axis in the guide texture.
static const float GUIDE_NORMAL_STEPS = 4095.0f;

/// Packs a normal into the guide texture's second channel: octahedral-encoded, 12 bits per axis, as an integer
/// below 2^24. A 32-bit float holds every such integer exactly, so the channel stays an ordinary finite float
/// rather than a bit pattern that a float format could flush or canonicalise.
float PackGuideNormal(float3 normal)
{
    uint2 quantised = uint2(round(saturate(OctEncode(normal) * 0.5f + 0.5f) * GUIDE_NORMAL_STEPS));
    return float(quantised.x | (quantised.y << 12u));
}

float3 UnpackGuideNormal(float packed)
{
    uint bits = uint(packed);
    float2 quantised = float2(float(bits & 0xFFFu), float(bits >> 12u));
    return OctDecode(quantised / GUIDE_NORMAL_STEPS * 2.0f - 1.0f);
}

bool InsideTrace(int2 pixel)
{
    return all(pixel >= 0) && all(pixel < int2(TraceSize()));
}

/// Screen-space gradient of linear depth, per trace pixel. Of the forward and backward differences along each
/// axis the smaller one is taken, so a pixel on a silhouette measures its own surface, not the jump to the next.
/// Sky neighbours, which store zero depth, are skipped.
float2 DepthGradient(Texture2D<float4> guide, int2 pixel, float depth)
{
    float2 gradient = 0.0f.xx;
    [unroll]
    for (int axis = 0; axis < 2; axis++)
    {
        int2 offset = axis == 0 ? int2(1, 0) : int2(0, 1);
        float best = 1e30f;
        [unroll]
        for (int side = -1; side <= 1; side += 2)
        {
            int2 neighbour = pixel + offset * side;
            if (InsideTrace(neighbour) == false)
            {
                continue;
            }

            float neighbourDepth = guide.Load(int3(neighbour, 0)).r;
            if (neighbourDepth <= 0.0f)
            {
                continue;
            }

            float difference = abs(neighbourDepth - depth);
            best = min(best, difference);
        }
        gradient[axis] = best < 1e30f ? best : 0.0f;
    }
    return gradient;
}

/// Exponent of the depth edge-stopping weight (paper eq. 3): deviation from the plane the local depth gradient
/// predicts, in units of that predicted change.
float DepthWeightExponent(float centerDepth, float2 centerGradient, float sampleDepth, float2 offset)
{
    float expected = abs(dot(centerGradient, offset));
    return abs(centerDepth - sampleDepth) / (SIGMA_DEPTH * expected + centerDepth * DEPTH_EPSILON_RELATIVE);
}

float NormalWeight(float3 centerNormal, float3 sampleNormal)
{
    return pow(saturate(dot(centerNormal, sampleNormal)), SIGMA_NORMAL);
}

/// Irradiance / PI at a pixel from the DDGI probes, or false where the probe volume does not fully cover it. Fades to
/// black where the probes cannot see the pixel, as the gather does at the surfaces its rays hit.
bool TrySampleProbes(uint2 pixel, float deviceDepth, float3 normal, out float3 irradiance)
{
    irradiance = 0.0f.xxx;
    if (ddgiProbes.enabled == 0u)
    {
        return false;
    }

    float2 uv = (float2(pixel) + 0.5f) / float2(framebufferSizeX, framebufferSizeY);
    float4 clip = float4(uv.x * 2.0f - 1.0f, 1.0f - uv.y * 2.0f, deviceDepth, 1.0f);
    float4 positionH = mul(clip, invViewProjection);
    float3 worldPosition = positionH.xyz / positionH.w + cameraOrigin.xyz;

    DdgiSampleParams params = DdgiMakeSampleParams(ddgiProbes, probeSamplerHandle);
    float gridInfluence = DdgiGridInfluence(params, worldPosition);
    if (gridInfluence < 1.0f)
    {
        return false;
    }

    DdgiProbeDebug debug;
    DdgiShSample sample = SampleDdgiSh(params, worldPosition, normal, gridInfluence, 0u, debug);
    irradiance = EvaluateDdgiDiffuse(sample, normal) * DdgiSampleTrust(sample);
    return sample.valid != 0u && IsFinite(float4(irradiance, 0.0f));
}

[numthreads(8, 8, 1)]
void DdgiSvgfTemporalCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 tracePixel = dispatchThreadId.xy;
    if (any(tracePixel >= TraceSize()))
    {
        return;
    }

    RWTexture2D<float4> integratedOutput = GetRWTexture(integratedHandle);
    RWTexture2D<float4> momentsOutput = GetRWTexture(momentsHandle);
    RWTexture2D<float4> guideOutput = GetRWTexture(guideHandle);

    uint2 pixel = RepresentativePixel(tracePixel);
    Texture2D<float4> depthTexture = GetTexture(depthHandle);
    float deviceDepth = depthTexture.Load(int3(pixel, 0)).r;
    if (IsBackgroundDepth(deviceDepth))
    {
        integratedOutput[tracePixel] = 0.0f.xxxx;
        momentsOutput[tracePixel] = 0.0f.xxxx;
        guideOutput[tracePixel] = 0.0f.xxxx;
        return;
    }

    float depth = LinearDepth(deviceDepth);
    float3 normal = DecodeGBufferNormal(GetTexture(normalHandle).Load(int3(pixel, 0)).xyz);
    guideOutput[tracePixel] = float4(depth, PackGuideNormal(normal), 0.0f, 0.0f);

    float4 traceSample = GetTexture(traceHandle).Load(int3(tracePixel, 0));
    float3 sampleColor = IsFinite(traceSample) ? max(traceSample.rgb, 0.0f.xxx) : 0.0f.xxx;
    float sampleLuminance = Luminance(sampleColor);

    // The depth slope at this pixel, from the neighbouring trace pixels' g-buffer depth, widens the depth
    // test on surfaces seen at a grazing angle, where a one-pixel reprojection error is a large depth change.
    float slope = 0.0f;
    [unroll]
    for (int axis = 0; axis < 2; axis++)
    {
        int2 offset = axis == 0 ? int2(1, 0) : int2(0, 1);
        float best = 1e30f;
        [unroll]
        for (int side = -1; side <= 1; side += 2)
        {
            int2 neighbour = int2(tracePixel) + offset * side;
            if (InsideTrace(neighbour) == false)
            {
                continue;
            }

            float neighbourDeviceDepth = depthTexture.Load(int3(RepresentativePixel(uint2(neighbour)), 0)).r;
            if (IsBackgroundDepth(neighbourDeviceDepth))
            {
                continue;
            }

            best = min(best, abs(LinearDepth(neighbourDeviceDepth) - depth));
        }
        slope += best < 1e30f ? best : 0.0f;
    }

    float3 historyColor = 0.0f.xxx;
    float2 historyMoments = 0.0f.xx;
    float historyLength = 0.0f;
    float historySampleCount = 0.0f;
    bool historyFound = false;
    float4 velocity = GetTexture(velocityHandle).Load(int3(pixel, 0));
    if (historyValid != 0u && velocity.w > 0.0f)
    {
        float2 fullSize = float2(framebufferSizeX, framebufferSizeY);
        float2 previousFullPosition = float2(pixel) + 0.5f + velocity.xy;
        float2 previousTracePosition = previousFullPosition * float2(TraceSize()) / fullSize - 0.5f;
        // The view depth this surface had last frame, from the g-buffer's motion vectors, so a moving
        // object is tested against where it was rather than where a static surface would have been.
        float expectedDepth = velocity.z;
        float depthTolerance = expectedDepth * REPROJECTION_DEPTH_TOLERANCE + slope * 2.0f;

        Texture2D<float4> colorHistory = GetTexture(colorHistoryHandle);
        Texture2D<float4> momentsHistory = GetTexture(momentsHistoryHandle);
        Texture2D<float4> guideHistory = GetTexture(guideHistoryHandle);

        int2 baseTap = int2(floor(previousTracePosition));
        float2 fraction = previousTracePosition - float2(baseTap);
        float4 colorSum = 0.0f.xxxx;
        float4 momentsSum = 0.0f.xxxx;
        float weightSum = 0.0f;

        // 2x2 bilinear taps, each tested on its own; the weight of a rejected tap is redistributed over the rest.
        [unroll]
        for (int tapIndex = 0; tapIndex < 4; tapIndex++)
        {
            int2 tapOffset = int2(tapIndex & 1, tapIndex >> 1);
            int2 tap = baseTap + tapOffset;
            if (InsideTrace(tap) == false)
            {
                continue;
            }

            float2 tapGuide = guideHistory.Load(int3(tap, 0)).rg;
            if (tapGuide.x <= 0.0f || abs(tapGuide.x - expectedDepth) > depthTolerance)
            {
                continue;
            }

            float3 tapNormal = UnpackGuideNormal(tapGuide.y);
            if (dot(tapNormal, normal) < REPROJECTION_MIN_NORMAL_DOT)
            {
                continue;
            }

            float4 tapColor = colorHistory.Load(int3(tap, 0));
            float4 tapMoments = momentsHistory.Load(int3(tap, 0));
            if (IsFinite(tapColor) == false || IsFinite(tapMoments) == false)
            {
                continue;
            }

            float2 bilinear = lerp(1.0f.xx - fraction, fraction, float2(tapOffset));
            float weight = bilinear.x * bilinear.y;
            colorSum += tapColor * weight;
            momentsSum += tapMoments * weight;
            weightSum += weight;
        }

        // Nothing consistent in the bilinear footprint: try a 3x3 box around the nearest pixel, which finds
        // thin geometry such as foliage that the 2x2 set straddles.
        if (weightSum <= 1e-4f)
        {
            colorSum = 0.0f.xxxx;
            momentsSum = 0.0f.xxxx;
            weightSum = 0.0f;
            int2 nearest = int2(floor(previousTracePosition + 0.5f));
            for (int y = -1; y <= 1; y++)
            {
                for (int x = -1; x <= 1; x++)
                {
                    int2 tap = nearest + int2(x, y);
                    if (InsideTrace(tap) == false)
                    {
                        continue;
                    }

                    float2 tapGuide = guideHistory.Load(int3(tap, 0)).rg;
                    if (tapGuide.x <= 0.0f || abs(tapGuide.x - expectedDepth) > depthTolerance)
                    {
                        continue;
                    }

                    float3 tapNormal = UnpackGuideNormal(tapGuide.y);
                    if (dot(tapNormal, normal) < REPROJECTION_MIN_NORMAL_DOT)
                    {
                        continue;
                    }

                    float4 tapColor = colorHistory.Load(int3(tap, 0));
                    float4 tapMoments = momentsHistory.Load(int3(tap, 0));
                    if (IsFinite(tapColor) == false || IsFinite(tapMoments) == false)
                    {
                        continue;
                    }

                    colorSum += tapColor;
                    momentsSum += tapMoments;
                    weightSum += 1.0f;
                }
            }
        }

        if (weightSum > 1e-4f)
        {
            historyColor = colorSum.rgb / weightSum;
            historyMoments = momentsSum.rg / weightSum;
            historyLength = momentsSum.b / weightSum;
            historySampleCount = momentsSum.a / weightSum;
            historyFound = historyLength > 0.0f;
        }
    }

    // A disocclusion starts over from the probes' light. They are too coarse to stand in for the gather for long, but they
    // average thousands of rays, where the filter would smear this frame's one ray, if it is a bright one, into a disc.
    // Where the probes cannot see the pixel, a dark start hides that ray as well, and light from behind a wall does not
    // flash up.
    if (historyFound == false)
    {
        float3 probeIrradiance;
        if (TrySampleProbes(pixel, deviceDepth, normal, probeIrradiance))
        {
            historyColor = probeIrradiance;
            historyLength = PROBE_START_FRAMES;
            historyFound = true;
        }
    }

    // Without probes it starts from this frame's sample. Otherwise blend with the paper's exponential moving average,
    // using a plain running mean while the history is still shorter than the average's window so the first frames are not
    // dominated by the first sample. The moments only ever average real samples.
    float newHistoryLength = historyFound ? min(historyLength + 1.0f, MAX_HISTORY_LENGTH) : 1.0f;
    float colorBlend = historyFound ? max(colorAlpha, 1.0f / newHistoryLength) : 1.0f;
    float newSampleCount = min(historySampleCount + 1.0f, MAX_HISTORY_LENGTH);
    float momentsBlend = max(momentsAlpha, 1.0f / newSampleCount);
    float3 integratedColor = lerp(historyColor, sampleColor, colorBlend);
    float2 moments = lerp(historyMoments, float2(sampleLuminance, sampleLuminance * sampleLuminance), momentsBlend);

    integratedOutput[tracePixel] = float4(integratedColor, newHistoryLength);
    momentsOutput[tracePixel] = float4(moments, newHistoryLength, newSampleCount);
}

[numthreads(8, 8, 1)]
void DdgiSvgfVarianceCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 tracePixel = dispatchThreadId.xy;
    if (any(tracePixel >= TraceSize()))
    {
        return;
    }

    RWTexture2D<float4> output = GetRWTexture(outputHandle);
    Texture2D<float4> guide = GetTexture(guideHandle);
    float2 centerGuide = guide.Load(int3(tracePixel, 0)).rg;
    float depth = centerGuide.x;
    if (depth <= 0.0f)
    {
        output[tracePixel] = 0.0f.xxxx;
        return;
    }

    Texture2D<float4> integrated = GetTexture(integratedHandle);
    Texture2D<float4> momentsTexture = GetTexture(momentsHandle);
    float4 center = integrated.Load(int3(tracePixel, 0));
    float4 centerMoments = momentsTexture.Load(int3(tracePixel, 0));

    // Where a ray in a thousand brings half the light, most pixels never saw one, and their own moments say they are
    // free of noise. The luminance weight would then keep their neighbours' light out. Pool the moments over the surface
    // around the pixel, which many more rays reached, and take the larger estimate.
    float3 normal = UnpackGuideNormal(centerGuide.y);
    float2 gradient = DepthGradient(guide, int2(tracePixel), depth);
    float2 momentsSum = 0.0f.xx;
    float weightSum = 0.0f;
    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            int2 offset = int2(x, y) * VARIANCE_POOL_STEP;
            int2 neighbour = int2(tracePixel) + offset;
            if (InsideTrace(neighbour) == false)
            {
                continue;
            }

            float2 neighbourGuide = guide.Load(int3(neighbour, 0)).rg;
            float neighbourDepth = neighbourGuide.x;
            if (neighbourDepth <= 0.0f)
            {
                continue;
            }

            float weight =
                exp(-DepthWeightExponent(depth, gradient, neighbourDepth, float2(offset))) *
                NormalWeight(normal, UnpackGuideNormal(neighbourGuide.y));
            momentsSum += momentsTexture.Load(int3(neighbour, 0)).rg * weight;
            weightSum += weight;
        }
    }
    momentsSum /= max(weightSum, 1e-6f);
    float variance = momentsSum.y - momentsSum.x * momentsSum.x;

    if (centerMoments.a >= TEMPORAL_VARIANCE_MIN_SAMPLES)
    {
        variance = max(variance, centerMoments.g - centerMoments.r * centerMoments.r);
    }

    output[tracePixel] = float4(center.rgb, max(variance, 0.0f));
}

[numthreads(8, 8, 1)]
void DdgiSvgfFilterCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint2 tracePixel = dispatchThreadId.xy;
    if (any(tracePixel >= TraceSize()))
    {
        return;
    }

    RWTexture2D<float4> output = GetRWTexture(outputHandle);
    Texture2D<float4> guide = GetTexture(guideHandle);
    float2 centerGuide = guide.Load(int3(tracePixel, 0)).rg;
    float depth = centerGuide.x;
    if (depth <= 0.0f)
    {
        output[tracePixel] = 0.0f.xxxx;
        return;
    }

    Texture2D<float4> source = GetTexture(sourceHandle);
    float4 center = source.Load(int3(tracePixel, 0));
    float3 normal = UnpackGuideNormal(centerGuide.y);
    float2 gradient = DepthGradient(guide, int2(tracePixel), depth);
    float centerLuminance = Luminance(center.rgb);

    // The luminance edge stopping is normalised by the local standard deviation. Its variance is prefiltered
    // with a 3x3 Gaussian first, because a single pixel's estimate is unstable at low sample counts. The
    // prefiltered value only steers the weights; the variance passed on is filtered below.
    static const float gaussian3x3[2] = { 0.25f, 0.125f };
    float prefilteredVariance = 0.0f;
    float prefilterWeightSum = 0.0f;
    [unroll]
    for (int y = -1; y <= 1; y++)
    {
        [unroll]
        for (int x = -1; x <= 1; x++)
        {
            int2 neighbour = int2(tracePixel) + int2(x, y);
            if (InsideTrace(neighbour) == false || guide.Load(int3(neighbour, 0)).r <= 0.0f)
            {
                continue;
            }

            float weight = gaussian3x3[abs(x)] * gaussian3x3[abs(y)];
            prefilteredVariance += source.Load(int3(neighbour, 0)).a * weight;
            prefilterWeightSum += weight;
        }
    }
    prefilteredVariance /= max(prefilterWeightSum, 1e-6f);

    // 5x5 B3-spline kernel (1/16, 1/4, 3/8, 1/4, 1/16) with stepSize - 1 holes between taps (paper eq. 1).
    static const float kernel[3] = { 3.0f / 8.0f, 1.0f / 4.0f, 1.0f / 16.0f };
    float centerWeight = kernel[0] * kernel[0];
    float3 colorSum = center.rgb * centerWeight;
    float varianceSum = center.a * centerWeight * centerWeight;
    float weightSum = centerWeight;
    [unroll]
    for (int y = -2; y <= 2; y++)
    {
        [unroll]
        for (int x = -2; x <= 2; x++)
        {
            if (x == 0 && y == 0)
            {
                continue;
            }

            int2 offset = int2(x, y) * int(stepSize);
            int2 neighbour = int2(tracePixel) + offset;
            if (InsideTrace(neighbour) == false)
            {
                continue;
            }

            float2 neighbourGuide = guide.Load(int3(neighbour, 0)).rg;
            float neighbourDepth = neighbourGuide.x;
            if (neighbourDepth <= 0.0f)
            {
                continue;
            }

            float4 neighbourValue = source.Load(int3(neighbour, 0));
            if (IsFinite(neighbourValue) == false)
            {
                continue;
            }

            float3 neighbourNormal = UnpackGuideNormal(neighbourGuide.y);

            // Normalised by the noisier of the two pixels, where the paper uses the centre's variance alone. With that,
            // a dark pixel that has not yet seen a bright sample rejects a neighbour that has, while the neighbour
            // still accepts the dark pixel, and the filter loses the light of every rare bright sample.
            float luminanceVariance = max(max(prefilteredVariance, neighbourValue.a), 0.0f);
            float luminanceScale = SIGMA_LUMINANCE * sqrt(luminanceVariance) + LUMINANCE_EPSILON;
            float luminanceExponent = abs(centerLuminance - Luminance(neighbourValue.rgb)) / luminanceScale;
            float edgeWeight =
                exp(-DepthWeightExponent(depth, gradient, neighbourDepth, float2(offset)) - luminanceExponent) *
                NormalWeight(normal, neighbourNormal);
            float weight = kernel[abs(x)] * kernel[abs(y)] * edgeWeight;
            colorSum += neighbourValue.rgb * weight;
            varianceSum += neighbourValue.a * weight * weight;
            weightSum += weight;
        }
    }

    // Variance of a weighted mean of uncorrelated samples.
    output[tracePixel] = float4(colorSum / weightSum, varianceSum / (weightSum * weightSum));
}
