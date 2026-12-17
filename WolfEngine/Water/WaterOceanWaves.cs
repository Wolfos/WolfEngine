using System.Numerics;

namespace WolfEngine;

/// <summary>
/// One Gerstner wave of an ocean. A point at rest at x moves to x + <see cref="Direction"/> *
/// <see cref="HorizontalAmplitude"/> * cos(θ) and rises by <see cref="Amplitude"/> * sin(θ), where θ is
/// <see cref="Wavenumber"/> * dot(<see cref="Direction"/>, x) minus the wave's phase at that time.
/// </summary>
/// <param name="Direction">The unit direction the wave travels in, along world X and Z.</param>
/// <param name="Wavenumber">Radians per metre: 2π over the wavelength.</param>
/// <param name="Amplitude">How far the wave raises and lowers the surface, in metres.</param>
/// <param name="HorizontalAmplitude">How far the wave pushes the surface along its direction, in metres.</param>
/// <param name="AngularFrequency">Radians per second, from deep-water dispersion.</param>
/// <param name="PhaseOffset">The wave's phase at time zero, in radians.</param>
internal readonly record struct WaterOceanWave(
	Vector2 Direction,
	float Wavenumber,
	float Amplitude,
	float HorizontalAmplitude,
	float AngularFrequency,
	float PhaseOffset)
{
	public float Wavelength => (2.0f * MathF.PI) / Wavenumber;
}

/// <summary>The ocean surface at one point and time, as <see cref="WaterOceanWaves.Sample"/> finds it.</summary>
/// <param name="Height">How far the surface is above sea level, in metres; negative in a trough.</param>
/// <param name="Normal">The unit surface normal.</param>
/// <param name="RestPosition">
/// Where on the calm sea, in world X and Z, the surface found at the queried point comes from. The waves push it
/// sideways as well as up.
/// </param>
internal readonly record struct WaterOceanSurface(float Height, Vector3 Normal, Vector2 RestPosition);

/// <summary>
/// An ocean's waves: <see cref="WaveCount"/> Gerstner waves built from <see cref="WaterOceanSettings"/>. The vertex
/// shader that draws the ocean and <see cref="Sample"/> evaluate the same sum, so the CPU knows where the drawn surface
/// is. Immutable. See docs/water.md.
/// </summary>
/// <remarks>
/// Each wave is half as long as the previous one every 2.75 waves, from the settings' wavelength down to under a fifth
/// of it. All waves are equally steep, so each one's height is in proportion to its length, and the heights add up to
/// the settings' wave height. Directions fan out over the spread in a fixed pattern, and phases are fixed too, so the
/// same settings always give the same sea.
/// </remarks>
internal sealed class WaterOceanWaves
{
	/// <summary>How many waves an ocean has. Mirrors WATER_OCEAN_WAVE_COUNT in water_common.slang.</summary>
	public const int WaveCount = 8;

	/// <summary>Each wave's length against the previous one's.</summary>
	public const float WavelengthRatio = 0.78f;

	/// <summary>
	/// The most the waves together may tilt the surface they push sideways, as a fraction of the slope at which crests
	/// fold over. Keeps crests sharp but whole, and the CPU's search for a point's height quick.
	/// </summary>
	public const float MaxSteepness = 0.75f;

	public const float MinWavelengthMeters = 0.5f;

	/// <summary>How many Newton steps <see cref="Sample"/> takes to find which point of the calm sea ends up at a position.</summary>
	public const int SampleIterations = 4;

	private const float Gravity = 9.81f;

	// Fixed patterns for the directions, as fractions of the spread, and the phases at time zero, so a sea is the same
	// every time it is built.
	private static readonly float[] DirectionPattern = [0.0f, 0.55f, -0.45f, 0.9f, -0.8f, 0.25f, -0.2f, 0.7f];
	private static readonly float[] PhasePattern = [0.0f, 2.1f, 4.4f, 1.3f, 5.6f, 3.2f, 0.7f, 4.9f];

	private readonly WaterOceanWave[] _waves;

	private WaterOceanWaves(WaterOceanWave[] waves)
	{
		_waves = waves;
		for (var i = 0; i < waves.Length; i++)
		{
			MaxHeight += waves[i].Amplitude;
			MaxHorizontalDisplacement += waves[i].HorizontalAmplitude;
		}
	}

