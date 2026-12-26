using System.Numerics;
using System.Runtime.CompilerServices;
using WolfEngine.ECS;
using WolfEngine.Mathematics;

namespace WolfEngine.Rendering;

internal sealed class GpuDrawDatabase
{
	/// <summary>
	/// Pending updates kept across snapshot writes. Past this, replaying them costs more than rebuilding the GPU
	/// tables from the records, so they are dropped and the render thread rebuilds instead.
	/// </summary>
	public const int MaxRetainedUpdateCount = 1 << 16;

	private readonly GpuDrawTransformHistory _transformHistory;
	private readonly Dictionary<DrawRecordKey, DrawRecord> _records = new();
	private readonly Dictionary<Mesh, ResourceId> _meshHandles = new(new ReferenceComparer<Mesh>());
	private readonly Dictionary<Material, ResourceId> _materialHandles = new(new ReferenceComparer<Material>());
	private readonly List<Material> _newMaterials = new();
	private readonly List<GpuDrawUpdate> _updates = new();
	private readonly List<GpuFoliageSet> _foliageSets = new();
	private readonly List<GpuDetailFoliageSet> _detailFoliageSets = new();
	private readonly HashSet<DrawRecordKey> _persistentMeshKeys = new();
	private readonly HashSet<DrawRecordKey> _transientKeys = new();
	private readonly List<DrawRecordKey> _removeScratch = new();
	private readonly GpuDrawHandleRegistry _handles;
	// Copied from the shared registry at the end of each sync, because the render thread reads them while
	// the other snapshot's sync is changing the registry.
	private readonly List<uint> _instanceGenerations = new();
	private readonly List<uint> _meshGenerations = new();
	private readonly List<uint> _materialGenerations = new();
	private uint _activeInstanceUpperBound = 1;
	private int _copiedHandleVersion = -1;
	private int _syncStamp;
	private int _currentWorldId;
	private bool _reconcilePersistentMeshes;
	private bool _updatesDropped;

	public GpuDrawDatabase()
		: this(new GpuDrawTransformHistory(), new GpuDrawHandleRegistry())
	{
	}

	internal GpuDrawDatabase(GpuDrawTransformHistory transformHistory, GpuDrawHandleRegistry handles)
	{
		_transformHistory = transformHistory;
		_handles = handles;
		CopyHandleState();
	}

	public void BeginSync(bool reconcilePersistentMeshes = false)
	{
		_foliageSets.Clear();
		_detailFoliageSets.Clear();
		_newMaterials.Clear();
		_syncStamp++;
		_currentWorldId = 0;
		_reconcilePersistentMeshes = reconcilePersistentMeshes;
		_transformHistory.BeginFrame();
	}

	public void BeginWorld(int worldId)
	{
		_currentWorldId = worldId;
	}

	/// <summary>World scope for draws that no <see cref="World"/> produced.</summary>
	public const int NoWorldId = 0;

	public void ResetForSnapshotWrite()
	{
		// The render thread skips the GPU draw update when the scene is not drawn (a hidden scene viewport),
		// so updates can still be pending here. They are owed to the GPU tables, and discarding them would
		// leave those draws stale until something happened to touch them again. Keep them, unless the
		// backlog grew past MaxRetainedUpdateCount, in which case the pass rebuilds everything from the records.
		if (_updates.Count > MaxRetainedUpdateCount)
		{
			_updates.Clear();
			_updatesDropped = true;
		}

		_syncStamp++;
		_reconcilePersistentMeshes = false;
	}

	/// <summary>True once after pending updates were dropped; the GPU tables must be rebuilt from the records.</summary>
	public bool ConsumeDroppedUpdates()
	{
		var dropped = _updatesDropped;
		_updatesDropped = false;
		return dropped;
	}

	public void Touch(Entity entity, Mesh mesh, Material material, in Matrix4x4 worldTransform)
	{
		TouchMesh(entity, mesh, material, worldTransform);
	}

	public void TouchMesh(Entity entity, Mesh mesh, Material material, in Matrix4x4 worldTransform)
	{
		TouchMesh(entity, mesh, material, worldTransform, persistent: false, default, GpuDrawRole.Draw, 0);
	}

	/// <summary>
	/// Draws a mesh this sync with culling bounds of its own, in the mesh's local space, instead of the mesh's: for a mesh
	/// whose vertices move, such as a skinned instance, whose bind-pose bounds say little about where its pose is.
	/// </summary>
	public void TouchMesh(Entity entity, Mesh mesh, Material material, in Matrix4x4 worldTransform, in BoundingSphere localBounds)
	{
		TouchMesh(entity, mesh, material, worldTransform, persistent: false, default, GpuDrawRole.Draw, 0, localBounds);
	}

	public void TouchPersistentMesh(
		Entity entity,
		Mesh mesh,
		Material material,
		in Matrix4x4 worldTransform,
		in GpuDrawLod lod = default)
	{
		TouchMesh(entity, mesh, material, worldTransform, persistent: true, lod, GpuDrawRole.Draw, 0);
	}

	/// <summary>
	/// Keeps a mesh and material in the draw tables for this sync without drawing or ray tracing anything, for draws
	/// that the GPU writes itself, such as placed foliage. Untouched next sync, it is released.
	/// </summary>
	/// <param name="subdrawId">Tells apart several such records on one entity. Must be negative.</param>
	internal void TouchResourceAnchor(Entity entity, int subdrawId, Mesh mesh, Material material)
	{
		ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(subdrawId, 0);

		TouchMesh(entity, mesh, material, Matrix4x4.Identity, persistent: false, default, GpuDrawRole.ResourcesOnly, subdrawId);
	}

	/// <summary>
	/// Puts a mesh in the ray-tracing scene without rasterising it, for draws whose raster instances the GPU writes itself,
	/// such as placed foliage near the camera. It stays until <see cref="RemoveRayTracingInstance"/>, like a persistent
	/// mesh, so a caller only touches what changed. A sync that reconciles persistent meshes removes it unless it is
	/// touched again in that sync.
	/// </summary>
	/// <param name="subdrawId">Tells apart several such records on one entity. Must be negative.</param>
	internal void TouchRayTracingInstance(
		Entity entity,
		int subdrawId,
		Mesh mesh,
		Material material,
		in Matrix4x4 worldTransform)
	{
		ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(subdrawId, 0);

		TouchMesh(entity, mesh, material, worldTransform, persistent: true, default, GpuDrawRole.RayTracingOnly, subdrawId);
	}

