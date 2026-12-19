using WolfEngine.Animation;
using WolfEngine.ECS;
using WolfEngine.Profiling;
using WolfEngine.Rendering;
using System.Numerics;
using WolfEngine.Rendering.Passes;
using WolfEngine.Vfx;

namespace WolfEngine;

internal readonly record struct RenderViewSubmission(
	RenderViewId View,
	Camera Camera,
	WorldTransform CameraWorldTransform,
	RenderConfig Config);

internal interface IRenderPipeline
{
	void Run(Action? startup = null);

	/// <summary>
	/// Starts rendering on the calling thread without taking it over, for hosts that own their main loop, such as
	/// iOS apps driven by the display. Call <see cref="RenderFrame"/> once per frame on the same thread, then
	/// <see cref="Stop"/>, which also runs if <see cref="Start"/> throws.
	/// </summary>
	void Start(Action? startup = null);

	/// <summary>Renders one frame. Returns false once rendering has been asked to stop.</summary>
	bool RenderFrame();

	void Stop();

	void PublishSnapshot(Camera camera, WorldTransform cameraWorldTransform, RenderConfig config,
		IReadOnlyList<World> worlds);

	void PublishSnapshot(IReadOnlyList<RenderViewSubmission> views);
}

internal class RenderPipeline : IRenderPipeline
{
	// Both snapshot databases consume the change, then one additional snapshot settles motion history.
	private const int DirtyWorldTransformSyncCount = 3;

	/// <summary>
	/// Finds the nearest <see cref="LodGroup"/> at or above a mesh renderer and returns what the GPU cull needs to pick
	/// the group's level for it. A renderer outside any group, or under one without bounds, gets the default, and
	/// picks a level from its own mesh. Runs only for renderers whose transform changed, which moving the group does.
	/// </summary>
	private static GpuDrawLod ResolveLodGroupMembership(World world, Entity entity)
	{
		const int maxDepth = 64;
		var current = entity;
		for (var depth = 0; depth < maxDepth; depth++)
		{
			if (world.HasComponent<LodGroup>(current))
			{
				return CreateLodGroupMembership(world, entity, current);
			}

			if (world.HasComponent<Parent>(current) == false)
			{
				return default;
			}

			current = world.GetComponent<Parent>(current).Value;
		}

		return default;
	}

	private static GpuDrawLod CreateLodGroupMembership(World world, Entity renderer, Entity groupEntity)
	{
		var group = world.GetComponent<LodGroup>(groupEntity);
		if (group.IsValid == false ||
		    world.HasComponent<WorldTransform>(groupEntity) == false)
		{
			return default;
		}

		var groupWorld = world.GetComponent<WorldTransform>(groupEntity).LocalToWorld;
		var center = Vector3.Transform(group.BoundsCenter, groupWorld);
		var scale = MathF.Max(
			new Vector3(groupWorld.M11, groupWorld.M12, groupWorld.M13).Length(),
			MathF.Max(
				new Vector3(groupWorld.M21, groupWorld.M22, groupWorld.M23).Length(),
				new Vector3(groupWorld.M31, groupWorld.M32, groupWorld.M33).Length()));

		var firstLevel = 0;
		var lastLevel = -1;
		if (world.HasComponent<LodGroupMember>(renderer))
		{
			var member = world.GetComponent<LodGroupMember>(renderer);
			firstLevel = member.FirstLevel;
			lastLevel = member.LastLevel;
		}

		return new GpuDrawLod(
			new Vector4(center, group.BoundsRadius * scale),
			group.ScreenSizes,
			firstLevel,
			lastLevel);
	}
	// Both snapshot databases consume the removal; motion history is dropped along with the draw.
	private const int WorldTransformRemovalSyncCount = 2;
	private const int DdgiDebugProbeEntityBaseIndex = -2_000_000_000;
	private const float DdgiDebugProbeInstanceMarker = 1.0f;
	private readonly RenderGraph _renderGraph;
	private readonly TerrainRuntimeCache _terrainRuntimeCache = new();
	private readonly FoliageRuntimeCache _foliageRuntimeCache = new();
	private readonly FoliageDrawGather _foliageDrawGather = new();
	private readonly WaterRuntimeCache _waterRuntimeCache = new();
	private readonly TerrainDetailRuntimeCache _terrainDetailRuntimeCache = new();
	private readonly TerrainFoliageOccupancyCache _foliageOccupancyCache = new();
	private readonly DebugPrimitiveMeshFactory _debugPrimitiveMeshFactory = new();
	private readonly Dictionary<GpuDrawDatabase, List<World>> _renderWorldsByDatabase = new();
	private readonly Dictionary<GpuDrawDatabase, int> _forcedReconcileSnapshotsByDatabase = new();
	private readonly Dictionary<GpuDrawDatabase, bool> _gpuHardeningStressByDatabase = new();
	private readonly List<Entity> _dirtyWorldTransformRemovalScratch = new();
	private readonly List<PendingDetailFoliage> _pendingDetailFoliage = new();
	private readonly List<ActiveRenderVolume> _activeRenderVolumes = new();
	private readonly VfxService? _vfx;
	private int _stressFrame;

