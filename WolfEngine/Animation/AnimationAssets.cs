using System.Text.Json;
using System.Text.Json.Serialization;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Animation;

public enum AnimationParameterType
{
	Float,
	Bool,
	Integer,

	/// <summary>
	/// A one-shot request. Gameplay sets it with <see cref="AnimationGraphInstance.SetTrigger"/>; it stays set until a
	/// state machine transition whose conditions test it fires, which clears it. Triggers always start unset and can
	/// only be tested by transition conditions.
	/// </summary>
	Trigger
}

public enum AnimationNodeKind
{
	BindPose,
	Clip,
	Blend,
	Select,
	Locomotion1D,
	StateMachine,
	MaskedBlend,
	CurveRemap,
	Output,

	/// <summary>
	/// Blends clips placed at points of a plane spanned by two float parameters, such as sideways and forward speed, with
	/// Unity's freeform cartesian 2D blend tree weights. The clips share one normalized phase, whose cycle takes the
	/// blend-weighted average of their lengths, as in <see cref="AnimationSyncRate.BlendedLength"/>.
	/// </summary>
	Blend2D
}

/// <summary>Where an input of a <see cref="AnimationNodeKind.Blend2D"/> node sits: X on its parameter, Y on its second.</summary>
public sealed class AnimationBlendPosition
{
	public float X { get; set; }
	public float Y { get; set; }
}

/// <summary>How a <see cref="AnimationNodeKind.Locomotion1D"/> node advances the normalized phase its clips share.</summary>
public enum AnimationSyncRate
{
	/// <summary>
	/// Locomotion. Thresholds are movement speeds, and each clip plays at parameter / threshold of its own rate, so
	/// steps keep pace with the measured speed. Thresholds must be nonnegative and every clip must loop.
	/// </summary>
	MatchSpeed,

	/// <summary>
	/// Unity blend tree timing. The phase advances over the blend-weighted average of the clips' lengths, whatever the
	/// parameter's value. Thresholds are plain blend positions and may be negative. Clips need not loop; one that does
	/// not holds its last pose.
	/// </summary>
	BlendedLength
}

/// <summary>
/// How a <see cref="AnimationNodeKind.Blend"/> or <see cref="AnimationNodeKind.MaskedBlend"/> node combines a named curve
/// of its base pose (the first input) with its overlay (the second). Bone masks apply to bones only, so curves blend by
/// the node's weight under these rules.
/// </summary>
/// <remarks>
/// Each pose tracks how much of each curve comes from clips that have it (<see cref="Pose.ValueWeights"/>). A clip
/// without the curve contributes 0 with no weight, which is what lets a mode tell "the overlay says 0" from "the overlay
/// lacks the curve".
/// </remarks>
public enum AnimationCurveBlendMode
{
	/// <summary>Interpolate by the node's weight. An overlay without the curve pulls the value towards 0, as in a crossfade.</summary>
	BlendByWeight,

	/// <summary>
	/// Interpolate by the node's weight where the overlay has the curve, and keep the base value where it lacks it. The
	/// usual mode for layers: a full-weight upper-body layer whose clip lacks a curve leaves the base layer's value.
	/// </summary>
	UseBaseWhenMissing,

	/// <summary>Take the overlay's value wherever it has the curve, whatever the node's weight, as long as the weight is above 0.</summary>
	Override,

	/// <summary>Take the larger of the two values while the node's weight is above 0, for flags any layer can raise.</summary>
	Max
}

/// <summary>A curve that a blend node combines with another <see cref="AnimationCurveBlendMode"/> than the node's own.</summary>
public sealed class AnimationCurveBlendOverride
{
	public string Curve { get; set; } = "";
	public AnimationCurveBlendMode Mode { get; set; }
}

public enum AnimationComparison
{
	Equal,
	NotEqual,
	Less,
	LessOrEqual,
	Greater,
	GreaterOrEqual
}

public sealed class AnimationParameter
{
	public string Name { get; set; } = "";
	public AnimationParameterType Type { get; set; }
	public float Default { get; set; }
}

public sealed class AnimationCondition
{
	public string Parameter { get; set; } = "";
	public AnimationComparison Comparison { get; set; }
	public float Value { get; set; }
}

public sealed class AnimationTransition
{
	public int From { get; set; } = -1;
	public int To { get; set; }
	public float Duration { get; set; } = 0.15f;
	public float ExitTime { get; set; } = -1;
	public List<AnimationCondition> Conditions { get; set; } = [];
}

public sealed class AnimationNode
{
	public Guid Id { get; set; } = Guid.NewGuid();
	public AnimationNodeKind Kind { get; set; }
	public string Name { get; set; } = "";
	public List<Guid> Inputs { get; set; } = [];
	public string Parameter { get; set; } = "";
	public float Value { get; set; }
	public string ClipSlot { get; set; } = "";
	public bool Loop { get; set; } = true;
	public float Speed { get; set; } = 1;
	public float StartTime { get; set; }
	public bool RestartOnActivation { get; set; } = true;
	public string TimeParameter { get; set; } = "";
	public string SequenceParameter { get; set; } = "";
	public AssetRef<BoneMask> Mask { get; set; }
	public List<float> Thresholds { get; set; } = [];

