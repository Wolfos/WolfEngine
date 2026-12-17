using System.Numerics;
using System.Text.Json;

namespace WolfEngine.Editor.UnityImport;

/// <summary>
/// The scene a Unity project exported with the WolfEngine exporter (WolfEngine.UnityExporter): <c>scene.json</c> and the
/// raw terrain maps beside it. Everything is in Unity's space and refers to Unity assets by their path in the Unity
/// project. Both engines are left-handed with +Y up and +Z forward, in metres, so positions, rotations and scales carry
/// over unchanged.
/// </summary>
public sealed class UnitySceneExport
{
	/// <summary>
	/// The newest format this editor reads. Format 2 adds node ids, the whole hierarchy (<see cref="SceneObjects"/> and
	/// <see cref="UnityPrefabInstanceExport.Nodes"/>), game components, colliders, local lights and fog volumes.
	/// </summary>
	public const int SupportedFormatVersion = 2;

	/// <summary>The oldest format this editor still reads.</summary>
	public const int OldestSupportedFormatVersion = 1;
	public const string SceneFileName = "scene.json";

	private static readonly JsonSerializerOptions SerializerOptions = new()
	{
		PropertyNameCaseInsensitive = true
	};

	public int FormatVersion { get; set; }
	public string UnityVersion { get; set; } = string.Empty;
	public string ScenePath { get; set; } = string.Empty;

	/// <summary>
	/// Scenes exported together with this one, such as an open world's streamed chunks: their prefab instances and scene
	/// objects at the root name them in <see cref="UnityPrefabInstanceExport.Scene"/> and
	/// <see cref="UnitySceneObjectExport.Scene"/>. Only their hierarchy is exported, not their terrains, directional
	/// lights, cameras or water.
	/// </summary>
	public List<UnityAdditionalSceneExport> AdditionalScenes { get; set; } = [];
	public List<UnityTerrainExport> Terrains { get; set; } = [];
	public List<UnityPrefabInstanceExport> PrefabInstances { get; set; } = [];

	/// <summary>Every GameObject not from a prefab instance's prefab, including those added under an instance. Format 2.</summary>
	public List<UnitySceneObjectExport> SceneObjects { get; set; } = [];
	public UnityPhysicsLayersExport? Physics { get; set; }
	public UnitySceneSkipExport? Skipped { get; set; }
	public List<UnityWaterSurfaceExport> WaterSurfaces { get; set; } = [];

	/// <summary>The scene's Crest ocean and water splines; null in an export written before Crest was exported.</summary>
	public UnityCrestWaterExport? CrestWater { get; set; }
	public List<UnityLightExport> Lights { get; set; } = [];
	public List<UnityCameraExport> Cameras { get; set; } = [];
	public List<UnityPrefabExport> Prefabs { get; set; } = [];
	public List<UnityMaterialExport> Materials { get; set; } = [];
	public List<UnityMeshExport> Meshes { get; set; } = [];

	/// <summary>The export folder, which the terrain map files are read from.</summary>
	public string FolderPath { get; private set; } = string.Empty;

	public static UnitySceneExport Load(string folderPath)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

		var scenePath = Path.Combine(folderPath, SceneFileName);
		if (File.Exists(scenePath) == false)
		{
			throw new FileNotFoundException($"'{folderPath}' is not a Unity export: it has no {SceneFileName}.", scenePath);
		}

		var export = JsonSerializer.Deserialize<UnitySceneExport>(File.ReadAllText(scenePath), SerializerOptions)
			?? throw new InvalidDataException($"'{scenePath}' is empty.");
		if (export.FormatVersion < OldestSupportedFormatVersion || export.FormatVersion > SupportedFormatVersion)
		{
			throw new InvalidDataException(
				$"'{scenePath}' has export format {export.FormatVersion}; this editor reads formats {OldestSupportedFormatVersion} to {SupportedFormatVersion}.");
		}

		export.FolderPath = Path.GetFullPath(folderPath);

