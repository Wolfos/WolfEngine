using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;

namespace WolfEngine.Editor.UnityImport;

/// <summary>What <see cref="UnityAnimatorControllerConversion.Convert"/> wrote.</summary>
public sealed class UnityConvertedController
{
	/// <summary>The animation graph's node id.</summary>
	public required Guid Graph { get; init; }

	/// <summary>
	/// The clip set to play the graph with: the controller's own, or the override controller's when an override
	/// controller's key was converted.
	/// </summary>
	public required Guid ClipSet { get; init; }

	/// <summary>The controller's own clip set, with one slot per clip it plays, named after the clip.</summary>
	public required Guid BaseClipSet { get; init; }

	/// <summary>A clip set per override controller of this controller, by override controller key, for the same graph.</summary>
	public required IReadOnlyDictionary<string, Guid> OverrideClipSets { get; init; }

	/// <summary>The bone mask written for each masked layer, by layer name.</summary>
	public required IReadOnlyDictionary<string, Guid> Masks { get; init; }

	/// <summary>
	/// Every state machine behaviour, by the full path of the state it runs on. A behaviour on a sub-state machine is
	/// listed for each state inside it, since Unity runs it for those states. Behaviours are not converted.
	/// </summary>
	public required IReadOnlyList<(string StatePath, UnityBehaviourExport Behaviour)> Behaviours { get; init; }

	/// <summary>Where each Unity state ended up in the graph, and the clips it plays.</summary>
	public required IReadOnlyList<UnityPlannedState> States { get; init; }

	/// <summary>
	/// Unity trigger parameters. They became <see cref="AnimationParameterType.Trigger"/> parameters, which gameplay
	/// sets with <see cref="AnimationGraphInstance.SetTrigger"/> and the transition that tests one consumes, as in Unity.
	/// </summary>
	public required IReadOnlyList<string> Triggers { get; init; }

	public required IReadOnlyList<string> Warnings { get; init; }

	/// <summary>Unity features that were dropped or approximated, each with how often and where.</summary>
	public required IReadOnlyList<string> Unsupported { get; init; }
}

/// <summary>
/// A skeleton that plays a controller, as <see cref="UnityAnimatorControllerConversion.ConvertForSkeletons"/> takes it:
/// the skeleton of the characters with one rig that use the controller, and the clips baked onto that rig.
/// </summary>
/// <param name="Name">
/// Names this skeleton's assets apart from the first skeleton's, as in <c>AC_Cow Clips (Cow 2)</c>: usually the name of a
/// character with the skeleton. When empty, the skeleton's id is used.
/// </param>
/// <param name="Skeleton">The skeleton the clip sets and bone masks target. Mask bones it lacks are dropped.</param>
/// <param name="ClipAssetsByKey">
/// The imported clip, bound to <paramref name="Skeleton"/>, for each clip key the controller refers to: the
/// <see cref="UnityClipIndexEntry.SourceKey"/> of the bake on this skeleton's rig
/// (<see cref="UnityClipIndexExport.GetBakesOnRig"/>). A state whose clip is missing plays the bind pose.
/// </param>
public sealed record UnityControllerSkeleton(string Name, Guid Skeleton, IReadOnlyDictionary<string, Guid> ClipAssetsByKey);

/// <summary>What <see cref="UnityAnimatorControllerConversion.ConvertForSkeletons"/> wrote: a controller converted for each skeleton that plays it.</summary>
public sealed class UnityConvertedControllerSet
{
	/// <summary>
	/// The conversion for each skeleton, by skeleton id: the graph to play, its clip set, its override controllers' clip
	/// sets and its bone masks. Skeletons whose graphs come out the same share one graph; clip sets and masks are each
	/// skeleton's own.
	/// </summary>
	public required IReadOnlyDictionary<Guid, UnityConvertedController> Skeletons { get; init; }

	/// <summary>Every graph written, once each, the first skeleton's first.</summary>
	public required IReadOnlyList<Guid> Graphs { get; init; }

	/// <summary>
	/// What every skeleton's conversion reported, once each. A warning that only some skeletons have starts with the
	/// skeleton's name.
	/// </summary>
	public required IReadOnlyList<string> Warnings { get; init; }

	/// <summary>Unity features that were dropped or approximated, once each across the skeletons.</summary>
	public required IReadOnlyList<string> Unsupported { get; init; }
}

/// <summary>
/// A Unity state in the graph: input <paramref name="Input"/> of the state machine node <paramref name="StateMachine"/>,
/// playing <paramref name="ClipKeys"/>. A state removed from Unity's state machine keeps no entry.
/// </summary>
/// <param name="Path">The state's full dotted path, starting with the layer name.</param>
/// <param name="Pose">The node that poses the state: a clip, a blend, the bind pose, or the layers below for an empty state.</param>
public sealed record UnityPlannedState(string Path, Guid StateMachine, int Input, Guid Pose, IReadOnlyList<string> ClipKeys);

/// <summary>A bone mask the graph needs for a masked layer. <see cref="NodeId"/> is the masked blend node that uses it.</summary>
public sealed record UnityPlannedBoneMask(string LayerName, Guid NodeId, IReadOnlyList<string> Bones);

/// <summary>A controller converted in memory, before any asset is written.</summary>
public sealed class UnityControllerGraphPlan
{
	public required string ControllerKey { get; init; }
	public required string ControllerName { get; init; }

	/// <summary>The graph. Its masked blend nodes have no mask yet; <see cref="Masks"/> lists what each one needs.</summary>
	public required AnimationGraph Graph { get; init; }

	/// <summary>The controller's clip slots: slot name to clip key.</summary>
	public required IReadOnlyDictionary<string, string> ClipSlots { get; init; }

	public required IReadOnlyList<UnityPlannedBoneMask> Masks { get; init; }

	/// <summary>Each override controller's clip slots, by override controller key: slot name to clip key.</summary>
	public required IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> OverrideClipSlots { get; init; }

	public required IReadOnlyList<(string StatePath, UnityBehaviourExport Behaviour)> Behaviours { get; init; }
	public required IReadOnlyList<UnityPlannedState> States { get; init; }
	public required IReadOnlyList<string> Triggers { get; init; }
	public required IReadOnlyList<string> Warnings { get; init; }
	public required IReadOnlyList<string> Unsupported { get; init; }
}

/// <summary>
/// Converts an exported Unity Animator controller (<see cref="UnityControllerExport"/>) into an
/// <see cref="AnimationGraph"/>, an <see cref="AnimationSet"/> of the clips it plays, a <see cref="BoneMask"/> per masked
/// layer, and an extra <see cref="AnimationSet"/> per override controller of it.
/// </summary>
/// <remarks>
/// <para>
/// Each layer becomes one state machine node. Unity's sub-state machines only organise a layer, so they are flattened:
/// a transition to a sub-state machine becomes one transition per entry transition and one to its default state, and a
/// transition to Exit becomes the parent's transitions out of that sub-state machine, falling back to the parent's entry.
/// Their conditions are combined, contradictory combinations are dropped, and any-state transitions come first, as in
/// Unity. Layers above the first are blended over it by a float parameter named <c>&lt;layer&gt; Weight</c>, through
/// their avatar mask when they have one. An empty state shows the layers below, or the bind pose on the first layer.
/// </para>
/// <para>
/// Unity triggers become trigger parameters, consumed by the transition that tests them. A 1D blend tree of clips
/// becomes a synchronised 1D blend timed as Unity times blend trees (<see cref="AnimationSyncRate.BlendedLength"/>). A
/// 2D blend tree becomes such a blend along the axis through its centre that holds the most looping clips, or a
/// bilinear blend of its unit-square corners, or its child nearest the parameters' defaults. Everything dropped or
/// approximated is listed in <see cref="UnityConvertedController.Unsupported"/>.
/// </para>
/// <para>
/// A Unity controller plays on any rig its clips' transform paths match, so characters with different rigs share
/// controllers. WolfEngine binds a clip set and a bone mask to one skeleton, so
/// <see cref="ConvertForSkeletons"/> converts a controller for every skeleton that plays it: a clip set, override clip
/// sets and bone masks per skeleton, each over the clips baked onto that skeleton's rig, and one graph shared by every
/// skeleton whose graph comes out the same. A skeleton that lacks some of the controller's clips plays the bind pose in
/// their states, and a masked layer references its skeleton's mask, so either gives that skeleton a graph of its own.
/// </para>
/// Assets are written under the target folder, named after the controller, with ids that stay the same when the
/// controller is converted again, so references to them survive a re-import. The first skeleton's assets take the plain
/// names, and every other skeleton's assets add its name in brackets.
/// </remarks>
public sealed class UnityAnimatorControllerConversion
{
	private const string AnimationAssetImporterId = "animation-asset";

	private readonly IEditorProjectService _projectService;
	private readonly IAssetMetadataStore _metadataStore;
	private readonly IDataAssetStore _dataAssetStore;

