using WolfEngine.Animation;
using System.Collections.Concurrent;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Rendering.UI;
using WolfEngine.Mathematics;
using ImGuiNET;
using WolfEngine.Audio;
using WolfEngine.Dialogue;

namespace WolfEngine.Runtime;

internal sealed class RuntimeNullUi : IUiFrameProvider, IImGuiInputSink
{
	public void DisableAutomaticIniPersistence() { }
	public bool TryConsumeLatest(out UiFrameData frame)
	{
		frame = UiFrameData.Empty;
		return false;
	}

	public void NewFrame(float deltaTime, Int2 windowSize, Int2 framebufferSize)
	{
	}

	public void RunGui(Action draw)
	{
	}

	public void SetKey(ImGuiKey key, bool down)
	{
	}

	public void AddChar(char c)
	{
	}

	public void SetMousePosition(System.Numerics.Vector2 position)
	{
	}

	public void SetMouseButton(int button, bool down)
	{
	}

	public void AddMouseScroll(System.Numerics.Vector2 scroll, System.Numerics.Vector2? preciseDelta = null)
	{
	}

	public void AddMouseMagnification(float delta)
	{
	}
}

public interface IRuntimeAssetStore
{
	object? Load(Guid id, Type expectedType);
	T? Load<T>(Guid id) where T : class;
}

internal sealed class RuntimeAssetStore : IRuntimeAssetStore, IAssetInstanceRegistry
{
	private readonly WolfPackCatalog _catalog;
	private readonly ITextureFactory _textures;
	private readonly IMaterialFactory _materials;
	private readonly IMaterialTypeRegistry _materialTypes;
	private readonly RuntimeAssetCache _cache = new();
	// Kept so each lookup does not turn the method into a new delegate; renderers look assets up every frame.
	private readonly Func<RuntimeAssetKey, object?> _loadUncached;
	private readonly ConcurrentDictionary<string, WeakReference<Mesh>> _meshesByContentHash = new(StringComparer.Ordinal);

	public RuntimeAssetStore(WolfPackCatalog catalog, ITextureFactory textures, IMaterialFactory materials, IMaterialTypeRegistry materialTypes)
	{
		_catalog = catalog;
		_textures = textures;
		_materials = materials;
		_materialTypes = materialTypes;
		_loadUncached = LoadUncached;
	}

	public T? Load<T>(Guid id) where T : class => Load(id, typeof(T)) as T;

	/// <summary>Loads an asset, or returns it if it is loaded. Any thread may call this.</summary>
	public object? Load(Guid id, Type expectedType)
	{
		if (id == Guid.Empty)
		{
			return null;
		}

		return _cache.GetOrLoad(new RuntimeAssetKey(id, expectedType), _loadUncached);
	}

	/// <summary>
	/// Loads the meshes, materials and textures a cooked cell uses, so that none is left to load when its entities are
	/// created. They stay loaded until the result is disposed; after that, those nothing uses are unloaded.
	/// </summary>
	public IDisposable LoadCellAssets(Guid cellId)
	{
		var keys = CollectCellAssets(cellId);
		_cache.Hold(keys);
		try
		{
			for (var i = 0; i < keys.Count; i++)
			{
				Load(keys[i].Id, keys[i].Type);
			}
		}
		catch
		{
			_cache.Release(keys);
			throw;
		}

		return new CellAssets(_cache, keys);
	}

	// Only what the cell's entities refer to themselves, and what that is made of. A data asset can lead anywhere, such
	// as to every item of the game, and loads what it needs itself.
	private List<RuntimeAssetKey> CollectCellAssets(Guid cellId)
	{
		var keys = new List<RuntimeAssetKey>();
		var seen = new HashSet<Guid>();
		var pending = new Stack<Guid>(_catalog.GetEntry(cellId).Dependencies);
		while (pending.TryPop(out var id))
		{
			if (seen.Add(id) == false)
			{
				continue;
			}

			var entry = _catalog.GetEntry(id);
			var type = entry.Kind switch
			{
				nameof(AssetType.Mesh) => typeof(Mesh),
				nameof(AssetType.Material) => typeof(Material),
				nameof(AssetType.Texture2D) => typeof(Texture),
				_ => null
			};
			if (type is null)
			{
				continue;
			}

			keys.Add(new RuntimeAssetKey(id, type));
			foreach (var dependency in entry.Dependencies)
			{
				pending.Push(dependency);
			}
		}

		return keys;
	}

