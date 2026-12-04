using System.Numerics;
using Microsoft.Data.Sqlite;
using NSubstitute;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UnityImport;
using WolfEngine.Importing;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// Converts controllers for several skeletons, as By Coin and Blade's animals share controllers across rigs: an
/// unmasked animal controller with an override controller, and a controller with a masked layer.
/// </summary>
[TestFixture]
public sealed class UnityControllerSkeletonConversionTests
{
	private const string AnimalKey = "AC_Animal_aaaaaaaa_9100000";
	private const string MaskedKey = "AC_Masked_bbbbbbbb_9100000";
	private const string OverrideKey = "AOC_Big_cccccccc_22100000";
	private const string Folder = "Assets/Animation";

	private const string Fixture = """
		{
			"formatVersion": 1,
			"unityVersion": "6000.0.69f1",
			"warnings": [],
			"controllers": [
				{
					"key": "AC_Animal_aaaaaaaa_9100000",
					"name": "AC_Animal",
					"path": "Assets/Animation/AC_Animal.controller",
					"humanoid": false,
					"parameters": [
						{ "name": "Speed", "type": "Float", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false },
						{ "name": "Attack", "type": "Trigger", "defaultFloat": 0, "defaultInt": 0, "defaultBool": false }
					],
					"layers": [
						{
							"name": "Base Layer", "weight": 1, "blending": "Override", "syncedLayerIndex": -1, "maskBones": null,
							"stateMachine": {
								"name": "Base Layer", "path": "Base Layer", "defaultState": "Base Layer.Move",
								"anyStateTransitions": [
									{
										"destination": "Base Layer.Bite", "destinationKind": "state",
										"conditions": [ { "mode": "If", "parameter": "Attack", "threshold": 0 } ],
										"hasExitTime": false, "exitTime": 0, "duration": 0.1, "hasFixedDuration": true
									}
								],
								"entryTransitions": [], "exitTransitions": [], "behaviours": [], "stateMachines": [],
								"states": [
									{
										"name": "Move", "path": "Base Layer.Move", "speed": 1, "writeDefaults": true, "tag": "",
										"motion": { "blendTree": { "name": "Blend Tree", "type": "Simple1D", "parameter": "Speed", "parameterY": "Speed", "children": [
											{ "threshold": 0, "position": [0, 0], "timeScale": 1, "motion": { "clip": "idle" } },
											{ "threshold": 1, "position": [0, 0], "timeScale": 1, "motion": { "clip": "walk" } }
										] } },
										"transitions": [], "behaviours": []
									},
									{
										"name": "Bite", "path": "Base Layer.Bite", "speed": 1, "writeDefaults": true, "tag": "",
										"motion": { "clip": "bite" },
										"transitions": [
											{ "destination": "Base Layer.Move", "destinationKind": "state", "conditions": [], "hasExitTime": true, "exitTime": 0.9, "duration": 0.2, "hasFixedDuration": true }
										],
										"behaviours": []
									}
								]
							}
						}
					]
				},
				{
					"key": "AC_Masked_bbbbbbbb_9100000",
					"name": "AC_Masked",
					"path": "Assets/Animation/AC_Masked.controller",
					"humanoid": false,
					"parameters": [],
					"layers": [
						{
							"name": "Base Layer", "weight": 1, "blending": "Override", "syncedLayerIndex": -1, "maskBones": null,
							"stateMachine": {
								"name": "Base Layer", "path": "Base Layer", "defaultState": "Base Layer.Idle",
								"anyStateTransitions": [], "entryTransitions": [], "exitTransitions": [], "behaviours": [], "stateMachines": [],
								"states": [
									{ "name": "Idle", "path": "Base Layer.Idle", "speed": 1, "writeDefaults": true, "tag": "", "motion": { "clip": "idle" }, "transitions": [], "behaviours": [] }
								]
							}
						},
						{
							"name": "Head", "weight": 1, "blending": "Override", "syncedLayerIndex": -1, "maskBones": [ "Head" ],
							"stateMachine": {
								"name": "Head", "path": "Head", "defaultState": "Head.Look",
								"anyStateTransitions": [], "entryTransitions": [], "exitTransitions": [], "behaviours": [], "stateMachines": [],
								"states": [
									{ "name": "Look", "path": "Head.Look", "speed": 1, "writeDefaults": true, "tag": "", "motion": { "clip": "look" }, "transitions": [], "behaviours": [] }
								]
							}
						}
					]
				}
			],
			"overrideControllers": [
				{
					"key": "AOC_Big_cccccccc_22100000",
					"name": "AOC_Big",
					"path": "Assets/Animation/AOC_Big.overrideController",
					"baseController": "AC_Animal_aaaaaaaa_9100000",
					"overrides": [ { "original": "bite", "override": "bigBite" } ]
				}
			],
			"clips": [
				{ "key": "idle", "name": "Idle", "length": 2, "loop": true },
				{ "key": "walk", "name": "Walk", "length": 1, "loop": true },
				{ "key": "bite", "name": "Bite", "length": 1, "loop": false },
				{ "key": "bigBite", "name": "BigBite", "length": 1.5, "loop": false },
				{ "key": "look", "name": "Look", "length": 1, "loop": true }
			]
		}
		""";

