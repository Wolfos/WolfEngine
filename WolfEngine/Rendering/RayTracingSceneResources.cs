using System.Numerics;
using System.Runtime.CompilerServices;
using WolfEngine.Profiling;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Shaders;

namespace WolfEngine.Rendering;

internal interface IRayTracingSceneResources
{
	IGfxTopLevelAccelerationStructure? TopLevelAccelerationStructure { get; }
	IGfxBuffer? InstanceIndexToInstanceHandleBuffer { get; }
	IGfxBuffer? InstanceIndexToTerrainRayTracingResolutionBuffer { get; }
	RayTracingSceneStats LastStats { get; }
}

[Flags]
internal enum RayTracingSceneRebuildReason
{
	None = 0,
	Bootstrap = 1 << 0,
	Add = 1 << 1,
	Remove = 1 << 2,
	Transform = 1 << 3,
	Mesh = 1 << 4,
	Capacity = 1 << 5
}

internal readonly struct RayTracingSceneStats
{
	public RayTracingSceneStats(
		int bottomLevelAccelerationStructureCount,
		int topLevelInstanceCount,
		int pendingBottomLevelBuildCount,
		int topLevelRebuildCount,
		RayTracingSceneRebuildReason topLevelRebuildReason,
		int skippedTerrainCount,
		int skippedTransparentCount,
		bool sidecarHitShadingAvailable)
	{
		BottomLevelAccelerationStructureCount = bottomLevelAccelerationStructureCount;
		TopLevelInstanceCount = topLevelInstanceCount;
		PendingBottomLevelBuildCount = pendingBottomLevelBuildCount;
		TopLevelRebuildCount = topLevelRebuildCount;
		TopLevelRebuildReason = topLevelRebuildReason;
		SkippedTerrainCount = skippedTerrainCount;
		SkippedTransparentCount = skippedTransparentCount;
		SidecarHitShadingAvailable = sidecarHitShadingAvailable;
	}

	public int BottomLevelAccelerationStructureCount { get; }
	public int TopLevelInstanceCount { get; }
	public int PendingBottomLevelBuildCount { get; }
	public int TopLevelRebuildCount { get; }
	public RayTracingSceneRebuildReason TopLevelRebuildReason { get; }
	public int SkippedTerrainCount { get; }
	public int SkippedTransparentCount { get; }
	public bool SidecarHitShadingAvailable { get; }
}

/// <summary>Renderer-thread snapshot used to diagnose ray-tracing scene transitions.</summary>
internal sealed record RayTracingSceneState(
	string? TopLevelAccelerationStructureIdentity,
	long TopLevelAccelerationStructureGeneration,
	int TopLevelInstanceCount,
	int MeshBottomLevelAccelerationStructureCount,
	int TerrainBottomLevelAccelerationStructureCount,
	int PendingBottomLevelBuildCount,
	RayTracingSceneRebuildReason LastTopLevelUpdateReason,
	int TerrainInstanceCount,
	int PendingResourceRetirementCount,
	ulong LastSubmittedId,
	ulong CompletedId)
{
	public static RayTracingSceneState Empty { get; } = new(
		null,
		0,
		0,
		0,
		0,
		0,
		RayTracingSceneRebuildReason.None,
		0,
		0,
		0,
		0);
}

internal sealed class RayTracingSceneResources : IRayTracingSceneResources, IDisposable
{
	private const uint TerrainRayTracingVertexStrideBytes = 12;
	private static readonly string[] NeighborHeightmapFields = Enumerable.Range(0, 9).Select(index => $"neighborHeightmap{index}").ToArray();
	private static readonly string[] NeighborResidentMipFields = Enumerable.Range(0, 9).Select(index => $"neighborResidentMip{index}").ToArray();
	// Each TLAS instance belongs to one geometry category. Queries using 0xFF
	// see all of them; DDGI visibility and relocation request static geometry only.
	// Alpha-tested instances are non-opaque and have their own bits, so a trace without
	// an alpha test can leave them out rather than hit their cards as solid quads.
	// Mirrors the WOLF_RT_MASK_ constants in raytracing_common.slang.
	private const uint DynamicGeometryMask = 0x01;
	private const uint StaticGeometryMask = 0x02;
	private const uint AlphaTestedDynamicGeometryMask = 0x04;
	private const uint AlphaTestedStaticGeometryMask = 0x08;
	private readonly Dictionary<Mesh, MeshAccelerationStructureRecord> _meshRecords = new(new ReferenceComparer<Mesh>());
	private readonly Dictionary<uint, InstanceRecord> _instances = new();
	private readonly Dictionary<uint, TerrainInstanceRecord> _terrainInstances = new();
	private readonly Dictionary<int, TerrainIndexBufferRecord> _terrainIndexBuffers = new();
	private readonly TerrainVertexPool _terrainVertexPool = new();
	private readonly List<IGfxBuffer> _terrainVertexPagesWritten = new();
	private readonly List<RayTracingInstanceDescription> _instanceDescriptions = new();
	// Indexed by TLAS instance index, and as long as the TLAS's capacity.
	private uint[] _instanceIndexToInstanceHandle = Array.Empty<uint>();
	private uint[] _instanceIndexToTerrainRayTracingResolution = Array.Empty<uint>();
	private readonly List<IGfxBottomLevelAccelerationStructure> _pendingBlasBuilds = new();
	// Updatable structures whose vertices moved since they were last built or refitted, refitted after this frame's builds.
	private readonly List<IGfxBottomLevelAccelerationStructure> _pendingBlasRefits = new();
	// Updatable structures with a recorded build, which is the tree a refit updates. A structure leaves when it is freed.
	private readonly HashSet<IGfxBottomLevelAccelerationStructure> _refittableStructures = new(ReferenceEqualityComparer.Instance);
	// Structures built to be compacted, in build order, from their build until they are compacted, built again
	// without compaction or freed. The set says which are still wanted: a freed structure leaves it at once.
	private readonly List<IGfxBottomLevelAccelerationStructure> _compactionQueue = new();
	private readonly HashSet<IGfxBottomLevelAccelerationStructure> _queuedForCompaction = new(ReferenceEqualityComparer.Instance);
	private readonly List<TerrainVertexUpdateRecord> _pendingTerrainVertexUpdates = new();
	private readonly List<uint> _pendingTerrainRetryHandles = new();
	private readonly List<GpuDrawEntry> _drawEntries = new();
	private readonly ComputeKernel _terrainVertexUpdate;
	private IGfxTopLevelAccelerationStructure? _topLevelAccelerationStructure;
	private IGfxBuffer? _instanceIndexToInstanceHandleBuffer;
	private IGfxBuffer? _instanceIndexToTerrainRayTracingResolutionBuffer;
	private IGfxDevice? _sidecarDevice;
	private RayTracingSceneStats _lastStats;
	private long _topLevelAccelerationStructureGeneration;
	private int _topLevelCapacity;
	private RayTracingSceneRebuildReason _lastTopLevelUpdateReason;
	private int _pendingResourceRetirementCount;
	private bool _bootstrapPending = true;
	// The bootstrap waits until the scene these structures replace has been freed; see RayTracingScene.Reset.
	private volatile bool _waitingForPreviousScene;
	// The TLAS has to be built again.
	private bool _tlasDirty;
	// _instanceDescriptions has to be gathered again, as instances came, went or changed. Moved ones are updated in place.
	private bool _instanceDescriptionsDirty;
	// Where each mesh instance is in _instanceDescriptions, by instance handle, while they aren't dirty.
	private readonly Dictionary<uint, int> _instanceDescriptionIndices = new();

	/// <summary>TLAS instances the scene starts with room for; the TLAS doubles as the scene outgrows it.</summary>
	public const int InitialTopLevelCapacity = 4096;

	/// <summary>
	/// The most compacted memory one frame copies structures into. A structure's full-size memory is freed only a few
	/// frames after its copy, so compacting a whole terrain at once would hold both for a while, gigabytes on a large
	/// scene.
	/// </summary>
	internal const ulong CompactionBytesPerFrame = 64UL * 1024 * 1024;

