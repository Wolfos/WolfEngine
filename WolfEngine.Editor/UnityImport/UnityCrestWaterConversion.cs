using System.Numerics;
using System.Text.Json;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.UnityImport;

/// <summary>A river or lake made from a Crest spline.</summary>
/// <param name="Key">Identifies the spline across imports, for the entity's id: its Unity id, or its scene and name.</param>
internal sealed record UnityCrestBodyPlan(string Key, UnityWaterBodyPlan Body);

/// <summary>The ocean made from a Crest <c>OceanRenderer</c>.</summary>
/// <param name="SeaLevel">The calm sea's height, where the ocean's entity goes.</param>
internal sealed record UnityCrestOceanPlan(string Key, string Name, float SeaLevel, WaterOceanSettings Waves);

/// <summary>What a scene's Crest water becomes, and what could not carry over.</summary>
/// <param name="Skipped">Splines that make no water body, each with why.</param>
/// <param name="Approximations">What the conversion approximated or left out, one line per kind, naming the splines.</param>
internal sealed record UnityCrestWaterPlan(
	IReadOnlyList<UnityCrestBodyPlan> Bodies,
	UnityCrestOceanPlan? Ocean,
	IReadOnlyList<string> Skipped,
	IReadOnlyList<string> Approximations);

/// <summary>
/// Turns Crest 4 water into water bodies. Crest draws one surface at the ocean's sea level everywhere, and a spline with a
/// height input sets the surface's height over a ribbon along it, each point at its own height and
/// <c>radius × radiusMultiplier</c> wide, with the terrain hiding the surface wherever it is higher. So:
/// <list type="bullet">
/// <item>the ocean becomes an ocean body at the sea level, with waves fitted to its wave spectrum;</item>
/// <item>a spline with a height input becomes a river along its points, as wide as the ribbon, with the flow input's
/// velocities and the foam input's amounts, or a lake when it is level and still, whose outline is the ribbon's,
/// built the way Crest builds it;</item>
/// <item>a spline with no height input draws no surface of its own, and is skipped.</item>
/// </list>
/// See docs/water.md.
/// </summary>
internal static class UnityCrestWaterConversion
{
	/// <summary>Crest's flow velocity at a point without flow data, in metres per second.</summary>
	public const float DefaultFlowVelocity = 2.0f;

	/// <summary>Crest's foam amount at a point without foam data.</summary>
	public const float DefaultFoamAmount = 1.0f;

	/// <summary>Points within this height of each other make a level surface, which can be a lake.</summary>
	public const float LevelToleranceMeters = 0.05f;

	/// <summary>How far a lake's outline may stray from Crest's ribbon edge when its points are thinned, in metres.</summary>
	public const float OutlineToleranceMeters = 0.1f;

	/// <summary>Crest's wave spectra: octaves of wavelengths from 2⁻⁴ m, each twice the last.</summary>
	private const int SpectrumOctaves = 14;
	private const float SmallestWavelengthPowerOfTwo = -4.0f;
	private const float MinPowerLog = -8.0f;
	private const float Gravity = 9.81f;

	/// <summary>
	/// The ocean's waves' tilt to spread over at most this many degrees either side, since WolfEngine's eight waves fan
	/// out in a fixed pattern and a wider spread reads as a confused sea.
	/// </summary>
	private const float MaxSpreadDegrees = 90.0f;

	/// <summary>Normal map tiling, in metres; Crest's follows its level of detail, which has no counterpart.</summary>
	private const float NormalTilingMeters = 6.0f;

	/// <summary>
	/// The bodies, the ocean and what was skipped and approximated for <paramref name="export"/>. Give
	/// <paramref name="sceneLabel"/> for water from another scene than the imported one, such as a chunk streamed in with
	/// it: it is added to each body's name and key, since such scenes reuse names and object ids.
	/// </summary>
	public static UnityCrestWaterPlan Describe(UnityCrestWaterExport export, string? sceneLabel = null)
	{
		return Describe(export, sceneLabel, new SortedDictionary<string, List<string>>(StringComparer.Ordinal));
	}