	private static readonly string[] AllClips = ["idle", "walk", "bite", "bigBite", "look"];
	private static readonly Guid CowSkeleton = new("11111111-0000-0000-0000-000000000001");
	private static readonly Guid WolfSkeleton = new("22222222-0000-0000-0000-000000000002");

	private readonly List<string> _temporaryFolders = [];

	[TearDown]
	public void TearDown()
	{
		SqliteConnection.ClearAllPools();
		foreach (var folder in _temporaryFolders)
		{
			if (Directory.Exists(folder))
			{
				Directory.Delete(folder, recursive: true);
			}
		}

		_temporaryFolders.Clear();
	}

	[Test]
	public void SkeletonsWithTheSameClips_ShareOneGraph_AndEachGetsAClipSetOfItsOwnClips()
	{
		var project = CreateProject();
		var cow = Skeleton("Cow", CowSkeleton, AllClips);
		var wolf = Skeleton("Wolf Grey", WolfSkeleton, AllClips);

		var result = project.Conversion.ConvertForSkeletons(WriteExport(), AnimalKey, [cow, wolf], Folder);
		var cowSet = project.LoadClipSet(result.Skeletons[CowSkeleton].ClipSet);
		var wolfSet = project.LoadClipSet(result.Skeletons[WolfSkeleton].ClipSet);

		Assert.Multiple(() =>
		{
			Assert.That(result.Graphs, Has.Count.EqualTo(1));
			Assert.That(result.Skeletons[WolfSkeleton].Graph, Is.EqualTo(result.Skeletons[CowSkeleton].Graph));
			Assert.That(result.Skeletons[WolfSkeleton].ClipSet, Is.Not.EqualTo(result.Skeletons[CowSkeleton].ClipSet));
			Assert.That(cowSet.Skeleton.NodeId, Is.EqualTo(CowSkeleton));
			Assert.That(wolfSet.Skeleton.NodeId, Is.EqualTo(WolfSkeleton));
			Assert.That(cowSet.Clips["Bite"].Clip.NodeId, Is.EqualTo(cow.ClipAssetsByKey["bite"]));
			Assert.That(wolfSet.Clips["Bite"].Clip.NodeId, Is.EqualTo(wolf.ClipAssetsByKey["bite"]));
			Assert.That(project.PathOf(result.Graphs[0]), Is.EqualTo($"{Folder}/AC_Animal{AnimationGraph.Extension}"));
			Assert.That(project.PathOf(result.Skeletons[CowSkeleton].ClipSet), Is.EqualTo($"{Folder}/AC_Animal Clips{DataAssetFile.FileExtension}"));
			Assert.That(project.PathOf(result.Skeletons[WolfSkeleton].ClipSet), Is.EqualTo($"{Folder}/AC_Animal Clips (Wolf Grey){DataAssetFile.FileExtension}"));
		});

		project.AssertCompiles(result, AnimalKey);
	}