	private object? LoadUncached(RuntimeAssetKey key)
	{
		var (id, expectedType) = key;
		var entry = _catalog.GetEntry(id);
		if (entry.Kind == nameof(AssetType.Scene) && expectedType == typeof(global::WolfEngine.Gameplay.SceneAsset))
			return new global::WolfEngine.Gameplay.SceneAsset();
		if (entry.Kind == nameof(AssetType.AudioClip) && expectedType == typeof(AudioClip))
			return new AudioClip(id);
		// Legacy mesh GUIDs can refer to the same imported geometry. Cooked entries carry a
		// content hash, so their immutable geometry can share the same GPU resource identity too.
		if (entry.Kind == nameof(AssetType.Mesh) && expectedType == typeof(Mesh) &&
		    _meshesByContentHash.TryGetValue(entry.Sha256, out var loadedMesh) &&
		    loadedMesh.TryGetTarget(out var sharedMesh))
		{
			return sharedMesh;
		}
		var bytes = _catalog.Read(id);
		using var stream = new MemoryStream(bytes, false);
		var value = entry.Kind switch
		{
			nameof(AssetType.Texture2D) when expectedType == typeof(Texture) => CreateTexture(id, stream),
			nameof(AssetType.YarnProject) when expectedType == typeof(YarnProject) =>
				YarnProjectArtifact.Read(stream, id.ToString("D")),
			nameof(AssetType.ColorLookupTable) when expectedType == typeof(ColorLookupTable) =>
				ColorLookupTable.Create($"lut:{id:D}", ColorLookupTableArtifactSerializer.Read(stream), _textures),
			nameof(AssetType.ComputeShader) when expectedType == typeof(global::WolfEngine.Rendering.ComputeShader) =>
				new global::WolfEngine.Rendering.ComputeShader(id.ToString("D"),
					global::WolfEngine.Rendering.Shaders.ComputeShaderArtifactSerializer.Read(stream)),
			nameof(AssetType.Mesh) when expectedType == typeof(Mesh) => CreateMesh(id, stream),
			nameof(AssetType.Terrain) when expectedType == typeof(TerrainAsset) =>
				TerrainCookedSerializer.Read(stream, id.ToString("D")),
			nameof(AssetType.Material) when expectedType == typeof(Material) =>
				CreateMaterial(JsonSerializer.Deserialize(bytes, EngineJsonContext.Default.MaterialAsset)!),
			nameof(AssetType.Skeleton) when expectedType == typeof(Skeleton) => SkeletonSerializer.Read(stream).ToSkeleton(),
            nameof(AssetType.AnimationClip) when expectedType == typeof(AnimationClip) => AnimationClipSerializer.Read(stream).ToClip(),
            nameof(AssetType.AnimationGraph) when expectedType == typeof(AnimationGraph) => JsonSerializer.Deserialize(bytes, EngineJsonContext.Default.AnimationGraph),
            nameof(AssetType.AnimationSet) when expectedType == typeof(AnimationSet) => JsonSerializer.Deserialize(bytes, EngineJsonContext.Default.AnimationSet),
            nameof(AssetType.BoneMask) when expectedType == typeof(BoneMask) => JsonSerializer.Deserialize(bytes, EngineJsonContext.Default.BoneMask),
            nameof(AssetType.DataAsset) => CreateDataAsset(bytes, expectedType),
			nameof(AssetType.Prefab) when expectedType == typeof(Prefab) => CreatePrefab(id, bytes),
			_ => throw new InvalidOperationException(
				$"Cooked entry '{id}' of kind '{entry.Kind}' cannot resolve '{expectedType.FullName}'.")
		};
		if (value is not null && !expectedType.IsInstanceOfType(value))
			throw new InvalidOperationException($"Cooked asset '{id}' resolved to the wrong runtime type.");

		if (value is Mesh mesh)
		{
			_meshesByContentHash[entry.Sha256] = new WeakReference<Mesh>(mesh);
		}

		return value;
	}

	/// <summary>
	/// Cooked packs are immutable, so the CPU copy of a texture's mips can go once it is on the GPU and be read
	/// from the pack again if anything asks for it.
	/// </summary>
	private Texture CreateTexture(Guid id, Stream stream)
	{
		var texture = TextureArtifactSerializer.Read(stream, id.ToString("D"));
		texture.MipDataSource = () => ReadTexture(id).MipLevels;

		return _textures.GetTexture(texture);
	}

	private Texture ReadTexture(Guid id)
	{
		using var stream = new MemoryStream(_catalog.Read(id), false);

		return TextureArtifactSerializer.Read(stream, id.ToString("D"));
	}