		return export;
	}

	/// <summary>Reads a terrain's heights: <see cref="UnityTerrainExport.HeightmapResolution"/> squared 16-bit values.</summary>
	public byte[] ReadHeights(UnityTerrainExport terrain)
	{
		var bytes = File.ReadAllBytes(Path.Combine(FolderPath, terrain.HeightsFile));
		var expected = terrain.HeightmapResolution * terrain.HeightmapResolution * 2;
		if (bytes.Length != expected)
		{
			throw new InvalidDataException($"'{terrain.HeightsFile}' holds {bytes.Length} bytes; a {terrain.HeightmapResolution}² heightmap needs {expected}.");
		}

		return bytes;
	}

	/// <summary>Reads a terrain's layer weights: one plane of alphamap resolution squared bytes per layer.</summary>
	public byte[] ReadAlphamaps(UnityTerrainExport terrain)
	{
		var bytes = File.ReadAllBytes(Path.Combine(FolderPath, terrain.AlphamapFile));
		var expected = terrain.AlphamapResolution * terrain.AlphamapResolution * terrain.Layers.Count;
		if (bytes.Length != expected)
		{
			throw new InvalidDataException(
				$"'{terrain.AlphamapFile}' holds {bytes.Length} bytes; {terrain.Layers.Count} layers at {terrain.AlphamapResolution}² need {expected}.");
		}

		return bytes;
	}

	/// <summary>
	/// Reads a terrain's holes: <see cref="UnityTerrainExport.HolesResolution"/> squared bytes, 1 for a hole cell, rows
	/// along Z. Null for a terrain without holes, and for an export written before holes were exported.
	/// </summary>
	public byte[]? ReadHoles(UnityTerrainExport terrain)
	{
		if (string.IsNullOrEmpty(terrain.HolesFile))
		{
			return null;
		}

		var bytes = File.ReadAllBytes(Path.Combine(FolderPath, terrain.HolesFile));
		var expected = terrain.HolesResolution * terrain.HolesResolution;
		if (bytes.Length != expected)
		{
			throw new InvalidDataException($"'{terrain.HolesFile}' holds {bytes.Length} bytes; {terrain.HolesResolution}² hole cells need {expected}.");
		}

		return bytes;
	}

	/// <summary>
	/// Reads a terrain's detail maps: one plane per detail prototype of detail resolution squared 16-bit values, rows
	/// along Z. Empty for an export written before detail was exported.
	/// </summary>
	public ushort[] ReadDetails(UnityTerrainExport terrain)
	{
		if (string.IsNullOrEmpty(terrain.DetailsFile) || terrain.DetailPrototypes.Count == 0)
		{
			return [];
		}

		var bytes = File.ReadAllBytes(Path.Combine(FolderPath, terrain.DetailsFile));
		var expected = terrain.DetailResolution * terrain.DetailResolution * terrain.DetailPrototypes.Count * 2;
		if (bytes.Length != expected)
		{
			throw new InvalidDataException(
				$"'{terrain.DetailsFile}' holds {bytes.Length} bytes; {terrain.DetailPrototypes.Count} detail maps at {terrain.DetailResolution}² need {expected}.");
		}

		var values = new ushort[bytes.Length / 2];
		for (var i = 0; i < values.Length; i++)
		{
			values[i] = System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2, 2));
		}

		return values;
	}
}

public sealed class UnityTerrainExport
{
	public string Name { get; set; } = string.Empty;
	public string? TerrainDataPath { get; set; }
	public float[] Position { get; set; } = [0.0f, 0.0f, 0.0f];

	/// <summary>Width, height range and length, in metres. The terrain spans from its position along +X and +Z.</summary>
	public float[] Size { get; set; } = [0.0f, 0.0f, 0.0f];
	public int HeightmapResolution { get; set; }
	public string HeightsFile { get; set; } = string.Empty;
	public int AlphamapResolution { get; set; }
	public string AlphamapFile { get; set; } = string.Empty;

	/// <summary>Hole cells along each side: one fewer than the heightmap resolution.</summary>
	public int HolesResolution { get; set; }