	[Test]
	public void ASkeletonMissingAClip_GetsAGraphOfItsOwn_ThatPlaysTheBindPoseThere()
	{
		var project = CreateProject();
		var cow = Skeleton("Cow", CowSkeleton, AllClips);
		var hare = Skeleton("Hare", WolfSkeleton, ["idle", "walk"]);

		var result = project.Conversion.ConvertForSkeletons(WriteExport(), AnimalKey, [cow, hare], Folder);
		var hareGraph = project.LoadGraph(result.Skeletons[WolfSkeleton].Graph);
		var hareSet = project.LoadClipSet(result.Skeletons[WolfSkeleton].ClipSet);

		Assert.Multiple(() =>
		{
			Assert.That(result.Graphs, Has.Count.EqualTo(2));
			Assert.That(result.Skeletons[WolfSkeleton].Graph, Is.Not.EqualTo(result.Skeletons[CowSkeleton].Graph));
			Assert.That(project.PathOf(result.Skeletons[WolfSkeleton].Graph), Is.EqualTo($"{Folder}/AC_Animal (Hare){AnimationGraph.Extension}"));
			Assert.That(hareGraph.Nodes.Any(node => node.Kind == AnimationNodeKind.BindPose && node.Name.Contains("Bite")), Is.True);
			Assert.That(hareSet.Clips.Keys, Is.EquivalentTo(new[] { "Idle", "Walk" }));
			Assert.That(result.Warnings.Any(warning => warning.StartsWith("Hare: ") && warning.Contains("'Bite'")), Is.True);
			Assert.That(result.Warnings.Any(warning => warning.StartsWith("Cow: ") && warning.Contains("'Bite'")), Is.False);
		});

		project.AssertCompiles(result, AnimalKey);
	}

	[Test]
	public void MaskedLayers_GetAMaskAndAGraphPerSkeleton()
	{
		var project = CreateProject();
		var cow = Skeleton("Cow", CowSkeleton, AllClips);
		var wolf = Skeleton("Wolf Grey", WolfSkeleton, AllClips);

		var result = project.Conversion.ConvertForSkeletons(WriteExport(), MaskedKey, [cow, wolf], Folder);
		var cowMask = project.LoadMask(result.Skeletons[CowSkeleton].Masks["Head"]);
		var wolfMask = project.LoadMask(result.Skeletons[WolfSkeleton].Masks["Head"]);
		var wolfGraph = project.LoadGraph(result.Skeletons[WolfSkeleton].Graph);

		Assert.Multiple(() =>
		{
			Assert.That(result.Graphs, Has.Count.EqualTo(2));
			Assert.That(cowMask.Skeleton.NodeId, Is.EqualTo(CowSkeleton));
			Assert.That(wolfMask.Skeleton.NodeId, Is.EqualTo(WolfSkeleton));
			Assert.That(wolfGraph.Nodes.Single(node => node.Kind == AnimationNodeKind.MaskedBlend).Mask.NodeId, Is.EqualTo(result.Skeletons[WolfSkeleton].Masks["Head"]));
			Assert.That(project.PathOf(result.Skeletons[WolfSkeleton].Masks["Head"]), Is.EqualTo($"{Folder}/AC_Masked Head Mask (Wolf Grey){DataAssetFile.FileExtension}"));
		});

		project.AssertCompiles(result, MaskedKey);
	}