	public static WaterOceanWaves Calm { get; } = new(BuildWaves(new WaterOceanSettings { WaveHeight = 0.0f }));

	public IReadOnlyList<WaterOceanWave> Waves => _waves;

	/// <summary>The most the waves raise or lower the surface, in metres.</summary>
	public float MaxHeight { get; }

	/// <summary>The most the waves push the surface sideways, in metres.</summary>
	public float MaxHorizontalDisplacement { get; }

	public bool IsCalm => MaxHeight <= 0.0f;

	public static WaterOceanWaves Build(in WaterOceanSettings settings)
	{
		return new WaterOceanWaves(BuildWaves(settings));
	}

	/// <summary>
	/// Each wave's phase at <paramref name="timeSeconds"/>, in radians from 0 to 2π. Worked out in double precision, so
	/// the waves move as smoothly after hours as after seconds; the shader receives these rather than the time.
	/// </summary>
	public void GetPhases(double timeSeconds, Span<float> phases)
	{
		if (phases.Length < _waves.Length)
		{
			throw new ArgumentException($"Phases needs room for {_waves.Length} waves.", nameof(phases));
		}

		for (var i = 0; i < _waves.Length; i++)
		{
			phases[i] = GetPhase(i, timeSeconds);
		}
	}

	public float GetPhase(int waveIndex, double timeSeconds)
	{
		var wave = _waves[waveIndex];
		var phase = ((wave.AngularFrequency * timeSeconds) + wave.PhaseOffset) % (2.0 * Math.PI);
		if (phase < 0.0)
		{
			phase += 2.0 * Math.PI;
		}

		return (float)phase;
	}

	/// <summary>
	/// Where the point of the calm sea at <paramref name="restPosition"/> is moved to at a time: the offset from its
	/// rest position at sea level, and the surface normal there.
	/// </summary>
	public Vector3 Displace(Vector2 restPosition, ReadOnlySpan<float> phases, out Vector3 normal)
	{
		Evaluate(restPosition, phases, out var offset, out _, out normal);

		return offset;
	}

	/// <summary>
	/// The surface above or below world position (<paramref name="position"/>.X, <paramref name="position"/>.Y) at a
	/// time. The waves push the surface sideways, so this searches for the point of the calm sea that ends up there,
	/// by Newton's method from the point itself.
	/// </summary>
	public WaterOceanSurface Sample(Vector2 position, double timeSeconds)
	{
		Span<float> phases = stackalloc float[WaveCount];
		GetPhases(timeSeconds, phases);

		return Sample(position, phases);
	}

	/// <summary><see cref="Sample(Vector2, double)"/> with phases from <see cref="GetPhases"/>.</summary>
	public WaterOceanSurface Sample(Vector2 position, ReadOnlySpan<float> phases)
	{
		var rest = position;
		Vector3 offset;
		Vector3 normal;
		for (var iteration = 0; iteration < SampleIterations; iteration++)
		{
			Evaluate(rest, phases, out offset, out var jacobian, out _);

			// The error is where the rest point lands minus where it should; the Jacobian of where it lands maps a step
			// of the rest point to a step of where it lands.
			var error = rest + new Vector2(offset.X, offset.Z) - position;
			var determinant = (jacobian.X * jacobian.W) - (jacobian.Y * jacobian.Z);
			if (MathF.Abs(determinant) < 1e-4f)
			{
				rest -= error;
				continue;
			}

			var stepX = ((jacobian.W * error.X) - (jacobian.Y * error.Y)) / determinant;
			var stepZ = ((jacobian.X * error.Y) - (jacobian.Z * error.X)) / determinant;
			rest -= new Vector2(stepX, stepZ);
		}

		Evaluate(rest, phases, out offset, out _, out normal);

		return new WaterOceanSurface(offset.Y, normal, rest);
	}

