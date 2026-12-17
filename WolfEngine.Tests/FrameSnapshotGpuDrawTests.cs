using System.Numerics;
using System.Runtime.InteropServices;
using WolfEngine.ECS;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class FrameSnapshotGpuDrawTests
{
	[TestCase(-1, 1, 1, true)]
	[TestCase(-1, -1, 1, false)]
	[TestCase(-1, -1, -1, true)]
	[TestCase(1, 1, 1, false)]
	public void MirroredWorldTransform_UsesReflectionParity(float x, float y, float z, bool mirrored)
	{
		var world = Matrix4x4.CreateScale(x, y, z) * Matrix4x4.CreateRotationY(0.7f) *
		            Matrix4x4.CreateTranslation(10, 20, 30);
		Assert.That(GpuDrawClassification.ReversesWinding(world), Is.EqualTo(mirrored));
		// Two inherited reflections cancel even when separated by a rotation.
		var parent = Matrix4x4.CreateScale(-2, 3, 4);
		Assert.That(GpuDrawClassification.ReversesWinding(world * parent), Is.EqualTo(!mirrored));
	}

	[Test]
	public void MirroredLanes_PreserveParticipationAndMaterialSidedness()
	{
		foreach (var lane in GpuDrawExecutionLanes.Definitions.ToArray().Where(lane => !lane.ReverseWinding))
		{
			var hasMirror = GpuDrawExecutionLanes.TryGetDefinition(lane.Key with { ReverseWinding = true }, out var mirrored);
			Assert.That(hasMirror, Is.EqualTo(GpuDrawExecutionLanes.HasMirroredLane(lane)));
			if (hasMirror == false)
			{
				continue;
			}

			Assert.That(mirrored.Participation, Is.EqualTo(lane.Participation));
			Assert.That(mirrored.ResolveCullMode(global::WolfEngine.Rendering.Abstraction.CullMode.Back),
				Is.EqualTo(lane.ResolveCullMode(global::WolfEngine.Rendering.Abstraction.CullMode.Back)));
		}
	}

	[Test]
	public void GpuDrawDatabase_WindingChange_EmitsStructuralUpdateAndRetainsMeshOnTransformUpdates()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var material = new Material("shader");
		var entity = new Entity(1, 1);
		var updates = new List<GpuDrawUpdate>();
		foreach (var scale in new[] { 1f, -1f, -2f, 1f })
		{
			database.BeginSync();
			database.TouchMesh(entity, mesh, material, Matrix4x4.CreateScale(scale, 1, 1));
			database.EndSync();
			database.ConsumeUpdates(updates);
			if (scale == -1f || (scale == 1f && updates.All(update => update.Type != GpuDrawUpdateType.Add)))
				Assert.That(updates.Any(update => update.Type == GpuDrawUpdateType.UpdateMaterial), Is.True);
			if (scale == -2f)
				Assert.That(updates.Any(update => update.Type == GpuDrawUpdateType.UpdateMaterial), Is.False);
			foreach (var update in updates.Where(update => update.Type == GpuDrawUpdateType.UpdateTransform))
				Assert.That(update.Mesh, Is.SameAs(mesh));
		}
	}

	[Test]
	public void FrameSnapshot_SetConfig_CopiesBloom()
	{
		var snapshot = new FrameSnapshot();
		snapshot.SetConfig(new RenderConfig { Bloom = new BloomConfig
		{
			Enabled = false,
			Threshold = 0.1f,
			SoftKnee = 0.25f,
			Intensity = 100.0f,
			Scatter = 100.0f,
			Tint = new Vector3(0.25f, 0.5f, 1.0f),
			Quality = BloomQuality.Low
		}});

		var bloom = snapshot.Config.Bloom;
		Assert.That(bloom.Enabled, Is.False);
		Assert.That(bloom.Threshold, Is.EqualTo(0.1f));
		Assert.That(bloom.SoftKnee, Is.EqualTo(0.25f));
		Assert.That(bloom.Intensity, Is.EqualTo(100.0f));
		Assert.That(bloom.Scatter, Is.EqualTo(100.0f));
		Assert.That(bloom.Tint, Is.EqualTo(new Vector3(0.25f, 0.5f, 1.0f)));
		Assert.That(bloom.Quality, Is.EqualTo(BloomQuality.Low));
	}

	[Test]
	public void FrameSnapshot_SetConfig_CopiesLighting()
	{
		var snapshot = new FrameSnapshot();
		snapshot.SetConfig(new RenderConfig
		{
			Lighting = new LightingConfig
			{
				DiffuseIndirectMultiplier = 0.35f,
				SpecularIndirectMultiplier = 1.75f
			}
		});

		Assert.That(snapshot.Config.Lighting.DiffuseIndirectMultiplier, Is.EqualTo(0.35f));
		Assert.That(snapshot.Config.Lighting.SpecularIndirectMultiplier, Is.EqualTo(1.75f));
	}

	[Test]
	public void FrameSnapshot_SetConfig_CopiesDiffuseGlobalIllumination()
	{
		var snapshot = new FrameSnapshot();
		var config = new RenderConfig
		{
			DiffuseGlobalIllumination = new DiffuseGlobalIlluminationConfig
			{
				Enabled = true,
				Mode = DiffuseGlobalIlluminationMode.RayTracedDdgi,
				Origin = new Vector3(4.0f, 5.0f, 6.0f),
				ProbeCounts = new DdgiProbeCounts { X = 3, Y = 4, Z = 5 },
				ProbeSpacing = 1.5f,
				RaysPerProbe = 32,
				ProbeUpdateFrames = 4,
				MaxRayDistance = 9.0f,
					NormalBias = 0.1f,
					ViewBias = 0.25f,
					HorizontalBlendDistance = 7.0f,
					VerticalBlendDistance = 3.0f,
					Hysteresis = 0.8f,
					RecursiveBounceEnergy = 0.35f,
					ProbeRelocationEnabled = false,
					ProbeMinFrontfaceDistance = 0.3f,
					ProbeBackfaceThreshold = 0.4f,
					ProbeMaxRelocationDistanceFactor = 0.35f,
					DebugFirstProbeRelocationReadback = true,
					DebugProbeRelocationReadbackIndex = 23
			}
		};

		snapshot.SetConfig(config);

		var copied = snapshot.Config.DiffuseGlobalIllumination;
		Assert.That(copied.Enabled, Is.True);
		Assert.That(copied.Mode, Is.EqualTo(DiffuseGlobalIlluminationMode.RayTracedDdgi));
		Assert.That(copied.Origin, Is.EqualTo(new Vector3(4.0f, 5.0f, 6.0f)));
		Assert.That(copied.ProbeCounts.X, Is.EqualTo(3));
		Assert.That(copied.ProbeCounts.Y, Is.EqualTo(4));
		Assert.That(copied.ProbeCounts.Z, Is.EqualTo(5));
		Assert.That(copied.ProbeSpacing, Is.EqualTo(1.5f));
		Assert.That(copied.RaysPerProbe, Is.EqualTo(32));
		Assert.That(copied.ProbeUpdateFrames, Is.EqualTo(4));
		Assert.That(copied.MaxRayDistance, Is.EqualTo(9.0f));
		Assert.That(copied.NormalBias, Is.EqualTo(0.1f));
		Assert.That(copied.ViewBias, Is.EqualTo(0.25f));
		Assert.That(copied.HorizontalBlendDistance, Is.EqualTo(7.0f));
		Assert.That(copied.VerticalBlendDistance, Is.EqualTo(3.0f));
		Assert.That(copied.Hysteresis, Is.EqualTo(0.8f));
		Assert.That(copied.RecursiveBounceEnergy, Is.EqualTo(0.35f));
		Assert.That(copied.ProbeRelocationEnabled, Is.False);
		Assert.That(copied.ProbeMinFrontfaceDistance, Is.EqualTo(0.3f));
			Assert.That(copied.ProbeBackfaceThreshold, Is.EqualTo(0.4f));
			Assert.That(copied.ProbeMaxRelocationDistanceFactor, Is.EqualTo(0.35f));
			Assert.That(copied.DebugFirstProbeRelocationReadback, Is.True);
			Assert.That(copied.DebugProbeRelocationReadbackIndex, Is.EqualTo(23));
	}

	[Test]
	public void FrameSnapshotBuffer_PublishedSnapshotRetainsIndependentGpuDrawDatabase()
	{
		var buffer = new FrameSnapshotBuffer();
		var mesh = CreateTestMesh();
		var material = new Material("test-shader");
		var entityA = new Entity(1, 1);
		var entityB = new Entity(2, 1);

		Assert.That(buffer.TryBeginWrite(out var snapshotA), Is.True);
		WriteEntity(snapshotA.GpuDrawDatabase, entityA, mesh, material, 1.0f);
		Assert.That(buffer.TryPublishWrite(), Is.True);

		Assert.That(buffer.TryConsumeLatest(out var consumedSnapshotA), Is.True);

		Assert.That(buffer.TryBeginWrite(out var snapshotB), Is.True);
		WriteEntity(snapshotB.GpuDrawDatabase, entityB, mesh, material, 5.0f);

		var entries = new List<GpuDrawEntry>();
		consumedSnapshotA.GpuDrawDatabase.CollectDrawEntries(entries);

		Assert.That(entries, Has.Count.EqualTo(1));
		Assert.That(entries[0].InstanceHandle.Index, Is.EqualTo(1));
		Assert.That(entries[0].DrawKind, Is.EqualTo(GpuDrawKind.Mesh));
		Assert.That(entries[0].World.Translation.X, Is.EqualTo(1.0f).Within(0.0001f));
	}

	[Test]
	public void FrameSnapshotBuffer_UpdatesTheRenderThreadDidNotConsume_SurviveTheNextWrite()
	{
		var buffer = new FrameSnapshotBuffer();
		var updates = new List<GpuDrawUpdate>();

		Assert.That(buffer.TryBeginWrite(out var first), Is.True);
		WriteEntity(first.GpuDrawDatabase, new Entity(1, 1), CreateTestMesh(), new Material("test-shader"), 1.0f);
		Assert.That(buffer.TryPublishWrite(), Is.True);
		// Taken by the render thread, but the scene was hidden so no pass consumed its draw updates.
		Assert.That(buffer.TryConsumeLatest(out _), Is.True);

		Assert.That(buffer.TryBeginWrite(out _), Is.True);
		Assert.That(buffer.TryPublishWrite(), Is.True);
		Assert.That(buffer.TryConsumeLatest(out _), Is.True);

		Assert.That(buffer.TryBeginWrite(out var firstAgain), Is.True);
		Assert.That(firstAgain, Is.SameAs(first));
		firstAgain.GpuDrawDatabase.ConsumeUpdates(updates);
		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Add }));
		Assert.That(firstAgain.GpuDrawDatabase.ConsumeDroppedUpdates(), Is.False);
	}

	[Test]
	public void GpuDrawDatabase_ResetForSnapshotWrite_DropsBacklogPastTheRetainedLimit()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var material = new Material("backlog-shader");
		var entity = new Entity(1, 1);
		var updates = new List<GpuDrawUpdate>();
		for (var i = 0; i <= GpuDrawDatabase.MaxRetainedUpdateCount; i++)
		{
			WriteEntity(database, entity, mesh, material, i);
		}

		database.ResetForSnapshotWrite();

		database.ConsumeUpdates(updates);
		Assert.That(updates, Is.Empty);
		Assert.That(database.ConsumeDroppedUpdates(), Is.True);
		Assert.That(database.ConsumeDroppedUpdates(), Is.False);
	}

	[Test]
	public void GpuDrawDatabase_LodGroupChange_RewritesTheInstanceData()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var material = new Material("leaves");
		var entity = new Entity(1, 1);
		var updates = new List<GpuDrawUpdate>();
		var screenSizes = new[] { 0.3f, 0.1f };
		var grouped = new GpuDrawLod(new Vector4(0.0f, 5.0f, 0.0f, 8.0f), screenSizes, 0, 1);

		database.BeginSync();
		database.TouchPersistentMesh(entity, mesh, material, Matrix4x4.Identity);
		database.EndSync();
		database.ConsumeUpdates(updates);
		Assert.That(updates.Single().Lod.IsGrouped, Is.False);

		database.BeginSync();
		database.TouchPersistentMesh(entity, mesh, material, Matrix4x4.Identity, grouped);
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Single().Type, Is.EqualTo(GpuDrawUpdateType.UpdateTransform));
		Assert.That(updates.Single().Lod, Is.EqualTo(grouped));

		var entries = new List<GpuDrawEntry>();
		database.CollectDrawEntries(entries);
		Assert.That(entries.Single().Lod, Is.EqualTo(grouped), "a full GPU state refresh replays the membership");

		database.BeginSync();
		database.TouchPersistentMesh(entity, mesh, material, Matrix4x4.Identity, grouped);
		database.EndSync();
		database.ConsumeUpdates(updates);
		Assert.That(updates, Is.Empty, "unchanged membership uploads nothing");
	}

	[Test]
	public void FrameSnapshotBuffer_CompleteReleasesBlockedWriter()
	{
		var buffer = new FrameSnapshotBuffer();
		Assert.That(buffer.TryBeginWrite(out _), Is.True);
		Assert.That(buffer.TryPublishWrite(), Is.True);

		using var writerStarted = new ManualResetEventSlim();
		var blockedWriter = Task.Run(() =>
		{
			writerStarted.Set();
			return buffer.TryBeginWrite(out _);
		});

		Assert.That(writerStarted.Wait(TimeSpan.FromSeconds(1)), Is.True);
		Assert.That(blockedWriter.IsCompleted, Is.False);

		buffer.Complete();

		Assert.That(blockedWriter.Wait(TimeSpan.FromSeconds(1)), Is.True);
		Assert.That(blockedWriter.Result, Is.False);
	}

	[Test]
	public void FrameSnapshotBuffer_PublishAfterCompleteDoesNotBlockFutureWriter()
	{
		var buffer = new FrameSnapshotBuffer();
		Assert.That(buffer.TryBeginWrite(out _), Is.True);

		buffer.Complete();

		Assert.That(buffer.TryPublishWrite(), Is.False);
		Assert.That(buffer.TryBeginWrite(out _), Is.False);
	}

	[Test]
	public void FrameSnapshotBuffer_ReusedSnapshotTakesCameraAndGpuDrawHistoryFromThePreviousPublishedFrame()
	{
		// A snapshot's own last write is two published frames back, but a motion vector spans one frame,
		// so both halves of it have to come from the frame published in the other slot.
		var buffer = new FrameSnapshotBuffer();
		var mesh = CreateTestMesh();
		var material = new Material("test-shader");
		var entity = new Entity(1, 1);

		var updates = new List<GpuDrawUpdate>();
		Assert.That(buffer.TryBeginWrite(out var snapshotA), Is.True);
		snapshotA.SetCamera(CreateCamera(), CreateCameraTransform(1.0f));
		WriteEntity(snapshotA.GpuDrawDatabase, entity, mesh, material, 1.0f);
		Assert.That(buffer.TryPublishWrite(), Is.True);
		ConsumeRenderedSnapshot(buffer, updates);

		Assert.That(buffer.TryBeginWrite(out var snapshotB), Is.True);
		snapshotB.SetCamera(CreateCamera(), CreateCameraTransform(5.0f));
		WriteEntity(snapshotB.GpuDrawDatabase, entity, mesh, material, 5.0f);
		Assert.That(buffer.TryPublishWrite(), Is.True);
		ConsumeRenderedSnapshot(buffer, updates);

		Assert.That(buffer.TryBeginWrite(out var reusedSnapshotA), Is.True);
		reusedSnapshotA.SetCamera(CreateCamera(), CreateCameraTransform(9.0f));
		WriteEntity(reusedSnapshotA.GpuDrawDatabase, entity, mesh, material, 9.0f);

		reusedSnapshotA.GpuDrawDatabase.ConsumeUpdates(updates);

		Assert.That(reusedSnapshotA.HasPreviousCameraState, Is.True);
		Assert.That(reusedSnapshotA.PreviousCameraWorldTransform.LocalToWorld.Translation.X, Is.EqualTo(5.0f).Within(0.0001f));
		Assert.That(reusedSnapshotA.CameraWorldTransform.LocalToWorld.Translation.X, Is.EqualTo(9.0f).Within(0.0001f));
		Assert.That(updates, Has.Count.EqualTo(1));
		Assert.That(updates[0].Type, Is.EqualTo(GpuDrawUpdateType.UpdateTransform));
		Assert.That(updates[0].PreviousWorld.Translation.X, Is.EqualTo(5.0f).Within(0.0001f));
		Assert.That(updates[0].World.Translation.X, Is.EqualTo(9.0f).Within(0.0001f));
	}

	[Test]
	public void FrameSnapshotBuffer_SeedsPreviousCameraIndependentlyForEveryView()
	{
		var buffer = new FrameSnapshotBuffer();
		var secondaryView = RenderViewId.FromIndex(1);

		Assert.That(buffer.TryBeginWrite(out var snapshotA), Is.True);
		snapshotA.SetCamera(CreateCamera(), CreateCameraTransform(1.0f));
		snapshotA.GetOrCreateView(secondaryView).SetCamera(CreateCamera(), CreateCameraTransform(10.0f));
		Assert.That(buffer.TryPublishWrite(), Is.True);
		Assert.That(buffer.TryConsumeLatest(out _), Is.True);

		Assert.That(buffer.TryBeginWrite(out var snapshotB), Is.True);
		snapshotB.SetCamera(CreateCamera(), CreateCameraTransform(2.0f));
		snapshotB.GetOrCreateView(secondaryView).SetCamera(CreateCamera(), CreateCameraTransform(20.0f));
		Assert.That(buffer.TryPublishWrite(), Is.True);
		Assert.That(buffer.TryConsumeLatest(out _), Is.True);

		Assert.That(buffer.TryBeginWrite(out var reusedSnapshotA), Is.True);
		var primary = reusedSnapshotA.GetOrCreateView(RenderViewId.Primary);
		var secondary = reusedSnapshotA.GetOrCreateView(secondaryView);

		Assert.Multiple(() =>
		{
			Assert.That(primary.HasPreviousCameraState, Is.True);
			Assert.That(primary.PreviousCameraWorldTransform.LocalToWorld.Translation.X,
				Is.EqualTo(2.0f).Within(0.0001f));
			Assert.That(secondary.HasPreviousCameraState, Is.True);
			Assert.That(secondary.PreviousCameraWorldTransform.LocalToWorld.Translation.X,
				Is.EqualTo(20.0f).Within(0.0001f));
		});
	}

	[Test]
	public void FrameSnapshot_ViewEntriesKeepScenePacketsAndDrawDatabasesIsolated()
	{
		var snapshot = new FrameSnapshot();
		var primary = snapshot.GetOrCreateView(RenderViewId.Primary);
		var secondary = snapshot.GetOrCreateView(RenderViewId.FromIndex(1));

		primary.AddLight(new Light(), Matrix4x4.Identity);
		secondary.AddFogVolume(new FogVolume { Extinction = 0.5f }, Matrix4x4.Identity);

		Assert.Multiple(() =>
		{
			Assert.That(primary.LightPackets, Has.Count.EqualTo(1));
			Assert.That(primary.FogVolumePackets, Is.Empty);
			Assert.That(secondary.LightPackets, Is.Empty);
			Assert.That(secondary.FogVolumePackets, Has.Count.EqualTo(1));
			Assert.That(secondary.GpuDrawDatabase, Is.Not.SameAs(primary.GpuDrawDatabase));
		});
	}

	[Test]
	public void FrameSnapshot_ClearKeepsStorageButOmitsViewsNotSubmittedThisFrame()
	{
		var snapshot = new FrameSnapshot();
		var secondaryView = RenderViewId.FromIndex(1);
		var secondary = snapshot.GetOrCreateView(secondaryView);

		snapshot.Clear();
		snapshot.SetCamera(CreateCamera(), CreateCameraTransform(1.0f));

		Assert.Multiple(() =>
		{
			Assert.That(snapshot.Views.Select(view => view.View), Is.EqualTo(new[] { RenderViewId.Primary }));
			Assert.That(snapshot.GetOrCreateView(secondaryView), Is.SameAs(secondary));
			Assert.That(snapshot.Views.Select(view => view.View),
				Is.EqualTo(new[] { RenderViewId.Primary, secondaryView }));
		});
	}

	[Test]
	public void FrameSnapshotBuffer_ReboundSlotDropsCameraAndDrawStateEvenForTheSameWorld()
	{
		var buffer = new FrameSnapshotBuffer();
		var world = new World(WorldTag.All);
		var view = RenderViewId.FromIndex(1);
		var mesh = CreateTestMesh();
		var material = new Material("rebound-view");
		var entity = new Entity(1, 1);

		Assert.That(buffer.TryBeginWrite(out var firstFrame), Is.True);
		var firstView = firstFrame.BindView(view, world, bindingGeneration: 1);
		firstView.SetCamera(CreateCamera(), CreateCameraTransform(10.0f));
		firstView.GpuDrawDatabase.BeginSync();
		firstView.GpuDrawDatabase.BeginWorld(world.Id);
		firstView.GpuDrawDatabase.TouchPersistentMesh(entity, mesh, material, Matrix4x4.Identity);
		firstView.GpuDrawDatabase.EndSync();
		Assert.That(buffer.TryPublishWrite(), Is.True);
		Assert.That(buffer.TryConsumeLatest(out _), Is.True);

		Assert.That(buffer.TryBeginWrite(out var secondFrame), Is.True);
		var secondView = secondFrame.BindView(view, world, bindingGeneration: 1);
		Assert.That(secondView.PreviousCameraWorldTransform.LocalToWorld.Translation.X,
			Is.EqualTo(10.0f).Within(0.0001f));
		secondView.SetCamera(CreateCamera(), CreateCameraTransform(20.0f));
		Assert.That(buffer.TryPublishWrite(), Is.True);
		Assert.That(buffer.TryConsumeLatest(out _), Is.True);

		Assert.That(buffer.TryBeginWrite(out var reusedFrame), Is.True);
		var rebound = reusedFrame.BindView(view, world, bindingGeneration: 2);
		var entries = new List<GpuDrawEntry>();
		rebound.GpuDrawDatabase.CollectDrawEntries(entries);

		Assert.Multiple(() =>
		{
			Assert.That(rebound.HasPreviousCameraState, Is.False);
			Assert.That(entries, Is.Empty);
		});
	}

	[Test]
	public void FrameSnapshotBuffer_DrawAddedInTheSecondSlotSpansOneFrameOfMovement()
	{
		// The slot that has not tracked a draw yet still has to describe its movement: reporting the
		// draw as freshly placed would zero its motion vector on every other frame.
		var buffer = new FrameSnapshotBuffer();
		var mesh = CreateTestMesh();
		var material = new Material("test-shader");
		var entity = new Entity(1, 1);

		Assert.That(buffer.TryBeginWrite(out var snapshotA), Is.True);
		WriteEntity(snapshotA.GpuDrawDatabase, entity, mesh, material, 1.0f);
		Assert.That(buffer.TryPublishWrite(), Is.True);
		Assert.That(buffer.TryConsumeLatest(out _), Is.True);

		Assert.That(buffer.TryBeginWrite(out var snapshotB), Is.True);
		WriteEntity(snapshotB.GpuDrawDatabase, entity, mesh, material, 3.0f);

		var updates = new List<GpuDrawUpdate>();
		snapshotB.GpuDrawDatabase.ConsumeUpdates(updates);

		Assert.That(updates, Has.Count.EqualTo(1));
		Assert.That(updates[0].Type, Is.EqualTo(GpuDrawUpdateType.Add));
		Assert.That(updates[0].PreviousWorld.Translation.X, Is.EqualTo(1.0f).Within(0.0001f));
		Assert.That(updates[0].World.Translation.X, Is.EqualTo(3.0f).Within(0.0001f));
	}

	[Test]
	public void FrameSnapshotBuffer_DrawThatStopsMovingSettlesToAZeroMotionVector()
	{
		var buffer = new FrameSnapshotBuffer();
		var mesh = CreateTestMesh();
		var material = new Material("test-shader");
		var entity = new Entity(1, 1);
		var updates = new List<GpuDrawUpdate>();

		Assert.That(buffer.TryBeginWrite(out var snapshotA), Is.True);
		WriteEntity(snapshotA.GpuDrawDatabase, entity, mesh, material, 1.0f);
		Assert.That(buffer.TryPublishWrite(), Is.True);
		ConsumeRenderedSnapshot(buffer, updates);

		Assert.That(buffer.TryBeginWrite(out var snapshotB), Is.True);
		WriteEntity(snapshotB.GpuDrawDatabase, entity, mesh, material, 3.0f);
		Assert.That(buffer.TryPublishWrite(), Is.True);
		ConsumeRenderedSnapshot(buffer, updates);

		// Stops here, so the frame that follows must report no movement rather than the step it took
		// the last time this slot was written.
		Assert.That(buffer.TryBeginWrite(out var reusedSnapshotA), Is.True);
		WriteEntity(reusedSnapshotA.GpuDrawDatabase, entity, mesh, material, 3.0f);
		reusedSnapshotA.GpuDrawDatabase.ConsumeUpdates(updates);

		Assert.That(updates, Has.Count.EqualTo(1));
		Assert.That(updates[0].PreviousWorld.Translation.X, Is.EqualTo(3.0f).Within(0.0001f));
		Assert.That(updates[0].World.Translation.X, Is.EqualTo(3.0f).Within(0.0001f));

		Assert.That(buffer.TryPublishWrite(), Is.True);
		Assert.That(buffer.TryConsumeLatest(out _), Is.True);
		Assert.That(buffer.TryBeginWrite(out var reusedSnapshotB), Is.True);
		WriteEntity(reusedSnapshotB.GpuDrawDatabase, entity, mesh, material, 3.0f);
		reusedSnapshotB.GpuDrawDatabase.ConsumeUpdates(updates);

		Assert.That(updates, Is.Empty, "A draw that has already settled must not keep re-uploading.");
	}

	[Test]
	public void GpuDrawDatabase_ResetForSnapshotWrite_PreservesTrackedEntries()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var material = new Material("test-shader");
		var entity = new Entity(1, 1);

		WriteEntity(database, entity, mesh, material, 1.0f);
		var updates = new List<GpuDrawUpdate>();
		database.ConsumeUpdates(updates);
		Assert.That(updates, Is.Not.Empty);

		database.ResetForSnapshotWrite();
		database.ConsumeUpdates(updates);

		var entries = new List<GpuDrawEntry>();
		database.CollectDrawEntries(entries);

		Assert.That(updates, Is.Empty);
		Assert.That(entries, Has.Count.EqualTo(1));
		Assert.That(entries[0].DrawKind, Is.EqualTo(GpuDrawKind.Mesh));
		Assert.That(entries[0].World.Translation.X, Is.EqualTo(1.0f).Within(0.0001f));
	}

	[Test]
	public void GpuDrawDatabase_CopyUpdates_DoesNotConsumePendingUpdates()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var material = new Material("test-shader");
		var entity = new Entity(1, 1);

		WriteEntity(database, entity, mesh, material, 1.0f);
		var copiedUpdates = new List<GpuDrawUpdate>();
		var consumedUpdates = new List<GpuDrawUpdate>();

		database.CopyUpdates(copiedUpdates);
		database.ConsumeUpdates(consumedUpdates);

		Assert.That(copiedUpdates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Add }));
		Assert.That(consumedUpdates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Add }));
		database.ConsumeUpdates(consumedUpdates);
		Assert.That(consumedUpdates, Is.Empty);
	}

	[Test]
	public void GpuDrawDatabase_AfterReset_NextTransformUpdateUsesPreservedPreviousWorld()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var material = new Material("test-shader");
		var entity = new Entity(1, 1);

		WriteEntity(database, entity, mesh, material, 1.0f);
		var updates = new List<GpuDrawUpdate>();
		database.ConsumeUpdates(updates);

		database.ResetForSnapshotWrite();
		WriteEntity(database, entity, mesh, material, 3.0f);
		database.ConsumeUpdates(updates);

		Assert.That(updates, Has.Count.EqualTo(1));
		Assert.That(updates[0].Type, Is.EqualTo(GpuDrawUpdateType.UpdateTransform));
		Assert.That(updates[0].DrawKind, Is.EqualTo(GpuDrawKind.Mesh));
		Assert.That(updates[0].PreviousWorld.Translation.X, Is.EqualTo(1.0f).Within(0.0001f));
		Assert.That(updates[0].World.Translation.X, Is.EqualTo(3.0f).Within(0.0001f));
	}

	[Test]
	public void GpuDrawDatabase_MeshRegistrationAndUpdates_PreserveMeshDrawKind()
	{
		var database = new GpuDrawDatabase();
		var meshA = CreateTestMesh();
		var meshB = CreateOffsetMesh();
		var materialA = new Material("shader-a");
		var materialB = new Material("shader-b");
		var entity = new Entity(1, 1);
		var updates = new List<GpuDrawUpdate>();

		database.BeginSync();
		database.TouchMesh(entity, meshA, materialA, Matrix4x4.Identity);
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Add }));
		Assert.That(updates.All(update => update.DrawKind == GpuDrawKind.Mesh), Is.True);

		database.BeginSync();
		database.TouchMesh(entity, meshA, materialA, Matrix4x4.CreateTranslation(2.0f, 0.0f, 0.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.UpdateTransform }));
		Assert.That(updates.All(update => update.DrawKind == GpuDrawKind.Mesh), Is.True);

		database.BeginSync();
		database.TouchMesh(entity, meshA, materialB, Matrix4x4.CreateTranslation(2.0f, 0.0f, 0.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Does.Contain(GpuDrawUpdateType.UpdateMaterial));
		Assert.That(updates.All(update => update.DrawKind == GpuDrawKind.Mesh), Is.True);

		database.BeginSync();
		database.TouchMesh(entity, meshB, materialB, Matrix4x4.CreateTranslation(2.0f, 0.0f, 0.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Does.Contain(GpuDrawUpdateType.UpdateMesh));
		Assert.That(updates.All(update => update.DrawKind == GpuDrawKind.Mesh), Is.True);

		database.BeginSync();
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Remove }));
		Assert.That(updates.All(update => update.DrawKind == GpuDrawKind.Mesh), Is.True);
	}

	[Test]
	public void GpuDrawDatabase_PersistentMesh_SurvivesIncrementalSyncAndIsRemovedByReconciliation()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var material = new Material("persistent-mesh-shader");
		var entity = new Entity(2, 1);
		var updates = new List<GpuDrawUpdate>();

		database.BeginSync(reconcilePersistentMeshes: true);
		database.TouchPersistentMesh(entity, mesh, material, Matrix4x4.Identity);
		database.EndSync();
		database.ConsumeUpdates(updates);
		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Add }));

		database.BeginSync();
		database.EndSync();
		database.ConsumeUpdates(updates);
		Assert.That(updates, Is.Empty);

		var entries = new List<GpuDrawEntry>();
		database.CollectDrawEntries(entries);
		Assert.That(entries, Has.Count.EqualTo(1));

		database.BeginSync(reconcilePersistentMeshes: true);
		database.EndSync();
		database.ConsumeUpdates(updates);
		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Remove }));

		database.CollectDrawEntries(entries);
		Assert.That(entries, Is.Empty);
	}

	[Test]
	public void RenderPipeline_DestroyedMeshRendererEntity_RemovesPersistentMeshFromBothDatabases()
	{
		var world = new World(WorldTag.All);
		var entity = world.CreateEntity("Renderer", Matrix4x4.Identity);
		world.AddComponent(entity, new MeshRenderer());
		var databases = new[] { new GpuDrawDatabase(), new GpuDrawDatabase() };
		var mesh = CreateTestMesh();
		var material = new Material("destroyed-mesh-shader");
		var updates = new List<GpuDrawUpdate>();
		var entries = new List<GpuDrawEntry>();
		foreach (var database in databases)
		{
			database.BeginSync(reconcilePersistentMeshes: true);
			database.TouchPersistentMesh(entity, mesh, material, Matrix4x4.Identity);
			database.EndSync();
			database.ConsumeUpdates(updates);
		}

		world.DestroyEntity(entity);

		foreach (var database in databases)
		{
			database.BeginSync();
			RenderPipeline.RemoveMeshesForWorldTransformRemovals(world, database);
			database.EndSync();
			database.ConsumeUpdates(updates);
			Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Remove }));

			database.CollectDrawEntries(entries);
			Assert.That(entries, Is.Empty);
		}

		Assert.That(world.WorldTransformRemovals.Length, Is.Zero);
	}

	[Test]
	public void RenderPipeline_RemovedMeshRendererComponent_RemovesPersistentMesh()
	{
		var world = new World(WorldTag.All);
		var entity = world.CreateEntity("Renderer", Matrix4x4.Identity);
		world.AddComponent(entity, new MeshRenderer());
		var database = new GpuDrawDatabase();
		var updates = new List<GpuDrawUpdate>();
		database.BeginSync(reconcilePersistentMeshes: true);
		database.TouchPersistentMesh(entity, CreateTestMesh(), new Material("removed-renderer-shader"), Matrix4x4.Identity);
		database.EndSync();
		database.ConsumeUpdates(updates);

		world.RemoveComponent<MeshRenderer>(entity);
		database.BeginSync();
		RenderPipeline.RemoveMeshesForWorldTransformRemovals(world, database);
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Remove }));
	}

	[Test]
	public void RenderPipeline_UnrelatedComponentRemovedFromRenderer_KeepsPersistentMeshAndResyncs()
	{
		var world = new World(WorldTag.All);
		var entity = world.CreateEntity("Renderer", Matrix4x4.Identity);
		world.AddComponent(entity, new MeshRenderer());
		world.AddComponent(entity, new RemovableTestComponent());
		var database = new GpuDrawDatabase();
		var updates = new List<GpuDrawUpdate>();
		database.BeginSync(reconcilePersistentMeshes: true);
		database.TouchPersistentMesh(entity, CreateTestMesh(), new Material("kept-renderer-shader"), Matrix4x4.Identity);
		database.EndSync();
		database.ConsumeUpdates(updates);
		world.RemoveComponent<DirtyWorldTransform>(entity);

		world.RemoveComponent<RemovableTestComponent>(entity);
		database.BeginSync();
		RenderPipeline.RemoveMeshesForWorldTransformRemovals(world, database);
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates, Is.Empty);
		Assert.That(world.HasComponent<DirtyWorldTransform>(entity), Is.True);
	}

	[Test]
	public void GpuDrawDatabase_SharedHandles_DrawSeenByOnlyOneDatabaseDoesNotDesyncLaterAllocations()
	{
		var history = new GpuDrawTransformHistory();
		var handles = new GpuDrawHandleRegistry();
		var first = new GpuDrawDatabase(history, handles);
		var second = new GpuDrawDatabase(history, handles);
		var updates = new List<GpuDrawUpdate>();
		var shortLived = new Entity(1, 1);
		var survivor = new Entity(2, 1);

		// Created and destroyed between two snapshots, so only the first database ever sees it.
		first.BeginSync();
		first.TouchPersistentMesh(shortLived, CreateTestMesh(), new Material("short-lived-shader"), Matrix4x4.Identity);
		first.EndSync();
		first.ConsumeUpdates(updates);
		first.BeginSync();
		first.RemovePersistentMesh(shortLived);
		first.EndSync();
		first.ConsumeUpdates(updates);

		var survivorMesh = CreateOffsetMesh();
		var survivorMaterial = new Material("survivor-shader");
		first.BeginSync();
		first.TouchPersistentMesh(survivor, survivorMesh, survivorMaterial, Matrix4x4.Identity);
		first.EndSync();
		first.ConsumeUpdates(updates);
		var firstAdd = updates.Single(update => update.Type == GpuDrawUpdateType.Add);

		second.BeginSync();
		second.TouchPersistentMesh(survivor, survivorMesh, survivorMaterial, Matrix4x4.Identity);
		second.EndSync();
		second.ConsumeUpdates(updates);
		var secondAdd = updates.Single(update => update.Type == GpuDrawUpdateType.Add);

		Assert.That(secondAdd.InstanceHandle, Is.EqualTo(firstAdd.InstanceHandle));
		Assert.That(secondAdd.MeshHandle, Is.EqualTo(firstAdd.MeshHandle));
		Assert.That(secondAdd.MaterialHandle, Is.EqualTo(firstAdd.MaterialHandle));
		Assert.That(first.IsCurrentInstanceHandle(firstAdd.InstanceHandle), Is.True);
		Assert.That(second.IsCurrentInstanceHandle(firstAdd.InstanceHandle), Is.True);
		Assert.That(second.GetActiveInstanceUpperBound(), Is.EqualTo(first.GetActiveInstanceUpperBound()));
	}

	[Test]
	public void GpuDrawDatabase_SharedHandles_InstanceStaysCurrentUntilEveryDatabaseRemovesIt()
	{
		var history = new GpuDrawTransformHistory();
		var handles = new GpuDrawHandleRegistry();
		var first = new GpuDrawDatabase(history, handles);
		var second = new GpuDrawDatabase(history, handles);
		var updates = new List<GpuDrawUpdate>();
		var entity = new Entity(4, 1);
		var mesh = CreateTestMesh();
		var material = new Material("shared-draw-shader");
		foreach (var database in new[] { first, second })
		{
			database.BeginSync();
			database.TouchPersistentMesh(entity, mesh, material, Matrix4x4.Identity);
			database.EndSync();
			database.ConsumeUpdates(updates);
		}

		var instanceHandle = updates.Single().InstanceHandle;

		first.BeginSync();
		first.RemovePersistentMesh(entity);
		first.EndSync();
		Assert.That(first.IsCurrentInstanceHandle(instanceHandle), Is.True);

		second.BeginSync();
		second.RemovePersistentMesh(entity);
		second.EndSync();
		Assert.That(second.IsCurrentInstanceHandle(instanceHandle), Is.False);
	}

	[Test]
	public void GpuDrawDatabase_RemovePersistentMesh_IgnoresTransientRecordWithSameEntity()
	{
		var database = new GpuDrawDatabase();
		var entity = new Entity(3, 1);
		var updates = new List<GpuDrawUpdate>();
		database.BeginSync();
		database.TouchMesh(entity, CreateTestMesh(), new Material("transient-mesh-shader"), Matrix4x4.Identity);
		database.EndSync();
		database.ConsumeUpdates(updates);

		database.BeginSync();
		database.RemovePersistentMesh(entity);
		database.TouchMesh(entity, CreateTestMesh(), new Material("transient-mesh-shader"), Matrix4x4.Identity);
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Does.Not.Contain(GpuDrawUpdateType.Remove));
	}

	[Test]
	public void GpuDrawDatabase_EqualEntitiesInTwoWorlds_AreSeparateDraws()
	{
		// Entity indices restart per world, so two worlds routinely hold the same index and generation.
		// Without the world in the draw key the second gather would overwrite the first one's draw.
		var database = new GpuDrawDatabase();
		var first = new World(WorldTag.All);
		var second = new World(WorldTag.All);
		var entity = new Entity(4, 1);
		var firstMesh = CreateTestMesh();
		var secondMesh = CreateTestMesh();
		var material = new Material("two-world-shader");
		var entries = new List<GpuDrawEntry>();

		database.BeginSync();
		database.BeginWorld(first.Id);
		database.TouchMesh(entity, firstMesh, material, Matrix4x4.Identity);
		database.BeginWorld(second.Id);
		database.TouchMesh(entity, secondMesh, material, Matrix4x4.CreateTranslation(50.0f, 0.0f, 0.0f));
		database.EndSync();

		database.CollectDrawEntries(entries);
		Assert.That(entries, Has.Count.EqualTo(2));
		Assert.That(entries.Select(entry => entry.InstanceHandle.Index).Distinct().Count(), Is.EqualTo(2));
		Assert.That(entries.Select(entry => entry.Mesh), Is.EquivalentTo(new[] { firstMesh, secondMesh }));
	}

	[Test]
	public void GpuDrawDatabase_RefreshSharedHandleState_SeesSlotsAllocatedByALaterViewGather()
	{
		var history = new GpuDrawTransformHistory();
		var handles = new GpuDrawHandleRegistry();
		var firstView = new GpuDrawDatabase(history, handles);
		var secondView = new GpuDrawDatabase(history, handles);
		var firstWorld = new World(WorldTag.All);
		var secondWorld = new World(WorldTag.All);

		firstView.BeginSync();
		firstView.BeginWorld(firstWorld.Id);
		firstView.TouchMesh(new Entity(1, 1), CreateTestMesh(), new Material("first-view"), Matrix4x4.Identity);
		firstView.EndSync();

		secondView.BeginSync();
		secondView.BeginWorld(secondWorld.Id);
		secondView.TouchMesh(new Entity(1, 1), CreateTestMesh(), new Material("second-view"), Matrix4x4.Identity);
		secondView.EndSync();

		var secondEntries = new List<GpuDrawEntry>();
		secondView.CollectDrawEntries(secondEntries);
		var laterHandle = secondEntries.Single().InstanceHandle;
		Assert.That(firstView.IsCurrentInstanceHandle(laterHandle), Is.False,
			"the early view copied generations before the later view allocated its slot");

		firstView.RefreshSharedHandleState();

		Assert.That(firstView.IsCurrentInstanceHandle(laterHandle), Is.True);
	}

	[Test]
	public void GpuDrawDatabase_EqualEntitiesInTwoWorlds_DoNotShareTransformHistory()
	{
		// The motion half of the same collision: one world's entity moving must not hand the other
		// world's equal entity a previous transform it never had, which would smear its motion vectors.
		var database = new GpuDrawDatabase();
		var moving = new World(WorldTag.All);
		var still = new World(WorldTag.All);
		var entity = new Entity(7, 1);
		var mesh = CreateTestMesh();
		var material = new Material("two-world-history-shader");
		var stillTransform = Matrix4x4.CreateTranslation(0.0f, 9.0f, 0.0f);
		var entries = new List<GpuDrawEntry>();

		database.BeginSync();
		database.BeginWorld(moving.Id);
		database.TouchMesh(entity, mesh, material, Matrix4x4.Identity);
		database.BeginWorld(still.Id);
		database.TouchMesh(entity, mesh, material, stillTransform);
		database.EndSync();

		database.BeginSync();
		database.BeginWorld(moving.Id);
		database.TouchMesh(entity, mesh, material, Matrix4x4.CreateTranslation(30.0f, 0.0f, 0.0f));
		database.BeginWorld(still.Id);
		database.TouchMesh(entity, mesh, material, stillTransform);
		database.EndSync();

		database.CollectDrawEntries(entries);
		var stationary = entries.Single(entry => entry.World == stillTransform);
		Assert.That(stationary.PreviousWorld, Is.EqualTo(stillTransform));
	}

	[Test]
	public void GpuDrawDatabase_DebugPrimitiveRegistrationAndUpdates_PreserveDebugPrimitiveDrawKind()
	{
		var database = new GpuDrawDatabase();
		var primitiveFactory = new DebugPrimitiveMeshFactory();
		var boxMesh = primitiveFactory.GetMesh(DebugPrimitiveType.Box);
		var sphereMesh = primitiveFactory.GetMesh(DebugPrimitiveType.Sphere);
		var entity = new Entity(3, 1);
		var updates = new List<GpuDrawUpdate>();

		database.BeginSync();
		database.TouchDebugPrimitive(
			entity,
			boxMesh,
			new ColorRGBA(0.2f, 0.4f, 0.8f, 1.0f),
			AlphaMode.Opaque,
			Matrix4x4.Identity);
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Add }));
		Assert.That(updates.All(update => update.DrawKind == GpuDrawKind.DebugPrimitive), Is.True);
		Assert.That(updates[0].Material, Is.Not.Null);
		Assert.That(updates[0].Material!.AlphaMode, Is.EqualTo(AlphaMode.Opaque));

		database.BeginSync();
		database.TouchDebugPrimitive(
			entity,
			boxMesh,
			new ColorRGBA(0.2f, 0.4f, 0.8f, 1.0f),
			AlphaMode.Opaque,
			Matrix4x4.CreateTranslation(3.0f, 0.0f, 0.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.UpdateTransform }));
		Assert.That(updates.All(update => update.DrawKind == GpuDrawKind.DebugPrimitive), Is.True);

		database.BeginSync();
		database.TouchDebugPrimitive(
			entity,
			boxMesh,
			new ColorRGBA(1.0f, 0.2f, 0.1f, 0.5f),
			AlphaMode.Opaque,
			Matrix4x4.CreateTranslation(3.0f, 0.0f, 0.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Does.Contain(GpuDrawUpdateType.UpdateMaterial));
		Assert.That(updates.All(update => update.DrawKind == GpuDrawKind.DebugPrimitive), Is.True);
		var materialUpdate = updates.Single(update => update.Type == GpuDrawUpdateType.UpdateMaterial);
		Assert.That(materialUpdate.Material, Is.Not.Null);
		Assert.That(materialUpdate.Material!.AlphaMode, Is.EqualTo(AlphaMode.Opaque));
		Assert.That(materialUpdate.Material.Color.R, Is.EqualTo(1.0f).Within(0.0001f));
		Assert.That(materialUpdate.Material.Color.A, Is.EqualTo(0.5f).Within(0.0001f));

		database.BeginSync();
		database.TouchDebugPrimitive(
			entity,
			sphereMesh,
			new ColorRGBA(1.0f, 0.2f, 0.1f, 0.5f),
			AlphaMode.Opaque,
			Matrix4x4.CreateTranslation(3.0f, 0.0f, 0.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Does.Contain(GpuDrawUpdateType.UpdateMesh));
		Assert.That(updates.All(update => update.DrawKind == GpuDrawKind.DebugPrimitive), Is.True);
		var meshUpdate = updates.Single(update => update.Type == GpuDrawUpdateType.UpdateMesh);
		Assert.That(meshUpdate.Mesh, Is.SameAs(sphereMesh));

		database.BeginSync();
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Remove }));
		Assert.That(updates.All(update => update.DrawKind == GpuDrawKind.DebugPrimitive), Is.True);
	}

	[Test]
	public void GpuDrawDatabase_DualKindRegistration_PreservesIndependentHandlesAndKinds()
	{
		var database = new GpuDrawDatabase();
		var primitiveFactory = new DebugPrimitiveMeshFactory();
		var mesh = CreateTestMesh();
		var material = new Material("mesh-shader");
		var debugMesh = primitiveFactory.GetMesh(DebugPrimitiveType.Quad);
		var meshEntity = new Entity(10, 1);
		var debugEntity = new Entity(11, 1);
		var updates = new List<GpuDrawUpdate>();

		database.BeginSync();
		database.TouchMesh(meshEntity, mesh, material, Matrix4x4.Identity);
		database.TouchDebugPrimitive(
			debugEntity,
			debugMesh,
			new ColorRGBA(0.7f, 0.1f, 0.3f, 1.0f),
			AlphaMode.Opaque,
			Matrix4x4.CreateTranslation(5.0f, 0.0f, 0.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates, Has.Count.EqualTo(2));
		Assert.That(updates.Select(update => update.DrawKind), Is.EqualTo(new[]
		{
			GpuDrawKind.Mesh,
			GpuDrawKind.DebugPrimitive
		}));
		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[]
		{
			GpuDrawUpdateType.Add,
			GpuDrawUpdateType.Add
		}));
		Assert.That(updates[0].InstanceHandle, Is.Not.EqualTo(updates[1].InstanceHandle));

		var entries = new List<GpuDrawEntry>();
		database.CollectDrawEntries(entries);

		Assert.That(entries, Has.Count.EqualTo(2));
		Assert.That(entries.Count(entry => entry.DrawKind == GpuDrawKind.Mesh), Is.EqualTo(1));
		Assert.That(entries.Count(entry => entry.DrawKind == GpuDrawKind.DebugPrimitive), Is.EqualTo(1));
		Assert.That(entries.Single(entry => entry.DrawKind == GpuDrawKind.DebugPrimitive).Mesh, Is.SameAs(debugMesh));
	}

	[Test]
	public void GpuDrawDatabase_TerrainChunkRegistration_TracksMultipleChunksPerEntity()
	{
		var database = new GpuDrawDatabase();
		var meshA = CreateTestMesh();
		var meshB = CreateOffsetMesh();
		var material = CreateTerrainMaterial();
		var entity = new Entity(20, 1);
		var updates = new List<GpuDrawUpdate>();
		var surface = CreateTerrainSurface();
		var bounds = new BoundingSphere(Vector3.Zero, 4.0f);

		database.BeginSync();
		database.TouchTerrainChunk(entity, 0, meshA, material, bounds, CreateTerrainInstanceData(), surface, Matrix4x4.Identity);
		database.TouchTerrainChunk(entity, 1, meshB, material, bounds, CreateTerrainInstanceData(offsetX: 10.0f), surface, Matrix4x4.CreateTranslation(10.0f, 0.0f, 0.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates, Has.Count.EqualTo(2));
		Assert.That(updates.All(update => update.DrawKind == GpuDrawKind.Terrain), Is.True);
		Assert.That(updates.All(update => update.Type == GpuDrawUpdateType.Add), Is.True);
		Assert.That(updates[0].InstanceHandle, Is.Not.EqualTo(updates[1].InstanceHandle));
		Assert.That(updates[0].MaterialHandle, Is.EqualTo(updates[1].MaterialHandle));

		var entries = new List<GpuDrawEntry>();
		database.CollectDrawEntries(entries);

		Assert.That(entries, Has.Count.EqualTo(2));
		Assert.That(entries.All(entry => entry.DrawKind == GpuDrawKind.Terrain), Is.True);
		Assert.That(entries.All(entry => entry.TerrainSurface.HasValue), Is.True);
		Assert.That(entries.All(entry => ReferenceEquals(entry.Material, material)), Is.True);
		Assert.That(entries[0].MaterialHandle, Is.EqualTo(entries[1].MaterialHandle));
	}

	[Test]
	public void GpuDrawDatabase_TerrainChunkUpdates_PreserveStableSubdrawIdentity()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateTestMesh();
		var material = CreateTerrainMaterial();
		var entity = new Entity(21, 1);
		var updates = new List<GpuDrawUpdate>();
		var initialSurface = CreateTerrainSurface();
		var updatedSurface = CreateTerrainSurface(heightBlendSharpness: 8.0f);
		var bounds = new BoundingSphere(Vector3.Zero, 4.0f);

		database.BeginSync();
		database.TouchTerrainChunk(entity, 0, mesh, material, bounds, CreateTerrainInstanceData(), initialSurface, Matrix4x4.Identity);
		database.EndSync();
		database.ConsumeUpdates(updates);
		var initialInstanceHandle = updates[0].InstanceHandle;
		var initialMaterialHandle = updates[0].MaterialHandle;

		database.BeginSync();
		database.TouchTerrainChunk(entity, 0, mesh, material, bounds, CreateTerrainInstanceData(offsetX: 2.0f), initialSurface, Matrix4x4.CreateTranslation(2.0f, 0.0f, 0.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.UpdateTransform }));
		Assert.That(updates[0].InstanceHandle, Is.EqualTo(initialInstanceHandle));
		Assert.That(updates[0].MaterialHandle, Is.EqualTo(initialMaterialHandle));

		database.BeginSync();
		database.TouchTerrainChunk(entity, 0, mesh, material, bounds, CreateTerrainInstanceData(offsetX: 2.0f), updatedSurface, Matrix4x4.CreateTranslation(2.0f, 0.0f, 0.0f));
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Does.Contain(GpuDrawUpdateType.UpdateMaterial));
		Assert.That(updates.All(update => update.InstanceHandle.Equals(initialInstanceHandle)), Is.True);
		Assert.That(updates.All(update => update.MaterialHandle.Equals(initialMaterialHandle)), Is.True);
		Assert.That(updates.Single(update => update.Type == GpuDrawUpdateType.UpdateMaterial).TerrainSurface!.Value.HeightBlendSharpness, Is.EqualTo(8.0f).Within(0.0001f));

		database.BeginSync();
		database.EndSync();
		database.ConsumeUpdates(updates);

		Assert.That(updates.Select(update => update.Type), Is.EqualTo(new[] { GpuDrawUpdateType.Remove }));
		Assert.That(updates[0].InstanceHandle, Is.EqualTo(initialInstanceHandle));
	}

	[Test]
	public void GpuDrawData_SharedGpuStructSizesRemain16ByteAligned()
	{
		AssertGpuStructSizeIs16ByteAligned<GpuInstanceData>();
		AssertGpuStructSizeIs16ByteAligned<GpuMaterialData>();
		AssertGpuStructSizeIs16ByteAligned<GpuDrawBatchData>();
		AssertGpuStructSizeIs16ByteAligned<GpuTerrainMaterialData>();
		AssertGpuStructSizeIs16ByteAligned<GpuTerrainLayerData>();
		AssertGpuStructSizeIs16ByteAligned<GpuMeshData>();
		AssertGpuStructSizeIs16ByteAligned<GpuDrawCommand>();
		AssertGpuStructSizeIs16ByteAligned<GpuDrawArgs>();
		AssertGpuStructSizeIs16ByteAligned<GpuDrawInstanceUpdateData>();
		AssertGpuStructSizeIs16ByteAligned<GpuDrawMeshUpdateData>();
		AssertGpuStructSizeIs16ByteAligned<GpuDrawMaterialUpdateData>();
		AssertGpuStructSizeIs16ByteAligned<GpuTerrainMaterialUpdateData>();
		AssertGpuStructSizeIs16ByteAligned<GpuTerrainLayerUpdateData>();
	}

	// What the render thread does with a snapshot whose scene it draws: the GPU draw pass consumes its updates.
	private static void ConsumeRenderedSnapshot(FrameSnapshotBuffer buffer, List<GpuDrawUpdate> updates)
	{
		Assert.That(buffer.TryConsumeLatest(out var snapshot), Is.True);
		snapshot.GpuDrawDatabase.ConsumeUpdates(updates);
	}

	private static void WriteEntity(
		GpuDrawDatabase database,
		Entity entity,
		Mesh mesh,
		Material material,
		float translationX)
	{
		database.BeginSync();
		database.TouchMesh(entity, mesh, material, Matrix4x4.CreateTranslation(translationX, 0.0f, 0.0f));
		database.EndSync();
	}

	private static Material CreateTerrainMaterial()
	{
		return new Material("__terrain__")
		{
			Color = ColorRGBA.White,
			AlphaMode = AlphaMode.Opaque,
			AlphaCutoff = 0.0f,
			MetallicFactor = 0.0f,
			RoughnessFactor = 1.0f,
			EmissiveFactor = Vector3.Zero,
			EmissiveIntensity = 0.0f
		};
	}

	internal struct RemovableTestComponent : IEntityComponent
	{
	}

	private static Mesh CreateTestMesh()
	{
		return new Mesh(
			[
				new Vector4(0.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(1.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(0.0f, 1.0f, 0.0f, 1.0f)
			],
			[0u, 1u, 2u]);
	}

	private static Mesh CreateOffsetMesh()
	{
		return new Mesh(
			[
				new Vector4(0.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(2.0f, 0.0f, 0.0f, 1.0f),
				new Vector4(0.0f, 2.0f, 0.0f, 1.0f)
			],
			[0u, 1u, 2u]);
	}

	private static Camera CreateCamera()
	{
		var camera = new Camera
		{
			ScreenResolution = new Int2(1280, 720),
			NearPlane = Camera.DefaultNearPlane,
			FarPlane = Camera.DefaultFarPlane
		};
		camera.SetPerspective(70.0f);
		return camera;
	}

	private static WorldTransform CreateCameraTransform(float translationX)
	{
		return new WorldTransform
		{
			LocalToWorld = Matrix4x4.CreateTranslation(translationX, 0.0f, 0.0f),
			WorldToLocal = Matrix4x4.CreateTranslation(-translationX, 0.0f, 0.0f)
		};
	}

	private static TerrainDrawSurface CreateTerrainSurface(float heightBlendSharpness = 4.0f, float autoMaterialBlendDegrees = 6.0f)
	{
		return TerrainDrawSurface.ForSingleTile(
			heightmap: null,
			layerIndexMap: null,
			layerWeightMap: null,
			heightScale: 16.0f,
			layerCount: 1,
			heightBlendSharpness: heightBlendSharpness,
			autoMaterialBlendDegrees: autoMaterialBlendDegrees,
			layers:
			[
				new TerrainResolvedLayer(null, null, null, null, 8.0f)
			]);
	}

	private static TerrainChunkInstanceData CreateTerrainInstanceData(float offsetX = 0.0f)
	{
		return new TerrainChunkInstanceData(
			new Vector4(offsetX, 0.0f, 8.0f, 8.0f),
			new Vector4(0.25f, 0.25f, 0.0f, 0.0f));
	}

	private static void AssertGpuStructSizeIs16ByteAligned<T>() where T : unmanaged
	{
		var size = Marshal.SizeOf<T>();
		Assert.That(
			size % 16,
			Is.EqualTo(0),
			$"{typeof(T).Name} size must remain a multiple of 16 bytes to match shader structured-buffer layout. Actual size: {size}.");
	}
}
