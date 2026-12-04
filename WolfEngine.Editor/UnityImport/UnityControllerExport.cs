using System.Text.Json;

namespace WolfEngine.Editor.UnityImport;

/// <summary>
/// The Animator controllers a Unity project exported with the WolfEngine exporter (<c>AnimatorControllerExporter</c>):
/// <c>controllers.json</c>. It records the controllers as Unity authored them; <see cref="UnityAnimatorControllerConversion"/>
/// turns them into animation graphs.
/// </summary>
public sealed class UnityControllerExport
{
	public const int SupportedFormatVersion = 1;
	public const string FileName = "controllers.json";

	private static readonly JsonSerializerOptions SerializerOptions = new()
	{
		PropertyNameCaseInsensitive = true
	};

	public int FormatVersion { get; set; }
	public string UnityVersion { get; set; } = string.Empty;
	public List<string> Warnings { get; set; } = [];
	public List<UnityAnimatorControllerExport> Controllers { get; set; } = [];
	public List<UnityOverrideControllerExport> OverrideControllers { get; set; } = [];

	/// <summary>Every clip the controllers refer to, once each, by key.</summary>
	public List<UnityControllerClipExport> Clips { get; set; } = [];

	/// <summary>Reads <c>controllers.json</c> from an export folder.</summary>
	public static UnityControllerExport Load(string folderPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

		var path = Path.Combine(folderPath, FileName);
		if (File.Exists(path) == false)
		{
			throw new FileNotFoundException($"'{folderPath}' has no {FileName}.", path);
		}

		return Parse(File.ReadAllText(path), path);
	}

	/// <summary>Reads the contents of a <c>controllers.json</c>.</summary>
	/// <param name="sourceName">Names the source in error messages.</param>
	public static UnityControllerExport Parse(string json, string sourceName = FileName)
	{
		var export = JsonSerializer.Deserialize<UnityControllerExport>(json, SerializerOptions)
			?? throw new InvalidDataException($"'{sourceName}' is empty.");
		if (export.FormatVersion != SupportedFormatVersion)
		{
			throw new InvalidDataException(
				$"'{sourceName}' has export format {export.FormatVersion}; this editor reads format {SupportedFormatVersion}.");
		}

		return export;
	}
}

/// <summary>An Animator controller. Keys come from the exporter's <c>ExportKeys</c>.</summary>
public sealed class UnityAnimatorControllerExport
{
	public string Key { get; set; } = string.Empty;
	public string Name { get; set; } = string.Empty;
	public string Path { get; set; } = string.Empty;

	/// <summary>Whether any of its clips is a humanoid clip, which decides how its avatar masks were resolved.</summary>
	public bool Humanoid { get; set; }

	public List<UnityAnimatorParameterExport> Parameters { get; set; } = [];
	public List<UnityAnimatorLayerExport> Layers { get; set; } = [];
}

public sealed class UnityAnimatorParameterExport
{
	public string Name { get; set; } = string.Empty;

	/// <summary>Unity's parameter type: <c>Float</c>, <c>Int</c>, <c>Bool</c> or <c>Trigger</c>.</summary>
	public string Type { get; set; } = string.Empty;

	public float DefaultFloat { get; set; }
	public int DefaultInt { get; set; }
	public bool DefaultBool { get; set; }
}

public sealed class UnityAnimatorLayerExport
{
	public string Name { get; set; } = string.Empty;

	/// <summary>Unity's default weight. Unity always plays the first layer at full weight, whatever this says.</summary>
	public float Weight { get; set; } = 1;

	/// <summary><c>Override</c> or <c>Additive</c>.</summary>
	public string Blending { get; set; } = "Override";

	/// <summary>The layer whose state machine this one runs with its own motions, or -1.</summary>
	public int SyncedLayerIndex { get; set; } = -1;

	public bool SyncedLayerAffectsTiming { get; set; }
	public bool IKPass { get; set; }

	/// <summary>The avatar mask's asset path, or null.</summary>
	public string? Mask { get; set; }

	/// <summary>The bones the layer's avatar mask lets through, by name, or null when it has no mask.</summary>
	public List<string>? MaskBones { get; set; }

	/// <summary>
	/// The layer's state machine. A synced layer carries the state machine of the layer it follows, with its own motions
	/// and behaviours in place of that layer's.
	/// </summary>
	public UnityStateMachineExport? StateMachine { get; set; }
}

public sealed class UnityStateMachineExport
{
	public string Name { get; set; } = string.Empty;

	/// <summary>The machine's dotted path, starting with the layer name.</summary>
	public string Path { get; set; } = string.Empty;

	/// <summary>The path of the state the machine enters when no entry transition applies, or null.</summary>
	public string? DefaultState { get; set; }

	public List<UnityAnimatorStateExport> States { get; set; } = [];
	public List<UnityStateMachineExport> StateMachines { get; set; } = [];
	public List<UnityAnimatorTransitionExport> AnyStateTransitions { get; set; } = [];
	public List<UnityAnimatorTransitionExport> EntryTransitions { get; set; } = [];

	/// <summary>
	/// The parent machine's transitions out of this one, taken when a state inside it transitions to Exit. Empty for a
	/// layer's own state machine, whose Exit returns to its entry.
	/// </summary>
	public List<UnityAnimatorTransitionExport> ExitTransitions { get; set; } = [];

	public List<UnityBehaviourExport> Behaviours { get; set; } = [];
}

public sealed class UnityAnimatorStateExport
{
	public string Name { get; set; } = string.Empty;

	/// <summary>The state's full dotted path, starting with the layer name.</summary>
	public string Path { get; set; } = string.Empty;