	/// <summary>
	/// As for textures: the geometry can go once it is on the GPU and be rebuilt from the pack, for a mesh collider
	/// for example.
	/// </summary>
	private Mesh CreateMesh(Guid id, Stream stream)
	{
		var meshFile = ImportedMeshSerializer.Read(stream);
		var mesh = CreateMesh(meshFile);
		mesh.CpuGeometrySource = () => ReadMesh(id);

		if (meshFile.LodLevelNodeIds.Length > 0)
		{
			var levels = new Mesh[meshFile.LodLevelNodeIds.Length];
			for (var i = 0; i < levels.Length; i++)
			{
				var levelNodeId = meshFile.LodLevelNodeIds[i];
				levels[i] = Load<Mesh>(levelNodeId)
				            ?? throw new InvalidOperationException(
					            $"Mesh '{id}' is missing its level of detail {i + 1} ('{levelNodeId}').");
			}

			mesh.SetLodLevels(levels);
			if (meshFile.LodScreenSizes.Length > 0)
			{
				mesh.SetLodScreenSizes(Mesh.FitLodScreenSizes(meshFile.LodScreenSizes, levels.Length));
			}
		}

		return mesh;
	}

	private Mesh ReadMesh(Guid id)
	{
		using var stream = new MemoryStream(_catalog.Read(id), false);

		return CreateMesh(ImportedMeshSerializer.Read(stream));
	}

	private static Mesh CreateMesh(ImportedMeshAssetFile mesh) => new(mesh.Vertices, mesh.Indices, mesh.Normals, mesh.UVs, mesh.Tangents,
        mesh.BoneIndices.Length > 0 ? mesh.BoneIndices : null, mesh.BoneWeights.Length > 0 ? mesh.BoneWeights : null,
        mesh.ShadowOpaqueIndices, mesh.ShadowAlphaTestIndices);

	// Cooked prefabs store every entity's full component data (nested prefab instances included, as of the
	// prefab's last save), as cooked scene cells do. The build already failed on any component it could not
	// resolve, so a spawned unit cannot silently miss a gameplay component.
	private static Prefab CreatePrefab(Guid id, byte[] bytes) => Prefab.LoadCooked(id, bytes);

	private static object CreateDataAsset(byte[] bytes, Type expectedType) => CookedDataAsset.Read(bytes, expectedType);

	private Material CreateMaterial(MaterialAsset asset)
	{
		var descriptor = _materialTypes.GetDescriptor(asset.MaterialType);
		var properties = asset.GetActiveProperties();
		Texture? Resolve(AssetRef<Texture> reference) => reference.IsValid ? Load<Texture>(reference.NodeId) : null;
		return _materials.GetMaterial(
			descriptor.ShaderPath,
			properties.BaseColor,
			properties.MetallicFactor,
			properties.RoughnessFactor,
			properties.NormalScale,
			properties.EmissiveFactor,
			properties.EmissiveIntensity,
			Resolve(properties.Textures.Albedo),
			Resolve(properties.Textures.Orm),
			Resolve(properties.Textures.Normal),
			Resolve(properties.Textures.Emissive),
			descriptor.RuntimeAlphaMode,
			asset.AlphaCutoff,
			uvOffsetScale: properties.UvOffsetScale,
			doubleSided: asset.RendersDoubleSided(),
			foliage: asset.GetFoliageShading(),
			wind: asset.Wind,
			water: asset.GetWaterShading(),
			tracedReflections: asset.UsesTracedReflections(),
			impostor: asset.GetImpostorShading(),
			clearCoat: asset.GetClearCoatShading(),
			glints: asset.GetGlintShading());
	}

	public object? GetInstance(Guid assetId, Type expectedType) => Load(assetId, expectedType);

