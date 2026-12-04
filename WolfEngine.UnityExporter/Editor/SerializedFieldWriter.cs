using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace WolfEngine.UnityExporter
{
	/// <summary>
	/// Writes an object's serialized fields, as Unity's own serializer sees them, as a JSON object. It reads any
	/// <see cref="Object"/> through <see cref="SerializedObject"/>, so it works for state machine behaviours, components and
	/// scriptable objects alike without knowing their types.
	/// </summary>
	/// <remarks>
	/// Members keep Unity's serialized field names. Values are written as:
	/// <list type="bullet">
	/// <item>numbers, booleans and strings as themselves; integers outside the 32-bit range and non-finite floats as strings;</item>
	/// <item>enums as the name of their value, or as the number when it has no name (flags);</item>
	/// <item>vectors, quaternions, colours and rects as number arrays, and bounds as <c>{center, size}</c>;</item>
	/// <item>object references as <c>{assetPath, key, type}</c>, or null, with the key from <see cref="ExportKeys.ForAsset"/>;</item>
	/// <item>references to a GameObject or component in the same scene or prefab, when the caller names them, as
	/// <c>{sceneObject, type, componentIndex}</c> (see <see cref="Write"/>);</item>
	/// <item>nested serializable classes and structs as objects, and <c>[SerializeReference]</c> values as objects with a <c>$type</c> member;</item>
	/// <item>animation curves as <c>{keys, preWrapMode, postWrapMode}</c> and gradients as <c>{mode, colorKeys, alphaKeys}</c>;</item>
	/// <item>arrays of integers, floats, strings and enums as arrays of those values. Other arrays are arrays of objects, where
	/// an element that is not an object itself (a boolean, a vector or a colour) is wrapped as <c>{value}</c>.</item>
	/// </list>
	/// Unity's bookkeeping fields (<c>m_Script</c>, <c>m_ObjectHideFlags</c>, the prefab links and <c>m_GameObject</c>) and an
	/// empty <c>m_Name</c> are left out.
	/// </remarks>
	public static class SerializedFieldWriter
	{
		private const int MaximumDepth = 16;

		private static readonly HashSet<string> SkippedFields = new HashSet<string>(StringComparer.Ordinal)
		{
			"m_ObjectHideFlags",
			"m_CorrespondingSourceObject",
			"m_PrefabInstance",
			"m_PrefabAsset",
			"m_GameObject",
			"m_Script",
			"m_EditorHideFlags",
			"m_EditorClassIdentifier"
		};

		/// <summary>Writes the serialized fields of <paramref name="target"/> as an object member named <paramref name="name"/>.</summary>
		/// <param name="warnings">Receives a line for every value that could not be written as it is.</param>
		/// <param name="references">When given, receives every object the fields reference, so a caller can export them too.</param>
		/// <param name="sceneObjectId">
		/// When given, returns the export-local id of a GameObject the export writes as a node, or null for one it does
		/// not. A reference to such a GameObject, or to one of its components, is written as
		/// <c>{sceneObject: id, type, componentIndex}</c> instead of as an asset: <c>type</c> is the referenced object's full
		/// type name and <c>componentIndex</c> counts the components of that type before it on the GameObject (-1 for the
		/// GameObject itself). A reference to a scene object the export does not write becomes <c>{sceneObject: null, type}</c>
		/// with a warning.
		/// </param>
		public static void Write(
			ExportJsonWriter json,
			string name,
			Object target,
			ICollection<string> warnings,
			ICollection<Object> references = null,
			Func<GameObject, string> sceneObjectId = null)
		{
			if (json == null) throw new ArgumentNullException(nameof(json));
			if (target == null) throw new ArgumentNullException(nameof(target));
			if (warnings == null) throw new ArgumentNullException(nameof(warnings));

			var context = new WriteContext(target, warnings, references, sceneObjectId);
			json.BeginObject(name);
			using (var serializedObject = new SerializedObject(target))
			{
				var property = serializedObject.GetIterator();
				var enterChildren = true;
				while (property.Next(enterChildren))
				{
					enterChildren = false;
					if (SkippedFields.Contains(property.name))
					{
						continue;
					}

					if (property.name == "m_Name" &&
						property.propertyType == SerializedPropertyType.String &&
						string.IsNullOrEmpty(property.stringValue))
					{
						continue;
					}

					WriteProperty(json, property.name, property, context, 0);
				}
			}

			json.EndObject();
		}

		private static void WriteProperty(ExportJsonWriter json, string name, SerializedProperty property, WriteContext context, int depth)
		{
			if (depth > MaximumDepth)
			{
				context.Warn(property, $"is nested deeper than {MaximumDepth} levels and was left out");
				json.Write(name, (string)null);
				return;
			}

			if (property.isArray && property.propertyType != SerializedPropertyType.String)
			{
				WriteArray(json, name, property, context, depth);
				return;
			}

			if (property.isFixedBuffer)
			{
				context.Warn(property, "is a fixed buffer, which is not exported");
				json.Write(name, (string)null);
				return;
			}

			switch (property.propertyType)
			{
				case SerializedPropertyType.Generic:
					WriteChildren(json, name, property, context, depth);
					break;

				case SerializedPropertyType.ManagedReference:
					WriteManagedReference(json, name, property, context, depth);
					break;

				case SerializedPropertyType.ObjectReference:
				case SerializedPropertyType.ExposedReference:
					json.BeginObject(name);
					WriteReferenceMembers(json, property, context);
					json.EndObject();
					break;

				case SerializedPropertyType.AnimationCurve:
					WriteAnimationCurve(json, name, property.animationCurveValue);
					break;

				case SerializedPropertyType.Gradient:
					WriteGradient(json, name, property.gradientValue);
					break;

				case SerializedPropertyType.Bounds:
					json.BeginObject(name);
					json.Write("center", property.boundsValue.center);
					json.Write("size", property.boundsValue.size);
					json.EndObject();
					break;

				case SerializedPropertyType.BoundsInt:
					json.BeginObject(name);
					json.WriteInts("position", ToInts(property.boundsIntValue.position));
					json.WriteInts("size", ToInts(property.boundsIntValue.size));
					json.EndObject();
					break;

				default:
					if (IsValue(property.propertyType))
					{
						WriteValue(json, name, property, context);
					}
					else
					{
						context.Warn(property, $"has the unsupported serialized type '{property.type}'");
						json.Write(name, (string)null);
					}

					break;
			}
		}

		/// <summary>Whether a property of this type is a single value rather than an object.</summary>
		private static bool IsValue(SerializedPropertyType type)
		{
			switch (type)
			{
				case SerializedPropertyType.Integer:
				case SerializedPropertyType.Boolean:
				case SerializedPropertyType.Float:
				case SerializedPropertyType.String:
				case SerializedPropertyType.Character:
				case SerializedPropertyType.LayerMask:
				case SerializedPropertyType.Enum:
				case SerializedPropertyType.ArraySize:
				case SerializedPropertyType.Color:
				case SerializedPropertyType.Vector2:
				case SerializedPropertyType.Vector3:
				case SerializedPropertyType.Vector4:
				case SerializedPropertyType.Quaternion:
				case SerializedPropertyType.Rect:
				case SerializedPropertyType.Vector2Int:
				case SerializedPropertyType.Vector3Int:
				case SerializedPropertyType.RectInt:
				case SerializedPropertyType.Hash128:
					return true;

				default:
					return false;
			}
		}

		private static void WriteValue(ExportJsonWriter json, string name, SerializedProperty property, WriteContext context)
		{
			switch (property.propertyType)
			{
				case SerializedPropertyType.Integer:
				case SerializedPropertyType.ArraySize:
					WriteInteger(json, name, property.longValue);
					break;

				case SerializedPropertyType.LayerMask:
					json.Write(name, property.intValue);
					break;

				case SerializedPropertyType.Boolean:
					json.Write(name, property.boolValue);
					break;

				case SerializedPropertyType.Float:
					WriteFloat(json, name, property, context);
					break;

				case SerializedPropertyType.String:
					json.Write(name, property.stringValue);
					break;

				case SerializedPropertyType.Character:
					json.Write(name, ((char)property.intValue).ToString());
					break;

				case SerializedPropertyType.Enum:
					WriteEnum(json, name, property);
					break;

				case SerializedPropertyType.Color:
					json.Write(name, property.colorValue);
					break;

				case SerializedPropertyType.Vector2:
					json.Write(name, property.vector2Value);
					break;

				case SerializedPropertyType.Vector3:
					json.Write(name, property.vector3Value);
					break;

				case SerializedPropertyType.Vector4:
					json.Write(name, property.vector4Value);
					break;

				case SerializedPropertyType.Quaternion:
					json.Write(name, property.quaternionValue);
					break;

				case SerializedPropertyType.Rect:
					var rect = property.rectValue;
					json.Write(name, new Vector4(rect.x, rect.y, rect.width, rect.height));
					break;

				case SerializedPropertyType.Vector2Int:
					json.WriteInts(name, new[] { property.vector2IntValue.x, property.vector2IntValue.y });
					break;

				case SerializedPropertyType.Vector3Int:
					json.WriteInts(name, ToInts(property.vector3IntValue));
					break;

				case SerializedPropertyType.RectInt:
					var rectInt = property.rectIntValue;
					json.WriteInts(name, new[] { rectInt.x, rectInt.y, rectInt.width, rectInt.height });
					break;

				case SerializedPropertyType.Hash128:
					json.Write(name, property.hash128Value.ToString());
					break;
			}
		}

		private static void WriteInteger(ExportJsonWriter json, string name, long value)
		{
			if (value >= int.MinValue && value <= int.MaxValue)
			{
				json.Write(name, (int)value);
			}
			else
			{
				json.Write(name, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
			}
		}

		private static void WriteFloat(ExportJsonWriter json, string name, SerializedProperty property, WriteContext context)
		{
			var value = property.type == "double" ? property.doubleValue : property.floatValue;
			var single = (float)value;
			if (float.IsNaN(single) || float.IsInfinity(single))
			{
				context.Warn(property, $"is {single}, written as a string");
				json.Write(name, single.ToString(System.Globalization.CultureInfo.InvariantCulture));
				return;
			}

			json.Write(name, single);
		}

		private static void WriteEnum(ExportJsonWriter json, string name, SerializedProperty property)
		{
			var names = property.enumNames;
			var index = property.enumValueIndex;
			if (index >= 0 && index < names.Length)
			{
				json.Write(name, names[index]);
			}
			else
			{
				json.Write(name, property.intValue);
			}
		}

		private static void WriteChildren(ExportJsonWriter json, string name, SerializedProperty property, WriteContext context, int depth)
		{
			if (name == null)
			{
				json.BeginObject();
			}
			else
			{
				json.BeginObject(name);
			}

			WriteChildMembers(json, property, context, depth);
			json.EndObject();
		}

		private static void WriteChildMembers(ExportJsonWriter json, SerializedProperty property, WriteContext context, int depth)
		{
			var child = property.Copy();
			var end = property.GetEndProperty(true);
			var enterChildren = true;
			while (child.Next(enterChildren))
			{
				enterChildren = false;
				if (SerializedProperty.EqualContents(child, end))
				{
					break;
				}

				WriteProperty(json, child.name, child, context, depth + 1);
			}
		}

		private static void WriteManagedReference(ExportJsonWriter json, string name, SerializedProperty property, WriteContext context, int depth)
		{
			if (property.managedReferenceValue == null)
			{
				if (name == null)
				{
					json.BeginObject();
					json.Write("$type", (string)null);
					json.EndObject();
				}
				else
				{
					json.Write(name, (string)null);
				}

				return;
			}

			if (name == null)
			{
				json.BeginObject();
			}
			else
			{
				json.BeginObject(name);
			}

			json.Write("$type", property.managedReferenceFullTypename);
			WriteChildMembers(json, property, context, depth);
			json.EndObject();
		}

		private static void WriteReferenceMembers(ExportJsonWriter json, SerializedProperty property, WriteContext context)
		{
			var reference = property.propertyType == SerializedPropertyType.ExposedReference
				? property.exposedReferenceValue
				: property.objectReferenceValue;

			if (reference == null)
			{
				if (property.propertyType == SerializedPropertyType.ObjectReference && property.objectReferenceInstanceIDValue != 0)
				{
					context.Warn(property, "references a missing object");
				}

				json.Write("assetPath", (string)null);
				json.Write("key", (string)null);
				json.Write("type", (string)null);
				return;
			}

			if (TryWriteSceneObject(json, property, reference, context))
			{
				return;
			}

			json.Write("assetPath", AssetDatabase.GetAssetPath(reference));
			json.Write("key", ExportKeys.ForAsset(reference, reference.name));
			json.Write("type", reference.GetType().FullName);
			context.References?.Add(reference);
		}

		/// <summary>
		/// Writes a reference to a GameObject or component the caller exports as a node, or to a scene object it does
		/// not, as <c>{sceneObject, type, componentIndex}</c>. Returns false for anything else, which is an asset.
		/// </summary>
		private static bool TryWriteSceneObject(ExportJsonWriter json, SerializedProperty property, Object reference, WriteContext context)
		{
			if (context.SceneObjectId == null)
			{
				return false;
			}

			var gameObject = reference as GameObject;
			var component = reference as Component;
			if (component != null)
			{
				gameObject = component.gameObject;
			}

			if (gameObject == null)
			{
				return false;
			}

			var id = context.SceneObjectId(gameObject);
			if (id == null && string.IsNullOrEmpty(AssetDatabase.GetAssetPath(reference)) == false)
			{
				return false;
			}

			if (id == null)
			{
				context.Warn(property, $"references '{gameObject.name}', a scene object outside the export");
			}

			json.Write("sceneObject", id);
			json.Write("type", reference.GetType().FullName);
			json.Write("componentIndex", component != null ? IndexAmongSameType(component) : -1);

			return true;
		}

		/// <summary>How many components of the same type come before <paramref name="component"/> on its GameObject.</summary>
		private static int IndexAmongSameType(Component component)
		{
			var index = 0;
			foreach (var other in component.gameObject.GetComponents(component.GetType()))
			{
				if (other == component)
				{
					return index;
				}

				if (other.GetType() == component.GetType())
				{
					index++;
				}
			}

			return 0;
		}

		private static void WriteArray(ExportJsonWriter json, string name, SerializedProperty property, WriteContext context, int depth)
		{
			var count = property.arraySize;
			var elementType = count > 0 ? property.GetArrayElementAtIndex(0).propertyType : SerializedPropertyType.Generic;
			switch (elementType)
			{
				case SerializedPropertyType.Integer:
				case SerializedPropertyType.LayerMask:
				case SerializedPropertyType.Character:
					var integers = new int[count];
					for (var i = 0; i < count; i++)
					{
						integers[i] = ToInt(property.GetArrayElementAtIndex(i), context);
					}

					json.WriteInts(name, integers);
					return;

				case SerializedPropertyType.Float:
					var floats = new float[count];
					for (var i = 0; i < count; i++)
					{
						floats[i] = ToFiniteFloat(property.GetArrayElementAtIndex(i), context);
					}

					json.WriteFloatArray(name, floats);
					return;

				case SerializedPropertyType.String:
					var strings = new string[count];
					for (var i = 0; i < count; i++)
					{
						strings[i] = property.GetArrayElementAtIndex(i).stringValue;
					}

					json.WriteStrings(name, strings);
					return;

				case SerializedPropertyType.Enum:
					var enums = new string[count];
					for (var i = 0; i < count; i++)
					{
						enums[i] = EnumName(property.GetArrayElementAtIndex(i));
					}

					json.WriteStrings(name, enums);
					return;
			}

			json.BeginArray(name);
			for (var i = 0; i < count; i++)
			{
				WriteArrayElement(json, property.GetArrayElementAtIndex(i), context, depth);
			}

			json.EndArray();
		}

		private static void WriteArrayElement(ExportJsonWriter json, SerializedProperty element, WriteContext context, int depth)
		{
			if (depth + 1 > MaximumDepth)
			{
				context.Warn(element, $"is nested deeper than {MaximumDepth} levels and was left out");
				json.BeginObject();
				json.EndObject();
				return;
			}

			switch (element.propertyType)
			{
				case SerializedPropertyType.Generic:
					WriteChildren(json, null, element, context, depth + 1);
					break;

				case SerializedPropertyType.ManagedReference:
					WriteManagedReference(json, null, element, context, depth + 1);
					break;

				case SerializedPropertyType.ObjectReference:
				case SerializedPropertyType.ExposedReference:
					json.BeginObject();
					WriteReferenceMembers(json, element, context);
					json.EndObject();
					break;

				default:
					// The writer has no way to write a bare value inside an array, so a value that is not an object is wrapped.
					json.BeginObject();
					WriteProperty(json, "value", element, context, depth + 1);
					json.EndObject();
					break;
			}
		}

		private static int ToInt(SerializedProperty property, WriteContext context)
		{
			var value = property.propertyType == SerializedPropertyType.Integer ? property.longValue : property.intValue;
			if (value < int.MinValue || value > int.MaxValue)
			{
				context.Warn(property, $"holds {value}, outside the 32-bit range, and was clamped");
				return value < 0 ? int.MinValue : int.MaxValue;
			}

			return (int)value;
		}

		private static float ToFiniteFloat(SerializedProperty property, WriteContext context)
		{
			var value = property.type == "double" ? (float)property.doubleValue : property.floatValue;
			if (float.IsNaN(value) || float.IsInfinity(value))
			{
				context.Warn(property, $"is {value}, written as 0");
				return 0.0f;
			}

			return value;
		}

		private static string EnumName(SerializedProperty property)
		{
			var names = property.enumNames;
			var index = property.enumValueIndex;

			return index >= 0 && index < names.Length
				? names[index]
				: property.intValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
		}

		private static void WriteAnimationCurve(ExportJsonWriter json, string name, AnimationCurve curve)
		{
			if (curve == null)
			{
				json.Write(name, (string)null);
				return;
			}

			json.BeginObject(name);
			json.BeginArray("keys");
			foreach (var key in curve.keys)
			{
				json.BeginObject();
				json.Write("time", key.time);
				json.Write("value", key.value);
				json.Write("inTangent", Finite(key.inTangent));
				json.Write("outTangent", Finite(key.outTangent));
				json.Write("inWeight", key.inWeight);
				json.Write("outWeight", key.outWeight);
				json.Write("weightedMode", key.weightedMode.ToString());
				json.EndObject();
			}

			json.EndArray();
			json.Write("preWrapMode", curve.preWrapMode.ToString());
			json.Write("postWrapMode", curve.postWrapMode.ToString());
			json.EndObject();
		}

		/// <summary>Unity stores a stepped tangent as infinity, which JSON cannot hold; it is written as the largest float.</summary>
		private static float Finite(float tangent)
		{
			if (float.IsPositiveInfinity(tangent)) return float.MaxValue;
			if (float.IsNegativeInfinity(tangent)) return float.MinValue;
			if (float.IsNaN(tangent)) return 0.0f;

			return tangent;
		}

		private static void WriteGradient(ExportJsonWriter json, string name, Gradient gradient)
		{
			if (gradient == null)
			{
				json.Write(name, (string)null);
				return;
			}

			json.BeginObject(name);
			json.Write("mode", gradient.mode.ToString());
			json.BeginArray("colorKeys");
			foreach (var key in gradient.colorKeys)
			{
				json.BeginObject();
				json.Write("color", key.color);
				json.Write("time", key.time);
				json.EndObject();
			}

			json.EndArray();
			json.BeginArray("alphaKeys");
			foreach (var key in gradient.alphaKeys)
			{
				json.BeginObject();
				json.Write("alpha", key.alpha);
				json.Write("time", key.time);
				json.EndObject();
			}

			json.EndArray();
			json.EndObject();
		}

		private static int[] ToInts(Vector3Int value)
		{
			return new[] { value.x, value.y, value.z };
		}

		private sealed class WriteContext
		{
			private readonly Object _target;
			private readonly ICollection<string> _warnings;

			public WriteContext(
				Object target,
				ICollection<string> warnings,
				ICollection<Object> references,
				Func<GameObject, string> sceneObjectId)
			{
				_target = target;
				_warnings = warnings;
				References = references;
				SceneObjectId = sceneObjectId;
			}

			public ICollection<Object> References { get; }

			public Func<GameObject, string> SceneObjectId { get; }

			public void Warn(SerializedProperty property, string problem)
			{
				_warnings.Add($"{_target.GetType().Name} '{_target.name}' field '{property.propertyPath}' {problem}.");
			}
		}
	}
}
