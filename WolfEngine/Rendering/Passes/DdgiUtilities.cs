using System.Numerics;
using WolfEngine.Mathematics;

namespace WolfEngine.Rendering.Passes;

internal static class DdgiUtilities
{
	public const int IrradianceTileInteriorSize = 8;
	public const int FullVisibilityTileInteriorSize = 16;
	public const int HalfVisibilityTileInteriorSize = 8;
	public const int TileBorderSize = 1;
	public const int ShCoefficientCount = 4;
	public const int MaxRaySamplesPerProbe = FullVisibilityTileInteriorSize * FullVisibilityTileInteriorSize;
	public const int IrradianceEstimatorDirectionCount = IrradianceTileInteriorSize * IrradianceTileInteriorSize;
	public const int IrradianceEstimatorStride = 16;
	public const int RelocationRayCount = 16;
	public const int RelocationIterationCount = 1;
	public const float DefaultRecursiveBounceEnergy = 1.0f;
	private const float ShBasisL0 = 0.28209479177f;
	private const float ShBasisL1 = 0.48860251190f;
	private const float ShDirectionalLimit = 0.95f;
	private const float VisibilityVarianceFloor = 0.000001f;
	private const float MaxProbeRelocationDistanceFactor = 0.45f;
	private const float RelocationMinimumTolerance = 0.001f;
	// Mirrored by DDGI_STEADY_LIGHT_MINIMUM_UPDATES in ddgi_irradiance_integrate.compute.slang.
	private const uint SteadyLightMinimumUpdates = 16;
	// Mirrored by DDGI_RELOCATION_OPEN_SIDE_THRESHOLD in ddgi_relocate.compute.slang.
	private const float RelocationOpenSideThreshold = 0.4f;
	// Mirrored by DDGI_RELOCATION_MIN_STEP in ddgi_relocate.compute.slang.
	private const float RelocationMinimumStep = 0.1f;
	private const float ProbeSurfaceClearanceInSpacings = 0.15f;
	// Mirrored by DDGI_WEIGHT_CRUSH_THRESHOLD in ddgi_visibility.slang.
	private const float ProbeWeightCrushThreshold = 0.2f;
	// Mirrored by DDGI_UNTRUSTED_CONFIDENCE and DDGI_TRUSTED_CONFIDENCE in ddgi_sample.slang.
	private const float ProbeSampleUntrustedConfidence = 0.05f;
	private const float ProbeSampleTrustedConfidence = 0.2f;
	// Mirrored by DDGI_VISIBILITY_RAY_SET_COUNT in ddgi_common.slang.
	internal const int VisibilityRaySetCount = 16;
	private static readonly Vector3 LuminanceWeights = new(0.2126f, 0.7152f, 0.0722f);
	// Mirrored by DDGI_ACTIVITY_SCATTER_ROW_WIDTH in ddgi_classify.compute.slang. Stays within D3D12's baseline limit.
	internal const uint ActivityScatterRowWidth = 65535;
	// Mirrored by DDGI_WARM_UP_UPDATE_LIMIT in ddgi_common.slang.
	public const uint WarmUpUpdateLimit = 256;

	// Instance-set changes that leave a freshly seeded probe volume describing a scene that no longer exists.
	private const RayTracingSceneRebuildReason SeedInvalidatingRebuildReasons =
		RayTracingSceneRebuildReason.Bootstrap |
		RayTracingSceneRebuildReason.Add |
		RayTracingSceneRebuildReason.Remove;

	internal static (uint X, uint Y, uint Z) GetActivityScatterDispatchGroupCount(uint instanceUpperBound)
	{
		var groupCount = Math.Max(instanceUpperBound, 1u);
		var x = Math.Min(groupCount, ActivityScatterRowWidth);
		var y = ((groupCount - 1u) / ActivityScatterRowWidth) + 1u;

		return (x, y, 1u);
	}

	public static bool IsRayTracedDdgiEnabled(RenderConfig config)
	{
		return config.DiffuseGlobalIllumination.Enabled &&
		       config.DiffuseGlobalIllumination.Mode == DiffuseGlobalIlluminationMode.RayTracedDdgi;
	}

	public static bool IsFinalGatherEnabled(RenderConfig config)
	{
		return IsRayTracedDdgiEnabled(config) &&
		       config.DiffuseGlobalIllumination.FinalGather.Enabled;
	}

	public static bool IsFinalGatherDenoiseEnabled(RenderConfig config)
	{
		return IsFinalGatherEnabled(config) &&
		       config.DiffuseGlobalIllumination.FinalGather.Denoise;
	}

	public const int MaxFinalGatherFilterIterations = 5;

	public static int GetFinalGatherFilterIterations(DdgiFinalGatherSettings settings) =>
		Math.Clamp(settings.FilterIterations, 1, MaxFinalGatherFilterIterations);

	public static float GetFinalGatherTemporalAlpha(DdgiFinalGatherSettings settings) =>
		Math.Clamp(settings.TemporalAlpha, 0.01f, 1.0f);

	public static Int2 GetFinalGatherTraceSize(Int2 fullSize, DdgiFinalGatherSettings settings)
	{
		var divisor = settings.Resolution switch
		{
			DdgiFinalGatherResolution.Full => 1,
			DdgiFinalGatherResolution.Half => 2,
			DdgiFinalGatherResolution.Quarter => 4,
			_ => 2
		};
		return new Int2(
			Math.Max((fullSize.X + divisor - 1) / divisor, 1),
			Math.Max((fullSize.Y + divisor - 1) / divisor, 1));
	}