	/// <summary>
	/// The offset of the rest point, the Jacobian of where it lands along X and Z, as (dX/dx, dX/dz, dZ/dx, dZ/dz), and
	/// the normal of the moved surface there.
	/// </summary>
	private void Evaluate(
		Vector2 restPosition,
		ReadOnlySpan<float> phases,
		out Vector3 offset,
		out Vector4 jacobian,
		out Vector3 normal)
	{
		offset = Vector3.Zero;
		var sxx = 0.0f;
		var sxz = 0.0f;
		var szz = 0.0f;
		var slopeX = 0.0f;
		var slopeZ = 0.0f;
		for (var i = 0; i < _waves.Length; i++)
		{
			var wave = _waves[i];
			var theta = (wave.Wavenumber * Vector2.Dot(wave.Direction, restPosition)) - phases[i];
			var (sin, cos) = MathF.SinCos(theta);
			offset.X += wave.Direction.X * wave.HorizontalAmplitude * cos;
			offset.Z += wave.Direction.Y * wave.HorizontalAmplitude * cos;
			offset.Y += wave.Amplitude * sin;

			var horizontal = wave.Wavenumber * wave.HorizontalAmplitude * sin;
			sxx += horizontal * wave.Direction.X * wave.Direction.X;
			sxz += horizontal * wave.Direction.X * wave.Direction.Y;
			szz += horizontal * wave.Direction.Y * wave.Direction.Y;

			var vertical = wave.Wavenumber * wave.Amplitude * cos;
			slopeX += vertical * wave.Direction.X;
			slopeZ += vertical * wave.Direction.Y;
		}

		jacobian = new Vector4(1.0f - sxx, -sxz, -sxz, 1.0f - szz);

		// The moved surface's tangents along the rest point's X and Z, crossed.
		var tangentX = new Vector3(1.0f - sxx, slopeX, -sxz);
		var tangentZ = new Vector3(-sxz, slopeZ, 1.0f - szz);
		normal = Vector3.Normalize(Vector3.Cross(tangentZ, tangentX));
	}

	private static WaterOceanWave[] BuildWaves(in WaterOceanSettings settings)
	{
		var longest = float.IsFinite(settings.Wavelength) ? Math.Max(settings.Wavelength, MinWavelengthMeters) : 24.0f;
		var height = float.IsFinite(settings.WaveHeight) ? Math.Max(settings.WaveHeight, 0.0f) : 0.0f;
		var choppiness = float.IsFinite(settings.Choppiness) ? Math.Clamp(settings.Choppiness, 0.0f, 1.0f) : 0.0f;
		var direction = float.IsFinite(settings.DirectionDegrees) ? settings.DirectionDegrees : 0.0f;
		var spread = float.IsFinite(settings.DirectionSpreadDegrees)
			? Math.Clamp(settings.DirectionSpreadDegrees, 0.0f, 180.0f)
			: 0.0f;

		var wavelengths = new float[WaveCount];
		var wavelengthSum = 0.0f;
		for (var i = 0; i < WaveCount; i++)
		{
			wavelengths[i] = Math.Max(longest * MathF.Pow(WavelengthRatio, i), MinWavelengthMeters);
			wavelengthSum += wavelengths[i];
		}

		// Equally steep waves: each one's height in proportion to its length, together the settings' height.
		var amplitudes = new float[WaveCount];
		var steepnessSum = 0.0f;
		for (var i = 0; i < WaveCount; i++)
		{
			amplitudes[i] = height * wavelengths[i] / wavelengthSum;
			steepnessSum += (2.0f * MathF.PI / wavelengths[i]) * amplitudes[i];
		}

		// A wave pushes the surface sideways by up to its own height; crests fold over once the sideways push changes
		// faster than the surface, so the push is held below that.
		var horizontalScale = choppiness;
		if (steepnessSum > 0.0f)
		{
			horizontalScale = Math.Min(choppiness, MaxSteepness / steepnessSum);
		}

		var waves = new WaterOceanWave[WaveCount];
		for (var i = 0; i < WaveCount; i++)
		{
			var angle = (direction + (DirectionPattern[i] * spread)) * (MathF.PI / 180.0f);
			var wavenumber = 2.0f * MathF.PI / wavelengths[i];
			waves[i] = new WaterOceanWave(
				new Vector2(MathF.Sin(angle), MathF.Cos(angle)),
				wavenumber,
				amplitudes[i],
				amplitudes[i] * horizontalScale,
				MathF.Sqrt(Gravity * wavenumber),
				PhasePattern[i]);
		}

		return waves;
	}
}