	public RenderPipeline(RenderGraph renderGraph)
		: this(renderGraph, null)
	{
	}

	public RenderPipeline(RenderGraph renderGraph, VfxService? vfx)
	{
		_renderGraph = renderGraph ?? throw new ArgumentNullException(nameof(renderGraph));
		_vfx = vfx;
	}

	public void Run(Action? startup = null)
	{
		try
		{
			_renderGraph.Startup(startup ?? (() => { }), static _ => { });
		}
		finally
		{
			_renderGraph.CompleteSnapshotPublishing();
		}
	}

	public void Start(Action? startup = null)
	{
		_renderGraph.Start(startup ?? (() => { }), static _ => { });
	}

	public bool RenderFrame()
	{
		return _renderGraph.RenderFrame();
	}

	public void Stop()
	{
		try
		{
			_renderGraph.Stop();
		}
		finally
		{
			_renderGraph.CompleteSnapshotPublishing();
		}
	}

	public void PublishSnapshot(Camera camera, WorldTransform cameraWorldTransform, RenderConfig config,
		IReadOnlyList<World> worlds)
	{
		using (FrameProfiler.Instance.Measure("Build Snapshot"))
		{
			FrameSnapshot frameSnapshot;
			RenderViewSnapshot snapshot;
			using (FrameProfiler.Instance.Measure("Wait for snapshot"))
			{
				if (_renderGraph.TryBeginSnapshotWrite(out frameSnapshot) == false)
				{
					return;
				}

				snapshot = _renderGraph.TryGetViewBinding(RenderViewId.Primary, out var world, out var generation)
					? frameSnapshot.BindView(RenderViewId.Primary, world, generation)
					: frameSnapshot.GetOrCreateView(RenderViewId.Primary);
				PrepareViewSnapshot(snapshot, camera, cameraWorldTransform, config, worlds);
			}

			PopulateSnapshot(snapshot, cameraWorldTransform, config, worlds);
			ExtractRenderFeatures(snapshot, worlds);
			if (worlds.Count > 0 && worlds[0] is { } firstWorld)
			{
				ExtractVfx(frameSnapshot, snapshot, firstWorld);
			}

			if (_renderGraph.TryPublishSnapshot() == false)
			{
				return;
			}

			_stressFrame++;
		}
	}

	public void PublishSnapshot(IReadOnlyList<RenderViewSubmission> views)
	{
		ArgumentNullException.ThrowIfNull(views);
		if (views.Count == 0)
		{
			throw new ArgumentException("At least one render view submission is required.", nameof(views));
		}

		var worlds = new World[views.Count];
		var bindingGenerations = new long[views.Count];
		var submittedViews = new HashSet<RenderViewId>();
		for (var i = 0; i < views.Count; i++)
		{
			var submission = views[i];
			if (submission.View.IsValid == false)
			{
				throw new ArgumentException($"Submission {i} has an invalid render view id.", nameof(views));
			}
			if (submittedViews.Add(submission.View) == false)
			{
				throw new ArgumentException($"View {submission.View} was submitted more than once.", nameof(views));
			}
			if (_renderGraph.TryGetViewBinding(submission.View, out worlds[i], out bindingGenerations[i]) == false)
			{
				throw new InvalidOperationException(
					$"View {submission.View} is not bound to a world. Create the view before submitting it.");
			}
			ArgumentNullException.ThrowIfNull(submission.Config);
		}

		using (FrameProfiler.Instance.Measure("Build Snapshot"))
		{
			FrameSnapshot frameSnapshot;
			using (FrameProfiler.Instance.Measure("Wait for snapshot"))
			{
				if (_renderGraph.TryBeginSnapshotWrite(out frameSnapshot) == false)
				{
					return;
				}
			}

			for (var i = 0; i < views.Count; i++)
			{
				var submission = views[i];
				var snapshot = frameSnapshot.BindView(submission.View, worlds[i], bindingGenerations[i]);
				PrepareViewSnapshot(
					snapshot,
					submission.Camera,
					submission.CameraWorldTransform,
					submission.Config,
					[worlds[i]]);
				PopulateSnapshot(
					snapshot,
					submission.CameraWorldTransform,
					submission.Config,
					[worlds[i]]);
				ExtractRenderFeatures(snapshot, [worlds[i]]);
				ExtractVfx(frameSnapshot, snapshot, worlds[i]);
			}

			// Every database copies the process-wide generation tables after all gathers. A later view can
			// allocate a shared draw, mesh or material slot that an earlier view must see this same frame.
			using (FrameProfiler.Instance.Measure("Refresh shared handles"))
			{
				for (var i = 0; i < frameSnapshot.Views.Count; i++)
				{
					frameSnapshot.Views[i].GpuDrawDatabase.RefreshSharedHandleState();
				}
			}

			if (_renderGraph.TryPublishSnapshot() == false)
			{
				return;
			}

			_stressFrame++;
		}
	}

