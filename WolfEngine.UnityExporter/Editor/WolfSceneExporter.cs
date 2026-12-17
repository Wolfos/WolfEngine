using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace WolfEngine.UnityExporter
{
	/// <summary>
	/// Exports the open scene's terrains, terrain trees, prefab placements, loose objects, lights and cameras to a folder
	/// the WolfEngine editor imports. Everything stays in Unity's own space (left-handed, Y up, metres) and is referenced
	/// by Unity asset path and GUID; the importer converts the space and maps assets in one place.
	/// </summary>
	/// <remarks>
	/// The whole hierarchy is written, inactive objects included, with each object once:
	/// <list type="bullet">
	/// <item><c>prefabInstances[]</c>: every prefab instance, with <c>nodes[]</c>, the instance's own objects with the values
	/// it resolves to (the prefab's, with the instance's overrides applied) and which of them it overrides;</item>
	/// <item><c>sceneObjects[]</c>: every other GameObject, including those added under a prefab instance;</item>
	/// <item><c>prefabs[]</c>: the prefabs those instances place, once each.</item>
	/// </list>
	/// Each scene node has an <c>id</c>, <c>s</c> and a number, and names its parent by id, so a component's reference
	/// to another object (written by <see cref="SerializedFieldWriter"/> as <c>{sceneObject: id}</c>) can be resolved.
	/// See <see cref="NodeComponentWriter"/> for the components on each node.
	/// </remarks>
	/// <remarks>
	/// Folder contents: <c>scene.json</c>, and per terrain <c>terrain_N_heights.r16</c> (heightmap resolution squared
	/// little-endian 16-bit heights, row-major with rows along Unity Z), <c>terrain_N_holes.u8</c> for a terrain with holes
	/// (holes resolution squared bytes, 1 for a hole cell, same row order) and <c>terrain_N_alphamaps.u8</c> (one plane per
	/// terrain layer of alphamap resolution squared bytes, same row order) and <c>terrain_N_details.u16</c> (one plane per
	/// detail prototype of detail resolution squared little-endian 16-bit values, as <c>GetDetailLayer</c> returns them,
	/// same row order). WolfEngine grows detail from terrain layers, so the importer reads the detail maps only to fit
	/// each layer's density. <c>crestWater</c> holds the scene's Crest ocean and water splines; see
	/// <see cref="CrestWaterExporter"/>.
	/// </remarks>
	public static class WolfSceneExporter
	{
		public const int FormatVersion = 2;

		private const string SceneArgument = "-wolfScene";
		private const string OutputArgument = "-wolfOutput";

		[MenuItem("Tools/WolfEngine/Export Open Scene...")]
		private static void ExportFromMenu()
		{
			var folder = EditorUtility.SaveFolderPanel("Export scene for WolfEngine", "", SceneManager.GetActiveScene().name);
			if (string.IsNullOrEmpty(folder)) return;

			var summary = Export(SceneManager.GetActiveScene(), folder);
			EditorUtility.DisplayDialog("WolfEngine export", summary, "OK");
		}

		/// <summary>
		/// Batch-mode entry point: <c>-executeMethod WolfEngine.UnityExporter.WolfSceneExporter.ExportFromCommandLine
		/// -wolfScene Assets/Path/Scene.unity -wolfOutput /absolute/folder</c>.
		/// </summary>
		public static void ExportFromCommandLine()
		{
			try
			{
				var arguments = Environment.GetCommandLineArgs();
				var scenePath = GetArgument(arguments, SceneArgument);
				var outputFolder = GetArgument(arguments, OutputArgument);
				var scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Single);
				var summary = Export(scene, outputFolder);
				Debug.Log("WolfEngine export: " + summary);
				EditorApplication.Exit(0);
			}
			catch (Exception exception)
			{
				Debug.LogException(exception);
				EditorApplication.Exit(1);
			}
		}

		public static string Export(Scene scene, string outputFolder)
		{
			return Export(scene, outputFolder, null);
		}

		/// <summary>
		/// Exports <paramref name="scene"/> together with <paramref name="additionalScenePaths"/>, scenes a game loads over
		/// it, such as an open world's streamed chunks, into one <c>scene.json</c>. Their prefabs, meshes and materials are
		/// written once with the scene's own.
		/// </summary>
		/// <remarks>
		/// Each additional scene's hierarchy is exported as the scene's is, and its objects at the root carry the scene's
		/// path as <c>scene</c>, listed in <c>additionalScenes[]</c> with its GUID. Their ids start with the scene's GUID,
		/// since Unity's object ids are only unique within one file. Only the hierarchy is taken from them: their terrains,
		/// directional lights, cameras, loose mesh objects, water surfaces and Crest water are not exported. Scenes that
		/// were not open are opened for the export and closed after it.
		/// </remarks>
		public static string Export(Scene scene, string outputFolder, IReadOnlyList<string> additionalScenePaths)
		{
			if (scene.IsValid() == false || scene.isLoaded == false)
			{
				throw new InvalidOperationException("The scene to export is not loaded.");
			}

			var opened = new List<Scene>();
			try
			{
				var additionalScenes = new List<Scene>();
				foreach (var path in additionalScenePaths ?? Array.Empty<string>())
				{
					var additional = SceneManager.GetSceneByPath(path);
					if (additional.IsValid() == false || additional.isLoaded == false)
					{
						additional = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
						opened.Add(additional);
					}

					additionalScenes.Add(additional);
				}

				return Export(scene, additionalScenes, outputFolder);
			}
			finally
			{
				foreach (var additional in opened)
				{
					EditorSceneManager.CloseScene(additional, true);
				}
			}
		}

		private static string Export(Scene scene, IReadOnlyList<Scene> additionalScenes, string outputFolder)
		{
			Directory.CreateDirectory(outputFolder);
			var collector = new SceneCollector();
			foreach (var root in scene.GetRootGameObjects())
			{
				collector.Visit(root, null);
			}

			foreach (var additional in additionalScenes)
			{
				collector.BeginAdditionalScene(additional.path, AssetDatabase.AssetPathToGUID(additional.path));
				foreach (var root in additional.GetRootGameObjects())
				{
					collector.Visit(root, null);
				}
			}

			collector.EndAdditionalScene();

			var prefabs = new PrefabAssetExporter();
			prefabs.Warnings.AddRange(collector.Warnings);

			var json = new ExportJsonWriter();
			json.BeginObject();
			json.Write("formatVersion", FormatVersion);
			json.Write("unityVersion", Application.unityVersion);
			json.Write("scenePath", scene.path);
			json.Write("coordinateSystem", "unity: left-handed, +Y up, +Z forward, metres");

			json.BeginArray("additionalScenes");
			foreach (var additional in additionalScenes)
			{
				json.BeginObject();
				json.Write("path", additional.path);
				json.Write("guid", AssetDatabase.AssetPathToGUID(additional.path));
				json.EndObject();
			}

			json.EndArray();

			json.BeginArray("terrains");
			for (var i = 0; i < collector.Terrains.Count; i++)
			{
				WriteTerrain(json, collector.Terrains[i], i, outputFolder);
			}

			json.EndArray();

			json.BeginArray("prefabInstances");
			foreach (var instance in collector.PrefabInstances)
			{
				WritePrefabInstance(json, instance, prefabs, collector);
			}

			json.EndArray();

			json.BeginArray("sceneObjects");
			foreach (var sceneObject in collector.SceneObjects)
			{
				WriteSceneObject(json, sceneObject, prefabs, collector);
			}

			json.EndArray();
			WritePhysicsLayers(json);

			json.BeginArray("meshObjects");
			foreach (var meshObject in collector.MeshObjects)
			{
				WriteMeshObject(json, meshObject);
			}

			json.EndArray();

			json.BeginArray("waterSurfaces");
			foreach (var water in collector.WaterSurfaces)
			{
				WriteWaterSurface(json, water);
			}

			json.EndArray();
			var crest = CrestWaterExporter.Write(json, "crestWater", scene);

			json.BeginArray("lights");
			foreach (var light in collector.Lights)
			{
				WriteLight(json, light);
			}

			json.EndArray();

			json.BeginArray("cameras");
			foreach (var camera in collector.Cameras)
			{
				WriteCamera(json, camera);
			}

			json.EndArray();

			// The prefabs the scene places, as terrain trees or as instances, with their materials and meshes.
			var prefabPaths = collector.Terrains
				.SelectMany(terrain => terrain.terrainData.treePrototypes)
				.Where(prototype => prototype.prefab != null)
				.Select(prototype => AssetDatabase.GetAssetPath(prototype.prefab))
				.Concat(collector.Terrains
					.SelectMany(terrain => terrain.terrainData.detailPrototypes)
					.Where(prototype => prototype.usePrototypeMesh && prototype.prototype != null)
					.Select(prototype => AssetDatabase.GetAssetPath(prototype.prototype)))
				.Concat(collector.PrefabInstances.Select(instance => instance.PrefabPath))
				.Where(path => string.IsNullOrEmpty(path) == false);
			prefabs.WritePrefabs(json, prefabPaths);
			prefabs.WriteMaterials(json);
			prefabs.WriteMeshes(json, outputFolder);
			json.WriteStrings("warnings", prefabs.Warnings.Concat(prefabs.Components.Warnings).ToArray());

			json.BeginObject("skipped");
			json.Write("inactiveObjects", collector.InactiveObjectCount);
			json.Write("prefabInstancesWithOverrides", collector.PrefabInstances.Count(instance => instance.OverrideCount > 0));
			json.Write("reflectionProbes", collector.ReflectionProbeCount);
			json.Write("missingScripts", prefabs.Components.MissingScriptCount);
			json.EndObject();
			json.EndObject();
			json.Save(Path.Combine(outputFolder, "scene.json"));

			var treeCount = collector.Terrains.Sum(terrain => terrain.terrainData.treeInstanceCount);

			return $"{collector.Terrains.Count} terrains, {treeCount} trees, {collector.PrefabInstances.Count} prefab instances, " +
			       $"{collector.SceneObjects.Count} scene objects, {prefabs.Components.GameComponentCount} game components, " +
			       $"{prefabs.MeshCount} meshes, {prefabs.MaterialCount} materials, " +
			       $"{prefabs.Warnings.Count + prefabs.Components.Warnings.Count} warnings, " +
			       $"{collector.MeshObjects.Count} mesh objects, {collector.WaterSurfaces.Count} water surfaces, " +
			       $"{crest.Splines} Crest splines, {crest.Oceans} Crest oceans, " +
			       $"{collector.Lights.Count} lights, {collector.Cameras.Count} cameras, " +
			       $"{collector.InactiveObjectCount} inactive objects, {additionalScenes.Count} additional scenes, " +
			       $"written to {outputFolder}";
		}

		private static void WriteTerrain(ExportJsonWriter json, Terrain terrain, int index, string outputFolder)
		{
			var data = terrain.terrainData;
			var heightsFile = $"terrain_{index}_heights.r16";
			var alphamapFile = $"terrain_{index}_alphamaps.u8";
			var detailsFile = $"terrain_{index}_details.u16";
			WriteHeights(data, Path.Combine(outputFolder, heightsFile));
			WriteAlphamaps(data, Path.Combine(outputFolder, alphamapFile));
			WriteDetails(data, Path.Combine(outputFolder, detailsFile));
			var holesFile = $"terrain_{index}_holes.u8";
			var hasHoles = WriteHoles(data, Path.Combine(outputFolder, holesFile));

			json.BeginObject();
			json.Write("name", terrain.name);
			json.Write("terrainDataPath", AssetDatabase.GetAssetPath(data));
			json.Write("position", terrain.transform.position);
			json.Write("size", data.size);
			json.Write("heightmapResolution", data.heightmapResolution);
			json.Write("heightsFile", heightsFile);
			json.Write("alphamapResolution", data.alphamapResolution);
			json.Write("alphamapFile", alphamapFile);
			json.Write("holesResolution", data.holesResolution);
			if (hasHoles)
			{
				json.Write("holesFile", holesFile);
			}
			json.Write("treeDistance", terrain.treeDistance);
			json.Write("treeBillboardDistance", terrain.treeBillboardDistance);

			json.BeginArray("layers");
			foreach (var layer in data.terrainLayers)
			{
				WriteTerrainLayer(json, layer);
			}

			json.EndArray();

			json.Write("detailResolution", data.detailResolution);
			json.Write("detailResolutionPerPatch", data.detailResolutionPerPatch);
			json.Write("detailScatterMode", data.detailScatterMode.ToString());
			json.Write("detailsFile", detailsFile);
			json.Write("detailObjectDistance", terrain.detailObjectDistance);
			json.Write("detailObjectDensity", terrain.detailObjectDensity);

			json.BeginArray("detailPrototypes");
			foreach (var prototype in data.detailPrototypes)
			{
				WriteDetailPrototype(json, prototype);
			}

			json.EndArray();

			json.BeginArray("treePrototypes");
			foreach (var prototype in data.treePrototypes)
			{
				json.BeginObject();
				WriteAssetReference(json, "prefab", prototype.prefab);
				json.Write("bendFactor", prototype.bendFactor);
				json.EndObject();
			}

			json.EndArray();

			// Tree positions are normalised to the terrain: 0 to 1 across its size on each axis, from its corner.
			json.BeginArray("trees");
			foreach (var tree in data.treeInstances)
			{
				json.BeginObject();
				json.Write("prototype", tree.prototypeIndex);
				json.Write("position", tree.position);
				json.Write("rotation", tree.rotation);
				json.Write("widthScale", tree.widthScale);
				json.Write("heightScale", tree.heightScale);
				json.EndObject();
			}

			json.EndArray();
			json.EndObject();
		}

		private static void WriteDetailPrototype(ExportJsonWriter json, DetailPrototype prototype)
		{
			json.BeginObject();
			json.Write("usePrototypeMesh", prototype.usePrototypeMesh);
			WriteAssetReference(json, "prefab", prototype.prototype);
			WriteAssetReference(json, "texture", prototype.prototypeTexture);
			json.Write("renderMode", prototype.renderMode.ToString());
			json.Write("minWidth", prototype.minWidth);
			json.Write("maxWidth", prototype.maxWidth);
			json.Write("minHeight", prototype.minHeight);
			json.Write("maxHeight", prototype.maxHeight);
			json.Write("noiseSeed", prototype.noiseSeed);
			json.Write("noiseSpread", prototype.noiseSpread);
			json.Write("density", prototype.density);
			json.Write("alignToGround", prototype.alignToGround);
			json.Write("positionJitter", prototype.positionJitter);
			json.Write("useDensityScaling", prototype.useDensityScaling);
			json.Write("holeEdgePadding", prototype.holeEdgePadding);
			json.Write("healthyColor", prototype.healthyColor);
			json.Write("dryColor", prototype.dryColor);
			json.EndObject();
		}

		private static void WriteDetails(TerrainData data, string path)
		{
			var resolution = data.detailResolution;
			var prototypeCount = data.detailPrototypes.Length;
			var planeSize = resolution * resolution;
			var bytes = new byte[planeSize * prototypeCount * 2];
			for (var prototype = 0; prototype < prototypeCount; prototype++)
			{
				var layer = data.GetDetailLayer(0, 0, resolution, resolution, prototype);
				for (var z = 0; z < resolution; z++)
				{
					for (var x = 0; x < resolution; x++)
					{
						var value = (ushort)Mathf.Clamp(layer[z, x], 0, ushort.MaxValue);
						var offset = ((prototype * planeSize) + (z * resolution) + x) * 2;
						bytes[offset] = (byte)(value & 0xff);
						bytes[offset + 1] = (byte)(value >> 8);
					}
				}
			}

			File.WriteAllBytes(path, bytes);
		}

		/// <summary>
		/// Writes one byte per hole cell, 1 for a hole, holes resolution squared, rows along Z, only when the terrain has a
		/// hole. Unity's <c>GetHoles</c> returns true for solid ground.
		/// </summary>
		/// <returns>Whether the terrain has a hole, and so whether the file was written.</returns>
		private static bool WriteHoles(TerrainData data, string path)
		{
			var resolution = data.holesResolution;
			var solid = data.GetHoles(0, 0, resolution, resolution);
			var bytes = new byte[resolution * resolution];
			var hasHoles = false;
			for (var z = 0; z < resolution; z++)
			{
				for (var x = 0; x < resolution; x++)
				{
					if (solid[z, x])
					{
						continue;
					}

					bytes[(z * resolution) + x] = 1;
					hasHoles = true;
				}
			}

			if (hasHoles)
			{
				File.WriteAllBytes(path, bytes);
			}
			else if (File.Exists(path))
			{
				File.Delete(path);
			}

			return hasHoles;
		}

		private static void WriteHeights(TerrainData data, string path)
		{
			var resolution = data.heightmapResolution;
			var heights = data.GetHeights(0, 0, resolution, resolution);
			var bytes = new byte[resolution * resolution * 2];
			for (var z = 0; z < resolution; z++)
			{
				for (var x = 0; x < resolution; x++)
				{
					var encoded = (ushort)Mathf.RoundToInt(Mathf.Clamp01(heights[z, x]) * 65535.0f);
					var offset = ((z * resolution) + x) * 2;
					bytes[offset] = (byte)(encoded & 0xff);
					bytes[offset + 1] = (byte)(encoded >> 8);
				}
			}

			File.WriteAllBytes(path, bytes);
		}

		private static void WriteAlphamaps(TerrainData data, string path)
		{
			var resolution = data.alphamapResolution;
			var layerCount = data.alphamapLayers;
			var weights = data.GetAlphamaps(0, 0, resolution, resolution);
			var planeSize = resolution * resolution;
			var bytes = new byte[planeSize * layerCount];
			for (var layer = 0; layer < layerCount; layer++)
			{
				for (var z = 0; z < resolution; z++)
				{
					for (var x = 0; x < resolution; x++)
					{
						bytes[(layer * planeSize) + (z * resolution) + x] = (byte)Mathf.RoundToInt(Mathf.Clamp01(weights[z, x, layer]) * 255.0f);
					}
				}
			}

			File.WriteAllBytes(path, bytes);
		}

		private static void WriteTerrainLayer(ExportJsonWriter json, TerrainLayer layer)
		{
			json.BeginObject();
			if (layer == null)
			{
				json.Write("missing", true);
				json.EndObject();
				return;
			}

			json.Write("name", layer.name);
			WriteAssetReference(json, "asset", layer);
			WriteAssetReference(json, "diffuseTexture", layer.diffuseTexture);
			WriteAssetReference(json, "normalTexture", layer.normalMapTexture);
			WriteAssetReference(json, "maskTexture", layer.maskMapTexture);
			json.Write("tileSize", layer.tileSize);
			json.Write("tileOffset", layer.tileOffset);
			json.Write("normalScale", layer.normalScale);
			json.Write("metallic", layer.metallic);
			json.Write("smoothness", layer.smoothness);
			json.Write("specular", layer.specular);
			json.Write("diffuseRemapMin", layer.diffuseRemapMin);
			json.Write("diffuseRemapMax", layer.diffuseRemapMax);
			json.Write("maskMapRemapMin", layer.maskMapRemapMin);
			json.Write("maskMapRemapMax", layer.maskMapRemapMax);
			json.EndObject();
		}

		/// <summary>
		/// A prefab instance: its prefab, world transform and override summary as before, plus its id and parent, and
		/// <c>nodes[]</c>, one per object of the instance that its prefab has. Each node names its prefab node by index,
		/// its parent by index in <c>nodes</c>, carries the instance's local transform, whether the instance overrides that
		/// transform, and its components with the instance's values.
		/// </summary>
		private static void WritePrefabInstance(
			ExportJsonWriter json,
			PrefabPlacement placement,
			PrefabAssetExporter prefabs,
			SceneCollector collector)
		{
			var transform = placement.Root.transform;
			json.BeginObject();
			json.Write("id", placement.Id);
			json.Write("parent", placement.ParentId);
			if (placement.Scene != null)
			{
				json.Write("scene", placement.Scene);
			}

			json.Write("name", placement.Root.name);
			json.Write("active", placement.Root.activeSelf);
			json.Write("prefabPath", placement.PrefabPath);
			json.Write("prefabGuid", AssetDatabase.AssetPathToGUID(placement.PrefabPath));
			WriteTransform(json, transform);
			json.Write("overrides", placement.OverrideCount);
			if (placement.OverrideKinds.Count > 0)
			{
				json.WriteStrings("overrideKinds", placement.OverrideKinds);
			}

			json.BeginArray("nodes");
			foreach (var node in placement.Nodes)
			{
				var gameObject = node.GameObject;
				json.BeginObject();
				json.Write("id", node.Id);
				json.Write("prefabNode", node.PrefabNode);
				json.Write("parent", node.Parent);
				json.Write("name", gameObject.name);
				json.Write("active", gameObject.activeSelf);
				WriteLocalTransform(json, gameObject.transform);
				json.Write("transformOverridden", placement.Overrides.Modified.Contains(gameObject.transform));
				WriteRendererEnabledOverride(json, gameObject);
				prefabs.Components.Write(json, gameObject, collector.GetId, placement.Overrides, PrefabAssetExporter.IsRendering);
				json.EndObject();
			}

			json.EndArray();
			json.EndObject();
		}

		/// <summary>
		/// Writes <c>rendererEnabled</c> on an instance node whose mesh renderer is switched on or off unlike its prefab's,
		/// such as an original a mesh combiner disabled after baking it into a combined mesh. The renderer itself comes
		/// from the prefab, so this is all the import needs.
		/// </summary>
		private static void WriteRendererEnabledOverride(ExportJsonWriter json, GameObject gameObject)
		{
			if (gameObject.TryGetComponent<MeshRenderer>(out var renderer) == false)
			{
				return;
			}

			var source = PrefabUtility.GetCorrespondingObjectFromSource(renderer);
			if (source != null && source.enabled == renderer.enabled)
			{
				return;
			}

			json.Write("rendererEnabled", renderer.enabled);
		}

		/// <summary>
		/// A GameObject that is not part of a prefab instance's prefab: loose in the scene, or added under an instance.
		/// Its parent is a scene object, a prefab instance node or null at the scene root.
		/// </summary>
		private static void WriteSceneObject(
			ExportJsonWriter json,
			SceneObject sceneObject,
			PrefabAssetExporter prefabs,
			SceneCollector collector)
		{
			var gameObject = sceneObject.GameObject;
			json.BeginObject();
			json.Write("id", sceneObject.Id);
			json.Write("parent", sceneObject.ParentId);
			if (sceneObject.Scene != null)
			{
				json.Write("scene", sceneObject.Scene);
			}

			json.Write("name", gameObject.name);
			json.Write("active", gameObject.activeSelf);
			WriteLocalTransform(json, gameObject.transform);
			if (gameObject.TryGetComponent<MeshRenderer>(out var renderer) && SceneCollector.IsWaterSurface(renderer) == false)
			{
				prefabs.WriteRenderer(json, gameObject);
			}

			prefabs.Components.Write(json, gameObject, collector.GetId, null, PrefabAssetExporter.IsRendering);
			json.EndObject();
		}

		/// <summary>
		/// Unity's physics layers: their names, and per layer the mask of layers it collides with, from the layer collision
		/// matrix.
		/// </summary>
		internal static void WritePhysicsLayers(ExportJsonWriter json)
		{
			var names = new string[32];
			var masks = new int[32];
			for (var layer = 0; layer < 32; layer++)
			{
				names[layer] = LayerMask.LayerToName(layer);
				var mask = 0;
				for (var other = 0; other < 32; other++)
				{
					if (Physics.GetIgnoreLayerCollision(layer, other) == false)
					{
						mask |= 1 << other;
					}
				}

				masks[layer] = mask;
			}

			json.BeginObject("physics");
			json.WriteStrings("layerNames", names);
			json.WriteInts("layerCollisionMasks", masks);
			json.EndObject();
		}

		private static void WriteMeshObject(ExportJsonWriter json, MeshRenderer renderer)
		{
			var filter = renderer.GetComponent<MeshFilter>();
			json.BeginObject();
			json.Write("name", renderer.name);
			WriteAssetReference(json, "mesh", filter.sharedMesh);
			json.Write("meshName", filter.sharedMesh != null ? filter.sharedMesh.name : null);
			json.WriteStrings("materials", renderer.sharedMaterials.Select(material => material != null ? AssetDatabase.GetAssetPath(material) : null).ToArray());
			WriteTransform(json, renderer.transform);
			json.EndObject();
		}

		/// <summary>
		/// A water surface's mesh in world space, with the UVs and colours water tools such as R.A.M. store their flow and
		/// foam in. A water tool generates these meshes from splines and outlines it keeps in its own components, which
		/// a package without the tool's scripts does not have, so the surface is all there is to rebuild the body from.
		/// </summary>
		private static void WriteWaterSurface(ExportJsonWriter json, MeshRenderer renderer)
		{
			var mesh = renderer.GetComponent<MeshFilter>().sharedMesh;
			var material = renderer.sharedMaterial;
			var transform = renderer.transform;
			var vertices = mesh.vertices;
			var uv0 = new List<Vector2>();
			var uv3 = new List<Vector2>();
			var colors = mesh.colors;
			mesh.GetUVs(0, uv0);
			mesh.GetUVs(3, uv3);

			var positions = new float[vertices.Length * 3];
			for (var i = 0; i < vertices.Length; i++)
			{
				var world = transform.TransformPoint(vertices[i]);
				positions[(i * 3) + 0] = world.x;
				positions[(i * 3) + 1] = world.y;
				positions[(i * 3) + 2] = world.z;
			}

			json.BeginObject();
			json.Write("name", renderer.name);
			json.Write("material", material != null ? AssetDatabase.GetAssetPath(material) : null);
			json.Write("shader", material != null && material.shader != null ? material.shader.name : null);
			json.Write("rendererEnabled", renderer.enabled);
			WriteTransform(json, transform);
			json.WriteFloatArray("positions", positions);
			json.WriteFloatArray("uv0", Flatten(uv0));
			json.WriteFloatArray("uv3", Flatten(uv3));
			json.WriteFloatArray("colors", colors.SelectMany(color => new[] { color.r, color.g, color.b, color.a }).ToArray());
			json.WriteInts("indices", mesh.triangles);
			if (material != null)
			{
				WriteWaterMaterial(json, material);
			}

			json.EndObject();
		}

		/// <summary>The water material properties the importer reads, those the material has. Colours are linear.</summary>
		private static void WriteWaterMaterial(ExportJsonWriter json, Material material)
		{
			json.BeginObject("waterMaterial");
			foreach (var name in new[] { "_ShalowColor", "_DeepColor", "_FoamColor" })
			{
				if (material.HasProperty(name))
				{
					json.Write(name, material.GetColor(name).linear);
				}
			}

			foreach (var name in new[] { "_WaterSmoothness", "_WaterNormalScale", "_FoamDepth", "_WaterDepth" })
			{
				if (material.HasProperty(name))
				{
					json.Write(name, material.GetFloat(name));
				}
			}

			foreach (var name in new[] { "_WaterNormal", "_SlowWaterNormal", "_Foam", "_DetailAlbedo" })
			{
				if (material.HasProperty(name) && material.GetTexture(name) is Texture texture)
				{
					WriteAssetReference(json, name, texture);
				}
			}

			json.EndObject();
		}

		private static float[] Flatten(List<Vector2> values)
		{
			var result = new float[values.Count * 2];
			for (var i = 0; i < values.Count; i++)
			{
				result[(i * 2) + 0] = values[i].x;
				result[(i * 2) + 1] = values[i].y;
			}

			return result;
		}

		private static void WriteLight(ExportJsonWriter json, Light light)
		{
			json.BeginObject();
			json.Write("name", light.name);
			json.Write("type", light.type.ToString());
			WriteTransform(json, light.transform);
			json.Write("color", light.color);
			json.Write("intensity", light.intensity);
			json.Write("useColorTemperature", light.useColorTemperature);
			json.Write("colorTemperature", light.colorTemperature);
			json.Write("range", light.range);
			json.Write("spotAngle", light.spotAngle);
			json.Write("shadows", light.shadows.ToString());
			json.EndObject();
		}

		private static void WriteCamera(ExportJsonWriter json, Camera camera)
		{
			json.BeginObject();
			json.Write("name", camera.name);
			json.Write("isMain", camera.CompareTag("MainCamera"));
			WriteTransform(json, camera.transform);
			json.Write("fieldOfView", camera.fieldOfView);
			json.Write("nearClip", camera.nearClipPlane);
			json.Write("farClip", camera.farClipPlane);
			json.EndObject();
		}

		private static void WriteTransform(ExportJsonWriter json, Transform transform)
		{
			json.Write("position", transform.position);
			json.Write("rotation", transform.rotation);
			json.Write("scale", transform.lossyScale);
		}

		private static void WriteLocalTransform(ExportJsonWriter json, Transform transform)
		{
			json.Write("position", transform.localPosition);
			json.Write("rotation", transform.localRotation);
			json.Write("scale", transform.localScale);
		}

		private static void WriteAssetReference(ExportJsonWriter json, string name, UnityEngine.Object asset)
		{
			var path = asset != null ? AssetDatabase.GetAssetPath(asset) : null;
			json.Write(name, string.IsNullOrEmpty(path) ? null : path);
		}

		private static string GetArgument(string[] arguments, string name)
		{
			var index = Array.IndexOf(arguments, name);
			if (index < 0 || index + 1 >= arguments.Length)
			{
				throw new ArgumentException($"Missing command-line argument {name} <value>.");
			}

			return arguments[index + 1];
		}

		private sealed class PrefabPlacement
		{
			public GameObject Root;
			public string Id;
			public string ParentId;

			/// <summary>The additional scene the instance is in, at its root; null in the exported scene or below the root.</summary>
			public string Scene;
			public string PrefabPath;
			public int OverrideCount;
			public List<string> OverrideKinds = new List<string>();
			public readonly List<InstanceNode> Nodes = new List<InstanceNode>();
			public readonly InstanceOverrides Overrides = new InstanceOverrides();
		}

		/// <summary>An object of a prefab instance that its prefab has, as node <see cref="PrefabNode"/> of the prefab.</summary>
		private sealed class InstanceNode
		{
			public GameObject GameObject;
			public string Id;
			public int PrefabNode;

			/// <summary>Index of the parent in the instance's nodes; -1 for the instance root.</summary>
			public int Parent;
		}

		private sealed class SceneObject
		{
			public GameObject GameObject;
			public string Id;
			public string ParentId;

			/// <summary>The additional scene the object is in, at its root; null in the exported scene or below the root.</summary>
			public string Scene;
		}

		/// <summary>
		/// Walks the hierarchy, inactive objects included, and gives every object an id. A prefab instance root becomes a
		/// placement whose objects from its prefab become its nodes; anything else, including objects added under an
		/// instance, becomes a scene object. Terrains, water, directional lights and cameras are collected from active
		/// loose objects and instance roots, as before.
		/// </summary>
		private sealed class SceneCollector
		{
			public readonly List<Terrain> Terrains = new List<Terrain>();
			public readonly List<PrefabPlacement> PrefabInstances = new List<PrefabPlacement>();
			public readonly List<SceneObject> SceneObjects = new List<SceneObject>();
			public readonly List<MeshRenderer> MeshObjects = new List<MeshRenderer>();
			public readonly List<MeshRenderer> WaterSurfaces = new List<MeshRenderer>();
			public readonly List<Light> Lights = new List<Light>();
			public readonly List<Camera> Cameras = new List<Camera>();
			public readonly List<string> Warnings = new List<string>();
			public int InactiveObjectCount;
			public int ReflectionProbeCount;

			private readonly Dictionary<GameObject, string> _ids = new Dictionary<GameObject, string>();
			private readonly HashSet<string> _assigned = new HashSet<string>(StringComparer.Ordinal);
			private readonly Dictionary<string, Dictionary<Transform, int>> _prefabNodeIndices = new Dictionary<string, Dictionary<Transform, int>>();
			private string _additionalScene;
			private string _idPrefix = string.Empty;

			/// <summary>
			/// Visits that follow are of an additional scene: their objects at the root record its path, their ids start
			/// with its GUID, and only their hierarchy is collected.
			/// </summary>
			public void BeginAdditionalScene(string path, string guid)
			{
				_additionalScene = path;
				_idPrefix = (string.IsNullOrEmpty(guid) ? path : guid) + "/";
			}

			public void EndAdditionalScene()
			{
				_additionalScene = null;
				_idPrefix = string.Empty;
			}

			/// <summary>The id of an exported scene object, or null for one outside the scene.</summary>
			public string GetId(GameObject gameObject)
			{
				return _ids.TryGetValue(gameObject, out var id) ? id : null;
			}

			public void Visit(GameObject gameObject, string parentId)
			{
				if (gameObject.activeSelf == false)
				{
					InactiveObjectCount++;
				}

				if (gameObject.activeInHierarchy && _additionalScene == null)
				{
					CollectComponents(gameObject);
				}

				CountReflectionProbes(gameObject);
				var prefabPath = PrefabUtility.IsAnyPrefabInstanceRoot(gameObject)
					? PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(gameObject)
					: null;
				if (string.IsNullOrEmpty(prefabPath) == false && TryGetPrefabNodeIndices(prefabPath, out var indices))
				{
					var placement = CreatePlacement(gameObject, prefabPath);
					placement.Id = Assign(gameObject);
					placement.ParentId = parentId;
					placement.Scene = parentId == null ? _additionalScene : null;
					PrefabInstances.Add(placement);
					VisitInstance(placement, gameObject.transform, -1, indices);
					return;
				}

				if (PrefabUtility.IsPrefabAssetMissing(gameObject))
				{
					Warnings.Add($"'{NodeComponentWriter.GetPath(gameObject)}' is an instance of a missing prefab; it is exported as a loose object.");
				}

				var id = Assign(gameObject);
				SceneObjects.Add(new SceneObject
				{
					GameObject = gameObject,
					Id = id,
					ParentId = parentId,
					Scene = parentId == null ? _additionalScene : null
				});
				foreach (Transform child in gameObject.transform)
				{
					Visit(child.gameObject, id);
				}
			}

			/// <summary>
			/// Adds the instance's objects that come from its prefab as nodes. Anything else below it was added to the
			/// instance, and is visited as an object of its own under the node it hangs from.
			/// </summary>
			private void VisitInstance(PrefabPlacement placement, Transform transform, int parent, Dictionary<Transform, int> indices)
			{
				var gameObject = transform.gameObject;
				var source = PrefabUtility.GetCorrespondingObjectFromSource(transform);
				var isAdded = parent >= 0 && PrefabUtility.IsAddedGameObjectOverride(gameObject);
				if (parent >= 0 && (isAdded || source == null || indices.TryGetValue(source, out _) == false))
				{
					Visit(gameObject, placement.Nodes[parent].Id);
					return;
				}

				if (parent >= 0)
				{
					if (gameObject.activeSelf == false)
					{
						InactiveObjectCount++;
					}

					CountReflectionProbes(gameObject);
				}

				var node = new InstanceNode
				{
					GameObject = gameObject,
					Id = parent >= 0 ? Assign(gameObject) : placement.Id,
					PrefabNode = source != null && indices.TryGetValue(source, out var index) ? index : 0,
					Parent = parent
				};
				var nodeIndex = placement.Nodes.Count;
				placement.Nodes.Add(node);
				foreach (Transform child in transform)
				{
					VisitInstance(placement, child, nodeIndex, indices);
				}
			}

			/// <summary>
			/// Gives the object its export id: Unity's own id for it, its <see cref="GlobalObjectId"/>'s file id together
			/// with the file id of the prefab instance it is part of, if any. It stays the same from one export to the
			/// next however the scene around the object changes, so the entities an importer derives from it keep their
			/// ids too. An object without one, which only an unsaved scene has, is numbered instead. In an additional
			/// scene the id starts with that scene's GUID, since file ids are only unique within one file.
			/// </summary>
			private string Assign(GameObject gameObject)
			{
				var globalId = GlobalObjectId.GetGlobalObjectIdSlow(gameObject);
				var id = _idPrefix + (globalId.targetObjectId != 0
					? "g" + globalId.targetObjectId.ToString("x", System.Globalization.CultureInfo.InvariantCulture) +
					  "_" + globalId.targetPrefabId.ToString("x", System.Globalization.CultureInfo.InvariantCulture)
					: "s" + _ids.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
				if (_assigned.Add(id) == false)
				{
					id += "_" + _ids.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
					_assigned.Add(id);
				}

				_ids.Add(gameObject, id);

				return id;
			}

			/// <summary>The prefab's transforms by node index, in the order the prefab export writes its nodes.</summary>
			private bool TryGetPrefabNodeIndices(string prefabPath, out Dictionary<Transform, int> indices)
			{
				if (_prefabNodeIndices.TryGetValue(prefabPath, out indices))
				{
					return indices != null;
				}

				var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
				if (prefab == null)
				{
					Warnings.Add($"Prefab '{prefabPath}' could not be loaded; its instances are exported as loose objects.");
					_prefabNodeIndices.Add(prefabPath, null);
					return false;
				}

				var transforms = new List<Transform>();
				PrefabAssetExporter.Collect(prefab.transform, transforms);
				indices = new Dictionary<Transform, int>();
				for (var i = 0; i < transforms.Count; i++)
				{
					indices.Add(transforms[i], i);
				}

				_prefabNodeIndices.Add(prefabPath, indices);

				return true;
			}

			private void CountReflectionProbes(GameObject gameObject)
			{
				foreach (var component in gameObject.GetComponents<Component>())
				{
					if (component is ReflectionProbe ||
					    (component != null && component.GetType().FullName == "UnityEngine.Rendering.HighDefinition.PlanarReflectionProbe"))
					{
						ReflectionProbeCount++;
					}
				}
			}

			private void CollectComponents(GameObject gameObject)
			{
				if (gameObject.TryGetComponent<Terrain>(out var terrain) && terrain.enabled && terrain.terrainData != null)
				{
					Terrains.Add(terrain);
				}

				if (gameObject.TryGetComponent<Light>(out var light) && light.enabled)
				{
					Lights.Add(light);
				}

				if (gameObject.TryGetComponent<Camera>(out var camera) && camera.enabled)
				{
					Cameras.Add(camera);
				}

				if (PrefabUtility.IsPartOfPrefabInstance(gameObject) == false &&
				    gameObject.TryGetComponent<MeshRenderer>(out var renderer) &&
				    gameObject.TryGetComponent<MeshFilter>(out var filter))
				{
					if (IsWaterSurface(renderer))
					{
						// A water tool may split a surface into parts under the object holding all of it, with only
						// the parts enabled. The whole surface is exported once, from the outermost object.
						if (HasWaterAncestor(gameObject.transform) == false && filter.sharedMesh != null && filter.sharedMesh.isReadable)
						{
							WaterSurfaces.Add(renderer);
						}
					}
					else if (renderer.enabled)
					{
						MeshObjects.Add(renderer);
					}
				}
			}

			/// <summary>A renderer drawn with a water shader, by the shader's name.</summary>
			public static bool IsWaterSurface(MeshRenderer renderer)
			{
				var material = renderer.sharedMaterial;

				return material != null &&
				       material.shader != null &&
				       material.shader.name.IndexOf("/Water/", StringComparison.OrdinalIgnoreCase) >= 0;
			}

			private static bool HasWaterAncestor(Transform transform)
			{
				for (var parent = transform.parent; parent != null; parent = parent.parent)
				{
					if (parent.TryGetComponent<MeshRenderer>(out var renderer) && IsWaterSurface(renderer))
					{
						return true;
					}
				}

				return false;
			}

			/// <summary>
			/// Records the instance's overrides: the objects it modifies, the components it adds and removes, which the
			/// export marks on its nodes, and a count per kind beyond its root transform for the import's report.
			/// </summary>
			private PrefabPlacement CreatePlacement(GameObject root, string prefabPath)
			{
				var placement = new PrefabPlacement
				{
					Root = root,
					PrefabPath = prefabPath
				};
				var kinds = new HashSet<string>();
				foreach (var objectOverride in PrefabUtility.GetObjectOverrides(root, false))
				{
					var instanceObject = objectOverride.instanceObject;
					if (instanceObject == null)
					{
						continue;
					}

					placement.Overrides.Modified.Add(instanceObject);
					if (instanceObject is Transform transform && transform.gameObject == root)
					{
						continue;
					}

					if (instanceObject is GameObject gameObject && gameObject == root)
					{
						continue;
					}

					placement.OverrideCount++;
					kinds.Add("modified " + instanceObject.GetType().Name);
				}

				foreach (var added in PrefabUtility.GetAddedComponents(root))
				{
					placement.OverrideCount++;
					kinds.Add("added " + added.instanceComponent.GetType().Name);
					placement.Overrides.Added.Add(added.instanceComponent);
				}

				foreach (var removed in PrefabUtility.GetRemovedComponents(root))
				{
					placement.OverrideCount++;
					var typeName = removed.assetComponent != null ? removed.assetComponent.GetType().Name : "missing component";
					kinds.Add("removed " + typeName);
					if (removed.containingInstanceGameObject == null)
					{
						continue;
					}

					if (placement.Overrides.Removed.TryGetValue(removed.containingInstanceGameObject, out var list) == false)
					{
						list = new List<string>();
						placement.Overrides.Removed.Add(removed.containingInstanceGameObject, list);
					}

					list.Add(removed.assetComponent != null ? removed.assetComponent.GetType().FullName : typeName);
				}

				foreach (var added in PrefabUtility.GetAddedGameObjects(root))
				{
					placement.OverrideCount++;
					kinds.Add("added GameObject");
				}

				placement.OverrideKinds.AddRange(kinds.OrderBy(kind => kind, StringComparer.Ordinal));

				return placement;
			}
		}
	}
}