	/// <summary>The holes file, written only for a terrain with holes; see <see cref="UnitySceneExport.ReadHoles"/>.</summary>
	public string? HolesFile { get; set; }
	public List<UnityTerrainLayerExport> Layers { get; set; } = [];
	public List<UnityTreePrototypeExport> TreePrototypes { get; set; } = [];
	public List<UnityTreeExport> Trees { get; set; } = [];

	/// <summary>Cells along each side of the detail maps.</summary>
	public int DetailResolution { get; set; }

	/// <summary>
	/// <c>InstanceCountMode</c>, where a detail map value is a plant count per cell, or <c>CoverageMode</c>, where it is
	/// coverage from 0 to 255 scaled by each prototype's density.
	/// </summary>
	public string? DetailScatterMode { get; set; }
	public string? DetailsFile { get; set; }

	/// <summary>How far from the camera Unity draws detail, in metres.</summary>
	public float DetailObjectDistance { get; set; } = 80.0f;

	/// <summary>The terrain's detail density setting, 0 to 1, for prototypes that use density scaling.</summary>
	public float DetailObjectDensity { get; set; } = 1.0f;
	public List<UnityDetailPrototypeExport> DetailPrototypes { get; set; } = [];

	public Vector3 GetPosition() => UnitySpace.ToVector3(Position);

	public Vector3 GetSize() => UnitySpace.ToVector3(Size);
}

public sealed class UnityTerrainLayerExport
{
	public string Name { get; set; } = string.Empty;

	/// <summary>The Unity terrain layer asset's path, which identifies the layer across terrains.</summary>
	public string? Asset { get; set; }
	public bool Missing { get; set; }
	public string? DiffuseTexture { get; set; }
	public string? NormalTexture { get; set; }
	public string? MaskTexture { get; set; }
	public float[] TileSize { get; set; } = [1.0f, 1.0f];
	public float NormalScale { get; set; } = 1.0f;

	/// <summary>Multiplies the diffuse texture, per channel, after <see cref="DiffuseRemapMin"/> is added.</summary>
	public float[] DiffuseRemapMax { get; set; } = [1.0f, 1.0f, 1.0f, 1.0f];
	public float[] DiffuseRemapMin { get; set; } = [0.0f, 0.0f, 0.0f, 0.0f];

	/// <summary>Remaps the mask texture's channels (metallic, occlusion, height, smoothness) into this range.</summary>
	public float[] MaskMapRemapMin { get; set; } = [0.0f, 0.0f, 0.0f, 0.0f];
	public float[] MaskMapRemapMax { get; set; } = [1.0f, 1.0f, 1.0f, 1.0f];
}

public sealed class UnityTreePrototypeExport
{
	public string? Prefab { get; set; }
}

/// <summary>A Unity detail prototype: a mesh prefab, or a texture drawn as grass billboards.</summary>
public sealed class UnityDetailPrototypeExport
{
	public bool UsePrototypeMesh { get; set; }
	public string? Prefab { get; set; }
	public string? Texture { get; set; }
	public string? RenderMode { get; set; }
	public float MinWidth { get; set; } = 1.0f;
	public float MaxWidth { get; set; } = 1.0f;
	public float MinHeight { get; set; } = 1.0f;
	public float MaxHeight { get; set; } = 1.0f;
	public float NoiseSpread { get; set; }

	/// <summary>Density relative to the prototype's size, for coverage mode only.</summary>
	public float Density { get; set; } = 1.0f;
	public float AlignToGround { get; set; }
	public float PositionJitter { get; set; } = 1.0f;
	public bool UseDensityScaling { get; set; } = true;
}

public sealed class UnityTreeExport
{
	public int Prototype { get; set; }

	/// <summary>Position within the terrain, 0 to 1 along each axis of its size, from its corner.</summary>
	public float[] Position { get; set; } = [0.0f, 0.0f, 0.0f];

	/// <summary>Rotation about +Y, in radians.</summary>
	public float Rotation { get; set; }
	public float WidthScale { get; set; } = 1.0f;
	public float HeightScale { get; set; } = 1.0f;
}