	/// <summary>
	/// As <see cref="Describe(UnityCrestWaterExport, string?)"/>, collecting what was approximated into
	/// <paramref name="notes"/>, by kind, so the water of several scenes reports one line per kind. The plan's
	/// approximations are all of <paramref name="notes"/>; see <see cref="FormatApproximations"/>.
	/// </summary>
	public static UnityCrestWaterPlan Describe(
		UnityCrestWaterExport export,
		string? sceneLabel,
		IDictionary<string, List<string>> notes)
	{
		ArgumentNullException.ThrowIfNull(export);
		ArgumentNullException.ThrowIfNull(notes);

		var bodies = new List<UnityCrestBodyPlan>();
		var skipped = new List<string>();
		foreach (var spline in export.Splines)
		{
			var label = sceneLabel is null ? spline.Name : $"{spline.Name} ({sceneLabel})";
			var plan = DescribeSpline(spline, label, out var reason, notes);
			if (plan is null)
			{
				var where = sceneLabel is null ? string.Empty : $" in {sceneLabel}";
				skipped.Add($"Crest spline '{spline.Path ?? spline.Name}'{where}: {reason}");
				continue;
			}

			var id = spline.Id ?? spline.Path ?? spline.Name;
			var key = sceneLabel is null
				? $"crest:{id}"
				: $"crest:{sceneLabel}:{id}";
			bodies.Add(new UnityCrestBodyPlan(key, plan));
		}

		var ocean = DescribeOcean(export, notes);

		return new UnityCrestWaterPlan(bodies, ocean, skipped, FormatApproximations(notes));
	}

	/// <summary>One line per kind of approximation: the kind, then the names it applies to.</summary>
	public static IReadOnlyList<string> FormatApproximations(IEnumerable<KeyValuePair<string, List<string>>> notes)
	{
		ArgumentNullException.ThrowIfNull(notes);

		return notes
			.OrderBy(entry => entry.Key, StringComparer.Ordinal)
			.Select(entry => $"{entry.Key} ({string.Join(", ", entry.Value.Distinct(StringComparer.Ordinal))})")
			.ToList();
	}

	/// <summary>
	/// A river or lake for <paramref name="spline"/>, or null with <paramref name="reason"/> when it draws no surface of
	/// its own. <paramref name="notes"/> collects what was approximated, by kind, with the spline's name.
	/// </summary>
	public static UnityWaterBodyPlan? DescribeSpline(
		UnityCrestSplineExport spline,
		string name,
		out string reason,
		IDictionary<string, List<string>> notes)
	{
		ArgumentNullException.ThrowIfNull(spline);
		ArgumentNullException.ThrowIfNull(notes);

		if (spline.Active == false)
		{
			reason = "it is inactive";
			return null;
		}

		var height = spline.Inputs.FirstOrDefault(input => input.Kind == UnityCrestInputExport.HeightKind && input.Enabled);
		if (height is null)
		{
			var feeds = spline.Inputs
				.Where(input => input.Enabled)
				.Select(input => input.Kind)
				.Distinct(StringComparer.Ordinal)
				.ToList();
			reason = feeds.Count == 0
				? "it has no enabled inputs"
				: $"it has no height input, so it only feeds {string.Join(" and ", feeds)} to the water around it and draws no surface of its own";
			return null;
		}

		if (spline.Points.Count < 2)
		{
			reason = $"it has {spline.Points.Count} point{(spline.Points.Count == 1 ? string.Empty : "s")}; Crest needs two";
			return null;
		}

		var flow = spline.Inputs.FirstOrDefault(input => input.Kind == UnityCrestInputExport.FlowKind && input.Enabled);
		var foam = spline.Inputs.FirstOrDefault(input => input.Kind == UnityCrestInputExport.FoamKind && input.Enabled);
		var radius = height.OverrideSplineSettings ? height.Radius : spline.Radius;
		NoteInputs(spline, name, flow, foam, notes);

		var positions = spline.Points.Select(point => point.GetPosition()).ToArray();
		var multipliers = spline.Points.Select(point => point.RadiusMultiplier ?? 1.0f).ToArray();
		var minHeight = positions.Min(position => position.Y);
		var maxHeight = positions.Max(position => position.Y);
		var still = flow is null || spline.Points.All(point => (point.FlowVelocity ?? DefaultFlowVelocity) == 0.0f);
		if (still && maxHeight - minHeight <= LevelToleranceMeters)
		{
			var lake = DescribeLake(spline, name, positions, multipliers, radius);
			if (lake is not null)
			{
				reason = string.Empty;
				return lake;
			}

			Note(notes, "level splines whose ribbon crosses itself are rivers without flow, not lakes", name);
		}

		var points = new WaterBodyPoint[positions.Length];
		for (var i = 0; i < positions.Length; i++)
		{
			var point = spline.Points[i];
			var width = radius * multipliers[i];
			points[i] = new WaterBodyPoint
			{
				Position = positions[i] + GetCentreShift(positions, i, spline.Closed, spline.Offset, width),
				Width = Math.Max(width, 0.0f),
				FlowSpeed = flow is null ? 0.0f : point.FlowVelocity ?? DefaultFlowVelocity,
				Foam = foam is null ? 0.0f : Math.Clamp(point.FoamAmount ?? DefaultFoamAmount, 0.0f, 1.0f)
			};
		}

		if (spline.Closed && points.Length > 2)
		{
			points = [.. points, points[0]];
		}

		// Crest flows against the points where velocities are negative; a river runs from its first point.
		if (points.Average(point => point.FlowSpeed) < 0.0f)
		{
			Array.Reverse(points);
			for (var i = 0; i < points.Length; i++)
			{
				points[i].FlowSpeed = -points[i].FlowSpeed;
			}
		}

		if (points.Any(point => point.FlowSpeed < 0.0f))
		{
			Note(notes, "flow against the river's direction on part of it, kept as negative flow speed", name);
		}

		reason = string.Empty;
		return new UnityWaterBodyPlan(name, WaterBodyKind.River, points, Vector3.Zero, null);
	}

