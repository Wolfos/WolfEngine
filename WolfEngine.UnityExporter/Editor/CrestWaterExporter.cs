using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace WolfEngine.UnityExporter
{
	/// <summary>
	/// Writes the water a scene draws with Crest 4 (Wave Harmonic's ocean system): the ocean, the splines that raise its
	/// surface into rivers and lakes, and the inputs and wave spectra on them. Crest is a package of its own, so it is read
	/// by type name and serialized field, and a project without it writes an empty section.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Crest draws one surface everywhere, at the ocean's sea level. A spline with a height input sets the water level
	/// over a ribbon along it, each point at its own height and the ribbon <c>radius × radiusMultiplier</c> wide; a flow
	/// input moves the water along it at each point's flow velocity, a foam input adds each point's foam amount, and a
	/// wave shape on the spline adds local waves, weighted per point. Terrain hides the surface wherever it is higher.
	/// </para>
	/// <para>
	/// Section <c>crestWater</c>: <c>ocean</c> (null without one), <c>waves[]</c> (wave shapes not on a spline, which
	/// move the whole ocean), <c>splines[]</c> and <c>spectra[]</c>. Each spline has its points in world space, in the
	/// order Crest reads them (active <c>SplinePoint</c>s below the spline), with the per-point data each one has; a value
	/// a point lacks is left out, and Crest then uses the input's default. Ids match the scene objects' ids.
	/// </para>
	/// </remarks>
	public static class CrestWaterExporter
	{
		public const int FormatVersion = 1;

		private const string SplineType = "Crest.Spline.Spline";
		private const string SplinePointType = "Crest.Spline.SplinePoint";
		private const string OceanRendererType = "Crest.OceanRenderer";

		private static readonly string[] OceanColorProperties =
		{
			"_ScatterColourBase",
			"_ScatterColourShallow",
			"_DepthFogDensity",
			"_FoamBubbleColor"
		};

		private static readonly string[] OceanFloatProperties =
		{
			"_NormalsStrength",
			"_NormalsStrengthOverall",
			"_NormalsScale",
			"_Smoothness",
			"_SmoothnessFar",
			"_FoamScale",
			"_RefractionStrength"
		};

		private static readonly string[] OceanTextureProperties =
		{
			"_TextureNormals",
			"_TextureFoam"
		};

		/// <summary>Writes <paramref name="scene"/>'s Crest water as the object <paramref name="name"/>.</summary>
		/// <returns>How many splines and oceans were written.</returns>
		public static (int Splines, int Oceans) Write(ExportJsonWriter json, string name, Scene scene)
		{
			var components = new List<Component>();
			foreach (var root in scene.GetRootGameObjects())
			{
				foreach (var component in root.GetComponentsInChildren<Component>(true))
				{
					if (component == null)
					{
						continue;
					}

					var typeName = component.GetType().FullName;
					if (typeName != null &&
						typeName.StartsWith("Crest.", StringComparison.Ordinal))
					{
						components.Add(component);
					}
				}
			}

			var spectra = new List<UnityEngine.Object>();
			var oceans = components.Where(component => component.GetType().FullName == OceanRendererType).ToList();
			var splines = components.Where(component => component.GetType().FullName == SplineType).ToList();
			var globalWaves = components
				.Where(component => IsWaveShape(component) && HasComponent(component.gameObject, SplineType) == false)
				.ToList();

			json.BeginObject(name);
			json.Write("formatVersion", FormatVersion);
			var ocean = oceans.FirstOrDefault(IsActive) ?? oceans.FirstOrDefault();
			if (ocean != null)
			{
				WriteOcean(json, ocean);
			}
			else
			{
				json.Write("ocean", (string)null);
			}

			json.BeginArray("waves");
			foreach (var shape in globalWaves)
			{
				json.BeginObject();
				WriteInput(json, shape, spectra);
				json.EndObject();
			}

			json.EndArray();

			json.BeginArray("splines");
			foreach (var spline in splines)
			{
				WriteSpline(json, spline, components, spectra);
			}

			json.EndArray();

			json.BeginArray("spectra");
			foreach (var spectrum in spectra)
			{
				WriteSpectrum(json, spectrum);
			}

			json.EndArray();
			json.EndObject();

			return (splines.Count, oceans.Count);
		}

		/// <summary>
		/// Writes the Crest water of other scenes to <paramref name="outputFile"/>, for scenes a game loads together with
		/// one it exports, such as streamed chunks of an open world: <c>{formatVersion, scenes: [{scenePath,
		/// crestWater}]}</c>, a scene for each that has Crest water. Scenes not open are opened additively and closed again;
		/// a scene whose file names no Crest spline or ocean script is not opened.
		/// </summary>
		/// <returns>A summary of what was written.</returns>
		public static string ExportScenes(IReadOnlyList<string> scenePaths, string outputFile)
		{
			if (scenePaths == null)
			{
				throw new ArgumentNullException(nameof(scenePaths));
			}

			var scriptGuids = FindScriptGuids(SplineType, OceanRendererType);
			var json = new ExportJsonWriter();
			json.BeginObject();
			json.Write("formatVersion", FormatVersion);
			json.BeginArray("scenes");
			var sceneCount = 0;
			var splineCount = 0;
			foreach (var scenePath in scenePaths)
			{
				var text = File.ReadAllText(scenePath);
				if (scriptGuids.Count > 0 && scriptGuids.Any(guid => text.Contains(guid)) == false)
				{
					continue;
				}

				var scene = SceneManager.GetSceneByPath(scenePath);
				var opened = scene.IsValid() == false || scene.isLoaded == false;
				if (opened)
				{
					scene = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
				}

				try
				{
					var probe = new ExportJsonWriter();
					probe.BeginObject();
					var counts = Write(probe, "crestWater", scene);
					if (counts.Splines + counts.Oceans == 0)
					{
						continue;
					}

					json.BeginObject();
					json.Write("scenePath", scenePath);
					Write(json, "crestWater", scene);
					json.EndObject();
					sceneCount++;
					splineCount += counts.Splines;
				}
				finally
				{
					if (opened)
					{
						EditorSceneManager.CloseScene(scene, true);
					}
				}
			}

			json.EndArray();
			json.EndObject();
			Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outputFile)));
			json.Save(outputFile);

			return $"{splineCount} Crest splines from {sceneCount} of {scenePaths.Count} scenes, written to {outputFile}";
		}

		private static void WriteOcean(ExportJsonWriter json, Component ocean)
		{
			var serialized = new SerializedObject(ocean);
			json.BeginObject("ocean");
			json.Write("id", GetId(ocean.gameObject));
			json.Write("name", ocean.gameObject.name);
			json.Write("path", NodeComponentWriter.GetPath(ocean.gameObject));
			json.Write("active", IsActive(ocean));
			json.Write("seaLevel", ocean.transform.position.y);
			json.Write("globalWindSpeedKmh", GetFloat(serialized, "_globalWindSpeed", 10.0f));
			var material = GetObject(serialized, "_material") as Material;
			json.Write("material", material != null ? AssetDatabase.GetAssetPath(material) : null);
			if (material != null)
			{
				WriteOceanMaterial(json, material);
			}

			json.EndObject();
		}

		/// <summary>The Crest ocean material's colours (linear), floats and textures that a water material can use.</summary>
		private static void WriteOceanMaterial(ExportJsonWriter json, Material material)
		{
			json.BeginObject("materialProperties");
			foreach (var name in OceanColorProperties)
			{
				if (material.HasProperty(name))
				{
					json.Write(name, material.GetColor(name).linear);
				}
			}

			foreach (var name in OceanFloatProperties)
			{
				if (material.HasProperty(name))
				{
					json.Write(name, material.GetFloat(name));
				}
			}

			foreach (var name in OceanTextureProperties)
			{
				if (material.HasProperty(name) && material.GetTexture(name) is Texture texture)
				{
					var path = AssetDatabase.GetAssetPath(texture);
					json.Write(name, string.IsNullOrEmpty(path) ? null : path);
				}
			}

			json.EndObject();
		}

		private static void WriteSpline(ExportJsonWriter json, Component spline, List<Component> components, List<UnityEngine.Object> spectra)
		{
			var serialized = new SerializedObject(spline);
			json.BeginObject();
			json.Write("id", GetId(spline.gameObject));
			json.Write("name", spline.gameObject.name);
			json.Write("path", NodeComponentWriter.GetPath(spline.gameObject));
			json.Write("active", IsActive(spline));
			json.Write("closed", GetBool(serialized, "_closed"));
			json.Write("offset", GetEnumName(serialized, "_offset", "Center"));
			json.Write("radius", GetFloat(serialized, "_radius", 20.0f));
			json.Write("subdivisions", GetInt(serialized, "_subdivisions", 1));

			json.BeginArray("inputs");
			foreach (var input in components)
			{
				if (input.gameObject != spline.gameObject || input == spline || GetInputKind(input) == null)
				{
					continue;
				}

				json.BeginObject();
				WriteInput(json, input, spectra);
				json.EndObject();
			}

			json.EndArray();

			// As Crest reads them: active spline points below the spline, in hierarchy order.
			var pointType = spline.GetType().Assembly.GetType(SplinePointType);
			var points = pointType != null ? spline.GetComponentsInChildren(pointType, false) : new Component[0];
			json.BeginArray("points");
			foreach (var point in points)
			{
				json.BeginObject();
				json.Write("position", point.transform.position);
				foreach (var data in point.GetComponents<Component>())
				{
					WritePointData(json, data);
				}

				json.EndObject();
			}

			json.EndArray();
			json.EndObject();
		}

		private static void WritePointData(ExportJsonWriter json, Component data)
		{
			if (data == null)
			{
				return;
			}

			var serialized = new SerializedObject(data);
			switch (data.GetType().FullName)
			{
				case "Crest.SplinePointData":
					json.Write("radiusMultiplier", GetFloat(serialized, "_radiusMultiplier", 1.0f));
					break;

				case "Crest.SplinePointDataFlow":
					json.Write("flowVelocity", GetFloat(serialized, "_flowVelocity", 2.0f));
					break;

				case "Crest.SplinePointDataFoam":
					json.Write("foamAmount", GetFloat(serialized, "_foamAmount", 1.0f));
					break;

				case "Crest.SplinePointDataWaves":
					json.Write("waveWeight", GetFloat(serialized, "_weight", 1.0f));
					break;
			}
		}

		/// <summary>
		/// An input or wave shape: its kind (<c>height</c>, <c>flow</c>, <c>foam</c>, <c>waves</c> or <c>other</c>), whether
		/// it is on, the spline settings it overrides, and for wave shapes the spectrum, weight, heading and wind.
		/// </summary>
		private static void WriteInput(ExportJsonWriter json, Component input, List<UnityEngine.Object> spectra)
		{
			var serialized = new SerializedObject(input);
			json.Write("type", input.GetType().FullName);
			json.Write("kind", GetInputKind(input) ?? "other");
			json.Write("enabled", IsActive(input));
			json.Write("overrideSplineSettings", GetBool(serialized, "_overrideSplineSettings"));
			json.Write("radius", GetFloat(serialized, "_radius", 20.0f));
			json.Write("featherWidth", GetFloat(serialized, "_featherWidth", 0.0f));
			if (IsWaveShape(input) == false)
			{
				return;
			}

			var spectrum = GetObject(serialized, "_spectrum");
			if (spectrum != null && spectra.Contains(spectrum) == false)
			{
				spectra.Add(spectrum);
			}

			json.Write("spectrum", spectrum != null ? AssetDatabase.GetAssetPath(spectrum) : null);
			json.Write("weight", GetFloat(serialized, "_weight", 1.0f));
			json.Write("blendMode", GetEnumName(serialized, "_blendMode", null));
			json.Write("headingDegrees", GetFloat(serialized, "_waveDirectionHeadingAngle", 0.0f));
			json.Write("overrideGlobalWindSpeed", GetBool(serialized, "_overrideGlobalWindSpeed"));
			json.Write("windSpeedKmh", GetFloat(serialized, "_windSpeed", 20.0f));
		}

		/// <summary>A wave spectrum: log10 power per octave from 0.0625 m up, which octaves are off, and its scales.</summary>
		private static void WriteSpectrum(ExportJsonWriter json, UnityEngine.Object spectrum)
		{
			var serialized = new SerializedObject(spectrum);
			json.BeginObject();
			json.Write("path", AssetDatabase.GetAssetPath(spectrum));
			json.WriteFloatArray("powerLog", GetFloats(serialized, "_powerLog"));
			json.WriteInts("powerDisabled", GetBools(serialized, "_powerDisabled").Select(value => value ? 1 : 0).ToArray());
			json.WriteFloatArray("chopScales", GetFloats(serialized, "_chopScales"));
			json.Write("multiplier", GetFloat(serialized, "_multiplier", 1.0f));
			json.Write("gravityScale", GetFloat(serialized, "_gravityScale", 1.0f));
			json.Write("smallWavelengthMultiplier", GetFloat(serialized, "_smallWavelengthMultiplier", 1.0f));
			json.Write("chop", GetFloat(serialized, "_chop", 1.6f));
			json.Write("waveDirectionVariance", GetFloat(serialized, "_waveDirectionVariance", 90.0f));
			json.EndObject();
		}

		private static string GetInputKind(Component component)
		{
			switch (component.GetType().FullName)
			{
				case "Crest.RegisterHeightInput":
					return "height";

				case "Crest.RegisterFlowInput":
					return "flow";

				case "Crest.RegisterFoamInput":
					return "foam";

				case "Crest.ShapeFFT":
				case "Crest.ShapeGerstner":
				case "Crest.ShapeGerstnerBatched":
				case "Crest.RegisterAnimWavesInput":
					return "waves";

				case "Crest.RegisterDynWavesInput":
				case "Crest.RegisterClipSurfaceInput":
				case "Crest.RegisterAlbedoInput":
				case "Crest.RegisterSeaFloorDepthInput":
					return "other";

				default:
					return null;
			}
		}

		private static bool IsWaveShape(Component component)
		{
			var type = component.GetType().FullName;

			return type == "Crest.ShapeFFT" || type == "Crest.ShapeGerstner" || type == "Crest.ShapeGerstnerBatched";
		}

		private static bool HasComponent(GameObject gameObject, string typeName)
		{
			return gameObject.GetComponents<Component>().Any(component => component != null && component.GetType().FullName == typeName);
		}

		private static bool IsActive(Component component)
		{
			if (component.gameObject.activeInHierarchy == false)
			{
				return false;
			}

			return component is Behaviour behaviour ? behaviour.enabled : true;
		}

		/// <summary>The scene exporter's id for an object: its <see cref="GlobalObjectId"/>'s file id and prefab id.</summary>
		private static string GetId(GameObject gameObject)
		{
			var globalId = GlobalObjectId.GetGlobalObjectIdSlow(gameObject);
			if (globalId.targetObjectId == 0)
			{
				return null;
			}

			return "g" + globalId.targetObjectId.ToString("x", CultureInfo.InvariantCulture) +
			       "_" + globalId.targetPrefabId.ToString("x", CultureInfo.InvariantCulture);
		}

		/// <summary>The asset GUIDs of the scripts of the named types, to find scene files that use them.</summary>
		private static List<string> FindScriptGuids(params string[] typeNames)
		{
			var guids = new List<string>();
			foreach (var script in MonoImporter.GetAllRuntimeMonoScripts())
			{
				var type = script != null ? script.GetClass() : null;
				if (type == null || typeNames.Contains(type.FullName) == false)
				{
					continue;
				}

				if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(script, out var guid, out long _))
				{
					guids.Add(guid);
				}
			}

			return guids;
		}

		private static float GetFloat(SerializedObject serialized, string name, float fallback)
		{
			var property = serialized.FindProperty(name);

			return property != null && property.propertyType == SerializedPropertyType.Float ? property.floatValue : fallback;
		}

		private static int GetInt(SerializedObject serialized, string name, int fallback)
		{
			var property = serialized.FindProperty(name);

			return property != null && property.propertyType == SerializedPropertyType.Integer ? property.intValue : fallback;
		}

		private static bool GetBool(SerializedObject serialized, string name)
		{
			var property = serialized.FindProperty(name);

			return property != null && property.propertyType == SerializedPropertyType.Boolean && property.boolValue;
		}

		private static string GetEnumName(SerializedObject serialized, string name, string fallback)
		{
			var property = serialized.FindProperty(name);
			if (property == null || property.propertyType != SerializedPropertyType.Enum)
			{
				return fallback;
			}

			var index = property.enumValueIndex;

			return index >= 0 && index < property.enumNames.Length ? property.enumNames[index] : fallback;
		}

		private static UnityEngine.Object GetObject(SerializedObject serialized, string name)
		{
			var property = serialized.FindProperty(name);

			return property != null && property.propertyType == SerializedPropertyType.ObjectReference ? property.objectReferenceValue : null;
		}

		private static float[] GetFloats(SerializedObject serialized, string name)
		{
			var property = serialized.FindProperty(name);
			if (property == null || property.isArray == false)
			{
				return new float[0];
			}

			var values = new float[property.arraySize];
			for (var i = 0; i < values.Length; i++)
			{
				values[i] = property.GetArrayElementAtIndex(i).floatValue;
			}

			return values;
		}

		private static bool[] GetBools(SerializedObject serialized, string name)
		{
			var property = serialized.FindProperty(name);
			if (property == null || property.isArray == false)
			{
				return new bool[0];
			}

			var values = new bool[property.arraySize];
			for (var i = 0; i < values.Length; i++)
			{
				values[i] = property.GetArrayElementAtIndex(i).boolValue;
			}

			return values;
		}
	}
}
