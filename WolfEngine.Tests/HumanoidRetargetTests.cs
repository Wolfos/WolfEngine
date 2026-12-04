using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Tests;

/// <summary>
/// Retargets between two synthetic humanoids that differ in bone names, proportions and bone orientations: the source
/// has every bone's +Y along the bone, like Unity and Blender rigs; the target has each bone twisted 90 degrees about
/// its own axis, under an FBX-style armature rotated -90 degrees about X, with an extra unmapped tail and twist bone,
/// and no bone named "Hips".
/// </summary>
[TestFixture]
public sealed class HumanoidRetargetTests
{
	private const float Tolerance = 1e-4f;

	private static readonly Guid SourceId = Guid.NewGuid();
	private static readonly Guid TargetId = Guid.NewGuid();

	/// <summary>The source's T-pose: role, bone name, parent bone name and model-space position. A character faces +Z, so its left is -X.</summary>
	private static readonly (string Role, string Name, string? Parent, Vector3 Position)[] SourceBones =
	[
		("", "Root", null, Vector3.Zero),
		("Hips", "Hips", "Root", new Vector3(0, 1.0f, 0)),
		("Spine", "Spine", "Hips", new Vector3(0, 1.1f, 0)),
		("Chest", "Chest", "Spine", new Vector3(0, 1.3f, 0)),
		("Neck", "Neck", "Chest", new Vector3(0, 1.5f, 0)),
		("Head", "Head", "Neck", new Vector3(0, 1.6f, 0)),
		("LeftUpperArm", "LeftUpperArm", "Chest", new Vector3(-0.2f, 1.45f, 0)),
		("LeftLowerArm", "LeftLowerArm", "LeftUpperArm", new Vector3(-0.5f, 1.45f, 0)),
		("LeftHand", "LeftHand", "LeftLowerArm", new Vector3(-0.75f, 1.45f, 0)),
		("RightUpperArm", "RightUpperArm", "Chest", new Vector3(0.2f, 1.45f, 0)),
		("RightLowerArm", "RightLowerArm", "RightUpperArm", new Vector3(0.5f, 1.45f, 0)),
		("RightHand", "RightHand", "RightLowerArm", new Vector3(0.75f, 1.45f, 0)),
		("LeftUpperLeg", "LeftUpperLeg", "Hips", new Vector3(-0.1f, 0.95f, 0)),
		("LeftLowerLeg", "LeftLowerLeg", "LeftUpperLeg", new Vector3(-0.1f, 0.5f, 0)),
		("LeftFoot", "LeftFoot", "LeftLowerLeg", new Vector3(-0.1f, 0.08f, 0)),
		("RightUpperLeg", "RightUpperLeg", "Hips", new Vector3(0.1f, 0.95f, 0)),
		("RightLowerLeg", "RightLowerLeg", "RightUpperLeg", new Vector3(0.1f, 0.5f, 0)),
		("RightFoot", "RightFoot", "RightLowerLeg", new Vector3(0.1f, 0.08f, 0))
	];

	/// <summary>Limbs whose world direction must survive retargeting, as (bone role, child role).</summary>
	private static readonly (HumanoidBone Bone, HumanoidBone Child)[] Limbs =
	[
		(HumanoidBone.Hips, HumanoidBone.Spine),
		(HumanoidBone.Spine, HumanoidBone.Chest),
		(HumanoidBone.Neck, HumanoidBone.Head),
		(HumanoidBone.LeftUpperArm, HumanoidBone.LeftLowerArm),
		(HumanoidBone.LeftLowerArm, HumanoidBone.LeftHand),
		(HumanoidBone.RightUpperArm, HumanoidBone.RightLowerArm),
		(HumanoidBone.LeftUpperLeg, HumanoidBone.LeftLowerLeg),
		(HumanoidBone.LeftLowerLeg, HumanoidBone.LeftFoot),
		(HumanoidBone.RightUpperLeg, HumanoidBone.RightLowerLeg)
	];

	private Skeleton _source = null!;
	private Skeleton _target = null!;

	[SetUp]
	public void SetUp()
	{
		_source = BuildSource();
		_target = BuildTarget();
	}

	[Test]
	public void RestPose_RetargetsToTheTargetsRestPose()
	{
		var retarget = HumanoidRetarget.Get(_source, _target);
		var destination = _target.CreatePose();
		Array.Fill(destination.Bones, BoneTransform.Identity);

		retarget.Apply(_source.CreatePose(), destination, retarget.CreateScratch());

		for (var i = 0; i < _target.BoneCount; i++)
		{
			AssertSameRotation(destination.Bones[i].Rotation, _target.BindPoseLocal[i].Rotation, _target.BoneNames[i]);
			Assert.That(Vector3.Distance(destination.Bones[i].Position, _target.BindPoseLocal[i].Position), Is.LessThan(Tolerance), _target.BoneNames[i]);
		}
	}