	[Test]
	public void OverrideControllers_GetAClipSetPerSkeleton_OverThatSkeletonsClips()
	{
		var project = CreateProject();
		var cow = Skeleton("Cow", CowSkeleton, AllClips);
		var wolf = Skeleton("Wolf Grey", WolfSkeleton, AllClips);

		var result = project.Conversion.ConvertForSkeletons(WriteExport(), OverrideKey, [cow, wolf], Folder);
		var wolfConversion = result.Skeletons[WolfSkeleton];
		var wolfOverride = project.LoadClipSet(wolfConversion.ClipSet);

		Assert.Multiple(() =>
		{
			Assert.That(wolfConversion.ClipSet, Is.EqualTo(wolfConversion.OverrideClipSets[OverrideKey]));
			Assert.That(wolfConversion.ClipSet, Is.Not.EqualTo(result.Skeletons[CowSkeleton].ClipSet));
			Assert.That(wolfOverride.Skeleton.NodeId, Is.EqualTo(WolfSkeleton));
			Assert.That(wolfOverride.Clips["Bite"].Clip.NodeId, Is.EqualTo(wolf.ClipAssetsByKey["bigBite"]));
			Assert.That(project.PathOf(wolfConversion.ClipSet), Is.EqualTo($"{Folder}/AOC_Big Clips (Wolf Grey){DataAssetFile.FileExtension}"));
		});
	}

	[Test]
	public void ConvertingAgain_KeepsEveryId()
	{
		var project = CreateProject();
		var export = WriteExport();
		UnityControllerSkeleton[] skeletons =
		[
			Skeleton("Cow", CowSkeleton, AllClips),
			Skeleton("Hare", WolfSkeleton, ["idle", "walk"])
		];

		var first = project.Conversion.ConvertForSkeletons(export, AnimalKey, skeletons, Folder);
		var second = project.Conversion.ConvertForSkeletons(export, AnimalKey, skeletons, Folder);

		Assert.That(second.Graphs, Is.EqualTo(first.Graphs));
		Assert.That(second.Skeletons[WolfSkeleton].ClipSet, Is.EqualTo(first.Skeletons[WolfSkeleton].ClipSet));
	}

	[Test]
	public void Convert_ForOneSkeleton_IsTheFirstSkeletonsConversion()
	{
		var project = CreateProject();
		var cow = Skeleton("Cow", CowSkeleton, AllClips);

		var single = project.Conversion.Convert(WriteExport(), AnimalKey, cow.ClipAssetsByKey, CowSkeleton, Folder);

		Assert.Multiple(() =>
		{
			Assert.That(project.PathOf(single.Graph), Is.EqualTo($"{Folder}/AC_Animal{AnimationGraph.Extension}"));
			Assert.That(project.PathOf(single.ClipSet), Is.EqualTo($"{Folder}/AC_Animal Clips{DataAssetFile.FileExtension}"));
			Assert.That(single.OverrideClipSets.Keys, Is.EquivalentTo(new[] { OverrideKey }));
		});
	}

	[Test]
	public void ASkeletonGivenTwice_IsRejected()
	{
		var project = CreateProject();
		var cow = Skeleton("Cow", CowSkeleton, AllClips);
		var cow2 = Skeleton("Cow 2", CowSkeleton, AllClips);

		Assert.Throws<ArgumentException>(() => project.Conversion.ConvertForSkeletons(WriteExport(), AnimalKey, [cow, cow2], Folder));
	}

	/// <summary>A skeleton with a distinct clip asset for each of <paramref name="clipKeys"/>, as clips baked onto its own rig.</summary>
	private static UnityControllerSkeleton Skeleton(string name, Guid skeleton, IEnumerable<string> clipKeys)
	{
		var clips = clipKeys.ToDictionary(
			key => key,
			key => UnityAnimatorControllerConversion.StableId($"test clip:{skeleton}:{key}"),
			StringComparer.Ordinal);

		return new UnityControllerSkeleton(name, skeleton, clips);
	}

	private string WriteExport()
	{
		var folder = CreateTemporaryFolder("wolf-unity-controller-export");
		File.WriteAllText(Path.Combine(folder, UnityControllerExport.FileName), Fixture);

		return folder;
	}

	private string CreateTemporaryFolder(string prefix)
	{
		var folder = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
		Directory.CreateDirectory(folder);
		_temporaryFolders.Add(folder);

		return folder;
	}