	private void ExtractRenderFeatures(RenderViewSnapshot snapshot, IReadOnlyList<World> worlds)
	{
		using (FrameProfiler.Instance.Measure("Extract Render Features"))
		{
			for (var i = 0; i < worlds.Count; i++)
			{
				snapshot.ExtractRenderFeatures(worlds[i], _renderGraph.RenderFeatures);
			}
		}
	}

	private void ExtractVfx(FrameSnapshot frameSnapshot, RenderViewSnapshot snapshot, World world)
	{
		if (_vfx is null)
		{
			return;
		}

		using (FrameProfiler.Instance.Measure("Extract VFX"))
		{
			snapshot.VfxFrame = frameSnapshot.ExtractVfx(world, _vfx, _renderGraph);
		}
	}

	private void PrepareViewSnapshot(
		RenderViewSnapshot snapshot,
		Camera camera,
		WorldTransform cameraWorldTransform,
		RenderConfig config,
		IReadOnlyList<World> worlds)
	{
		snapshot.SetCamera(camera, cameraWorldTransform);
		snapshot.SetConfig(config);
		ApplyRenderVolumes(snapshot.Config, cameraWorldTransform.LocalToWorld.Translation, worlds);
		// Everything below reads the resolved settings, since a volume can change the colour grading table.
		config = snapshot.Config;

		var lookupTableRef = config.ColorGrading.LookupTable;
		var lookupTable = lookupTableRef.IsValid ? lookupTableRef.Asset : null;
		if (lookupTable is not null)
		{
			_renderGraph.EnsureTextureResources(lookupTable.Texture);
		}

		snapshot.SetColorGradingLookupTable(lookupTable);

		var hdriRef = config.Sky.Hdri.Texture;
		var hdri = config.Sky.Mode == SkyConfigMode.Hdri && hdriRef.IsValid
			? hdriRef.Asset
			: null;
		if (hdri is not null)
		{
			_renderGraph.EnsureTextureResources(hdri);
		}

		snapshot.SetSkyHdri(hdri);
	}

	/// <summary>
	/// Blends the render volumes around the camera into the snapshot's copy of the config. Without volumes the
	/// config is the scene's as it stands. See docs/render-volumes.md.
	/// </summary>
	private void ApplyRenderVolumes(RenderConfig resolvedConfig, Vector3 cameraPosition, IReadOnlyList<World> worlds)
	{
		using (FrameProfiler.Instance.Measure("Resolve render volumes"))
		{
			_activeRenderVolumes.Clear();
			for (var i = 0; i < (worlds?.Count ?? 0); i++)
			{
				if (worlds![i] is { } world)
				{
					RenderVolumeResolver.Collect(world, cameraPosition, _activeRenderVolumes);
				}
			}

			if (_activeRenderVolumes.Count > 0)
			{
				RenderVolumeResolver.Resolve(resolvedConfig, _activeRenderVolumes);
			}
		}
	}