	[Test]
	public void RaisedArmAndBentKnee_PointTheTargetsLimbsTheSameWay()
	{
		var retarget = HumanoidRetarget.Get(_source, _target);
		var sourcePose = CreateSourcePose();
		var targetPose = _target.CreatePose();

		retarget.Apply(sourcePose, targetPose, retarget.CreateScratch());

		var sourceModel = ModelMatrices(_source, sourcePose);
		var targetModel = ModelMatrices(_target, targetPose);
		var sourceRest = ModelMatrices(_source, _source.CreatePose());
		var targetRest = ModelMatrices(_target, _target.CreatePose());
		foreach (var (bone, child) in Limbs)
		{
			var sourceDirection = Direction(_source, sourceModel, bone, child);
			var targetDirection = Direction(_target, targetModel, bone, child);
			Assert.That(Vector3.Dot(sourceDirection, targetDirection), Is.GreaterThan(1 - Tolerance), $"{bone} -> {child}");
		}

		// The whole orientation carries over, twist included, as a rotation away from each rig's rest pose.
		for (var role = 0; role < HumanoidBones.Count; role++)
		{
			var sourceBone = _source.Humanoid!.GetBoneIndex((HumanoidBone)role);
			var targetBone = _target.Humanoid!.GetBoneIndex((HumanoidBone)role);
			if (sourceBone < 0 || targetBone < 0)
			{
				continue;
			}

			var sourceDelta = Rotation(sourceModel[sourceBone]) * Quaternion.Conjugate(Rotation(sourceRest[sourceBone]));
			var targetDelta = Rotation(targetModel[targetBone]) * Quaternion.Conjugate(Rotation(targetRest[targetBone]));
			AssertSameRotation(targetDelta, sourceDelta, ((HumanoidBone)role).ToString());
		}

		Assert.That(Vector3.Dot(Direction(_target, targetModel, HumanoidBone.LeftUpperArm, HumanoidBone.LeftLowerArm), Vector3.UnitY), Is.GreaterThan(0.9f), "the arm is raised");
	}

	[Test]
	public void HipsDisplacement_IsScaledByTheHipsHeightRatio()
	{
		var retarget = HumanoidRetarget.Get(_source, _target);
		var sourcePose = CreateSourcePose();
		var targetPose = _target.CreatePose();

		retarget.Apply(sourcePose, targetPose, retarget.CreateScratch());

		Assert.That(retarget.RootMotionScale, Is.EqualTo(1.7f).Within(Tolerance));
		var sourceHips = _source.Humanoid!.GetBoneIndex(HumanoidBone.Hips);
		var targetHips = _target.Humanoid!.GetBoneIndex(HumanoidBone.Hips);
		var sourceOffset = ModelMatrices(_source, sourcePose)[sourceHips].Translation - ModelMatrices(_source, _source.CreatePose())[sourceHips].Translation;
		var targetOffset = ModelMatrices(_target, targetPose)[targetHips].Translation - ModelMatrices(_target, _target.CreatePose())[targetHips].Translation;
		Assert.That(Vector3.Distance(targetOffset, sourceOffset * 1.7f), Is.LessThan(Tolerance));
	}

	[Test]
	public void UnmappedTargetBones_KeepTheirRestPose()
	{
		var retarget = HumanoidRetarget.Get(_source, _target);
		var targetPose = _target.CreatePose();
		Array.Fill(targetPose.Bones, BoneTransform.Identity);

		retarget.Apply(CreateSourcePose(), targetPose, retarget.CreateScratch());

		foreach (var name in new[] { "Armature", "tail_01", "upperarm_twist_l" })
		{
			Assert.That(_target.TryGetBoneIndex(name, out var bone), Is.True);
			Assert.That(targetPose.Bones[bone], Is.EqualTo(_target.BindPoseLocal[bone]), name);
		}
	}