	private TestProject CreateProject()
	{
		var metadata = new AssetMetadataStore();
		var dataAssets = new DataAssetStore();
		var pipeline = new ProjectAssetPipelineService(
			new AssetPipelineIndex(),
			metadata,
			Substitute.For<IImageLoader>(),
			dataAssets,
			new MaterialAssetStore(),
			Substitute.For<IThreeDFileImporter>(),
			Substitute.For<ITextureGpuCompressionService>());
		var service = new EditorProjectService(pipeline, Substitute.For<IAssetInstanceRegistry>());
		if (service.CreateProject(CreateTemporaryFolder("wolf-unity-controller-import"), "Project", out var error) == false)
		{
			throw new AssertionException(error);
		}

		return new TestProject(service, metadata, dataAssets, new UnityAnimatorControllerConversion(service, metadata, dataAssets));
	}

	private sealed record TestProject(
		EditorProjectService Service,
		AssetMetadataStore Metadata,
		DataAssetStore DataAssets,
		UnityAnimatorControllerConversion Conversion)
	{
		/// <summary>The project-relative path of the asset <paramref name="id"/> was written as, found through its metadata.</summary>
		public string PathOf(Guid id)
		{
			var folder = Service.GetAbsolutePath(Folder);
			foreach (var metaPath in Directory.EnumerateFiles(folder, "*.meta"))
			{
				var meta = Metadata.Load(metaPath);
				if (meta.SubAssets.Any(asset => asset.NodeId == id))
				{
					return $"{Folder}/{Path.GetFileName(metaPath)[..^".meta".Length]}";
				}
			}

			throw new AssertionException($"No asset in {Folder} has id {id}.");
		}

		public AnimationGraph LoadGraph(Guid id)
		{
			return AnimationAssetJson.Read<AnimationGraph>(Service.GetAbsolutePath(PathOf(id)));
		}

		public AnimationSet LoadClipSet(Guid id)
		{
			return (AnimationSet)DataAssets.LoadAsset(Service.GetAbsolutePath(PathOf(id))).Asset;
		}

		public BoneMask LoadMask(Guid id)
		{
			return (BoneMask)DataAssets.LoadAsset(Service.GetAbsolutePath(PathOf(id))).Asset;
		}

		/// <summary>
		/// Compiles each skeleton's graph with its clip set, as an Animator would: every clip slot the graph plays must be
		/// in the set, and the set and masks must target that skeleton.
		/// </summary>
		public void AssertCompiles(UnityConvertedControllerSet result, string controllerKey)
		{
			var assets = new Dictionary<Guid, object>();
			foreach (var (skeletonId, conversion) in result.Skeletons)
			{
				var skeleton = new Skeleton(
					skeletonId.ToString(),
					["Root", "Head"],
					[-1, 0],
					[BoneTransform.Identity, BoneTransform.Identity],
					[Matrix4x4.Identity, Matrix4x4.Identity]);
				assets[skeletonId] = skeleton;
				foreach (var mask in conversion.Masks.Values)
				{
					assets[mask] = LoadMask(mask);
				}

				var set = LoadClipSet(conversion.ClipSet);
				foreach (var entry in set.Clips.Values)
				{
					assets[entry.Clip.NodeId] = new AnimationClip(
						"clip",
						1,
						30,
						true,
						[new TransformTrack(AnimationBinding.ForBone("Head"), new Vector3Curve([0, 1], [Vector3.Zero, Vector3.UnitX]), QuaternionCurve.Empty, Vector3Curve.Empty)],
						[],
						"",
						[]);
				}

				var graph = LoadGraph(conversion.Graph);
				Assert.DoesNotThrow(
					() => AnimationGraphCompiler.Compile(graph, skeleton, set, (id, _) => assets.GetValueOrDefault(id)),
					$"{controllerKey} for skeleton {skeletonId}");
			}
		}
	}
}
