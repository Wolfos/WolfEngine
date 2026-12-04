using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.UnityImport;

/// <param name="ClipAsset">The node id of the imported clip.</param>
/// <param name="Path">The project-relative path of the <c>.anim.json</c> written.</param>
/// <param name="Warnings">What was converted approximately, and what the Unity bake reported.</param>
/// <param name="Skipped">What was left out, such as bones the skeleton does not have.</param>
public sealed record UnityImportedClip(Guid ClipAsset, string Path, IReadOnlyList<string> Warnings, IReadOnlyList<string> Skipped);

/// <param name="Clip">The authored clip, valid and ready to write.</param>
public sealed record UnityClipConversion(AuthoredAnimationClipFile Clip, IReadOnlyList<string> Warnings, IReadOnlyList<string> Skipped);

/// <summary>
/// Imports clips baked by the Unity exporter's <c>ClipBaker</c> as authored <c>.anim.json</c> clips bound to a skeleton, so
/// they are ordinary editable clips that sets and graphs reference like any other.
/// </summary>
/// <remarks>
/// <para>
/// Bone keys stay on the baked frames. A channel that never changes becomes one key, and a bone that never leaves the
/// skeleton's bind pose gets no track, since untracked bones hold their bind pose anyway. Tracks bind by bone name, so a bone
/// the skeleton does not have is left out.
/// </para>
/// <para>
/// The baker spreads its frames over the whole Unity clip, so a clip whose length is not a whole number of frames is
/// stretched by less than a frame to end on one. Event times and root motion speeds are scaled with it, which keeps markers on
/// the same poses and the distance travelled per cycle unchanged.
/// </para>
/// <para>
/// Root motion becomes the curves <see cref="RootMotionVelocityX"/>, <see cref="RootMotionVelocityY"/>,
/// <see cref="RootMotionVelocityZ"/> (metres per second in the character's frame) and <see cref="RootMotionYawRate"/>
/// (degrees per second about +Y, positive turning +Z towards +X). They step rather than interpolate: each key holds the
/// average velocity until the next frame, so integrating them moves a character exactly as far as Unity did.
/// </para>
/// <para>
/// Events become markers named after their function, with the parameter appended as <c>Function:parameter</c> when one is
/// set. Unity passes a function only the parameter its signature takes, which the export cannot tell, so when several are set
/// the string wins over the int and the int over the float.
/// </para>
/// <para>
/// Clip files go in the target folder under the clip's name. Where two clips baked onto the same rig share a name, as
/// single-take model files often do, the source file's name is put in front, and failing that the clip key is used. A clip
/// baked onto several rigs keeps its name on each, so each rig's clips go in a folder of their own. Asset ids are derived
/// from the clip's path on its first import and kept after that, so importing again keeps every reference to the clip.
/// Importing again replaces the clip's contents.
/// </para>
/// </remarks>
public sealed class UnityClipImporter
{
	public const string RootMotionVelocityX = "RootMotion.VelocityX";
	public const string RootMotionVelocityY = "RootMotion.VelocityY";
	public const string RootMotionVelocityZ = "RootMotion.VelocityZ";
	public const string RootMotionYawRate = "RootMotion.YawRate";

	/// <summary>Two values of a baked channel this close are the same value: the bake reads static bones back unchanged.</summary>
	private const float ConstantTolerance = 1e-5f;

	/// <summary>
	/// A static bone this close to the skeleton's bind pose is left untracked. Wider than <see cref="ConstantTolerance"/>, since
	/// the bind pose went through the character's glTF and the model importer.
	/// </summary>
	private const float BindPoseTolerance = 1e-4f;

	private const int ListedNameCount = 5;

	private readonly IEditorProjectService _projectService;
	private readonly IAssetMetadataStore _metadataStore;