	[Test]
	public void TargetBoundInAnAPoseAndACrouch_RetargetsFromItsTPoseReference()
	{
		// Like a werewolf's digitigrade leg, the left leg has an unmapped ankle between the lower leg and the foot.
		var tPosed = BuildTarget(withAnkle: true);
		var reference = tPosed.BindPoseLocal;
		var bind = CrouchedAPose(tPosed);
		var posed = new Skeleton(
			"Werewolf",
			tPosed.BoneNames,
			tPosed.ParentIndices,
			bind,
			tPosed.InverseBindMatrices,
			tPosed.Humanoid!.BoneIndices.ToArray(),
			reference);
		var unreferenced = new Skeleton(
			"Werewolf without reference",
			tPosed.BoneNames,
			tPosed.ParentIndices,
			bind,
			tPosed.InverseBindMatrices,
			tPosed.Humanoid.BoneIndices.ToArray());
		var retarget = HumanoidRetarget.Get(_source, posed);
		var targetReference = ModelMatrices(posed, PoseOf(posed, reference));

		// The source's T-pose stands the target up in its own T-pose, not its bind pose.
		var rest = posed.CreatePose();
		retarget.Apply(_source.CreatePose(), rest, retarget.CreateScratch());
		var restModel = ModelMatrices(posed, rest);
		for (var role = 0; role < HumanoidBones.Count; role++)
		{
			var bone = posed.Humanoid!.GetBoneIndex((HumanoidBone)role);
			if (bone < 0)
			{
				continue;
			}

			AssertSameRotation(Rotation(restModel[bone]), Rotation(targetReference[bone]), ((HumanoidBone)role).ToString());
			Assert.That(Vector3.Distance(restModel[bone].Translation, targetReference[bone].Translation), Is.LessThan(Tolerance), ((HumanoidBone)role).ToString());
		}

		var hips = posed.Humanoid!.GetBoneIndex(HumanoidBone.Hips);
		Assert.That(Vector3.Distance(restModel[hips].Translation, targetReference[hips].Translation), Is.LessThan(Tolerance), "the hips stand at T-pose height");
		Assert.That(Vector3.Dot(Direction(posed, restModel, HumanoidBone.LeftUpperArm, HumanoidBone.LeftLowerArm), -Vector3.UnitX), Is.GreaterThan(1 - Tolerance), "the arm is level");
		Assert.That(retarget.RootMotionScale, Is.EqualTo(1.7f).Within(Tolerance), "measured from the T-pose");

		// Posed limbs point the way the source's do.
		var sourcePose = CreateSourcePose();
		var targetPose = posed.CreatePose();
		retarget.Apply(sourcePose, targetPose, retarget.CreateScratch());
		var sourceModel = ModelMatrices(_source, sourcePose);
		var targetModel = ModelMatrices(posed, targetPose);
		foreach (var (bone, child) in Limbs)
		{
			var sourceDirection = Direction(_source, sourceModel, bone, child);
			var targetDirection = Direction(posed, targetModel, bone, child);
			Assert.That(Vector3.Dot(sourceDirection, targetDirection), Is.GreaterThan(1 - Tolerance), $"{bone} -> {child}");
		}

		// Measured from the bind pose instead, the A-pose and the crouch carry through.
		var fromBind = HumanoidRetarget.Get(_source, unreferenced);
		var wrong = unreferenced.CreatePose();
		fromBind.Apply(_source.CreatePose(), wrong, fromBind.CreateScratch());
		var wrongModel = ModelMatrices(unreferenced, wrong);
		Assert.That(Vector3.Dot(Direction(unreferenced, wrongModel, HumanoidBone.LeftUpperArm, HumanoidBone.LeftLowerArm), -Vector3.UnitX), Is.LessThan(0.7f), "the arm hangs");
	}

	[Test]
	public void Retarget_IsBuiltOncePerPairOfSkeletons()
	{
		Assert.That(HumanoidRetarget.Get(_source, _target), Is.SameAs(HumanoidRetarget.Get(_source, _target)));
		Assert.That(HumanoidRetarget.Get(_target, _source), Is.Not.SameAs(HumanoidRetarget.Get(_source, _target)));
	}

	[Test]
	public void Graph_PlaysTheSourceClipSetOnTheTarget_PassingCurvesAndMarkersThrough()
	{
		var clip = new AnimationNode { Kind = AnimationNodeKind.Clip, ClipSlot = "Pose", Loop = true };
		var program = Compile(_target, Graph(clip), CreatePoseClip());

		Assert.That(program.Retarget, Is.Not.Null);
		Assert.That(program.EvaluationSkeleton, Is.SameAs(_source));
		Assert.That(program.Skeleton, Is.SameAs(_target));
		Assert.That(program.RootMotionScale, Is.EqualTo(1.7f).Within(Tolerance));

		var instance = program.CreateInstance();
		instance.Evaluate(0.1f);

		var expected = _target.CreatePose();
		program.Retarget!.Apply(CreateSourcePose(), expected, program.Retarget.CreateScratch());
		Assert.That(instance.Output.BoneCount, Is.EqualTo(_target.BoneCount));
		for (var i = 0; i < _target.BoneCount; i++)
		{
			AssertSameRotation(instance.Output.Bones[i].Rotation, expected.Bones[i].Rotation, _target.BoneNames[i]);
			Assert.That(Vector3.Distance(instance.Output.Bones[i].Position, expected.Bones[i].Position), Is.LessThan(Tolerance), _target.BoneNames[i]);
		}

		Assert.That(instance.GetCurve(program.GetCurve("RootMotion.VelocityZ")), Is.EqualTo(1.25f).Within(Tolerance), "curves are in the source's units");
		Assert.That(instance.Markers.Select(marker => marker.Name), Is.EqualTo(new[] { "Step" }));
	}

	[Test]
	public void Graph_ScalesRootMotionByTheRetarget()
	{
		var clip = new AnimationNode { Kind = AnimationNodeKind.Clip, ClipSlot = "Pose", Loop = true };
		var retargeted = Compile(_target, Graph(clip), CreatePoseClip()).CreateInstance();
		var own = Compile(_source, Graph(clip), CreatePoseClip()).CreateInstance();

		retargeted.Evaluate(0.1f);
		own.Evaluate(0.1f);

		Assert.That(own.RootMotion.Translation.Z, Is.EqualTo(1.25f * 0.1f).Within(Tolerance), "in the source's units");
		Assert.That(retargeted.RootMotion.Translation.Z, Is.EqualTo(1.25f * 0.1f * 1.7f).Within(Tolerance), "scaled to the target");
	}