	/// <summary>The parameter a <see cref="AnimationNodeKind.Blend2D"/> node reads for Y; <see cref="Parameter"/> is X.</summary>
	public string ParameterY { get; set; } = "";

	/// <summary>Where each input of a <see cref="AnimationNodeKind.Blend2D"/> node sits, in input order.</summary>
	public List<AnimationBlendPosition> Positions { get; set; } = [];

	/// <summary>How a <see cref="AnimationNodeKind.Locomotion1D"/> node advances its clips' shared phase.</summary>
	public AnimationSyncRate SyncRate { get; set; }

	public List<AnimationTransition> Transitions { get; set; } = [];
	public string Curve { get; set; } = "";
	public float CurveScale { get; set; } = 1;
	public float CurveOffset { get; set; }

	/// <summary>How a blend or masked blend node combines named curves; see <see cref="AnimationCurveBlendMode"/>.</summary>
	public AnimationCurveBlendMode CurveBlend { get; set; }

	/// <summary>Curves a blend or masked blend node combines with another mode than <see cref="CurveBlend"/>.</summary>
	public List<AnimationCurveBlendOverride> CurveBlendOverrides { get; set; } = [];
}

public sealed class AnimationNodeLayout
{
	public Guid NodeId { get; set; }
	public float X { get; set; }
	public float Y { get; set; }
}

[RuntimeAsset(AssetType.AnimationGraph, typeof(AnimationGraph), typeof(IAnimationAssetRuntimeResolver))]
public sealed class AnimationGraph
{
	public const string Extension = ".animgraph.json";
	public const int CurrentVersion = 2;

	public int Version { get; set; } = CurrentVersion;
	public List<AnimationParameter> Parameters { get; set; } = [];
	public List<AnimationNode> Nodes { get; set; } = [];
	public Guid Output { get; set; }
	public List<AnimationNodeLayout> Layout { get; set; } = [];
}

[RuntimeAsset(AssetType.DataAsset, typeof(AnimationSet), typeof(IDataAssetRuntimeResolver))]
public sealed class AnimationSet : IDataAsset
{
	public const string Extension = DataAssetFile.FileExtension;
	public const string LegacyExtension = ".animset.json";
	public const int CurrentVersion = 3;

	public int Version { get; set; } = CurrentVersion;
	public AssetRef<Skeleton> Skeleton { get; set; }

	[Space(12)]
	[Header("Clip slots")]
	public Dictionary<string, AnimationSetEntry> Clips { get; set; } = new(StringComparer.Ordinal);
}

/// <summary>
/// A named moment in a clip, such as a footstep or the frame a swing lands, delivered to gameplay as an
/// <see cref="AnimationPresentationMarker"/> when playback crosses it.
/// </summary>
public sealed class AnimationMarker
{
	public string Name { get; set; } = "";
	public float Time { get; set; }

	/// <summary>An optional integer payload, such as which swing of a combo lands.</summary>
	public int IntValue { get; set; }

	/// <summary>An optional float payload.</summary>
	public float FloatValue { get; set; }

	/// <summary>An optional string payload, such as a sound to play.</summary>
	public string StringValue { get; set; } = "";

	/// <summary>
	/// The share of the output the clip must have for the marker to fire, from 0 to 1. At 0 it fires whenever the clip
	/// contributes at all; at 0.5 a clip that is blending out, or the lighter of two blended clips, stays silent.
	/// </summary>
	public float MinimumWeight { get; set; }

	public AnimationMarker Clone() => new()
	{
		Name = Name,
		Time = Time,
		IntValue = IntValue,
		FloatValue = FloatValue,
		StringValue = StringValue,
		MinimumWeight = MinimumWeight
	};
}

public sealed class AnimationCurve
{
	public string Name { get; set; } = "";
	public CurveInterpolation Interpolation { get; set; } = CurveInterpolation.Linear;
	public float[] Times { get; set; } = [];
	public float[] Values { get; set; } = [];
	public float[]? InTangents { get; set; }
	public float[]? OutTangents { get; set; }

	public AnimationCurve Clone() => new()
	{
		Name = Name,
		Interpolation = Interpolation,
		Times = (float[])Times.Clone(),
		Values = (float[])Values.Clone(),
		InTangents = (float[]?)InTangents?.Clone(),
		OutTangents = (float[]?)OutTangents?.Clone()
	};

	public FloatCurve Compile() => new(
		(float[])Times.Clone(),
		(float[])Values.Clone(),
		Interpolation,
		(float[]?)InTangents?.Clone(),
		(float[]?)OutTangents?.Clone());
}

/// <summary>A clip assignment and its character-specific playback multiplier, owned by the set.</summary>
public sealed class AnimationSetEntry
{
	public AssetRef<AnimationClip> Clip { get; set; }
	public float PlaybackSpeed { get; set; } = 1;
}