	private void PopulateSnapshot(
		RenderViewSnapshot snapshot,
		WorldTransform cameraWorldTransform,
		RenderConfig config,
		IReadOnlyList<World> worlds)
	{
			var sunDirection = Vector3.Normalize(new Vector3(0.2f, 0.9f, 0.3f));
			var sunIlluminance = Vector3.One;
			var hasSunDirection = false;
			var gpuDrawDatabase = snapshot.GpuDrawDatabase;
			var cameraOrigin = Vector3.Zero;
			if (Matrix4x4.Decompose(cameraWorldTransform.LocalToWorld, out _, out _, out cameraOrigin))
			{
			}
			var renderWorldListChanged = HasRenderWorldListChanged(gpuDrawDatabase, worlds);
			var gpuHardeningStressEnabled = GraphicsConfig.GpuHardeningStressEnabled;
			if (ConsumeWorldTransformRemovalOverflow(worlds))
			{
				// Removals were dropped; both snapshot databases rebuild from the live worlds.
				_forcedReconcileSnapshotsByDatabase[gpuDrawDatabase] = WorldTransformRemovalSyncCount;
			}
			_forcedReconcileSnapshotsByDatabase.TryGetValue(gpuDrawDatabase, out var forcedReconcileSnapshotCount);
			_gpuHardeningStressByDatabase.TryGetValue(gpuDrawDatabase, out var gpuHardeningStressWasEnabled);
			var reconcilePersistentMeshes = renderWorldListChanged ||
			                                gpuHardeningStressEnabled ||
			                                (gpuHardeningStressWasEnabled && gpuHardeningStressEnabled == false) ||
			                                forcedReconcileSnapshotCount > 0;
			_gpuHardeningStressByDatabase[gpuDrawDatabase] = gpuHardeningStressEnabled;
			if (forcedReconcileSnapshotCount > 1)
			{
				_forcedReconcileSnapshotsByDatabase[gpuDrawDatabase] = forcedReconcileSnapshotCount - 1;
			}
			else if (forcedReconcileSnapshotCount == 1)
			{
				_forcedReconcileSnapshotsByDatabase.Remove(gpuDrawDatabase);
			}
			using (FrameProfiler.Instance.Measure("Begin Sync"))
			{
				gpuDrawDatabase.BeginSync(reconcilePersistentMeshes);
				_waterRuntimeCache.BeginSync();
			}

			for (var i = 0; i < (worlds?.Count ?? 0); i++)
			{
				var world = worlds![i];
				if (world is null)
				{
					continue;
				}

				gpuDrawDatabase.BeginWorld(world.Id);

				using (FrameProfiler.Instance.Measure("Remove meshes"))
				{
					RemoveMeshesForWorldTransformRemovals(world, gpuDrawDatabase);
				}

				using (FrameProfiler.Instance.Measure("Gather meshes"))
				{
					if (reconcilePersistentMeshes)
					{
						foreach (var entry in world.View<MeshRenderer>())
						{
							if (world.HasComponent<DirtyWorldTransform>(entry.Entity))
							{
								world.GetComponent<DirtyWorldTransform>(entry.Entity).Consumed = 0;
							}
							else
							{
								world.AddComponent<DirtyWorldTransform>(entry.Entity);
							}
						}
					}

					foreach (var entry in world.View<WorldTransform, MeshRenderer, DirtyWorldTransform>())
					{
						ref var transform = ref entry.First;
						ref var meshRenderer = ref entry.Second;

						ref var dirty = ref entry.Third;
						dirty.Consumed++;
						if (meshRenderer.TryValidate() == false) continue;

						var mesh = meshRenderer.Mesh;
						var material = meshRenderer.Material;

						if (gpuHardeningStressEnabled)
						{
							var churnKey = entry.Entity.Index + _stressFrame;
							if ((churnKey % 7) == 0)
							{
								// Force structural remove/add churn by skipping this entity for the frame.
								continue;
							}

							if ((churnKey % 5) == 0)
							{
								var toggled = ((_stressFrame / 30) & 1) == 0;
								material.AlphaMode = toggled ? AlphaMode.AlphaTest : AlphaMode.Opaque;
								material.AlphaCutoff = toggled ? 0.4f : 0.0f;
							}
						}


						var transformMatrix = transform.LocalToWorld;
						gpuDrawDatabase.TouchPersistentMesh(
							entry.Entity,
							mesh,
							material,
							transformMatrix,
							ResolveLodGroupMembership(world, entry.Entity));
					}
				}

				using (FrameProfiler.Instance.Measure("Gather skinned meshes"))
				{
                    long paletteTicks = 0, snapshotTicks = 0, drawTicks = 0;
					foreach (var entry in world.View<WorldTransform, SkinnedMeshRenderer>())
					{
						ref var transform = ref entry.First;
						ref var skinnedRenderer = ref entry.Second;

						if (skinnedRenderer.TryValidate() == false) continue;

						var sourceMesh = skinnedRenderer.Mesh;
						var material = skinnedRenderer.Material;

						// Every instance owns a copy of the mesh so the skinning pass has somewhere
						// private to write. It is a distinct Mesh reference, which is also what earns
						// it its own draw handle and its own bottom-level acceleration structure.
						skinnedRenderer.SkinnedInstance ??= sourceMesh.CreateSkinnedInstance(skinnedRenderer.BoundsExpansion);
						var instanceMesh = skinnedRenderer.SkinnedInstance;

						var animatorEntity = skinnedRenderer.AnimatorEntity.IsValid
							? skinnedRenderer.AnimatorEntity
							: entry.Entity;
						if (world.HasComponent<Animator>(animatorEntity) == false) continue;

						ref var animator = ref world.GetComponent<Animator>(animatorEntity);
						if (animator.SkinningMatrices is not { Length: > 0 } skinningMatrices) continue;
						if (animator.PreviousSkinningMatrices is not { Length: > 0 } previousSkinningMatrices) continue;

						var paletteStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        var meshToAnimator = world.HasComponent<WorldTransform>(animatorEntity)
                            ? transform.LocalToWorld * world.GetComponent<WorldTransform>(animatorEntity).WorldToLocal
                            : transform.LocalToWorld;
                        skinnedRenderer.PrepareSkinningPalette(skinningMatrices, previousSkinningMatrices, animator.PoseGeneration, meshToAnimator);
						var hasPoseBounds = skinnedRenderer.UpdatePoseBounds(sourceMesh);
                        paletteTicks += System.Diagnostics.Stopwatch.GetTimestamp() - paletteStart;
                        var snapshotStart = System.Diagnostics.Stopwatch.GetTimestamp();
                        snapshot.AddSkinning(sourceMesh, instanceMesh, skinnedRenderer.LocalSkinningMatrices,
                            skinnedRenderer.PreviousLocalSkinningMatrices, skinnedRenderer.LocalPoseGeneration);
						snapshotTicks += System.Diagnostics.Stopwatch.GetTimestamp() - snapshotStart;
                        var drawStart = System.Diagnostics.Stopwatch.GetTimestamp();
						// Bounds fitted to the pose being drawn, since the bind pose's say little about it.
						if (hasPoseBounds && skinnedRenderer.TryGetPoseBounds(out var poseBounds))
						{
							gpuDrawDatabase.TouchMesh(entry.Entity, instanceMesh, material, transform.LocalToWorld, poseBounds);
						}
						else
						{
							gpuDrawDatabase.TouchMesh(entry.Entity, instanceMesh, material, transform.LocalToWorld);
						}

                        drawTicks += System.Diagnostics.Stopwatch.GetTimestamp() - drawStart;
					}
                    FrameProfiler.Instance.RecordElapsed("Skin palette conversion", paletteTicks);
                    FrameProfiler.Instance.RecordElapsed("Skin snapshot copy", snapshotTicks);
                    FrameProfiler.Instance.RecordElapsed("Skin draw registration", drawTicks);
				}

				using (FrameProfiler.Instance.Measure("Gather outlines"))
				{
					// Runs after the skinned gather so a skinned entity's per-instance mesh
					// already exists; outlining the source mesh would trace the bind pose.
					foreach (var entry in world.View<WorldTransform, OutlineHighlight>())
					{
						if (TryResolveOutlineMesh(world, entry.Entity, out var outlineMesh) == false)
						{
							continue;
						}

						ref var outline = ref entry.Second;
						snapshot.AddOutline(
							outlineMesh,
							entry.First.LocalToWorld,
							outline.Color,
							outline.GetResolvedThicknessPixels());
					}

					foreach (var entry in world.View<WorldTransform, TerrainComponent, FoliageOutlineHighlight>())
					{
						GatherFoliageOutline(snapshot, entry.First.LocalToWorld, entry.Second, entry.Third);
					}
				}

				using (FrameProfiler.Instance.Measure("Clean used dirties"))
				{
					_dirtyWorldTransformRemovalScratch.Clear();
					foreach (var entry in world.View<DirtyWorldTransform>())
					{
						ref var dirty = ref entry.First;
						if (dirty.Consumed >= DirtyWorldTransformSyncCount ||
						    (dirty.Consumed == 0 && world.IsEffectivelyEnabled<MeshRenderer>(entry.Entity) == false))
						{
							_dirtyWorldTransformRemovalScratch.Add(entry.Entity);
						}
					}

					for (var dirtyIndex = 0; dirtyIndex < _dirtyWorldTransformRemovalScratch.Count; dirtyIndex++)
					{
						world.RemoveComponent<DirtyWorldTransform>(_dirtyWorldTransformRemovalScratch[dirtyIndex]);
					}
				}

				using (FrameProfiler.Instance.Measure("Gather debug primitives"))
				{
					foreach (var entry in world.View<WorldTransform, DebugPrimitiveRenderer>())
					{
						ref var transform = ref entry.First;
						ref var debugPrimitive = ref entry.Second;
						var primitiveMesh = _debugPrimitiveMeshFactory.GetMesh(debugPrimitive.GetResolvedPrimitiveType());
						gpuDrawDatabase.TouchDebugPrimitive(
							entry.Entity,
							primitiveMesh,
							debugPrimitive.Tint,
							debugPrimitive.GetResolvedAlphaMode(),
							transform.LocalToWorld);
					}
				}

				using (FrameProfiler.Instance.Measure("Gather terrain"))
				{
					_pendingDetailFoliage.Clear();
					foreach (var entry in world.View<WorldTransform, TerrainComponent>())
					{
						_terrainRuntimeCache.CollectSharedTerrain(
							_renderGraph,
							world,
							entry.Entity,
							ref entry.Second,
							entry.First,
							cameraOrigin,
							gpuDrawDatabase);

						TerrainFoliageMigration.TryMigrate(entry.Second);
						TerrainFoliageRuntime? foliageRuntime = null;
						using (FrameProfiler.Instance.Measure("Resolve foliage"))
						{
							if (entry.Second.TerrainAsset.Asset is { } terrainAsset)
							{
								foliageRuntime = _foliageRuntimeCache.Resolve(terrainAsset, _renderGraph);
							}
						}

						if (foliageRuntime is not null)
						{
							using (FrameProfiler.Instance.Measure("Gather foliage"))
							{
								_foliageDrawGather.Gather(
									gpuDrawDatabase,
									entry.Entity,
									foliageRuntime,
									entry.First.LocalToWorld,
									cameraOrigin);
							}
						}

						using (FrameProfiler.Instance.Measure("Collect detail foliage"))
						{
							CollectDetailFoliage(entry.Entity, ref entry.Second, entry.First.LocalToWorld, cameraOrigin);
						}
					}

					using (FrameProfiler.Instance.Measure("Touch detail foliage"))
					{
						TouchDetailFoliage(gpuDrawDatabase);
					}
				}

				using (FrameProfiler.Instance.Measure("Gather water"))
				{
					_waterRuntimeCache.Gather(_renderGraph, world, gpuDrawDatabase, cameraOrigin);
				}

				using (FrameProfiler.Instance.Measure("Gather lights"))
				{
					foreach (var entry in world.View<WorldTransform, Light>())
					{
						ref var transform = ref entry.First;
						ref var light = ref entry.Second;
						snapshot.AddLight(light, transform.LocalToWorld);
						if (hasSunDirection == false && light.Type == LightType.Directional)
						{
							var forward = Vector3.TransformNormal(Vector3.UnitZ, transform.LocalToWorld);
							if (forward == Vector3.Zero)
							{
								forward = new Vector3(0, -1, 0);
							}

							sunDirection = Vector3.Normalize(forward);
							sunIlluminance = new Vector3(light.Color.R, light.Color.G, light.Color.B) * light.Intensity;
							hasSunDirection = true;
						}
					}

					snapshot.SetSun(sunDirection, sunIlluminance);
				}

				using (FrameProfiler.Instance.Measure("Gather decals"))
				{
					CollectDecalProjectors(snapshot, world, _renderGraph);
				}

				using (FrameProfiler.Instance.Measure("Gather fog volumes"))
				{
					foreach (var entry in world.View<WorldTransform, FogVolume>())
					{
						if (entry.Second.IsValid)
						{
							snapshot.AddFogVolume(entry.Second, entry.First.LocalToWorld);
						}
					}
				}
			}

			using (FrameProfiler.Instance.Measure("Gather DDGI probe debug primitives"))
			{
				// Debug probes use synthetic negative entity ids. Their world scope is view-specific too:
				// two views must never share a draw handle just because both show probe number zero.
				gpuDrawDatabase.BeginWorld(-snapshot.View.Index - 1);
				CollectDdgiProbeDebugPrimitives(
					config,
					cameraOrigin,
					gpuDrawDatabase,
					_debugPrimitiveMeshFactory);
			}

			using (FrameProfiler.Instance.Measure("End foliage sync"))
			{
				_foliageDrawGather.EndSync(gpuDrawDatabase);
			}

			using (FrameProfiler.Instance.Measure("End water sync"))
			{
				snapshot.SetWater(_waterRuntimeCache.EndSync(worlds));
			}

			using (FrameProfiler.Instance.Measure("End draw sync"))
			{
				gpuDrawDatabase.EndSync();
				TrackNewMaterials(gpuDrawDatabase);
			}
	}