public sealed class UnityPrefabInstanceExport
{
	/// <summary>The instance root's node id; also <see cref="Nodes"/>[0]'s. Format 2.</summary>
	public string? Id { get; set; }

	/// <summary>Id of the scene object or instance node the instance hangs from; null at the scene root. Format 2.</summary>
	public string? Parent { get; set; }

	/// <summary>
	/// The path of the <see cref="UnitySceneExport.AdditionalScenes"/> scene the instance is in, on an instance at the
	/// root of that scene; null in the exported scene itself and below the root.
	/// </summary>
	public string? Scene { get; set; }
	public string Name { get; set; } = string.Empty;
	public bool Active { get; set; } = true;
	public string PrefabPath { get; set; } = string.Empty;

	/// <summary>World transform of the root.</summary>
	public float[] Position { get; set; } = [0.0f, 0.0f, 0.0f];
	public float[] Rotation { get; set; } = [0.0f, 0.0f, 0.0f, 1.0f];
	public float[] Scale { get; set; } = [1.0f, 1.0f, 1.0f];
	public int Overrides { get; set; }
	public List<string> OverrideKinds { get; set; } = [];

	/// <summary>
	/// The instance's objects that its prefab has, root first, with the instance's resolved values. Objects added to
	/// the instance are <see cref="UnitySceneExport.SceneObjects"/> instead. Format 2.
	/// </summary>
	public List<UnityPrefabInstanceNodeExport> Nodes { get; set; } = [];
}

/// <summary>
/// What every exported node carries besides its place in the hierarchy: its GameObject's state, and the components
/// the import converts or hands to a game's converters. See the exporter's NodeComponentWriter.
/// </summary>
public abstract class UnityNodeExport
{
	/// <summary>
	/// The node's export-local id: <c>s</c> and a number for a scene object or instance node, <c>&lt;prefab GUID&gt;:&lt;index&gt;</c>
	/// for a prefab node. A <c>{sceneObject: id}</c> reference names it.
	/// </summary>
	public string? Id { get; set; }
	public string Name { get; set; } = string.Empty;

	/// <summary>The GameObject's own active state; an inactive parent hides it too.</summary>
	public bool Active { get; set; } = true;

	/// <summary>Local transform, relative to the node's parent.</summary>
	public float[] Position { get; set; } = [0.0f, 0.0f, 0.0f];
	public float[] Rotation { get; set; } = [0.0f, 0.0f, 0.0f, 1.0f];
	public float[] Scale { get; set; } = [1.0f, 1.0f, 1.0f];
	public string? Tag { get; set; }
	public int Layer { get; set; }
	public List<UnityGameComponentExport> Components { get; set; } = [];
	public List<UnityColliderExport> Colliders { get; set; } = [];
	public UnityRigidbodyExport? Rigidbody { get; set; }
	public UnityLocalLightExport? Light { get; set; }
	public UnityFogVolumeExport? FogVolume { get; set; }

	/// <summary>Type names of the node's other Unity components, which nothing converts.</summary>
	public List<string> OtherComponents { get; set; } = [];
}

/// <summary>A GameObject of the scene that is not part of a prefab instance's prefab.</summary>
public sealed class UnitySceneObjectExport : UnityNodeExport
{
	/// <summary>Id of the parent scene object or instance node; null at the scene root.</summary>
	public string? Parent { get; set; }

	/// <summary>See <see cref="UnityPrefabInstanceExport.Scene"/>.</summary>
	public string? Scene { get; set; }
	public UnityRendererExport? Renderer { get; set; }
}

/// <summary>A scene exported together with the exported one; see <see cref="UnitySceneExport.AdditionalScenes"/>.</summary>
public sealed class UnityAdditionalSceneExport
{
	/// <summary>Its path in the Unity project, such as <c>Assets/Scenes/Chunks/Chunk 17, 16.unity</c>.</summary>
	public string Path { get; set; } = string.Empty;

	/// <summary>Its Unity GUID, which its objects' ids start with.</summary>
	public string? Guid { get; set; }
}