	[Test]
	public void Graph_OnTheClipSetsOwnSkeleton_TakesNoRetargetPath()
	{
		var clip = new AnimationNode { Kind = AnimationNodeKind.Clip, ClipSlot = "Pose", Loop = true };
		var program = Compile(_source, Graph(clip), CreatePoseClip());

		Assert.That(program.Retarget, Is.Null);
		Assert.That(program.EvaluationSkeleton, Is.SameAs(_source));
		Assert.That(program.RootMotionScale, Is.EqualTo(1));

		var instance = program.CreateInstance();
		instance.Evaluate(0.1f);
		var expected = CreateSourcePose();
		for (var i = 0; i < _source.BoneCount; i++)
		{
			AssertSameRotation(instance.Output.Bones[i].Rotation, expected.Bones[i].Rotation, _source.BoneNames[i]);
			Assert.That(instance.Output.Bones[i].Position, Is.EqualTo(expected.Bones[i].Position), _source.BoneNames[i]);
		}
	}

	[Test]
	public void Graph_RefusesAnotherSkeletonWithoutAHumanoidDescription()
	{
		var plain = new Skeleton(
			"Wolf",
			_source.BoneNames,
			_source.ParentIndices,
			_source.BindPoseLocal,
			_source.InverseBindMatrices);
		var clip = new AnimationNode { Kind = AnimationNodeKind.Clip, ClipSlot = "Pose", Loop = true };

		var exception = Assert.Throws<InvalidOperationException>(() => Compile(plain, Graph(clip), CreatePoseClip()));

		Assert.That(exception!.Message, Does.Contain("humanoid").And.Contain("'Wolf' has none"));
	}

	[Test]
	public void Mask_ForEitherSkeleton_ResolvesOnTheTarget()
	{
		var sourceMask = new BoneMask
		{
			Skeleton = new AssetRef<Skeleton> { NodeId = SourceId },
			Bones = [new BoneMaskEntry { Bone = "LeftUpperArm", IncludeChildren = true }]
		};
		var targetMask = new BoneMask
		{
			Skeleton = new AssetRef<Skeleton> { NodeId = TargetId },
			Bones =
			[
				new BoneMaskEntry { Bone = "upperarm_l", IncludeChildren = false },
				new BoneMaskEntry { Bone = "lowerarm_l", IncludeChildren = false },
				new BoneMaskEntry { Bone = "hand_l", IncludeChildren = false },
				new BoneMaskEntry { Bone = "upperarm_twist_l", IncludeChildren = false }
			]
		};

		var fromSource = EvaluateMasked(sourceMask);
		var fromTarget = EvaluateMasked(targetMask);

		Assert.That(_target.TryGetBoneIndex("upperarm_l", out var arm), Is.True);
		Assert.That(_target.TryGetBoneIndex("thigh_l", out var leg), Is.True);
		Assert.That(Quaternion.Dot(fromSource.Bones[arm].Rotation, _target.BindPoseLocal[arm].Rotation), Is.LessThan(0.99f), "the arm plays");
		AssertSameRotation(fromSource.Bones[leg].Rotation, _target.BindPoseLocal[leg].Rotation, "the leg stays at rest");
		for (var i = 0; i < _target.BoneCount; i++)
		{
			AssertSameRotation(fromTarget.Bones[i].Rotation, fromSource.Bones[i].Rotation, _target.BoneNames[i]);
		}
	}

	[Test]
	public void Mask_ForANonHumanoidSkeleton_IsRefused()
	{
		var plain = new Skeleton("Prop", ["Root"], [-1], [BoneTransform.Identity], [Matrix4x4.Identity]);
		var plainId = Guid.NewGuid();
		var mask = new BoneMask
		{
			Skeleton = new AssetRef<Skeleton> { NodeId = plainId },
			Bones = [new BoneMaskEntry { Bone = "Root" }]
		};

		var exception = Assert.Throws<InvalidOperationException>(() => CompileMasked(mask, (plainId, plain)));

		Assert.That(exception!.Message, Does.Contain("targets another skeleton").And.Contain("humanoid"));
	}

	[Test]
	public void RetargetedEvaluation_DoesNotAllocate()
	{
		var clip = new AnimationNode { Kind = AnimationNodeKind.Clip, ClipSlot = "Pose", Loop = true };
		var instance = Compile(_target, Graph(clip), CreatePoseClip(moving: true)).CreateInstance();
		instance.Evaluate(0.01f);

		var before = GC.GetAllocatedBytesForCurrentThread();
		for (var i = 0; i < 100; i++)
		{
			instance.Evaluate(0.01f);
		}

		Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
	}