public sealed class BoneMaskEntry
{
	public string Bone { get; set; } = "";
	public float Weight { get; set; } = 1;
	public bool IncludeChildren { get; set; } = true;
}

[RuntimeAsset(AssetType.DataAsset, typeof(BoneMask), typeof(IDataAssetRuntimeResolver))]
public sealed class BoneMask : IDataAsset
{
	public const string Extension = DataAssetFile.FileExtension;
	public const string LegacyExtension = ".bonemask.json";
	public const int CurrentVersion = 2;

	public int Version { get; set; } = CurrentVersion;
	public AssetRef<Skeleton> Skeleton { get; set; }
	public List<BoneMaskEntry> Bones { get; set; } = [];

	/// <summary>A weight per bone of <paramref name="skeleton"/>, naming bones by name.</summary>
	/// <exception cref="InvalidOperationException">A weight is out of range, or a bone is absent from the skeleton.</exception>
	public float[] Compile(Skeleton skeleton)
	{
		return Compile(skeleton, null);
	}

	/// <summary>
	/// A weight per bone of <paramref name="skeleton"/> for a mask authored for <paramref name="authoredFor"/>. When
	/// that is another skeleton, each bone maps through its humanoid role, or by name for a bone without one (see
	/// <see cref="HumanoidRig.MapBone"/>), and children are included along <paramref name="skeleton"/>'s hierarchy.
	/// Bones with no counterpart are left out.
	/// </summary>
	/// <param name="authoredFor">The skeleton the mask names bones of; null or <paramref name="skeleton"/> itself to match by name.</param>
	/// <exception cref="InvalidOperationException">
	/// A weight is out of range, a bone is absent from the skeleton it is matched by name on, or no bone of another
	/// skeleton's mask has a counterpart.
	/// </exception>
	public float[] Compile(Skeleton skeleton, Skeleton? authoredFor)
	{
		ArgumentNullException.ThrowIfNull(skeleton);

		var mapped = authoredFor is not null && ReferenceEquals(authoredFor, skeleton) == false;
		var weights = new float[skeleton.BoneCount];
		var matched = 0;
		foreach (var entry in Bones)
		{
			if (float.IsFinite(entry.Weight) == false || entry.Weight < 0 || entry.Weight > 1)
			{
				throw new InvalidOperationException($"Invalid weight for '{entry.Bone}'.");
			}

			int index;
			if (mapped)
			{
				index = MapBone(entry.Bone, authoredFor!, skeleton);
				if (index < 0)
				{
					continue;
				}
			}
			else if (skeleton.TryGetBoneIndex(entry.Bone, out index) == false)
			{
				throw new InvalidOperationException($"Mask bone '{entry.Bone}' is absent from '{skeleton.Name}'.");
			}

			matched++;
			weights[index] = entry.Weight;
			if (entry.IncludeChildren == false)
			{
				continue;
			}

			for (var i = index + 1; i < weights.Length; i++)
			{
				for (var parent = skeleton.ParentIndices[i]; parent >= 0; parent = skeleton.ParentIndices[parent])
				{
					if (parent == index)
					{
						weights[i] = entry.Weight;
						break;
					}
				}
			}
		}

		if (mapped && Bones.Count > 0 && matched == 0)
		{
			throw new InvalidOperationException(
				$"No bone of a mask for '{authoredFor!.Name}' has a counterpart on '{skeleton.Name}'.");
		}

		return weights;
	}

	private static int MapBone(string bone, Skeleton authoredFor, Skeleton skeleton)
	{
		if (authoredFor.TryGetBoneIndex(bone, out var authoredIndex))
		{
			return HumanoidRig.MapBone(authoredFor, authoredIndex, skeleton);
		}

		// A bone the authored skeleton no longer has can still match by name.
		return skeleton.TryGetBoneIndex(bone, out var namedIndex) ? namedIndex : -1;
	}
}

public static class AnimationAssetJson
{
	public static readonly JsonSerializerOptions Options = new()
	{
		WriteIndented = true,
		IncludeFields = true,
		Converters = { new JsonStringEnumConverter() }
	};

	public static T Read<T>(string path) =>
		JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options)
		?? throw new InvalidOperationException($"Animation asset '{path}' is empty.");

	public static void Write<T>(string path, T asset)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
		var temporary = path + ".tmp";
		File.WriteAllText(temporary, JsonSerializer.Serialize(asset, Options));
		File.Move(temporary, path, true);
	}

	public static Type? GetAssetType(string path) =>
		path.EndsWith(AnimationGraph.Extension, StringComparison.OrdinalIgnoreCase) ? typeof(AnimationGraph) :
		null;

	public static object Read(string path, Type type) =>
		JsonSerializer.Deserialize(File.ReadAllText(path), type, Options)
		?? throw new InvalidOperationException($"Animation asset '{path}' is empty.");
}
