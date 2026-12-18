using System.Numerics;
using Microsoft.Data.Sqlite;
using NSubstitute;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UnityImport;
using WolfEngine.Importing;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class UnityClipImportTests
{
	/// <summary>
	/// A walk baked at 30 frames per second over two frame steps. Hips rise and keep a quarter turn, Spine never leaves the
	/// test skeleton's bind pose, and Prop is not in that skeleton.
	/// </summary>
	private const string WalkClip =
		"""
		{
			"formatVersion": 1,
			"key": "Walk_0123abcd_7400000",
			"name": "Walk",
			"sourcePath": "Assets/Animations/Walk.fbx",
			"rigKey": "Hero_89abcdef_100100",
			"frameRate": 30,
			"frameCount": 3,
			"length": 0.0666666667,
			"loop": true,
			"humanoid": true,
			"bones": ["Hips", "Spine", "Prop"],
			"frames": [
				{
					"positions": [0, 1, 0, 0, 0.2, 0, 1, 2, 3],
					"rotations": [0, 0.70710677, 0, 0.70710677, 0, 0, 0, 1, 0, 0, 0, 1],
					"scales": [1, 1, 1, 1, 1, 1, 1, 1, 1]
				},
				{
					"positions": [0, 1.1, 0, 0, 0.2, 0, 1, 2, 3],
					"rotations": [0, -0.70710677, 0, -0.70710677, 0, 0, 0, 1, 0, 0, 0, 1],
					"scales": [1, 1, 1, 1, 1, 1, 1, 1, 1]
				},
				{
					"positions": [0, 1.2, 0, 0, 0.2, 0, 1, 2, 3],
					"rotations": [0, 0.70710677, 0, 0.70710677, 0, 0, 0, 1, 0, 0, 0, 1],
					"scales": [1, 1, 1, 1, 1, 1, 1, 1, 1]
				}
			],
			"events": [
				{ "time": 0.0333333, "functionName": "Footstep", "stringParameter": "Left", "intParameter": 0, "floatParameter": 0 },
				{ "time": 0, "functionName": "Hit", "stringParameter": "", "intParameter": 2, "floatParameter": 0 },
				{ "time": 0.05, "functionName": "Sound", "stringParameter": null, "intParameter": 0, "floatParameter": 0.5 },
				{ "time": 0.0666666667, "functionName": "End", "stringParameter": "", "intParameter": 0, "floatParameter": 0 },
				{ "time": 0.01, "functionName": "", "stringParameter": "", "intParameter": 0, "floatParameter": 0 },
				{ "time": 0.02, "functionName": "Both", "stringParameter": "a", "intParameter": 3, "floatParameter": 0, "objectParameter": "Assets/B.wav" },
				{ "time": 0.04, "functionName": "PlaySound", "stringParameter": "", "intParameter": 0, "floatParameter": 0, "objectParameter": "Assets/Audio/Swing.wav" }
			],
			"rootMotion": {
				"translation": [0, 0, 1.5, 0, 0, 1.5, 0, 0, 1.5],
				"yaw": [0, 90, 0]
			},
			"warnings": ["1 curves that do not animate bones were not baked: 'Animator parameter 'Speed''."]
		}
		""";

	private const string Index =
		"""
		{
			"formatVersion": 1,
			"unityVersion": "6000.0.69f1",
			"warnings": [],
			"clips": [
				{
					"key": "Walk_0123abcd_7400000",
					"name": "Walk",
					"sourcePath": "Assets/Animations/Walk.fbx",
					"file": "clips/Walk_0123abcd_7400000.clip.json",
					"rigKey": "Hero_89abcdef_100100"
				}
			]
		}
		""";

	private static readonly ImportedSkeletonAssetFile HeroSkeleton = new()
	{
		Name = "Hero",
		BoneNames = ["Hips", "Spine"],
		ParentIndices = [-1, 0],
		BindPoseLocal =
		[
			new BoneTransform(new Vector3(0.0f, 1.0f, 0.0f), Quaternion.Identity, Vector3.One),
			new BoneTransform(new Vector3(0.0f, 0.2f, 0.0f), Quaternion.Identity, Vector3.One)
		],
		InverseBindMatrices = [Matrix4x4.Identity, Matrix4x4.Identity]
	};

	private static readonly Guid SkeletonId = new("6b1f3c2e-0d4a-4f5e-9a8b-7c6d5e4f3a2b");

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
	public void Convert_KeysAnimatedChannelsOnEveryFrameAndConstantChannelsOnce()
	{
		var conversion = UnityClipImporter.Convert(Parse(WalkClip), SkeletonId, skeleton: null);
		var clip = conversion.Clip;
		var hips = clip.FindBoneTrack("Hips")!;

		Assert.Multiple(() =>
		{
			Assert.That(clip.Skeleton.NodeId, Is.EqualTo(SkeletonId));
			Assert.That(clip.FramesPerSecond, Is.EqualTo(30));
			Assert.That(clip.LengthFrames, Is.EqualTo(2));
			Assert.That(clip.Loop, Is.True);
			Assert.That(clip.TransformTracks.Select(track => track.Path), Is.EqualTo(new[] { "Hips", "Spine", "Prop" }));
			Assert.That(hips.Position.Frames, Is.EqualTo(new[] { 0, 1, 2 }));
			Assert.That(hips.Position.Values[1], Is.EqualTo(new Vector3(0.0f, 1.1f, 0.0f)));

			// The sign of a quaternion does not change the rotation it stands for.
			Assert.That(hips.Rotation.Frames, Is.EqualTo(new[] { 0 }));
			Assert.That(hips.Scale.Frames, Is.EqualTo(new[] { 0 }));
			Assert.That(hips.Scale.Values[0], Is.EqualTo(Vector3.One));
		});
	}

	[Test]
	public void Convert_LeavesBonesAtTheBindPoseUntrackedAndSkipsBonesTheSkeletonLacks()
	{
		var conversion = UnityClipImporter.Convert(Parse(WalkClip), SkeletonId, HeroSkeleton);

		Assert.Multiple(() =>
		{
			Assert.That(conversion.Clip.TransformTracks.Select(track => track.Path), Is.EqualTo(new[] { "Hips" }));
			Assert.That(conversion.Skipped, Has.Some.Contains("'Prop'"));
			Assert.That(conversion.Skipped, Has.None.Contains("'Spine'"));
		});
	}

	[Test]
	public void Convert_WarnsWhenNoBoneIsInTheSkeleton()
	{
		var otherSkeleton = new ImportedSkeletonAssetFile
		{
			Name = "Wolf",
			BoneNames = ["Pelvis"],
			ParentIndices = [-1],
			BindPoseLocal = [BoneTransform.Identity],
			InverseBindMatrices = [Matrix4x4.Identity]
		};

		var conversion = UnityClipImporter.Convert(Parse(WalkClip), SkeletonId, otherSkeleton);

		Assert.That(conversion.Clip.TransformTracks, Is.Empty);
		Assert.That(conversion.Warnings, Has.Some.Contains("None of the clip's bones"));
	}

	[Test]
	public void Convert_EventsBecomeMarkersNamedAfterTheirFunction_WithTheirParametersAsPayload()
	{
		var conversion = UnityClipImporter.Convert(Parse(WalkClip), SkeletonId, HeroSkeleton);
		var markers = conversion.Clip.Markers;

		Assert.Multiple(() =>
		{
			Assert.That(markers.Select(marker => marker.Name), Is.EqualTo(new[] { "Hit", "Both", "Footstep", "PlaySound", "Sound", "End" }));
			Assert.That(markers[0].IntValue, Is.EqualTo(2));
			Assert.That(markers[1].IntValue, Is.EqualTo(3));
			Assert.That(markers[1].StringValue, Is.EqualTo("a"));
			Assert.That(markers[2].StringValue, Is.EqualTo("Left"));
			Assert.That(markers[2].Time, Is.EqualTo(0.0333333f).Within(1e-5f));
			Assert.That(markers[3].StringValue, Is.EqualTo("Assets/Audio/Swing.wav"));
			Assert.That(markers[4].FloatValue, Is.EqualTo(0.5f));
			Assert.That(markers[4].StringValue, Is.Empty);
			Assert.That(markers[5].Time, Is.EqualTo(conversion.Clip.GetDurationSeconds()));
			Assert.That(conversion.Skipped, Has.Some.Contains("calls no function"));
			Assert.That(conversion.Warnings, Has.Some.Contains("'Both' at 0.02 s sets both a string and an object parameter"));
		});
	}

	[Test]
	public void Convert_RootMotionBecomesStepCurvesThatOnlyKeyChanges()
	{
		var conversion = UnityClipImporter.Convert(Parse(WalkClip), SkeletonId, HeroSkeleton);
		var curves = conversion.Clip.Curves.ToDictionary(curve => curve.Name);

		Assert.Multiple(() =>
		{
			Assert.That(curves.Keys, Is.EquivalentTo(new[]
			{
				UnityClipImporter.RootMotionVelocityX,
				UnityClipImporter.RootMotionVelocityY,
				UnityClipImporter.RootMotionVelocityZ,
				UnityClipImporter.RootMotionYawRate
			}));
			Assert.That(curves.Values.Select(curve => curve.Interpolation), Has.All.EqualTo(CurveInterpolation.Constant));
			Assert.That(curves[UnityClipImporter.RootMotionVelocityZ].Times, Is.EqualTo(new[] { 0.0f }));
			Assert.That(curves[UnityClipImporter.RootMotionVelocityZ].Values[0], Is.EqualTo(1.5f).Within(1e-4f));
			Assert.That(curves[UnityClipImporter.RootMotionVelocityX].Values, Is.EqualTo(new[] { 0.0f }));
			Assert.That(curves[UnityClipImporter.RootMotionYawRate].Times, Is.EqualTo(new[] { 0.0f, 1.0f / 30.0f, 2.0f / 30.0f }));
			Assert.That(curves[UnityClipImporter.RootMotionYawRate].Values[1], Is.EqualTo(90.0f).Within(1e-3f));
		});
	}

	[Test]
	public void Convert_StretchesALengthBetweenFramesAndScalesMarkersAndSpeedsWithIt()
	{
		// 2.2 frames long at 30 frames per second, baked as two steps, so it plays for two frames: 10/11 of its Unity length.
		var json = WalkClip.Replace("\"length\": 0.0666666667", "\"length\": 0.0733333333");

		var conversion = UnityClipImporter.Convert(Parse(json), SkeletonId, HeroSkeleton);
		var footstep = conversion.Clip.Markers.Single(marker => marker.Name == "Footstep");
		var speed = conversion.Clip.Curves.Single(curve => curve.Name == UnityClipImporter.RootMotionVelocityZ);

		Assert.Multiple(() =>
		{
			Assert.That(conversion.Clip.GetDurationSeconds(), Is.EqualTo(2.0f / 30.0f));
			Assert.That(footstep.Time, Is.EqualTo(0.0333333f * 10.0f / 11.0f).Within(1e-5f));
			Assert.That(speed.Values[0], Is.EqualTo(1.5f * 1.1f).Within(1e-4f));
		});
	}

	[Test]
	public void Convert_KeepsTheLoopFlagAndPassesOnTheBakeWarnings()
	{
		var conversion = UnityClipImporter.Convert(Parse(WalkClip.Replace("\"loop\": true", "\"loop\": false")), SkeletonId, HeroSkeleton);

		Assert.That(conversion.Clip.Loop, Is.False);
		Assert.That(conversion.Warnings, Has.Some.StartsWith("Unity bake: ").And.Contains("Speed"));
	}

	[Test]
	public void Convert_LeavesOutRootMotionThatDoesNotMatchTheFrames()
	{
		var json = WalkClip.Replace("\"yaw\": [0, 90, 0]", "\"yaw\": [0, 90]");

		var conversion = UnityClipImporter.Convert(Parse(json), SkeletonId, HeroSkeleton);

		Assert.That(conversion.Clip.Curves, Is.Empty);
		Assert.That(conversion.Warnings, Has.Some.Contains("Root motion holds"));
	}

	[Test]
	public void Convert_RejectsFramesThatDoNotMatchTheBones()
	{
		var json = WalkClip.Replace("\"positions\": [0, 1.1, 0, 0, 0.2, 0, 1, 2, 3]", "\"positions\": [0, 1.1, 0, 0, 0.2, 0]");
		Assert.That(json, Is.Not.EqualTo(WalkClip));

		Assert.Throws<InvalidDataException>(() => UnityClipImporter.Convert(Parse(json), SkeletonId, HeroSkeleton));
	}

	[Test]
	public void Parse_RejectsAnotherFormatVersion()
	{
		Assert.Throws<InvalidDataException>(() => Parse(WalkClip.Replace("\"formatVersion\": 1", "\"formatVersion\": 2")));
	}

	[Test]
	public void AssignFileNames_PutsTheSourceFileOrTheKeyInFrontOfSharedNames()
	{
		UnityClipIndexEntry[] clips =
		[
			new() { Key = "mixamo_com_aaaaaaaa_7400000", Name = "mixamo.com", SourcePath = "Assets/Mixamo/Walk.fbx" },
			new() { Key = "mixamo_com_bbbbbbbb_7400000", Name = "mixamo.com", SourcePath = "Assets/Mixamo/Run.fbx" },
			new() { Key = "Idle_cccccccc_7400000", Name = "Idle", SourcePath = "Assets/Idle.anim" },
			new() { Key = "Attack_dddddddd_7400000", Name = "Attack", SourcePath = "Assets/Sword/Combat.fbx" },
			new() { Key = "attack_eeeeeeee_7400000", Name = "attack", SourcePath = "Assets/Axe/Combat.fbx" }
		];

		var names = UnityClipImporter.AssignFileNames(clips);

		Assert.Multiple(() =>
		{
			Assert.That(names["mixamo_com_aaaaaaaa_7400000"], Is.EqualTo("Walk mixamo.com"));
			Assert.That(names["mixamo_com_bbbbbbbb_7400000"], Is.EqualTo("Run mixamo.com"));
			Assert.That(names["Idle_cccccccc_7400000"], Is.EqualTo("Idle"));
			Assert.That(names["Attack_dddddddd_7400000"], Is.EqualTo("Attack_dddddddd_7400000"));
			Assert.That(names["attack_eeeeeeee_7400000"], Is.EqualTo("attack_eeeeeeee_7400000"));
		});
	}

	[Test]
	public void AssignFileNames_NamesEachRigsClipsApart_SoAClipBakedOntoSeveralRigsKeepsItsName()
	{
		UnityClipIndexEntry[] clips =
		[
			new() { Key = "Bite_aaaaaaaa_7400000__Wolf", SourceKey = "Bite_aaaaaaaa_7400000", Name = "Bite", SourcePath = "Assets/Wolf.fbx", RigKey = "Wolf" },
			new() { Key = "Bite_aaaaaaaa_7400000__Cow", SourceKey = "Bite_aaaaaaaa_7400000", Name = "Bite", SourcePath = "Assets/Wolf.fbx", RigKey = "Cow" },
			new() { Key = "Bite_bbbbbbbb_7400000", Name = "Bite", SourcePath = "Assets/Cow.fbx", RigKey = "Cow" }
		];

		var names = UnityClipImporter.AssignFileNames(clips);

		Assert.Multiple(() =>
		{
			Assert.That(names["Bite_aaaaaaaa_7400000__Wolf"], Is.EqualTo("Bite"));
			Assert.That(names["Bite_aaaaaaaa_7400000__Cow"], Is.EqualTo("Wolf Bite"));
			Assert.That(names["Bite_bbbbbbbb_7400000"], Is.EqualTo("Cow Bite"));
		});
	}

	[Test]
	public void AssignFileNames_ReplacesCharactersWindowsDoesNotAllow()
	{
		UnityClipIndexEntry[] clips =
		[
			new() { Key = "Arm_Bear_Idle_aaaaaaaa_7400000", Name = "Arm_Bear|Idle_1", SourcePath = "Assets/Bear.fbx" }
		];

		var names = UnityClipImporter.AssignFileNames(clips);

		Assert.That(names["Arm_Bear_Idle_aaaaaaaa_7400000"], Is.EqualTo("Arm_Bear_Idle_1"));
	}

	[Test]
	public void GetBakesOnRig_MapsEachClipKeyToTheBakeOnThatRig()
	{
		var index = new UnityClipIndexExport
		{
			Clips =
			[
				new() { Key = "Bite_aaaaaaaa_7400000__Wolf", SourceKey = "Bite_aaaaaaaa_7400000", RigKey = "Wolf" },
				new() { Key = "Bite_aaaaaaaa_7400000__Cow", SourceKey = "Bite_aaaaaaaa_7400000", RigKey = "Cow" },
				new() { Key = "Eat_cccccccc_7400000", RigKey = "Cow" }
			]
		};

		var wolf = index.GetBakesOnRig("Wolf");
		var cow = index.GetBakesOnRig("Cow");

		Assert.Multiple(() =>
		{
			Assert.That(wolf, Is.EqualTo(new Dictionary<string, string> { ["Bite_aaaaaaaa_7400000"] = "Bite_aaaaaaaa_7400000__Wolf" }));
			Assert.That(cow["Bite_aaaaaaaa_7400000"], Is.EqualTo("Bite_aaaaaaaa_7400000__Cow"));
			Assert.That(cow["Eat_cccccccc_7400000"], Is.EqualTo("Eat_cccccccc_7400000"), "an entry without a source key is a bake of its own key");
		});
	}

	[Test]
	public void ImportClip_ImportsEachRigsBakeOfOneClip()
	{
		var project = CreateProject();
		var export = WriteExport();
		var cowClip = WalkClip
			.Replace("\"key\": \"Walk_0123abcd_7400000\"", "\"key\": \"Walk_0123abcd_7400000__Cow\", \"sourceKey\": \"Walk_0123abcd_7400000\"")
			.Replace("\"rigKey\": \"Hero_89abcdef_100100\"", "\"rigKey\": \"Cow\"");
		var cowEntry =
			"""
			{ "key": "Walk_0123abcd_7400000__Cow", "sourceKey": "Walk_0123abcd_7400000", "name": "Walk", "sourcePath": "Assets/Animations/Walk.fbx",
			  "file": "clips/Walk_0123abcd_7400000__Cow.clip.json", "rigKey": "Cow" },
			""";
		File.WriteAllText(Path.Combine(export, "clips/Walk_0123abcd_7400000__Cow.clip.json"), cowClip);
		File.WriteAllText(Path.Combine(export, UnityClipIndexExport.FileName), Index.Replace("\"clips\": [", "\"clips\": [" + cowEntry));

		var hero = project.Importer.ImportClip(export, "Walk_0123abcd_7400000", Guid.Empty, "Assets/Clips/Hero");
		var cow = project.Importer.ImportClip(export, "Walk_0123abcd_7400000__Cow", SkeletonId, "Assets/Clips/Cow");

		Assert.Multiple(() =>
		{
			Assert.That(UnityClipIndexExport.TryLoad(export)!.Clips.Select(clip => clip.SourceKey), Is.All.EqualTo("Walk_0123abcd_7400000"));
			Assert.That(UnityClipExport.Parse(cowClip, "cow").SourceKey, Is.EqualTo("Walk_0123abcd_7400000"));
			Assert.That(hero.Path, Is.EqualTo("Assets/Clips/Hero/Walk.anim.json"));
			Assert.That(cow.Path, Is.EqualTo("Assets/Clips/Cow/Walk.anim.json"));
			Assert.That(cow.ClipAsset, Is.Not.EqualTo(hero.ClipAsset));
		});
	}

	[Test]
	public void ImportClip_WritesAnAuthoredClipBoundToTheSkeletonAndImportsIt()
	{
		var project = CreateProject();
		var skeleton = project.ImportSkeleton();
		var export = WriteExport();

		var result = project.Importer.ImportClip(export, "Walk_0123abcd_7400000", skeleton, "Assets/Characters/Clips");

		Assert.That(result.Path, Is.EqualTo("Assets/Characters/Clips/Walk.anim.json"));
		var authored = AuthoredAnimationClipJson.Read(project.Service.GetAbsolutePath(result.Path));
		Assert.That(project.Service.TryGetAsset(result.ClipAsset, out var entry), Is.True);
		var compiled = AnimationClipSerializer.Read(project.Service.GetAbsolutePath(entry.RelativeAssetPath));

		Assert.Multiple(() =>
		{
			Assert.That(entry.Type, Is.EqualTo(AssetType.AnimationClip));
			Assert.That(authored.Skeleton.NodeId, Is.EqualTo(skeleton));
			Assert.That(authored.TransformTracks.Select(track => track.Path), Is.EqualTo(new[] { "Hips" }));
			Assert.That(compiled.Name, Is.EqualTo("Walk"));
			Assert.That(compiled.Duration, Is.EqualTo(2.0f / 30.0f));
			Assert.That(compiled.Loop, Is.True);
			Assert.That(compiled.SourceSkeletonName, Is.EqualTo("Hero"));
			Assert.That(compiled.Curves.Select(curve => curve.Name), Has.Member(UnityClipImporter.RootMotionVelocityZ));
			Assert.That(compiled.Markers.Select(marker => marker.Name), Has.Member("Footstep"));
			Assert.That(result.Skipped, Has.Some.Contains("'Prop'"));
		});
	}

	[Test]
	public void ImportClip_GivesAClipTheSameIdOnEveryImportAndInEveryProject()
	{
		var export = WriteExport();
		var first = CreateProject();
		var second = CreateProject();

		var original = first.Importer.ImportClip(export, "Walk_0123abcd_7400000", Guid.Empty, "Assets/Clips");
		var again = first.Importer.ImportClip(export, "Walk_0123abcd_7400000", Guid.Empty, "Assets/Clips");
		var elsewhere = second.Importer.ImportClip(export, "Walk_0123abcd_7400000", Guid.Empty, "Assets/Clips");

		Assert.Multiple(() =>
		{
			Assert.That(original.ClipAsset, Is.Not.EqualTo(Guid.Empty));
			Assert.That(again.ClipAsset, Is.EqualTo(original.ClipAsset));
			Assert.That(elsewhere.ClipAsset, Is.EqualTo(original.ClipAsset));
			Assert.That(original.Warnings, Has.Some.Contains("No skeleton was given"));
		});
	}

	[Test]
	public void ImportClip_BindsToASkeletonThatIsNotImportedYetAndSaysSo()
	{
		var project = CreateProject();
		var export = WriteExport();

		var result = project.Importer.ImportClip(export, "Walk_0123abcd_7400000", SkeletonId, "Assets/Clips");
		var authored = AuthoredAnimationClipJson.Read(project.Service.GetAbsolutePath(result.Path));

		Assert.That(authored.Skeleton.NodeId, Is.EqualTo(SkeletonId));
		Assert.That(authored.TransformTracks.Select(track => track.Path), Is.EqualTo(new[] { "Hips", "Spine", "Prop" }));
		Assert.That(result.Warnings, Has.Some.Contains("not an imported skeleton yet"));
	}

	private static UnityClipExport Parse(string json)
	{
		return UnityClipExport.Parse(json, "fixture");
	}

	private string WriteExport()
	{
		var folder = CreateTemporaryFolder("wolf-unity-clip-export");
		Directory.CreateDirectory(Path.Combine(folder, "clips"));
		File.WriteAllText(Path.Combine(folder, UnityClipIndexExport.FileName), Index);
		File.WriteAllText(Path.Combine(folder, "clips/Walk_0123abcd_7400000.clip.json"), WalkClip);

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
		var modelImporter = Substitute.For<IThreeDFileImporter>();
		var pipeline = new ProjectAssetPipelineService(
			new AssetPipelineIndex(),
			metadata,
			Substitute.For<IImageLoader>(),
			new DataAssetStore(),
			new MaterialAssetStore(),
			modelImporter,
			Substitute.For<ITextureGpuCompressionService>());
		var service = new EditorProjectService(pipeline, Substitute.For<IAssetInstanceRegistry>());
		if (service.CreateProject(CreateTemporaryFolder("wolf-unity-clip-import"), "Project", out var error) == false)
		{
			throw new AssertionException(error);
		}

		return new TestProject(service, metadata, modelImporter, new UnityClipImporter(service, metadata));
	}

	private sealed record TestProject(
		EditorProjectService Service,
		AssetMetadataStore Metadata,
		IThreeDFileImporter ModelImporter,
		UnityClipImporter Importer)
	{
		/// <summary>Imports a model holding <see cref="HeroSkeleton"/> and returns the skeleton's id.</summary>
		public Guid ImportSkeleton()
		{
			var rig = new ImportedSkeleton(
				HeroSkeleton.Name,
				HeroSkeleton.BoneNames,
				HeroSkeleton.ParentIndices,
				HeroSkeleton.BindPoseLocal,
				HeroSkeleton.InverseBindMatrices);
			ModelImporter
				.Import(Arg.Is<string>(path => path.EndsWith("Hero.fbx")), Arg.Any<float>())
				.Returns(new ImportedScene("Hero", [], [], [new ImportedNode("root", Matrix4x4.Identity, [], -1)], [rig], []));

			File.WriteAllText(Service.GetAbsolutePath("Assets/Hero.fbx"), "model");
			Service.RefreshAssetSource("Assets/Hero.fbx");

			return Metadata.Load(Service.GetAbsolutePath("Assets/Hero.fbx.meta"))
				.SubAssets
				.Single(asset => asset.Type == AssetType.Skeleton)
				.NodeId;
		}
	}
}