	/// <summary>
	/// Hands the render graph the materials draws started using this sync, before the snapshot is published, so a
	/// material created or assigned in gameplay is built at the start of the frame that first draws it.
	/// </summary>
	private void TrackNewMaterials(GpuDrawDatabase gpuDrawDatabase)
	{
		var materials = gpuDrawDatabase.NewMaterials;
		for (var i = 0; i < materials.Count; i++)
		{
			_renderGraph.TrackMaterial(materials[i]);
		}
	}

	/// <summary>
	/// Adds a terrain's detail foliage, grown from its layers' biomes, once the terrain has a material to draw with.
	/// </summary>
	/// <summary>
	/// Resolves a terrain's detail foliage for this view, to be touched once every terrain is collected: the view's
	/// candidate budget is shared by all of them, so their distance scale depends on every terrain the view draws.
	/// </summary>
	private void CollectDetailFoliage(
		Entity entity,
		ref TerrainComponent terrain,
		in Matrix4x4 localToWorld,
		Vector3 cameraOrigin)
	{
		TerrainFoliageOccupancy? occupancy = null;
		if (terrain.TerrainAsset.Asset is { } terrainAsset &&
		    terrain.TryResolveTileLayout(out var layout))
		{
			occupancy = _foliageOccupancyCache.Resolve(terrainAsset, layout);
		}

		if (terrain.Material is not { } terrainMaterial ||
		    terrain.ResolveLayerSet().Asset is not { } layerSet ||
		    _terrainDetailRuntimeCache.ResolveContent(layerSet, _renderGraph) is not { } content ||
		    Matrix4x4.Invert(localToWorld, out var worldToLocal) == false)
		{
			return;
		}

		_pendingDetailFoliage.Add(new PendingDetailFoliage(
			entity,
			content,
			localToWorld,
			terrainMaterial,
			terrain.GetResolvedTileSize(),
			terrain.GetResolvedHeightScale(),
			Vector3.Transform(cameraOrigin, worldToLocal),
			occupancy));
	}

