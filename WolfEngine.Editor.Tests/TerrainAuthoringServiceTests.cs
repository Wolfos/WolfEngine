using System.Numerics;
using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.ECS;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class TerrainAuthoringServiceTests
{
	[TearDown]
	public void TearDown()
	{
		AssetDatabase.ClearInstanceRegistry();
	}

	[Test]
	public void CancelStroke_KeepsTerrainAssetHeightmapUnchanged()
	{
		using var registry = new TestAssetRegistry();
		var terrainAssetId = Guid.NewGuid();
		var terrainAsset = CreateTerrainAsset("terrain", 5, 5, 10);
		registry.Register(terrainAssetId, terrainAsset);
		var scene = CreateScene(terrainAssetId);
		var service = CreateService(out _, out _);

		Assert.That(service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.Heightmap,
				TerrainBrushOperation.RaiseLower,
				new TerrainBrushSettings(8.0f, 0.8f, 1.5f, 0, null))), Is.True);

		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));
		ref var terrain = ref scene.World.GetComponent<TerrainComponent>(GetTerrainEntity(scene));
		Assert.That(terrain.AuthoringPreviewHeightmaps, Is.Not.Null.And.ContainKey(TerrainTileCoordinate.Origin));
		service.CancelStroke();

		var centerPixel = (2 * 5) + 2;
		Assert.That(ReadR16(Origin(terrainAsset).Heightmap.MipLevels[0].Data, centerPixel), Is.EqualTo(10));
		Assert.That(terrain.AuthoringPreviewHeightmaps, Is.Null);
	}

	[Test]
	public void EndStroke_CommitsR16HeightmapAndMarksSceneDirty()
	{
		using var registry = new TestAssetRegistry();
		var terrainAssetId = Guid.NewGuid();
		var terrainAsset = CreateTerrainAsset("terrain", 5, 5, 10);
		registry.Register(terrainAssetId, terrainAsset);
		var scene = CreateScene(terrainAssetId);
		var service = CreateService(out var undoRedo, out var interactionState);

		service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.Heightmap,
				TerrainBrushOperation.RaiseLower,
				new TerrainBrushSettings(8.0f, 1.0f, 1.0f, 0, null)));
		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));

		Assert.That(service.EndStroke(), Is.True);

		var centerPixel = (2 * 5) + 2;
		Assert.That(ReadR16(Origin(terrainAsset).Heightmap.MipLevels[0].Data, centerPixel), Is.GreaterThan(10));
		Assert.That(interactionState.IsSceneDirty, Is.True);
		ref var terrain = ref scene.World.GetComponent<TerrainComponent>(GetTerrainEntity(scene));
		Assert.That(terrain.AuthoringPreviewHeightmaps, Is.Null, "The tile holds the stroke's heights once it ends.");
		undoRedo.Received(1).CommitCapture(Arg.Any<IEditorUndoRedoEntry>());
	}

	[Test]
	public void UndoRedo_HeightStrokeRestoresAndReappliesHeights()
	{
		using var registry = new TestAssetRegistry();
		var terrainAssetId = Guid.NewGuid();
		var terrainAsset = CreateTerrainAsset("terrain", 5, 5, 10);
		registry.Register(terrainAssetId, terrainAsset);
		var scene = CreateScene(terrainAssetId);
		var interactionState = new EditorInteractionState();
		var undoRedo = CreateUndoRedo(interactionState, new TerrainAssetPersistenceService(Substitute.For<IEditorProjectService>()));
		var service = new TerrainAuthoringService(
			undoRedo,
			interactionState,
			new TerrainAssetPersistenceService(Substitute.For<IEditorProjectService>()));

		service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.Heightmap,
				TerrainBrushOperation.RaiseLower,
				new TerrainBrushSettings(8.0f, 1.0f, 1.0f, 0, null)));
		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));
		service.EndStroke();

		var centerPixel = (2 * 5) + 2;
		var paintedHeight = ReadR16(Origin(terrainAsset).Heightmap.MipLevels[0].Data, centerPixel);
		Assert.That(paintedHeight, Is.GreaterThan(10));

		Assert.That(undoRedo.Undo(), Is.True);
		Assert.That(ReadR16(Origin(terrainAsset).Heightmap.MipLevels[0].Data, centerPixel), Is.EqualTo(10));

		Assert.That(undoRedo.Redo(), Is.True);
		Assert.That(ReadR16(Origin(terrainAsset).Heightmap.MipLevels[0].Data, centerPixel), Is.EqualTo(paintedHeight));
	}

	[Test]
	public void EndStroke_MarksHeightmapDirtyForTerrainRayTracingRuntime()
	{
		using var registry = new TestAssetRegistry();
		var terrainAssetId = Guid.NewGuid();
		var terrainAsset = CreateTerrainAsset("terrain", 5, 5, 10);
		registry.Register(terrainAssetId, terrainAsset);
		var scene = CreateScene(terrainAssetId);
		var terrainEntity = GetTerrainEntity(scene);
		var service = CreateService(out _, out _);

		service.BeginStroke(
			scene,
			terrainEntity,
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.Heightmap,
				TerrainBrushOperation.RaiseLower,
				new TerrainBrushSettings(8.0f, 1.0f, 1.0f, 0, null)));
		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));
		service.EndStroke();

		var runtime = TerrainRuntimeRegistry.GetOrCreateRuntime(scene.World, terrainEntity);
		ref var terrain = ref scene.World.GetComponent<TerrainComponent>(terrainEntity);
		Assert.That(runtime.EnsureBuilt(terrain), Is.True);
		Assert.That(runtime.RayTracingChunks, Has.Count.EqualTo(1));
		Assert.That(runtime.RayTracingChunks[0].GeometryRevision, Is.EqualTo(2));
	}

	[Test]
	public void CancelStroke_DoesNotMarkHeightmapDirtyForTerrainRayTracingRuntime()
	{
		using var registry = new TestAssetRegistry();
		var terrainAssetId = Guid.NewGuid();
		var terrainAsset = CreateTerrainAsset("terrain", 5, 5, 10);
		registry.Register(terrainAssetId, terrainAsset);
		var scene = CreateScene(terrainAssetId);
		var terrainEntity = GetTerrainEntity(scene);
		var service = CreateService(out _, out _);

		service.BeginStroke(
			scene,
			terrainEntity,
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.Heightmap,
				TerrainBrushOperation.RaiseLower,
				new TerrainBrushSettings(8.0f, 1.0f, 1.0f, 0, null)));
		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));
		service.CancelStroke();

		var runtime = TerrainRuntimeRegistry.GetOrCreateRuntime(scene.World, terrainEntity);
		ref var terrain = ref scene.World.GetComponent<TerrainComponent>(terrainEntity);
		Assert.That(runtime.EnsureBuilt(terrain), Is.True);
		Assert.That(runtime.RayTracingChunks, Has.Count.EqualTo(1));
		Assert.That(runtime.RayTracingChunks[0].GeometryRevision, Is.EqualTo(1));
	}

	[Test]
	public void EndStroke_PaintsRequestedLayerIntoIndexAndWeightMaps()
	{
		using var registry = new TestAssetRegistry();
		var terrainAssetId = Guid.NewGuid();
		var terrainAsset = CreateTerrainAsset("terrain", 5, 5, 0);
		registry.Register(terrainAssetId, terrainAsset);
		var scene = CreateScene(terrainAssetId);
		var service = CreateService(out _, out _);

		service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.LayerMaps,
				TerrainBrushOperation.PaintLayer,
				new TerrainBrushSettings(8.0f, 1.0f, 1.0f, 2, null)));
		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));
		service.EndStroke();

		var centerOffset = ((2 * 5) + 2) * 4;
		var paintedSlot = Array.IndexOf(Origin(terrainAsset).LayerIndexMap.MipLevels[0].Data, (byte)2, centerOffset, 4);
		Assert.That(paintedSlot, Is.GreaterThanOrEqualTo(centerOffset));
		Assert.That(Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[paintedSlot], Is.EqualTo(255));
		var weightSum =
			Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[centerOffset] +
			Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[centerOffset + 1] +
			Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[centerOffset + 2] +
			Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[centerOffset + 3];
		Assert.That(weightSum, Is.EqualTo(255));
		for (var i = 0; i < 4; i++)
		{
			if (centerOffset + i != paintedSlot)
			{
				Assert.That(Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[centerOffset + i], Is.EqualTo(0));
			}
		}

		Assert.That(Origin(terrainAsset).LayerWeightMap.MipLevels.Length, Is.GreaterThan(1));
	}

	[Test]
	public void EndStroke_PartialLayerPaintStealsWeightFromExistingLayers()
	{
		using var registry = new TestAssetRegistry();
		var terrainAssetId = Guid.NewGuid();
		var terrainAsset = CreateTerrainAsset("terrain", 5, 5, 0);
		registry.Register(terrainAssetId, terrainAsset);
		var scene = CreateScene(terrainAssetId);
		var service = CreateService(out _, out _);

		service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.LayerMaps,
				TerrainBrushOperation.PaintLayer,
				new TerrainBrushSettings(8.0f, 0.5f, 1.0f, 1, null)));
		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));
		service.EndStroke();

		var centerOffset = ((2 * 5) + 2) * 4;
		var paintedSlot = Array.IndexOf(Origin(terrainAsset).LayerIndexMap.MipLevels[0].Data, (byte)1, centerOffset, 4);
		Assert.That(paintedSlot, Is.GreaterThanOrEqualTo(centerOffset));
		Assert.That(Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[paintedSlot], Is.EqualTo(128));
		Assert.That(Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[centerOffset], Is.EqualTo(127));
	}

	[Test]
	public void AppendStamp_PaintsLayerDirectlyIntoTerrainAssetWithoutPreviewMaps()
	{
		using var registry = new TestAssetRegistry();
		var terrainAssetId = Guid.NewGuid();
		var terrainAsset = CreateTerrainAsset("terrain", 5, 5, 0);
		registry.Register(terrainAssetId, terrainAsset);
		var scene = CreateScene(terrainAssetId);
		var service = CreateService(out _, out _);

		service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.LayerMaps,
				TerrainBrushOperation.PaintLayer,
				new TerrainBrushSettings(8.0f, 1.0f, 1.0f, 1, null)));
		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));

		var centerOffset = ((2 * 5) + 2) * 4;
		var paintedSlot = Array.IndexOf(Origin(terrainAsset).LayerIndexMap.MipLevels[0].Data, (byte)1, centerOffset, 4);
		Assert.That(paintedSlot, Is.GreaterThanOrEqualTo(centerOffset));
		ref var terrain = ref scene.World.GetComponent<TerrainComponent>(GetTerrainEntity(scene));
		Assert.That(terrain.AuthoringPreviewHeightmaps, Is.Null);
	}

	[Test]
	public void CancelStroke_RestoresDirectLayerPaint()
	{
		using var registry = new TestAssetRegistry();
		var terrainAssetId = Guid.NewGuid();
		var terrainAsset = CreateTerrainAsset("terrain", 5, 5, 0);
		registry.Register(terrainAssetId, terrainAsset);
		var scene = CreateScene(terrainAssetId);
		var service = CreateService(out _, out _);

		service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.LayerMaps,
				TerrainBrushOperation.PaintLayer,
				new TerrainBrushSettings(8.0f, 1.0f, 1.0f, 1, null)));
		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));
		service.CancelStroke();

		var centerOffset = ((2 * 5) + 2) * 4;
		Assert.That(Array.IndexOf(Origin(terrainAsset).LayerIndexMap.MipLevels[0].Data, (byte)1, centerOffset, 4), Is.EqualTo(-1));
		Assert.That(Origin(terrainAsset).LayerIndexMap.MipLevels[0].Data[centerOffset], Is.EqualTo(0));
		Assert.That(Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[centerOffset], Is.EqualTo(255));
	}

	[Test]
	public void EndStroke_LeavesUnpaintedLayerPixelsOnLayerZero()
	{
		using var registry = new TestAssetRegistry();
		var terrainAssetId = Guid.NewGuid();
		var terrainAsset = CreateTerrainAsset("terrain", 5, 5, 0);
		registry.Register(terrainAssetId, terrainAsset);
		var scene = CreateScene(terrainAssetId);
		var service = CreateService(out _, out _);

		service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.LayerMaps,
				TerrainBrushOperation.PaintLayer,
				new TerrainBrushSettings(8.0f, 1.0f, 1.0f, 1, null)));
		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));
		service.EndStroke();

		var cornerOffset = 0;
		Assert.That(Origin(terrainAsset).LayerIndexMap.MipLevels[0].Data[cornerOffset], Is.EqualTo(0));
		Assert.That(Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[cornerOffset], Is.EqualTo(255));
		Assert.That(Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[cornerOffset + 1], Is.EqualTo(0));
	}

	[Test]
	public void EndStroke_ClampsPaintLayerToActiveLayerSet()
	{
		using var registry = new TestAssetRegistry();
		var terrainAssetId = Guid.NewGuid();
		var layerSetId = Guid.NewGuid();
		var terrainAsset = CreateTerrainAsset("terrain", 5, 5, 0);
		registry.Register(terrainAssetId, terrainAsset);
		registry.Register(layerSetId, new TerrainLayerSet { ActiveLayerCount = 2 });
		var scene = CreateScene(terrainAssetId, layerSetId);
		var service = CreateService(out _, out _);

		service.BeginStroke(
			scene,
			GetTerrainEntity(scene),
			new TerrainBrushStrokeRequest(
				TerrainAuthoringSurfaceTarget.LayerMaps,
				TerrainBrushOperation.PaintLayer,
				new TerrainBrushSettings(8.0f, 1.0f, 1.0f, 3, null)));
		service.AppendStamp(Vector3.Zero, 1.0f, new TerrainBrushModifierState(false));
		service.EndStroke();

		var centerOffset = ((2 * 5) + 2) * 4;
		var clampedSlot = Array.IndexOf(Origin(terrainAsset).LayerIndexMap.MipLevels[0].Data, (byte)2, centerOffset, 4);
		Assert.That(clampedSlot, Is.GreaterThanOrEqualTo(centerOffset));
		Assert.That(Origin(terrainAsset).LayerWeightMap.MipLevels[0].Data[clampedSlot], Is.GreaterThan(0));
		Assert.That(Array.IndexOf(Origin(terrainAsset).LayerIndexMap.MipLevels[0].Data, (byte)3, centerOffset, 4), Is.EqualTo(-1));
	}

	private static ITerrainAuthoringService CreateService(
		out IEditorUndoRedoService undoRedo,
		out IEditorInteractionState interactionState)
	{
		undoRedo = Substitute.For<IEditorUndoRedoService>();
		interactionState = new EditorInteractionState();
		return new TerrainAuthoringService(
			undoRedo,
			interactionState,
			new TestTerrainAssetPersistenceService());
	}

	internal static EditorUndoRedoService CreateUndoRedo(IEditorInteractionState interactionState, ITerrainAssetPersistenceService persistence)
	{
		return new EditorUndoRedoService(
			Substitute.For<IEditorSceneWorkspace>(),
			interactionState,
			Substitute.For<IEditorSceneSnapshotService>(),
			Substitute.For<IEditorAssetSnapshotService>(),
			persistence,
			Substitute.For<IEditorPlaySession>());
	}

	internal static EditorScene CreateScene(Guid terrainAssetId, Guid layerSetId = default)
	{
		var world = new World(WorldTag.Authoring);
		var terrainEntity = world.CreateEntity("Terrain");
		world.AddTransform(terrainEntity, Matrix4x4.Identity);
		world.AddComponent(terrainEntity, new TerrainComponent
		{
			TerrainAsset = new AssetRef<TerrainAsset> { NodeId = terrainAssetId },
			LayerSetAsset = new AssetRef<TerrainLayerSet> { NodeId = layerSetId },
			WorldSizeMeters = new Vector2(64.0f, 64.0f),
			HeightScaleMeters = 8.0f,
			ChunkSizeMeters = 64.0f,
			LodCount = 2,
			Lod0ResolutionInQuads = 4,
			LodDistancesMeters = [120.0f]
		});
		return new EditorScene { World = world };
	}

	internal static Entity GetTerrainEntity(EditorScene scene)
	{
		var entities = new List<Entity>();
		scene.World.GetAllEntities(entities);
		return entities[0];
	}

	private static TerrainAsset CreateTerrainAsset(string name, int width, int height, ushort heightValue)
	{
		var heightData = new byte[width * height * 2];
		for (var i = 0; i < width * height; i++)
		{
			WriteR16(heightData, i, heightValue);
		}

		var indices = new byte[width * height * 4];
		var weights = new byte[width * height * 4];
		for (var i = 0; i < width * height; i++)
		{
			weights[i * 4] = 255;
		}

		var layerMips = TerrainLayerMapUtility.GenerateLayerMipChain(
			new TextureMipData(width, height, indices),
			new TextureMipData(width, height, weights));

		return TerrainAsset.CreateSingleTile(
			name,
			new Texture($"{name}:height", width, height, false, TextureFormat.R16Unorm, [new TextureMipData(width, height, heightData)]),
			new Texture($"{name}:indices", width, height, false, TextureFormat.Rgba8Uint, layerMips.Indices),
			new Texture($"{name}:weights", width, height, false, TextureFormat.Rgba8Unorm, layerMips.Weights));
	}

	private static TerrainTile Origin(TerrainAsset terrainAsset) => terrainAsset.GetTile(TerrainTileCoordinate.Origin);

	internal static ushort ReadR16(byte[] data, int pixelIndex)
	{
		var offset = pixelIndex * 2;
		return (ushort)(data[offset] | (data[offset + 1] << 8));
	}

	private static void WriteR16(byte[] data, int pixelIndex, ushort value)
	{
		var offset = pixelIndex * 2;
		data[offset] = (byte)(value & 0xff);
		data[offset + 1] = (byte)(value >> 8);
	}

	private sealed class TestTerrainAssetPersistenceService : ITerrainAssetPersistenceService
	{
		public readonly Dictionary<Guid, TerrainTileSnapshot> States = new();

		public void RecordPendingTerrainTileStates(IReadOnlyList<TerrainTileSnapshot> snapshots)
		{
			for (var i = 0; i < snapshots.Count; i++)
			{
				States[snapshots[i].AssetId] = snapshots[i];
			}
		}

		public void ApplyTerrainTileStates(IReadOnlyList<TerrainTileSnapshot> snapshots)
		{
			for (var i = 0; i < snapshots.Count; i++)
			{
				var snapshot = snapshots[i];
				var terrainAsset = AssetDatabase.GetInstance<TerrainAsset>(snapshot.AssetId);
				terrainAsset?.ApplyTileSnapshots([snapshot]);
				States[snapshot.AssetId] = snapshot;
			}
		}

		public void RecordPendingTerrainHeader(Guid assetId)
		{
		}

		public void SaveDirtyTerrainAssets()
		{
		}
	}

	internal sealed class TestAssetRegistry : IAssetInstanceRegistry, IDisposable
	{
		private readonly Dictionary<Guid, object> _instances = new();

		public TestAssetRegistry()
		{
			AssetDatabase.SetInstanceRegistry(this);
		}

		public void Register(Guid assetId, object instance)
		{
			_instances[assetId] = instance;
		}

		public object? GetInstance(Guid assetId, Type expectedType)
		{
			return _instances.TryGetValue(assetId, out var instance) && expectedType.IsInstanceOfType(instance)
				? instance
				: null;
		}

		public void RefreshProject(string projectRootPath, AssetDatabase database)
		{
		}

		public void InvalidateAssets(IEnumerable<Guid> assetIds)
		{
		}

		public void Clear()
		{
			_instances.Clear();
		}

		public void ClearCachedInstances()
		{
		}

		public void Dispose()
		{
			AssetDatabase.ClearInstanceRegistry();
		}
	}
}
