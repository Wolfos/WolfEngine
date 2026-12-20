using System.Numerics;
using ImGuiNET;
using NSubstitute;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class AnimationClipEditingTests
{
	private static readonly BoneTransform Bent =
		new(new Vector3(0.0f, 1.0f, 0.0f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.5f), Vector3.One);

	private string _root = string.Empty;
	private Skeleton _skeleton = null!;
	private AssetDatabaseEntry _skeletonAsset = null!;
	private AssetDatabaseEntry _modelAsset = null!;
	private AssetDatabaseEntry _clipAsset = null!;
	private AssetDatabaseEntry _importedClipAsset = null!;
	private AnimationClip _importedClip = null!;
	private IEditorProjectService _project = null!;
	private AnimationClipEditorSession _session = null!;

	[SetUp]
	public void SetUp()
	{
		_root = Path.Combine(Path.GetTempPath(), $"wolf-clip-editing-{Guid.NewGuid():N}");
		Directory.CreateDirectory(Path.Combine(_root, "Assets"));

		_skeleton = new Skeleton(
			"rig",
			["root", "arm"],
			[-1, 0],
			[BoneTransform.Identity, new BoneTransform(new Vector3(1.0f, 0.0f, 0.0f), Quaternion.Identity, Vector3.One)],
			[Matrix4x4.Identity, Matrix4x4.Identity]);

		var rigSource = Guid.NewGuid();
		_skeletonAsset = Asset(AssetType.Skeleton, rigSource, "rig", "Assets/Rig.fbx");
		_modelAsset = Asset(AssetType.Model3D, rigSource, "Rig.fbx", "Assets/Rig.fbx");
		_clipAsset = Asset(AssetType.AnimationClip, Guid.NewGuid(), "Swing.anim.json", "Assets/Swing.anim.json");
		_importedClipAsset = Asset(AssetType.AnimationClip, rigSource, "Take", "Assets/Rig.fbx");
		_importedClip = new AnimationClip("Take", 1.0f, 30.0f, true, [], [], "rig", []);

		new AssetMetadataStore().Save(Path.Combine(_root, "Assets/Rig.fbx.meta"), new AssetSourceMetaFile
		{
			SourceId = rigSource,
			ImporterId = AssetImporterIds.ThreeDScene,
			SubAssets = [new() { Key = "animation:0", NodeId = _importedClipAsset.Id, Type = AssetType.AnimationClip }]
		});

		AuthoredAnimationClipJson.Write(Path.Combine(_root, _clipAsset.RelativeSourcePath), new AuthoredAnimationClipFile
		{
			Skeleton = new AssetRef<Skeleton>
			{
				NodeId = _skeletonAsset.Id
			}
		});

		var registry = Substitute.For<IAssetInstanceRegistry>();
		registry.GetInstance(_skeletonAsset.Id, typeof(Skeleton)).Returns(_skeleton);
		registry.GetInstance(_importedClipAsset.Id, typeof(AnimationClip)).Returns(_importedClip);
		AssetDatabase.SetInstanceRegistry(registry);

		_project = Substitute.For<IEditorProjectService>();
		_project.ProjectRootPath.Returns(_root);
		var database = new AssetDatabase
		{
			Assets = [_skeletonAsset, _modelAsset, _clipAsset, _importedClipAsset]
		};
		_project.CurrentAssetDatabase.Returns(database);

		// Saving looks the clip up by id to find its current file, as the real project service allows.
		_project.TryGetAsset(Arg.Any<Guid>(), out Arg.Any<AssetDatabaseEntry>())
			.Returns(call =>
			{
				var found = database.Assets.FirstOrDefault(asset => asset.Id == call.ArgAt<Guid>(0));
				call[1] = found!;
				return found is not null;
			});
		_project.GetAbsoluteAssetPath(Arg.Any<Guid>(), Arg.Any<string>())
			.Returns(call => Path.Combine(_root, call.ArgAt<string>(1)));
		_project.IsAssetReadOnly(Arg.Any<Guid>()).Returns(false);

		var pipeline = Substitute.For<IProjectAssetPipelineService>();
		pipeline.GetDependencies(Arg.Any<string>()).Returns(Array.Empty<AssetDependencyRecord>());

		var workspaces = Substitute.For<IEditorWorkspaceService>();
		workspaces.Workspaces.Returns(Array.Empty<EditorWorkspace>());

		_session = new AnimationClipEditorSession(
			_project,
			pipeline,
			workspaces,
			Substitute.For<IAssetSelectionService>(),
			null!,
			null!,
			null!);
	}

	[TearDown]
	public void TearDown()
	{
		_session.Dispose();
		AssetDatabase.ClearInstanceRegistry();
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}
	}

	[Test]
	public void Open_AuthoredClipIsEditableAndBoundToItsSkeleton()
	{
		Assert.That(_session.Open(_clipAsset), Is.True);

		Assert.That(_session.CanEdit, Is.True);
		Assert.That(_session.Skeleton, Is.SameAs(_skeleton));
		Assert.That(_session.PreviewModelId, Is.EqualTo(_modelAsset.Id));
		Assert.That(_session.ClipName, Is.EqualTo("Swing"));
	}

	[Test]
	public void Open_ImportedMotionIsReadOnlyAndAnnotationsAreEditable()
	{
		_session.Open(_importedClipAsset);

		Assert.That(_session.IsReadOnly, Is.True);
		Assert.That(_session.CanEdit, Is.False);
		Assert.That(_session.CanEditMetadata, Is.True);
		Assert.That(_session.SetBoneLocalTransform("arm", Bent), Is.False);
		Assert.That(_session.LengthFrames, Is.EqualTo(30));
	}

	[Test]
	public void CurveKeyMoves_CarryTangentsAndKeepTimesUnique()
	{
		_session.Open(_clipAsset);
		var document = _session.MetadataDocument!;
		document.SetMetadata(new AnimationClipMetadata
		{
			Curves = [new AnimationCurve
			{
				Name = "Speed",
				Interpolation = CurveInterpolation.CubicHermite,
				Times = [0, 0.1f, 0.5f],
				Values = [0, 1, 2],
				InTangents = [1, 2, 3],
				OutTangents = [4, 5, 6]
			}]
		});

		var editor = _session.Annotations;
		var curve = document.Clip.Curves.Single();
		editor.Select(curve, 1);
		editor.MoveSelected(0.5f);
		Assert.That(curve.Times, Is.EqualTo(new[] { 0, 0.1f, 0.5f }));
		editor.MoveSelected(0.65f, -3);
		Assert.That(editor.Key, Is.EqualTo(2));
		Assert.That(curve.Values, Is.EqualTo(new[] { 0f, 2, -3 }));
		Assert.That(curve.InTangents, Is.EqualTo(new[] { 1f, 3, 2 }));
		Assert.That(curve.OutTangents, Is.EqualTo(new[] { 4f, 6, 5 }));

		editor.AddKey(curve, 0.25f, 10);
		editor.AddKey(curve, 0.25f);
		Assert.That(editor.Key, Is.EqualTo(1));
		Assert.That(curve.InTangents, Is.EqualTo(new[] { 1f, 0, 3, 2 }));
		Assert.That(_session.DeleteSelection(), Is.True);
		Assert.That(curve.Times, Is.EqualTo(new[] { 0f, 0.5f, 0.65f }));
		Assert.That(curve.OutTangents, Is.EqualTo(new[] { 4f, 6, 5 }));
		document.Clip.Validate();
	}

	[Test]
	public void MarkerSelection_RoutesDeleteAwayFromBonesAndRespectsReadOnlyAssets()
	{
		_session.Open(_clipAsset);
		_session.SelectBone("arm");
		_session.SetKeyOnSelectedBone();
		_session.SelectKeys([new AnimationKeyRef("arm", 0)], KeySelectionMode.Replace);
		_session.Annotations.AddMarker(0.123f);
		Assert.That(_session.SelectedKeys, Is.Empty);
		_project.IsAssetReadOnly(_clipAsset.Id).Returns(true);
		_session.Annotations.MoveSelected(0.5f);
		_session.Annotations.AddCurve();
		Assert.That(_session.DeleteSelection(), Is.False);
		Assert.That(_session.Annotations.Marker!.Time, Is.EqualTo(0.123f));
		Assert.That(_session.Document!.Clip.Curves, Is.Empty);
		_project.IsAssetReadOnly(_clipAsset.Id).Returns(false);
		Assert.That(_session.DeleteSelection(), Is.True);
		Assert.That(_session.Document.Clip.Markers, Is.Empty);
		Assert.That(_session.Document.HasKey("arm", 0), Is.True);
	}

	[Test, NonParallelizable]
	public void Timeline_ImportedMarkerAndCurveRespondToPointerDragsOnTheSameFrameGrid()
	{
		_session.Open(_importedClipAsset);
		_session.Annotations.AddCurve();
		_session.Annotations.AddMarker(0.5f);
		var window = new AnimationClipTimelineWindow(_session);
		var context = ImGui.CreateContext();
		try
		{
			var io = ImGui.GetIO();
			io.DisplaySize = new Vector2(1024, 600);
			io.DeltaTime = 1f / 60;
			io.Fonts.GetTexDataAsRGBA32(out nint _, out _, out _);
			void Frame(float x, float y, bool down = false)
			{
				io.MousePos = new Vector2(x, y);
				io.MouseDown[0] = down;
				ImGui.NewFrame();
				ImGui.SetNextWindowPos(Vector2.Zero);
				ImGui.SetNextWindowSize(new Vector2(900, 400));
				window.Draw(null!);
				ImGui.Render();
			}

			// Default ImGui style, 900px timeline. Frame 15 is at the midpoint of the plot.
			Frame(0, 0);
			Frame(523, 106);
			Frame(523, 106, true);
			Frame(600, 106, true);
			Frame(645, 106, true);
			Frame(645, 106);
			Assert.That(_session.CurrentFrame, Is.EqualTo(21));
			Assert.That(_session.MetadataDocument!.Clip.Markers.Single().Time, Is.EqualTo(0.7f));
			Assert.That(_session.Undo(), Is.True);
			Assert.That(_session.MetadataDocument.Clip.Markers.Single().Time, Is.EqualTo(0.5f));
			Assert.That(_session.Annotations.HasSelection, Is.False);

			Frame(150, 82, true);
			Frame(150, 82);
			Assert.That(_session.Annotations.Curve, Is.Not.Null);
			Frame(523, 256, true);
			Frame(523, 256);
			Frame(523, 256, true);
			Frame(523, 256);
			var curve = _session.MetadataDocument.Clip.Curves.Single();
			Assert.That(curve.Times, Is.EqualTo(new[] { 0.5f }));
			var before = curve.Values.Single();
			Frame(523, 256, true);
			Frame(600, 230, true);
			Frame(645, 205, true);
			Frame(645, 205);
			Assert.That(curve.Times, Is.EqualTo(new[] { 0.7f }));
			Assert.That(curve.Values.Single(), Is.GreaterThan(before));
			Assert.That(_session.Undo(), Is.True);
			Assert.That(_session.MetadataDocument.Clip.Curves.Single().Values.Single(), Is.EqualTo(before));

			// Incoming handle sits a third of a second to the left of the selected last key.
			_session.MetadataDocument.SetMetadata(new AnimationClipMetadata
			{
				Curves = [new AnimationCurve
				{
					Name = "Blend", Times = [0, 1], Values = [0, 1],
					Interpolation = CurveInterpolation.CubicHermite,
					InTangents = [0, 0], OutTangents = [0, 0]
				}]
			});
			curve = _session.MetadataDocument.Clip.Curves.Single();
			_session.Annotations.Select(curve, 1);
			Frame(625, 129);
			Frame(625, 129, true);
			Frame(625, 190, true);
			Frame(625, 190);
			Assert.That(curve.InTangents![1], Is.GreaterThan(0));
			Assert.That(curve.OutTangents![1], Is.Zero);
			Assert.That(curve.Times, Is.EqualTo(new[] { 0f, 1f }));
			Assert.That(_session.Save(), Is.True);
			var reloaded = AnimationClipDocument.OpenImported(Path.Combine(_root, "Assets/Rig.fbx"), "animation:0", _importedClip);
			Assert.That(reloaded.Clip.Curves.Single().InTangents, Is.EqualTo(curve.InTangents));
		}
		finally
		{
			ImGui.DestroyContext(context);
		}
	}

	[Test]
	public void EditWithoutAutoKey_IsAnUnkeyedOverride()
	{
		_session.Open(_clipAsset);

		_session.SetBoneLocalTransform("arm", Bent);

		Assert.That(_session.HasUnkeyedChange("arm"), Is.True);
		Assert.That(_session.TryGetBoneLocal("arm", out var local), Is.True);
		Assert.That(local.Rotation, Is.EqualTo(Bent.Rotation));
		Assert.That(_session.Document!.Clip.TransformTracks, Is.Empty);
		Assert.That(_session.Document.CanUndo, Is.False);
	}

	[Test]
	public void UntouchedBone_ReadsTheBindPose()
	{
		_session.Open(_clipAsset);

		Assert.That(_session.TryGetBoneLocal("arm", out var local), Is.True);
		Assert.That(local.Position, Is.EqualTo(new Vector3(1.0f, 0.0f, 0.0f)));
		Assert.That(_session.TryGetBoneLocal("missing", out _), Is.False);
	}

	[Test]
	public void MovingThePlayhead_DiscardsUnkeyedEdits()
	{
		_session.Open(_clipAsset);
		_session.SetBoneLocalTransform("arm", Bent);

		_session.SetPlayhead(10);

		Assert.That(_session.HasUnkeyedChanges, Is.False);
	}

	[Test]
	public void SettingThePlayheadToTheSameFrame_KeepsUnkeyedEdits()
	{
		_session.Open(_clipAsset);
		_session.SetBoneLocalTransform("arm", Bent);

		_session.SetPlayhead(0);

		Assert.That(_session.HasUnkeyedChange("arm"), Is.True);
	}

	[Test]
	public void StartingPlayback_DiscardsUnkeyedEdits()
	{
		_session.Open(_clipAsset);
		_session.SetBoneLocalTransform("arm", Bent);

		_session.Play();

		Assert.That(_session.HasUnkeyedChanges, Is.False);
	}

	[Test]
	public void SetKey_KeysTheUnkeyedEditAtThePlayhead()
	{
		_session.Open(_clipAsset);
		_session.SetPlayhead(12);
		_session.SetBoneLocalTransform("arm", Bent);

		Assert.That(_session.SetKey("arm"), Is.True);

		Assert.That(_session.HasUnkeyedChanges, Is.False);
		Assert.That(_session.Document!.GetKeyFrames("arm"), Is.EqualTo(new[] { 12 }));
		Assert.That(_session.TryGetBoneLocal("arm", out var local), Is.True);
		Assert.That(MathF.Abs(Quaternion.Dot(local.Rotation, Bent.Rotation)), Is.EqualTo(1.0f).Within(1e-5f));
	}

	[Test]
	public void SetKey_WithoutEditsKeysTheSampledPose()
	{
		_session.Open(_clipAsset);

		_session.SetKey("arm");

		Assert.That(_session.Document!.Clip.FindBoneTrack("arm")!.Position.Values.Single(), Is.EqualTo(new Vector3(1.0f, 0.0f, 0.0f)));
	}

	[Test]
	public void AutoKey_WritesAKeyForEveryEdit()
	{
		_session.Open(_clipAsset);
		_session.AutoKey = true;
		_session.SetPlayhead(5);

		_session.SetBoneLocalTransform("arm", Bent);

		Assert.That(_session.HasUnkeyedChanges, Is.False);
		Assert.That(_session.Document!.GetKeyFrames("arm"), Is.EqualTo(new[] { 5 }));
		Assert.That(_session.Document.UndoDescription, Is.EqualTo("Transform Bone"));
	}

	[Test]
	public void AutoKeyDrag_IsOneUndoStepAndShowsTheEditWhileDragging()
	{
		_session.Open(_clipAsset);
		_session.AutoKey = true;

		using (_session.BeginEdit("Rotate Bone"))
		{
			_session.SetBoneLocalTransform("arm", Bent with { Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.1f) });
			_session.SetBoneLocalTransform("arm", Bent);

			Assert.That(_session.TryGetBoneLocal("arm", out var during), Is.True);
			Assert.That(during.Rotation, Is.EqualTo(Bent.Rotation));
			Assert.That(_session.Undo(), Is.False);
		}

		Assert.That(_session.Document!.UndoDescription, Is.EqualTo("Rotate Bone"));
		_session.Undo();
		Assert.That(_session.Document.CanUndo, Is.False);
		Assert.That(_session.Document.Clip.TransformTracks, Is.Empty);
	}

	[Test]
	public void ImportedAnnotations_HaveNoUndoUntilEditedAndCanBeSaved()
	{
		_session.Open(_importedClipAsset);

		Assert.That(_session.Undo(), Is.False);
		Assert.That(_session.Save(), Is.True);
	}

	[Test]
	public void ReadOnlyMount_PreventsImportedAnnotationEditsAndSaves()
	{
		_project.IsAssetReadOnly(_importedClipAsset.Id).Returns(true);
		Assert.That(_session.Open(_importedClipAsset), Is.True);

		Assert.That(_session.CanEditMetadata, Is.False);
		Assert.That(_session.Save(), Is.False);
	}

	[Test]
	public void Save_WritesTheClipAndReimportsIt()
	{
		_session.Open(_clipAsset);
		_session.AutoKey = true;
		_session.SetBoneLocalTransform("arm", Bent);

		Assert.That(_session.Save(), Is.True);

		Assert.That(_session.Document!.IsDirty, Is.False);
		var saved = AuthoredAnimationClipJson.Read(Path.Combine(_root, _clipAsset.RelativeSourcePath));
		Assert.That(saved.FindBoneTrack("arm"), Is.Not.Null);
		_project.Received(1).RefreshAssetSource(_clipAsset.RelativeSourcePath);
	}

	[Test]
	public void ShorteningTheClip_ClampsThePlayhead()
	{
		_session.Open(_clipAsset);
		_session.SetPlayhead(30);

		_session.SetLengthFrames(20);

		Assert.That(_session.PlayheadFrame, Is.EqualTo(20.0f));
	}

	[Test]
	public void Advance_LoopsWithinTheClip()
	{
		_session.Open(_clipAsset);
		_session.Play();

		_session.Advance(1.5f);

		Assert.That(_session.PlayheadFrame, Is.EqualTo(15.0f).Within(1e-3f));
		Assert.That(_session.IsPlaying, Is.True);
	}

	[Test]
	public void Advance_StopsAtTheEndOfANonLoopingClip()
	{
		_session.Open(_clipAsset);
		_session.SetLoop(false);
		_session.Play();

		_session.Advance(2.0f);

		Assert.That(_session.PlayheadFrame, Is.EqualTo(30.0f));
		Assert.That(_session.IsPlaying, Is.False);
	}

	[Test]
	public void BoneGizmo_RotationIsConvertedIntoParentSpace()
	{
		var parentRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f);
		var space = new FakeBoneSpace(Matrix4x4.CreateFromQuaternion(parentRotation) * Matrix4x4.CreateTranslation(0.0f, 2.0f, 0.0f));
		var sink = new FakeBoneSink();
		var target = new BoneGizmoTarget(space, sink, "arm", 1);
		var localRotation = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.3f);
		var worldRotation = Quaternion.Concatenate(localRotation, parentRotation);

		target.SetWorldRotation(0, worldRotation);

		Assert.That(MathF.Abs(Quaternion.Dot(sink.Local.Rotation, localRotation)), Is.EqualTo(1.0f).Within(1e-5f));
	}

	[Test]
	public void BoneGizmo_PositionIsConvertedIntoParentSpace()
	{
		var space = new FakeBoneSpace(Matrix4x4.CreateScale(2.0f) * Matrix4x4.CreateTranslation(0.0f, 2.0f, 0.0f));
		var sink = new FakeBoneSink();
		var target = new BoneGizmoTarget(space, sink, "arm", 1);

		target.SetWorldPosition(0, new Vector3(4.0f, 2.0f, 0.0f));

		Assert.That(Vector3.Distance(sink.Local.Position, new Vector3(2.0f, 0.0f, 0.0f)), Is.LessThan(1e-5f));
	}

	[Test]
	public void BoneGizmo_DragIsOneEdit()
	{
		var sink = new FakeBoneSink();
		var target = new BoneGizmoTarget(new FakeBoneSpace(Matrix4x4.Identity), sink, "arm", 1);

		target.BeginEdit();
		target.SetLocalScale(0, new Vector3(2.0f));
		target.SetLocalScale(0, new Vector3(3.0f));
		target.EndEdit(commit: true);

		Assert.That(sink.BeginCount, Is.EqualTo(1));
		Assert.That(sink.OpenEdits, Is.Zero);
		Assert.That(sink.Local.Scale, Is.EqualTo(new Vector3(3.0f)));
	}

	private static AssetDatabaseEntry Asset(AssetType type, Guid sourceId, string name, string relativeSourcePath) =>
		new()
		{
			Id = Guid.NewGuid(),
			SourceId = sourceId,
			Type = type,
			Name = name,
			RelativeSourcePath = relativeSourcePath
		};

	private sealed class FakeBoneSpace : IBoneSpace
	{
		private readonly Matrix4x4 _parentWorld;

		public FakeBoneSpace(Matrix4x4 parentWorld)
		{
			_parentWorld = parentWorld;
		}

		public Matrix4x4 GetBoneWorldMatrix(int boneIndex) => _parentWorld;

		public Matrix4x4 GetBoneParentWorldMatrix(int boneIndex) => _parentWorld;
	}

	private sealed class FakeBoneSink : IBoneEditSink
	{
		public BoneTransform Local { get; private set; } = BoneTransform.Identity;
		public int BeginCount { get; private set; }
		public int OpenEdits { get; private set; }

		public bool TryGetBoneLocal(string bone, out BoneTransform local)
		{
			local = Local;
			return true;
		}

		public bool SetBoneLocalTransform(string bone, BoneTransform local)
		{
			Local = local;
			return true;
		}

		public IDisposable BeginEdit(string description)
		{
			BeginCount++;
			OpenEdits++;
			return new Scope(this);
		}

		private sealed class Scope : IDisposable
		{
			private readonly FakeBoneSink _sink;

			public Scope(FakeBoneSink sink)
			{
				_sink = sink;
			}

			public void Dispose()
			{
				_sink.OpenEdits--;
			}
		}
	}
}
