using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace WolfEngine.UnityExporter
{
	/// <summary>A rig and the clips to bake onto it.</summary>
	public sealed class ClipBakeRequest
	{
		/// <summary>A character prefab. Humanoid clips need its <see cref="Animator"/> to have a humanoid avatar.</summary>
		public GameObject Rig;

		/// <summary>
		/// The rig's character key, written into every clip baked onto it. When empty, the character key of
		/// <see cref="Rig"/>, <c>ExportKeys.ForAsset(prefab, prefab.name)</c>, is used.
		/// </summary>
		public string RigKey;

		public IReadOnlyList<AnimationClip> Clips;

		/// <summary>Samples per second. Keys land on whole frames at this rate.</summary>
		public float FrameRate = 30f;
	}

	public sealed class ClipBakeResult
	{
		/// <summary>
		/// The clip key (<see cref="ExportKeys.ForClip"/>) of every clip baked onto at least one rig: the key controllers
		/// refer to it by. A clip that could not be baked anywhere is missing, with a warning saying why. A clip baked onto
		/// several rigs has one baked file per rig; <see cref="Bakes"/> lists them.
		/// </summary>
		public IReadOnlyDictionary<AnimationClip, string> Keys;

		/// <summary>Every clip once per rig it was baked onto, with the key of that bake.</summary>
		public IReadOnlyList<ClipBake> Bakes;

		public List<string> Warnings;
	}

	/// <summary>One clip baked onto one rig: <c>clips/&lt;Key&gt;.clip.json</c>.</summary>
	public sealed class ClipBake
	{
		public AnimationClip Clip;

		/// <summary>
		/// The bake's key, unique per clip and rig (see <see cref="ClipBaker.GetBakedKey"/>). It is the clip's own key when
		/// the clip is baked onto one rig only.
		/// </summary>
		public string Key;

		/// <summary>The clip's own key (<see cref="ExportKeys.ForClip"/>), which controllers refer to it by.</summary>
		public string ClipKey;

		/// <summary>The character key of the rig it was baked onto.</summary>
		public string RigKey;
	}

	/// <summary>
	/// Bakes Unity animation clips, Humanoid and Generic, into the local bone transforms of a target rig, sampled on whole
	/// frames, with root motion split out as per-frame velocity. WolfEngine has no humanoid retargeting and binds tracks by
	/// bone name, so a humanoid clip only becomes usable once it is expressed in the bones of a concrete rig.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Sampling uses a <see cref="PlayableGraph"/> in manual update mode with an <see cref="AnimationClipPlayable"/> on the
	/// <see cref="Animator"/> of an instance of the rig, stepped with <see cref="PlayableGraph.Evaluate(float)"/>. That is the
	/// same evaluation path Unity uses at runtime, so humanoid muscle curves go through the rig's avatar exactly as they would
	/// in game, and it works in batch mode without Play mode. <c>AnimationClip.SampleAnimation</c> and
	/// <c>AnimationMode.SampleAnimationClip</c> were not used: they pose the rig at one time rather than advance it from one
	/// time to the next, so Unity computes no root motion delta for them and there is no reliable way to tell root motion from
	/// the pose. Evaluate writes the pose into the instance's transforms before it returns, so each bone's local transform is read
	/// straight from <see cref="Transform.localPosition"/>, <see cref="Transform.localRotation"/> and
	/// <see cref="Transform.localScale"/> after every step.
	/// </para>
	/// <para>
	/// The graph only ever moves forward, one frame per Evaluate, from the clip's start to its end, as a running game
	/// advances it. It is never seeked with <c>Playable.SetTime</c>: the Evaluate that follows SetTime does not advance the
	/// playable, so it poses the rig at the time that was set and reports no root motion at all.
	/// </para>
	/// <para>
	/// Root motion: the Animator has <see cref="Animator.applyRootMotion"/> on, so Unity itself separates whatever its clip
	/// settings make root motion (for humanoid clips the body travel and turn not baked into the pose, scaled by the
	/// avatar's human scale, for generic clips the motion of the avatar's root node, of root motion curves or of the
	/// Animator's own object) from the pose it writes into the bones, and moves the Animator's transform by it. The bone
	/// tracks are therefore in place, as Unity shows the clip on a character that does not move. The Animator's transform is
	/// put back at rest before every step, so what it moved during the step is that step's root motion in the character's
	/// own frame, which is divided by the step's duration. The rig root keeps its rest pose in the bone tracks.
	/// </para>
	/// <para>
	/// Root motion is written in rig space: the axes of the rig's Animator at rest, so +Z is the way the character faces,
	/// and lengths in the prefab root's units. Scales between the prefab root and the Animator, the Animator's own
	/// included (a goblin's 0.8, say), are in it, since Unity scales root motion by them; the prefab root's own scale is not.
	/// Turns between the prefab root and the Animator are left out, so a character whose root entity faces the way its
	/// Animator does moves its root entity by the velocity in the entity's local space. A clip baked onto one rig carries
	/// that rig's root speed: a character that plays it with a differently scaled Animator or avatar moves proportionally.
	/// </para>
	/// <para>
	/// Output: <c>clips/&lt;key&gt;.clip.json</c> per bake and <c>clips.json</c> listing them, beside the other exports.
	/// </para>
	/// <para>
	/// A Generic clip plays on any rig whose transform paths it matches, so characters with different rigs often share one.
	/// Such a clip can be requested on several rigs and is baked onto each, since a baked clip holds the bones of one rig.
	/// Each bake has its own key (<see cref="GetBakedKey"/>), and every entry of <c>clips.json</c> records the clip's own key
	/// as <c>sourceKey</c> and the rig as <c>rigKey</c>, so a controller's clip key maps to the bake for a given rig.
	/// </para>
	/// </remarks>
	public static class ClipBaker
	{
		public const int FormatVersion = 1;
		public const string ClipFolder = "clips";
		public const string IndexFileName = "clips.json";

		/// <summary>Separates the clip's key from the rig's in the key of a clip baked onto several rigs.</summary>
		public const string RigKeySeparator = "__";

		/// <summary>Root motion slower than this everywhere in a clip, in metres per second, is left out.</summary>
		private const float MinimumRootSpeed = 0.001f;

		/// <summary>Root turning slower than this everywhere in a clip, in degrees per second, is left out.</summary>
		private const float MinimumRootYawRate = 0.1f;

		/// <summary>A generic clip whose top bone ends this far from where it started, in metres, is reported.</summary>
		private const float ReportedBoneTravel = 0.25f;

		/// <summary>How far before its end, in seconds, a looping clip's last frame is sampled.</summary>
		private const double LoopEndOffset = 1e-5;

		private const int ListedNameCount = 5;

		private static HashSet<string> s_muscleNames;

		public static ClipBakeResult Bake(IReadOnlyList<ClipBakeRequest> requests, string outputFolder)
		{
			if (requests == null)
			{
				throw new ArgumentNullException(nameof(requests));
			}

			if (string.IsNullOrEmpty(outputFolder))
			{
				throw new ArgumentException("An output folder is required.", nameof(outputFolder));
			}

			Directory.CreateDirectory(Path.Combine(outputFolder, ClipFolder));

			var session = new BakeSession(outputFolder);
			var accepted = new List<ClipBakeRequest>();
			foreach (var request in requests)
			{
				if (AcceptRequest(session, request))
				{
					accepted.Add(request);
				}
			}

			// Keys depend on how many rigs each clip is baked onto, so that is known before anything is written.
			CountRigs(session, accepted);

			foreach (var request in accepted)
			{
				BakeRequest(session, request);
			}

			WriteIndex(session);

			return new ClipBakeResult
			{
				Keys = session.Keys,
				Bakes = session.Bakes,
				Warnings = session.Warnings
			};
		}

		/// <summary>
		/// The key of <paramref name="clipKey"/> baked onto <paramref name="rigKey"/>: the clip's own key when it is baked onto
		/// one rig only, which keeps the keys of exports that bake each clip once, and otherwise the clip's key, then
		/// <see cref="RigKeySeparator"/>, then the rig's, so each rig's bake has a file of its own.
		/// </summary>
		public static string GetBakedKey(string clipKey, string rigKey, bool bakedOntoSeveralRigs)
		{
			if (bakedOntoSeveralRigs == false) return clipKey;

			return ExportKeys.MakeFileSafe(clipKey + RigKeySeparator + rigKey);
		}

		/// <summary>
		/// Checks a request and gives it its rig key. A request is refused when it cannot be baked, or when its rig key
		/// already names another rig, since the two rigs' bakes would share files.
		/// </summary>
		private static bool AcceptRequest(BakeSession session, ClipBakeRequest request)
		{
			if (request == null)
			{
				session.Warnings.Add("A clip bake request is null.");
				return false;
			}

			if (request.Rig == null)
			{
				session.Warnings.Add($"A clip bake request for rig '{request.RigKey}' has no rig prefab.");
				return false;
			}

			if (float.IsNaN(request.FrameRate) || float.IsInfinity(request.FrameRate) || request.FrameRate <= 0.0f)
			{
				session.Warnings.Add($"Rig '{request.Rig.name}': frame rate {request.FrameRate} is not positive; its clips were not baked.");
				return false;
			}

			if (string.IsNullOrEmpty(request.RigKey))
			{
				request.RigKey = ExportKeys.ForAsset(request.Rig, request.Rig.name);
			}

			if (session.RigPrefabs.TryGetValue(request.RigKey, out var rigPrefab) && rigPrefab != request.Rig)
			{
				session.Warnings.Add(
					$"Rig key '{request.RigKey}' is given to both '{rigPrefab.name}' and '{request.Rig.name}'; the clips requested " +
					$"on '{request.Rig.name}' were not baked.");
				return false;
			}

			session.RigPrefabs[request.RigKey] = request.Rig;

			return true;
		}

		/// <summary>Records which rigs each clip is requested on.</summary>
		private static void CountRigs(BakeSession session, List<ClipBakeRequest> requests)
		{
			foreach (var request in requests)
			{
				if (request.Clips == null) continue;

				foreach (var clip in request.Clips)
				{
					if (clip == null) continue;

					if (session.RigsByClip.TryGetValue(clip, out var rigKeys) == false)
					{
						rigKeys = new HashSet<string>(StringComparer.Ordinal);
						session.RigsByClip.Add(clip, rigKeys);
					}

					rigKeys.Add(request.RigKey);
				}
			}
		}

		private static void BakeRequest(BakeSession session, ClipBakeRequest request)
		{
			var clips = SelectClips(session, request);
			if (clips.Count == 0) return;

			var rig = BakeRig.Create(request.Rig, session.Warnings);
			try
			{
				foreach (var clip in clips)
				{
					BakeAndWriteClip(session, request, rig, clip);
				}
			}
			finally
			{
				rig.Dispose();
			}
		}

		/// <summary>
		/// The request's clips that have not been baked onto its rig yet. Another request for the same rig may have baked
		/// some already.
		/// </summary>
		private static List<AnimationClip> SelectClips(BakeSession session, ClipBakeRequest request)
		{
			var clips = new List<AnimationClip>();
			if (request.Clips == null) return clips;

			foreach (var clip in request.Clips)
			{
				if (clip == null) continue;

				if (clips.Contains(clip)) continue;

				if (session.Requested.Add(new RigClip(request.RigKey, clip)) == false) continue;

				clips.Add(clip);
			}

			return clips;
		}

		private static void BakeAndWriteClip(BakeSession session, ClipBakeRequest request, BakeRig rig, AnimationClip clip)
		{
			var clipWarnings = new List<string>();
			BakedClip baked;
			try
			{
				baked = BakeClip(rig, clip, request.FrameRate, clipWarnings);
			}
			catch (Exception exception)
			{
				clipWarnings.Add($"Baking failed: {exception.Message}");
				baked = null;
			}

			foreach (var warning in clipWarnings)
			{
				session.Warnings.Add($"Clip '{clip.name}' on rig '{request.Rig.name}': {warning}");
			}

			if (baked == null) return;

			var clipKey = ExportKeys.ForClip(clip);
			var bakedOntoSeveralRigs = session.RigsByClip[clip].Count > 1;
			var key = GetBakedKey(clipKey, request.RigKey, bakedOntoSeveralRigs);
			var file = $"{ClipFolder}/{key}.clip.json";
			WriteClip(baked, key, clipKey, request.RigKey, clipWarnings, Path.Combine(session.OutputFolder, file));

			session.Keys[clip] = clipKey;
			session.Bakes.Add(new ClipBake
			{
				Clip = clip,
				Key = key,
				ClipKey = clipKey,
				RigKey = request.RigKey
			});
			session.Entries.Add(new IndexEntry
			{
				Key = key,
				SourceKey = clipKey,
				Name = clip.name,
				SourcePath = AssetDatabase.GetAssetPath(clip),
				File = file,
				RigKey = request.RigKey
			});
		}

		/// <returns>The baked clip, or null when it cannot be baked onto this rig.</returns>
		private static BakedClip BakeClip(BakeRig rig, AnimationClip clip, float frameRate, List<string> warnings)
		{
			if (rig.BoneNames.Length == 0)
			{
				warnings.Add("the rig has no bones to bake it into.");
				return null;
			}

			if (clip.legacy)
			{
				warnings.Add("legacy clips cannot be evaluated by an Animator; it was not baked.");
				return null;
			}

			var humanoid = clip.humanMotion;
			if (humanoid && rig.IsHuman == false)
			{
				warnings.Add("it is a Humanoid clip, but the rig's Animator has no humanoid avatar; it was not baked.");
				return null;
			}

			CheckBindings(rig, clip, humanoid, warnings);

			var settings = AnimationUtility.GetAnimationClipSettings(clip);
			var length = clip.length;
			var intervals = Mathf.Max(1, Mathf.RoundToInt(length * frameRate));
			var frameCount = intervals + 1;
			var baked = new BakedClip
			{
				Clip = clip,
				FrameRate = frameRate,
				FrameCount = frameCount,
				Length = length,
				Loop = clip.isLooping || settings.loopTime,
				Humanoid = humanoid,
				BoneNames = rig.BoneNames,
				Positions = new float[frameCount][],
				Rotations = new float[frameCount][],
				Scales = new float[frameCount][],
				Events = AnimationUtility.GetAnimationEvents(clip)
			};

			// Frames are spread evenly over the clip, so the last one lands on its end even when the length is not a whole
			// number of frames at this rate. The importer stretches the clip by the same sub-frame amount.
			var times = new double[frameCount];
			for (var frame = 0; frame < frameCount; frame++)
			{
				times[frame] = (double)length * frame / intervals;
			}

			// A looping clip's last frame is the end of its cycle. Exactly at the end, rounding decides whether Unity has
			// already wrapped to the start of the next cycle, so it is sampled just before.
			if (baked.Loop)
			{
				times[intervals] = Math.Max(times[intervals - 1], times[intervals] - LoopEndOffset);
			}

			var stepTranslations = new Vector3[intervals];
			var stepYaws = new float[intervals];
			Sample(rig, clip, times, baked, stepTranslations, stepYaws);

			baked.RootTranslation = new float[frameCount * 3];
			baked.RootYaw = new float[frameCount];
			var hasRootMotion = false;
			for (var step = 0; step < intervals; step++)
			{
				var duration = (float)(times[step + 1] - times[step]);
				var velocity = duration > 0.0f ? stepTranslations[step] / duration : Vector3.zero;
				var yawRate = duration > 0.0f ? stepYaws[step] / duration : 0.0f;
				baked.RootTranslation[(step * 3) + 0] = velocity.x;
				baked.RootTranslation[(step * 3) + 1] = velocity.y;
				baked.RootTranslation[(step * 3) + 2] = velocity.z;
				baked.RootYaw[step] = yawRate;

				if (velocity.magnitude >= MinimumRootSpeed || Mathf.Abs(yawRate) >= MinimumRootYawRate)
				{
					hasRootMotion = true;
				}
			}

			// Entry i is the velocity from frame i to frame i + 1. After the last frame a looping clip starts over, and a
			// clip that does not loop holds its final pose without moving.
			var last = frameCount - 1;
			if (baked.Loop)
			{
				baked.RootTranslation[(last * 3) + 0] = baked.RootTranslation[0];
				baked.RootTranslation[(last * 3) + 1] = baked.RootTranslation[1];
				baked.RootTranslation[(last * 3) + 2] = baked.RootTranslation[2];
				baked.RootYaw[last] = baked.RootYaw[0];
			}

			if (hasRootMotion == false)
			{
				baked.RootTranslation = null;
				baked.RootYaw = null;
			}

			// Unity measures a clip's root speed when it imports it, independently of evaluation. A clip it says travels that
			// produced no root motion here may have its travel baked into the pose, or root motion may not have been applied.
			var importedSpeed = clip.averageSpeed.magnitude;
			if (hasRootMotion == false && importedSpeed >= 0.05f)
			{
				warnings.Add(
					$"Unity reports an average root speed of {importedSpeed.ToString("0.###", CultureInfo.InvariantCulture)} m/s, but " +
					"evaluating it produced no root motion. Check whether its root motion is baked into the pose.");
			}

			if (humanoid == false && hasRootMotion == false)
			{
				ReportBoneTravel(rig, baked, warnings);
			}

			foreach (var animationEvent in baked.Events)
			{
				if (animationEvent.objectReferenceParameter != null &&
					string.IsNullOrEmpty(AssetDatabase.GetAssetPath(animationEvent.objectReferenceParameter)))
				{
					warnings.Add(
						$"event '{animationEvent.functionName}' at {animationEvent.time.ToString("0.###", CultureInfo.InvariantCulture)} s " +
						$"has an object parameter ('{animationEvent.objectReferenceParameter.name}') that is not an asset, so it is not exported.");
				}
			}

			return baked;
		}

		/// <summary>
		/// Plays the clip from its start through every frame time and reads the rig's bones after each step. Each step starts
		/// with the rig root back at its rest pose, so what the root moved during the step is exactly that step's root motion.
		/// </summary>
		private static void Sample(
			BakeRig rig,
			AnimationClip clip,
			double[] times,
			BakedClip baked,
			Vector3[] stepTranslations,
			float[] stepYaws)
		{
			// A fresh binding per clip, from the rest pose, so a bone the previous clip moved and this one does not animate
			// is written at rest rather than where the previous clip left it.
			rig.RestorePose();
			rig.Animator.Rebind();

			var graph = PlayableGraph.Create("WolfEngine clip bake");
			try
			{
				graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
				var output = AnimationPlayableOutput.Create(graph, "Pose", rig.Animator);

				// A new playable starts at the clip's start. It is only ever advanced by Evaluate, never seeked: see the
				// class remarks.
				var playable = AnimationClipPlayable.Create(graph, clip);

				// Animator states default to no foot IK, so the baked pose matches a state playing the clip.
				playable.SetApplyFootIK(false);
				playable.SetApplyPlayableIK(false);
				output.SetSourcePlayable(playable);

				rig.ResetMotionRoot();
				graph.Evaluate(0.0f);
				rig.ReadPose(out baked.Positions[0], out baked.Rotations[0], out baked.Scales[0]);

				// The playable adds each step to its time, so each step is measured from where the previous one ended and
				// rounding does not build up over a long clip.
				var elapsed = 0.0;
				for (var frame = 1; frame < times.Length; frame++)
				{
					var step = (float)(times[frame] - elapsed);
					rig.ResetMotionRoot();
					graph.Evaluate(step);
					elapsed += step;

					rig.MeasureRootMotion(out var translation, out var yawDegrees);
					stepTranslations[frame - 1] = translation;
					stepYaws[frame - 1] = yawDegrees;

					rig.ReadPose(out baked.Positions[frame], out baked.Rotations[frame], out baked.Scales[frame]);
				}
			}
			finally
			{
				graph.Destroy();
				rig.RestorePose();
			}
		}

		/// <summary>
		/// Reports curves the bake cannot carry: transform curves whose path is not on the rig, and curves on anything other
		/// than a transform, such as blend shapes, materials or Animator parameters.
		/// </summary>
		private static void CheckBindings(BakeRig rig, AnimationClip clip, bool humanoid, List<string> warnings)
		{
			var unboundPaths = new SortedSet<string>(StringComparer.Ordinal);
			var otherCurves = new SortedSet<string>(StringComparer.Ordinal);
			foreach (var binding in AnimationUtility.GetCurveBindings(clip))
			{
				if (binding.type == typeof(Transform))
				{
					if (AnimationUtility.GetAnimatedObject(rig.Animator.gameObject, binding) == null)
					{
						unboundPaths.Add(binding.path);
					}

					continue;
				}

				if (binding.type == typeof(Animator) && IsHumanoidOrRootCurve(binding.propertyName))
				{
					continue;
				}

				if (binding.type == typeof(Animator))
				{
					otherCurves.Add($"Animator parameter '{binding.propertyName}'");
					continue;
				}

				otherCurves.Add($"{binding.type.Name}.{binding.propertyName} on '{binding.path}'");
			}

			foreach (var binding in AnimationUtility.GetObjectReferenceCurveBindings(clip))
			{
				otherCurves.Add($"{binding.type.Name}.{binding.propertyName} on '{binding.path}' (object references)");
			}

			if (unboundPaths.Count > 0)
			{
				var kind = humanoid ? "generic transform curves" : "transform curves";
				warnings.Add($"{unboundPaths.Count} animated paths of its {kind} are not on the rig, so they were not baked: {ListNames(unboundPaths)}.");
			}

			if (otherCurves.Count > 0)
			{
				warnings.Add($"{otherCurves.Count} curves that do not animate bones were not baked: {ListNames(otherCurves)}.");
			}
		}

		/// <summary>
		/// Whether an Animator curve drives the humanoid body rather than a parameter: a muscle, or a body, root motion or IK
		/// goal component such as <c>RootT.x</c> or <c>LeftFootQ.w</c>.
		/// </summary>
		private static bool IsHumanoidOrRootCurve(string property)
		{
			if (s_muscleNames == null)
			{
				s_muscleNames = new HashSet<string>(HumanTrait.MuscleName, StringComparer.Ordinal);
			}

			if (s_muscleNames.Contains(property)) return true;

			// Clips name finger muscles "LeftHand.Index.1 Stretched", where HumanTrait says "Left Index 1 Stretched".
			if (property.StartsWith("LeftHand.", StringComparison.Ordinal) || property.StartsWith("RightHand.", StringComparison.Ordinal))
			{
				return true;
			}

			var dot = property.LastIndexOf('.');
			if (dot < 2 || dot != property.Length - 2) return false;

			var component = property[dot - 1];
			if (component != 'T' && component != 'Q') return false;

			var goal = property.Substring(0, dot - 1);

			return goal == "Root" ||
			       goal == "Motion" ||
			       goal == "LeftFoot" ||
			       goal == "RightFoot" ||
			       goal == "LeftHand" ||
			       goal == "RightHand";
		}

		/// <summary>
		/// A generic clip without root motion keeps any travel in its bones, as Unity plays it when the rig's avatar names no
		/// root motion node. That is usually a rig set up without one rather than an intended in-place clip, so it is reported.
		/// </summary>
		private static void ReportBoneTravel(BakeRig rig, BakedClip baked, List<string> warnings)
		{
			var last = baked.FrameCount - 1;
			for (var bone = 0; bone < rig.BoneNames.Length; bone++)
			{
				if (rig.ParentIndices[bone] >= 0) continue;

				var startX = baked.Positions[0][bone * 3];
				var startZ = baked.Positions[0][(bone * 3) + 2];
				var endX = baked.Positions[last][bone * 3];
				var endZ = baked.Positions[last][(bone * 3) + 2];
				var travel = new Vector2(endX - startX, endZ - startZ).magnitude;
				if (travel < ReportedBoneTravel) continue;

				warnings.Add(
					$"top bone '{rig.BoneNames[bone]}' travels {travel.ToString("0.00", CultureInfo.InvariantCulture)} m, but Unity " +
					"extracts no root motion from it, so the travel stays in the bone track. Set a root motion node on the rig's " +
					"avatar if it should be root motion.");
			}
		}

		private static void WriteClip(BakedClip baked, string key, string sourceKey, string rigKey, List<string> warnings, string path)
		{
			var json = new ExportJsonWriter();
			json.BeginObject();
			json.Write("formatVersion", FormatVersion);
			json.Write("key", key);
			json.Write("sourceKey", sourceKey);
			json.Write("name", baked.Clip.name);
			json.Write("sourcePath", AssetDatabase.GetAssetPath(baked.Clip));
			json.Write("rigKey", rigKey);
			json.Write("frameRate", baked.FrameRate);
			json.Write("frameCount", baked.FrameCount);
			json.Write("length", baked.Length);
			json.Write("loop", baked.Loop);
			json.Write("humanoid", baked.Humanoid);
			json.WriteStrings("bones", baked.BoneNames);

			json.BeginArray("frames");
			for (var frame = 0; frame < baked.FrameCount; frame++)
			{
				json.BeginObject();
				json.WriteFloatArray("positions", baked.Positions[frame]);
				json.WriteFloatArray("rotations", baked.Rotations[frame]);
				json.WriteFloatArray("scales", baked.Scales[frame]);
				json.EndObject();
			}

			json.EndArray();

			json.BeginArray("events");
			foreach (var animationEvent in baked.Events)
			{
				json.BeginObject();
				json.Write("time", animationEvent.time);
				json.Write("functionName", animationEvent.functionName);
				json.Write("stringParameter", animationEvent.stringParameter);
				json.Write("intParameter", animationEvent.intParameter);
				json.Write("floatParameter", animationEvent.floatParameter);
				if (animationEvent.objectReferenceParameter != null)
				{
					var objectPath = AssetDatabase.GetAssetPath(animationEvent.objectReferenceParameter);
					if (string.IsNullOrEmpty(objectPath) == false)
					{
						json.Write("objectParameter", objectPath);
					}
				}

				json.EndObject();
			}

			json.EndArray();

			if (baked.RootTranslation != null)
			{
				json.BeginObject("rootMotion");
				json.WriteFloatArray("translation", baked.RootTranslation);
				json.WriteFloatArray("yaw", baked.RootYaw);
				json.EndObject();
			}

			json.WriteStrings("warnings", warnings);
			json.EndObject();
			json.Save(path);
		}

		private static void WriteIndex(BakeSession session)
		{
			var json = new ExportJsonWriter();
			json.BeginObject();
			json.Write("formatVersion", FormatVersion);
			json.Write("unityVersion", Application.unityVersion);
			json.WriteStrings("warnings", session.Warnings);

			json.BeginArray("clips");
			foreach (var entry in session.Entries.OrderBy(entry => entry.Key, StringComparer.Ordinal))
			{
				json.BeginObject();
				json.Write("key", entry.Key);
				json.Write("sourceKey", entry.SourceKey);
				json.Write("name", entry.Name);
				json.Write("sourcePath", entry.SourcePath);
				json.Write("file", entry.File);
				json.Write("rigKey", entry.RigKey);
				json.EndObject();
			}

			json.EndArray();
			json.EndObject();
			json.Save(Path.Combine(session.OutputFolder, IndexFileName));
		}

		private static string ListNames(IReadOnlyCollection<string> names)
		{
			var listed = string.Join(", ", names.Take(ListedNameCount).Select(name => $"'{name}'"));
			if (names.Count <= ListedNameCount) return listed;

			return $"{listed} and {names.Count - ListedNameCount} more";
		}

		private sealed class BakeSession
		{
			public BakeSession(string outputFolder)
			{
				OutputFolder = outputFolder;
			}

			public string OutputFolder { get; }

			public Dictionary<AnimationClip, string> Keys { get; } = new Dictionary<AnimationClip, string>();

			public List<ClipBake> Bakes { get; } = new List<ClipBake>();

			/// <summary>The rig keys each clip is requested on, across every request.</summary>
			public Dictionary<AnimationClip, HashSet<string>> RigsByClip { get; } = new Dictionary<AnimationClip, HashSet<string>>();

			/// <summary>Every clip already taken on by a request, per rig, so a clip requested twice on one rig is baked once.</summary>
			public HashSet<RigClip> Requested { get; } = new HashSet<RigClip>();

			/// <summary>The rig prefab each rig key names.</summary>
			public Dictionary<string, GameObject> RigPrefabs { get; } = new Dictionary<string, GameObject>(StringComparer.Ordinal);

			public List<IndexEntry> Entries { get; } = new List<IndexEntry>();

			public List<string> Warnings { get; } = new List<string>();
		}

		private readonly struct RigClip : IEquatable<RigClip>
		{
			public RigClip(string rigKey, AnimationClip clip)
			{
				RigKey = rigKey;
				Clip = clip;
			}

			public string RigKey { get; }

			public AnimationClip Clip { get; }

			public bool Equals(RigClip other)
			{
				return string.Equals(RigKey, other.RigKey, StringComparison.Ordinal) && Clip == other.Clip;
			}

			public override bool Equals(object obj)
			{
				return obj is RigClip other && Equals(other);
			}

			public override int GetHashCode()
			{
				return (StringComparer.Ordinal.GetHashCode(RigKey) * 397) ^ Clip.GetHashCode();
			}
		}

		private sealed class IndexEntry
		{
			public string Key;

			/// <summary>The clip's own key, which controllers refer to it by.</summary>
			public string SourceKey;

			public string Name;
			public string SourcePath;
			public string File;
			public string RigKey;
		}

		private sealed class BakedClip
		{
			public AnimationClip Clip;
			public float FrameRate;
			public int FrameCount;
			public float Length;
			public bool Loop;
			public bool Humanoid;
			public string[] BoneNames;
			public float[][] Positions;
			public float[][] Rotations;
			public float[][] Scales;
			public AnimationEvent[] Events;

			/// <summary>
			/// Root velocity per frame in rig space (see the class remarks), in metres per second; null when the clip has no
			/// root motion.
			/// </summary>
			public float[] RootTranslation;

			/// <summary>Root turn rate per frame about +Y, in degrees per second; positive turns +Z towards +X.</summary>
			public float[] RootYaw;
		}

		/// <summary>
		/// An instance of the rig prefab to evaluate clips on, at the origin, with its scripts removed and its Animator set up
		/// for baking. Destroyed by <see cref="Dispose"/>.
		/// </summary>
		private sealed class BakeRig : IDisposable
		{
			private static readonly Dictionary<Type, List<Type>> s_requiredTypes = new Dictionary<Type, List<Type>>();

			private GameObject _holder;
			private Transform _prefabRoot;
			private Transform _motionRoot;
			private Transform[] _bones;
			private Vector3[] _restPositions;
			private Quaternion[] _restRotations;
			private Vector3[] _restScales;
			private Vector3 _rootRestLocalPosition;
			private Quaternion _rootRestLocalRotation;
			private Vector3 _rootRestWorldPosition;
			private Quaternion _rootRestWorldRotation;
			private Quaternion _rootRestRotationInPrefab;

			public Animator Animator { get; private set; }

			public bool IsHuman { get; private set; }

			/// <summary>Bone names as the character export writes them: a name the rig repeats is the bone's path from the prefab root.</summary>
			public string[] BoneNames { get; private set; }

			/// <summary>Each bone's parent bone index, or -1 for a top bone.</summary>
			public int[] ParentIndices { get; private set; }

			public static BakeRig Create(GameObject prefab, List<string> warnings)
			{
				var rig = new BakeRig();

				// Instantiated under an inactive holder, so the prefab's scripts are removed before anything wakes up.
				rig._holder = new GameObject("WolfEngine clip bake");
				rig._holder.hideFlags = HideFlags.HideAndDontSave;
				rig._holder.SetActive(false);
				var instance = UnityEngine.Object.Instantiate(prefab, rig._holder.transform, false);
				instance.name = prefab.name;
				instance.transform.localPosition = Vector3.zero;
				instance.transform.localRotation = Quaternion.identity;
				rig._prefabRoot = instance.transform;
				RemoveScripts(instance, warnings);

				// The same Animator the character export places the rig in.
				var animator = instance.GetComponentInChildren<Animator>(true);
				if (animator == null)
				{
					animator = instance.AddComponent<Animator>();
				}

				// The rig's own controller would otherwise compete with the bake's graph.
				animator.runtimeAnimatorController = null;
				animator.applyRootMotion = true;
				animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
				animator.fireEvents = false;
				animator.logWarnings = false;
				animator.enabled = true;
				rig.Animator = animator;
				rig.IsHuman = animator.avatar != null && animator.avatar.isHuman;

				rig._holder.SetActive(true);
				if (animator.hasTransformHierarchy == false)
				{
					AnimatorUtility.DeoptimizeTransformHierarchy(animator.gameObject);
					warnings.Add(
						$"Rig '{prefab.name}' was imported with Optimize Game Objects, so its prefab has no bone transforms; " +
						"they were restored on the bake instance, but the character export will not have them either.");
				}

				// Binds the Animator to the instance's hierarchy as it now is.
				animator.Rebind();
				rig.CollectBones(instance, prefab.name, warnings);
				rig.CaptureRestPose();

				return rig;
			}

			public void Dispose()
			{
				if (_holder != null)
				{
					UnityEngine.Object.DestroyImmediate(_holder);
				}

				_holder = null;
			}

			/// <summary>Puts every bone and the rig root back at the prefab's rest pose.</summary>
			public void RestorePose()
			{
				for (var i = 0; i < _bones.Length; i++)
				{
					_bones[i].localPosition = _restPositions[i];
					_bones[i].localRotation = _restRotations[i];
					_bones[i].localScale = _restScales[i];
				}

				ResetMotionRoot();
			}

			/// <summary>Puts the object root motion moves back where it rests, so the next step measures its motion from there.</summary>
			public void ResetMotionRoot()
			{
				_motionRoot.localPosition = _rootRestLocalPosition;
				_motionRoot.localRotation = _rootRestLocalRotation;
			}

			/// <summary>
			/// The root motion of the last evaluation, which Unity applied to the transform of the rig root (the Animator's
			/// object), moved from its rest pose: the translation in rig space (see <see cref="ClipBaker"/>) and the turn about
			/// the root's up axis. The rotation is taken as a local delta; for an upright root, as every character root is, its
			/// yaw is the same either way round.
			/// </summary>
			public void MeasureRootMotion(out Vector3 translation, out float yawDegrees)
			{
				// Into the prefab root's units, then from its axes into the Animator's.
				var moved = _prefabRoot.InverseTransformVector(_motionRoot.position - _rootRestWorldPosition);
				translation = Quaternion.Inverse(_rootRestRotationInPrefab) * moved;

				var turned = Quaternion.Inverse(_rootRestWorldRotation) * _motionRoot.rotation;
				yawDegrees = GetYawDegrees(turned);
			}

			/// <summary>Reads every bone's local transform. The rig root, if it is a bone, keeps its rest pose: its motion is root motion.</summary>
			public void ReadPose(out float[] positions, out float[] rotations, out float[] scales)
			{
				positions = new float[_bones.Length * 3];
				rotations = new float[_bones.Length * 4];
				scales = new float[_bones.Length * 3];
				for (var i = 0; i < _bones.Length; i++)
				{
					var bone = _bones[i];
					var atRest = bone == _motionRoot;
					var position = atRest ? _restPositions[i] : bone.localPosition;
					var rotation = atRest ? _restRotations[i] : bone.localRotation;
					var scale = atRest ? _restScales[i] : bone.localScale;

					positions[(i * 3) + 0] = position.x;
					positions[(i * 3) + 1] = position.y;
					positions[(i * 3) + 2] = position.z;
					rotations[(i * 4) + 0] = rotation.x;
					rotations[(i * 4) + 1] = rotation.y;
					rotations[(i * 4) + 2] = rotation.z;
					rotations[(i * 4) + 3] = rotation.w;
					scales[(i * 3) + 0] = scale.x;
					scales[(i * 3) + 1] = scale.y;
					scales[(i * 3) + 2] = scale.z;
				}
			}

			/// <summary>The heading change of a rotation about +Y, in degrees; positive turns +Z towards +X.</summary>
			private static float GetYawDegrees(Quaternion rotation)
			{
				var forward = rotation * Vector3.forward;
				if ((forward.x * forward.x) + (forward.z * forward.z) < 1e-12f) return 0.0f;

				return Mathf.Atan2(forward.x, forward.z) * Mathf.Rad2Deg;
			}

			/// <summary>
			/// Destroys every script on the instance before it is activated, so no game code wakes up on it. Unity refuses to
			/// remove a component that another one on the same object requires (<see cref="RequireComponent"/>), so on each
			/// object a script goes only once nothing left there requires it: dependents first.
			/// </summary>
			private static void RemoveScripts(GameObject instance, List<string> warnings)
			{
				foreach (var transform in instance.GetComponentsInChildren<Transform>(true))
				{
					var remaining = transform.GetComponents<MonoBehaviour>()
						.Where(behaviour => behaviour != null)
						.ToList();
					while (remaining.Count > 0)
					{
						// The last removable one first, since dependents are usually added after what they require.
						var index = remaining.FindLastIndex(behaviour => IsRequiredOnItsObject(behaviour) == false);
						if (index < 0)
						{
							var names = string.Join(", ", remaining.Select(behaviour => behaviour.GetType().Name));
							warnings.Add(
								$"Rig '{instance.name}': scripts on '{transform.name}' require each other ({names}), so they could not be " +
								"removed and run on the bake instance.");
							break;
						}

						UnityEngine.Object.DestroyImmediate(remaining[index]);
						remaining.RemoveAt(index);
					}
				}
			}

			/// <summary>Whether another component on the same object requires <paramref name="behaviour"/>'s type.</summary>
			private static bool IsRequiredOnItsObject(MonoBehaviour behaviour)
			{
				var type = behaviour.GetType();
				foreach (var other in behaviour.GetComponents<Component>())
				{
					if (other == null || other == behaviour) continue;

					foreach (var required in GetRequiredTypes(other.GetType()))
					{
						if (required.IsAssignableFrom(type))
						{
							return true;
						}
					}
				}

				return false;
			}

			/// <summary>The component types that <paramref name="type"/> requires, its base classes' requirements included.</summary>
			private static List<Type> GetRequiredTypes(Type type)
			{
				if (s_requiredTypes.TryGetValue(type, out var required))
				{
					return required;
				}

				required = new List<Type>();
				foreach (RequireComponent attribute in type.GetCustomAttributes(typeof(RequireComponent), true))
				{
					AddRequiredType(required, attribute.m_Type0);
					AddRequiredType(required, attribute.m_Type1);
					AddRequiredType(required, attribute.m_Type2);
				}

				s_requiredTypes.Add(type, required);

				return required;
			}

			private static void AddRequiredType(List<Type> required, Type type)
			{
				if (type != null)
				{
					required.Add(type);
				}
			}

			/// <summary>
			/// The rig's bones, named and ordered exactly as the character export names and orders them
			/// (<see cref="CharacterRig"/>), since the clip's tracks bind to the imported skeleton by those names.
			/// </summary>
			private void CollectBones(GameObject instance, string rigName, List<string> warnings)
			{
				_motionRoot = Animator.transform;

				// The character export reports the rig's naming and placement already.
				var rig = CharacterRig.Describe(instance, new List<string>());
				_bones = rig.Bones.ToArray();
				BoneNames = rig.BoneNames.ToArray();
				ParentIndices = rig.BoneParents.ToArray();
				if (_bones.Length == 0)
				{
					warnings.Add($"Rig '{rigName}' has no bones that its skinned renderers use, so no clip can be baked onto it.");
				}

				var outside = _bones.Count(bone => bone != _motionRoot && bone.IsChildOf(_motionRoot) == false);
				if (outside > 0)
				{
					warnings.Add($"Rig '{rigName}': {outside} bones are not below its Animator, which cannot animate them; they keep their rest pose.");
				}
			}

			private void CaptureRestPose()
			{
				_restPositions = new Vector3[_bones.Length];
				_restRotations = new Quaternion[_bones.Length];
				_restScales = new Vector3[_bones.Length];
				for (var i = 0; i < _bones.Length; i++)
				{
					_restPositions[i] = _bones[i].localPosition;
					_restRotations[i] = _bones[i].localRotation;
					_restScales[i] = _bones[i].localScale;
				}

				_rootRestLocalPosition = _motionRoot.localPosition;
				_rootRestLocalRotation = _motionRoot.localRotation;
				_rootRestWorldPosition = _motionRoot.position;
				_rootRestWorldRotation = _motionRoot.rotation;
				_rootRestRotationInPrefab = Quaternion.Inverse(_prefabRoot.rotation) * _motionRoot.rotation;
			}
		}
	}
}