	/// <summary>
	/// The ocean, or null when the scene has no active <c>OceanRenderer</c>. Its waves are fitted to the wave shapes that
	/// move the whole ocean: as much energy as their spectra give at their wind speeds, with the longest wave near the
	/// spectrum's longest energetic octave.
	/// </summary>
	public static UnityCrestOceanPlan? DescribeOcean(UnityCrestWaterExport export, IDictionary<string, List<string>> notes)
	{
		ArgumentNullException.ThrowIfNull(export);
		ArgumentNullException.ThrowIfNull(notes);

		var ocean = export.Ocean;
		if (ocean is null || ocean.Active == false)
		{
			return null;
		}

		var spectra = export.Spectra.ToDictionary(spectrum => spectrum.Path, StringComparer.Ordinal);
		var octaveEnergy = new double[SpectrumOctaves];
		var strongest = (Energy: 0.0, Shape: (UnityCrestInputExport?)null, Spectrum: (UnityCrestSpectrumExport?)null);
		foreach (var shape in export.Waves)
		{
			if (shape.Enabled == false || shape.Spectrum is null || spectra.TryGetValue(shape.Spectrum, out var spectrum) == false)
			{
				continue;
			}

			var windKmh = shape.OverrideGlobalWindSpeed ? shape.WindSpeedKmh : ocean.GlobalWindSpeedKmh;
			var energy = 0.0;
			for (var octave = 0; octave < SpectrumOctaves; octave++)
			{
				var amplitude = GetOctaveAmplitude(spectrum, octave, windKmh / 3.6f) * shape.Weight;
				octaveEnergy[octave] += amplitude * amplitude;
				energy += amplitude * amplitude;
			}

			if (energy > strongest.Energy)
			{
				strongest = (energy, shape, spectrum);
			}
		}

		var settings = new WaterOceanSettings { WaveHeight = 0.0f };
		if (strongest.Shape is not null && strongest.Spectrum is not null)
		{
			// The longest octave with a quarter of the strongest octave's amplitude sets the longest wave, at the middle
			// of its octave.
			var peak = octaveEnergy.Max();
			var longest = 0;
			for (var octave = 0; octave < SpectrumOctaves; octave++)
			{
				if (octaveEnergy[octave] >= peak / 16.0)
				{
					longest = octave;
				}
			}

			settings.Wavelength = MathF.Pow(2.0f, SmallestWavelengthPowerOfTwo + longest) * MathF.Sqrt(2.0f);

			// As much variance as the spectrum: a sum of sines of amplitude a varies by Σa²/2.
			var variance = octaveEnergy.Sum() * 0.5;
			var unit = WaterOceanWaves.Build(new WaterOceanSettings { WaveHeight = 1.0f, Wavelength = settings.Wavelength });
			var unitVariance = unit.Waves.Sum(wave => (double)wave.Amplitude * wave.Amplitude) * 0.5;
			settings.WaveHeight = unitVariance > 0.0 ? (float)Math.Sqrt(variance / unitVariance) : 0.0f;
			settings.DirectionDegrees = NormalizeDegrees(90.0f - strongest.Shape.HeadingDegrees);
			settings.DirectionSpreadDegrees = Math.Clamp(strongest.Spectrum.WaveDirectionVariance, 0.0f, MaxSpreadDegrees);
			settings.Choppiness = Math.Clamp(strongest.Spectrum.Chop * 0.5f, 0.0f, 1.0f);
			Note(notes, "the ocean's FFT waves are eight Gerstner waves with the spectrum's energy and longest wavelength", ocean.Name);
			if (Math.Abs(strongest.Spectrum.GravityScale - 1.0f) > 1e-3f)
			{
				Note(notes, "spectrum gravity scales are not converted; waves move at deep-water speed", ocean.Name);
			}
		}
		else
		{
			Note(notes, "no wave shape moves the ocean, so it is calm", ocean.Name);
		}

		return new UnityCrestOceanPlan($"crest:{ocean.Id ?? ocean.Path ?? ocean.Name}", ocean.Name, ocean.SeaLevel, settings);
	}