	[Test]
	public void Build_ReportsMissingRolesUnknownBonesAndBrokenNesting()
	{
		var names = _source.BoneNames;
		var parents = _source.ParentIndices;
		var complete = Roles(SourceBones);

		Assert.That(HumanoidRig.Build(names, parents, complete).IsValid, Is.True);

		var missing = new Dictionary<string, string>(complete);
		missing.Remove("LeftFoot");
		Assert.That(HumanoidRig.Build(names, parents, missing).Errors.Single(), Does.Contain("LeftFoot"));

		var unknown = new Dictionary<string, string>(complete) { ["Neck"] = "Collar" };
		Assert.That(HumanoidRig.Build(names, parents, unknown).Errors.Single(), Does.Contain("'Collar'"));

		var swapped = new Dictionary<string, string>(complete)
		{
			["LeftUpperArm"] = "LeftLowerArm",
			["LeftLowerArm"] = "LeftUpperArm"
		};
		Assert.That(HumanoidRig.Build(names, parents, swapped).Errors, Has.Some.Contains("is not below"));

		var extra = new Dictionary<string, string>(complete) { ["Tail"] = "Root" };
		var withExtra = HumanoidRig.Build(names, parents, extra);
		Assert.That(withExtra.IsValid, Is.True);
		Assert.That(withExtra.Warnings.Single(), Does.Contain("'Tail'"));
	}

	[Test]
	public void RoleNames_ParseAsUnityWritesThem()
	{
		Assert.That(HumanoidBones.TryParse("LeftThumbProximal", out var compact), Is.True);
		Assert.That(compact, Is.EqualTo(HumanoidBone.LeftThumbProximal));
		Assert.That(HumanoidBones.TryParse("Left Thumb Proximal", out var spaced), Is.True);
		Assert.That(spaced, Is.EqualTo(HumanoidBone.LeftThumbProximal));
		Assert.That(HumanoidBones.TryParse("UpperChest", out var upperChest), Is.True);
		Assert.That((int)upperChest, Is.EqualTo(54));
		Assert.That(HumanoidBones.TryParse("7", out _), Is.False);
		Assert.That(HumanoidBones.TryParse("Hips,Spine", out _), Is.False);
		Assert.That(HumanoidBones.TryParse("LastBone", out _), Is.False);
	}