/// <summary>An object of a prefab instance that comes from its prefab.</summary>
public sealed class UnityPrefabInstanceNodeExport : UnityNodeExport
{
	/// <summary>Index of the prefab node it is, in <see cref="UnityPrefabExport.Nodes"/>.</summary>
	public int PrefabNode { get; set; }

	/// <summary>Index of its parent in <see cref="UnityPrefabInstanceExport.Nodes"/>; -1 for the root.</summary>
	public int Parent { get; set; } = -1;

	/// <summary>Whether the instance overrides the local transform. The root's always differs from the prefab's.</summary>
	public bool TransformOverridden { get; set; }

	/// <summary>
	/// The mesh renderer's enabled state where the instance switches it unlike its prefab, such as an original a mesh
	/// combiner disabled; null where it follows the prefab.
	/// </summary>
	public bool? RendererEnabled { get; set; }

	/// <summary>Full type names of the prefab's components the instance removed from this object.</summary>
	public List<string> RemovedComponents { get; set; } = [];
}

/// <summary>
/// A MonoBehaviour that is not Unity's own, as <c>{type, enabled, overridden, added, fields}</c>. <see cref="Fields"/>
/// is the exporter's SerializedFieldWriter object: Unity's serialized field names, enums as names, asset references as
/// <c>{assetPath, key, type}</c> and references to objects in the same scene or prefab as
/// <c>{sceneObject, type, componentIndex}</c>.
/// </summary>
public sealed class UnityGameComponentExport
{
	/// <summary>The component's full C# type name, such as <c>World.Door</c>.</summary>
	public string Type { get; set; } = string.Empty;
	public bool Enabled { get; set; } = true;

	/// <summary>On a prefab instance node: the instance overrides some of its values.</summary>
	public bool Overridden { get; set; }

	/// <summary>On a prefab instance node: the instance added it; its prefab does not have it.</summary>
	public bool Added { get; set; }
	public JsonElement Fields { get; set; }
}

/// <summary>A Box, Sphere, Capsule or Mesh collider, with the shape members its type has, in the node's local space.</summary>
public sealed class UnityColliderExport
{
	public string Type { get; set; } = string.Empty;
	public bool Enabled { get; set; } = true;
	public bool IsTrigger { get; set; }
	public float[] Center { get; set; } = [0.0f, 0.0f, 0.0f];

	/// <summary>The GameObject's physics layer, 0 to 31.</summary>
	public int Layer { get; set; }

	/// <summary>Box: full size along each axis.</summary>
	public float[]? Size { get; set; }
	public float Radius { get; set; } = 0.5f;

	/// <summary>Capsule: total height, caps included, along <see cref="Direction"/>.</summary>
	public float Height { get; set; } = 2.0f;

	/// <summary>Capsule: its axis, 0 for X, 1 for Y and 2 for Z.</summary>
	public int Direction { get; set; } = 1;

	/// <summary>Mesh: key of the mesh in <see cref="UnitySceneExport.Meshes"/>.</summary>
	public string? Mesh { get; set; }
	public bool Convex { get; set; }
	public UnityBoundsExport? MeshBounds { get; set; }
	public bool Overridden { get; set; }
	public bool Added { get; set; }
}

public sealed class UnityBoundsExport
{
	public float[] Center { get; set; } = [0.0f, 0.0f, 0.0f];
	public float[] Size { get; set; } = [0.0f, 0.0f, 0.0f];
}

public sealed class UnityRigidbodyExport
{
	public float Mass { get; set; } = 1.0f;
	public bool IsKinematic { get; set; }
	public bool UseGravity { get; set; } = true;
	public bool Overridden { get; set; }
	public bool Added { get; set; }
}

/// <summary>A Unity light on a node, with its intensity in the unit HDRP keeps it in.</summary>
public sealed class UnityLocalLightExport
{
	/// <summary>Unity's light type: Point, Spot, Directional, Rectangle, Disc, Tube, Pyramid or Box.</summary>
	public string Type { get; set; } = string.Empty;
	public bool Enabled { get; set; } = true;

	/// <summary>sRGB, as the inspector shows it.</summary>
	public float[] Color { get; set; } = [1.0f, 1.0f, 1.0f, 1.0f];