	/// <summary>
	/// Touches every collected terrain's detail foliage at one distance scale, which keeps the candidates the view
	/// generates across all of its terrains within <see cref="TerrainDetailRuntime.MaxCandidateCount"/>.
	/// </summary>
	private void TouchDetailFoliage(GpuDrawDatabase gpuDrawDatabase)
	{
		var requested = 0.0;
		for (var i = 0; i < _pendingDetailFoliage.Count; i++)
		{
			requested += _pendingDetailFoliage[i].Content.RequestedCandidateCount;
		}

		var distanceScale = TerrainDetailRuntime.GetViewDistanceScale(requested);
		for (var i = 0; i < _pendingDetailFoliage.Count; i++)
		{
			var pending = _pendingDetailFoliage[i];
			var detail = TerrainDetailRuntimeCache.GetRuntime(pending.Content, distanceScale);
			if (detail.ChunkCount == 0)
			{
				continue;
			}

			FoliageDrawGather.TouchDetailResourceAnchors(gpuDrawDatabase, pending.Entity, detail);
			gpuDrawDatabase.TouchDetailFoliage(
				pending.Entity,
				detail,
				pending.LocalToWorld,
				pending.TerrainMaterial,
				pending.TileSize,
				pending.HeightScale,
				pending.LocalCamera,
				pending.Occupancy);
		}

		_pendingDetailFoliage.Clear();
	}