	public static DdgiGridShape GetGridShape(DiffuseGlobalIlluminationConfig config)
	{
		var countX = Math.Max(1, config.ProbeCounts.X);
		var countY = Math.Max(1, config.ProbeCounts.Y);
		var countZ = Math.Max(1, config.ProbeCounts.Z);
		var probeCount = checked(countX * countY * countZ);
		var atlasColumns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(probeCount)));
		var atlasRows = Math.Max(1, (probeCount + atlasColumns - 1) / atlasColumns);
		return new DdgiGridShape(countX, countY, countZ, probeCount, atlasColumns, atlasRows);
	}

	public static int GetVisibilityTileInteriorSize(DiffuseGlobalIlluminationConfig config)
	{
		return config.VisibilityResolution == DdgiVisibilityResolution.Half
			? HalfVisibilityTileInteriorSize
			: FullVisibilityTileInteriorSize;
	}

	/// <summary>The shader define that compiles the visibility integrate pass for a tile size, or null for the default.</summary>
	public static string? GetVisibilityIntegrateDefine(int tileInteriorSize)
	{
		return tileInteriorSize == FullVisibilityTileInteriorSize
			? null
			: $"WOLF_DDGI_VISIBILITY_TILE_SIZE={tileInteriorSize}";
	}

	public static Int2 GetAtlasSize(DdgiGridShape shape, int tileInteriorSize)
	{
		var tileSize = tileInteriorSize + TileBorderSize * 2;
		return new Int2(shape.AtlasColumns * tileSize, shape.AtlasRows * tileSize);
	}

	public static Int2 GetShCoefficientTextureSize(DdgiGridShape shape)
	{
		return new Int2(shape.AtlasColumns, shape.AtlasRows);
	}

	/// <summary>Texels per probe in the probe sample texture. Matches DDGI_PROBE_SAMPLE_TEXELS in ddgi_sample.slang.</summary>
	public const int ProbeSampleTexelsPerProbe = 4;

	/// <summary>
	/// The texture shading samples probes from: each probe's slot in the probe-state layout widened to
	/// <see cref="ProbeSampleTexelsPerProbe"/> adjacent texels.
	/// </summary>
	public static Int2 GetProbeSampleTextureSize(DdgiGridShape shape)
	{
		return new Int2(shape.AtlasColumns * ProbeSampleTexelsPerProbe, shape.AtlasRows);
	}

	public static ulong GetIrradianceEstimatorBufferSize(DdgiGridShape shape)
	{
		return checked((ulong)shape.ProbeCount * IrradianceEstimatorDirectionCount * IrradianceEstimatorStride);
	}

	public static Vector3 GetRuntimeOrigin(
		Vector3 latticeAnchor,
		DdgiGridShape shape,
		float probeSpacing,
		Vector3 cameraPosition)
	{
		probeSpacing = Math.Max(probeSpacing, 0.001f);
		var initialGridCenter = latticeAnchor + new Vector3(
			(shape.CountX - 1) * 0.5f * probeSpacing,
			(shape.CountY - 1) * 0.5f * probeSpacing,
			(shape.CountZ - 1) * 0.5f * probeSpacing);
		var latticeOffset = (cameraPosition - initialGridCenter) / probeSpacing;
		return latticeAnchor + new Vector3(
			MathF.Round(latticeOffset.X, MidpointRounding.AwayFromZero),
			0.0f,
			MathF.Round(latticeOffset.Z, MidpointRounding.AwayFromZero)) * probeSpacing;
	}

	public static Int3 GetScrollDelta(Vector3 previousOrigin, Vector3 currentOrigin, float probeSpacing)
	{
		probeSpacing = Math.Max(probeSpacing, 0.001f);
		var delta = (currentOrigin - previousOrigin) / probeSpacing;
		return new Int3(
			(int)MathF.Round(delta.X, MidpointRounding.AwayFromZero),
			(int)MathF.Round(delta.Y, MidpointRounding.AwayFromZero),
			(int)MathF.Round(delta.Z, MidpointRounding.AwayFromZero));
	}

	public static Int3 AdvanceStorageOffset(Int3 previousOffset, Int3 scrollDelta, DdgiGridShape shape)
	{
		return new Int3(
			PositiveModulo(previousOffset.X + scrollDelta.X, shape.CountX),
			PositiveModulo(previousOffset.Y + scrollDelta.Y, shape.CountY),
			PositiveModulo(previousOffset.Z + scrollDelta.Z, shape.CountZ));
	}

	public static Int3 GetLogicalProbeCoord(int probeIndex, DdgiGridShape shape)
	{
		var x = probeIndex % shape.CountX;
		var yz = probeIndex / shape.CountX;
		return new Int3(x, yz % shape.CountY, yz / shape.CountY);
	}

	public static int GetPhysicalProbeIndex(int logicalProbeIndex, Int3 storageOffset, DdgiGridShape shape)
	{
		var logical = GetLogicalProbeCoord(logicalProbeIndex, shape);
		var physical = new Int3(
			PositiveModulo(logical.X + storageOffset.X, shape.CountX),
			PositiveModulo(logical.Y + storageOffset.Y, shape.CountY),
			PositiveModulo(logical.Z + storageOffset.Z, shape.CountZ));
		return physical.X + physical.Y * shape.CountX + physical.Z * shape.CountX * shape.CountY;
	}

	public static bool IsProbeNewlyExposed(
		int logicalProbeIndex,
		Int3 scrollDelta,
		DdgiGridShape shape,
		bool historyValid = true)
	{
		if (historyValid == false)
		{
			return true;
		}

		var logical = GetLogicalProbeCoord(logicalProbeIndex, shape);
		var previous = new Int3(
			logical.X + scrollDelta.X,
			logical.Y + scrollDelta.Y,
			logical.Z + scrollDelta.Z);
		return previous.X < 0 || previous.X >= shape.CountX ||
		       previous.Y < 0 || previous.Y >= shape.CountY ||
		       previous.Z < 0 || previous.Z >= shape.CountZ;
	}

	public static int GetNewlyExposedProbeCount(Int3 scrollDelta, DdgiGridShape shape, bool historyValid = true)
	{
		var count = 0;
		for (var probeIndex = 0; probeIndex < shape.ProbeCount; probeIndex++)
		{
			if (IsProbeNewlyExposed(probeIndex, scrollDelta, shape, historyValid))
			{
				count++;
			}
		}

		return count;
	}

	private static int PositiveModulo(int value, int modulus)
	{
		var positiveModulus = Math.Max(modulus, 1);
		var remainder = value % positiveModulus;
		return remainder < 0 ? remainder + positiveModulus : remainder;
	}

	public static int GetRaySampleCount(int requestedRayCount, int tileInteriorSize)
	{
		var tileCapacity = checked(tileInteriorSize * tileInteriorSize);
		return Math.Clamp(requestedRayCount, 1, tileCapacity);
	}

	internal static int GetProbeTraceInvocationCount(int requestedRayCount, int visibilityTileInteriorSize)
	{
		var visibilityRayCount = GetRaySampleCount(requestedRayCount, visibilityTileInteriorSize);
		var irradianceRayCount = GetRaySampleCount(requestedRayCount, IrradianceTileInteriorSize);
		return checked(visibilityRayCount + irradianceRayCount);
	}

	/// <summary>
	/// The history weight of a probe update, warmed up from the probe's update count. A freshly seeded probe holds
	/// one low-ray-count observation, so its first updates are averaged, each weighted by its number, until the
	/// configured <paramref name="historyWeight"/> takes over, instead of keeping that observation at full
	/// hysteresis for hundreds of frames. Mirrors <c>DdgiWarmUpHistoryWeight</c> in ddgi_common.slang.
	/// </summary>
	public static float GetWarmUpHistoryWeight(float historyWeight, uint historyUpdateCount)
	{
		var count = (float)Math.Max(historyUpdateCount, 1u);

		return Math.Min(historyWeight, count / (count + 2.0f));
	}

	/// <summary>The update count after one more update. Mirrors <c>DdgiNextWarmUpUpdateCount</c>.</summary>
	public static uint GetNextWarmUpUpdateCount(uint historyUpdateCount)
	{
		return Math.Min(historyUpdateCount + 1u, WarmUpUpdateLimit);
	}

	/// <summary>
	/// Whether this frame's probe update may blend with the probe volume's history. A volume seeded fewer than
	/// <paramref name="probeUpdateFrames"/> frames ago, so before every probe has updated once on its own schedule,
	/// is seeded again when the ray-tracing scene's instance set changed this frame. Content that joins the TLAS a
	/// few frames after a world is bound, such as placed foliage that is added once the camera is known, would
	/// otherwise stay in the seed: probes would keep the sky they saw through trees that were not there yet.
	/// </summary>
	/// <param name="historyValid">Whether the view's DDGI history holds a completed frame at the current shape.</param>
	/// <param name="framesSinceSeed">Frames completed since the volume was last seeded.</param>
	/// <param name="probeUpdateFrames">Frames between two scheduled updates of one probe.</param>
	/// <param name="topLevelRebuildReason">Why this frame rebuilt the TLAS, or none.</param>
	internal static bool CanBlendProbeHistory(
		bool historyValid,
		int framesSinceSeed,
		int probeUpdateFrames,
		RayTracingSceneRebuildReason topLevelRebuildReason)
	{
		if (historyValid == false) return false;

		if (framesSinceSeed >= Math.Max(probeUpdateFrames, 1))
		{
			return true;
		}

		return (topLevelRebuildReason & SeedInvalidatingRebuildReasons) == RayTracingSceneRebuildReason.None;
	}

	internal static bool IsRelocationTraceEnabled(RenderConfig config)
	{
		return IsRayTracedDdgiEnabled(config) &&
		       config.DiffuseGlobalIllumination.ProbeRelocationEnabled;
	}

	public static uint PackRgbe(Vector3 rgb)
	{
		const float maxValue = 65408.0f;
		const float minValue = 1.0f / 65536.0f;
		rgb = Vector3.Clamp(rgb, Vector3.Zero, new Vector3(maxValue));
		var maxChannel = MathF.Max(minValue, MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z)));
		var exponent = Math.Clamp((int)MathF.Floor(MathF.Log2(maxChannel)) + 1, -15, 16);
		var scale = MathF.Pow(2.0f, 9 - exponent);
		var packedR = (uint)Math.Clamp((int)MathF.Round(rgb.X * scale), 0, 511);
		var packedG = (uint)Math.Clamp((int)MathF.Round(rgb.Y * scale), 0, 511);
		var packedB = (uint)Math.Clamp((int)MathF.Round(rgb.Z * scale), 0, 511);
		var packedExponent = (uint)(exponent + 15);
		return (packedExponent << 27) | (packedB << 18) | (packedG << 9) | packedR;
	}

	public static Vector3 UnpackRgbe(uint packed)
	{
		var scale = MathF.Pow(2.0f, (int)(packed >> 27) - 24);
		return new Vector3(
			packed & 0x1ffu,
			(packed >> 9) & 0x1ffu,
			(packed >> 18) & 0x1ffu) * scale;
	}

	public static uint PackHalf2(Vector2 value)
	{
		return BitConverter.HalfToUInt16Bits((Half)value.X) |
		       ((uint)BitConverter.HalfToUInt16Bits((Half)value.Y) << 16);
	}

	public static Vector2 UnpackHalf2(uint packed)
	{
		return new Vector2(
			(float)BitConverter.UInt16BitsToHalf((ushort)packed),
			(float)BitConverter.UInt16BitsToHalf((ushort)(packed >> 16)));
	}

	public static DdgiVarianceData UpdateVarianceEstimator(
		Vector3 sampleValue,
		DdgiVarianceData data,
		float temporalBlendSpeed)
	{
		var shortBlend = Math.Clamp(temporalBlendSpeed, 1.0f / 256.0f, 0.5f);
		var meanBlend = Math.Clamp(temporalBlendSpeed * 0.5f, 0.01f, 0.1f);
		meanBlend = 1.0f - GetWarmUpHistoryWeight(1.0f - meanBlend, data.UpdateCount);
		var deviation = Vector3.SquareRoot(Vector3.Max(Vector3.Zero, data.Variance));
		if (data.UpdateCount >= SteadyLightMinimumUpdates)
		{
			meanBlend *= GetSteadyLightBlendScale(data, deviation);
		}

		var highThreshold = Vector3.Max(data.Mean, data.ShortMean) * 1.5f +
			Vector3.Max(new Vector3(0.005f), deviation * 6.0f);
		var filteredSample = Vector3.Min(sampleValue, highThreshold);
		var residual = filteredSample - data.ShortMean;
		data.Variance = Vector3.Lerp(data.Variance, residual * residual, shortBlend);
		data.ShortMean = Vector3.Lerp(data.ShortMean, sampleValue, shortBlend);
		data.Mean = Vector3.Lerp(data.Mean, filteredSample, meanBlend);
		data.UpdateCount = GetNextWarmUpUpdateCount(data.UpdateCount);

		return data;
	}

	/// <summary>
	/// Scales down how fast the mean follows new samples while the light is steady, so a probe averages out its few
	/// rays, and back up when the short mean shows a real change. Mirrors <c>SteadyLightBlendScale</c> in
	/// ddgi_irradiance_integrate.compute.slang.
	/// </summary>
	private static float GetSteadyLightBlendScale(DdgiVarianceData data, Vector3 deviation)
	{
		const float steadyScale = 0.2f;
		var drift = MathF.Abs(Vector3.Dot(data.ShortMean - data.Mean, LuminanceWeights));
		var noise = MathF.Max(Vector3.Dot(deviation, LuminanceWeights), 1e-6f);

		return float.Lerp(steadyScale, 1.0f, SmoothStep(0.3f, 0.7f, drift / noise));
	}

	public static DdgiL1Sh ProjectRadiance(Vector3 direction, Vector3 radiance, float solidAngle)
	{
		direction = direction == Vector3.Zero ? Vector3.UnitZ : Vector3.Normalize(direction);
		return new DdgiL1Sh(
			radiance * (ShBasisL0 * solidAngle),
			radiance * (ShBasisL1 * direction.Y * solidAngle),
			radiance * (ShBasisL1 * direction.Z * solidAngle),
			radiance * (ShBasisL1 * direction.X * solidAngle));
	}

	/// <summary>
	/// Cosine-filtered irradiance / PI towards a normal, from the L1 coefficients of a probe sample. Mirrors
	/// <c>EvaluateDdgiSh</c> in ddgi_sample.slang.
	/// </summary>
	public static Vector3 EvaluateSh(in DdgiL1Sh sh, Vector3 direction)
	{
		direction = direction == Vector3.Zero ? Vector3.UnitZ : Vector3.Normalize(direction);
		var average = Vector3.Max(sh.L0 * ShBasisL0, Vector3.Zero);
		var moment = new DdgiL1Sh(default, sh.Ly * ShBasisL1, sh.Lz * ShBasisL1, sh.Lx * ShBasisL1);

		return new Vector3(
			EvaluateShChannel(average.X, new Vector3(moment.Lx.X, moment.Ly.X, moment.Lz.X), direction),
			EvaluateShChannel(average.Y, new Vector3(moment.Lx.Y, moment.Ly.Y, moment.Lz.Y), direction),
			EvaluateShChannel(average.Z, new Vector3(moment.Lx.Z, moment.Ly.Z, moment.Lz.Z), direction));
	}

	private static float EvaluateShChannel(float average, Vector3 moment, Vector3 direction)
	{
		var momentLength = moment.Length();
		var directionality = Math.Clamp(
			momentLength / MathF.Max(2.0f * average, 1e-7f),
			0.0f,
			ShDirectionalLimit);
		var cosine = Vector3.Dot(moment, direction) / MathF.Max(momentLength, 1e-7f);
		var lobeExponent = 1.0f + 2.0f * directionality;
		var uniformShare = (1.0f - directionality) / (1.0f + directionality);
		var lobe = MathF.Pow(Math.Clamp(0.5f * cosine + 0.5f, 0.0f, 1.0f), lobeExponent);

		return average * (uniformShare + (1.0f - uniformShare) * (lobeExponent + 1.0f) * lobe);
	}

	public static float GetRoughSpecularBlend(float gridInfluence, float roughness, bool hasValidProbeSample)
	{
		if (hasValidProbeSample == false)
		{
			return 0.0f;
		}

		var t = Math.Clamp((roughness - 0.25f) / (0.6f - 0.25f), 0.0f, 1.0f);
		var roughnessBlend = t * t * (3.0f - 2.0f * t);
		return Math.Clamp(gridInfluence, 0.0f, 1.0f) * roughnessBlend;
	}

	/// <summary>
	/// Sharpness of the cosine lobe that gathers rays into a visibility texel after a number of updates. Mirrors
	/// <c>DdgiVisibilityFilterExponent</c> in ddgi_integrate.compute.slang.
	/// </summary>
	public static float GetVisibilityFilterExponent(int rayCount, uint historyUpdateCount, int tileInteriorSize)
	{
		var raySetCount = Math.Min(historyUpdateCount + 1u, (uint)VisibilityRaySetCount);
		var accumulatedRayCount = (float)rayCount * raySetCount;
		var texelExponent = tileInteriorSize * tileInteriorSize / 6.0f + 6.0f;

		return Math.Clamp(accumulatedRayCount / 6.0f - 1.0f, 8.0f, texelExponent);
	}

	/// <summary>
	/// How much a probe says about a surface point, from the cosine between the surface normal and the direction to the
	/// probe and from the probe's visibility of the point. Mirrors <c>DdgiProbeWeight</c> in ddgi_visibility.slang.
	/// </summary>
	public static float GetProbeWeight(float normalDotDirectionToProbe, float visibility)
	{
		var wrappedCosine = Math.Clamp(normalDotDirectionToProbe * 0.5f + 0.5f, 0.0f, 1.0f);
		var weight = MathF.Max(wrappedCosine * wrappedCosine * visibility, 1e-6f);
		if (weight < ProbeWeightCrushThreshold)
		{
			weight *= weight * weight / (ProbeWeightCrushThreshold * ProbeWeightCrushThreshold);
		}

		return weight;
	}

	/// <summary>
	/// How far the final gather trusts a blend of probes, from the share of their trilinear weight that is left after
	/// the facing and visibility tests. Mirrors <c>DdgiSampleTrust</c> in ddgi_sample.slang.
	/// </summary>
	public static float GetProbeSampleTrust(float confidence)
	{
		return SmoothStep(ProbeSampleUntrustedConfidence, ProbeSampleTrustedConfidence, confidence);
	}

	public static Vector2 BlendVisibilityMoments(Vector2 allMoments, Vector2 hitMoments, float hitCoverage)
	{
		var blend = SmoothStep(0.15f, 0.5f, Math.Clamp(hitCoverage, 0.0f, 1.0f));
		var allVariance = Math.Max(allMoments.Y - allMoments.X * allMoments.X, 0.0f);
		var hitVariance = Math.Max(hitMoments.Y - hitMoments.X * hitMoments.X, 0.0f);
		var meanDistance = float.Lerp(allMoments.X, hitMoments.X, blend);
		var variance = float.Lerp(allVariance, hitVariance, blend);
		return new Vector2(meanDistance, meanDistance * meanDistance + variance);
	}

	private static float SmoothStep(float edge0, float edge1, float value)
	{
		var t = Math.Clamp((value - edge0) / Math.Max(edge1 - edge0, 1e-6f), 0.0f, 1.0f);
		return t * t * (3.0f - 2.0f * t);
	}

	public static float GetOctahedralSolidAngleWeight(Vector2 octUv)
	{
		var unnormalizedDirection = new Vector3(
			octUv.X,
			octUv.Y,
			1.0f - MathF.Abs(octUv.X) - MathF.Abs(octUv.Y));
		var length = unnormalizedDirection.Length();
		return 1.0f / MathF.Max(unnormalizedDirection.LengthSquared() * length, 1e-5f);
	}

	public static float EvaluateVisibility(float meanDistance, float meanDistanceSquared, float distance)
	{
		if (distance <= meanDistance)
		{
			return 1.0f;
		}

		var variance = MathF.Max(
			meanDistanceSquared - meanDistance * meanDistance,
			VisibilityVarianceFloor);
		var distanceDelta = distance - meanDistance;
		var chebyshevVisibility = variance / (variance + distanceDelta * distanceDelta);
		return chebyshevVisibility * chebyshevVisibility * chebyshevVisibility;
	}

	public static Vector3 ComputeProbeRelocationTarget(
		ReadOnlySpan<DdgiRelocationHit> hits,
		float keepDistance,
		float maxRelocationDistance,
		Vector3 previousOffset = default,
		float backfaceThreshold = 0.25f)
	{
		return SolveProbeRelocation(
			hits,
			keepDistance,
			maxRelocationDistance,
			maxRelocationDistance + Math.Max(keepDistance, 0.0f),
			previousOffset: previousOffset,
			backfaceThreshold: backfaceThreshold).Offset;
	}

	public static DdgiRelocationResult SolveProbeRelocation(
		ReadOnlySpan<DdgiRelocationHit> hits,
		float keepDistance,
		float maxRelocationDistance,
		float maxRayDistance,
		Vector3 previousOffset = default,
		float backfaceThreshold = 0.25f)
	{
		keepDistance = Math.Max(keepDistance, 0.0f);
		maxRayDistance = Math.Max(maxRayDistance, 0.001f);
		previousOffset = ClampProbeRelocationOffset(previousOffset, maxRelocationDistance);
		var relocationTolerance = Math.Max(
			RelocationMinimumTolerance,
			Math.Max(Math.Max(maxRelocationDistance, 0.0f), keepDistance) / 1024.0f);

		var backfaceCount = 0;
		var closestBackfaceDistance = maxRayDistance;
		var closestBackfaceDirection = Vector3.Zero;
		var closestFrontfaceDistance = maxRayDistance;
		var closestFrontfaceDirection = Vector3.Zero;
		var openDirectionSum = Vector3.Zero;
		for (var index = 0; index < hits.Length; index++)
		{
			var hit = hits[index];
			var direction = NormalizeRelocationDirection(hit.Direction);
			var distance = hit.Valid
				? Math.Clamp(hit.Distance, 0.0f, maxRayDistance)
				: maxRayDistance;
			if (hit.Valid && hit.Backface)
			{
				backfaceCount++;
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

		var correction = Vector3.Zero;
		var decision = DdgiProbeRelocationDecision.None;
		var inside = backfaceCount / (float)Math.Max(hits.Length, 1) >
			Math.Clamp(backfaceThreshold, 0.0f, 1.0f);
		if (inside)
		{
			// Through the closest wall, or off a wall's surface when that is the shorter way out.
			correction = closestBackfaceDirection * (closestBackfaceDistance + keepDistance * 0.5f);
			var openDirectionLength = openDirectionSum.Length();
			var openRayCount = hits.Length - backfaceCount;
			if (openDirectionLength > openRayCount * RelocationOpenSideThreshold &&
			    keepDistance < correction.Length())
			{
				correction = openDirectionSum / openDirectionLength * keepDistance;
			}

			decision = DdgiProbeRelocationDecision.BackfaceEscape;
		}
		else if (closestFrontfaceDistance + relocationTolerance < keepDistance)
		{
			var awayDirection = -closestFrontfaceDirection;
			var clearDistance = GetRelocationClearDistance(hits, awayDirection, maxRayDistance);
			// Past the middle of a gap the other surface is the closer one, and the probe would move back.
			var distanceToMiddle = (clearDistance - closestFrontfaceDistance) * 0.5f;
			var step = Math.Min(keepDistance - closestFrontfaceDistance, distanceToMiddle);
			if (step > keepDistance * RelocationMinimumStep)
			{
				correction = awayDirection * step;
				decision = DdgiProbeRelocationDecision.FrontfaceSeparation;
			}
		}
		// Clearance at the relocated position is not evidence that the original
		// lattice position is safe. Retain a clear offset to avoid a limit cycle.

		var target = previousOffset + correction;
		var acceptanceRadius = Math.Max(maxRelocationDistance, 0.0f);
		var accepted = decision != DdgiProbeRelocationDecision.None &&
			target.LengthSquared() < acceptanceRadius * acceptanceRadius;

		return new DdgiRelocationResult(
			accepted ? target : previousOffset,
			inside && accepted == false ? DdgiProbeState.InsideGeometry : DdgiProbeState.Stable,
			decision,
			backfaceCount);
	}

	private static float GetRelocationClearDistance(
		ReadOnlySpan<DdgiRelocationHit> hits,
		Vector3 direction,
		float maxRayDistance)
	{
		var clearDistance = maxRayDistance;
		foreach (var hit in hits)
		{
			if (hit.Valid && Vector3.Dot(NormalizeRelocationDirection(hit.Direction), direction) >= 0.707f)
			{
				clearDistance = Math.Min(clearDistance, Math.Max(hit.Distance, 0.0f));
			}
		}

		return clearDistance;
	}

	public static Vector3 GetRelocationRayDirection(int rayIndex)
	{
		const float goldenAngle = 2.39996322973f;
		var sampleIndex = Math.Clamp(rayIndex, 0, RelocationRayCount - 1) + 0.5f;
		var y = 1.0f - 2.0f * sampleIndex / RelocationRayCount;
		var radius = MathF.Sqrt(MathF.Max(0.0f, 1.0f - y * y));
		var azimuth = goldenAngle * sampleIndex;
		return new Vector3(MathF.Cos(azimuth) * radius, y, MathF.Sin(azimuth) * radius);
	}

	public static bool IsProbeRelocationUpdateActive(
		bool enabled,
		bool hasHistory,
		bool scheduled)
	{
		if (enabled == false)
		{
			return false;
		}

		return hasHistory == false ||
		       scheduled;
	}

	public static bool CanProbeContribute(DdgiProbeState state, bool enabled)
	{
		return enabled && state == DdgiProbeState.Stable;
	}

	private static Vector3 NormalizeRelocationDirection(Vector3 direction)
	{
		return direction == Vector3.Zero ? Vector3.UnitZ : Vector3.Normalize(direction);
	}

	public static bool IsProbeInsideGeometry(
		ReadOnlySpan<DdgiRelocationHit> hits,
		float backfaceThreshold)
	{
		var backfaceHitCount = 0;
		foreach (var hit in hits)
		{
			if (hit.Valid == false)
			{
				continue;
			}

			if (hit.Backface)
			{
				backfaceHitCount++;
			}
		}

		return backfaceHitCount > 0 &&
		       backfaceHitCount / (float)Math.Max(hits.Length, 1) >
		       Math.Clamp(backfaceThreshold, 0.0f, 1.0f);
	}

	public static bool IsBackfaceHit(Vector3 surfaceNormal, Vector3 rayDirection)
	{
		if (surfaceNormal == Vector3.Zero || rayDirection == Vector3.Zero)
		{
			return false;
		}

		return Vector3.Dot(Vector3.Normalize(surfaceNormal), Vector3.Normalize(rayDirection)) > 0.0f;
	}

	public static Vector3 UpdateProbeRelocation(
		Vector3 previousOffset,
		Vector3 targetOffset,
		float maxRelocationDistance,
		bool active,
		bool hasUsableHistory = true)
	{
		previousOffset = ClampProbeRelocationOffset(previousOffset, maxRelocationDistance);
		if (active == false)
		{
			return previousOffset;
		}

		targetOffset = ClampProbeRelocationOffset(targetOffset, maxRelocationDistance);
		return targetOffset;
	}

	public static Vector3 ClampProbeRelocationOffset(Vector3 offset, float maxRelocationDistance)
	{
		var maxOffset = Math.Max(maxRelocationDistance, 0.0f);
		var length = offset.Length();
		return length > maxOffset && length > 0.0f
			? offset * (maxOffset / length)
			: offset;
	}

	public static float GetProbeMaxRelocationDistance(DiffuseGlobalIlluminationConfig config)
	{
		var spacing = Math.Max(config.ProbeSpacing, 0.001f);
		var factor = Math.Clamp(config.ProbeMaxRelocationDistanceFactor, 0.0f, MaxProbeRelocationDistanceFactor);
		return spacing * factor;
	}

	/// <summary>
	/// The distance relocation keeps between a probe and the closest surface. At least the view bias and a margin: a
	/// probe closer than the bias sits behind the points that sample it, and the wall in front of it shows a spot.
	/// </summary>
	public static float GetProbeMinFrontfaceDistance(DiffuseGlobalIlluminationConfig config)
	{
		var spacing = Math.Max(config.ProbeSpacing, 0.001f);
		var minimumClearance = Math.Max(config.ViewBias, 0.0f) + spacing * ProbeSurfaceClearanceInSpacings;

		return Math.Max(config.ProbeMinFrontfaceDistance, minimumClearance);
	}

	public static float GetRecursiveBounceEnergy(DiffuseGlobalIlluminationConfig config)
	{
		return Math.Clamp(config.RecursiveBounceEnergy, 0.0f, 1.0f);
	}

	public static Vector3 ShadeDiffuseHit(
		Vector3 albedo,
		Vector3 directLightRadiance,
		float normalDotLight,
		float visibility,
		Vector3 previousDdgi,
		Vector3 emissive,
		bool historyValid,
		float recursiveBounceEnergy = DefaultRecursiveBounceEnergy)
	{
		albedo = Vector3.Max(albedo, Vector3.Zero);
		var direct = directLightRadiance *
		             Math.Clamp(normalDotLight, 0.0f, 1.0f) *
		             Math.Clamp(visibility, 0.0f, 1.0f) /
		             MathF.PI;
		var recursive = historyValid
			? Vector3.Max(previousDdgi, Vector3.Zero) * Math.Clamp(recursiveBounceEnergy, 0.0f, 1.0f)
			: Vector3.Zero;
		return albedo * (direct + recursive) + emissive;
	}

	public static float GetMaxRayDistance(DiffuseGlobalIlluminationConfig config)
	{
		if (config.MaxRayDistance > 0.0f)
		{
			return config.MaxRayDistance;
		}

		return Math.Max(config.ProbeSpacing, 0.001f) * 3.0f;
	}

	public static int GetProbeUpdateFrames(DiffuseGlobalIlluminationConfig config)
	{
		return Math.Max(config.ProbeUpdateFrames, 1);
	}

	public static int GetProbeUpdateFrameIndex(uint frameIndex, int probeUpdateFrames)
	{
		var clampedFrames = Math.Max(probeUpdateFrames, 1);
		return (int)(frameIndex % (uint)clampedFrames);
	}

	public static float GetProbeInfluenceHalfExtent(float probeSpacing, float viewBias)
	{
		return Math.Max(probeSpacing, 0.001f) + Math.Max(viewBias, 0.0f);
	}

	public static bool SphereIntersectsProbeInfluence(
		Vector3 sphereCenter,
		float sphereRadius,
		Vector3 probePosition,
		float influenceHalfExtent)
	{
		var halfExtent = Math.Max(influenceHalfExtent, 0.0f);
		var delta = Vector3.Abs(sphereCenter - probePosition) - new Vector3(halfExtent);
		var outside = Vector3.Max(delta, Vector3.Zero);
		var radius = Math.Max(sphereRadius, 0.0f);
		return outside.LengthSquared() <= radius * radius;
	}

	public static bool IsProbeUpdateActive(
		int probeIndex,
		int probeUpdateFrames,
		int probeUpdateFrameIndex,
		bool forceFullUpdate,
		bool enabled,
		bool previouslyEnabled,
		bool hasHistory)
	{
		return enabled &&
		       (forceFullUpdate ||
		        hasHistory == false ||
		        previouslyEnabled == false ||
		        IsProbeActive(probeIndex, probeUpdateFrames, probeUpdateFrameIndex, forceFullUpdate: false));
	}

	public static bool IsProbeActive(int probeIndex, int probeUpdateFrames, int probeUpdateFrameIndex, bool forceFullUpdate)
	{
		var clampedFrames = Math.Max(probeUpdateFrames, 1);
		if (forceFullUpdate || clampedFrames == 1)
		{
			return true;
		}

		var clampedFrameIndex = Math.Clamp(probeUpdateFrameIndex, 0, clampedFrames - 1);
		return probeIndex >= 0 && probeIndex % clampedFrames == clampedFrameIndex;
	}

	public static int GetActiveProbeCount(int totalProbeCount, int probeUpdateFrames, int probeUpdateFrameIndex, bool forceFullUpdate)
	{
		if (totalProbeCount <= 0)
		{
			return 0;
		}

		var clampedFrames = Math.Max(probeUpdateFrames, 1);
		if (forceFullUpdate || clampedFrames == 1)
		{
			return totalProbeCount;
		}

		var clampedFrameIndex = Math.Clamp(probeUpdateFrameIndex, 0, clampedFrames - 1);
		var fullCycles = totalProbeCount / clampedFrames;
		var remainder = totalProbeCount % clampedFrames;
		return fullCycles + (clampedFrameIndex < remainder ? 1 : 0);
	}

	public static int GetActiveProbeCount(
		DdgiGridShape shape,
		int probeUpdateFrames,
		int probeUpdateFrameIndex,
		bool forceFullUpdate,
		Int3 scrollDelta,
		bool historyValid)
	{
		var count = 0;
		for (var probeIndex = 0; probeIndex < shape.ProbeCount; probeIndex++)
		{
			if (IsProbeActive(probeIndex, probeUpdateFrames, probeUpdateFrameIndex, forceFullUpdate) ||
			    IsProbeNewlyExposed(probeIndex, scrollDelta, shape, historyValid))
			{
				count++;
			}
		}

		return count;
	}
}

internal readonly record struct DdgiGridShape(
	int CountX,
	int CountY,
	int CountZ,
	int ProbeCount,
	int AtlasColumns,
	int AtlasRows);

internal readonly record struct DdgiL1Sh(
	Vector3 L0,
	Vector3 Ly,
	Vector3 Lz,
	Vector3 Lx)
{
	public static DdgiL1Sh operator +(DdgiL1Sh left, DdgiL1Sh right)
	{
		return new DdgiL1Sh(
			left.L0 + right.L0,
			left.Ly + right.Ly,
			left.Lz + right.Lz,
			left.Lx + right.Lx);
	}
}

/// <summary>
/// One direction of a probe's irradiance estimator. <see cref="UpdateCount"/> defaults to a settled history; a probe
/// that was just seeded starts from zero.
/// </summary>
internal record struct DdgiVarianceData(
	Vector3 Mean,
	Vector3 ShortMean,
	Vector3 Variance,
	uint UpdateCount = DdgiUtilities.WarmUpUpdateLimit);

internal readonly record struct DdgiRelocationHit(
	Vector3 Direction,
	float Distance,
	bool Valid = true,
	bool Backface = false);

internal enum DdgiProbeState : uint
{
	Disabled,
	Stable,

	/// <summary>Enclosed by geometry with no way out within its relocation range; it lights nothing.</summary>
	InsideGeometry
}

internal readonly record struct DdgiRelocationResult(
	Vector3 Offset,
	DdgiProbeState State,
	DdgiProbeRelocationDecision Decision,
	int BackfaceHitCount);

/// <summary>
/// The textures the DDGI final gather's SVGF denoiser carries from one frame to the next, each with a read and a
/// write copy.
/// </summary>
internal static class DdgiFinalGatherHistorySlot
{
	/// <summary>The first a-trous level's output: filtered irradiance / PI in rgb, its variance in alpha.</summary>
	public const int Color = 0;

	/// <summary>
	/// Accumulated luminance mean and second moment in rg, history length in frames in b, and in a how many of those
	/// frames were traced samples rather than the probes' light a pixel starts from.
	/// </summary>
	public const int Moments = 1;

	/// <summary>
	/// The edge-stopping guide: linear view depth of the surface each trace pixel saw in r, zero for sky, and its
	/// world normal in g, octahedral-encoded and quantised to an integer a 32-bit float holds exactly. One texture
	/// so every filter tap reads both with a single fetch.
	/// </summary>
	public const int Guide = 2;

	public const int Count = 3;

	private static readonly TextureFormat[] Formats =
	[
		TextureFormat.Rgba16Float,
		TextureFormat.Rgba16Float,
		TextureFormat.Rg32Float
	];

	public static TextureFormat GetFormat(int slot) => Formats[slot];
}