	/// <summary><c>Light.intensity</c>, in <see cref="IntensityUnit"/>.</summary>
	public float Intensity { get; set; } = 1.0f;

	/// <summary>Candela for punctual lights, Lux for directional lights and Nits for area lights.</summary>
	public string IntensityUnit { get; set; } = "Candela";

	/// <summary>The unit the Unity inspector shows the intensity in.</summary>
	public string? LightUnit { get; set; }
	public bool UseColorTemperature { get; set; }
	public float ColorTemperature { get; set; } = 6500.0f;
	public float Range { get; set; } = 10.0f;

	/// <summary>Full cone angle, in degrees.</summary>
	public float SpotAngle { get; set; } = 30.0f;
	public float InnerSpotAngle { get; set; }

	/// <summary>Width and height of a rectangle light; a disc's radius is the first.</summary>
	public float[] AreaSize { get; set; } = [1.0f, 1.0f];
	public bool Shadows { get; set; }
	public bool Overridden { get; set; }
	public bool Added { get; set; }
}

/// <summary>An HDRP LocalVolumetricFog.</summary>
public sealed class UnityFogVolumeExport
{
	public bool Enabled { get; set; } = true;

	/// <summary>Full size of the box, in metres, centred on the node.</summary>
	public float[] Size { get; set; } = [1.0f, 1.0f, 1.0f];

	/// <summary>Single scattering albedo, as HDRP uses it.</summary>
	public float[] Albedo { get; set; } = [1.0f, 1.0f, 1.0f, 1.0f];

	/// <summary>Distance light travels into the fog before it is attenuated to 1/e, in metres.</summary>
	public float MeanFreePath { get; set; } = 10.0f;

	/// <summary>Fade at the positive faces, per axis, as a fraction of the size.</summary>
	public float[] PositiveFade { get; set; } = [0.0f, 0.0f, 0.0f];
	public float[] NegativeFade { get; set; } = [0.0f, 0.0f, 0.0f];
	public string? BlendingMode { get; set; }
	public float DistanceFadeStart { get; set; }
	public float DistanceFadeEnd { get; set; }
	public float Anisotropy { get; set; }
	public bool HasMask { get; set; }
	public bool Overridden { get; set; }
	public bool Added { get; set; }
}

/// <summary>Unity's physics layers.</summary>
public sealed class UnityPhysicsLayersExport
{
	public List<string> LayerNames { get; set; } = [];

	/// <summary>Per layer, the mask of layers it collides with.</summary>
	public List<int> LayerCollisionMasks { get; set; } = [];
}

public sealed class UnitySceneSkipExport
{
	public int InactiveObjects { get; set; }
	public int PrefabInstancesWithOverrides { get; set; }
	public int ReflectionProbes { get; set; }
	public int MissingScripts { get; set; }
}

/// <summary>
/// A surface drawn with a water shader, as world-space mesh data: water tools such as R.A.M. generate these meshes from
/// splines and outlines kept in components a package without the tool does not have. Arrays are flattened, three floats
/// per position, two per UV and four per colour.
/// </summary>
public sealed class UnityWaterSurfaceExport
{
	public string Name { get; set; } = string.Empty;
	public string? Material { get; set; }
	public string? Shader { get; set; }
	public bool RendererEnabled { get; set; }
	public float[] Positions { get; set; } = [];
	public float[] Uv0 { get; set; } = [];
	public float[] Uv3 { get; set; } = [];
	public float[] Colors { get; set; } = [];
	public int[] Indices { get; set; } = [];

	/// <summary>The material's water properties by Unity property name: colours as four floats, textures as paths.</summary>
	public Dictionary<string, JsonElement> WaterMaterial { get; set; } = new(StringComparer.Ordinal);
}

