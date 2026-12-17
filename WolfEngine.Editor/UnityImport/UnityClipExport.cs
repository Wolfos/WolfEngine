using System.Text.Json;

namespace WolfEngine.Editor.UnityImport;

/// <summary>
/// <c>clips.json</c>: the clips a Unity project baked with the exporter's <c>ClipBaker</c>. Each one is a
/// <see cref="UnityClipExport"/> in its own file under <c>clips/</c>.
/// </summary>
public sealed class UnityClipIndexExport
{
	public const int SupportedFormatVersion = 1;
	public const string FileName = "clips.json";

	public int FormatVersion { get; set; }
	public string UnityVersion { get; set; } = string.Empty;

	/// <summary>Everything the bake could not carry over, per clip.</summary>
	public List<string> Warnings { get; set; } = [];

	/// <summary>Every bake: each clip once per rig it was baked onto.</summary>
	public List<UnityClipIndexEntry> Clips { get; set; } = [];

	/// <summary>
	/// The clips baked onto the rig <paramref name="rigKey"/>, by the key controllers refer to each clip by
	/// (<see cref="UnityClipIndexEntry.SourceKey"/>): source key to bake key. A controller converted for that rig's skeleton
	/// plays these bakes.
	/// </summary>
	public IReadOnlyDictionary<string, string> GetBakesOnRig(string rigKey)
	{
		ArgumentNullException.ThrowIfNull(rigKey);

		var bakes = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var clip in Clips)
		{
			if (string.Equals(clip.RigKey, rigKey, StringComparison.Ordinal) == false) continue;

			bakes.TryAdd(clip.SourceKey, clip.Key);
		}

		return bakes;
	}

	/// <summary>Reads the export folder's <c>clips.json</c>, or returns null when it has none.</summary>
	public static UnityClipIndexExport? TryLoad(string exportFolder)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(exportFolder);

		var path = Path.Combine(exportFolder, FileName);
		if (File.Exists(path) == false) return null;

		var index = JsonSerializer.Deserialize<UnityClipIndexExport>(File.ReadAllText(path), UnityClipExport.SerializerOptions)
			?? throw new InvalidDataException($"'{path}' is empty.");
		if (index.FormatVersion != SupportedFormatVersion)
		{
			throw new InvalidDataException(
				$"'{path}' has export format {index.FormatVersion}; this editor reads format {SupportedFormatVersion}.");
		}

		return index;
	}
}

/// <summary>
/// One clip baked onto one rig. A Unity clip that characters with different rigs play is baked onto each of them, so the
/// export can list it several times: each bake has a <see cref="Key"/> of its own, and they share <see cref="SourceKey"/>.
/// </summary>
public sealed class UnityClipIndexEntry
{
	private string _sourceKey = string.Empty;

	/// <summary>The bake's key, unique per clip and rig. It is the clip's own key when the clip was baked onto one rig only.</summary>
	public string Key { get; set; } = string.Empty;

	/// <summary>
	/// The key of the Unity clip this is a bake of, which <c>controllers.json</c> refers to it by. Exports from before
	/// clips were baked per rig leave it out; it is then <see cref="Key"/>.
	/// </summary>
	public string SourceKey
	{
		get => string.IsNullOrEmpty(_sourceKey) ? Key : _sourceKey;
		set => _sourceKey = value ?? string.Empty;
	}

	public string Name { get; set; } = string.Empty;

	/// <summary>The clip's asset path in the Unity project: an <c>.anim</c>, or the model file the take is in.</summary>
	public string SourcePath { get; set; } = string.Empty;

	/// <summary>The clip file, relative to the export folder.</summary>
	public string File { get; set; } = string.Empty;

	/// <summary>The character key of the rig the clip was baked onto.</summary>
	public string RigKey { get; set; } = string.Empty;
}

/// <summary>
/// <c>clips/&lt;key&gt;.clip.json</c>: one Unity clip baked onto a rig, in Unity's space, which is WolfEngine's. Frames are
/// spread evenly over the Unity clip from its start to its end, <see cref="FrameCount"/> of them, so frame <c>i</c> is at
/// <c>i * Length / (FrameCount - 1)</c> seconds of the Unity clip.
/// </summary>
public sealed class UnityClipExport
{
	public const int SupportedFormatVersion = 1;
	public const string Extension = ".clip.json";