	/// <summary>Removes a record added by <see cref="TouchRayTracingInstance"/> in the given world.</summary>
	internal void RemoveRayTracingInstance(int worldId, Entity entity, int subdrawId)
	{
		RemoveRecord(new DrawRecordKey(worldId, entity, subdrawId));
	}

	/// <summary>
	/// Draws one chunk of a water body's surface for this sync. Untouched next sync, it is released. Water chunks are
	/// told apart on the entity by their index, after the entity's own mesh draw.
	/// </summary>
	internal void TouchWaterChunk(Entity entity, int chunkIndex, Mesh mesh, Material material, in Matrix4x4 worldTransform)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(chunkIndex);
		ArgumentNullException.ThrowIfNull(mesh);
		ArgumentNullException.ThrowIfNull(material);

		TouchMesh(entity, mesh, material, worldTransform, persistent: false, default, GpuDrawRole.Draw, chunkIndex + 1);
	}

	/// <summary>The world scope that draws touched now belong to.</summary>
	internal int CurrentWorldId => _currentWorldId;

	/// <summary>
	/// The materials that mesh draws touched since <see cref="BeginSync"/> started using and that no other draw in this
	/// database used. The render pipeline hands them to the render graph, which tracks the ones it does not track yet,
	/// so a material is uploaded once a draw uses it. Only the first draw to use a material reports it, so steady
	/// frames report nothing. See docs/material-upload.md.
	/// </summary>
	internal IReadOnlyList<Material> NewMaterials => _newMaterials;

	/// <summary>Raised at the start of every sync.</summary>
	internal int SyncStamp => _syncStamp;

	/// <summary>
	/// True when this sync's end removes persistent records nobody touched, so callers that only touch changes must touch
	/// everything they keep.
	/// </summary>
	internal bool ReconcilesPersistentMeshes => _reconcilePersistentMeshes;

	/// <summary>
	/// Adds a terrain's placed foliage to this sync. The GPU cull draws its instances; nothing is recorded per instance.
	/// </summary>
	internal void TouchFoliage(Entity entity, TerrainFoliageRuntime foliage, in Matrix4x4 localToWorld)
	{
		ArgumentNullException.ThrowIfNull(foliage);

		_foliageSets.Add(new GpuFoliageSet(_currentWorldId, entity, foliage, localToWorld));
	}

	/// <summary>The placed foliage touched in the last sync.</summary>
	internal IReadOnlyList<GpuFoliageSet> FoliageSets => _foliageSets;

	/// <summary>
	/// Adds a terrain's detail foliage to this sync. The GPU generates and culls its plants; nothing is recorded per plant.
	/// </summary>
	internal void TouchDetailFoliage(
		Entity entity,
		TerrainDetailRuntime detail,
		in Matrix4x4 localToWorld,
		Material terrainMaterial,
		Vector2 terrainSize,
		float heightScale,
		Vector3 localCamera,
		TerrainFoliageOccupancy? occupancy = null)
	{
		ArgumentNullException.ThrowIfNull(detail);
		ArgumentNullException.ThrowIfNull(terrainMaterial);

		_detailFoliageSets.Add(new GpuDetailFoliageSet(
			_currentWorldId,
			entity,
			detail,
			localToWorld,
			terrainMaterial,
			terrainSize,
			heightScale,
			localCamera,
			occupancy));
	}

	/// <summary>The detail foliage touched in the last sync.</summary>
	internal IReadOnlyList<GpuDetailFoliageSet> DetailFoliageSets => _detailFoliageSets;

	public void RemovePersistentMesh(Entity entity)
	{
		// Transient records sharing the key (e.g. skinned meshes) are reconciled by EndSync instead.
		var key = new DrawRecordKey(_currentWorldId, entity, 0);
		if (_persistentMeshKeys.Contains(key))
		{
			RemoveRecord(key);
		}
	}

	/// <param name="localBounds">Culling bounds in the mesh's local space that replace the mesh's own; null for the mesh's.</param>
	private void TouchMesh(
		Entity entity,
		Mesh mesh,
		Material material,
		in Matrix4x4 worldTransform,
		bool persistent,
		in GpuDrawLod lod,
		GpuDrawRole role,
		int subdrawId,
		BoundingSphere? localBounds = null)
	{
		var key = new DrawRecordKey(_currentWorldId, entity, subdrawId);
		if (_records.TryGetValue(key, out var record) && record.Role != role)
		{
			RemoveRecord(key);
		}

		if (_records.TryGetValue(key, out record))
		{
			SetPersistence(key, persistent);
			ApplyChanges(key, record, GpuDrawKind.Mesh, mesh, material, worldTransform, lod, localBounds);
			record.LastSeenStamp = _syncStamp;
			return;
		}

		var newRecord = CreateRecord(key, GpuDrawKind.Mesh, mesh, material, worldTransform, localBounds);
		newRecord.Lod = lod;
		newRecord.Role = role;
		_records.Add(key, newRecord);
		SetPersistence(key, persistent);

		_updates.Add(GpuDrawUpdate.CreateAdd(
			newRecord.DrawKind,
			newRecord.InstanceHandle,
			newRecord.MeshHandle,
			newRecord.MaterialHandle,
			newRecord.PreviousWorld,
			newRecord.World,
			newRecord.BoundsCenterRadius,
			mesh,
			material).WithLod(lod).WithRole(role));
	}

	public void TouchDebugPrimitive(
		Entity entity,
		Mesh primitiveMesh,
		ColorRGBA tint,
		AlphaMode alphaMode,
		in Matrix4x4 worldTransform,
		TerrainChunkInstanceData instanceData = default)
	{
		var key = new DrawRecordKey(_currentWorldId, entity, 0);
		var resolvedAlphaMode = alphaMode == AlphaMode.AlphaBlend
			? AlphaMode.AlphaBlend
			: AlphaMode.Opaque;

		if (_records.TryGetValue(key, out var record))
		{
			if (record.DrawKind != GpuDrawKind.DebugPrimitive)
			{
				throw new InvalidOperationException(
					$"Shared draw kind mismatch for entity {record.Entity}. Existing kind={record.DrawKind}, requested kind={GpuDrawKind.DebugPrimitive}.");
			}

			ApplyDebugPrimitiveChanges(
				key,
				record,
				primitiveMesh,
				tint,
				resolvedAlphaMode,
				worldTransform,
				instanceData);
			record.LastSeenStamp = _syncStamp;
			return;
		}

		var material = CreateDebugPrimitiveMaterial(tint, resolvedAlphaMode);
		var newRecord = CreateRecord(
			key,
			GpuDrawKind.DebugPrimitive,
			primitiveMesh,
			material,
			worldTransform,
			terrainInstanceData: instanceData);
		_records.Add(key, newRecord);
		_transientKeys.Add(key);

		_updates.Add(GpuDrawUpdate.CreateAdd(
			newRecord.DrawKind,
			newRecord.InstanceHandle,
			newRecord.MeshHandle,
			newRecord.MaterialHandle,
			newRecord.PreviousWorld,
			newRecord.World,
			newRecord.BoundsCenterRadius,
			primitiveMesh,
			material,
			newRecord.TerrainInstanceData));
	}

	public void TouchTerrainChunk(
		Entity entity,
		int chunkIndex,
		Mesh mesh,
		Material material,
		in BoundingSphere localBounds,
		in TerrainChunkInstanceData instanceData,
		in TerrainDrawSurface surface,
		in Matrix4x4 worldTransform)
	{
		TouchTerrainChunk(
			entity,
			chunkIndex,
			mesh,
			material,
			localBounds,
			instanceData,
			surface,
			new TerrainRayTracingChunkData(chunkIndex, 16, 1, instanceData.ChunkOriginSize, instanceData.HeightmapUvScaleOffset),
			worldTransform);
	}

	public void TouchTerrainChunk(
		Entity entity,
		int chunkIndex,
		Mesh mesh,
		Material material,
		in BoundingSphere localBounds,
		in TerrainChunkInstanceData instanceData,
		in TerrainDrawSurface surface,
		in TerrainRayTracingChunkData rayTracingChunk,
		in Matrix4x4 worldTransform)
	{
		var key = new DrawRecordKey(_currentWorldId, entity, chunkIndex + 1);
		if (_records.TryGetValue(key, out var record))
		{
			if (record.DrawKind != GpuDrawKind.Terrain)
			{
				throw new InvalidOperationException(
					$"Shared draw kind mismatch for entity {record.Entity}. Existing kind={record.DrawKind}, requested kind={GpuDrawKind.Terrain}.");
			}

			ApplyTerrainChanges(key, record, mesh, material, localBounds, instanceData, surface, rayTracingChunk, worldTransform);
			record.LastSeenStamp = _syncStamp;
			return;
		}

		var newRecord = CreateRecord(key, GpuDrawKind.Terrain, mesh, material, worldTransform, localBounds, instanceData);
		newRecord.TerrainSurface = surface;
		newRecord.TerrainRayTracingChunk = rayTracingChunk;
		_records.Add(key, newRecord);
		_transientKeys.Add(key);

		_updates.Add(GpuDrawUpdate.CreateAdd(
			newRecord.DrawKind,
			newRecord.InstanceHandle,
			newRecord.MeshHandle,
			newRecord.MaterialHandle,
			newRecord.PreviousWorld,
			newRecord.World,
			newRecord.BoundsCenterRadius,
			mesh,
			material,
			newRecord.TerrainInstanceData,
			surface,
			rayTracingChunk));
	}

	public void EndSync()
	{
		_removeScratch.Clear();
		CollectUnseen(_transientKeys);
		if (_reconcilePersistentMeshes)
		{
			CollectUnseen(_persistentMeshKeys);
		}

		for (var i = 0; i < _removeScratch.Count; i++)
		{
			RemoveRecord(_removeScratch[i]);
		}
		_removeScratch.Clear();
		CopyHandleState();
	}

	private void CopyHandleState()
	{
		if (_copiedHandleVersion == _handles.Version)
		{
			return;
		}

		_handles.CopyGenerationTables(_instanceGenerations, _meshGenerations, _materialGenerations);
		_activeInstanceUpperBound = _handles.GetActiveInstanceUpperBound();
		_copiedHandleVersion = _handles.Version;
	}

	/// <summary>
	/// Refreshes this view's copy after all view gathers have mutated the frame-shared handle registry.
	/// </summary>
	internal void RefreshSharedHandleState() => CopyHandleState();

	private void CollectUnseen(HashSet<DrawRecordKey> keys)
	{
		foreach (var key in keys)
		{
			if (_records[key].LastSeenStamp != _syncStamp)
			{
				_removeScratch.Add(key);
			}
		}
	}

	private void SetPersistence(in DrawRecordKey key, bool persistent)
	{
		if (persistent)
		{
			_transientKeys.Remove(key);
			_persistentMeshKeys.Add(key);
			return;
		}

		_persistentMeshKeys.Remove(key);
		_transientKeys.Add(key);
	}

	private void RemoveRecord(in DrawRecordKey key)
	{
		if (_records.Remove(key, out var record) == false)
		{
			return;
		}

		_persistentMeshKeys.Remove(key);
		_transientKeys.Remove(key);
		_updates.Add(GpuDrawUpdate.CreateRemove(record.DrawKind, record.InstanceHandle));
		ReleaseRecord(key, record);
		_transformHistory.Remove(key);
	}

	public void NotifyMaterialChanged(Material material)
	{
		ArgumentNullException.ThrowIfNull(material);

		foreach (var record in _records.Values)
		{
			if (ReferenceEquals(record.Material, material) == false)
			{
				continue;
			}

			_updates.Add(GpuDrawUpdate.CreateMaterialUpdate(
				record.DrawKind,
				record.InstanceHandle,
				record.MeshHandle,
				record.MaterialHandle,
				// An instance update rewrites the whole entry, so a material change that carried the
				// current transform as both halves would flatten the draw's motion vector to zero.
				record.PreviousWorld,
				record.World,
				record.BoundsCenterRadius,
				record.Mesh,
				material).WithLod(record.Lod).WithRole(record.Role));
		}
	}

	public void CollectDrawEntries(List<GpuDrawEntry> destination)
	{
		destination.Clear();
		foreach (var record in _records.Values)
		{
			destination.Add(new GpuDrawEntry(
				record.DrawKind,
				record.InstanceHandle,
				record.MeshHandle,
				record.MaterialHandle,
				record.Mesh,
				record.Material,
				record.TerrainInstanceData,
				record.TerrainSurface,
				record.TerrainRayTracingChunk,
				record.PreviousWorld,
				record.World,
				record.BoundsCenterRadius,
				record.Lod,
				record.Role));
		}
	}

	public void ConsumeUpdates(List<GpuDrawUpdate> destination)
	{
		destination.Clear();
		destination.AddRange(_updates);
		_updates.Clear();
	}

	public void CopyUpdates(List<GpuDrawUpdate> destination)
	{
		destination.Clear();
		destination.AddRange(_updates);
	}

	/// <summary>Gets the mesh's GPU handle.</summary>
	public bool TryGetMeshHandle(Mesh mesh, out GpuDrawHandle meshHandle)
	{
		if (mesh is not null && _meshHandles.TryGetValue(mesh, out var entry))
		{
			meshHandle = entry.Handle;
			return true;
		}

		meshHandle = GpuDrawHandle.Invalid;
		return false;
	}

	/// <summary>Gets the material's GPU handle.</summary>
	public bool TryGetMaterialHandle(Material material, out GpuDrawHandle materialHandle)
	{
		if (material is not null && _materialHandles.TryGetValue(material, out var entry))
		{
			materialHandle = entry.Handle;
			return true;
		}

		materialHandle = GpuDrawHandle.Invalid;
		return false;
	}

	/// <summary>Covers instances held by any snapshot database, since they share the GPU draw tables.</summary>
	public uint GetActiveInstanceUpperBound() => _activeInstanceUpperBound;

	/// <summary>Instance slots handed out so far, including slot zero: what the instance tables must hold.</summary>
	public int InstanceSlotCount => _instanceGenerations.Count;

	/// <summary>Mesh slots handed out so far, including slot zero: what the mesh table must hold.</summary>
	public int MeshSlotCount => _meshGenerations.Count;

	/// <summary>Material slots handed out so far, including slot zero: what the material tables must hold.</summary>
	public int MaterialSlotCount => _materialGenerations.Count;

	public void CopyGenerationTables(
		List<uint> instanceGenerations,
		List<uint> meshGenerations,
		List<uint> materialGenerations)
	{
		CopyList(_instanceGenerations, instanceGenerations);
		CopyList(_meshGenerations, meshGenerations);
		CopyList(_materialGenerations, materialGenerations);
	}

	public GpuDrawHandle FallbackMeshHandle => GpuDrawHandle.Create(0, (ushort)_meshGenerations[0]);

	public GpuDrawHandle FallbackMaterialHandle => GpuDrawHandle.Create(0, (ushort)_materialGenerations[0]);

	public bool IsCurrentInstanceHandle(in GpuDrawHandle handle) =>
		handle.IsValid &&
		(uint)handle.Index < (uint)_instanceGenerations.Count &&
		_instanceGenerations[handle.Index] == handle.Generation;

	public bool IsCurrentMaterialHandle(in GpuDrawHandle handle) =>
		handle.IsValid &&
		(uint)handle.Index < (uint)_materialGenerations.Count &&
		_materialGenerations[handle.Index] == handle.Generation;

	private static void CopyList(List<uint> source, List<uint> destination)
	{
		destination.Clear();
		destination.AddRange(source);
	}

	private void ApplyChanges(
		in DrawRecordKey key,
		DrawRecord record,
		GpuDrawKind drawKind,
		Mesh mesh,
		Material material,
		in Matrix4x4 worldTransform,
		in GpuDrawLod lod = default,
		BoundingSphere? localBounds = null)
	{
		if (record.DrawKind != drawKind)
		{
			throw new InvalidOperationException(
				$"Shared draw kind mismatch for entity {record.Entity}. Existing kind={record.DrawKind}, requested kind={drawKind}.");
		}

		var uploadPreviousWorld = _transformHistory.Advance(key, worldTransform);
		var transformChanged = record.World.Equals(worldTransform) == false;
		var windingChanged = GpuDrawClassification.ReversesWinding(record.World) !=
		                     GpuDrawClassification.ReversesWinding(worldTransform);
		var meshChanged = ReferenceEquals(record.Mesh, mesh) == false;
		var materialChanged = ReferenceEquals(record.Material, material) == false;
		var materialResourceChanged = materialChanged == false && record.MaterialResourceRevision != material.ResourceRevision;
		var uploadStale = _transformHistory.IsUploadStale(key, uploadPreviousWorld, worldTransform);
		var lodChanged = record.Lod.Equals(lod) == false;
		var boundsChanged = localBounds is { } bounds
			? record.HasBoundsOverride == false || BoundsEqual(record.LocalBoundsOverride, bounds) == false
			: record.HasBoundsOverride;

		// The record mirrors what the instance table should hold even when nothing is uploaded, because a
		// full GPU state refresh re-uploads straight from the records.
		record.PreviousWorld = uploadPreviousWorld;
		record.World = worldTransform;
		record.Lod = lod;

		if ((transformChanged || meshChanged || materialChanged || materialResourceChanged || uploadStale || lodChanged || boundsChanged) == false)
		{
			return;
		}

		if (boundsChanged)
		{
			record.HasBoundsOverride = localBounds.HasValue;
			record.LocalBoundsOverride = localBounds ?? default;
		}

		if (meshChanged)
		{
			ReleaseMesh(record.MeshHandle, record.Mesh);
			record.Mesh = mesh;
			record.MeshHandle = AcquireMeshHandle(mesh);
		}

		if (materialChanged)
		{
			ReleaseMaterial(record.MaterialHandle, record.Material);
			record.Material = material;
			record.MaterialHandle = AcquireMaterialHandle(material, drawKind);
			record.MaterialResourceRevision = material.ResourceRevision;
		}
		else if (materialResourceChanged)
		{
			record.MaterialResourceRevision = material.ResourceRevision;
		}

		if (transformChanged || meshChanged || boundsChanged)
		{
			ComputeBounds(record, mesh);
		}

		if (meshChanged)
		{
			_updates.Add(GpuDrawUpdate.CreateMeshUpdate(
				record.DrawKind,
				record.InstanceHandle,
				record.MeshHandle,
				record.MaterialHandle,
				record.PreviousWorld,
				record.World,
				record.BoundsCenterRadius,
				mesh).WithLod(record.Lod).WithRole(record.Role));
		}

		if (materialChanged || materialResourceChanged || windingChanged)
		{
			_updates.Add(GpuDrawUpdate.CreateMaterialUpdate(
				record.DrawKind,
				record.InstanceHandle,
				record.MeshHandle,
				record.MaterialHandle,
				record.PreviousWorld,
				record.World,
				record.BoundsCenterRadius,
				record.Mesh,
				material).WithLod(record.Lod).WithRole(record.Role));
		}

		// Group membership and bounds live in the instance data, which a transform update rewrites.
		if (uploadStale || lodChanged || (boundsChanged && meshChanged == false))
		{
			_updates.Add(GpuDrawUpdate.CreateTransformUpdate(
				record.DrawKind,
				record.InstanceHandle,
				record.MeshHandle,
				record.MaterialHandle,
				record.PreviousWorld,
				record.World,
				record.BoundsCenterRadius,
				mesh: record.Mesh).WithLod(record.Lod).WithRole(record.Role));
		}

		_transformHistory.RecordUpload(key, record.PreviousWorld, record.World);
	}

	private void ApplyDebugPrimitiveChanges(
		in DrawRecordKey key,
		DrawRecord record,
		Mesh primitiveMesh,
		ColorRGBA tint,
		AlphaMode alphaMode,
		in Matrix4x4 worldTransform,
		in TerrainChunkInstanceData instanceData)
	{
		var material = record.Material;
		var uploadPreviousWorld = _transformHistory.Advance(key, worldTransform);
		var transformChanged = record.World.Equals(worldTransform) == false;
		var windingChanged = GpuDrawClassification.ReversesWinding(record.World) !=
		                     GpuDrawClassification.ReversesWinding(worldTransform);
		var meshChanged = ReferenceEquals(record.Mesh, primitiveMesh) == false;
		var tintChanged = material.Color.Equals(tint) == false;
		var alphaModeChanged = material.AlphaMode != alphaMode;
		var instanceDataChanged = TerrainInstanceEquals(record.TerrainInstanceData, instanceData) == false;
		var uploadStale = _transformHistory.IsUploadStale(key, uploadPreviousWorld, worldTransform);

		record.PreviousWorld = uploadPreviousWorld;
		record.World = worldTransform;

		if ((transformChanged || meshChanged || tintChanged || alphaModeChanged || instanceDataChanged || uploadStale) == false)
		{
			return;
		}

		if (meshChanged)
		{
			ReleaseMesh(record.MeshHandle, record.Mesh);
			record.Mesh = primitiveMesh;
			record.MeshHandle = AcquireMeshHandle(primitiveMesh);
		}

		if (transformChanged || meshChanged)
		{
			ComputeBounds(record, primitiveMesh);
		}
		record.TerrainInstanceData = instanceData;

		if (meshChanged)
		{
			_updates.Add(GpuDrawUpdate.CreateMeshUpdate(
				record.DrawKind,
				record.InstanceHandle,
				record.MeshHandle,
				record.MaterialHandle,
				record.PreviousWorld,
				record.World,
				record.BoundsCenterRadius,
				record.Mesh,
				record.TerrainInstanceData));
		}

		if (tintChanged || alphaModeChanged || windingChanged)
		{
			material.Color = tint;
			material.AlphaMode = alphaMode;
			_updates.Add(GpuDrawUpdate.CreateMaterialUpdate(
				record.DrawKind,
				record.InstanceHandle,
				record.MeshHandle,
				record.MaterialHandle,
				record.PreviousWorld,
				record.World,
				record.BoundsCenterRadius,
				record.Mesh,
				record.Material,
				record.TerrainInstanceData));
		}

		if (uploadStale || instanceDataChanged)
		{
			_updates.Add(GpuDrawUpdate.CreateTransformUpdate(
				record.DrawKind,
				record.InstanceHandle,
				record.MeshHandle,
				record.MaterialHandle,
				record.PreviousWorld,
				record.World,
				record.BoundsCenterRadius,
				record.TerrainInstanceData,
				mesh: record.Mesh));
		}

		_transformHistory.RecordUpload(key, record.PreviousWorld, record.World);
	}

	private void ApplyTerrainChanges(
		in DrawRecordKey key,
		DrawRecord record,
		Mesh mesh,
		Material material,
		in BoundingSphere localBounds,
		in TerrainChunkInstanceData instanceData,
		in TerrainDrawSurface surface,
		in TerrainRayTracingChunkData rayTracingChunk,
		in Matrix4x4 worldTransform)
	{
		var uploadPreviousWorld = _transformHistory.Advance(key, worldTransform);
		var transformChanged = record.World.Equals(worldTransform) == false;
		var windingChanged = GpuDrawClassification.ReversesWinding(record.World) !=
		                     GpuDrawClassification.ReversesWinding(worldTransform);
		var meshChanged = ReferenceEquals(record.Mesh, mesh) == false;
		var materialChanged = ReferenceEquals(record.Material, material) == false;
		var materialResourceChanged = materialChanged == false && record.MaterialResourceRevision != material.ResourceRevision;
		var terrainInstanceChanged = TerrainInstanceEquals(record.TerrainInstanceData, instanceData) == false;
		var boundsChanged = record.HasBoundsOverride == false || record.LocalBoundsOverride.Equals(localBounds) == false;
		var surfaceChanged = record.TerrainSurface.HasValue == false || TerrainSurfaceEquals(record.TerrainSurface.Value, surface) == false;
		var rayTracingChunkChanged = TerrainRayTracingChunkEquals(record.TerrainRayTracingChunk, rayTracingChunk) == false;
		var uploadStale = _transformHistory.IsUploadStale(key, uploadPreviousWorld, worldTransform);

		record.PreviousWorld = uploadPreviousWorld;
		record.World = worldTransform;

		if ((transformChanged || meshChanged || materialChanged || materialResourceChanged || terrainInstanceChanged || boundsChanged || surfaceChanged || rayTracingChunkChanged || uploadStale) == false)
		{
			return;
		}

		if (meshChanged)
		{
			ReleaseMesh(record.MeshHandle, record.Mesh);
			record.Mesh = mesh;
			record.MeshHandle = AcquireMeshHandle(mesh);
		}

		if (materialChanged)
		{
			ReleaseMaterial(record.MaterialHandle, record.Material);
			record.Material = material;
			record.MaterialHandle = AcquireMaterialHandle(material, GpuDrawKind.Terrain);
			record.MaterialResourceRevision = material.ResourceRevision;
		}
		else if (materialResourceChanged)
		{
			record.MaterialResourceRevision = material.ResourceRevision;
		}

		if (surfaceChanged)
		{
			record.TerrainSurface = surface;
		}

		if (rayTracingChunkChanged || terrainInstanceChanged)
		{
			record.TerrainRayTracingChunk = rayTracingChunk;
		}

		if (terrainInstanceChanged)
		{
			record.TerrainInstanceData = instanceData;
		}

		if (boundsChanged)
		{
			record.HasBoundsOverride = true;
			record.LocalBoundsOverride = localBounds;
		}

		if (transformChanged || meshChanged || boundsChanged || terrainInstanceChanged)
		{
			ComputeBounds(record, mesh);
		}

		if (meshChanged)
		{
			_updates.Add(GpuDrawUpdate.CreateMeshUpdate(
				record.DrawKind,
				record.InstanceHandle,
				record.MeshHandle,
				record.MaterialHandle,
				record.PreviousWorld,
				record.World,
				record.BoundsCenterRadius,
				record.Mesh,
				record.TerrainInstanceData,
				record.TerrainSurface,
				record.TerrainRayTracingChunk));
		}

		if (materialChanged || materialResourceChanged || surfaceChanged || rayTracingChunkChanged || windingChanged)
		{
			_updates.Add(GpuDrawUpdate.CreateMaterialUpdate(
				record.DrawKind,
				record.InstanceHandle,
				record.MeshHandle,
				record.MaterialHandle,
				record.PreviousWorld,
				record.World,
				record.BoundsCenterRadius,
				record.Mesh,
				record.Material,
				record.TerrainInstanceData,
				record.TerrainSurface,
				record.TerrainRayTracingChunk));
		}

		if (uploadStale || terrainInstanceChanged || boundsChanged)
		{
			_updates.Add(GpuDrawUpdate.CreateTransformUpdate(
				record.DrawKind,
				record.InstanceHandle,
				record.MeshHandle,
				record.MaterialHandle,
				record.PreviousWorld,
				record.World,
				record.BoundsCenterRadius,
				record.TerrainInstanceData,
				record.TerrainRayTracingChunk,
				mesh: record.Mesh));
		}

		_transformHistory.RecordUpload(key, record.PreviousWorld, record.World);
	}

	private DrawRecord CreateRecord(
		DrawRecordKey key,
		GpuDrawKind drawKind,
		Mesh mesh,
		Material material,
		in Matrix4x4 worldTransform,
		BoundingSphere? localBoundsOverride = null,
		TerrainChunkInstanceData? terrainInstanceData = null)
	{
		// An invalid handle means the instance table is full. The record is still kept so the entity is
		// reconciled like any other, but nothing is uploaded for it and the key is never released.
		var instanceHandle = _handles.AcquireInstance(key);
		var record = new DrawRecord
		{
			Entity = key.Entity,
			DrawKind = drawKind,
			InstanceHandle = instanceHandle,
			Mesh = mesh,
			Material = material,
			MeshHandle = AcquireMeshHandle(mesh),
			MaterialHandle = AcquireMaterialHandle(material, drawKind),
			MaterialResourceRevision = material.ResourceRevision,
			World = worldTransform,
			// A draw the other snapshot buffer already tracks keeps moving through the frame it first
			// appears in this database, so its history rather than its current transform is what the
			// motion vector spans.
			PreviousWorld = _transformHistory.Advance(key, worldTransform),
			LastSeenStamp = _syncStamp,
			HasBoundsOverride = localBoundsOverride.HasValue,
			LocalBoundsOverride = localBoundsOverride ?? default,
			TerrainInstanceData = terrainInstanceData ?? default
		};

		ComputeBounds(record, mesh);
		_transformHistory.RecordUpload(key, record.PreviousWorld, record.World);
		return record;
	}

	private void ReleaseRecord(in DrawRecordKey key, DrawRecord record)
	{
		if (record.InstanceHandle.IsValid)
		{
			_handles.ReleaseInstance(key);
		}

		ReleaseMesh(record.MeshHandle, record.Mesh);
		ReleaseMaterial(record.MaterialHandle, record.Material);
	}

	// Per-database reference counts, so the render thread can look handles up without touching the shared
	// registry. The registry is acquired from and released to as this database starts and stops using one.
	private GpuDrawHandle AcquireMeshHandle(Mesh mesh)
	{
		if (_meshHandles.TryGetValue(mesh, out var entry))
		{
			entry.RefCount++;
			_meshHandles[mesh] = entry;
			return entry.Handle;
		}

		var handle = _handles.AcquireMesh(mesh);
		_meshHandles[mesh] = new ResourceId(handle, 1);
		return handle;
	}

	private void ReleaseMesh(GpuDrawHandle handle, Mesh mesh)
	{
		if (_meshHandles.TryGetValue(mesh, out var entry) == false)
		{
			return;
		}

		entry.RefCount--;
		if (entry.RefCount > 0)
		{
			_meshHandles[mesh] = entry;
			return;
		}

		_meshHandles.Remove(mesh);
		_handles.ReleaseMesh(mesh);
	}

	private GpuDrawHandle AcquireMaterialHandle(Material material, GpuDrawKind drawKind)
	{
		if (_materialHandles.TryGetValue(material, out var entry))
		{
			entry.RefCount++;
			_materialHandles[material] = entry;
			return entry.Handle;
		}

		// Only mesh draws wait for their material's GPU resources. Debug primitives and terrain draw from the
		// material's factors alone, and terrain ensures its material itself.
		if (drawKind == GpuDrawKind.Mesh)
		{
			_newMaterials.Add(material);
		}

		var handle = _handles.AcquireMaterial(material);
		_materialHandles[material] = new ResourceId(handle, 1);
		return handle;
	}

	private void ReleaseMaterial(GpuDrawHandle handle, Material material)
	{
		if (_materialHandles.TryGetValue(material, out var entry) == false)
		{
			return;
		}

		entry.RefCount--;
		if (entry.RefCount > 0)
		{
			_materialHandles[material] = entry;
			return;
		}

		_materialHandles.Remove(material);
		_handles.ReleaseMaterial(material);
	}

	private static bool BoundsEqual(in BoundingSphere a, in BoundingSphere b)
	{
		return a.Center == b.Center && a.Radius == b.Radius;
	}

	private static void ComputeBounds(DrawRecord record, Mesh mesh)
	{
		var bounds = record.HasBoundsOverride ? record.LocalBoundsOverride : mesh.BoundingSphere;
		record.BoundsCenterRadius = new(Vector3.Transform(bounds.Center, record.World),
			bounds.Radius * GetMaxScale(record.World));
	}

	private static float GetMaxScale(in Matrix4x4 matrix)
	{
		var scaleX = new Vector3(matrix.M11, matrix.M12, matrix.M13).Length();
		var scaleY = new Vector3(matrix.M21, matrix.M22, matrix.M23).Length();
		var scaleZ = new Vector3(matrix.M31, matrix.M32, matrix.M33).Length();
		return MathF.Max(scaleX, MathF.Max(scaleY, scaleZ));
	}

	private static Material CreateDebugPrimitiveMaterial(ColorRGBA tint, AlphaMode alphaMode)
	{
		return new Material("__debug_primitive__")
		{
			Color = tint,
			AlphaMode = alphaMode,
			AlphaCutoff = 0.0f,
			MetallicFactor = 0.0f,
			RoughnessFactor = 1.0f,
			EmissiveFactor = Vector3.Zero,
			EmissiveIntensity = 0.0f
		};
	}

	private static bool TerrainSurfaceEquals(in TerrainDrawSurface left, in TerrainDrawSurface right)
	{
		// A terrain makes a new tile set whenever any tile's textures change, so the reference stands for all of them.
		if (ReferenceEquals(left.TileSet, right.TileSet) == false ||
		    MathF.Abs(left.HeightScale - right.HeightScale) > 0.0001f ||
		    left.LayerCount != right.LayerCount ||
		    MathF.Abs(left.HeightBlendSharpness - right.HeightBlendSharpness) > 0.0001f ||
		    MathF.Abs(left.AutoMaterialBlendDegrees - right.AutoMaterialBlendDegrees) > 0.0001f ||
		    left.Layers.Count != right.Layers.Count)
		{
			return false;
		}

		for (var i = 0; i < left.Layers.Count; i++)
		{
			if (!TerrainLayerEquals(left.Layers[i], right.Layers[i]))
			{
				return false;
			}
		}

		return true;
	}

	private static bool TerrainInstanceEquals(in TerrainChunkInstanceData left, in TerrainChunkInstanceData right)
	{
		return left.ChunkOriginSize.Equals(right.ChunkOriginSize) &&
		       left.HeightmapUvScaleOffset.Equals(right.HeightmapUvScaleOffset) &&
		       left.HasHoles == right.HasHoles;
	}

	private static bool TerrainRayTracingChunkEquals(in TerrainRayTracingChunkData left, in TerrainRayTracingChunkData right)
	{
		return left.ChunkIndex == right.ChunkIndex &&
		       left.ResolutionInQuads == right.ResolutionInQuads &&
		       left.GeometryRevision == right.GeometryRevision &&
		       left.Tile == right.Tile &&
		       ReferenceEquals(left.HoleQuads, right.HoleQuads);
	}

	private static bool TerrainLayerEquals(in TerrainResolvedLayer left, in TerrainResolvedLayer right)
	{
		return ReferenceEquals(left.Albedo, right.Albedo) &&
		       left.AlbedoResourceRevision == right.AlbedoResourceRevision &&
		       ReferenceEquals(left.Normal, right.Normal) &&
		       left.NormalResourceRevision == right.NormalResourceRevision &&
		       ReferenceEquals(left.Orm, right.Orm) &&
		       left.OrmResourceRevision == right.OrmResourceRevision &&
		       ReferenceEquals(left.Height, right.Height) &&
		       left.HeightResourceRevision == right.HeightResourceRevision &&
		       MathF.Abs(left.Scale - right.Scale) <= 0.0001f &&
		       left.AutoMaterial == right.AutoMaterial &&
		       left.UseMinimumSlope == right.UseMinimumSlope &&
		       MathF.Abs(left.MinimumSlopeDegrees - right.MinimumSlopeDegrees) <= 0.0001f &&
		       left.Glints == right.Glints;
	}

	internal sealed class DrawRecord
	{
		public Entity Entity = default;
		public GpuDrawKind DrawKind;
		public GpuDrawHandle InstanceHandle;
		public GpuDrawHandle MeshHandle;
		public GpuDrawHandle MaterialHandle;
		public Mesh Mesh = null!;
		public Material Material = null!;
		public int MaterialResourceRevision;
		public TerrainDrawSurface? TerrainSurface;
		public TerrainChunkInstanceData TerrainInstanceData;
		public TerrainRayTracingChunkData TerrainRayTracingChunk;
		public bool HasBoundsOverride;
		public BoundingSphere LocalBoundsOverride;
		public Matrix4x4 PreviousWorld;
		public Matrix4x4 World;
		public Vector4 BoundsCenterRadius;
		public GpuDrawLod Lod;
		public GpuDrawRole Role;
		public int LastSeenStamp;
	}

	private struct ResourceId
	{
		public ResourceId(GpuDrawHandle handle, int refCount)
		{
			Handle = handle;
			RefCount = refCount;
		}

		public GpuDrawHandle Handle { get; set; }

		public int RefCount { get; set; }
	}

	internal readonly record struct DrawRecordKey(int WorldId, Entity Entity, int SubdrawId);

	private sealed class EntityComparer : IEqualityComparer<Entity>
	{
		public bool Equals(Entity x, Entity y) => x.Equals(y);

		public int GetHashCode(Entity obj) => HashCode.Combine(obj.Index, obj.Generation);
	}

	private sealed class ReferenceComparer<T> : IEqualityComparer<T> where T : class
	{
		public bool Equals(T? x, T? y) => ReferenceEquals(x, y);

		public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
	}
}