	/// <summary>A terrain's detail foliage resolved for this view, waiting for the view's distance scale.</summary>
	private readonly record struct PendingDetailFoliage(
		Entity Entity,
		TerrainDetailContent Content,
		Matrix4x4 LocalToWorld,
		Material TerrainMaterial,
		Vector2 TileSize,
		float HeightScale,
		Vector3 LocalCamera,
		TerrainFoliageOccupancy? Occupancy);

	internal static void RemoveMeshesForWorldTransformRemovals(World world, GpuDrawDatabase gpuDrawDatabase)
	{
		var removals = world.WorldTransformRemovals;
		for (var i = 0; i < removals.Length; i++)
		{
			ref var removal = ref removals[i];
			removal.Consumed++;

			var entity = removal.Entity;
			if (world.IsAlive(entity) &&
			    world.IsEffectivelyEnabled<WorldTransform>(entity) &&
			    world.IsEffectivelyEnabled<MeshRenderer>(entity))
			{
				// Another component was removed or disabled, or the renderer came back; resync instead of removing.
				world.MarkWorldTransformChanged(entity);
				continue;
			}

			gpuDrawDatabase.RemovePersistentMesh(entity);
		}

		world.PruneWorldTransformRemovals(WorldTransformRemovalSyncCount);
	}

	private static bool ConsumeWorldTransformRemovalOverflow(IReadOnlyList<World> worlds)
	{
		var overflowed = false;
		for (var i = 0; i < (worlds?.Count ?? 0); i++)
		{
			if (worlds![i] is { } world && world.ConsumeWorldTransformRemovalOverflow())
			{
				overflowed = true;
			}
		}

		return overflowed;
	}

	private bool HasRenderWorldListChanged(GpuDrawDatabase database, IReadOnlyList<World> worlds)
	{
		if (_renderWorldsByDatabase.TryGetValue(database, out var previousWorlds) == false)
		{
			previousWorlds = new List<World>();
			_renderWorldsByDatabase.Add(database, previousWorlds);
		}

		var worldIndex = 0;
		var changed = false;
		for (var i = 0; i < (worlds?.Count ?? 0); i++)
		{
			var world = worlds![i];
			if (world is null)
			{
				continue;
			}

			if (worldIndex >= previousWorlds.Count || ReferenceEquals(previousWorlds[worldIndex], world) == false)
			{
				changed = true;
			}
			worldIndex++;
		}

		if (worldIndex != previousWorlds.Count)
		{
			changed = true;
		}
		if (changed == false)
		{
			return false;
		}

		previousWorlds.Clear();
		for (var i = 0; i < (worlds?.Count ?? 0); i++)
		{
			var world = worlds![i];
			if (world is not null)
			{
				previousWorlds.Add(world);
			}
		}
		return true;
	}