	/// <summary>Diagnostic: the CPU-side data the loaded meshes and textures keep, by asset kind.</summary>
	public string DescribeCpuMemory()
	{
		long meshBytes = 0;
		var meshCount = 0;
		var releasedMeshCount = 0;
		long textureBytes = 0;
		var textureCount = 0;
		var releasedTextureCount = 0;
		var (values, unheldCount) = _cache.GetLoaded();
		foreach (var value in values)
		{
			if (value is Mesh { HasCpuGeometry: false })
			{
				releasedMeshCount++;
			}
			else if (value is Texture { HasCpuMipData: false })
			{
				releasedTextureCount++;
			}
			else if (value is Mesh mesh)
			{
				meshCount++;
				meshBytes += (long)mesh.Vertices.Length * 16 + (long)mesh.Normals.Length * 12 + (long)mesh.UVs.Length * 8 +
				             (long)mesh.Tangents.Length * 16 +
				             ((long)mesh.Indices.Length + mesh.ShadowOpaqueIndices.Length + mesh.ShadowAlphaTestIndices.Length) * 4;
			}
			else if (value is Texture texture)
			{
				textureCount++;
				foreach (var mip in texture.MipLevels ?? [])
				{
					textureBytes += mip.Data?.Length ?? 0;
				}
			}
		}

		return $"Asset CPU data: {meshCount} meshes keep {meshBytes / (1024.0 * 1024.0):F1} MB of arrays " +
		       $"({releasedMeshCount} released after upload), {textureCount} textures keep " +
		       $"{textureBytes / (1024.0 * 1024.0):F1} MB of mip data ({releasedTextureCount} released after upload). {values.Length} assets are loaded, " +
		       $"{unheldCount} of them only until the game drops them.";
	}

	public void RefreshProject(string projectRootPath, AssetDatabase database) => throw new NotSupportedException("Runtime assets are immutable cooked packs.");

	public void InvalidateAssets(IEnumerable<Guid> assetIds) => throw new NotSupportedException("Runtime assets are immutable cooked packs.");

	public void ClearCachedInstances()
	{
		_cache.Clear();
		_meshesByContentHash.Clear();
	}

	public void Clear() => ClearCachedInstances();

	private sealed class CellAssets(RuntimeAssetCache cache, List<RuntimeAssetKey> keys) : IDisposable
	{
		private List<RuntimeAssetKey>? _keys = keys;

		public void Dispose()
		{
			if (Interlocked.Exchange(ref _keys, null) is { } held)
			{
				cache.Release(held);
			}
		}
	}
}

public interface IRuntimeSceneLoader
{
	World Load(Guid sceneId);
}

internal sealed class RuntimeSceneLoader : IRuntimeSceneLoader
{
	private readonly WolfPackCatalog _catalog;
	private readonly global::WolfEngine.Gameplay.CellStreamingService? _streaming;
	private readonly RuntimeAssetStore? _assets;

	/// <param name="streaming">Streams the scenes that ask for it. Without it, every cell loads with its scene.</param>
	/// <param name="assets">Loads the assets of streamed cells ahead of use. Without it, they load on first use.</param>
	public RuntimeSceneLoader(
		WolfPackCatalog catalog,
		global::WolfEngine.Gameplay.CellStreamingService? streaming = null,
		RuntimeAssetStore? assets = null)
	{
		_catalog = catalog;
		_streaming = streaming;
		_assets = assets;
	}

	public World Load(Guid sceneId)
	{
		if (_catalog.GetEntry(sceneId).Kind != nameof(AssetType.Scene))
			throw new InvalidDataException($"Asset '{sceneId}' is not a scene.");
		var scene = JsonSerializer.Deserialize(_catalog.Read(sceneId), EngineJsonContext.Default.SceneManifestDocument)
			?? throw new InvalidDataException("Cooked scene manifest is invalid.");
		if (scene.Version != SceneManifestDocument.CurrentVersion)
			throw new InvalidDataException($"Unsupported scene version {scene.Version}.");

		var streams = _streaming is not null && scene.CanStreamCells;
		var spatialCells = scene.SpatialCells.Where(cell => cell.CellId != Guid.Empty).ToList();
		var cellIds = new[] { scene.GlobalCellId }
			.Concat(streams ? [] : spatialCells.Select(cell => cell.CellId))
			.Where(id => id != Guid.Empty);
		var cells = new List<CookedSceneCell>();
		foreach (var id in cellIds)
			cells.Add(CookedSceneCell.Read(_catalog.Read(id), id));

		var world = new World(WorldTag.Game)
		{
			SceneId = sceneId
		};
		var globalEntities = CookedSceneCell.Instantiate(world, cells, sceneId);
		if (streams)
		{
			var streamer = new global::WolfEngine.Gameplay.CellStreamer(
				world,
				sceneId,
				spatialCells.Select(cell => new global::WolfEngine.Gameplay.StreamingCell(cell.X, cell.Y, cell.CellId)).ToList(),
				scene.SpatialCellSizeMeters,
				scene.CellStreamingRadius,
				new global::WolfEngine.Gameplay.CookedCellSource(
					_catalog.Read,
					globalEntities,
					_assets is null ? null : _assets.LoadCellAssets));
			_streaming!.Attach(world, streamer);
		}

		return world;
	}
}