internal readonly struct GpuDrawEntry
{
	public GpuDrawEntry(
		GpuDrawKind drawKind,
		GpuDrawHandle instanceHandle,
		GpuDrawHandle meshHandle,
		GpuDrawHandle materialHandle,
		Mesh mesh,
		Material material,
		TerrainChunkInstanceData terrainInstanceData,
		TerrainDrawSurface? terrainSurface,
		TerrainRayTracingChunkData terrainRayTracingChunk,
		Matrix4x4 previousWorld,
		Matrix4x4 world,
		Vector4 boundsCenterRadius,
		GpuDrawLod lod = default,
		GpuDrawRole role = GpuDrawRole.Draw)
	{
		DrawKind = drawKind;
		InstanceHandle = instanceHandle;
		MeshHandle = meshHandle;
		MaterialHandle = materialHandle;
		Mesh = mesh;
		Material = material;
		TerrainInstanceData = terrainInstanceData;
		TerrainSurface = terrainSurface;
		TerrainRayTracingChunk = terrainRayTracingChunk;
		PreviousWorld = previousWorld;
		World = world;
		BoundsCenterRadius = boundsCenterRadius;
		Lod = lod;
		Role = role;
	}

	public GpuDrawKind DrawKind { get; }
	public GpuDrawHandle InstanceHandle { get; }
	public GpuDrawHandle MeshHandle { get; }
	public GpuDrawHandle MaterialHandle { get; }
	public Mesh Mesh { get; }
	public Material Material { get; }
	public TerrainChunkInstanceData TerrainInstanceData { get; }
	public TerrainDrawSurface? TerrainSurface { get; }
	public TerrainRayTracingChunkData TerrainRayTracingChunk { get; }
	public Matrix4x4 PreviousWorld { get; }
	public Matrix4x4 World { get; }
	public Vector4 BoundsCenterRadius { get; }
	public GpuDrawLod Lod { get; }
	public GpuDrawRole Role { get; }

	public int InstanceIndex => InstanceHandle.Index;
	public int MeshIndex => MeshHandle.Index;
	public int MaterialIndex => MaterialHandle.Index;
}