	public UnityAnimatorControllerConversion(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		IDataAssetStore dataAssetStore)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore));
		_dataAssetStore = dataAssetStore ?? throw new ArgumentNullException(nameof(dataAssetStore));
	}

	/// <summary>
	/// Converts the controller <paramref name="controllerKey"/> from the export at <paramref name="exportFolder"/> and
	/// writes its graph, clip sets and bone masks under <paramref name="targetFolder"/>. The clip sets of every override
	/// controller of it are written too. Given an override controller's key, its base controller is converted and the
	/// result's <see cref="UnityConvertedController.ClipSet"/> is the override's.
	/// </summary>
	/// <param name="clipAssetsByKey">The imported clip for each exported clip key. A state whose clip is missing plays the bind pose.</param>
	/// <param name="skeletonAsset">The skeleton the clip sets and bone masks target. Mask bones it lacks are dropped.</param>
	/// <param name="targetFolder">A project folder under <c>Assets</c>.</param>
	public UnityConvertedController Convert(
		string exportFolder,
		string controllerKey,
		IReadOnlyDictionary<string, Guid> clipAssetsByKey,
		Guid skeletonAsset,
		string targetFolder)
	{
		ArgumentNullException.ThrowIfNull(clipAssetsByKey);

		var converted = ConvertForSkeletons(
			exportFolder,
			controllerKey,
			[new UnityControllerSkeleton(string.Empty, skeletonAsset, clipAssetsByKey)],
			targetFolder);

		return converted.Skeletons[skeletonAsset];
	}

	/// <summary>
	/// Converts the controller <paramref name="controllerKey"/> from the export at <paramref name="exportFolder"/> for
	/// every skeleton in <paramref name="skeletons"/>, the skeletons of the characters that use it, and writes the graphs,
	/// clip sets and bone masks under <paramref name="targetFolder"/>. Each skeleton gets a clip set over its own clips and
	/// a clip set per override controller of the controller; skeletons whose graphs come out the same share one. Given an
	/// override controller's key, its base controller is converted and each skeleton's
	/// <see cref="UnityConvertedController.ClipSet"/> is the override's.
	/// </summary>
	/// <param name="skeletons">
	/// The skeletons that play the controller, each once. The first one's assets take the plain names, so keep it first
	/// when converting again.
	/// </param>
	/// <param name="targetFolder">A project folder under <c>Assets</c>.</param>
	/// <exception cref="ArgumentException">
	/// The export has no such controller, no skeleton is given, or a skeleton is given twice.
	/// </exception>
	public UnityConvertedControllerSet ConvertForSkeletons(
		string exportFolder,
		string controllerKey,
		IReadOnlyList<UnityControllerSkeleton> skeletons,
		string targetFolder)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(exportFolder);
		ArgumentException.ThrowIfNullOrWhiteSpace(controllerKey);
		ValidateSkeletons(skeletons);

		var export = UnityControllerExport.Load(exportFolder);
		var (baseKey, requestedOverride) = ResolveBaseController(export, controllerKey);

		var folder = ProjectPathUtility.NormalizeAssetsFolderPath(targetFolder);
		var fileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		string? baseName = null;
		var graphs = new List<WrittenGraph>();
		var converted = new Dictionary<Guid, UnityConvertedController>();
		var warningsBySkeleton = new List<(string Name, IReadOnlyList<string> Warnings)>();
		var unsupported = new List<string>();
		for (var i = 0; i < skeletons.Count; i++)
		{
			var target = skeletons[i];
			var warnings = new List<string>();
			var skeletonBones = TryReadSkeletonBones(target.Skeleton, warnings);
			var plan = Plan(export, baseKey, target.ClipAssetsByKey.Keys.ToArray(), skeletonBones);
			warnings.AddRange(plan.Warnings);

			baseName ??= ReserveFileName(fileNames, SafeFileName(plan.ControllerName));
			var suffix = i == 0 ? string.Empty : $" ({SafeFileName(DescribeSkeleton(target))})";
			var skeleton = new AssetRef<Skeleton> { NodeId = target.Skeleton };

			var masks = new Dictionary<string, Guid>(StringComparer.Ordinal);
			foreach (var planned in plan.Masks)
			{
				var mask = new BoneMask
				{
					Skeleton = skeleton,
					Bones = planned.Bones.Select(bone => new BoneMaskEntry { Bone = bone, IncludeChildren = false }).ToList()
				};
				var maskName = ReserveFileName(fileNames, $"{baseName} {SafeFileName(planned.LayerName)} Mask{suffix}");
				var maskId = WriteDataAsset($"{folder}/{maskName}{DataAssetFile.FileExtension}", mask);
				plan.Graph.Nodes.Single(node => node.Id == planned.NodeId).Mask = new AssetRef<BoneMask> { NodeId = maskId };
				masks[planned.LayerName] = maskId;
			}

			var clipSetName = ReserveFileName(fileNames, $"{baseName} Clips{suffix}");
			var clipSet = WriteDataAsset(
				$"{folder}/{clipSetName}{DataAssetFile.FileExtension}",
				CreateClipSet(plan.ClipSlots, target.ClipAssetsByKey, skeleton));

			var overrideSets = new Dictionary<string, Guid>(StringComparer.Ordinal);
			foreach (var (overrideKey, slots) in plan.OverrideClipSlots)
			{
				var overrideController = export.OverrideControllers.First(controller => controller.Key == overrideKey);
				var setName = ReserveFileName(fileNames, $"{SafeFileName(overrideController.Name)} Clips{suffix}");
				overrideSets[overrideKey] = WriteDataAsset(
					$"{folder}/{setName}{DataAssetFile.FileExtension}",
					CreateClipSet(slots, target.ClipAssetsByKey, skeleton));
			}

			var graph = WriteGraph(graphs, plan.Graph, folder, i == 0 ? baseName : ReserveFileName(fileNames, $"{baseName}{suffix}"));

			converted.Add(target.Skeleton, new UnityConvertedController
			{
				Graph = graph,
				ClipSet = requestedOverride is not null ? overrideSets[requestedOverride] : clipSet,
				BaseClipSet = clipSet,
				OverrideClipSets = overrideSets,
				Masks = masks,
				Behaviours = plan.Behaviours,
				States = plan.States,
				Triggers = plan.Triggers,
				Warnings = warnings,
				Unsupported = plan.Unsupported
			});
			warningsBySkeleton.Add((DescribeSkeleton(target), warnings));
			unsupported.AddRange(plan.Unsupported);
		}

		return new UnityConvertedControllerSet
		{
			Skeletons = converted,
			Graphs = graphs.Select(graph => graph.Id).ToArray(),
			Warnings = MergeWarnings(warningsBySkeleton),
			Unsupported = unsupported.Distinct(StringComparer.Ordinal).ToArray()
		};
	}

	private static void ValidateSkeletons(IReadOnlyList<UnityControllerSkeleton> skeletons)
	{
		ArgumentNullException.ThrowIfNull(skeletons);

		if (skeletons.Count == 0)
		{
			throw new ArgumentException("At least one skeleton is required.", nameof(skeletons));
		}

		var seen = new HashSet<Guid>();
		foreach (var skeleton in skeletons)
		{
			if (skeleton is null || skeleton.ClipAssetsByKey is null)
			{
				throw new ArgumentException("A skeleton or its clips are null.", nameof(skeletons));
			}

			if (seen.Add(skeleton.Skeleton) == false)
			{
				throw new ArgumentException(
					$"Skeleton {skeleton.Skeleton} is given twice; characters that share a skeleton share its conversion.",
					nameof(skeletons));
			}
		}
	}

	/// <summary>The base controller to convert for <paramref name="controllerKey"/>, and the override controller it names, if it names one.</summary>
	private static (string BaseKey, string? RequestedOverride) ResolveBaseController(UnityControllerExport export, string controllerKey)
	{
		if (export.Controllers.Any(controller => controller.Key == controllerKey))
		{
			return (controllerKey, null);
		}

		var overrideController = export.OverrideControllers.FirstOrDefault(controller => controller.Key == controllerKey)
			?? throw new ArgumentException($"The export has no controller with key '{controllerKey}'.", nameof(controllerKey));
		var baseKey = overrideController.BaseController
			?? throw new ArgumentException($"Override controller '{overrideController.Name}' has no base controller.", nameof(controllerKey));

		return (baseKey, controllerKey);
	}

	private static string DescribeSkeleton(UnityControllerSkeleton skeleton)
	{
		return string.IsNullOrWhiteSpace(skeleton.Name) ? skeleton.Skeleton.ToString() : skeleton.Name;
	}

	/// <summary>
	/// Writes <paramref name="graph"/> under <paramref name="name"/>, or when a skeleton converted before produced the same
	/// graph, returns that one's id instead. Node ids derive from the controller alone, so graphs that play the same clips
	/// with the same masks serialise identically.
	/// </summary>
	private Guid WriteGraph(List<WrittenGraph> graphs, AnimationGraph graph, string folder, string name)
	{
		var json = JsonSerializer.Serialize(graph, AnimationAssetJson.Options);
		var existing = graphs.FirstOrDefault(written => string.Equals(written.Json, json, StringComparison.Ordinal));
		if (existing is not null)
		{
			return existing.Id;
		}

		var id = WriteAsset($"{folder}/{name}{AnimationGraph.Extension}", graph, AssetType.AnimationGraph, AnimationAssetImporterId);
		graphs.Add(new WrittenGraph(json, id));

		return id;
	}

	/// <summary>Lists warnings every skeleton reported once, and the others once per skeleton, after its name.</summary>
	private static IReadOnlyList<string> MergeWarnings(List<(string Name, IReadOnlyList<string> Warnings)> warningsBySkeleton)
	{
		if (warningsBySkeleton.Count == 1)
		{
			return warningsBySkeleton[0].Warnings;
		}

		var common = new HashSet<string>(warningsBySkeleton[0].Warnings, StringComparer.Ordinal);
		foreach (var (_, warnings) in warningsBySkeleton.Skip(1))
		{
			common.IntersectWith(warnings);
		}

		var merged = warningsBySkeleton[0].Warnings
			.Where(common.Contains)
			.Distinct(StringComparer.Ordinal)
			.ToList();
		foreach (var (name, warnings) in warningsBySkeleton)
		{
			foreach (var warning in warnings.Where(warning => common.Contains(warning) == false).Distinct(StringComparer.Ordinal))
			{
				merged.Add($"{name}: {warning}");
			}
		}

		return merged;
	}

	private sealed record WrittenGraph(string Json, Guid Id);

	/// <summary>
	/// Converts the controller <paramref name="controllerKey"/> in memory, without writing anything. Node ids derive from
	/// the controller key and each node's place in the controller, so they are the same every time.
	/// </summary>
	/// <param name="availableClipKeys">The clips that were imported; a state whose clip is not among them plays the bind pose. Null means all.</param>
	/// <param name="skeletonBones">The target skeleton's bone names; mask bones not among them are dropped. Null skips the check.</param>
	public static UnityControllerGraphPlan Plan(
		UnityControllerExport export,
		string controllerKey,
		IReadOnlyCollection<string>? availableClipKeys = null,
		IReadOnlyCollection<string>? skeletonBones = null)
	{
		ArgumentNullException.ThrowIfNull(export);

		var controller = export.Controllers.FirstOrDefault(candidate => candidate.Key == controllerKey)
			?? throw new ArgumentException($"The export has no Animator controller with key '{controllerKey}'.", nameof(controllerKey));

		return new ControllerPlanner(export, controller, availableClipKeys, skeletonBones).Build();
	}

	private static AnimationSet CreateClipSet(
		IReadOnlyDictionary<string, string> slots,
		IReadOnlyDictionary<string, Guid> clipAssetsByKey,
		AssetRef<Skeleton> skeleton)
	{
		var set = new AnimationSet
		{
			Skeleton = skeleton
		};

		foreach (var (slot, clipKey) in slots)
		{
			if (clipAssetsByKey.TryGetValue(clipKey, out var clip))
			{
				set.Clips[slot] = new AnimationSetEntry { Clip = new AssetRef<AnimationClip> { NodeId = clip } };
			}
		}

		return set;
	}

	private IReadOnlyCollection<string>? TryReadSkeletonBones(Guid skeletonAsset, List<string> warnings)
	{
		if (skeletonAsset == Guid.Empty)
		{
			warnings.Add("No skeleton was given, so mask bones were not checked against it.");
			return null;
		}

		try
		{
			if (_projectService.TryGetMountedAsset(skeletonAsset, out var mounted) == false)
			{
				warnings.Add($"Skeleton {skeletonAsset} is not in the asset database, so mask bones were not checked against it.");
				return null;
			}

			var summary = mounted.Asset.GetRequiredSummary<SkeletonAssetSummary>();

			return SkeletonSerializer.Read(mounted.GetAbsolutePath(summary.RelativeImportedSkeletonPath)).BoneNames;
		}
		catch (Exception exception) when (exception is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException)
		{
			warnings.Add($"Skeleton {skeletonAsset} could not be read ({exception.Message}), so mask bones were not checked against it.");
			return null;
		}
	}

	private Guid WriteDataAsset(string relativePath, IDataAsset asset)
	{
		return WriteAsset(relativePath, asset, AssetType.DataAsset, AssetImporterIds.DataAsset);
	}

	/// <summary>
	/// Writes an asset and its metadata and refreshes it. An asset already at the path keeps its ids; a new one gets ids
	/// derived from its path, so converting again rewrites the same assets.
	/// </summary>
	private Guid WriteAsset(string relativePath, object asset, AssetType type, string importerId)
	{
		var absolutePath = _projectService.GetAbsolutePath(relativePath);
		var metaPath = AssetFileExtensions.GetMetaPath(absolutePath);
		Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);

		var sourceId = StableId("source:" + relativePath);
		var nodeId = StableId("asset:" + relativePath);
		if (File.Exists(metaPath))
		{
			var existing = _metadataStore.Load(metaPath);
			var main = existing.SubAssets.FirstOrDefault(entry => entry.Type == type);
			if (existing.SourceId != Guid.Empty && main is not null && main.NodeId != Guid.Empty)
			{
				sourceId = existing.SourceId;
				nodeId = main.NodeId;
			}
		}

		if (asset is IDataAsset dataAsset)
		{
			_dataAssetStore.SaveAsset(absolutePath, asset.GetType(), dataAsset);
		}
		else
		{
			AnimationAssetJson.Write(absolutePath, asset);
		}

		var fileName = Path.GetFileName(relativePath);
		_metadataStore.Save(metaPath, new AssetSourceMetaFile
		{
			SourceId = sourceId,
			ImporterId = importerId,
			ImporterVersion = 1,
			SubAssets =
			[
				new AssetSubAssetManifestEntry
				{
					Key = "main",
					NodeId = nodeId,
					Type = type,
					Name = asset is IDataAsset ? fileName[..^DataAssetFile.FileExtension.Length] : fileName
				}
			]
		});
		_projectService.RefreshAssetSource(relativePath);

		return nodeId;
	}

	private static string ReserveFileName(HashSet<string> names, string name)
	{
		var candidate = name;
		for (var i = 2; names.Add(candidate) == false; i++)
		{
			candidate = $"{name} {i}";
		}

		return candidate;
	}

	private static string SafeFileName(string name)
	{
		var invalid = Path.GetInvalidFileNameChars();
		var safe = new string(name.Select(character => invalid.Contains(character) || character == '/' ? '_' : character).ToArray()).Trim();

		return safe.Length == 0 ? "Controller" : safe;
	}

	internal static Guid StableId(string text)
	{
		return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("WolfEngine.UnityImport.Controller:" + text)).AsSpan(0, 16));
	}

	/// <summary>Builds one controller's graph, clip slots, masks and reports.</summary>
	private sealed class ControllerPlanner
	{
		private const float Epsilon = 1e-4f;

		private readonly UnityControllerExport _export;
		private readonly UnityAnimatorControllerExport _controller;
		private readonly HashSet<string>? _availableClips;
		private readonly HashSet<string>? _skeletonBones;
		private readonly Dictionary<string, UnityControllerClipExport> _clips;
		private readonly Dictionary<string, UnityAnimatorParameterExport> _unityParameters = new(StringComparer.Ordinal);
		private readonly AnimationGraph _graph = new();
		private readonly Dictionary<string, string> _slotsByClip = new(StringComparer.Ordinal);
		private readonly Dictionary<string, string> _clipsBySlot = new(StringComparer.Ordinal);
		private readonly List<UnityPlannedBoneMask> _masks = [];
		private readonly List<(string StatePath, UnityBehaviourExport Behaviour)> _behaviours = [];
		private readonly List<UnityPlannedState> _states = [];
		private readonly List<string> _triggers = [];
		private readonly List<string> _warnings = [];
		private readonly Dictionary<string, List<string>> _unsupported = new(StringComparer.Ordinal);
		private readonly Dictionary<Guid, (float X, float Y)> _positions = [];
		private int _row;

		public ControllerPlanner(
			UnityControllerExport export,
			UnityAnimatorControllerExport controller,
			IReadOnlyCollection<string>? availableClipKeys,
			IReadOnlyCollection<string>? skeletonBones)
		{
			_export = export;
			_controller = controller;
			_availableClips = availableClipKeys is null ? null : new HashSet<string>(availableClipKeys, StringComparer.Ordinal);
			_skeletonBones = skeletonBones is null ? null : new HashSet<string>(skeletonBones, StringComparer.Ordinal);
			_clips = new Dictionary<string, UnityControllerClipExport>(StringComparer.Ordinal);
			foreach (var clip in export.Clips)
			{
				_clips.TryAdd(clip.Key, clip);
			}
		}

		public UnityControllerGraphPlan Build()
		{
			AddParameters();

			AnimationNode? pose = null;
			for (var i = 0; i < _controller.Layers.Count; i++)
			{
				pose = AddLayer(i, _controller.Layers[i], pose);
			}

			pose ??= AddLeaf(AnimationNodeKind.BindPose, "Bind Pose", "bind-pose");
			var output = AddNode(AnimationNodeKind.Output, "Output", "output", pose);
			_graph.Output = output.Id;
			foreach (var node in _graph.Nodes)
			{
				var position = _positions[node.Id];
				_graph.Layout.Add(new AnimationNodeLayout { NodeId = node.Id, X = position.X, Y = position.Y });
			}

			return new UnityControllerGraphPlan
			{
				ControllerKey = _controller.Key,
				ControllerName = string.IsNullOrWhiteSpace(_controller.Name) ? Path.GetFileNameWithoutExtension(_controller.Path) : _controller.Name,
				Graph = _graph,
				ClipSlots = _clipsBySlot,
				Masks = _masks,
				OverrideClipSlots = PlanOverrides(),
				Behaviours = _behaviours,
				States = _states,
				Triggers = _triggers,
				Warnings = _warnings,
				Unsupported = _unsupported
					.Select(entry => FormatUnsupported(entry.Key, entry.Value))
					.ToArray()
			};
		}

		private static string FormatUnsupported(string feature, List<string> places)
		{
			var distinct = places.Distinct(StringComparer.Ordinal).ToArray();
			var shown = string.Join(", ", distinct.Take(6));
			var more = distinct.Length > 6 ? $" and {distinct.Length - 6} more" : string.Empty;

			return $"{feature} ({places.Count}): {shown}{more}.";
		}

		private void Note(string feature, string place)
		{
			if (_unsupported.TryGetValue(feature, out var places) == false)
			{
				places = [];
				_unsupported.Add(feature, places);
			}

			places.Add(place);
		}

		private void AddParameters()
		{
			foreach (var parameter in _controller.Parameters)
			{
				if (string.IsNullOrWhiteSpace(parameter.Name) || _unityParameters.TryAdd(parameter.Name, parameter) == false)
				{
					_warnings.Add($"Parameter '{parameter.Name}' is unnamed or declared twice; only the first is kept.");
					continue;
				}

				switch (parameter.Type)
				{
					case "Float":
						_graph.Parameters.Add(new AnimationParameter
						{
							Name = parameter.Name,
							Type = AnimationParameterType.Float,
							Default = float.IsFinite(parameter.DefaultFloat) ? parameter.DefaultFloat : 0
						});
						break;

					case "Int":
						_graph.Parameters.Add(new AnimationParameter
						{
							Name = parameter.Name,
							Type = AnimationParameterType.Integer,
							Default = parameter.DefaultInt
						});
						break;

					case "Bool":
						_graph.Parameters.Add(new AnimationParameter
						{
							Name = parameter.Name,
							Type = AnimationParameterType.Bool,
							Default = parameter.DefaultBool ? 1 : 0
						});
						break;

					case "Trigger":
						_graph.Parameters.Add(new AnimationParameter
						{
							Name = parameter.Name,
							Type = AnimationParameterType.Trigger,
							Default = 0
						});
						_triggers.Add(parameter.Name);
						break;

					default:
						_unityParameters.Remove(parameter.Name);
						_warnings.Add($"Parameter '{parameter.Name}' has the unknown type '{parameter.Type}' and was dropped.");
						break;
				}
			}
		}

		private AnimationParameterType? ParameterType(string? name)
		{
			if (string.IsNullOrEmpty(name))
			{
				return null;
			}

			return _graph.Parameters.FirstOrDefault(parameter => parameter.Name == name)?.Type;
		}

		private float ParameterDefault(string name)
		{
			return _graph.Parameters.FirstOrDefault(parameter => parameter.Name == name)?.Default ?? 0;
		}

		private string AddLayerWeightParameter(UnityAnimatorLayerExport layer)
		{
			var name = $"{layer.Name} Weight";
			for (var i = 2; ParameterType(name) is not null; i++)
			{
				name = $"{layer.Name} Weight {i}";
			}

			var weight = float.IsFinite(layer.Weight) ? Math.Clamp(layer.Weight, 0, 1) : 1;
			_graph.Parameters.Add(new AnimationParameter { Name = name, Type = AnimationParameterType.Float, Default = weight });

			return name;
		}

		/// <returns>The pose of this layer over the layers below it, or <paramref name="below"/> when the layer is skipped.</returns>
		private AnimationNode? AddLayer(int index, UnityAnimatorLayerExport layer, AnimationNode? below)
		{
			if (layer.StateMachine is null)
			{
				_warnings.Add($"Layer '{layer.Name}' has no state machine and was skipped.");
				return below;
			}

			if (below is not null && layer.Blending == "Additive")
			{
				Note("Additive layers were skipped; WolfEngine has no additive poses", layer.Name);
				return below;
			}

			if (layer.IKPass)
			{
				Note("Layer IK passes were dropped; WolfEngine has no IK", layer.Name);
			}

			if (layer.SyncedLayerIndex >= 0)
			{
				Note("Synced layers run their own copy of the state machine they follow, with its timing not shared", layer.Name);
			}

			var maskBones = FilterMaskBones(layer);
			if (below is not null && maskBones is { Count: 0 })
			{
				_warnings.Add($"Layer '{layer.Name}' has a mask that lets none of the skeleton's bones through, so it was skipped.");
				return below;
			}

			var machine = AddStateMachine(index, layer, below);
			if (below is null)
			{
				if (layer.MaskBones is not null)
				{
					Note("A mask on the first layer was ignored; WolfEngine plays the first layer on every bone", layer.Name);
				}

				return machine;
			}

			// A layer whose clips lack a curve leaves the layers below it their value, rather than pulling it to 0.
			var weight = AddLayerWeightParameter(layer);
			if (maskBones is null)
			{
				var blend = AddNode(AnimationNodeKind.Blend, $"{layer.Name} Layer", $"layer:{index}:blend", below, machine);
				blend.Parameter = weight;
				blend.CurveBlend = AnimationCurveBlendMode.UseBaseWhenMissing;
				return blend;
			}

			var masked = AddNode(AnimationNodeKind.MaskedBlend, $"{layer.Name} Layer", $"layer:{index}:blend", below, machine);
			masked.Parameter = weight;
			masked.CurveBlend = AnimationCurveBlendMode.UseBaseWhenMissing;
			_masks.Add(new UnityPlannedBoneMask(layer.Name, masked.Id, maskBones));

			return masked;
		}

		private List<string>? FilterMaskBones(UnityAnimatorLayerExport layer)
		{
			if (layer.MaskBones is null)
			{
				return null;
			}

			var bones = layer.MaskBones.Distinct(StringComparer.Ordinal).ToList();
			if (_skeletonBones is null)
			{
				return bones;
			}

			var missing = bones.Where(bone => _skeletonBones.Contains(bone) == false).ToArray();
			if (missing.Length > 0)
			{
				_warnings.Add(
					$"Layer '{layer.Name}' mask names {missing.Length} bones the skeleton lacks, which were dropped: " +
					$"{string.Join(", ", missing.Take(8))}{(missing.Length > 8 ? ", ..." : string.Empty)}.");
			}

			return bones.Where(bone => _skeletonBones.Contains(bone)).ToList();
		}

		private AnimationNode AddStateMachine(int layerIndex, UnityAnimatorLayerExport layer, AnimationNode? below)
		{
			var flat = new FlatLayer(layer.StateMachine!);
			if (flat.States.Count == 0)
			{
				_warnings.Add($"Layer '{layer.Name}' has no states; it plays {(below is null ? "the bind pose" : "the layers below")}.");
				return below ?? AddLeaf(AnimationNodeKind.BindPose, $"{layer.Name} (empty)", $"layer:{layerIndex}:empty");
			}

			var initial = 0;
			if (layer.StateMachine!.DefaultState is { } defaultPath && flat.IndexOf(defaultPath) is { } defaultIndex)
			{
				initial = defaultIndex;
			}
			else
			{
				_warnings.Add($"Layer '{layer.Name}' has no default state; it starts in '{flat.States[0].State.Path}'.");
			}

			if (layer.StateMachine.EntryTransitions.Any(transition => transition.Conditions.Count > 0 && transition.Mute == false))
			{
				Note("Conditional entry transitions of a layer's own state machine do not choose the layer's first state; they apply when its states exit", layer.Name);
			}

			// WolfEngine state machines start in their first input, so the default state goes first.
			var order = new List<int> { initial };
			order.AddRange(Enumerable.Range(0, flat.States.Count).Where(state => state != initial));
			var inputIndex = new int[flat.States.Count];
			for (var i = 0; i < order.Count; i++)
			{
				inputIndex[order[i]] = i;
			}

			var states = new StatePlan[flat.States.Count];
			foreach (var stateIndex in order)
			{
				states[stateIndex] = AddState(layerIndex, flat.States[stateIndex].State, below);
				AddBehaviours(flat.States[stateIndex]);
			}

			var transitions = new List<AnimationTransition>();
			var offsets = new List<float>[flat.States.Count];
			var builder = new TransitionBuilder(this, flat, states);
			foreach (var (machine, transition) in flat.AnyStateTransitions)
			{
				builder.Add(transitions, offsets, -1, machine, transition, inputIndex);
			}

			for (var stateIndex = 0; stateIndex < flat.States.Count; stateIndex++)
			{
				var (state, machine, _) = flat.States[stateIndex];
				foreach (var transition in Filter(state.Transitions))
				{
					builder.Add(transitions, offsets, stateIndex, machine, transition, inputIndex);
				}
			}

			ApplyOffsets(flat, states, offsets);

			var stateMachine = AddNode(
				AnimationNodeKind.StateMachine,
				layer.Name,
				$"layer:{layerIndex}:state-machine",
				order.Select(state => states[state].Pose).ToArray());
			stateMachine.Transitions = transitions;
			for (var i = 0; i < order.Count; i++)
			{
				var state = states[order[i]];
				_states.Add(new UnityPlannedState(
					state.State.Path,
					stateMachine.Id,
					i,
					state.Pose.Id,
					state.Clips.Select(clip => _clipsBySlot[clip.Node.ClipSlot]).Distinct(StringComparer.Ordinal).ToArray()));
			}

			// Unity keeps a layer's state while its weight is zero.
			stateMachine.RestartOnActivation = false;

			return stateMachine;
		}

		private void AddBehaviours(FlatState flat)
		{
			foreach (var machine in flat.Ancestors)
			{
				foreach (var behaviour in machine.Behaviours)
				{
					_behaviours.Add((flat.State.Path, behaviour));
				}
			}

			foreach (var behaviour in flat.State.Behaviours)
			{
				_behaviours.Add((flat.State.Path, behaviour));
			}
		}

		/// <summary>Unity ignores muted transitions, and when any transition of a list is soloed, every other one.</summary>
		internal static IEnumerable<UnityAnimatorTransitionExport> Filter(IEnumerable<UnityAnimatorTransitionExport> transitions)
		{
			var list = transitions.Where(transition => transition.Mute == false).ToArray();
			if (list.Any(transition => transition.Solo))
			{
				return list.Where(transition => transition.Solo);
			}

			return list;
		}

		private void ApplyOffsets(FlatLayer flat, StatePlan[] states, List<float>[] offsets)
		{
			for (var i = 0; i < states.Length; i++)
			{
				var offset = 0.0f;
				if (offsets[i] is { Count: > 0 } incoming)
				{
					var groups = incoming.GroupBy(value => value).OrderByDescending(group => group.Count()).ToArray();
					offset = groups[0].Key;
					if (groups.Length > 1)
					{
						Note("Transitions into one state with different offsets all start it at the most common offset", flat.States[i].State.Path);
					}
				}

				states[i].ApplyStart(offset);
			}
		}

		private StatePlan AddState(int layerIndex, UnityAnimatorStateExport state, AnimationNode? below)
		{
			var plan = new StatePlan(state);
			var idPath = $"layer:{layerIndex}:state:{state.Path}";

			if (state.Mirror || string.IsNullOrEmpty(state.MirrorParameter) == false)
			{
				Note("Mirrored states play unmirrored; WolfEngine has no mirroring", state.Path);
			}

			if (string.IsNullOrEmpty(state.CycleOffsetParameter) == false)
			{
				Note("Cycle offset parameters were dropped; the state starts at its fixed cycle offset", state.Path);
			}

			if (state.IKOnFeet)
			{
				Note("Foot IK was dropped; WolfEngine has no IK", state.Path);
			}

			if (state.WriteDefaults == false)
			{
				Note("Write Defaults off has no equivalent: channels a clip does not animate return to the bind pose", state.Path);
			}

			if (string.IsNullOrEmpty(state.Tag) == false)
			{
				Note("State tags have no equivalent; gameplay that checks a tag must track the state another way", state.Path);
			}

			if (state.Speed < 0)
			{
				Note("Negative state speeds play forwards; WolfEngine clip players do not run backwards", state.Path);
			}

			if (string.IsNullOrEmpty(state.SpeedParameter) == false && ParameterType(state.SpeedParameter) != AnimationParameterType.Float)
			{
				_warnings.Add($"State '{state.Path}' multiplies its speed by '{state.SpeedParameter}', which is not a float parameter; the multiplier was dropped.");
				plan.SpeedParameter = null;
			}

			if (string.IsNullOrEmpty(state.TimeParameter) == false && ParameterType(state.TimeParameter) != AnimationParameterType.Float)
			{
				_warnings.Add($"State '{state.Path}' takes its time from '{state.TimeParameter}', which is not a float parameter; it plays on its own clock.");
				plan.TimeParameter = null;
			}

			if (state.Motion is null)
			{
				plan.Pose = below ?? AddLeaf(AnimationNodeKind.BindPose, $"{state.Name} (empty)", idPath);
				plan.Length = 1;
				return plan;
			}

			plan.Pose = AddMotion(plan, state.Motion, idPath, plan.Speed, 0, state.Name, 0);
			plan.Length = MotionLength(state.Motion) / Math.Max(Math.Abs(state.Speed), Epsilon);

			if (plan.TimeParameter is not null && plan.TimeParameterUsed == false)
			{
				Note("Motion time parameters drive only states that play a single clip; blend tree states play on their own clock", state.Path);
			}

			return plan;
		}

		private float MotionLength(UnityMotionExport motion)
		{
			if (motion.Clip is not null)
			{
				return _clips.TryGetValue(motion.Clip, out var clip) && clip.Length > 0 ? clip.Length : 1;
			}

			if (motion.BlendTree is { Children.Count: > 0 } tree)
			{
				return tree.Children
					.Where(child => child.Motion is not null)
					.Select(child => MotionLength(child.Motion!) / Math.Max(Math.Abs(child.TimeScale), Epsilon))
					.DefaultIfEmpty(1)
					.Max();
			}

			return 1;
		}

		private AnimationNode AddMotion(
			StatePlan state,
			UnityMotionExport motion,
			string idPath,
			float speed,
			float cycleOffset,
			string name,
			int depth)
		{
			if (motion.Clip is not null)
			{
				return AddClip(state, motion.Clip, idPath, speed, cycleOffset, name, depth == 0);
			}

			if (motion.BlendTree is not null && depth < 16)
			{
				return AddBlendTree(state, motion.BlendTree, idPath, speed, name, depth);
			}

			_warnings.Add($"State '{state.State.Path}' has a motion that is neither a clip nor a blend tree; it plays the bind pose.");

			return AddLeaf(AnimationNodeKind.BindPose, $"{name} (empty)", idPath);
		}

		private bool IsAvailable(string clipKey)
		{
			return _clips.ContainsKey(clipKey) && (_availableClips is null || _availableClips.Contains(clipKey));
		}

		/// <summary>Whether children can be a synchronised 1D blend: every one an imported clip.</summary>
		private bool AreImportedClips(IReadOnlyCollection<UnityBlendTreeChildExport> children)
		{
			return children.All(child => child.Motion?.Clip is { } key && IsAvailable(key));
		}

		/// <summary>Whether children can be locomotion along a 2D blend tree's axis: imported clips, at least half of them looping.</summary>
		private bool CanBeLocomotion(IReadOnlyCollection<UnityBlendTreeChildExport> children)
		{
			if (AreImportedClips(children) == false)
			{
				return false;
			}

			var looping = children.Count(child => _clips[child.Motion!.Clip!].Loop);

			return looping * 2 >= children.Count;
		}

		private AnimationNode AddClip(
			StatePlan state,
			string clipKey,
			string idPath,
			float speed,
			float cycleOffset,
			string name,
			bool wholeState)
		{
			if (IsAvailable(clipKey) == false)
			{
				_warnings.Add(
					_clips.ContainsKey(clipKey)
						? $"Clip '{_clips[clipKey].Name}' ({clipKey}) of state '{state.State.Path}' was not imported; the state plays the bind pose there."
						: $"State '{state.State.Path}' plays clip '{clipKey}', which the export does not list; it plays the bind pose there.");
				return AddLeaf(AnimationNodeKind.BindPose, $"{name} (missing clip)", idPath);
			}

			var clip = _clips[clipKey];
			var node = AddLeaf(AnimationNodeKind.Clip, name, idPath);
			node.ClipSlot = SlotFor(clip);
			node.Loop = clip.Loop;
			node.Speed = Math.Abs(speed);
			node.Parameter = state.SpeedParameter ?? string.Empty;
			if (wholeState && state.TimeParameter is not null)
			{
				node.TimeParameter = state.TimeParameter;
				state.TimeParameterUsed = true;
			}

			state.Clips.Add((node, clip.Length, cycleOffset));

			return node;
		}

		private string SlotFor(UnityControllerClipExport clip)
		{
			if (_slotsByClip.TryGetValue(clip.Key, out var existing))
			{
				return existing;
			}

			var name = string.IsNullOrWhiteSpace(clip.Name) ? clip.Key : clip.Name;
			var slot = name;
			for (var i = 2; _clipsBySlot.ContainsKey(slot); i++)
			{
				slot = $"{name} {i}";
			}

			_slotsByClip.Add(clip.Key, slot);
			_clipsBySlot.Add(slot, clip.Key);

			return slot;
		}

		private AnimationNode AddBlendTree(
			StatePlan state,
			UnityBlendTreeExport tree,
			string idPath,
			float speed,
			string name,
			int depth)
		{
			var children = tree.Children.Where(child => child.Motion is not null).ToList();
			if (children.Count < tree.Children.Count)
			{
				Note("Blend tree children without a motion were dropped", state.State.Path);
			}

			foreach (var child in children.Where(child => child.Mirror))
			{
				Note("Mirrored blend tree children play unmirrored; WolfEngine has no mirroring", state.State.Path);
			}

			if (children.Count == 0)
			{
				_warnings.Add($"Blend tree of state '{state.State.Path}' has no motions; it plays the bind pose.");
				return AddLeaf(AnimationNodeKind.BindPose, $"{name} (empty)", idPath);
			}

			if (children.Count == 1)
			{
				return AddChild(state, children[0], idPath, 0, speed, name, depth);
			}

			return tree.Type switch
			{
				"Simple1D" => AddBlendTree1D(state, tree, children, idPath, speed, name, depth),
				"SimpleDirectional2D" or "FreeformDirectional2D" or "FreeformCartesian2D" => AddBlendTree2D(state, tree, children, idPath, speed, name, depth),
				_ => AddNearestChild(state, tree, children, idPath, speed, name, depth, $"{tree.Type} blend trees play their child nearest the parameters' defaults")
			};
		}

		private AnimationNode AddChild(
			StatePlan state,
			UnityBlendTreeChildExport child,
			string idPath,
			int index,
			float speed,
			string name,
			int depth)
		{
			var childName = child.Motion?.Clip is { } clipKey && _clips.TryGetValue(clipKey, out var clip) ? $"{name} / {clip.Name}" : name;

			return AddMotion(
				state,
				child.Motion!,
				$"{idPath}/child:{index}",
				speed * child.TimeScale,
				child.CycleOffset,
				childName,
				depth + 1);
		}

		private AnimationNode AddBlendTree1D(
			StatePlan state,
			UnityBlendTreeExport tree,
			List<UnityBlendTreeChildExport> children,
			string idPath,
			float speed,
			string name,
			int depth)
		{
			if (ParameterType(tree.Parameter) != AnimationParameterType.Float)
			{
				return AddNearestChild(state, tree, children, idPath, speed, name, depth, "Blend trees over a missing or non-float parameter play their child nearest its default");
			}

			var sorted = children
				.Select((child, index) => (Child: child, Index: index))
				.OrderBy(entry => entry.Child.Threshold)
				.ToList();
			var thresholds = sorted.Select(entry => entry.Child.Threshold).ToList();
			if (AreImportedClips(sorted.Select(entry => entry.Child).ToArray()))
			{
				return AddSyncedBlend(state, tree.Parameter, sorted, thresholds, idPath, speed, name, depth);
			}

			var zero = sorted.FindIndex(entry => Math.Abs(entry.Child.Threshold) < Epsilon);
			var one = sorted.FindIndex(entry => Math.Abs(entry.Child.Threshold - 1) < Epsilon);
			if (zero >= 0 && one >= 0)
			{
				if (sorted.Count > 2)
				{
					Note("1D blend trees with a child that is not an imported clip blend only their children at thresholds 0 and 1", state.State.Path);
				}

				var blend = AddNode(
					AnimationNodeKind.Blend,
					name,
					idPath,
					AddChild(state, sorted[zero].Child, idPath, sorted[zero].Index, speed, name, depth),
					AddChild(state, sorted[one].Child, idPath, sorted[one].Index, speed, name, depth));
				blend.Parameter = tree.Parameter;
				return blend;
			}

			return AddNearestChild(
				state,
				tree,
				children,
				idPath,
				speed,
				name,
				depth,
				"1D blend trees with a child that is not an imported clip, and no children at 0 and 1, play their child nearest the parameter's default");
		}

		/// <summary>
		/// A synchronised 1D blend with Unity's blend tree timing: the clips share a normalized phase that advances over
		/// their blend-weighted average length, and each keeps its own looping.
		/// </summary>
		private AnimationNode AddSyncedBlend(
			StatePlan state,
			string parameter,
			List<(UnityBlendTreeChildExport Child, int Index)> sorted,
			List<float> thresholds,
			string idPath,
			float speed,
			string name,
			int depth)
		{
			var inputs = new List<AnimationNode>();
			var kept = new List<float>();
			for (var i = 0; i < sorted.Count; i++)
			{
				if (kept.Count > 0 && thresholds[i] - kept[^1] < Epsilon)
				{
					Note("Blend tree children sharing a threshold were dropped after the first", state.State.Path);
					continue;
				}

				var clip = AddChild(state, sorted[i].Child, idPath, sorted[i].Index, speed, name, depth);
				clip.Parameter = string.Empty;
				inputs.Add(clip);
				kept.Add(thresholds[i]);
			}

			if (inputs.Count == 1)
			{
				return inputs[0];
			}

			if (state.SpeedParameter is not null)
			{
				Note("Speed parameters do not reach synchronised 1D blends; their clips play at the state's fixed speed", state.State.Path);
			}

			var blend = AddNode(AnimationNodeKind.Locomotion1D, name, idPath, inputs.ToArray());
			blend.Parameter = parameter;
			blend.Thresholds = kept;
			blend.SyncRate = AnimationSyncRate.BlendedLength;
			state.SyncedBlends.Add(blend);

			return blend;
		}

		private AnimationNode AddBlendTree2D(
			StatePlan state,
			UnityBlendTreeExport tree,
			List<UnityBlendTreeChildExport> children,
			string idPath,
			float speed,
			string name,
			int depth)
		{
			var positions = children.Select(child => Position(child)).ToArray();
			var extent = positions.Select(position => Math.Max(Math.Abs(position.X), Math.Abs(position.Y))).Max();
			var tolerance = Math.Max(extent * 0.05f, Epsilon);

			var alongY = Enumerable.Range(0, children.Count)
				.Where(i => Math.Abs(positions[i].X) <= tolerance && positions[i].Y >= -Epsilon)
				.Select(i => (Child: children[i], Index: i, Value: Math.Max(positions[i].Y, 0)))
				.OrderBy(entry => entry.Value)
				.ToList();
			var alongX = Enumerable.Range(0, children.Count)
				.Where(i => Math.Abs(positions[i].Y) <= tolerance && positions[i].X >= -Epsilon)
				.Select(i => (Child: children[i], Index: i, Value: Math.Max(positions[i].X, 0)))
				.OrderBy(entry => entry.Value)
				.ToList();
			var useY = alongY.Count >= alongX.Count;
			var axis = useY ? alongY : alongX;
			var axisParameter = useY ? tree.ParameterY : tree.Parameter;

			// A tree whose clips all lie on one axis keeps the 1D blend; one with clips off it needs the plane.
			if (tree.Type == "FreeformCartesian2D" &&
				axis.Count < children.Count &&
				AreImportedClips(children) &&
				ParameterType(tree.Parameter) == AnimationParameterType.Float &&
				ParameterType(tree.ParameterY) == AnimationParameterType.Float)
			{
				return AddBlend2D(state, tree, children, idPath, speed, name, depth);
			}
			var distinct = axis.Select(entry => entry.Value).Distinct().Count();
			if (distinct >= 2 &&
				CanBeLocomotion(axis.Select(entry => entry.Child).ToArray()) &&
				ParameterType(axisParameter) == AnimationParameterType.Float)
			{
				if (axis.Count < children.Count)
				{
					Note(
						"2D blend trees became a synchronised 1D blend along one axis; children off it were dropped",
						$"{state.State.Path} ({children.Count - axis.Count} off {axisParameter})");
				}

				return AddSyncedBlend(
					state,
					axisParameter,
					axis.Select(entry => (entry.Child, entry.Index)).ToList(),
					axis.Select(entry => entry.Value).ToList(),
					idPath,
					speed,
					name,
					depth);
			}

			var corners = new int[4];
			var cornerPositions = new[] { (0.0f, 0.0f), (1.0f, 0.0f), (0.0f, 1.0f), (1.0f, 1.0f) };
			for (var corner = 0; corner < 4; corner++)
			{
				var (x, y) = cornerPositions[corner];
				corners[corner] = Array.FindIndex(positions, position => Math.Abs(position.X - x) < Epsilon && Math.Abs(position.Y - y) < Epsilon);
			}

			if (corners.All(corner => corner >= 0) &&
				ParameterType(tree.Parameter) == AnimationParameterType.Float &&
				ParameterType(tree.ParameterY) == AnimationParameterType.Float)
			{
				if (children.Count > 4)
				{
					Note("2D blend trees became a bilinear blend of their unit-square corners; other children were dropped", state.State.Path);
				}

				var corner00 = AddChild(state, children[corners[0]], idPath, corners[0], speed, name, depth);
				var corner10 = AddChild(state, children[corners[1]], idPath, corners[1], speed, name, depth);
				var corner01 = AddChild(state, children[corners[2]], idPath, corners[2], speed, name, depth);
				var corner11 = AddChild(state, children[corners[3]], idPath, corners[3], speed, name, depth);
				var low = AddNode(AnimationNodeKind.Blend, $"{name} ({tree.ParameterY} 0)", $"{idPath}/y0", corner00, corner10);
				low.Parameter = tree.Parameter;
				var high = AddNode(AnimationNodeKind.Blend, $"{name} ({tree.ParameterY} 1)", $"{idPath}/y1", corner01, corner11);
				high.Parameter = tree.Parameter;
				var blend = AddNode(AnimationNodeKind.Blend, name, idPath, low, high);
				blend.Parameter = tree.ParameterY;
				return blend;
			}

			return AddNearestChild(
				state,
				tree,
				children,
				idPath,
				speed,
				name,
				depth,
				"2D blend trees with no locomotion axis and no unit-square corners play their child nearest the parameters' defaults");
		}

		private AnimationNode AddBlend2D(
			StatePlan state,
			UnityBlendTreeExport tree,
			List<UnityBlendTreeChildExport> children,
			string idPath,
			float speed,
			string name,
			int depth)
		{
			var inputs = new List<AnimationNode>();
			var positions = new List<AnimationBlendPosition>();
			for (var i = 0; i < children.Count; i++)
			{
				var (x, y) = Position(children[i]);
				if (positions.Any(position => Math.Abs(position.X - x) < Epsilon && Math.Abs(position.Y - y) < Epsilon))
				{
					Note("2D blend tree children sharing a position were dropped after the first", state.State.Path);
					continue;
				}

				var clip = AddChild(state, children[i], idPath, i, speed, name, depth);
				clip.Parameter = string.Empty;
				inputs.Add(clip);
				positions.Add(new AnimationBlendPosition { X = x, Y = y });
			}

			if (inputs.Count == 1)
			{
				return inputs[0];
			}

			if (state.SpeedParameter is not null)
			{
				Note("Speed parameters do not reach 2D blends; their clips play at the state's fixed speed", state.State.Path);
			}

			var blend = AddNode(AnimationNodeKind.Blend2D, name, idPath, inputs.ToArray());
			blend.Parameter = tree.Parameter;
			blend.ParameterY = tree.ParameterY;
			blend.Positions = positions;
			state.SyncedBlends.Add(blend);

			return blend;
		}

		private AnimationNode AddNearestChild(
			StatePlan state,
			UnityBlendTreeExport tree,
			List<UnityBlendTreeChildExport> children,
			string idPath,
			float speed,
			string name,
			int depth,
			string feature)
		{
			var x = ParameterDefault(tree.Parameter);
			var y = ParameterDefault(tree.ParameterY);
			var twoDimensional = tree.Type.Contains("2D", StringComparison.Ordinal);
			var best = 0;
			var bestDistance = float.MaxValue;
			for (var i = 0; i < children.Count; i++)
			{
				var distance = twoDimensional
					? MathF.Pow(Position(children[i]).X - x, 2) + MathF.Pow(Position(children[i]).Y - y, 2)
					: Math.Abs(children[i].Threshold - x);
				if (distance < bestDistance - Epsilon)
				{
					best = i;
					bestDistance = distance;
				}
			}

			var kept = children[best].Motion?.Clip is { } clipKey && _clips.TryGetValue(clipKey, out var clip) ? clip.Name : $"child {best}";
			Note(feature, $"{state.State.Path} (kept {kept})");

			return AddChild(state, children[best], idPath, tree.Children.IndexOf(children[best]), speed, name, depth);
		}

		private static (float X, float Y) Position(UnityBlendTreeChildExport child)
		{
			return child.Position is { Length: >= 2 } position ? (position[0], position[1]) : (0, 0);
		}

		private AnimationNode AddLeaf(AnimationNodeKind kind, string name, string idPath)
		{
			var node = new AnimationNode
			{
				Id = NodeId(idPath),
				Kind = kind,
				Name = name
			};
			_graph.Nodes.Add(node);
			_positions[node.Id] = (0, _row * 90);
			_row++;

			return node;
		}

		private AnimationNode AddNode(AnimationNodeKind kind, string name, string idPath, params AnimationNode[] inputs)
		{
			var node = new AnimationNode
			{
				Id = NodeId(idPath),
				Kind = kind,
				Name = name,
				Inputs = inputs.Select(input => input.Id).ToList()
			};
			_graph.Nodes.Add(node);

			var x = inputs.Length == 0 ? 0 : inputs.Max(input => _positions[input.Id].X) + 280;
			var y = inputs.Length == 0 ? _row++ * 90 : _positions[inputs[0].Id].Y;
			_positions[node.Id] = (x, y);

			return node;
		}

		private Guid NodeId(string idPath)
		{
			var id = StableId($"{_controller.Key}:node:{idPath}");
			for (var i = 2; _positions.ContainsKey(id); i++)
			{
				id = StableId($"{_controller.Key}:node:{idPath}:{i}");
			}

			return id;
		}

		/// <summary>Unity condition modes as WolfEngine comparisons, or null when Unity would never take the transition.</summary>
		internal List<AnimationCondition>? ConvertConditions(IEnumerable<UnityAnimatorConditionExport> conditions, string owner)
		{
			var result = new List<AnimationCondition>();
			foreach (var condition in conditions)
			{
				var type = ParameterType(condition.Parameter);
				if (type is null)
				{
					_warnings.Add($"A transition from '{owner}' tests '{condition.Parameter}', which is not a parameter; Unity never takes it, so it was dropped.");
					return null;
				}

				var (comparison, value) = condition.Mode switch
				{
					"If" => type is AnimationParameterType.Bool or AnimationParameterType.Trigger
						? (AnimationComparison.Equal, 1.0f)
						: (AnimationComparison.NotEqual, 0.0f),
					"IfNot" => (AnimationComparison.Equal, 0.0f),
					"Greater" => (AnimationComparison.Greater, condition.Threshold),
					"Less" => (AnimationComparison.Less, condition.Threshold),
					"Equals" => (AnimationComparison.Equal, condition.Threshold),
					"NotEqual" => (AnimationComparison.NotEqual, condition.Threshold),
					_ => ((AnimationComparison)(-1), 0.0f)
				};

				if (Enum.IsDefined(comparison) == false || float.IsFinite(value) == false)
				{
					_warnings.Add($"A transition from '{owner}' has the condition mode '{condition.Mode}' on '{condition.Parameter}', which was not understood; it was dropped.");
					return null;
				}

				result.Add(new AnimationCondition { Parameter = condition.Parameter, Comparison = comparison, Value = value });
			}

			return result;
		}

		private IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> PlanOverrides()
		{
			var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.Ordinal);
			foreach (var overrideController in _export.OverrideControllers.Where(candidate => candidate.BaseController == _controller.Key))
			{
				var slots = new Dictionary<string, string>(_clipsBySlot, StringComparer.Ordinal);
				foreach (var replacement in overrideController.Overrides)
				{
					if (_slotsByClip.TryGetValue(replacement.Original, out var slot) == false)
					{
						continue;
					}

					if (IsAvailable(replacement.Override) == false)
					{
						_warnings.Add(
							$"Override controller '{overrideController.Name}' replaces slot '{slot}' with clip '{replacement.Override}', which was not imported; it keeps the base clip.");
						continue;
					}

					slots[slot] = replacement.Override;
				}

				result.Add(overrideController.Key, slots);
			}

			return result;
		}

		/// <summary>A state's pose subgraph and the clip players in it, whose start times depend on how the state is entered.</summary>
		private sealed class StatePlan
		{
			public StatePlan(UnityAnimatorStateExport state)
			{
				State = state;
				Speed = state.Speed;
				SpeedParameter = string.IsNullOrEmpty(state.SpeedParameter) ? null : state.SpeedParameter;
				TimeParameter = string.IsNullOrEmpty(state.TimeParameter) ? null : state.TimeParameter;
			}

			public UnityAnimatorStateExport State { get; }
			public float Speed { get; }
			public string? SpeedParameter { get; set; }
			public string? TimeParameter { get; set; }
			public bool TimeParameterUsed { get; set; }
			public AnimationNode Pose { get; set; } = null!;

			/// <summary>The state's length in seconds at its speed, which normalized transition durations scale.</summary>
			public float Length { get; set; } = 1;

			public List<(AnimationNode Node, float Length, float CycleOffset)> Clips { get; } = [];

			/// <summary>The state's synchronised 1D and 2D blends, whose start phase is normalized.</summary>
			public List<AnimationNode> SyncedBlends { get; } = [];

			/// <summary>Whether the state plays a looping clip, alone or in a blend.</summary>
			public bool IsLooping()
			{
				return Clips.Any(clip => clip.Node.Loop);
			}

			/// <summary>Starts the state at <paramref name="offset"/> normalized time, plus each motion's cycle offset.</summary>
			public void ApplyStart(float offset)
			{
				var start = State.CycleOffset + offset;
				foreach (var node in SyncedBlends)
				{
					node.StartTime = Wrap(start);
				}

				foreach (var (node, length, cycleOffset) in Clips)
				{
					var normalized = start + cycleOffset;
					node.StartTime = (node.Loop ? Wrap(normalized) : Math.Clamp(normalized, 0, 1)) * length;
				}
			}

			private static float Wrap(float value)
			{
				var wrapped = value % 1;

				return wrapped < 0 ? wrapped + 1 : wrapped;
			}
		}

		/// <summary>Turns Unity transitions into flat state machine transitions, resolving sub-state machine entries and exits.</summary>
		private sealed class TransitionBuilder
		{
			private readonly ControllerPlanner _planner;
			private readonly FlatLayer _flat;
			private readonly StatePlan[] _states;

			public TransitionBuilder(ControllerPlanner planner, FlatLayer flat, StatePlan[] states)
			{
				_planner = planner;
				_flat = flat;
				_states = states;
			}

			/// <param name="source">The flat index of the source state, or -1 for an any-state transition.</param>
			/// <param name="machine">The state machine the transition belongs to; an Exit destination leaves it.</param>
			public void Add(
				List<AnimationTransition> transitions,
				List<float>[] offsets,
				int source,
				UnityStateMachineExport machine,
				UnityAnimatorTransitionExport transition,
				int[] inputIndex)
			{
				var owner = source >= 0 ? _flat.States[source].State.Path : $"{machine.Path} (any state)";
				var conditions = _planner.ConvertConditions(transition.Conditions, owner);
				if (conditions is null)
				{
					return;
				}

				var destinations = Resolve(transition.DestinationKind, transition.Destination, machine, owner, 0);
				foreach (var (target, extra) in destinations)
				{
					var combined = Combine(conditions, extra);
					if (combined is null)
					{
						continue;
					}

					if (target == source)
					{
						_planner.Note("Transitions back into their own state were dropped; WolfEngine does not restart a state from itself", owner);
						continue;
					}

					if (source < 0 && transition.CanTransitionToSelf)
					{
						_planner.Note("Any-state transitions do not restart their destination when it is already playing", $"{owner} to {_flat.States[target].State.Path}");
					}

					transitions.Add(new AnimationTransition
					{
						From = source >= 0 ? inputIndex[source] : -1,
						To = inputIndex[target],
						Duration = Duration(transition, source, target, owner),
						ExitTime = ExitTime(transition, source, combined, owner),
						Conditions = combined
					});

					offsets[target] ??= [];
					offsets[target].Add(float.IsFinite(transition.Offset) ? transition.Offset : 0);
				}
			}

			private float Duration(UnityAnimatorTransitionExport transition, int source, int target, string owner)
			{
				var duration = float.IsFinite(transition.Duration) ? Math.Max(transition.Duration, 0) : 0;
				if (duration > 0)
				{
					_planner.Note("Cross-fades blend from the pose captured when they start, where Unity keeps playing the state being left", owner);

					// WolfEngine checks the new state's transitions and the any-state transitions during a cross-fade,
					// which is Unity's Destination interruption source.
					if (transition.InterruptionSource != "Destination")
					{
						_planner.Note(
							"Interruption sources other than Destination were not carried over: the new state's and any-state transitions can interrupt a cross-fade",
							$"{owner} ({transition.InterruptionSource})");
					}
				}

				if (transition.HasFixedDuration)
				{
					return duration;
				}

				if (source < 0)
				{
					_planner.Note("Any-state transitions with a normalized duration were timed by their destination's length", owner);
					return duration * _states[target].Length;
				}

				return duration * _states[source].Length;
			}

			private float ExitTime(UnityAnimatorTransitionExport transition, int source, List<AnimationCondition> conditions, string owner)
			{
				// WolfEngine takes a transition once the progress reaches its exit time, so an exit time of zero is no
				// constraint at all.
				if (transition.HasExitTime == false || float.IsFinite(transition.ExitTime) == false || transition.ExitTime < Epsilon)
				{
					if (transition.HasExitTime && conditions.Count > 0 && source >= 0 && _states[source].IsLooping())
					{
						_planner.Note("Exit times on looping states with conditions are taken whenever the conditions hold, not only as each loop restarts", owner);
					}

					return -1;
				}

				if (conditions.Count > 0)
				{
					_planner.Note("Exit times with conditions are taken whenever the conditions hold after the exit time, not only at it", owner);
				}

				return transition.ExitTime;
			}

			/// <summary>
			/// The states a transition can end in, each with the extra conditions that lead there, in Unity's order of
			/// precedence. The list stops at the first alternative without conditions, since none after it is reachable.
			/// </summary>
			private List<(int Target, List<AnimationCondition> Conditions)> Resolve(
				string kind,
				string? destination,
				UnityStateMachineExport machine,
				string owner,
				int depth)
			{
				if (depth > 32)
				{
					_planner._warnings.Add($"A transition from '{owner}' passes through too many state machines and was dropped.");
					return [];
				}

				switch (kind)
				{
					case "state":
						if (destination is not null && _flat.IndexOf(destination) is { } state)
						{
							return [(state, [])];
						}

						_planner._warnings.Add($"A transition from '{owner}' leads to '{destination}', which is not a state of the layer; it was dropped.");
						return [];

					case "stateMachine":
						if (destination is not null && _flat.Machine(destination) is { } target)
						{
							return Enter(target, owner, depth + 1);
						}

						_planner._warnings.Add($"A transition from '{owner}' leads to state machine '{destination}', which is not in the layer; it was dropped.");
						return [];

					case "exit":
						return Exit(machine, owner, depth + 1);

					default:
						_planner._warnings.Add($"A transition from '{owner}' has no destination and was dropped.");
						return [];
				}
			}

			/// <summary>Entering a state machine: its entry transitions in order, then its default state.</summary>
			private List<(int Target, List<AnimationCondition> Conditions)> Enter(UnityStateMachineExport machine, string owner, int depth)
			{
				var result = new List<(int Target, List<AnimationCondition> Conditions)>();
				foreach (var entry in Filter(machine.EntryTransitions))
				{
					var conditions = _planner.ConvertConditions(entry.Conditions, $"{machine.Path} (entry)");
					if (conditions is null)
					{
						continue;
					}

					if (Append(result, conditions, Resolve(entry.DestinationKind, entry.Destination, machine, owner, depth)))
					{
						return result;
					}
				}

				if (machine.DefaultState is not null && _flat.IndexOf(machine.DefaultState) is { } defaultState)
				{
					result.Add((defaultState, []));
				}
				else
				{
					_planner._warnings.Add($"State machine '{machine.Path}' has no default state to enter.");
				}

				return result;
			}

			/// <summary>
			/// Leaving a state machine through Exit: the parent's transitions out of it in order, then the parent's entry. The
			/// layer's own state machine returns to its entry.
			/// </summary>
			private List<(int Target, List<AnimationCondition> Conditions)> Exit(UnityStateMachineExport machine, string owner, int depth)
			{
				var parent = _flat.ParentOf(machine);
				if (parent is null)
				{
					return Enter(machine, owner, depth);
				}

				var result = new List<(int Target, List<AnimationCondition> Conditions)>();
				foreach (var exit in Filter(machine.ExitTransitions))
				{
					var conditions = _planner.ConvertConditions(exit.Conditions, $"{machine.Path} (exit)");
					if (conditions is null)
					{
						continue;
					}

					if (Append(result, conditions, Resolve(exit.DestinationKind, exit.Destination, parent, owner, depth)))
					{
						return result;
					}
				}

				Append(result, [], Enter(parent, owner, depth));

				return result;
			}

			/// <returns>Whether an alternative without conditions was added, after which nothing else is reachable.</returns>
			private static bool Append(
				List<(int Target, List<AnimationCondition> Conditions)> result,
				List<AnimationCondition> conditions,
				List<(int Target, List<AnimationCondition> Conditions)> alternatives)
			{
				foreach (var (target, extra) in alternatives)
				{
					var combined = Combine(conditions, extra);
					if (combined is null)
					{
						continue;
					}

					result.Add((target, combined));
					if (combined.Count == 0)
					{
						return true;
					}
				}

				return false;
			}
		}

		/// <summary>Both lists of conditions together, without duplicates, or null when they can never hold at once.</summary>
		internal static List<AnimationCondition>? Combine(List<AnimationCondition> first, List<AnimationCondition> second)
		{
			var result = new List<AnimationCondition>(first.Count + second.Count);
			foreach (var condition in first.Concat(second))
			{
				var duplicate = result.Any(existing =>
					existing.Parameter == condition.Parameter &&
					existing.Comparison == condition.Comparison &&
					existing.Value == condition.Value);
				if (duplicate)
				{
					continue;
				}

				if (result.Any(existing => existing.Parameter == condition.Parameter && Contradicts(existing, condition)))
				{
					return null;
				}

				result.Add(condition);
			}

			return result;
		}

		private static bool Contradicts(AnimationCondition a, AnimationCondition b)
		{
			if (a.Comparison == AnimationComparison.Equal)
			{
				return Excludes(b, a.Value);
			}

			if (b.Comparison == AnimationComparison.Equal)
			{
				return Excludes(a, b.Value);
			}

			var (lower, upper) = a.Comparison is AnimationComparison.Greater or AnimationComparison.GreaterOrEqual ? (a, b) : (b, a);
			if (lower.Comparison is AnimationComparison.Greater or AnimationComparison.GreaterOrEqual &&
				upper.Comparison is AnimationComparison.Less or AnimationComparison.LessOrEqual)
			{
				var touching = upper.Value == lower.Value &&
					(upper.Comparison == AnimationComparison.Less || lower.Comparison == AnimationComparison.Greater);

				return upper.Value < lower.Value || touching;
			}

			return false;
		}

		/// <summary>Whether <paramref name="condition"/> fails for a parameter that equals <paramref name="value"/>.</summary>
		private static bool Excludes(AnimationCondition condition, float value)
		{
			return condition.Comparison switch
			{
				AnimationComparison.Equal => condition.Value != value,
				AnimationComparison.NotEqual => condition.Value == value,
				AnimationComparison.Less => (value < condition.Value) == false,
				AnimationComparison.LessOrEqual => (value <= condition.Value) == false,
				AnimationComparison.Greater => (value > condition.Value) == false,
				AnimationComparison.GreaterOrEqual => (value >= condition.Value) == false,
				_ => false
			};
		}
	}

	/// <param name="Ancestors">The state machines containing the state, from the layer's own one inwards.</param>
	private sealed record FlatState(UnityAnimatorStateExport State, UnityStateMachineExport Machine, IReadOnlyList<UnityStateMachineExport> Ancestors);

	/// <summary>A layer's states and state machines, flattened in Unity's order, and how they nest.</summary>
	private sealed class FlatLayer
	{
		private readonly Dictionary<string, int> _stateIndices = new(StringComparer.Ordinal);
		private readonly Dictionary<string, UnityStateMachineExport> _machines = new(StringComparer.Ordinal);
		private readonly Dictionary<UnityStateMachineExport, UnityStateMachineExport?> _parents = new(ReferenceEqualityComparer.Instance);

		public FlatLayer(UnityStateMachineExport root)
		{
			Add(root, null, []);
		}

		public List<FlatState> States { get; } = [];
		public List<(UnityStateMachineExport Machine, UnityAnimatorTransitionExport Transition)> AnyStateTransitions { get; } = [];

		public int? IndexOf(string path)
		{
			return _stateIndices.TryGetValue(path, out var index) ? index : null;
		}

		public UnityStateMachineExport? Machine(string path)
		{
			return _machines.GetValueOrDefault(path);
		}

		public UnityStateMachineExport? ParentOf(UnityStateMachineExport machine)
		{
			return _parents.GetValueOrDefault(machine);
		}

		private void Add(UnityStateMachineExport machine, UnityStateMachineExport? parent, List<UnityStateMachineExport> ancestors)
		{
			if (_parents.ContainsKey(machine) || ancestors.Count > 32)
			{
				return;
			}

			_parents.Add(machine, parent);
			_machines.TryAdd(machine.Path, machine);
			var chain = new List<UnityStateMachineExport>(ancestors) { machine };

			// Unity's Any State node is the same in every sub-state machine; it leaves any state of the layer.
			foreach (var transition in ControllerPlanner.Filter(machine.AnyStateTransitions))
			{
				AnyStateTransitions.Add((machine, transition));
			}

			foreach (var state in machine.States)
			{
				if (_stateIndices.TryAdd(state.Path, States.Count))
				{
					States.Add(new FlatState(state, machine, chain));
				}
			}

			foreach (var child in machine.StateMachines)
			{
				Add(child, machine, chain);
			}
		}
	}
}