	/// <summary>The most structures one frame compacts, which bounds the CPU time it takes.</summary>
	internal const int MaxCompactionsPerFrame = 512;

	public RayTracingSceneResources(ShaderSource shaderSource)
	{
		ArgumentNullException.ThrowIfNull(shaderSource);

		_terrainVertexUpdate = new ComputeKernel(
			shaderSource,
			EngineShaderPrograms.TerrainRayTracingVertexUpdate,
			"TerrainRayTracingVertexUpdateCS");
	}

	public IGfxTopLevelAccelerationStructure? TopLevelAccelerationStructure => _topLevelAccelerationStructure;

	/// <summary>Holds back the first build until <see cref="PreviousSceneReleased"/>; the TLAS stays empty meanwhile.</summary>
	internal void WaitForPreviousScene() => _waitingForPreviousScene = true;

	internal void PreviousSceneReleased() => _waitingForPreviousScene = false;

	public IGfxBuffer? InstanceIndexToInstanceHandleBuffer => _instanceIndexToInstanceHandleBuffer;

	public IGfxBuffer? InstanceIndexToTerrainRayTracingResolutionBuffer => _instanceIndexToTerrainRayTracingResolutionBuffer;

	public RayTracingSceneStats LastStats => _lastStats;

	public RayTracingSceneState GetState()
	{
		var topLevel = _topLevelAccelerationStructure;
		var topLevelIdentity = topLevel is null
			? null
			: $"{topLevel.GetType().Name}:{RuntimeHelpers.GetHashCode(topLevel):X8}";
		return new RayTracingSceneState(
			topLevelIdentity,
			_topLevelAccelerationStructureGeneration,
			_lastStats.TopLevelInstanceCount,
			_meshRecords.Count,
			_terrainInstances.Count,
			_lastStats.PendingBottomLevelBuildCount,
			_lastTopLevelUpdateReason,
			_terrainInstances.Count,
			_pendingResourceRetirementCount,
			0,
			0);
	}

	public void RecordUpdate(
		RenderGraphContext context,
		IRenderer renderer,
		IReadOnlyList<GpuDrawUpdate> updates)
	{
		ArgumentNullException.ThrowIfNull(context);
		ArgumentNullException.ThrowIfNull(renderer);
		ArgumentNullException.ThrowIfNull(updates);

		var device = renderer.GetGfxDevice();
		if (device.SupportsRayTracing == false)
		{
			return;
		}
		EnsureTopLevelCapacity(device, 1);

		var statsBuilder = new RayTracingSceneStatsBuilder();
		var appliedBootstrap = false;
		if (_bootstrapPending && _waitingForPreviousScene == false)
		{
			using var bootstrapProfile = FrameProfiler.Instance.Measure("Ray tracing bootstrap");
			RebuildFromCurrentDrawEntries(context.GpuDrawDatabase, renderer, device, ref statsBuilder);
			statsBuilder.TopLevelRebuildReason |= RayTracingSceneRebuildReason.Bootstrap;
			_bootstrapPending = false;
			appliedBootstrap = true;
		}

		// The bootstrap reads the draw database as it is then, which covers the updates that came before it.
		if (appliedBootstrap == false && _bootstrapPending == false)
		{
			using var updateProfile = FrameProfiler.Instance.Measure("Ray tracing draw updates");
			for (var i = 0; i < updates.Count; i++)
			{
				ApplyUpdate(updates[i], renderer, device, ref statsBuilder);
			}
		}

		var pendingBlasBuildCount = _pendingBlasBuilds.Count;
		var commandList = context.CommandList;
		using (FrameProfiler.Instance.Measure("Terrain ray tracing vertices"))
		{
			RetryPendingTerrainVertexUpdates(ref statsBuilder);
			DispatchPendingTerrainVertexUpdates(commandList, device);
		}

		using (FrameProfiler.Instance.Measure("Record BLAS builds"))
		{
			for (var i = 0; i < _pendingBlasBuilds.Count; i++)
			{
				var structure = _pendingBlasBuilds[i];
				commandList.BuildBottomLevelAccelerationStructure(structure);
				if (structure.Descriptor.AllowCompaction && _queuedForCompaction.Add(structure))
				{
					_compactionQueue.Add(structure);
				}

				if (structure.Descriptor.AllowUpdate)
				{
					_refittableStructures.Add(structure);
				}
			}
		}

		using (FrameProfiler.Instance.Measure("Record BLAS refits"))
		{
			for (var i = 0; i < _pendingBlasRefits.Count; i++)
			{
				// A structure built this frame already has this frame's vertices.
				var structure = _pendingBlasRefits[i];
				if (_pendingBlasBuilds.Contains(structure) == false)
				{
					commandList.RefitBottomLevelAccelerationStructure(structure);
				}
			}
		}

		// The TLAS holds each instance's bounds and the address of its structure, and building a compacted structure
		// again moves it back to full-size memory, so a TLAS over a rebuilt or refitted structure is built again too.
		if (_pendingBlasBuilds.Count > 0 || _pendingBlasRefits.Count > 0)
		{
			_tlasDirty = true;
		}

		_pendingBlasBuilds.Clear();
		_pendingBlasRefits.Clear();

		using (FrameProfiler.Instance.Measure("Compact BLAS"))
		{
			if (CompactBuiltStructures(commandList))
			{
				// Compacted structures moved; the instance descriptions name structures, not addresses, so they stay.
				_tlasDirty = true;
			}
		}

		using var tlasProfile = FrameProfiler.Instance.Measure("TLAS");
		var tlasRebuildCount = 0;
		var terrainInstanceCount = CountValidTerrainInstances();
		if (EnsureTopLevelCapacity(device, _instances.Count + terrainInstanceCount))
		{
			statsBuilder.TopLevelRebuildReason |= RayTracingSceneRebuildReason.Capacity;
		}

		if (_tlasDirty)
		{
			if (_instanceDescriptionsDirty)
			{
				BuildInstanceDescriptions();
				_instanceDescriptionsDirty = false;
			}

			commandList.BuildTopLevelAccelerationStructure(_topLevelAccelerationStructure, CollectionsMarshalAsSpan(_instanceDescriptions));
			_tlasDirty = false;
			tlasRebuildCount = 1;
			_lastTopLevelUpdateReason = statsBuilder.TopLevelRebuildReason;
		}

		_lastStats = new RayTracingSceneStats(
			_meshRecords.Count + terrainInstanceCount,
			_instances.Count + terrainInstanceCount,
			pendingBlasBuildCount,
			tlasRebuildCount,
			tlasRebuildCount > 0 ? statsBuilder.TopLevelRebuildReason : RayTracingSceneRebuildReason.None,
			statsBuilder.SkippedTerrainCount,
			statsBuilder.SkippedTransparentCount,
			_instanceIndexToInstanceHandleBuffer is not null);
	}

	/// <summary>
	/// Moves structures whose builds have finished into memory of their compacted size, oldest build first, within
	/// <see cref="CompactionBytesPerFrame"/>. Compacted, a large terrain's chunk structures took a third of
	/// the memory they were built in.
	/// </summary>
	/// <returns>True when a structure moved, so the TLAS has to be built again.</returns>
	private bool CompactBuiltStructures(IGfxCommandList commandList)
	{
		if (_compactionQueue.Count == 0)
		{
			return false;
		}

		var moved = false;
		var budget = CompactionBytesPerFrame;
		var compactions = 0;
		var write = 0;
		for (var read = 0; read < _compactionQueue.Count; read++)
		{
			var structure = _compactionQueue[read];
			var keep = false;
			if (_queuedForCompaction.Contains(structure))
			{
				switch (structure.CompactionState)
				{
					case AccelerationStructureCompactionState.Pending:
						keep = true;
						break;
					case AccelerationStructureCompactionState.Ready:
						var size = structure.CompactedSizeInBytes;
						if (compactions < MaxCompactionsPerFrame && (size <= budget || compactions == 0))
						{
							if (commandList.CompactBottomLevelAccelerationStructure(structure))
							{
								moved = true;
								compactions++;
								budget -= Math.Min(size, budget);
							}
						}
						else
						{
							keep = true;
						}

						break;
				}
			}

			if (keep)
			{
				_compactionQueue[write++] = structure;
			}
			else
			{
				_queuedForCompaction.Remove(structure);
			}
		}

		_compactionQueue.RemoveRange(write, _compactionQueue.Count - write);
		return moved;
	}