internal readonly struct GpuDrawUpdate
{
	private GpuDrawUpdate(
		GpuDrawUpdateType type,
		GpuDrawKind drawKind,
		GpuDrawHandle instanceHandle,
		GpuDrawHandle meshHandle,
		GpuDrawHandle materialHandle,
		Matrix4x4 previousWorld,
		Matrix4x4 world,
		Vector4 boundsCenterRadius,
		Mesh? mesh,
		Material? material,
		TerrainChunkInstanceData terrainInstanceData,
		TerrainDrawSurface? terrainSurface,
		TerrainRayTracingChunkData terrainRayTracingChunk)
	{
		Type = type;
		DrawKind = drawKind;
		InstanceHandle = instanceHandle;
		MeshHandle = meshHandle;
		MaterialHandle = materialHandle;
		PreviousWorld = previousWorld;
		World = world;
		BoundsCenterRadius = boundsCenterRadius;
		Mesh = mesh;
		Material = material;
		TerrainInstanceData = terrainInstanceData;
		TerrainSurface = terrainSurface;
		TerrainRayTracingChunk = terrainRayTracingChunk;
	}

	public GpuDrawUpdateType Type { get; }
	public GpuDrawKind DrawKind { get; }
	public GpuDrawHandle InstanceHandle { get; }
	public GpuDrawHandle MeshHandle { get; }
	public GpuDrawHandle MaterialHandle { get; }
	public Matrix4x4 PreviousWorld { get; }
	public Matrix4x4 World { get; }
	public Vector4 BoundsCenterRadius { get; }
	public Mesh? Mesh { get; }
	public Material? Material { get; }
	public TerrainChunkInstanceData TerrainInstanceData { get; }
	public TerrainDrawSurface? TerrainSurface { get; }
	public TerrainRayTracingChunkData TerrainRayTracingChunk { get; }

	/// <summary>The instance's <see cref="LodGroup"/> membership, which every update rewrites with its instance data.</summary>
	public GpuDrawLod Lod { get; private init; }

	public int InstanceIndex => InstanceHandle.Index;
	public int MeshIndex => MeshHandle.Index;
	public int MaterialIndex => MaterialHandle.Index;

	public GpuDrawUpdate WithLod(in GpuDrawLod lod) => this with { Lod = lod };

	/// <summary>Whether the instance is rasterised, ray traced, or only keeps its mesh and material resident.</summary>
	public GpuDrawRole Role { get; private init; }

	public GpuDrawUpdate WithRole(GpuDrawRole role) => this with { Role = role };

	public static GpuDrawUpdate CreateAdd(
		GpuDrawKind drawKind,
		GpuDrawHandle instanceHandle,
		GpuDrawHandle meshHandle,
		GpuDrawHandle materialHandle,
		in Matrix4x4 previousWorld,
		in Matrix4x4 world,
		Vector4 boundsCenterRadius,
		Mesh mesh,
		Material material,
		TerrainChunkInstanceData terrainInstanceData = default,
		TerrainDrawSurface? terrainSurface = null,
		TerrainRayTracingChunkData terrainRayTracingChunk = default)
	{
		return new GpuDrawUpdate(
			GpuDrawUpdateType.Add,
			drawKind,
			instanceHandle,
			meshHandle,
			materialHandle,
			previousWorld,
			world,
			boundsCenterRadius,
			mesh,
			material,
			terrainInstanceData,
			terrainSurface,
			terrainRayTracingChunk);
	}

	public static GpuDrawUpdate CreateRemove(GpuDrawKind drawKind, GpuDrawHandle instanceHandle)
	{
		return new GpuDrawUpdate(
			GpuDrawUpdateType.Remove,
			drawKind,
			instanceHandle,
			GpuDrawHandle.Invalid,
			GpuDrawHandle.Invalid,
			Matrix4x4.Identity,
			Matrix4x4.Identity,
			Vector4.Zero,
			null,
			null,
			default,
			null,
			default);
	}

	public static GpuDrawUpdate CreateTransformUpdate(
		GpuDrawKind drawKind,
		GpuDrawHandle instanceHandle,
		GpuDrawHandle meshHandle,
		GpuDrawHandle materialHandle,
		in Matrix4x4 previousWorld,
		in Matrix4x4 world,
		Vector4 boundsCenterRadius,
		TerrainChunkInstanceData terrainInstanceData = default,
		TerrainRayTracingChunkData terrainRayTracingChunk = default,
		Mesh? mesh = null)
	{
		return new GpuDrawUpdate(
			GpuDrawUpdateType.UpdateTransform,
			drawKind,
			instanceHandle,
			meshHandle,
			materialHandle,
			previousWorld,
			world,
			boundsCenterRadius,
			mesh,
			null,
			terrainInstanceData,
			null,
			terrainRayTracingChunk);
	}

	public static GpuDrawUpdate CreateMaterialUpdate(
		GpuDrawKind drawKind,
		GpuDrawHandle instanceHandle,
		GpuDrawHandle meshHandle,
		GpuDrawHandle materialHandle,
		in Matrix4x4 previousWorld,
		in Matrix4x4 world,
		Vector4 boundsCenterRadius,
		Mesh mesh,
		Material material,
		TerrainChunkInstanceData terrainInstanceData = default,
		TerrainDrawSurface? terrainSurface = null,
		TerrainRayTracingChunkData terrainRayTracingChunk = default)
	{
		return new GpuDrawUpdate(
			GpuDrawUpdateType.UpdateMaterial,
			drawKind,
			instanceHandle,
			meshHandle,
			materialHandle,
			previousWorld,
			world,
			boundsCenterRadius,
			mesh,
			material,
			terrainInstanceData,
			terrainSurface,
			terrainRayTracingChunk);
	}

	public static GpuDrawUpdate CreateMeshUpdate(
		GpuDrawKind drawKind,
		GpuDrawHandle instanceHandle,
		GpuDrawHandle meshHandle,
		GpuDrawHandle materialHandle,
		in Matrix4x4 previousWorld,
		in Matrix4x4 world,
		Vector4 boundsCenterRadius,
		Mesh mesh,
		TerrainChunkInstanceData terrainInstanceData = default,
		TerrainDrawSurface? terrainSurface = null,
		TerrainRayTracingChunkData terrainRayTracingChunk = default)
	{
		return new GpuDrawUpdate(
			GpuDrawUpdateType.UpdateMesh,
			drawKind,
			instanceHandle,
			meshHandle,
			materialHandle,
			previousWorld,
			world,
			boundsCenterRadius,
			mesh,
			null,
			terrainInstanceData,
			terrainSurface,
			terrainRayTracingChunk);
	}
}

internal enum GpuDrawUpdateType
{
	Add,
	Remove,
	UpdateTransform,
	UpdateMaterial,
	UpdateMesh
}