	public float Speed { get; set; } = 1;
	public string? SpeedParameter { get; set; }
	public float CycleOffset { get; set; }
	public string? CycleOffsetParameter { get; set; }
	public bool Mirror { get; set; }
	public string? MirrorParameter { get; set; }

	/// <summary>The float parameter that sets the motion's normalized time, or null.</summary>
	public string? TimeParameter { get; set; }

	public bool WriteDefaults { get; set; } = true;
	public bool IKOnFeet { get; set; }
	public string Tag { get; set; } = string.Empty;

	/// <summary>Null for an empty state.</summary>
	public UnityMotionExport? Motion { get; set; }

	public List<UnityAnimatorTransitionExport> Transitions { get; set; } = [];
	public List<UnityBehaviourExport> Behaviours { get; set; } = [];
}

/// <summary>Either a clip, by key, or a blend tree.</summary>
public sealed class UnityMotionExport
{
	public string? Clip { get; set; }
	public UnityBlendTreeExport? BlendTree { get; set; }
}

public sealed class UnityBlendTreeExport
{
	public string Name { get; set; } = string.Empty;

	/// <summary><c>Simple1D</c>, <c>SimpleDirectional2D</c>, <c>FreeformDirectional2D</c>, <c>FreeformCartesian2D</c> or <c>Direct</c>.</summary>
	public string Type { get; set; } = string.Empty;

	public string Parameter { get; set; } = string.Empty;
	public string ParameterY { get; set; } = string.Empty;
	public float MinThreshold { get; set; }
	public float MaxThreshold { get; set; }
	public bool UseAutomaticThresholds { get; set; }
	public List<UnityBlendTreeChildExport> Children { get; set; } = [];
}

public sealed class UnityBlendTreeChildExport
{
	public float Threshold { get; set; }

	/// <summary>The child's position in a 2D blend tree, as [x, y].</summary>
	public float[] Position { get; set; } = [0, 0];

	public float TimeScale { get; set; } = 1;
	public float CycleOffset { get; set; }
	public bool Mirror { get; set; }
	public string DirectBlendParameter { get; set; } = string.Empty;
	public UnityMotionExport? Motion { get; set; }
}

/// <summary>
/// A state transition, any-state transition, entry transition or sub-state machine exit transition. Entry and exit
/// transitions are immediate and carry only a destination and conditions.
/// </summary>
public sealed class UnityAnimatorTransitionExport
{
	public string Name { get; set; } = string.Empty;

	/// <summary>A state or state machine path, <c>exit</c>, or null.</summary>
	public string? Destination { get; set; }

	/// <summary><c>state</c>, <c>stateMachine</c>, <c>exit</c> or <c>none</c>.</summary>
	public string DestinationKind { get; set; } = "none";

	public List<UnityAnimatorConditionExport> Conditions { get; set; } = [];
	public bool HasExitTime { get; set; }
	public float ExitTime { get; set; }
	public float Duration { get; set; }
	public bool HasFixedDuration { get; set; } = true;
	public float Offset { get; set; }

	/// <summary><c>None</c>, <c>Source</c>, <c>Destination</c>, <c>SourceThenDestination</c> or <c>DestinationThenSource</c>.</summary>
	public string InterruptionSource { get; set; } = "None";

	public bool OrderedInterruption { get; set; } = true;
	public bool CanTransitionToSelf { get; set; } = true;
	public bool Mute { get; set; }
	public bool Solo { get; set; }
}

public sealed class UnityAnimatorConditionExport
{
	/// <summary>Unity's condition mode: <c>If</c>, <c>IfNot</c>, <c>Greater</c>, <c>Less</c>, <c>Equals</c> or <c>NotEqual</c>.</summary>
	public string Mode { get; set; } = string.Empty;

	public string Parameter { get; set; } = string.Empty;
	public float Threshold { get; set; }
}

/// <summary>
/// A state machine behaviour: its type's full name and its serialized fields, as the exporter's
/// <c>SerializedFieldWriter</c> wrote them. WolfEngine has no behaviours; the game decides what each type means.
/// </summary>
public sealed class UnityBehaviourExport
{
	public string Type { get; set; } = string.Empty;
	public JsonElement Fields { get; set; }

	/// <summary>A field's string value, or null when it is missing or not a string.</summary>
	public string? GetString(string field) =>
		Fields.ValueKind == JsonValueKind.Object &&
		Fields.TryGetProperty(field, out var value) &&
		value.ValueKind == JsonValueKind.String
			? value.GetString()
			: null;
}

public sealed class UnityOverrideControllerExport
{
	public string Key { get; set; } = string.Empty;
	public string Name { get; set; } = string.Empty;
	public string Path { get; set; } = string.Empty;

	/// <summary>The key of the Animator controller at the bottom of its override chain.</summary>
	public string? BaseController { get; set; }

	/// <summary>The clips it replaces, with chained override controllers already applied.</summary>
	public List<UnityClipOverrideExport> Overrides { get; set; } = [];
}

public sealed class UnityClipOverrideExport
{
	public string Original { get; set; } = string.Empty;
	public string Override { get; set; } = string.Empty;
}

/// <summary>A clip the controllers play. Its baked motion is exported separately, under the same key.</summary>
public sealed class UnityControllerClipExport
{
	public string Key { get; set; } = string.Empty;
	public string Name { get; set; } = string.Empty;
	public string Path { get; set; } = string.Empty;
	public float Length { get; set; }
	public float FrameRate { get; set; }
	public bool Loop { get; set; }
	public bool HumanMotion { get; set; }
}