	/// <summary>
	/// The Water material for Crest's ocean material, which Crest draws all of its water with. Crest's base scatter colour
	/// is the light the water scatters, and its depth fog density the light it absorbs per metre.
	/// </summary>
	public static UnityWaterMaterialPlan DescribeMaterial(string name, IReadOnlyDictionary<string, JsonElement> properties)
	{
		ArgumentNullException.ThrowIfNull(properties);

		var scatter = ReadColor(properties, "_ScatterColourBase") ?? new Vector3(0.016f, 0.031f, 0.04f);
		var absorption = ReadColor(properties, "_DepthFogDensity") ?? new Vector3(0.33f, 0.23f, 0.37f);
		var smoothness = ReadFloat(properties, "_Smoothness") ?? 0.8f;
		var normalStrength = ReadFloat(properties, "_NormalsStrengthOverall") ?? ReadFloat(properties, "_NormalsStrength") ?? 0.5f;
		var water = new WaterMaterialSettings
		{
			AbsorptionPerMeter = absorption,
			FoamAmount = 1.0f,
			NormalTilingMeters = NormalTilingMeters,
			RefractionStrength = 0.03f,
			ShoreFadeMeters = 0.3f,
			FlowNormalStrength = 0.5f
		};

		return new UnityWaterMaterialPlan(
			name,
			scatter,
			water,
			Math.Clamp(normalStrength, 0.0f, 1.0f),
			Math.Clamp(1.0f - smoothness, 0.02f, 1.0f),
			ReadPath(properties, "_TextureNormals"),
			ReadPath(properties, "_TextureFoam"),
			[
				"Crest's subsurface scattering, caustics, foam bubbles and distance smoothness have no counterpart",
				$"normal map tiling is {NormalTilingMeters} m; Crest's follows its level of detail"
			]);
	}

	/// <summary>
	/// The amplitude of one octave of <paramref name="spectrum"/> at <paramref name="windSpeed"/> metres per second, as
	/// Crest's <c>OceanWaveSpectrum.GetAmplitude</c> gives it for one wave per octave, without its Gerstner boost.
	/// </summary>
	public static double GetOctaveAmplitude(UnityCrestSpectrumExport spectrum, int octave, float windSpeed)
	{
		ArgumentNullException.ThrowIfNull(spectrum);

		if (octave < 0 || octave >= spectrum.PowerLog.Length)
		{
			return 0.0;
		}

		var disabled = octave < spectrum.PowerDisabled.Length && spectrum.PowerDisabled[octave] != 0;
		var powerLog = disabled ? MinPowerLog : spectrum.PowerLog[octave];
		if (powerLog <= MinPowerLog)
		{
			return 0.0;
		}

		var wavelength = Math.Pow(2.0, SmallestWavelengthPowerOfTwo + octave);
		var omegaLow = Math.Sqrt(Gravity * 2.0 * Math.PI / wavelength);
		var omegaHigh = Math.Sqrt(Gravity * 2.0 * Math.PI / (2.0 * wavelength));
		var power = Math.Pow(10.0, powerLog);

		// Crest's empirical wind term: waves much longer than the wind can raise die off.
		var gravity = spectrum.GravityScale * Gravity;
		var peakOmega = 0.87 * gravity / Math.Max(windSpeed, 0.01f);
		var omega = Math.Sqrt(gravity * 2.0 * Math.PI / wavelength);
		power *= Math.Exp(-1.291 * Math.Pow(peakOmega / omega, 4.0));

		return Math.Sqrt(2.0 * power * (omegaLow - omegaHigh)) * spectrum.Multiplier;
	}