	[Test]
	public void SkeletonArtifact_RoundTripsItsHumanoidRig()
	{
		var path = Path.Combine(Path.GetTempPath(), $"humanoid-{Guid.NewGuid():N}.skel.bin");
		try
		{
			var indices = _source.Humanoid!.BoneIndices.ToArray();
			SkeletonSerializer.Write(path, new ImportedSkeletonAssetFile
			{
				Name = _source.Name,
				BoneNames = _source.BoneNames,
				ParentIndices = _source.ParentIndices,
				BindPoseLocal = _source.BindPoseLocal,
				InverseBindMatrices = _source.InverseBindMatrices,
				HumanoidBoneIndices = indices
			});

			var read = SkeletonSerializer.Read(path);

			Assert.That(read.Version, Is.EqualTo(3));
			Assert.That(read.HumanoidBoneIndices, Is.EqualTo(indices));
			Assert.That(read.HumanoidReferencePose, Is.Empty);
			Assert.That(read.ToSkeleton().Humanoid!.GetBoneIndex(HumanoidBone.LeftHand), Is.EqualTo(Array.IndexOf(_source.BoneNames, "LeftHand")));
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Test]
	public void SkeletonArtifact_RoundTripsItsReferencePose()
	{
		var path = Path.Combine(Path.GetTempPath(), $"humanoid-{Guid.NewGuid():N}.skel.bin");
		try
		{
			var reference = _target.BindPoseLocal;
			SkeletonSerializer.Write(path, new ImportedSkeletonAssetFile
			{
				Name = _target.Name,
				BoneNames = _target.BoneNames,
				ParentIndices = _target.ParentIndices,
				BindPoseLocal = CrouchedAPose(_target),
				InverseBindMatrices = _target.InverseBindMatrices,
				HumanoidBoneIndices = _target.Humanoid!.BoneIndices.ToArray(),
				HumanoidReferencePose = reference
			});

			var skeleton = SkeletonSerializer.Read(path).ToSkeleton();

			Assert.That(skeleton.Humanoid!.ReferencePoseLocal, Is.EqualTo(reference));
		}
		finally
		{
			File.Delete(path);
		}
	}

	[Test]
	public void SkeletonArtifact_OfVersionOne_ReadsAsNotHumanoid()
	{
		using var stream = new MemoryStream();
		using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
		{
			writer.Write("WESK"u8);
			writer.Write(1);
			writer.Write("Old");
			AssetBinaryPrimitives.WriteStringArray(writer, ["Root"]);
			AssetBinaryPrimitives.WriteInt32Array(writer, [-1]);
			SkeletonSerializer.WriteBoneTransformArray(writer, [BoneTransform.Identity]);
			AssetBinaryPrimitives.WriteMatrix4x4Array(writer, [Matrix4x4.Identity]);
		}

		stream.Position = 0;
		var read = SkeletonSerializer.Read(stream);

		Assert.That(read.HumanoidBoneIndices, Is.Empty);
		Assert.That(read.ToSkeleton().Humanoid, Is.Null);
	}

	[Test]
	public void Skeleton_RefusesAnInvalidHumanoidRig()
	{
		var indices = _source.Humanoid!.BoneIndices.ToArray();
		indices[(int)HumanoidBone.Head] = -1;

		Assert.Throws<ArgumentException>(() => new Skeleton(
			"Broken",
			_source.BoneNames,
			_source.ParentIndices,
			_source.BindPoseLocal,
			_source.InverseBindMatrices,
			indices));
	}

	private Pose EvaluateMasked(BoneMask mask)
	{
		var instance = CompileMasked(mask).CreateInstance();
		instance.Evaluate(0.1f);

		return instance.Output;
	}

	private CompiledAnimationGraph CompileMasked(BoneMask mask, params (Guid Id, object Asset)[] extra)
	{
		var rest = new AnimationNode { Kind = AnimationNodeKind.BindPose };
		var clip = new AnimationNode { Kind = AnimationNodeKind.Clip, ClipSlot = "Pose", Loop = true };
		var maskId = Guid.NewGuid();
		var masked = new AnimationNode
		{
			Kind = AnimationNodeKind.MaskedBlend,
			Name = "Upper body",
			Inputs = [rest.Id, clip.Id],
			Value = 1,
			Mask = new AssetRef<BoneMask> { NodeId = maskId }
		};

		return Compile(_target, Graph(masked, rest, clip), CreatePoseClip(), [(maskId, mask), .. extra]);
	}

	private CompiledAnimationGraph Compile(
		Skeleton animatorSkeleton,
		AnimationGraph graph,
		AnimationClip clip,
		(Guid Id, object Asset)[]? extra = null)
	{
		var clipId = Guid.NewGuid();
		var assets = new Dictionary<Guid, object>
		{
			[SourceId] = _source,
			[TargetId] = _target,
			[clipId] = clip
		};
		foreach (var (id, asset) in extra ?? [])
		{
			assets[id] = asset;
		}

		var set = new AnimationSet
		{
			Skeleton = new AssetRef<Skeleton> { NodeId = SourceId }
		};
		set.Clips["Pose"] = new AnimationSetEntry
		{
			Clip = new AssetRef<AnimationClip> { NodeId = clipId }
		};

		return AnimationGraphCompiler.Compile(graph, animatorSkeleton, set, (id, _) => assets.GetValueOrDefault(id));
	}

	private static AnimationGraph Graph(AnimationNode result, params AnimationNode[] nodes)
	{
		var output = new AnimationNode { Kind = AnimationNodeKind.Output, Inputs = [result.Id] };

		return new AnimationGraph
		{
			Nodes = [.. nodes, result, output],
			Output = output.Id
		};
	}

	/// <summary>A clip of the source skeleton holding <see cref="CreateSourcePose"/>, with a root-motion curve and a marker.</summary>
	private AnimationClip CreatePoseClip(bool moving = false)
	{
		var pose = CreateSourcePose();
		var rest = _source.CreatePose();
		var tracks = new TransformTrack[_source.BoneCount];
		for (var i = 0; i < tracks.Length; i++)
		{
			var start = moving ? rest.Bones[i] : pose.Bones[i];
			tracks[i] = new TransformTrack(
				AnimationBinding.ForBone(_source.BoneNames[i]),
				new Vector3Curve([0, 1], [start.Position, pose.Bones[i].Position]),
				new QuaternionCurve([0, 1], [start.Rotation, pose.Bones[i].Rotation]),
				new Vector3Curve([0, 1], [Vector3.One, Vector3.One]));
		}

		return new AnimationClip(
			"Pose",
			1,
			30,
			true,
			tracks,
			[],
			_source.Name,
			_source.BindPoseLocal,
			[new AnimationCurve { Name = "RootMotion.VelocityZ", Times = [0, 1], Values = [1.25f, 1.25f] }],
			[new AnimationMarker { Name = "Step", Time = 0.05f }]);
	}

	/// <summary>
	/// The source with its hips turned, lowered and shifted, its spine bent, its left arm raised and bent at the elbow,
	/// its left leg swung forward with the knee bent, and its head turned. Bends are model-space rotations that also
	/// carry every bone below.
	/// </summary>
	private Pose CreateSourcePose()
	{
		var bends = new Dictionary<string, Quaternion>
		{
			["Hips"] = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Radians(10)),
			["Spine"] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(20)),
			["LeftUpperArm"] = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(-75)),
			["LeftLowerArm"] = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Radians(45)),
			["LeftUpperLeg"] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(-30)),
			["LeftLowerLeg"] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(60)),
			["Head"] = Quaternion.CreateFromAxisAngle(Vector3.UnitY, Radians(15))
		};

		var restModel = new Quaternion[_source.BoneCount];
		var deltas = new Quaternion[_source.BoneCount];
		var model = new Quaternion[_source.BoneCount];
		var pose = _source.CreatePose();
		for (var i = 0; i < _source.BoneCount; i++)
		{
			var parent = _source.ParentIndices[i];
			var parentRest = parent >= 0 ? restModel[parent] : Quaternion.Identity;
			var parentDelta = parent >= 0 ? deltas[parent] : Quaternion.Identity;
			var parentModel = parent >= 0 ? model[parent] : Quaternion.Identity;
			restModel[i] = parentRest * _source.BindPoseLocal[i].Rotation;
			deltas[i] = bends.GetValueOrDefault(_source.BoneNames[i], Quaternion.Identity) * parentDelta;
			model[i] = deltas[i] * restModel[i];
			pose.Bones[i].Rotation = Quaternion.Normalize(Quaternion.Conjugate(parentModel) * model[i]);
		}

		_source.TryGetBoneIndex("Hips", out var hips);
		pose.Bones[hips].Position += new Vector3(0.02f, -0.1f, 0.05f);

		return pose;
	}

	/// <summary>
	/// The target's bind pose as a model bound in an A-pose and saved mid-crouch has it: upper arms 50 degrees below level,
	/// hips 0.4 lower and tipped forward, thighs swung forward, knees and any ankle bent. Bends are model-space rotations.
	/// </summary>
	private static BoneTransform[] CrouchedAPose(Skeleton skeleton)
	{
		var bends = new Dictionary<string, Quaternion>
		{
			["pelvis"] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(25)),
			["upperarm_l"] = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(50)),
			["upperarm_r"] = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, Radians(-50)),
			["thigh_l"] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(-70)),
			["thigh_r"] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(-70)),
			["calf_l"] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(90)),
			["calf_r"] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(90)),
			["ankle_l"] = Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(-40))
		};

		var pose = (BoneTransform[])skeleton.BindPoseLocal.Clone();
		var model = ModelRotationsOf(skeleton.ParentIndices, pose);
		var bent = new Quaternion[pose.Length];
		for (var i = 0; i < pose.Length; i++)
		{
			var parent = skeleton.ParentIndices[i];
			var parentBent = parent >= 0 ? bent[parent] : Quaternion.Identity;
			var bend = bends.GetValueOrDefault(skeleton.BoneNames[i], Quaternion.Identity);

			// A bend turns this bone and, through it, everything below; children keep their local rotations.
			var parentDelta = parent >= 0 ? bent[parent] * Quaternion.Conjugate(model[parent]) : Quaternion.Identity;
			bent[i] = bend * parentDelta * model[i];
			pose[i].Rotation = Quaternion.Normalize(Quaternion.Conjugate(parentBent) * bent[i]);
		}

		skeleton.TryGetBoneIndex("pelvis", out var hips);
		pose[hips].Position -= Vector3.Transform(new Vector3(0, 0.4f, 0), Quaternion.Conjugate(model[skeleton.ParentIndices[hips]]));

		return pose;
	}

	private static Quaternion[] ModelRotationsOf(int[] parents, BoneTransform[] pose)
	{
		var model = new Quaternion[pose.Length];
		for (var i = 0; i < pose.Length; i++)
		{
			model[i] = parents[i] >= 0 ? model[parents[i]] * pose[i].Rotation : pose[i].Rotation;
		}

		return model;
	}

	private static Pose PoseOf(Skeleton skeleton, BoneTransform[] bones)
	{
		var pose = skeleton.CreatePose();
		Array.Copy(bones, pose.Bones, bones.Length);

		return pose;
	}

	private static Skeleton BuildSource()
	{
		return Build("Human", SourceBones, (_, axis) => FromTo(Vector3.UnitY, axis));
	}

	/// <summary>
	/// Another humanoid: legs 1.7 times as long, a torso 1.2 times as tall and shoulders 1.4 times as wide, every bone
	/// twisted 90 degrees about its own axis, under an armature rotated -90 degrees about X, with a tail and an arm
	/// twist bone no role maps, and bone names that share nothing with the source's.
	/// </summary>
	/// <param name="withAnkle">Adds an unmapped ankle bone between the left lower leg and the left foot.</param>
	private static Skeleton BuildTarget(bool withAnkle = false)
	{
		var names = new Dictionary<string, string>
		{
			["Root"] = "Armature",
			["Hips"] = "pelvis",
			["Spine"] = "spine_01",
			["Chest"] = "spine_02",
			["Neck"] = "neck_01",
			["Head"] = "head",
			["LeftUpperArm"] = "upperarm_l",
			["LeftLowerArm"] = "lowerarm_l",
			["LeftHand"] = "hand_l",
			["RightUpperArm"] = "upperarm_r",
			["RightLowerArm"] = "lowerarm_r",
			["RightHand"] = "hand_r",
			["LeftUpperLeg"] = "thigh_l",
			["LeftLowerLeg"] = "calf_l",
			["LeftFoot"] = "foot_l",
			["RightUpperLeg"] = "thigh_r",
			["RightLowerLeg"] = "calf_r",
			["RightFoot"] = "foot_r"
		};

		var bones = SourceBones
			.Select(bone => (
				bone.Role,
				names[bone.Name],
				bone.Parent is null ? null : names[bone.Parent],
				Reshape(bone.Position)))
			.ToList();

		// Unmapped extras: a tail behind the hips and a twist bone halfway along the upper arm.
		bones.Insert(2, ("", "tail_01", "pelvis", Reshape(new Vector3(0, 1.0f, -0.15f))));
		bones.Add(("", "upperarm_twist_l", "upperarm_l", Reshape(new Vector3(-0.35f, 1.45f, 0))));
		if (withAnkle)
		{
			var foot = bones.FindIndex(bone => bone.Item2 == "foot_l");
			bones.Insert(foot, ("", "ankle_l", "calf_l", Reshape(new Vector3(-0.1f, 0.25f, 0))));
			bones[foot + 1] = (bones[foot + 1].Item1, "foot_l", "ankle_l", bones[foot + 1].Item4);
		}

		return Build("Ogre", bones.ToArray(), (name, axis) => name == "Armature"
			? Quaternion.CreateFromAxisAngle(Vector3.UnitX, Radians(-90))
			: Quaternion.CreateFromAxisAngle(axis, Radians(90)) * FromTo(Vector3.UnitY, axis));
	}

	private static Vector3 Reshape(Vector3 position)
	{
		var y = position.Y <= 1.0f ? position.Y * 1.7f : 1.7f + (position.Y - 1.0f) * 1.2f;

		return new Vector3(position.X * 1.4f, y, position.Z);
	}

	/// <summary>
	/// Builds a skeleton from model-space rest positions. <paramref name="orientation"/> gives each bone's model-space
	/// rest rotation from its name and its axis: the direction toward its first child, or away from its parent for a
	/// bone without children.
	/// </summary>
	private static Skeleton Build(
		string name,
		(string Role, string Name, string? Parent, Vector3 Position)[] bones,
		Func<string, Vector3, Quaternion> orientation)
	{
		var names = bones.Select(bone => bone.Name).ToArray();
		var parents = bones.Select(bone => bone.Parent is null ? -1 : Array.IndexOf(names, bone.Parent)).ToArray();
		var modelRotations = new Quaternion[bones.Length];
		for (var i = 0; i < bones.Length; i++)
		{
			var child = Array.IndexOf(parents, i);
			var axis = child >= 0
				? Vector3.Normalize(bones[child].Position - bones[i].Position)
				: parents[i] >= 0
					? Vector3.Normalize(bones[i].Position - bones[parents[i]].Position)
					: Vector3.UnitY;
			modelRotations[i] = Quaternion.Normalize(orientation(bones[i].Name, axis));
		}

		var local = new BoneTransform[bones.Length];
		var inverseBind = new Matrix4x4[bones.Length];
		var model = new Matrix4x4[bones.Length];
		for (var i = 0; i < bones.Length; i++)
		{
			var parent = parents[i];
			var parentRotation = parent >= 0 ? modelRotations[parent] : Quaternion.Identity;
			var parentPosition = parent >= 0 ? bones[parent].Position : Vector3.Zero;
			local[i] = new BoneTransform(
				Vector3.Transform(bones[i].Position - parentPosition, Quaternion.Conjugate(parentRotation)),
				Quaternion.Normalize(Quaternion.Conjugate(parentRotation) * modelRotations[i]),
				Vector3.One);
			model[i] = parent >= 0 ? local[i].ToMatrix() * model[parent] : local[i].ToMatrix();
			Matrix4x4.Invert(model[i], out inverseBind[i]);
		}

		var roles = Roles(bones);
		var humanoid = HumanoidRig.Build(names, parents, roles);
		Assert.That(humanoid.Errors, Is.Empty);

		return new Skeleton(name, names, parents, local, inverseBind, humanoid.BoneIndices);
	}

	private static Dictionary<string, string> Roles((string Role, string Name, string? Parent, Vector3 Position)[] bones)
	{
		return bones
			.Where(bone => bone.Role.Length > 0)
			.ToDictionary(bone => bone.Role, bone => bone.Name);
	}

	private static Matrix4x4[] ModelMatrices(Skeleton skeleton, Pose pose)
	{
		var palette = new Matrix4x4[skeleton.BoneCount];
		pose.ComputeSkinningMatrices(skeleton, palette);

		return Enumerable.Range(0, skeleton.BoneCount)
			.Select(pose.GetModelSpaceMatrix)
			.ToArray();
	}

	private static Vector3 Direction(Skeleton skeleton, Matrix4x4[] model, HumanoidBone bone, HumanoidBone child)
	{
		var from = model[skeleton.Humanoid!.GetBoneIndex(bone)].Translation;
		var to = model[skeleton.Humanoid!.GetBoneIndex(child)].Translation;

		return Vector3.Normalize(to - from);
	}

	private static Quaternion Rotation(Matrix4x4 matrix)
	{
		return Quaternion.Normalize(Quaternion.CreateFromRotationMatrix(matrix));
	}

	private static Quaternion FromTo(Vector3 from, Vector3 to)
	{
		var dot = Vector3.Dot(from, to);
		if (dot > 1 - 1e-6f)
		{
			return Quaternion.Identity;
		}

		if (dot < -1 + 1e-6f)
		{
			return Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI);
		}

		return Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(from, to)), MathF.Acos(dot));
	}

	private static float Radians(float degrees)
	{
		return degrees * MathF.PI / 180;
	}

	private static void AssertSameRotation(Quaternion actual, Quaternion expected, string message)
	{
		Assert.That(MathF.Abs(Quaternion.Dot(Quaternion.Normalize(actual), Quaternion.Normalize(expected))), Is.GreaterThan(1 - Tolerance), message);
	}
}