public sealed class UnityLightExport
{
	public string Name { get; set; } = string.Empty;
	public string Type { get; set; } = string.Empty;
	public float[] Position { get; set; } = [0.0f, 0.0f, 0.0f];
	public float[] Rotation { get; set; } = [0.0f, 0.0f, 0.0f, 1.0f];
	public float[] Color { get; set; } = [1.0f, 1.0f, 1.0f, 1.0f];
	public float Intensity { get; set; } = 1.0f;
	public bool UseColorTemperature { get; set; }
	public float ColorTemperature { get; set; } = 6500.0f;
	public float Range { get; set; } = 10.0f;
}

public sealed class UnityCameraExport
{
	public string Name { get; set; } = string.Empty;
	public bool IsMain { get; set; }
	public float[] Position { get; set; } = [0.0f, 0.0f, 0.0f];
	public float[] Rotation { get; set; } = [0.0f, 0.0f, 0.0f, 1.0f];
	public float FieldOfView { get; set; } = 60.0f;
	public float NearClip { get; set; } = 0.3f;
	public float FarClip { get; set; } = 1000.0f;
}

/// <summary>A prefab's hierarchy as Unity resolves it, nested prefabs included. Node 0 is the root.</summary>
public sealed class UnityPrefabExport
{
	public string Path { get; set; } = string.Empty;
	public string Guid { get; set; } = string.Empty;
	public List<UnityPrefabNodeExport> Nodes { get; set; } = [];
	public UnityLodGroupExport? LodGroup { get; set; }
}

public sealed class UnityPrefabNodeExport : UnityNodeExport
{
	/// <summary>Index of the parent node, or -1 for the root.</summary>
	public int Parent { get; set; } = -1;
	public UnityRendererExport? Renderer { get; set; }
}

public sealed class UnityRendererExport
{
	public bool Enabled { get; set; } = true;

	/// <summary>Key of the mesh in <see cref="UnitySceneExport.Meshes"/>.</summary>
	public string Mesh { get; set; } = string.Empty;

	/// <summary>Material keys, one per submesh; null where Unity has none.</summary>
	public List<string?> Materials { get; set; } = [];
	public bool CastShadows { get; set; } = true;
}

public sealed class UnityLodGroupExport
{
	public int Node { get; set; }
	public float[] LocalReferencePoint { get; set; } = [0.0f, 0.0f, 0.0f];

	/// <summary>The largest axis of the group's bounds, which Unity measures screen height on.</summary>
	public float Size { get; set; }
	public List<UnityLodExport> Lods { get; set; } = [];
}

public sealed class UnityLodExport
{
	/// <summary>Below this share of the screen height the next level draws; below the last one Unity culls.</summary>
	public float ScreenRelativeTransitionHeight { get; set; }
	public List<int> RendererNodes { get; set; } = [];
}

/// <summary>A material with every property its shader declares, read through Unity's material API.</summary>
public sealed class UnityMaterialExport
{
	public string Key { get; set; } = string.Empty;
	public string Name { get; set; } = string.Empty;
	public string? Shader { get; set; }
	public List<string> Keywords { get; set; } = [];
	public Dictionary<string, float> Floats { get; set; } = new();

	/// <summary>Colours as Unity stores them: sRGB, unless the property is HDR.</summary>
	public Dictionary<string, float[]> Colors { get; set; } = new();
	public Dictionary<string, float[]> Vectors { get; set; } = new();
	public Dictionary<string, UnityMaterialTextureExport> Textures { get; set; } = new();
}

public sealed class UnityMaterialTextureExport
{
	public string Path { get; set; } = string.Empty;
	public float[] Scale { get; set; } = [1.0f, 1.0f];
	public float[] Offset { get; set; } = [0.0f, 0.0f];
	public bool IsNormalMap { get; set; }
}

/// <summary>
/// A mesh written as glTF beside <c>scene.json</c>, one glTF mesh per submesh named <c>sub0</c>, <c>sub1</c> and so on,
/// in Unity's space once imported (see the exporter's GltfMeshWriter).
/// </summary>
public sealed class UnityMeshExport
{
	public string Key { get; set; } = string.Empty;
	public string Name { get; set; } = string.Empty;
	public string? AssetPath { get; set; }
	public string File { get; set; } = string.Empty;
	public int SubMeshCount { get; set; }
	public int VertexCount { get; set; }
}
