using System.Numerics;
using System.Text.Json;

namespace WolfEngine.Editor.UnityImport;

/// <summary>
/// The water a scene draws with Crest 4, as the exporter's <c>CrestWaterExporter</c> writes it: the ocean, the wave
/// shapes that move all of it, the splines that raise its surface into rivers and lakes, and the wave spectra they use.
/// Everything is in Unity's space, which is WolfEngine's: both are left-handed with +Y up and +Z forward, in metres.
/// </summary>
public sealed class UnityCrestWaterExport
{
	public int FormatVersion { get; set; }

	/// <summary>The scene's <c>OceanRenderer</c>; null without one.</summary>
	public UnityCrestOceanExport? Ocean { get; set; }

	/// <summary>Wave shapes not on a spline, which move the whole ocean.</summary>
	public List<UnityCrestInputExport> Waves { get; set; } = [];
	public List<UnityCrestSplineExport> Splines { get; set; } = [];
	public List<UnityCrestSpectrumExport> Spectra { get; set; } = [];

	public bool IsEmpty => Ocean is null && Splines.Count == 0;
}

public sealed class UnityCrestOceanExport
{
	public string? Id { get; set; }
	public string Name { get; set; } = string.Empty;
	public string? Path { get; set; }
	public bool Active { get; set; } = true;

	/// <summary>The height of the calm sea: the ocean object's world Y.</summary>
	public float SeaLevel { get; set; }

	/// <summary>The wind wave shapes use unless they override it, in kilometres per hour.</summary>
	public float GlobalWindSpeedKmh { get; set; } = 10.0f;

	/// <summary>The ocean material's Unity path. Crest draws every river and lake with it too.</summary>
	public string? Material { get; set; }

	/// <summary>The ocean material's colours (linear RGBA), floats and texture paths, by Crest property name.</summary>
	public Dictionary<string, JsonElement> MaterialProperties { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>A Crest spline: points in world space, and the inputs on its object that draw something along it.</summary>
public sealed class UnityCrestSplineExport
{
	public string? Id { get; set; }
	public string Name { get; set; } = string.Empty;

	/// <summary>The spline object's path in the scene hierarchy, for reports.</summary>
	public string? Path { get; set; }

	/// <summary>Whether the object is active in the hierarchy and the spline enabled.</summary>
	public bool Active { get; set; } = true;
	public bool Closed { get; set; }

	/// <summary><c>Center</c>, <c>Left</c> or <c>Right</c>: where the ribbon lies against the points.</summary>
	public string Offset { get; set; } = "Center";

	/// <summary>The ribbon's full width in metres, before each point's radius multiplier.</summary>
	public float Radius { get; set; } = 20.0f;
	public int Subdivisions { get; set; } = 1;
	public List<UnityCrestInputExport> Inputs { get; set; } = [];
	public List<UnityCrestPointExport> Points { get; set; } = [];
}

/// <summary>A Crest input or wave shape.</summary>
public sealed class UnityCrestInputExport
{
	public const string HeightKind = "height";
	public const string FlowKind = "flow";
	public const string FoamKind = "foam";
	public const string WavesKind = "waves";

	public string Type { get; set; } = string.Empty;

	/// <summary><see cref="HeightKind"/>, <see cref="FlowKind"/>, <see cref="FoamKind"/>, <see cref="WavesKind"/> or <c>other</c>.</summary>
	public string Kind { get; set; } = string.Empty;

	/// <summary>Whether the component is enabled and its object active in the hierarchy.</summary>
	public bool Enabled { get; set; } = true;

	/// <summary>Whether the input uses its own <see cref="Radius"/> instead of the spline's.</summary>
	public bool OverrideSplineSettings { get; set; }
	public float Radius { get; set; } = 20.0f;
	public float FeatherWidth { get; set; }

	/// <summary>Wave shapes only: the spectrum's Unity path.</summary>
	public string? Spectrum { get; set; }
	public float Weight { get; set; } = 1.0f;
	public string? BlendMode { get; set; }

	/// <summary>Wave shapes only: the waves' heading in degrees, 0 toward +X and 90 toward +Z.</summary>
	public float HeadingDegrees { get; set; }
	public bool OverrideGlobalWindSpeed { get; set; }
	public float WindSpeedKmh { get; set; } = 20.0f;
}

/// <summary>A spline point with the per-point data it has; null where it has none and Crest uses the input's default.</summary>
public sealed class UnityCrestPointExport
{
	public float[] Position { get; set; } = [0.0f, 0.0f, 0.0f];
	public float? RadiusMultiplier { get; set; }
	public float? FlowVelocity { get; set; }
	public float? FoamAmount { get; set; }
	public float? WaveWeight { get; set; }

	public Vector3 GetPosition() => UnitySpace.ToVector3(Position);
}

/// <summary>
/// A Crest wave spectrum: log10 of the power in each octave of wavelengths, from 2⁻⁴ m up, which octaves are off, and the
/// scales Crest applies.
/// </summary>
public sealed class UnityCrestSpectrumExport
{
	public string Path { get; set; } = string.Empty;
	public float[] PowerLog { get; set; } = [];
	public int[] PowerDisabled { get; set; } = [];
	public float[] ChopScales { get; set; } = [];
	public float Multiplier { get; set; } = 1.0f;
	public float GravityScale { get; set; } = 1.0f;
	public float SmallWavelengthMultiplier { get; set; } = 1.0f;
	public float Chop { get; set; } = 1.6f;
	public float WaveDirectionVariance { get; set; } = 90.0f;
}

/// <summary>
/// The Crest water of scenes loaded together with an exported scene, such as an open world's streamed chunks, as the
/// exporter's <c>CrestWaterExporter.ExportScenes</c> writes it.
/// </summary>
internal sealed class UnityCrestWaterFile
{
	private static readonly JsonSerializerOptions SerializerOptions = new()
	{
		PropertyNameCaseInsensitive = true
	};

	public int FormatVersion { get; set; }
	public List<UnityCrestSceneWaterExport> Scenes { get; set; } = [];

	public static UnityCrestWaterFile Load(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);

		return JsonSerializer.Deserialize<UnityCrestWaterFile>(File.ReadAllText(path), SerializerOptions)
			?? throw new InvalidDataException($"'{path}' is empty.");
	}
}

internal sealed class UnityCrestSceneWaterExport
{
	public string ScenePath { get; set; } = string.Empty;
	public UnityCrestWaterExport CrestWater { get; set; } = new();
}