	internal static void CollectDdgiProbeDebugPrimitives(
		RenderConfig config,
		Vector3 cameraPosition,
		GpuDrawDatabase gpuDrawDatabase,
		DebugPrimitiveMeshFactory debugPrimitiveMeshFactory)
	{
		ArgumentNullException.ThrowIfNull(config);
		ArgumentNullException.ThrowIfNull(gpuDrawDatabase);
		ArgumentNullException.ThrowIfNull(debugPrimitiveMeshFactory);

		var ddgi = config.DiffuseGlobalIllumination;
		if (DdgiUtilities.IsRayTracedDdgiEnabled(config) == false ||
		    ddgi.DebugProbeSpheres == false)
		{
			return;
		}

		var shape = DdgiUtilities.GetGridShape(ddgi);
		var sphereMesh = debugPrimitiveMeshFactory.GetMesh(DebugPrimitiveType.Sphere);
		var radius = MathF.Max(ddgi.DebugProbeSphereRadius, 0.01f);
		var diameter = radius * 2.0f;
		var spacing = MathF.Max(ddgi.ProbeSpacing, 0.001f);
		var runtimeOrigin = DdgiUtilities.GetRuntimeOrigin(
			ddgi.Origin,
			shape,
			spacing,
			cameraPosition);
		var probeIndex = 0;
		for (var z = 0; z < shape.CountZ; z++)
		{
			for (var y = 0; y < shape.CountY; y++)
			{
				for (var x = 0; x < shape.CountX; x++)
				{
					var position = runtimeOrigin + new Vector3(x * spacing, y * spacing, z * spacing);
					var transform = Matrix4x4.CreateScale(diameter) * Matrix4x4.CreateTranslation(position);
					gpuDrawDatabase.TouchDebugPrimitive(
						new Entity(DdgiDebugProbeEntityBaseIndex + probeIndex, 1),
						sphereMesh,
						ColorRGBA.White,
						AlphaMode.AlphaBlend,
						transform,
						new TerrainChunkInstanceData(
							new Vector4(probeIndex, DdgiDebugProbeInstanceMarker, 0.0f, 0.0f),
							Vector4.Zero));
					probeIndex++;
				}
			}
		}
	}

	internal static void CollectDecalProjectors(
		FrameSnapshot snapshot,
		World world,
		IRenderResourceScheduler resourceScheduler) =>
		CollectDecalProjectors(snapshot.GetOrCreateView(RenderViewId.Primary), world, resourceScheduler);

	internal static void CollectDecalProjectors(
		RenderViewSnapshot snapshot,
		World world,
		IRenderResourceScheduler resourceScheduler)
	{
		ArgumentNullException.ThrowIfNull(snapshot);
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(resourceScheduler);

		foreach (var entry in world.View<WorldTransform, DecalProjector>())
		{
			ref var transform = ref entry.First;
			ref var projector = ref entry.Second;
			if (projector.IsValid == false)
			{
				continue;
			}

			projector.EnsureTextureResources(resourceScheduler);
			snapshot.AddDecal(projector, transform.LocalToWorld);
		}

		foreach (var entry in world.View<WorldTransform, TerrainComponent>())
		{
			ref var terrainTransform = ref entry.First;
			ref var terrain = ref entry.Second;
			if (terrain.AuthoringBrushPreviewDecal is not { } previewProjector ||
			    previewProjector.IsValid == false)
			{
				continue;
			}

			previewProjector.EnsureTextureResources(resourceScheduler);
			snapshot.AddDecal(
				previewProjector,
				terrain.AuthoringBrushPreviewLocalTransform * terrainTransform.LocalToWorld);
		}
	}

	/// <summary>Outlines one placed foliage instance by its most detailed meshes, wherever it is drawn from.</summary>
	private void GatherFoliageOutline(
		RenderViewSnapshot snapshot,
		in Matrix4x4 terrainLocalToWorld,
		in TerrainComponent terrain,
		in FoliageOutlineHighlight outline)
	{
		if (terrain.TerrainAsset.Asset is not { } terrainAsset ||
		    terrainAsset.Foliage.TryGetInstance(outline.Instance, out var instance) == false ||
		    _foliageRuntimeCache.Resolve(terrainAsset, _renderGraph) is not { } runtime ||
		    (uint)instance.TypeIndex >= (uint)runtime.Types.Length ||
		    runtime.Types[instance.TypeIndex] is not { } type)
		{
			return;
		}

		var instanceToWorld = TerrainFoliageRuntime.GetInstanceTransform(instance) * terrainLocalToWorld;
		foreach (var renderer in type.Renderers)
		{
			if (renderer.FirstLevel > 0) continue;

			snapshot.AddOutline(
				renderer.Mesh,
				renderer.LocalTransform * instanceToWorld,
				outline.Color,
				outline.ThicknessPixels);
		}
	}

	/// <summary>
	/// The mesh whose silhouette an outlined entity should trace. Entities without
	/// renderable geometry -- lights, cameras, bare transforms -- have none, and
	/// terrain is excluded because its silhouette is the whole screen edge.
	/// </summary>
	private static bool TryResolveOutlineMesh(World world, Entity entity, out Mesh mesh)
	{
		mesh = null!;
		if (world.IsEffectivelyEnabled<SkinnedMeshRenderer>(entity))
		{
			ref var skinnedRenderer = ref world.GetComponent<SkinnedMeshRenderer>(entity);
			if (skinnedRenderer.SkinnedInstance is not { } skinnedInstance)
			{
				return false;
			}

			mesh = skinnedInstance;
			return true;
		}

		if (world.IsEffectivelyEnabled<MeshRenderer>(entity) == false)
		{
			return false;
		}

		ref var meshRenderer = ref world.GetComponent<MeshRenderer>(entity);
		if (meshRenderer.TryValidate() == false)
		{
			return false;
		}

		mesh = meshRenderer.Mesh;
		return true;
	}

}
