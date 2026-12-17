using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace WolfEngine.UnityExporter
{
	/// <summary>
	/// What a prefab instance changed on one of its objects, as Unity records it, so the import can apply only that over
	/// the converted prefab.
	/// </summary>
	internal sealed class InstanceOverrides
	{
		/// <summary>The instance's objects (components, GameObjects, transforms) with property overrides.</summary>
		public readonly HashSet<Object> Modified = new HashSet<Object>();

		/// <summary>Components added to the instance that its prefab does not have.</summary>
		public readonly HashSet<Component> Added = new HashSet<Component>();

		/// <summary>Per GameObject of the instance, the type names of the prefab's components it removed.</summary>
		public readonly Dictionary<GameObject, List<string>> Removed = new Dictionary<GameObject, List<string>>();
	}

	/// <summary>
	/// Writes the components of one exported node that the import converts or hands to a game's converters: game
	/// components, colliders, the rigidbody, a light and an HDRP local volumetric fog. Prefab nodes, prefab instance nodes
	/// and loose scene objects all go through here, so the three carry the same members.
	/// </summary>
	/// <remarks>
	/// Members written on the node:
	/// <list type="bullet">
	/// <item><c>tag</c> and <c>layer</c> of the GameObject.</item>
	/// <item><c>components[]</c>: every MonoBehaviour that is not Unity's own, as <c>{type, enabled, overridden, added, fields}</c>
	/// with <c>fields</c> from <see cref="SerializedFieldWriter"/>.</item>
	/// <item><c>colliders[]</c>: <c>{type: Box|Sphere|Capsule|Mesh, enabled, isTrigger, center, layer, size, radius, height,
	/// direction, mesh, convex, meshBounds, overridden, added}</c>, the shape members each type has.</item>
	/// <item><c>rigidbody</c>: <c>{mass, isKinematic, useGravity, overridden, added}</c>.</item>
	/// <item><c>light</c>: <c>{type, enabled, color, intensity, intensityUnit, lightUnit, useColorTemperature, colorTemperature,
	/// range, spotAngle, innerSpotAngle, areaSize, shadows, overridden, added}</c>. <c>intensity</c> is <c>Light.intensity</c>,
	/// which HDRP keeps in the type's native unit (<c>intensityUnit</c>: candela for punctual lights, lux for directional
	/// and nits for area lights); <c>lightUnit</c> is the unit the inspector shows it in.</item>
	/// <item><c>fogVolume</c>: an HDRP <c>LocalVolumetricFog</c>'s <c>{enabled, size, albedo, meanFreePath, positiveFade,
	/// negativeFade, blendingMode, distanceFadeStart, distanceFadeEnd, anisotropy, hasMask, overridden, added}</c>. The
	/// fades are fractions of the size, per axis, as HDRP keeps them.</item>
	/// <item><c>otherComponents[]</c>: the type names of every other component, so the import can report them.</item>
	/// </list>
	/// <c>overridden</c> and <c>added</c> are only written true, on prefab instance nodes, where the instance changed or
	/// added that component.
	/// </remarks>
	internal sealed class NodeComponentWriter
	{
		private const string LocalVolumetricFogType = "UnityEngine.Rendering.HighDefinition.LocalVolumetricFog";
		private const string PlanarReflectionProbeType = "UnityEngine.Rendering.HighDefinition.PlanarReflectionProbe";

		/// <summary>Unity components that only carry render pipeline settings of a component the export already reads.</summary>
		private static readonly HashSet<string> CompanionTypes = new HashSet<string>(StringComparer.Ordinal)
		{
			"UnityEngine.Rendering.HighDefinition.HDAdditionalLightData",
			"UnityEngine.Rendering.HighDefinition.HDAdditionalCameraData",
			"UnityEngine.Rendering.HighDefinition.HDAdditionalReflectionData"
		};

		private readonly PrefabAssetExporter _assets;

		public NodeComponentWriter(PrefabAssetExporter assets)
		{
			_assets = assets ?? throw new ArgumentNullException(nameof(assets));
		}

		public List<string> Warnings { get; } = new List<string>();

		/// <summary>Reflection probes on the nodes written, which the import skips since DDGI lights the scene.</summary>
		public int ReflectionProbeCount { get; private set; }

		public int GameComponentCount { get; private set; }

		public int MissingScriptCount { get; private set; }

		/// <summary>
		/// Writes <paramref name="gameObject"/>'s components as members of the open node object. Components handled
		/// elsewhere (<paramref name="handledElsewhere"/>, such as the renderer) are neither written nor listed.
		/// </summary>
		/// <param name="sceneObjectId">Ids of the nodes a reference may point at; see <see cref="SerializedFieldWriter.Write"/>.</param>
		/// <param name="overrides">The instance's overrides, for a prefab instance node; null otherwise.</param>
		public void Write(
			ExportJsonWriter json,
			GameObject gameObject,
			Func<GameObject, string> sceneObjectId,
			InstanceOverrides overrides,
			Func<Component, bool> handledElsewhere)
		{
			if (gameObject.CompareTag("Untagged") == false)
			{
				json.Write("tag", gameObject.tag);
			}

			json.Write("layer", gameObject.layer);

			var gameComponents = new List<MonoBehaviour>();
			var colliders = new List<Collider>();
			var others = new List<string>();
			Rigidbody rigidbody = null;
			Light light = null;
			Component fog = null;
			foreach (var component in gameObject.GetComponents<Component>())
			{
				if (component == null)
				{
					MissingScriptCount++;
					Warnings.Add($"'{GetPath(gameObject)}' has a missing script.");
					continue;
				}

				if (component is Transform || handledElsewhere(component))
				{
					continue;
				}

				var typeName = component.GetType().FullName;
				if (component is Collider collider)
				{
					if (collider is BoxCollider || collider is SphereCollider || collider is CapsuleCollider || collider is MeshCollider)
					{
						colliders.Add(collider);
					}
					else
					{
						others.Add(component.GetType().Name);
					}
				}
				else if (component is Rigidbody body)
				{
					rigidbody = body;
				}
				else if (component is Light lightComponent)
				{
					light = lightComponent;
				}
				else if (typeName == LocalVolumetricFogType)
				{
					fog = component;
				}
				else if (component is ReflectionProbe || typeName == PlanarReflectionProbeType)
				{
					ReflectionProbeCount++;
					others.Add(component.GetType().Name);
				}
				else if (component is MonoBehaviour behaviour && IsGameComponent(behaviour))
				{
					gameComponents.Add(behaviour);
				}
				else if (CompanionTypes.Contains(typeName) == false)
				{
					others.Add(component.GetType().Name);
				}
			}

			json.BeginArray("components");
			foreach (var behaviour in gameComponents)
			{
				WriteGameComponent(json, behaviour, sceneObjectId, overrides);
			}

			json.EndArray();

			json.BeginArray("colliders");
			foreach (var collider in colliders)
			{
				WriteCollider(json, collider, overrides);
			}

			json.EndArray();

			if (rigidbody != null)
			{
				WriteRigidbody(json, rigidbody, overrides);
			}

			if (light != null)
			{
				WriteLight(json, light, overrides);
			}

			if (fog != null)
			{
				WriteFogVolume(json, fog, overrides);
			}

			if (overrides != null && overrides.Removed.TryGetValue(gameObject, out var removed))
			{
				json.WriteStrings("removedComponents", removed);
			}

			json.WriteStrings("otherComponents", others.Distinct().ToArray());
		}

		/// <summary>A MonoBehaviour that is not part of Unity or one of its packages, whose assemblies are all named Unity*.</summary>
		public static bool IsGameComponent(MonoBehaviour behaviour)
		{
			var assembly = behaviour.GetType().Assembly.GetName().Name;

			return assembly.StartsWith("Unity", StringComparison.Ordinal) == false;
		}

		private void WriteGameComponent(
			ExportJsonWriter json,
			MonoBehaviour behaviour,
			Func<GameObject, string> sceneObjectId,
			InstanceOverrides overrides)
		{
			GameComponentCount++;
			json.BeginObject();
			json.Write("type", behaviour.GetType().FullName);
			json.Write("enabled", behaviour.enabled);
			WriteOverrideFlags(json, behaviour, overrides);
			SerializedFieldWriter.Write(json, "fields", behaviour, Warnings, null, sceneObjectId);
			json.EndObject();
		}

		private void WriteCollider(ExportJsonWriter json, Collider collider, InstanceOverrides overrides)
		{
			json.BeginObject();
			json.Write("enabled", collider.enabled);
			json.Write("isTrigger", collider.isTrigger);
			json.Write("layer", collider.gameObject.layer);
			WriteOverrideFlags(json, collider, overrides);
			switch (collider)
			{
				case BoxCollider box:
					json.Write("type", "Box");
					json.Write("center", box.center);
					json.Write("size", box.size);
					break;

				case SphereCollider sphere:
					json.Write("type", "Sphere");
					json.Write("center", sphere.center);
					json.Write("radius", sphere.radius);
					break;

				case CapsuleCollider capsule:
					json.Write("type", "Capsule");
					json.Write("center", capsule.center);
					json.Write("radius", capsule.radius);
					json.Write("height", capsule.height);
					json.Write("direction", capsule.direction);
					break;

				case MeshCollider meshCollider:
					json.Write("type", "Mesh");
					json.Write("center", Vector3.zero);
					json.Write("convex", meshCollider.convex);
					var mesh = meshCollider.sharedMesh;
					json.Write("mesh", mesh != null ? _assets.RegisterMesh(mesh) : null);
					if (mesh != null)
					{
						json.BeginObject("meshBounds");
						json.Write("center", mesh.bounds.center);
						json.Write("size", mesh.bounds.size);
						json.EndObject();
					}
					else
					{
						Warnings.Add($"Mesh collider on '{GetPath(collider.gameObject)}' has no mesh.");
					}

					break;
			}

			json.EndObject();
		}

		private static void WriteRigidbody(ExportJsonWriter json, Rigidbody rigidbody, InstanceOverrides overrides)
		{
			json.BeginObject("rigidbody");
			json.Write("mass", rigidbody.mass);
			json.Write("isKinematic", rigidbody.isKinematic);
			json.Write("useGravity", rigidbody.useGravity);
			WriteOverrideFlags(json, rigidbody, overrides);
			json.EndObject();
		}

		private static void WriteLight(ExportJsonWriter json, Light light, InstanceOverrides overrides)
		{
			json.BeginObject("light");
			json.Write("type", light.type.ToString());
			json.Write("enabled", light.enabled);
			json.Write("color", light.color);
			json.Write("intensity", light.intensity);
			json.Write("intensityUnit", NativeUnit(light.type));
			json.Write("lightUnit", light.lightUnit.ToString());
			json.Write("useColorTemperature", light.useColorTemperature);
			json.Write("colorTemperature", light.colorTemperature);
			json.Write("range", light.range);
			json.Write("spotAngle", light.spotAngle);
			json.Write("innerSpotAngle", light.innerSpotAngle);
			json.Write("areaSize", light.areaSize);
			json.Write("shadows", light.shadows != LightShadows.None);
			WriteOverrideFlags(json, light, overrides);
			json.EndObject();
		}

		/// <summary>The unit HDRP keeps <c>Light.intensity</c> in for a light type (its LightUnitUtils.GetNativeLightUnit).</summary>
		private static string NativeUnit(LightType type)
		{
			switch (type)
			{
				case LightType.Directional:
				case LightType.Box:
					return "Lux";

				case LightType.Rectangle:
				case LightType.Disc:
				case LightType.Tube:
					return "Nits";

				default:
					return "Candela";
			}
		}

		/// <summary>Read through its serialized properties, so the exporter does not depend on HDRP.</summary>
		private static void WriteFogVolume(ExportJsonWriter json, Component fog, InstanceOverrides overrides)
		{
			var enabled = true;
			if (fog is Behaviour behaviour)
			{
				enabled = behaviour.enabled;
			}

			json.BeginObject("fogVolume");
			json.Write("enabled", enabled);
			using (var serialized = new SerializedObject(fog))
			{
				json.Write("size", Vector3Of(serialized, "parameters.size", Vector3.one));
				json.Write("albedo", ColorOf(serialized, "parameters.albedo"));
				json.Write("meanFreePath", FloatOf(serialized, "parameters.meanFreePath", 10.0f));
				json.Write("positiveFade", Vector3Of(serialized, "parameters.positiveFade", Vector3.zero));
				json.Write("negativeFade", Vector3Of(serialized, "parameters.negativeFade", Vector3.zero));
				json.Write("blendingMode", EnumOf(serialized, "parameters.blendingMode"));
				json.Write("distanceFadeStart", FloatOf(serialized, "parameters.distanceFadeStart", 0.0f));
				json.Write("distanceFadeEnd", FloatOf(serialized, "parameters.distanceFadeEnd", 0.0f));
				json.Write("anisotropy", FloatOf(serialized, "parameters.anisotropy", 0.0f));
				var mask = serialized.FindProperty("parameters.volumeMask");
				var material = serialized.FindProperty("parameters.materialMask");
				json.Write(
					"hasMask",
					(mask != null && mask.objectReferenceValue != null) ||
					(material != null && material.objectReferenceValue != null));
			}

			WriteOverrideFlags(json, fog, overrides);
			json.EndObject();
		}

		private static Vector3 Vector3Of(SerializedObject serialized, string path, Vector3 fallback)
		{
			var property = serialized.FindProperty(path);

			return property != null && property.propertyType == SerializedPropertyType.Vector3 ? property.vector3Value : fallback;
		}

		private static Color ColorOf(SerializedObject serialized, string path)
		{
			var property = serialized.FindProperty(path);

			return property != null && property.propertyType == SerializedPropertyType.Color ? property.colorValue : Color.white;
		}

		private static float FloatOf(SerializedObject serialized, string path, float fallback)
		{
			var property = serialized.FindProperty(path);

			return property != null && property.propertyType == SerializedPropertyType.Float ? property.floatValue : fallback;
		}

		private static string EnumOf(SerializedObject serialized, string path)
		{
			var property = serialized.FindProperty(path);
			if (property == null || property.propertyType != SerializedPropertyType.Enum) return null;

			var names = property.enumNames;
			var index = property.enumValueIndex;

			return index >= 0 && index < names.Length ? names[index] : null;
		}

		private static void WriteOverrideFlags(ExportJsonWriter json, Component component, InstanceOverrides overrides)
		{
			if (overrides == null) return;

			if (overrides.Modified.Contains(component))
			{
				json.Write("overridden", true);
			}

			if (overrides.Added.Contains(component))
			{
				json.Write("added", true);
			}
		}

		public static string GetPath(GameObject gameObject)
		{
			var names = new List<string>();
			for (var transform = gameObject.transform; transform != null; transform = transform.parent)
			{
				names.Add(transform.name);
			}

			names.Reverse();

			return string.Join("/", names);
		}
	}
}