	internal static readonly JsonSerializerOptions SerializerOptions = new()
	{
		PropertyNameCaseInsensitive = true
	};

	private string _sourceKey = string.Empty;

	public int FormatVersion { get; set; }

	/// <summary>The bake's key, unique per clip and rig.</summary>
	public string Key { get; set; } = string.Empty;

	/// <summary>The key of the Unity clip this is a bake of, as <see cref="UnityClipIndexEntry.SourceKey"/>.</summary>
	public string SourceKey
	{
		get => string.IsNullOrEmpty(_sourceKey) ? Key : _sourceKey;
		set => _sourceKey = value ?? string.Empty;
	}

	public string Name { get; set; } = string.Empty;
	public string SourcePath { get; set; } = string.Empty;

	/// <summary>The character key of the rig the clip was baked onto.</summary>
	public string RigKey { get; set; } = string.Empty;

	/// <summary>Frames per second the clip was sampled at.</summary>
	public float FrameRate { get; set; }

	public int FrameCount { get; set; }

	/// <summary>The Unity clip's length in seconds.</summary>
	public float Length { get; set; }

	public bool Loop { get; set; }

	/// <summary>Whether Unity played the clip through a humanoid avatar. It is baked into the rig's bones either way.</summary>
	public bool Humanoid { get; set; }

	/// <summary>
	/// Bone names, in the rig's order in <c>characters.json</c>. A name the rig repeats is the bone's path from the prefab root
	/// instead, as the character export names it.
	/// </summary>
	public List<string> Bones { get; set; } = [];

	public List<UnityClipFrameExport> Frames { get; set; } = [];
	public List<UnityClipEventExport> Events { get; set; } = [];

	/// <summary>The root motion Unity extracted from the clip, or null when it has none worth keeping.</summary>
	public UnityRootMotionExport? RootMotion { get; set; }

	/// <summary>What the bake of this clip could not carry over.</summary>
	public List<string> Warnings { get; set; } = [];

	public static UnityClipExport Load(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);

		if (File.Exists(path) == false)
		{
			throw new FileNotFoundException($"Clip export '{path}' was not found.", path);
		}

		return Parse(File.ReadAllText(path), path);
	}

	/// <param name="description">Names the clip in error messages, such as its path.</param>
	public static UnityClipExport Parse(string json, string description)
	{
		var clip = JsonSerializer.Deserialize<UnityClipExport>(json, SerializerOptions)
			?? throw new InvalidDataException($"Clip export '{description}' is empty.");
		if (clip.FormatVersion != SupportedFormatVersion)
		{
			throw new InvalidDataException(
				$"Clip export '{description}' has format {clip.FormatVersion}; this editor reads format {SupportedFormatVersion}.");
		}

		return clip;
	}
}

/// <summary>One frame: every bone's local transform, in the order of <see cref="UnityClipExport.Bones"/>.</summary>
public sealed class UnityClipFrameExport
{
	/// <summary>Three floats per bone.</summary>
	public float[] Positions { get; set; } = [];

	/// <summary>Four floats per bone: x, y, z, w.</summary>
	public float[] Rotations { get; set; } = [];

	/// <summary>Three floats per bone.</summary>
	public float[] Scales { get; set; } = [];
}

/// <summary>A Unity animation event. Unity passes the function only the parameter its signature takes.</summary>
public sealed class UnityClipEventExport
{
	/// <summary>Seconds into the Unity clip.</summary>
	public float Time { get; set; }

	public string FunctionName { get; set; } = string.Empty;
	public string? StringParameter { get; set; }
	public int IntParameter { get; set; }
	public float FloatParameter { get; set; }

	/// <summary>The project path of the event's object parameter, such as a sound, or null without one.</summary>
	public string? ObjectParameter { get; set; }
}

/// <summary>
/// Root motion as velocity in rig space: the frame of the character's root. Entry <c>i</c> is the average over the step from
/// frame <c>i</c> to frame <c>i + 1</c>; the last entry is the first one again for a looping clip and zero otherwise.
/// </summary>
public sealed class UnityRootMotionExport
{
	/// <summary>Three floats per frame, in metres per second of the Unity clip.</summary>
	public float[] Translation { get; set; } = [];

	/// <summary>One float per frame: the turn about +Y in degrees per second of the Unity clip. Positive turns +Z towards +X.</summary>
	public float[] Yaw { get; set; } = [];
}
