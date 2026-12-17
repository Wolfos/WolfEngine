import "../Common/common_bindless.slang";
import "ddgi_common.slang";
import "ddgi_sample.slang";

/// Packs this frame's probes for sampling. Shading reads each of the eight probes around a point
/// from activity, state and four irradiance coefficient textures; this gathers them into one
/// texture of DDGI_PROBE_SAMPLE_TEXELS adjacent texels per probe, and resolves usability and
/// relocation once per probe instead of once per shaded pixel. Runs after the probe update, over
/// every physical probe slot.
[numthreads(64, 1, 1)]
void DdgiProbeSamplePackCS(uint3 dispatchThreadId : SV_DispatchThreadID)
{
    uint physicalProbeIndex = dispatchThreadId.x;
    if (physicalProbeIndex >= probeCount)
    {
        return;
    }

    uint2 probeSlot = uint2(physicalProbeIndex % atlasColumns, physicalProbeIndex / atlasColumns);
    int3 loadSlot = int3(probeSlot, 0);
    float probeActivity = GetTexture(probeActivityReadHandle).Load(loadSlot).x;
    float4 probeState = GetTexture(probeStateCurrentHandle).Load(loadSlot);

    DdgiProbeSample sample;
    sample.usable =
        probeActivity > 0.5f &&
        uint(round(max(probeState.w, 0.0f))) == DDGI_PROBE_STATE_STABLE;

    // An unusable probe keeps zeroes, so a sampler that weights it by zero can add its
    // coefficients without a select, whatever its history slots hold.
    sample.relocationOffset = 0.0f.xxx;
    sample.coefficientL0 = 0.0f.xxx;
    sample.coefficientLy = 0.0f.xxx;
    sample.coefficientLz = 0.0f.xxx;
    sample.coefficientLx = 0.0f.xxx;
    if (sample.usable)
    {
        if (probeRelocationEnabled != 0u)
        {
            sample.relocationOffset = probeState.xyz;
        }

        sample.coefficientL0 = GetTexture(irradianceL0CurrentHandle).Load(loadSlot).rgb;
        sample.coefficientLy = GetTexture(irradianceLyCurrentHandle).Load(loadSlot).rgb;
        sample.coefficientLz = GetTexture(irradianceLzCurrentHandle).Load(loadSlot).rgb;
        sample.coefficientLx = GetTexture(irradianceLxCurrentHandle).Load(loadSlot).rgb;
    }

    DdgiStoreProbeSample(GetRWTexture(probeSampleWriteHandle), probeSlot, sample);
}