	/// <summary>
	/// Makes the TLAS and the maps from its instances back to draw instances hold at least
	/// <paramref name="instanceCount"/> instances, doubling from the current capacity. A replacement TLAS is empty,
	/// so it is marked for a full build; the replaced resources are retired, since frames in flight trace them.
	/// </summary>
	/// <returns>True when the TLAS was replaced.</returns>
	[System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(_topLevelAccelerationStructure))]
	private bool EnsureTopLevelCapacity(IGfxDevice device, int instanceCount)
	{
		var deviceChanged = ReferenceEquals(_sidecarDevice, device) == false;
		if (deviceChanged == false &&
		    _topLevelAccelerationStructure is not null &&
		    instanceCount <= _topLevelCapacity)
		{
			return false;
		}

		var capacity = GpuDrawResources.GrowCapacity(
			deviceChanged ? 0 : _topLevelCapacity,
			instanceCount,
			InitialTopLevelCapacity,
			GpuDrawResources.MaxInstanceCount - 1);

		if (_topLevelAccelerationStructure is not null)
		{
			QueueResourceRetirement(_topLevelAccelerationStructure, _sidecarDevice ?? device);
		}

		if (_instanceIndexToInstanceHandleBuffer is not null)
		{
			QueueResourceRetirement(_instanceIndexToInstanceHandleBuffer, _sidecarDevice ?? device);
		}

		if (_instanceIndexToTerrainRayTracingResolutionBuffer is not null)
		{
			QueueResourceRetirement(_instanceIndexToTerrainRayTracingResolutionBuffer, _sidecarDevice ?? device);
		}

		_topLevelAccelerationStructure = device.CreateTopLevelAccelerationStructure(
			new TopLevelAccelerationStructureDescriptor((uint)capacity));
		_topLevelAccelerationStructureGeneration++;
		_instanceIndexToInstanceHandleBuffer = device.CreateBuffer(new BufferDescriptor(
			(ulong)capacity * sizeof(uint),
			BufferUsage.Structured,
			BufferFlags.AllowShaderResource));
		_instanceIndexToTerrainRayTracingResolutionBuffer = device.CreateBuffer(new BufferDescriptor(
			(ulong)capacity * sizeof(uint),
			BufferUsage.Structured,
			BufferFlags.AllowShaderResource));
		_instanceIndexToInstanceHandle = new uint[capacity];
		_instanceIndexToTerrainRayTracingResolution = new uint[capacity];
		_topLevelCapacity = capacity;
		_sidecarDevice = device;
		_tlasDirty = true;
		_instanceDescriptionsDirty = true;
		return true;
	}

	private void RebuildFromCurrentDrawEntries(
		GpuDrawDatabase drawDatabase,
		IRenderer renderer,
		IGfxDevice device,
		ref RayTracingSceneStatsBuilder statsBuilder)
	{
		foreach (var record in _instances.Values)
		{
			ReleaseMesh(record.Mesh, device);
		}
		_instances.Clear();
		ReleaseAllTerrainInstances(device);

		drawDatabase.CollectDrawEntries(_drawEntries);
		foreach (var entry in _drawEntries)
		{
			if (entry.DrawKind == GpuDrawKind.Terrain)
			{
				if (TryAcquireTerrain(entry, device, out var terrainRecord))
				{
					_terrainInstances[entry.InstanceHandle.Value] = terrainRecord;
				}
				else
				{
					statsBuilder.SkippedTerrainCount++;
				}

				continue;
			}

			if (entry.Role == GpuDrawRole.ResourcesOnly ||
			    IsRayTraceable(entry.DrawKind, entry.Material, ref statsBuilder) == false)
			{
				continue;
			}

			renderer.EnsureMeshResources(entry.Mesh);
			var blas = AcquireMesh(entry.Mesh, device);
			_instances[entry.InstanceHandle.Value] = new InstanceRecord(
				entry.Mesh,
				blas,
				entry.World,
				entry.InstanceHandle.Value,
				entry.Material,
				entry.PreviousWorld != entry.World,
				IsAlphaTested(entry.Material));
		}

		_tlasDirty = true;
		_instanceDescriptionsDirty = true;
	}

	private void ApplyUpdate(
		in GpuDrawUpdate update,
		IRenderer renderer,
		IGfxDevice device,
		ref RayTracingSceneStatsBuilder statsBuilder)
	{
		if (update.Type == GpuDrawUpdateType.Remove)
		{
			if (update.DrawKind == GpuDrawKind.Terrain)
			{
				if (RemoveTerrainInstance(update.InstanceHandle.Value, device))
				{
					statsBuilder.TopLevelRebuildReason |= RayTracingSceneRebuildReason.Remove;
				}

				return;
			}

			if (RemoveInstance(update.InstanceHandle.Value, device))
			{
				statsBuilder.TopLevelRebuildReason |= RayTracingSceneRebuildReason.Remove;
			}
			return;
		}

		if (update.Type == GpuDrawUpdateType.UpdateMaterial)
		{
			if (update.DrawKind == GpuDrawKind.Terrain)
			{
				ApplyTerrainUpdate(update, device, ref statsBuilder);
				return;
			}

			// Shaders read material parameters such as the alpha cutoff from the material table, so most material
			// changes leave the TLAS alone. Only a change that adds the instance, removes it or flips its opacity
			// falls through to the add-or-replace path below.
			if (MaterialUpdateChangesInstance(update, ref statsBuilder) == false)
			{
				return;
			}
		}

		if (update.Type == GpuDrawUpdateType.UpdateTransform)
		{
			if (update.DrawKind == GpuDrawKind.Terrain)
			{
				if (_terrainInstances.TryGetValue(update.InstanceHandle.Value, out var terrainRecord))
				{
					if (ReferenceEquals(terrainRecord.RayTracingChunk.HoleQuads, update.TerrainRayTracingChunk.HoleQuads) == false)
					{
						// Holes change the index buffer, so the chunk's geometry is built again.
						ReacquireTerrain(terrainRecord, update.World, terrainRecord.TerrainSurface, update.TerrainRayTracingChunk, device, ref statsBuilder);
						return;
					}

					var updatedRecord = terrainRecord with
					{
						World = update.World,
						RayTracingChunk = update.TerrainRayTracingChunk
					};
					if (TerrainRayTracingVertexDataChanged(terrainRecord.RayTracingChunk, update.TerrainRayTracingChunk))
					{
						updatedRecord = QueueTerrainVertexUpdate(updatedRecord)
							? updatedRecord with { HasValidGeometry = true, VertexUpdatePending = false }
							: updatedRecord with { VertexUpdatePending = true };
						if (updatedRecord.VertexUpdatePending == false)
						{
							_pendingBlasBuilds.Add(updatedRecord.AccelerationStructure);
						}
					}

					_terrainInstances[update.InstanceHandle.Value] = updatedRecord;
					_tlasDirty = true;
					_instanceDescriptionsDirty = true;
					statsBuilder.TopLevelRebuildReason |= RayTracingSceneRebuildReason.Transform;
				}

				return;
			}

			if (_instances.TryGetValue(update.InstanceHandle.Value, out var record))
			{
				var movedRecord = record with
				{
					World = update.World,
					HasMoved = record.HasMoved || record.World != update.World
				};
				_instances[update.InstanceHandle.Value] = movedRecord;
				UpdateInstanceDescription(movedRecord);
				_tlasDirty = true;
				statsBuilder.TopLevelRebuildReason |= RayTracingSceneRebuildReason.Transform;
			}

			return;
		}

		if (update.DrawKind == GpuDrawKind.Terrain)
		{
			ApplyTerrainUpdate(update, device, ref statsBuilder);
			return;
		}

		var hasExistingRecord = _instances.TryGetValue(update.InstanceHandle.Value, out var oldRecord);
		var material = update.Material ?? (hasExistingRecord ? oldRecord.Material : null);
		if (update.Mesh is null ||
		    material is null ||
		    update.Role == GpuDrawRole.ResourcesOnly ||
		    IsRayTraceable(update.DrawKind, material, ref statsBuilder) == false)
		{
			if (RemoveInstance(update.InstanceHandle.Value, device))
			{
				statsBuilder.TopLevelRebuildReason |= update.Type == GpuDrawUpdateType.UpdateMesh
					? RayTracingSceneRebuildReason.Mesh
					: RayTracingSceneRebuildReason.Remove;
			}
			return;
		}

		// Frame snapshots rotate and each has its own draw database, so every Add reaches this scene twice: once
		// from each snapshot. An instance that keeps its mesh and opacity keeps its BLAS and its place in the TLAS;
		// rebuilding the instance descriptions for it would cost a full pass over every instance in the scene.
		if (hasExistingRecord &&
		    ReferenceEquals(oldRecord.Mesh, update.Mesh) &&
		    oldRecord.AlphaTested == IsAlphaTested(material))
		{
			var keptRecord = oldRecord with
			{
				World = update.World,
				Material = material,
				HasMoved = oldRecord.HasMoved || oldRecord.World != update.World || update.PreviousWorld != update.World
			};
			_instances[update.InstanceHandle.Value] = keptRecord;
			if (keptRecord.World != oldRecord.World || keptRecord.HasMoved != oldRecord.HasMoved)
			{
				UpdateInstanceDescription(keptRecord);
				_tlasDirty = true;
				statsBuilder.TopLevelRebuildReason |= RayTracingSceneRebuildReason.Transform;
			}

			return;
		}

		renderer.EnsureMeshResources(update.Mesh);
		var newBlas = AcquireMesh(update.Mesh, device);
		if (hasExistingRecord)
		{
			ReleaseMesh(oldRecord.Mesh, device);
		}

		_instances[update.InstanceHandle.Value] = new InstanceRecord(
			update.Mesh,
			newBlas,
			update.World,
			update.InstanceHandle.Value,
			material,
			(hasExistingRecord && oldRecord.HasMoved) || update.PreviousWorld != update.World,
			IsAlphaTested(material));
		_tlasDirty = true;
		_instanceDescriptionsDirty = true;
		statsBuilder.TopLevelRebuildReason |= update.Type == GpuDrawUpdateType.UpdateMesh
			? RayTracingSceneRebuildReason.Mesh
			: RayTracingSceneRebuildReason.Add;
	}

	private void ApplyTerrainUpdate(
		in GpuDrawUpdate update,
		IGfxDevice device,
		ref RayTracingSceneStatsBuilder statsBuilder)
	{
		var hasExistingRecord = _terrainInstances.TryGetValue(update.InstanceHandle.Value, out var oldRecord);
		if (update.TerrainSurface is null)
		{
			if (RemoveTerrainInstance(update.InstanceHandle.Value, device))
			{
				statsBuilder.TopLevelRebuildReason |= RayTracingSceneRebuildReason.Remove;
			}

			return;
		}

		if (hasExistingRecord &&
		    ReferenceEquals(oldRecord.RayTracingChunk.HoleQuads, update.TerrainRayTracingChunk.HoleQuads) == false)
		{
			ReacquireTerrain(oldRecord, update.World, update.TerrainSurface.Value, update.TerrainRayTracingChunk, device, ref statsBuilder);
			return;
		}

		if (hasExistingRecord == false ||
		    oldRecord.RayTracingChunk.ResolutionInQuads != update.TerrainRayTracingChunk.ResolutionInQuads)
		{
			if (hasExistingRecord)
			{
				DisposeTerrainRecord(oldRecord, device);
			}

			if (TryAcquireTerrain(update, device, out var newRecord))
			{
				_terrainInstances[update.InstanceHandle.Value] = newRecord;
				if (newRecord.HasValidGeometry || hasExistingRecord)
				{
					_tlasDirty = true;
					_instanceDescriptionsDirty = true;
					statsBuilder.TopLevelRebuildReason |= hasExistingRecord
						? RayTracingSceneRebuildReason.Mesh
						: RayTracingSceneRebuildReason.Add;
				}
			}
			else
			{
				statsBuilder.SkippedTerrainCount++;
			}

			return;
		}

		var updatedRecord = oldRecord with
		{
			World = update.World,
			RayTracingChunk = update.TerrainRayTracingChunk,
			TerrainSurface = update.TerrainSurface.Value
		};

		if (oldRecord.RayTracingChunk.GeometryRevision != update.TerrainRayTracingChunk.GeometryRevision ||
		    TerrainHeightNeighborhoodChanged(oldRecord, updatedRecord))
		{
			updatedRecord = QueueTerrainVertexUpdate(updatedRecord)
				? updatedRecord with { HasValidGeometry = true, VertexUpdatePending = false }
				: updatedRecord with { VertexUpdatePending = true };
			if (updatedRecord.VertexUpdatePending == false)
			{
				_pendingBlasBuilds.Add(updatedRecord.AccelerationStructure);
				if (oldRecord.HasValidGeometry == false)
				{
					_tlasDirty = true;
					_instanceDescriptionsDirty = true;
					statsBuilder.TopLevelRebuildReason |= RayTracingSceneRebuildReason.Add;
				}
			}
		}

		_terrainInstances[update.InstanceHandle.Value] = updatedRecord;
	}

	/// <summary>Replaces a terrain chunk's geometry with geometry built for new ray-tracing chunk data.</summary>
	private void ReacquireTerrain(
		in TerrainInstanceRecord oldRecord,
		Matrix4x4 world,
		in TerrainDrawSurface surface,
		in TerrainRayTracingChunkData rayTracingChunk,
		IGfxDevice device,
		ref RayTracingSceneStatsBuilder statsBuilder)
	{
		DisposeTerrainRecord(oldRecord, device);
		_terrainInstances.Remove(oldRecord.InstanceHandle);
		_tlasDirty = true;
		_instanceDescriptionsDirty = true;
		statsBuilder.TopLevelRebuildReason |= RayTracingSceneRebuildReason.Mesh;
		if (TryAcquireTerrain(oldRecord.InstanceHandle, world, surface, rayTracingChunk, device, out var newRecord))
		{
			_terrainInstances[oldRecord.InstanceHandle] = newRecord;
			return;
		}

		statsBuilder.SkippedTerrainCount++;
	}

	private bool TryAcquireTerrain(in GpuDrawEntry entry, IGfxDevice device, out TerrainInstanceRecord record)
	{
		record = default;
		if (entry.TerrainSurface is null)
		{
			return false;
		}

		return TryAcquireTerrain(
			entry.InstanceHandle.Value,
			entry.World,
			entry.TerrainSurface.Value,
			entry.TerrainRayTracingChunk,
			device,
			out record);
	}

	private bool TryAcquireTerrain(in GpuDrawUpdate update, IGfxDevice device, out TerrainInstanceRecord record)
	{
		record = default;
		if (update.TerrainSurface is null)
		{
			return false;
		}

		return TryAcquireTerrain(
			update.InstanceHandle.Value,
			update.World,
			update.TerrainSurface.Value,
			update.TerrainRayTracingChunk,
			device,
			out record);
	}

	private bool TryAcquireTerrain(
		uint instanceHandle,
		Matrix4x4 world,
		in TerrainDrawSurface surface,
		in TerrainRayTracingChunkData rayTracingChunk,
		IGfxDevice device,
		out TerrainInstanceRecord record)
	{
		record = default;
		var resolution = rayTracingChunk.ResolutionInQuads;
		if (resolution < 1)
		{
			return false;
		}

		var vertexCount = (uint)((resolution + 1) * (resolution + 1));
		var vertexSlot = _terrainVertexPool.Allocate(device, (ulong)vertexCount * TerrainRayTracingVertexStrideBytes);
		var ownsIndexBuffer = rayTracingChunk.HoleQuads is not null &&
		                      rayTracingChunk.HoleQuads.ResolutionInQuads == resolution;
		var indexRecord = ownsIndexBuffer
			? CreateTerrainIndexBuffer(device, BuildTerrainIndices(resolution, rayTracingChunk.HoleQuads))
			: GetOrCreateTerrainIndexBuffer(device, resolution);
		var descriptor = new BottomLevelAccelerationStructureDescriptor(
			vertexSlot.Buffer,
			vertexSlot.OffsetBytes,
			TerrainRayTracingVertexStrideBytes,
			vertexCount,
			indexRecord.IndexBuffer,
			0,
			indexRecord.IndexCount,
			allowCompaction: true);
		var accelerationStructure = device.CreateBottomLevelAccelerationStructure(descriptor);
		record = new TerrainInstanceRecord(
			instanceHandle,
			world,
			rayTracingChunk,
			surface,
			vertexSlot,
			indexRecord.IndexBuffer,
			accelerationStructure,
			false,
			true,
			ownsIndexBuffer);
		if (QueueTerrainVertexUpdate(record))
		{
			record = record with { HasValidGeometry = true, VertexUpdatePending = false };
			_pendingBlasBuilds.Add(accelerationStructure);
		}

		return true;
	}

	private TerrainIndexBufferRecord GetOrCreateTerrainIndexBuffer(IGfxDevice device, int resolution)
	{
		if (_terrainIndexBuffers.TryGetValue(resolution, out var existing))
		{
			return existing;
		}

		var record = CreateTerrainIndexBuffer(device, BuildTerrainIndices(resolution, null));
		_terrainIndexBuffers[resolution] = record;
		return record;
	}

	private static TerrainIndexBufferRecord CreateTerrainIndexBuffer(IGfxDevice device, uint[] indices)
	{
		var indexBuffer = device.CreateBuffer(new BufferDescriptor(
			(ulong)indices.Length * sizeof(uint),
			BufferUsage.Index,
			BufferFlags.AllowShaderResource));
		if (indexBuffer is IWritableGpuBuffer writableBuffer)
		{
			writableBuffer.Write<uint>(indices);
		}

		return new TerrainIndexBufferRecord(indexBuffer, (uint)indices.Length);
	}

	/// <summary>
	/// Two triangles per quad, row by row. A quad a hole removes keeps its place as two degenerate triangles, which
	/// never intersect a ray, so a hit's primitive index still names its quad (see RtTryResolveTerrainUv).
	/// </summary>
	internal static uint[] BuildTerrainIndices(int resolution, TerrainChunkHoleQuads? holeQuads)
	{
		var indices = new uint[resolution * resolution * 6];
		var write = 0;
		var vertsPerAxis = resolution + 1;
		for (var y = 0; y < resolution; y++)
		{
			for (var x = 0; x < resolution; x++)
			{
				var i0 = (uint)(y * vertsPerAxis + x);
				var i1 = i0 + 1;
				var i2 = i0 + (uint)vertsPerAxis;
				var i3 = i2 + 1;
				if (holeQuads is not null &&
				    holeQuads.IsHole(x, y))
				{
					for (var corner = 0; corner < 6; corner++)
					{
						indices[write++] = i0;
					}

					continue;
				}

				indices[write++] = i0;
				indices[write++] = i2;
				indices[write++] = i1;
				indices[write++] = i1;
				indices[write++] = i2;
				indices[write++] = i3;
			}
		}

		return indices;
	}

	/// <summary>
	/// Marks a skinned instance's acceleration structure as stale for this frame: it is refitted to the vertices this
	/// frame's skinning wrote, or built if it has never been.
	/// </summary>
	/// <remarks>
	/// A refit keeps the tree of the first build, made over the first pose drawn, and only moves its bounds. Rebuilding
	/// every animated character each frame cost about 2 ms of GPU time for 23 structures in BCAB. Tracing a refitted
	/// tree gets slower as the pose moves away from the built one, which an animation that keeps the character's
	/// shape, such as walking, barely does.
	/// </remarks>
	public void QueueSkinnedInstanceUpdate(Mesh skinnedInstance, IGfxDevice device)
	{
		ArgumentNullException.ThrowIfNull(device);
		if (skinnedInstance is null || _meshRecords.TryGetValue(skinnedInstance, out var record) == false)
		{
			// Not yet registered as a ray tracing instance; AcquireMesh queues the initial build.
			return;
		}

		if (ReplaceIfGeometryMoved(skinnedInstance, ref record, device))
		{
			// The replacement is already queued for its first build.
			return;
		}

		var structure = record.AccelerationStructure;
		if (_pendingBlasBuilds.Contains(structure) || _pendingBlasRefits.Contains(structure))
		{
			return;
		}

		if (_refittableStructures.Contains(structure))
		{
			_pendingBlasRefits.Add(structure);
		}
		else
		{
			_pendingBlasBuilds.Add(structure);
		}

		// The structure's contents change even though the instance transform does not, so the
		// top-level structure has to be rebuilt against the new geometry.
		_tlasDirty = true;
	}

	private bool QueueTerrainVertexUpdate(in TerrainInstanceRecord record)
	{
		var tileSet = record.TerrainSurface.TileSet;
		var home = record.RayTracingChunk.Tile;
		if (tileSet.TryGetTile(home, out _) == false)
		{
			return false;
		}

		var heightmaps = new uint[9];
		var residentMips = new uint[9];
		var presentMask = 0u;
		for (var index = 0; index < 9; index++)
		{
			var coordinate = home.Offset(index % 3 - 1, index / 3 - 1);
			if (tileSet.TryGetTile(coordinate, out var tile) == false)
			{
				continue;
			}

			// Every tile the chunk samples must be on the GPU, or the BLAS would be built from an edge that is not there.
			if (tile.Heightmap is not { } heightmap ||
			    heightmap.Resources?.ShaderResourceView.IsValid != true)
			{
				return false;
			}

			heightmaps[index] = heightmap.Resources.ShaderResourceView.Value;
			residentMips[index] = (uint)tile.ResidentMip;
			presentMask |= 1u << index;
		}

		_pendingTerrainVertexUpdates.Add(new TerrainVertexUpdateRecord(
			record.VertexSlot,
			heightmaps,
			residentMips,
			presentMask,
			record.RayTracingChunk,
			record.TerrainSurface.HeightScale,
			tileSet.Layout.HeightmapWidth,
			tileSet.Layout.HeightmapHeight));
		return true;
	}

	/// <summary>
	/// Whether any of the nine tiles a chunk's BLAS vertices sample now draws a different heightmap, as during a sculpt
	/// stroke's preview; a change elsewhere in the terrain leaves the chunk's geometry alone.
	/// </summary>
	private static bool TerrainHeightNeighborhoodChanged(in TerrainInstanceRecord before, in TerrainInstanceRecord after)
	{
		var beforeTiles = before.TerrainSurface.TileSet;
		var afterTiles = after.TerrainSurface.TileSet;
		if (ReferenceEquals(beforeTiles, afterTiles))
		{
			return false;
		}

		if (beforeTiles.Layout != afterTiles.Layout ||
		    before.RayTracingChunk.Tile != after.RayTracingChunk.Tile)
		{
			return true;
		}

		var home = after.RayTracingChunk.Tile;
		for (var index = 0; index < 9; index++)
		{
			var coordinate = home.Offset(index % 3 - 1, index / 3 - 1);
			var hadTile = beforeTiles.TryGetTile(coordinate, out var beforeTile);
			var hasTile = afterTiles.TryGetTile(coordinate, out var afterTile);
			if (hadTile != hasTile)
			{
				return true;
			}

			if (hasTile &&
			    (ReferenceEquals(beforeTile.Heightmap, afterTile.Heightmap) == false ||
			     beforeTile.ResidentMip != afterTile.ResidentMip))
			{
				return true;
			}
		}

		return false;
	}

	private void RetryPendingTerrainVertexUpdates(
		ref RayTracingSceneStatsBuilder statsBuilder)
	{
		_pendingTerrainRetryHandles.Clear();
		foreach (var (instanceHandle, record) in _terrainInstances)
		{
			if (record.VertexUpdatePending)
			{
				_pendingTerrainRetryHandles.Add(instanceHandle);
			}
		}

		for (var i = 0; i < _pendingTerrainRetryHandles.Count; i++)
		{
			var instanceHandle = _pendingTerrainRetryHandles[i];
			if (_terrainInstances.TryGetValue(instanceHandle, out var record) == false)
			{
				continue;
			}

			if (QueueTerrainVertexUpdate(record) == false)
			{
				continue;
			}

			_terrainInstances[instanceHandle] = record with
			{
				HasValidGeometry = true,
				VertexUpdatePending = false
			};
			_pendingBlasBuilds.Add(record.AccelerationStructure);
			if (record.HasValidGeometry == false)
			{
				_tlasDirty = true;
				_instanceDescriptionsDirty = true;
				statsBuilder.TopLevelRebuildReason |= RayTracingSceneRebuildReason.Add;
			}
		}

		_pendingTerrainRetryHandles.Clear();
	}

	private void DispatchPendingTerrainVertexUpdates(IGfxCommandList commandList, IGfxDevice device)
	{
		if (_pendingTerrainVertexUpdates.Count == 0)
		{
			return;
		}

		var pipeline = _terrainVertexUpdate.GetPipeline(device);
		var writer = _terrainVertexUpdate.Writer("TerrainRtVertexUpdateParams");
		var threadGroupSize = _terrainVertexUpdate.ThreadGroupSize;

		commandList.BindPipeline(pipeline);
		for (var i = 0; i < _pendingTerrainVertexUpdates.Count; i++)
		{
			var update = _pendingTerrainVertexUpdates[i];
			writer.Clear();
			for (var neighbor = 0; neighbor < 9; neighbor++)
			{
				writer.SetUInt(NeighborHeightmapFields[neighbor], update.NeighborHeightmaps[neighbor]);
				writer.SetUInt(NeighborResidentMipFields[neighbor], update.NeighborResidentMips[neighbor]);
			}

			writer.SetUInt("neighborPresentMask", update.NeighborPresentMask);
			writer.SetUInt("resolutionInQuads", (uint)update.RayTracingChunk.ResolutionInQuads);
			writer.SetUInt("heightmapWidth", (uint)Math.Max(update.HeightmapWidth, 1));
			writer.SetUInt("heightmapHeight", (uint)Math.Max(update.HeightmapHeight, 1));
			writer.SetFloat("heightScale", update.HeightScale);
			writer.SetVector4("chunkOriginSize", update.RayTracingChunk.ChunkOriginSize);
			writer.SetVector4("heightmapUvScaleOffset", update.RayTracingChunk.HeightmapUvScaleOffset);
			commandList.SetComputeConstants(writer.RegisterIndex, writer.AsBytes());
			commandList.SetComputeBuffer(0, update.VertexSlot.Buffer, update.VertexSlot.OffsetBytes);
			var vertexCount = (uint)((update.RayTracingChunk.ResolutionInQuads + 1) * (update.RayTracingChunk.ResolutionInQuads + 1));
			var (dispatchX, dispatchY, dispatchZ) = threadGroupSize.GetDispatchGroupCount(vertexCount, 1, 1);
			commandList.Dispatch(dispatchX, dispatchY, dispatchZ);
			if (_terrainVertexPagesWritten.Contains(update.VertexSlot.Buffer) == false)
			{
				_terrainVertexPagesWritten.Add(update.VertexSlot.Buffer);
			}
		}

		// Chunks share pages but write disjoint slots, so the dispatches need no barrier between them; each page is
		// made readable once, after all of them.
		for (var i = 0; i < _terrainVertexPagesWritten.Count; i++)
		{
			commandList.Barrier(new ResourceBarrierDescription(
				_terrainVertexPagesWritten[i],
				ResourceState.UnorderedAccess,
				ResourceState.ShaderResource));
		}

		_terrainVertexPagesWritten.Clear();
		_pendingTerrainVertexUpdates.Clear();
	}

	private IGfxBottomLevelAccelerationStructure AcquireMesh(Mesh mesh, IGfxDevice device)
	{
		if (_meshRecords.TryGetValue(mesh, out var record))
		{
			record.RefCount++;
			_meshRecords[mesh] = record;
			return record.AccelerationStructure;
		}

		if (mesh.VertexBuffer is null || mesh.IndexBuffer is null)
		{
			throw new InvalidOperationException("Mesh GPU buffers must exist before creating ray tracing geometry.");
		}

		var descriptor = new BottomLevelAccelerationStructureDescriptor(
			mesh.VertexBuffer,
			mesh.PackedVertexOffsetBytes,
			mesh.StrideInBytes,
			(uint)mesh.VertexCount,
			mesh.IndexBuffer,
			mesh.PackedIndexOffsetBytes,
			mesh.IndexCount,
			allowCompaction: IsCompactable(mesh),
			allowUpdate: IsRefittable(mesh));
		var accelerationStructure = device.CreateBottomLevelAccelerationStructure(descriptor);
		_meshRecords[mesh] = new MeshAccelerationStructureRecord(accelerationStructure, 1);
		_pendingBlasBuilds.Add(accelerationStructure);
		return accelerationStructure;
	}

	/// <summary>
	/// Replaces a mesh's acceleration structure when the mesh's vertices or indices now live in other buffers. The
	/// renderer moves every mesh into new packed buffers when they grow and retires the old ones, and a structure
	/// describes its geometry by buffer, so rebuilding the old structure would read a buffer that is freed.
	/// </summary>
	/// <returns>True when the structure was replaced; the replacement is queued for a build.</returns>
	private bool ReplaceIfGeometryMoved(Mesh mesh, ref MeshAccelerationStructureRecord record, IGfxDevice device)
	{
		var previous = record.AccelerationStructure;
		var descriptor = previous.Descriptor;
		if (ReferenceEquals(descriptor.VertexBuffer, mesh.VertexBuffer) &&
		    ReferenceEquals(descriptor.IndexBuffer, mesh.IndexBuffer) &&
		    descriptor.VertexBufferOffsetBytes == mesh.PackedVertexOffsetBytes &&
		    descriptor.IndexBufferOffsetBytes == mesh.PackedIndexOffsetBytes)
		{
			return false;
		}

		if (mesh.VertexBuffer is null || mesh.IndexBuffer is null)
		{
			return false;
		}

		var replacement = device.CreateBottomLevelAccelerationStructure(new BottomLevelAccelerationStructureDescriptor(
			mesh.VertexBuffer,
			mesh.PackedVertexOffsetBytes,
			mesh.StrideInBytes,
			(uint)mesh.VertexCount,
			mesh.IndexBuffer,
			mesh.PackedIndexOffsetBytes,
			mesh.IndexCount,
			allowCompaction: IsCompactable(mesh),
			allowUpdate: IsRefittable(mesh)));
		record = new MeshAccelerationStructureRecord(replacement, record.RefCount);
		_meshRecords[mesh] = record;
		_pendingBlasBuilds.Remove(previous);
		_pendingBlasRefits.Remove(previous);
		_pendingBlasBuilds.Add(replacement);

		// Instances name their structure, and the TLAS refers to it by address.
		List<uint>? handles = null;
		foreach (var (handle, instance) in _instances)
		{
			if (ReferenceEquals(instance.AccelerationStructure, previous))
			{
				(handles ??= new List<uint>()).Add(handle);
			}
		}

		if (handles is not null)
		{
			foreach (var handle in handles)
			{
				_instances[handle] = _instances[handle] with { AccelerationStructure = replacement };
			}
		}

		QueueResourceRetirement(previous, device);
		_tlasDirty = true;
		_instanceDescriptionsDirty = true;
		return true;
	}

	/// <summary>
	/// Whether a mesh's structure is compacted once built. A skinned mesh's is built again every frame, and a compacted
	/// structure has to be given its full size back for each build.
	/// </summary>
	private static bool IsCompactable(Mesh mesh) => mesh.IsSkinned == false;

	/// <summary>Whether a mesh's structure is refitted when its vertices move: a skinned mesh's, deformed every frame.</summary>
	private static bool IsRefittable(Mesh mesh) => mesh.IsSkinned;

	private void ReleaseMesh(Mesh mesh, IGfxDevice device)
	{
		if (_meshRecords.TryGetValue(mesh, out var record) == false)
		{
			return;
		}

		record.RefCount--;
		if (record.RefCount > 0)
		{
			_meshRecords[mesh] = record;
			return;
		}

		_meshRecords.Remove(mesh);
		QueueResourceRetirement(record.AccelerationStructure, device);
	}

	private bool RemoveInstance(uint instanceHandle, IGfxDevice device)
	{
		if (_instances.Remove(instanceHandle, out var record) == false)
		{
			return false;
		}

		ReleaseMesh(record.Mesh, device);
		_tlasDirty = true;
		_instanceDescriptionsDirty = true;
		return true;
	}

	private bool RemoveTerrainInstance(uint instanceHandle, IGfxDevice device)
	{
		if (_terrainInstances.Remove(instanceHandle, out var record) == false)
		{
			return false;
		}

		DisposeTerrainRecord(record, device);
		_tlasDirty = true;
		_instanceDescriptionsDirty = true;
		return true;
	}

	private void ReleaseAllTerrainInstances(IGfxDevice device)
	{
		foreach (var record in _terrainInstances.Values)
		{
			DisposeTerrainRecord(record, device);
		}

		_terrainInstances.Clear();
	}

	private void DisposeTerrainRecord(in TerrainInstanceRecord record, IGfxDevice device)
	{
		QueueResourceRetirement(record.AccelerationStructure, device);
		QueueResourceRetirement(record.VertexSlot, device);
		if (record.OwnsIndexBuffer)
		{
			QueueResourceRetirement(record.IndexBuffer, device);
		}
	}

	private void QueueResourceRetirement(object resource, IGfxDevice device)
	{
		if (resource is not IDisposable disposable)
		{
			return;
		}

		if (resource is IGfxBottomLevelAccelerationStructure structure)
		{
			// Compacting a structure on its way out would only hold more memory until it is freed.
			_queuedForCompaction.Remove(structure);
			_refittableStructures.Remove(structure);
			_pendingBlasRefits.Remove(structure);
		}

		// RecordUpdate runs while building a command list that can still reference this resource.
		// Device retirement seals it to that command list's actual submission ID.
		_pendingResourceRetirementCount++;
		device.Retire(
			() =>
			{
				try
				{
					disposable.Dispose();
				}
				finally
				{
					_pendingResourceRetirementCount--;
				}
			},
			(resource as IGfxResource)?.Name ?? resource.GetType().Name);
	}

	/// <summary>Moves one instance's description, so that moving a few doesn't gather all of them again.</summary>
	private void UpdateInstanceDescription(in InstanceRecord record)
	{
		if (_instanceDescriptionsDirty) return;

		if (_instanceDescriptionIndices.TryGetValue(record.InstanceHandle, out var index) == false)
		{
			_instanceDescriptionsDirty = true;
			return;
		}

		_instanceDescriptions[index] = CreateInstanceDescription(record, (uint)index);
	}

	private static RayTracingInstanceDescription CreateInstanceDescription(in InstanceRecord record, uint instanceIndex)
	{
		return new RayTracingInstanceDescription(
			instanceIndex,
			record.AccelerationStructure,
			record.World,
			GetInstanceMask(record.HasMoved, record.AlphaTested),
			active: true,
			opaque: record.AlphaTested == false);
	}

	private void BuildInstanceDescriptions()
	{
		_instanceDescriptions.Clear();
		_instanceDescriptionIndices.Clear();
		Array.Clear(_instanceIndexToInstanceHandle);
		Array.Clear(_instanceIndexToTerrainRayTracingResolution);
		foreach (var record in _instances.Values)
		{
			var instanceIndex = (uint)_instanceDescriptions.Count;
			_instanceDescriptions.Add(CreateInstanceDescription(record, instanceIndex));
			_instanceDescriptionIndices[record.InstanceHandle] = (int)instanceIndex;
			if (instanceIndex < _instanceIndexToInstanceHandle.Length)
			{
				_instanceIndexToInstanceHandle[instanceIndex] = record.InstanceHandle;
			}
		}

		foreach (var record in _terrainInstances.Values)
		{
			if (record.HasValidGeometry == false)
			{
				continue;
			}

			var instanceIndex = (uint)_instanceDescriptions.Count;
			_instanceDescriptions.Add(new RayTracingInstanceDescription(
				instanceIndex,
				record.AccelerationStructure,
				record.World,
				StaticGeometryMask));
			if (instanceIndex < _instanceIndexToInstanceHandle.Length)
			{
				_instanceIndexToInstanceHandle[instanceIndex] = record.InstanceHandle;
				_instanceIndexToTerrainRayTracingResolution[instanceIndex] =
					(uint)Math.Max(record.RayTracingChunk.ResolutionInQuads, 0);
			}
		}

		if (_instanceIndexToInstanceHandleBuffer is IWritableGpuBuffer writableBuffer)
		{
			writableBuffer.Write<uint>(_instanceIndexToInstanceHandle);
		}
		if (_instanceIndexToTerrainRayTracingResolutionBuffer is IWritableGpuBuffer writableTerrainBuffer)
		{
			writableTerrainBuffer.Write<uint>(_instanceIndexToTerrainRayTracingResolution);
		}
	}

	private int CountValidTerrainInstances()
	{
		var count = 0;
		foreach (var record in _terrainInstances.Values)
		{
			if (record.HasValidGeometry)
			{
				count++;
			}
		}

		return count;
	}

	private static bool IsRayTraceable(GpuDrawKind drawKind, Material material, ref RayTracingSceneStatsBuilder statsBuilder)
	{
		if (drawKind is not GpuDrawKind.Mesh)
		{
			return false;
		}

		// Alpha-blended surfaces are left out: a ray has no single hit to report for partial coverage.
		if (material.AlphaMode == AlphaMode.AlphaBlend)
		{
			statsBuilder.SkippedTransparentCount++;
			return false;
		}

		// An impostor's card only means something seen from the view it was built for.
		if (material.Impostor is not null)
		{
			return false;
		}

		return true;
	}

	private bool MaterialUpdateChangesInstance(in GpuDrawUpdate update, ref RayTracingSceneStatsBuilder statsBuilder)
	{
		var hasRecord = _instances.TryGetValue(update.InstanceHandle.Value, out var record);
		var wantsRecord =
			update.Mesh is not null &&
			update.Material is not null &&
			IsRayTraceable(update.DrawKind, update.Material, ref statsBuilder);

		if (hasRecord != wantsRecord)
		{
			return true;
		}

		if (hasRecord == false)
		{
			return false;
		}

		if (record.AlphaTested != IsAlphaTested(update.Material!))
		{
			return true;
		}

		_instances[update.InstanceHandle.Value] = record with
		{
			Material = update.Material!
		};

		return false;
	}

	private static bool IsAlphaTested(Material material)
	{
		return material.AlphaMode == AlphaMode.AlphaTest;
	}

	private static uint GetInstanceMask(bool hasMoved, bool alphaTested)
	{
		if (alphaTested)
		{
			return hasMoved ? AlphaTestedDynamicGeometryMask : AlphaTestedStaticGeometryMask;
		}

		return hasMoved ? DynamicGeometryMask : StaticGeometryMask;
	}

	private static bool TerrainRayTracingVertexDataChanged(
		in TerrainRayTracingChunkData left,
		in TerrainRayTracingChunkData right)
	{
		return left.ChunkOriginSize.Equals(right.ChunkOriginSize) == false ||
		       left.HeightmapUvScaleOffset.Equals(right.HeightmapUvScaleOffset) == false;
	}

	private static ReadOnlySpan<RayTracingInstanceDescription> CollectionsMarshalAsSpan(
		List<RayTracingInstanceDescription> descriptions)
	{
		return System.Runtime.InteropServices.CollectionsMarshal.AsSpan(descriptions);
	}

	public void Dispose()
	{
		foreach (var record in _meshRecords.Values)
		{
			if (record.AccelerationStructure is IDisposable disposable)
			{
				disposable.Dispose();
			}
		}

		_meshRecords.Clear();
		_compactionQueue.Clear();
		_queuedForCompaction.Clear();
		_refittableStructures.Clear();
		_pendingBlasRefits.Clear();
		foreach (var record in _terrainInstances.Values)
		{
			DisposeTerrainRecordImmediately(record);
		}
		_terrainInstances.Clear();
		_terrainVertexPool.Dispose();
		foreach (var record in _terrainIndexBuffers.Values)
		{
			if (record.IndexBuffer is IDisposable disposableIndexBuffer)
			{
				disposableIndexBuffer.Dispose();
			}
		}
		_terrainIndexBuffers.Clear();

		if (_topLevelAccelerationStructure is IDisposable tlasDisposable)
		{
			tlasDisposable.Dispose();
		}
		_topLevelAccelerationStructure = null;

		if (_instanceIndexToInstanceHandleBuffer is IDisposable sidecarDisposable)
		{
			sidecarDisposable.Dispose();
		}
		_instanceIndexToInstanceHandleBuffer = null;
		if (_instanceIndexToTerrainRayTracingResolutionBuffer is IDisposable terrainSidecarDisposable)
		{
			terrainSidecarDisposable.Dispose();
		}
		_instanceIndexToTerrainRayTracingResolutionBuffer = null;
		_topLevelCapacity = 0;
		_sidecarDevice = null;
	}

	private static void DisposeTerrainRecordImmediately(in TerrainInstanceRecord record)
	{
		(record.AccelerationStructure as IDisposable)?.Dispose();
		record.VertexSlot.Dispose();
		if (record.OwnsIndexBuffer)
		{
			(record.IndexBuffer as IDisposable)?.Dispose();
		}
	}

	private struct RayTracingSceneStatsBuilder
	{
		public RayTracingSceneRebuildReason TopLevelRebuildReason;
		public int SkippedTerrainCount;
		public int SkippedTransparentCount;
	}

	private readonly record struct InstanceRecord(
		Mesh Mesh,
		IGfxBottomLevelAccelerationStructure AccelerationStructure,
		Matrix4x4 World,
		uint InstanceHandle,
		Material Material,
		bool HasMoved,
		bool AlphaTested);

	private readonly record struct TerrainInstanceRecord(
		uint InstanceHandle,
		Matrix4x4 World,
		TerrainRayTracingChunkData RayTracingChunk,
		TerrainDrawSurface TerrainSurface,
		TerrainVertexSlot VertexSlot,
		IGfxBuffer IndexBuffer,
		IGfxBottomLevelAccelerationStructure AccelerationStructure,
		bool HasValidGeometry,
		bool VertexUpdatePending,
		bool OwnsIndexBuffer);

	private readonly record struct TerrainIndexBufferRecord(IGfxBuffer IndexBuffer, uint IndexCount);

	/// <summary>One BLAS vertex rebuild: the chunk's tile and its neighbours, indexed as in terrain_rt_vertex_update.</summary>
	private readonly record struct TerrainVertexUpdateRecord(
		TerrainVertexSlot VertexSlot,
		uint[] NeighborHeightmaps,
		uint[] NeighborResidentMips,
		uint NeighborPresentMask,
		TerrainRayTracingChunkData RayTracingChunk,
		float HeightScale,
		int HeightmapWidth,
		int HeightmapHeight);

	/// <summary>
	/// Terrain chunks' BLAS vertices, in slots of a few large buffers. A buffer each meant thousands of buffers for a
	/// large terrain, each taking 0.3 ms to create and at least 64 KB of video memory for a few kilobytes of vertices.
	/// </summary>
	private sealed class TerrainVertexPool : IDisposable
	{
		private const ulong PageSizeBytes = 4UL * 1024 * 1024;
		// Slots start on 256-byte boundaries, which both the compute shader's root UAV and BLAS vertex reads accept.
		private const ulong SlotAlignmentBytes = 256;

		private readonly Lock _sync = new();
		private readonly Dictionary<ulong, SlotSize> _sizes = new();
		private bool _isDisposed;

		public TerrainVertexSlot Allocate(IGfxDevice device, ulong bytes)
		{
			var slotBytes = (bytes + SlotAlignmentBytes - 1) / SlotAlignmentBytes * SlotAlignmentBytes;
			lock (_sync)
			{
				ObjectDisposedException.ThrowIf(_isDisposed, this);
				if (_sizes.TryGetValue(slotBytes, out var size) == false)
				{
					size = new SlotSize();
					_sizes.Add(slotBytes, size);
				}

				if (size.Free.Count == 0)
				{
					var slotsPerPage = Math.Max(PageSizeBytes / slotBytes, 1UL);
					var page = device.CreateBuffer(new BufferDescriptor(
						slotsPerPage * slotBytes,
						BufferUsage.Vertex | BufferUsage.Structured,
						BufferFlags.AllowUnorderedAccess | BufferFlags.AllowShaderResource));
					size.Pages.Add(page);
					for (var slot = slotsPerPage; slot > 0; slot--)
					{
						size.Free.Push((page, (slot - 1) * slotBytes));
					}
				}

				var (buffer, offset) = size.Free.Pop();
				return new TerrainVertexSlot(this, size, buffer, offset);
			}
		}

		public void Free(SlotSize size, IGfxBuffer buffer, ulong offset)
		{
			lock (_sync)
			{
				if (_isDisposed == false)
				{
					size.Free.Push((buffer, offset));
				}
			}
		}

		/// <summary>Disposes every page at once: call it only when the GPU no longer reads any slot.</summary>
		public void Dispose()
		{
			lock (_sync)
			{
				_isDisposed = true;
				foreach (var size in _sizes.Values)
				{
					foreach (var page in size.Pages)
					{
						(page as IDisposable)?.Dispose();
					}
				}

				_sizes.Clear();
			}
		}

		public sealed class SlotSize
		{
			public List<IGfxBuffer> Pages { get; } = [];
			public Stack<(IGfxBuffer Buffer, ulong Offset)> Free { get; } = new();
		}
	}

	/// <summary>One chunk's vertices in a <see cref="TerrainVertexPool"/> page; disposing it frees the slot.</summary>
	private sealed class TerrainVertexSlot : IDisposable
	{
		private readonly TerrainVertexPool _pool;
		private readonly TerrainVertexPool.SlotSize _size;
		private int _freed;

		public TerrainVertexSlot(TerrainVertexPool pool, TerrainVertexPool.SlotSize size, IGfxBuffer buffer, ulong offsetBytes)
		{
			_pool = pool;
			_size = size;
			Buffer = buffer;
			OffsetBytes = offsetBytes;
		}

		public IGfxBuffer Buffer { get; }
		public ulong OffsetBytes { get; }

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _freed, 1) == 0)
			{
				_pool.Free(_size, Buffer, OffsetBytes);
			}
		}
	}

	private struct MeshAccelerationStructureRecord
	{
		public MeshAccelerationStructureRecord(IGfxBottomLevelAccelerationStructure accelerationStructure, int refCount)
		{
			AccelerationStructure = accelerationStructure;
			RefCount = refCount;
		}

		public IGfxBottomLevelAccelerationStructure AccelerationStructure { get; }
		public int RefCount { get; set; }
	}

	private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
	{
		public bool Equals(T? x, T? y) => ReferenceEquals(x, y);

		public int GetHashCode(T obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
	}
}