	/// <summary>
	/// The edges of the ribbon Crest draws along a spline, sampled the way Crest's <c>ShapeGerstnerSplineHandling</c>
	/// samples it: a cubic curve through the points, every <c>16 / 2^(subdivisions + 1)</c> metres, each side offset by
	/// its share of the radius times the smoothly interpolated multiplier, with backtracking points held and the edges
	/// smoothed five times.
	/// </summary>
	public static (Vector3[] Left, Vector3[] Right) BuildRibbon(
		IReadOnlyList<Vector3> points,
		IReadOnlyList<float> radiusMultipliers,
		float radius,
		string offset,
		bool closed,
		int subdivisions)
	{
		ArgumentNullException.ThrowIfNull(points);
		ArgumentNullException.ThrowIfNull(radiusMultipliers);

		var count = points.Count;
		if (count < 2)
		{
			return ([], []);
		}

		var hullPointCount = closed && count > 2 ? count + 1 : count;
		var hull = BuildCubicHull(points, hullPointCount, closed);

		var lengthEstimate = 0.0f;
		for (var i = 1; i < hullPointCount; i++)
		{
			lengthEstimate += Vector3.Distance(points[i % count], points[i - 1]);
		}

		lengthEstimate = Math.Max(lengthEstimate, 1.0f);
		var spacing = 16.0f / MathF.Pow(2.0f, subdivisions + 1);
		var sampleCount = Math.Max(2, (int)MathF.Ceiling(lengthEstimate / spacing));
		var onSpline = new Vector3[sampleCount];
		var multipliers = new float[sampleCount];
		onSpline[0] = hull[0];
		multipliers[0] = radiusMultipliers[0];
		for (var i = 1; i < sampleCount; i++)
		{
			var t = i / (float)(sampleCount - 1);
			onSpline[i] = InterpolateCubic(hullPointCount, hull, t);

			// Crest spreads point data over the user's points, not the closing segment.
			var scaled = t * (count - 1.0f);
			var index = Math.Min((int)MathF.Floor(scaled), count - 1);
			var alpha = scaled - index;
			var next = Math.Min(index + 1, count - 1);
			multipliers[i] = radiusMultipliers[index] + ((radiusMultipliers[next] - radiusMultipliers[index]) * SmoothStep(alpha));
		}

		var (radiusLeft, radiusRight) = offset switch
		{
			"Left" => (radius, 0.0f),
			"Right" => (0.0f, radius),
			_ => (radius * 0.5f, radius * 0.5f)
		};

		var left = new Vector3[sampleCount];
		var right = new Vector3[sampleCount];
		for (var i = 0; i < sampleCount; i++)
		{
			var before = i - 1;
			var after = i + 1;
			if (closed)
			{
				before = before < 0 ? before + sampleCount : before;
				after %= sampleCount;
			}
			else
			{
				before = Math.Max(before, 0);
				after = Math.Min(after, sampleCount - 1);
			}

			var tangent = onSpline[after] - onSpline[before];
			var normal = new Vector3(tangent.Z, 0.0f, -tangent.X);
			normal = normal.LengthSquared() > 1e-12f ? Vector3.Normalize(normal) : Vector3.UnitX;
			left[i] = onSpline[i] - (normal * (radiusLeft * multipliers[i]));
			right[i] = onSpline[i] + (normal * (radiusRight * multipliers[i]));
		}

		if (closed)
		{
			var middle = Vector3.Lerp(right[0], right[^1], 0.5f);
			right[0] = middle;
			right[^1] = middle;
		}

		left = ResolveOverlaps(left, onSpline);
		right = ResolveOverlaps(right, onSpline);
		Smooth(left);
		Smooth(right);

		return (left, right);
	}

	/// <summary>Whether a closed polygon in XZ has no two edges that cross, other than neighbours meeting at a corner.</summary>
	public static bool IsSimple(IReadOnlyList<Vector2> polygon)
	{
		ArgumentNullException.ThrowIfNull(polygon);

		var count = polygon.Count;
		if (count < 3)
		{
			return false;
		}

		for (var i = 0; i < count; i++)
		{
			var a = polygon[i];
			var b = polygon[(i + 1) % count];
			for (var j = i + 2; j < count; j++)
			{
				if (i == 0 && j == count - 1)
				{
					continue;
				}

				if (SegmentsCross(a, b, polygon[j], polygon[(j + 1) % count]))
				{
					return false;
				}
			}
		}

		return true;
	}