	/// <param name="projectService">
	/// The open project. A tool without the editor can use an <see cref="EditorProjectService"/> over a
	/// <see cref="ProjectAssetPipelineService"/>.
	/// </param>
	public UnityClipImporter(IEditorProjectService projectService, IAssetMetadataStore metadataStore)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore));
	}

	/// <summary>
	/// Converts the clip <paramref name="clipKey"/> of the export in <paramref name="exportFolder"/>, writes it as an authored
	/// clip under <paramref name="targetFolder"/> and imports it.
	/// </summary>
	/// <param name="skeletonAsset">
	/// The skeleton the clip binds to: the one imported from the character the clip was baked onto. When it is not imported
	/// yet, the clip is bound to it all the same but its bones are not checked against it.
	/// </param>
	/// <param name="targetFolder">
	/// A project-relative folder under <c>Assets</c>. Clips baked onto different rigs can share a file name
	/// (<see cref="AssignFileNames"/>), so each rig's clips need a folder of their own.
	/// </param>
	/// <exception cref="FileNotFoundException">The export has no such clip.</exception>
	/// <exception cref="InvalidDataException">The clip file is malformed.</exception>
	public UnityImportedClip ImportClip(string exportFolder, string clipKey, Guid skeletonAsset, string targetFolder)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(exportFolder);
		ArgumentException.ThrowIfNullOrWhiteSpace(clipKey);

		var folder = ProjectPathUtility.NormalizeAssetsFolderPath(targetFolder);
		var index = UnityClipIndexExport.TryLoad(exportFolder);
		var entry = index?.Clips.FirstOrDefault(clip => string.Equals(clip.Key, clipKey, StringComparison.Ordinal));
		var file = string.IsNullOrWhiteSpace(entry?.File) ? $"clips/{clipKey}{UnityClipExport.Extension}" : entry.File;
		var export = UnityClipExport.Load(Path.Combine(exportFolder, file));
		if (string.Equals(export.Key, clipKey, StringComparison.Ordinal) == false)
		{
			throw new InvalidDataException($"Clip export '{file}' holds clip '{export.Key}', not '{clipKey}'.");
		}

		var warnings = new List<string>();
		var skeleton = LoadSkeleton(skeletonAsset, warnings);
		var conversion = Convert(export, skeletonAsset, skeleton);
		warnings.AddRange(conversion.Warnings);

		var relativePath = $"{folder}/{GetFileName(index, export)}{AuthoredAnimationClipFile.Extension}";
		var absolutePath = _projectService.GetAbsolutePath(relativePath);
		AuthoredAnimationClipJson.Write(absolutePath, conversion.Clip);
		var clipAsset = EnsureMetadata(relativePath, absolutePath);
		_projectService.RefreshAssetSource(relativePath);

		if (_projectService.TryGetAsset(clipAsset, out _) == false)
		{
			warnings.Add($"'{relativePath}' was written, but the project did not import it.");
		}

		return new UnityImportedClip(clipAsset, relativePath, warnings, conversion.Skipped);
	}

	/// <summary>
	/// Converts a baked clip into an authored clip bound to <paramref name="skeletonAsset"/>. With the skeleton's data, tracks
	/// of bones it lacks are skipped and bones that stay at its bind pose are left untracked; without it, every bone is kept.
	/// </summary>
	/// <exception cref="InvalidDataException">The clip's frames do not match its bones or frame count.</exception>
	public static UnityClipConversion Convert(UnityClipExport export, Guid skeletonAsset, ImportedSkeletonAssetFile? skeleton)
	{
		ArgumentNullException.ThrowIfNull(export);

		Validate(export);

		var warnings = new List<string>();
		var skipped = new List<string>();
		var framesPerSecond = Math.Clamp((int)MathF.Round(export.FrameRate), 1, AuthoredAnimationClipFile.MaxFramesPerSecond);
		if (MathF.Abs(framesPerSecond - export.FrameRate) > 0.001f)
		{
			warnings.Add(
				$"The clip was baked at {export.FrameRate.ToString(CultureInfo.InvariantCulture)} frames per second, which is not " +
				$"a whole number; it plays at {framesPerSecond}, so it runs at a slightly different speed.");
		}

		var clip = new AuthoredAnimationClipFile
		{
			Skeleton = new AssetRef<Skeleton>
			{
				NodeId = skeletonAsset
			},
			FramesPerSecond = framesPerSecond,
			LengthFrames = Math.Max(1, export.FrameCount - 1),
			Loop = export.Loop
		};

		// Seconds of the authored clip per second of the Unity clip.
		var duration = clip.GetDurationSeconds();
		var timeScale = export.Length > 0.0f ? duration / export.Length : 1.0f;

		AddBoneTracks(export, skeleton, clip, warnings, skipped);
		AddRootMotionCurves(export, timeScale, clip, warnings);
		AddMarkers(export, timeScale, clip, warnings, skipped);
		foreach (var warning in export.Warnings)
		{
			warnings.Add($"Unity bake: {warning}");
		}

		clip.Validate();

		return new UnityClipConversion(clip, warnings, skipped);
	}

	/// <summary>
	/// The file name, without extension, each clip of an export is written under: its name, or where clips baked onto the
	/// same rig share a name, the source file's name and its name, or failing that its key. Names compare without case, as
	/// file systems often do. Each rig's clips are named apart from each other only, so a clip baked onto several rigs has
	/// the same name on each.
	/// </summary>
	public static IReadOnlyDictionary<string, string> AssignFileNames(IReadOnlyList<UnityClipIndexEntry> clips)
	{
		ArgumentNullException.ThrowIfNull(clips);

		var names = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (var rig in clips.GroupBy(clip => clip.RigKey ?? string.Empty, StringComparer.Ordinal))
		{
			foreach (var (key, name) in AssignFileNamesOnRig(rig.ToList()))
			{
				names.TryAdd(key, name);
			}
		}

		return names;
	}

	/// <summary>Names the clips baked onto one rig apart from each other.</summary>
	private static Dictionary<string, string> AssignFileNamesOnRig(IReadOnlyList<UnityClipIndexEntry> clips)
	{
		var candidates = new Dictionary<string, string[]>(StringComparer.Ordinal);
		foreach (var clip in clips)
		{
			if (string.IsNullOrWhiteSpace(clip.Key) || candidates.ContainsKey(clip.Key)) continue;

			var name = GetBaseFileName(clip.Name);
			var source = Path.GetFileNameWithoutExtension(clip.SourcePath ?? string.Empty);
			var qualified = string.IsNullOrWhiteSpace(source) ? name : GetBaseFileName($"{source} {clip.Name}");
			candidates.Add(clip.Key, [name, qualified, GetBaseFileName(clip.Key)]);
		}

		// Every clip whose name another clip also has moves on to its next candidate, until the names are unique or the clips
		// use their keys, which are unique. Levels only rise, so this ends.
		var levels = candidates.Keys.ToDictionary(key => key, _ => 0, StringComparer.Ordinal);
		const int keyLevel = 2;
		while (true)
		{
			var shared = levels
				.GroupBy(level => candidates[level.Key][level.Value], StringComparer.OrdinalIgnoreCase)
				.Where(group => group.Count() > 1)
				.SelectMany(group => group)
				.Where(level => level.Value < keyLevel)
				.Select(level => level.Key)
				.ToList();
			if (shared.Count == 0) break;

			foreach (var key in shared)
			{
				levels[key]++;
			}
		}

		return levels.ToDictionary(level => level.Key, level => candidates[level.Key][level.Value], StringComparer.Ordinal);
	}

	/// <summary>The clip's file name from <see cref="AssignFileNames"/>, or its own name when the export has no index listing it.</summary>
	private static string GetFileName(UnityClipIndexExport? index, UnityClipExport export)
	{
		if (index is not null && AssignFileNames(index.Clips).TryGetValue(export.Key, out var fileName))
		{
			return fileName;
		}

		return GetBaseFileName(export.Name);
	}

	private static void Validate(UnityClipExport export)
	{
		if (float.IsFinite(export.FrameRate) == false || export.FrameRate <= 0.0f)
		{
			throw new InvalidDataException($"Clip '{export.Key}' has frame rate {export.FrameRate}.");
		}

		if (float.IsFinite(export.Length) == false || export.Length < 0.0f)
		{
			throw new InvalidDataException($"Clip '{export.Key}' has length {export.Length}.");
		}

		if (export.FrameCount < 1 || export.Frames is null || export.Frames.Count != export.FrameCount)
		{
			throw new InvalidDataException(
				$"Clip '{export.Key}' says it has {export.FrameCount} frames but holds {export.Frames?.Count ?? 0}.");
		}

		if (export.Bones is null || export.Events is null || export.Warnings is null)
		{
			throw new InvalidDataException($"Clip '{export.Key}' is missing its bones, events or warnings.");
		}

		var boneCount = export.Bones.Count;
		for (var frame = 0; frame < export.Frames.Count; frame++)
		{
			var values = export.Frames[frame];
			if (values is not { Positions: { } positions, Rotations: { } rotations, Scales: { } scales } ||
			    positions.Length != boneCount * 3 ||
			    rotations.Length != boneCount * 4 ||
			    scales.Length != boneCount * 3)
			{
				throw new InvalidDataException(
					$"Frame {frame} of clip '{export.Key}' does not hold three position, four rotation and three scale values " +
					$"for each of its {boneCount} bones.");
			}

			var finite =
				positions.All(float.IsFinite) &&
				rotations.All(float.IsFinite) &&
				scales.All(float.IsFinite);
			if (finite == false)
			{
				throw new InvalidDataException($"Frame {frame} of clip '{export.Key}' holds a value that is not finite.");
			}
		}
	}

	private static void AddBoneTracks(
		UnityClipExport export,
		ImportedSkeletonAssetFile? skeleton,
		AuthoredAnimationClipFile clip,
		List<string> warnings,
		List<string> skipped)
	{
		Dictionary<string, int>? skeletonBones = null;
		if (skeleton is not null)
		{
			skeletonBones = new Dictionary<string, int>(StringComparer.Ordinal);
			for (var i = 0; i < skeleton.BoneNames.Length; i++)
			{
				skeletonBones.TryAdd(skeleton.BoneNames[i], i);
			}
		}

		var seen = new HashSet<string>(StringComparer.Ordinal);
		var missing = new List<string>();
		var matched = 0;
		var degenerateRotations = 0;
		for (var bone = 0; bone < export.Bones.Count; bone++)
		{
			var name = export.Bones[bone];
			if (string.IsNullOrWhiteSpace(name))
			{
				skipped.Add($"Bone {bone} has no name.");
				continue;
			}

			if (seen.Add(name) == false)
			{
				skipped.Add($"Bone '{name}' appears more than once; its first track is kept.");
				continue;
			}

			var bindIndex = -1;
			if (skeletonBones is not null && skeletonBones.TryGetValue(name, out bindIndex) == false)
			{
				missing.Add(name);
				continue;
			}

			matched++;
			var positions = new Vector3[export.Frames.Count];
			var rotations = new Quaternion[export.Frames.Count];
			var scales = new Vector3[export.Frames.Count];
			for (var frame = 0; frame < export.Frames.Count; frame++)
			{
				var values = export.Frames[frame];
				positions[frame] = ReadVector3(values.Positions, bone);
				scales[frame] = ReadVector3(values.Scales, bone);
				rotations[frame] = ReadRotation(values.Rotations, bone, ref degenerateRotations);
			}

			if (skeleton is not null && IsAtBindPose(positions, rotations, scales, skeleton.BindPoseLocal[bindIndex]))
			{
				continue;
			}

			var track = AuthoredTransformTrack.ForBone(name);
			SetKeys(track.Position, positions, (a, b) => IsNear(a, b, ConstantTolerance));
			SetKeys(track.Rotation, rotations, (a, b) => IsNear(a, b, ConstantTolerance));
			SetKeys(track.Scale, scales, (a, b) => IsNear(a, b, ConstantTolerance));
			clip.TransformTracks.Add(track);
		}

		if (degenerateRotations > 0)
		{
			warnings.Add($"{degenerateRotations} bone rotations had no length and were replaced by the identity.");
		}

		if (missing.Count > 0)
		{
			skipped.Add($"{missing.Count} bones are not in skeleton '{skeleton!.Name}', so their tracks were left out: {ListNames(missing)}.");
		}

		if (skeleton is not null && matched == 0 && export.Bones.Count > 0)
		{
			warnings.Add($"None of the clip's bones are in skeleton '{skeleton.Name}', so the clip does not animate it.");
		}
	}

	/// <summary>Keys every frame, or only the first when the channel never changes.</summary>
	private static void SetKeys<T>(AuthoredKeyCurve<T> curve, T[] values, Func<T, T, bool> same)
		where T : struct
	{
		var constant = values.All(value => same(value, values[0]));
		if (constant)
		{
			curve.Set(0, values[0]);
			return;
		}

		for (var frame = 0; frame < values.Length; frame++)
		{
			curve.Set(frame, values[frame]);
		}
	}

	private static bool IsAtBindPose(Vector3[] positions, Quaternion[] rotations, Vector3[] scales, BoneTransform bind)
	{
		return positions.All(position => IsNear(position, bind.Position, BindPoseTolerance)) &&
		       rotations.All(rotation => IsNear(rotation, bind.Rotation, BindPoseTolerance)) &&
		       scales.All(scale => IsNear(scale, bind.Scale, BindPoseTolerance));
	}

	private static bool IsNear(Vector3 a, Vector3 b, float tolerance)
	{
		var difference = Vector3.Abs(a - b);

		return difference.X <= tolerance &&
		       difference.Y <= tolerance &&
		       difference.Z <= tolerance;
	}

	/// <summary>Compares rotations component by component, treating q and -q as the same rotation.</summary>
	private static bool IsNear(Quaternion a, Quaternion b, float tolerance)
	{
		if (Quaternion.Dot(a, b) < 0.0f)
		{
			b = Quaternion.Negate(b);
		}

		return MathF.Abs(a.X - b.X) <= tolerance &&
		       MathF.Abs(a.Y - b.Y) <= tolerance &&
		       MathF.Abs(a.Z - b.Z) <= tolerance &&
		       MathF.Abs(a.W - b.W) <= tolerance;
	}

	private static Vector3 ReadVector3(float[] values, int bone)
	{
		return new Vector3(values[bone * 3], values[(bone * 3) + 1], values[(bone * 3) + 2]);
	}

	private static Quaternion ReadRotation(float[] values, int bone, ref int degenerateCount)
	{
		var rotation = new Quaternion(values[bone * 4], values[(bone * 4) + 1], values[(bone * 4) + 2], values[(bone * 4) + 3]);
		if (rotation.LengthSquared() <= 1e-12f)
		{
			degenerateCount++;
			return Quaternion.Identity;
		}

		return Quaternion.Normalize(rotation);
	}

	private static void AddRootMotionCurves(UnityClipExport export, float timeScale, AuthoredAnimationClipFile clip, List<string> warnings)
	{
		if (export.RootMotion is not { } motion) return;

		var frameCount = export.FrameCount;
		if (motion.Translation?.Length != frameCount * 3 || motion.Yaw?.Length != frameCount)
		{
			warnings.Add(
				$"Root motion holds {motion.Translation?.Length ?? 0} translation and {motion.Yaw?.Length ?? 0} yaw values for " +
				$"{frameCount} frames, so it was left out.");
			return;
		}

		if (motion.Translation.All(float.IsFinite) == false || motion.Yaw.All(float.IsFinite) == false)
		{
			warnings.Add("Root motion holds a value that is not finite, so it was left out.");
			return;
		}

		// A stretched clip covers the same distance in more time.
		var speedScale = timeScale > 0.0f ? 1.0f / timeScale : 1.0f;
		var x = new float[frameCount];
		var y = new float[frameCount];
		var z = new float[frameCount];
		var yaw = new float[frameCount];
		for (var frame = 0; frame < frameCount; frame++)
		{
			x[frame] = motion.Translation[frame * 3] * speedScale;
			y[frame] = motion.Translation[(frame * 3) + 1] * speedScale;
			z[frame] = motion.Translation[(frame * 3) + 2] * speedScale;
			yaw[frame] = motion.Yaw[frame] * speedScale;
		}

		clip.Curves.Add(CreateStepCurve(RootMotionVelocityX, x, clip));
		clip.Curves.Add(CreateStepCurve(RootMotionVelocityY, y, clip));
		clip.Curves.Add(CreateStepCurve(RootMotionVelocityZ, z, clip));
		clip.Curves.Add(CreateStepCurve(RootMotionYawRate, yaw, clip));
	}

	/// <summary>A key per frame that changes value, holding until the next; dropping the repeats loses nothing.</summary>
	private static AnimationCurve CreateStepCurve(string name, float[] values, AuthoredAnimationClipFile clip)
	{
		var times = new List<float>();
		var keys = new List<float>();
		var lastFrame = Math.Min(values.Length - 1, clip.LengthFrames);
		for (var frame = 0; frame <= lastFrame; frame++)
		{
			if (keys.Count > 0 && keys[^1] == values[frame]) continue;

			times.Add(clip.FrameToSeconds(frame));
			keys.Add(values[frame]);
		}

		return new AnimationCurve
		{
			Name = name,
			Interpolation = CurveInterpolation.Constant,
			Times = times.ToArray(),
			Values = keys.ToArray()
		};
	}

	private static void AddMarkers(
		UnityClipExport export,
		float timeScale,
		AuthoredAnimationClipFile clip,
		List<string> warnings,
		List<string> skipped)
	{
		var duration = clip.GetDurationSeconds();
		var halfFrame = 0.5f / clip.FramesPerSecond;
		foreach (var animationEvent in export.Events.OrderBy(animationEvent => animationEvent.Time))
		{
			var time = animationEvent.Time.ToString("0.###", CultureInfo.InvariantCulture);
			var function = animationEvent.FunctionName?.Trim() ?? string.Empty;
			if (function.Length == 0)
			{
				skipped.Add($"The event at {time} s calls no function.");
				continue;
			}

			var markerTime = animationEvent.Time * timeScale;
			if (float.IsFinite(markerTime) == false)
			{
				skipped.Add($"Event '{function}' has a time that is not finite.");
				continue;
			}

			if (markerTime < -halfFrame || markerTime > duration + halfFrame)
			{
				warnings.Add($"Event '{function}' at {time} s is outside the clip; its marker was moved to the nearest end.");
			}

			clip.Markers.Add(new AnimationMarker
			{
				Name = GetMarkerName(animationEvent, function, warnings),
				Time = Math.Clamp(markerTime, 0.0f, duration)
			});
		}
	}

	/// <summary>The function, with its parameter appended when one is set: the string, else the int, else the float.</summary>
	private static string GetMarkerName(UnityClipEventExport animationEvent, string function, List<string> warnings)
	{
		var parameters = new List<string>();
		if (string.IsNullOrEmpty(animationEvent.StringParameter) == false)
		{
			parameters.Add(animationEvent.StringParameter);
		}

		if (animationEvent.IntParameter != 0)
		{
			parameters.Add(animationEvent.IntParameter.ToString(CultureInfo.InvariantCulture));
		}

		if (animationEvent.FloatParameter != 0.0f && float.IsFinite(animationEvent.FloatParameter))
		{
			parameters.Add(animationEvent.FloatParameter.ToString(CultureInfo.InvariantCulture));
		}

		if (parameters.Count == 0) return function;

		if (parameters.Count > 1)
		{
			warnings.Add(
				$"Event '{function}' sets several parameters ({string.Join(", ", parameters)}); its marker keeps " +
				$"'{parameters[0]}', since the export cannot tell which one the function takes.");
		}

		return $"{function}:{parameters[0]}";
	}

	private ImportedSkeletonAssetFile? LoadSkeleton(Guid skeletonAsset, List<string> warnings)
	{
		if (skeletonAsset == Guid.Empty)
		{
			warnings.Add("No skeleton was given, so the clip is bound to none and its bones were not checked.");
			return null;
		}

		if (_projectService.TryGetAsset(skeletonAsset, out var entry) == false || entry.Type != AssetType.Skeleton)
		{
			warnings.Add(
				$"Skeleton {skeletonAsset} is not an imported skeleton yet, so the clip's bones were not checked against it. " +
				"The clip is bound to it and imports again once it is.");
			return null;
		}

		return SkeletonSerializer.Read(_projectService.GetAbsoluteAssetPath(skeletonAsset, entry.RelativeAssetPath));
	}

	/// <summary>
	/// Keeps the ids of a clip imported before. A new clip gets ids derived from its path, so importing into a fresh project
	/// gives every clip the same ids as last time.
	/// </summary>
	private Guid EnsureMetadata(string relativePath, string absolutePath)
	{
		var metaPath = AssetFileExtensions.GetMetaPath(absolutePath);
		if (File.Exists(metaPath))
		{
			var existing = _metadataStore.Load(metaPath).SubAssets.FirstOrDefault(subAsset => subAsset.Key == "main");
			if (existing is not null && existing.NodeId != Guid.Empty)
			{
				return existing.NodeId;
			}
		}

		var nodeId = CreateId(relativePath + ":main");
		_metadataStore.Save(metaPath, new AssetSourceMetaFile
		{
			SourceId = CreateId(relativePath),
			ImporterId = AssetImporterIds.AnimationClip,
			ImporterVersion = 1,
			SubAssets =
			[
				new AssetSubAssetManifestEntry
				{
					Key = "main",
					NodeId = nodeId,
					Type = AssetType.AnimationClip,
					Name = Path.GetFileName(relativePath)
				}
			]
		});

		return nodeId;
	}

	private static Guid CreateId(string text)
	{
		var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("WolfEngine:UnityClipImporter:" + text));

		return new Guid(bytes.AsSpan(0, 16));
	}

	private static string GetBaseFileName(string name)
	{
		var invalid = Path.GetInvalidFileNameChars();
		var cleaned = new string((name ?? string.Empty)
			.Select(character => invalid.Contains(character) || character == '/' || character == '\\' ? '_' : character)
			.ToArray()).Trim();

		return cleaned.Length == 0 ? "Clip" : cleaned;
	}

	private static string ListNames(IReadOnlyCollection<string> names)
	{
		var listed = string.Join(", ", names.Take(ListedNameCount).Select(name => $"'{name}'"));
		if (names.Count <= ListedNameCount) return listed;

		return $"{listed} and {names.Count - ListedNameCount} more";
	}
}