	private static UnityWaterBodyPlan? DescribeLake(
		UnityCrestSplineExport spline,
		string name,
		Vector3[] positions,
		float[] multipliers,
		float radius)
	{
		var (left, right) = BuildRibbon(positions, multipliers, radius, spline.Offset, spline.Closed, spline.Subdivisions);
		if (left.Length < 2)
		{
			return null;
		}

		List<Vector2> outline;
		if (spline.Closed)
		{
			// A closed ribbon is a ring; the lake fills its outer edge.
			var leftLoop = left.Select(ToXz).ToList();
			var rightLoop = right.Select(ToXz).ToList();
			outline = MathF.Abs(SignedArea(leftLoop)) >= MathF.Abs(SignedArea(rightLoop)) ? leftLoop : rightLoop;
		}
		else
		{
			outline = left.Select(ToXz).Concat(right.Reverse().Select(ToXz)).ToList();
		}

		outline = Simplify(RemoveDuplicates(outline), OutlineToleranceMeters);
		if (outline.Count < 3 || IsSimple(outline) == false)
		{
			return null;
		}

		var height = positions.Average(position => position.Y);
		var points = outline
			.Select(point => new WaterBodyPoint { Position = new Vector3(point.X, 0.0f, point.Y), FlowSpeed = 0.0f })
			.ToArray();

		return new UnityWaterBodyPlan(name, WaterBodyKind.Lake, points, new Vector3(0.0f, height, 0.0f), null);
	}

	private static void NoteInputs(
		UnityCrestSplineExport spline,
		string name,
		UnityCrestInputExport? flow,
		UnityCrestInputExport? foam,
		IDictionary<string, List<string>> notes)
	{
		foreach (var input in spline.Inputs.Where(input => input.Enabled && input.Kind == UnityCrestInputExport.WavesKind))
		{
			var spectrum = input.Spectrum is null ? "its spectrum" : Path.GetFileNameWithoutExtension(input.Spectrum);
			Note(notes, $"local {spectrum} waves on rivers and lakes are not drawn; the water material's ripples stand in", name);
		}

		if (foam is null && spline.Points.Any(point => point.FoamAmount is > 0.0f))
		{
			Note(notes, "per-point foam without a foam input is not used, as in Crest", name);
		}

		if (flow is not null && spline.Points.Any(point => point.FlowVelocity is null))
		{
			Note(notes, $"points without flow data flow at Crest's default {DefaultFlowVelocity} m/s", name);
		}

		if (spline.Inputs.Any(input => input.Enabled && input.Kind == "other"))
		{
			Note(notes, "other Crest inputs on splines are not converted", name);
		}
	}

	/// <summary>
	/// How far a point moves to the centre of Crest's ribbon: none for a centred ribbon, and half the width toward the
	/// side a left or right ribbon lies on, across the points' horizontal direction.
	/// </summary>
	private static Vector3 GetCentreShift(Vector3[] positions, int index, bool closed, string offset, float width)
	{
		if (offset != "Left" && offset != "Right")
		{
			return Vector3.Zero;
		}

		var count = positions.Length;
		var before = closed ? (index - 1 + count) % count : Math.Max(index - 1, 0);
		var after = closed ? (index + 1) % count : Math.Min(index + 1, count - 1);
		var tangent = positions[after] - positions[before];
		var normal = new Vector3(tangent.Z, 0.0f, -tangent.X);
		if (normal.LengthSquared() < 1e-12f)
		{
			return Vector3.Zero;
		}

		normal = Vector3.Normalize(normal);

		return offset == "Left" ? normal * (-0.5f * width) : normal * (0.5f * width);
	}

	/// <summary>Crest's <c>GenerateCubicSplineHull</c>: each segment's two points and two tangent handles.</summary>
	private static Vector3[] BuildCubicHull(IReadOnlyList<Vector3> points, int hullPointCount, bool closed)
	{
		const float tangentScale = 0.39f;
		var count = points.Count;
		var hull = new Vector3[((hullPointCount - 1) * 3) + 1];
		for (var i = 0; i < hull.Length; i++)
		{
			var index = (i / 3) % count;
			var next = (index + 1) % count;
			var segmentLength = (points[next] - points[index]).Length();
			if (i % 3 == 0)
			{
				hull[i] = points[index];
			}
			else if (i % 3 == 1)
			{
				var tangent = SafeNormalize(Tangent(points, index, closed)) * segmentLength;
				hull[i] = points[index] + (tangentScale * tangent);
				if (i == 1 && closed == false)
				{
					tangent = Tangent(points, index + 1, closed);
					var toNext = SafeNormalize(points[index + 1] - points[index]);
					var nearest = Vector3.Dot(tangent, toNext) * toNext;
					tangent += 2.0f * (nearest - tangent);
					tangent = SafeNormalize(tangent) * segmentLength;
					hull[i] = points[index] + (tangentScale * tangent);
				}
			}
			else
			{
				var tangent = SafeNormalize(Tangent(points, next, closed)) * segmentLength;
				hull[i] = points[next] - (tangentScale * tangent);
				if (i == hull.Length - 2 && closed == false)
				{
					var previous = next - 1;
					tangent = Tangent(points, previous, closed);
					var toPrevious = SafeNormalize(points[previous] - points[next]);
					var nearest = Vector3.Dot(tangent, toPrevious) * toPrevious;
					tangent += 2.0f * (nearest - tangent);
					tangent = SafeNormalize(tangent) * segmentLength;
					hull[i] = points[next] - (tangentScale * tangent);
				}
			}
		}

		return hull;
	}

	/// <summary>The mean of the segments either side of a point, as Crest's <c>TangentAfter</c> and <c>TangentBefore</c>.</summary>
	private static Vector3 Tangent(IReadOnlyList<Vector3> points, int index, bool closed)
	{
		var count = points.Count;
		var before = index - 1;
		if (before < 0 && closed)
		{
			before += count;
		}

		var after = index + 1;
		if (after >= count && closed)
		{
			after -= count;
		}

		var tangent = Vector3.Zero;
		var weight = 0.0f;
		if (before >= 0)
		{
			tangent += points[index] - points[before];
			weight += 1.0f;
		}

		if (after < count)
		{
			tangent += points[after] - points[index];
			weight += 1.0f;
		}

		return weight > 0.0f ? tangent / weight : Vector3.Zero;
	}

	private static Vector3 InterpolateCubic(int pointCount, Vector3[] hull, float t)
	{
		var scaled = t * (pointCount - 1.0f);
		var segment = (int)MathF.Floor(scaled);
		var alpha = scaled - segment;
		if (segment >= pointCount - 1)
		{
			segment = pointCount - 2;
			alpha = 1.0f;
		}

		var i = segment * 3;
		var inverse = 1.0f - alpha;

		return (inverse * inverse * inverse * hull[i]) +
		       (3.0f * alpha * inverse * inverse * hull[i + 1]) +
		       (3.0f * alpha * alpha * inverse * hull[i + 2]) +
		       (alpha * alpha * alpha * hull[i + 3]);
	}

	/// <summary>Crest's <c>ResolveOverlaps</c>: an edge point that moves backwards along the spline holds the last good one.</summary>
	private static Vector3[] ResolveOverlaps(Vector3[] edge, Vector3[] onSpline)
	{
		if (edge.Length < 2)
		{
			return edge;
		}

		var resolved = new Vector3[edge.Length];
		resolved[0] = edge[0];
		var lastGood = edge[1];
		for (var i = 1; i < edge.Length; i++)
		{
			var splineStep = onSpline[i] - onSpline[i - 1];
			var edgeStep = edge[i] - lastGood;
			splineStep.Y = 0.0f;
			edgeStep.Y = 0.0f;
			if (Vector3.Dot(edgeStep, splineStep) > 0.0f)
			{
				resolved[i] = edge[i];
				lastGood = edge[i];
			}
			else
			{
				resolved[i] = new Vector3(lastGood.X, edge[i].Y, lastGood.Z);
			}
		}

		return resolved;
	}

	private static void Smooth(Vector3[] edge)
	{
		var scratch = new Vector3[edge.Length];
		for (var iteration = 0; iteration < 5; iteration++)
		{
			for (var i = 1; i < edge.Length - 1; i++)
			{
				scratch[i] = 0.5f * (edge[i - 1] + edge[i + 1]);
			}

			for (var i = 1; i < edge.Length - 1; i++)
			{
				edge[i] = scratch[i];
			}
		}
	}

	private static List<Vector2> RemoveDuplicates(List<Vector2> polygon)
	{
		var result = new List<Vector2>(polygon.Count);
		foreach (var point in polygon)
		{
			if (result.Count == 0 || Vector2.DistanceSquared(result[^1], point) > 1e-6f)
			{
				result.Add(point);
			}
		}

		while (result.Count > 1 && Vector2.DistanceSquared(result[0], result[^1]) <= 1e-6f)
		{
			result.RemoveAt(result.Count - 1);
		}

		return result;
	}

	/// <summary>Douglas–Peucker on a closed polygon, split at its first point and the point farthest from it.</summary>
	private static List<Vector2> Simplify(List<Vector2> polygon, float tolerance)
	{
		if (polygon.Count < 4)
		{
			return polygon;
		}

		var far = 0;
		var farDistance = 0.0f;
		for (var i = 1; i < polygon.Count; i++)
		{
			var distance = Vector2.DistanceSquared(polygon[0], polygon[i]);
			if (distance > farDistance)
			{
				far = i;
				farDistance = distance;
			}
		}

		var keep = new bool[polygon.Count + 1];
		keep[0] = true;
		keep[far] = true;
		keep[polygon.Count] = true;
		var ring = polygon.Append(polygon[0]).ToList();
		SimplifyRange(ring, 0, far, tolerance, keep);
		SimplifyRange(ring, far, polygon.Count, tolerance, keep);

		var result = new List<Vector2>();
		for (var i = 0; i < polygon.Count; i++)
		{
			if (keep[i])
			{
				result.Add(polygon[i]);
			}
		}

		return result;
	}

	private static void SimplifyRange(List<Vector2> points, int first, int last, float tolerance, bool[] keep)
	{
		if (last - first < 2)
		{
			return;
		}

		var worst = -1;
		var worstDistance = tolerance;
		for (var i = first + 1; i < last; i++)
		{
			var distance = DistanceToSegment(points[i], points[first], points[last]);
			if (distance > worstDistance)
			{
				worst = i;
				worstDistance = distance;
			}
		}

		if (worst < 0)
		{
			return;
		}

		keep[worst] = true;
		SimplifyRange(points, first, worst, tolerance, keep);
		SimplifyRange(points, worst, last, tolerance, keep);
	}

	private static float DistanceToSegment(Vector2 point, Vector2 a, Vector2 b)
	{
		var segment = b - a;
		var lengthSquared = segment.LengthSquared();
		if (lengthSquared < 1e-12f)
		{
			return Vector2.Distance(point, a);
		}

		var t = Math.Clamp(Vector2.Dot(point - a, segment) / lengthSquared, 0.0f, 1.0f);

		return Vector2.Distance(point, a + (segment * t));
	}

	private static bool SegmentsCross(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
	{
		var d1 = Cross(d - c, a - c);
		var d2 = Cross(d - c, b - c);
		var d3 = Cross(b - a, c - a);
		var d4 = Cross(b - a, d - a);

		return ((d1 > 0.0f && d2 < 0.0f) || (d1 < 0.0f && d2 > 0.0f)) &&
		       ((d3 > 0.0f && d4 < 0.0f) || (d3 < 0.0f && d4 > 0.0f));
	}

	private static float Cross(Vector2 a, Vector2 b)
	{
		return (a.X * b.Y) - (a.Y * b.X);
	}

	private static float SignedArea(IReadOnlyList<Vector2> polygon)
	{
		var area = 0.0f;
		for (var i = 0; i < polygon.Count; i++)
		{
			area += Cross(polygon[i], polygon[(i + 1) % polygon.Count]);
		}

		return area * 0.5f;
	}

	private static Vector2 ToXz(Vector3 point)
	{
		return new Vector2(point.X, point.Z);
	}

	private static Vector3 SafeNormalize(Vector3 value)
	{
		return value.LengthSquared() > 1e-12f ? Vector3.Normalize(value) : Vector3.Zero;
	}

	private static float SmoothStep(float t)
	{
		var clamped = Math.Clamp(t, 0.0f, 1.0f);

		return clamped * clamped * (3.0f - (2.0f * clamped));
	}

	private static float NormalizeDegrees(float degrees)
	{
		var wrapped = degrees % 360.0f;

		return wrapped < 0.0f ? wrapped + 360.0f : wrapped;
	}

	private static void Note(IDictionary<string, List<string>> notes, string kind, string name)
	{
		if (notes.TryGetValue(kind, out var names) == false)
		{
			names = [];
			notes.Add(kind, names);
		}

		names.Add(name);
	}

	private static Vector3? ReadColor(IReadOnlyDictionary<string, JsonElement> properties, string name)
	{
		if (properties.TryGetValue(name, out var value) == false ||
		    value.ValueKind != JsonValueKind.Array ||
		    value.GetArrayLength() < 3)
		{
			return null;
		}

		return new Vector3(value[0].GetSingle(), value[1].GetSingle(), value[2].GetSingle());
	}

	private static float? ReadFloat(IReadOnlyDictionary<string, JsonElement> properties, string name)
	{
		if (properties.TryGetValue(name, out var value) == false || value.ValueKind != JsonValueKind.Number)
		{
			return null;
		}

		return value.GetSingle();
	}

	private static string? ReadPath(IReadOnlyDictionary<string, JsonElement> properties, string name)
	{
		if (properties.TryGetValue(name, out var value) == false || value.ValueKind != JsonValueKind.String)
		{
			return null;
		}

		return value.GetString();
	}
}
