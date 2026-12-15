using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace WolfEngine.UnityExporter
{
	/// <summary>A node of a skinned glTF file, with its local transform in Unity's space.</summary>
	internal sealed class GltfSkinNode
	{
		public string Name;

		/// <summary>Index of the parent node, or -1 for node 0, the file's only root.</summary>
		public int Parent = -1;

		public Vector3 Position;

		public Quaternion Rotation = Quaternion.identity;

		public Vector3 Scale = Vector3.one;
	}

	/// <summary>A skinned renderer, written as one glTF mesh node with one primitive per submesh.</summary>
	internal sealed class GltfSkinnedRenderer
	{
		/// <summary>The glTF node and mesh name, unique within the file.</summary>
		public string Name;

		public Mesh Mesh;

		/// <summary>
		/// Moves the mesh's vertices into the rig's space: where the renderer sat when it was bound. The skin's inverse
		/// bind matrices are measured from there.
		/// </summary>
		public Matrix4x4 MeshToRig = Matrix4x4.identity;

		/// <summary>The skin joint each of the renderer's bones is, by bone index, or -1 for a missing bone.</summary>
		public int[] JointOfBone = new int[0];

		/// <summary>The joint that vertices without any influence are bound to.</summary>
		public int FallbackJoint;

		/// <summary>Whether the whole mesh is bound to <see cref="FallbackJoint"/>, whatever weights it has.</summary>
		public bool IsRigid;

		/// <summary>Whether the triangles wind the other way around, as a mirrored rigid renderer's do.</summary>
		public bool FlipWinding;

		/// <summary>Filled in by the writer: the submeshes written as primitives, in primitive order.</summary>
		public readonly List<int> WrittenSubmeshes = new List<int>();
	}

	/// <summary>Everything a skinned glTF file holds: its node hierarchy, its one skin and its renderers.</summary>
	internal sealed class GltfSkin
	{
		/// <summary>Every node except the renderers' mesh nodes, parents before children. Node 0 is the only root.</summary>
		public readonly List<GltfSkinNode> Nodes = new List<GltfSkinNode>();

		/// <summary>The skin's joints, as node indices.</summary>
		public readonly List<int> Joints = new List<int>();

		/// <summary>One per joint, in Unity's space: rig space to the joint's own space at bind time.</summary>
		public readonly List<Matrix4x4> InverseBindMatrices = new List<Matrix4x4>();

		public readonly List<GltfSkinnedRenderer> Renderers = new List<GltfSkinnedRenderer>();
	}

	/// <summary>
	/// Writes a character's skinned renderers as one glTF 2.0 file with a single skin. Each renderer becomes a mesh node,
	/// a child of node 0, with one primitive per submesh and its vertices in the rig's space; the bones are nodes with
	/// their local transforms.
	/// </summary>
	/// <remarks>
	/// The space conversion is <see cref="GltfMeshWriter"/>'s: Z is negated and each triangle reversed, so an importer
	/// that negates Z again gets Unity's data back. The same mirror applies to every transform: a node's translation
	/// negates Z, its rotation negates X and Y, and an inverse bind matrix M becomes S·M·S with S = diag(1, 1, -1).
	/// Joints are four unsigned shorts and weights four floats per vertex: the four heaviest influences, renormalised.
	/// </remarks>
	internal static class GltfSkinnedMeshWriter
	{
		public const int InfluencesPerVertex = 4;

		private const int ArrayBufferTarget = 34962;
		private const int ElementArrayBufferTarget = 34963;
		private const int UnsignedShortComponent = 5123;
		private const int UnsignedIntComponent = 5125;
		private const int FloatComponent = 5126;

		public static void Write(GltfSkin skin, string gltfPath, string context, List<string> warnings)
		{
			if (skin.Joints.Count > ushort.MaxValue)
			{
				throw new InvalidOperationException($"'{context}' has {skin.Joints.Count} joints; glTF joint indices here are 16-bit.");
			}

			var binary = new GltfBinary();
			var meshes = new List<GltfMeshEntry>();
			foreach (var renderer in skin.Renderers)
			{
				var mesh = WriteRenderer(binary, renderer, context, warnings);
				if (mesh != null)
				{
					meshes.Add(mesh);
				}
			}

			var inverseBindData = new float[skin.InverseBindMatrices.Count * 16];
			for (var i = 0; i < skin.InverseBindMatrices.Count; i++)
			{
				WriteMirroredMatrix(skin.InverseBindMatrices[i], inverseBindData, i * 16);
			}

			var inverseBindAccessor = binary.AddFloats(inverseBindData, skin.InverseBindMatrices.Count, "MAT4", null, null, 0);

			var binPath = Path.ChangeExtension(gltfPath, ".bin");
			File.WriteAllBytes(binPath, binary.ToArray());

			var json = new ExportJsonWriter();
			json.BeginObject();
			json.BeginObject("asset");
			json.Write("version", "2.0");
			json.Write("generator", "WolfEngine.UnityExporter");
			json.EndObject();
			json.Write("scene", 0);
			json.BeginArray("scenes");
			json.BeginObject();
			json.WriteInts("nodes", new[] { 0 });
			json.EndObject();
			json.EndArray();

			WriteNodes(json, skin, meshes);
			WriteMeshes(json, meshes);

			json.BeginArray("skins");
			json.BeginObject();
			json.Write("inverseBindMatrices", inverseBindAccessor);
			json.WriteInts("joints", skin.Joints);
			json.Write("skeleton", 0);
			json.EndObject();
			json.EndArray();

			binary.WriteJson(json, Path.GetFileName(binPath));
			json.EndObject();
			json.Save(gltfPath);
		}

		/// <summary>Which of a mesh's bones carry weight on at least one vertex.</summary>
		public static bool[] FindWeightedBones(Mesh mesh, int boneCount)
		{
			var weighted = new bool[boneCount];
			foreach (var weight in mesh.GetAllBoneWeights())
			{
				if (weight.weight > 0.0f && weight.boneIndex >= 0 && weight.boneIndex < boneCount)
				{
					weighted[weight.boneIndex] = true;
				}
			}

			return weighted;
		}

		private static GltfMeshEntry WriteRenderer(GltfBinary binary, GltfSkinnedRenderer renderer, string context, List<string> warnings)
		{
			var mesh = renderer.Mesh;
			var vertices = ConvertVertices(renderer);
			var influences = ReadInfluences(mesh, renderer.JointOfBone, renderer.FallbackJoint);
			if (renderer.IsRigid == false)
			{
				ReportInfluences(influences, renderer, context, warnings);
			}

			var entry = new GltfMeshEntry
			{
				Name = renderer.Name
			};

			for (var submesh = 0; submesh < mesh.subMeshCount; submesh++)
			{
				var sourceIndices = mesh.GetIndices(submesh);
				if (sourceIndices.Length == 0)
				{
					continue;
				}

				if (mesh.GetTopology(submesh) != MeshTopology.Triangles)
				{
					warnings.Add($"'{context}': submesh {submesh} of '{renderer.Name}' is {mesh.GetTopology(submesh)}, not triangles; it was left out.");
					continue;
				}

				entry.Primitives.Add(WritePrimitive(binary, vertices, influences, sourceIndices, renderer.FlipWinding));
				renderer.WrittenSubmeshes.Add(submesh);
			}

			if (entry.Primitives.Count == 0)
			{
				warnings.Add($"'{context}': '{renderer.Name}' has no triangles; it was left out.");
				return null;
			}

			return entry;
		}

		/// <summary>
		/// Each primitive gets its own compact vertex arrays, so the importer can make it a mesh of its own, as
		/// <see cref="GltfMeshWriter"/> does for each submesh.
		/// </summary>
		private static GltfPrimitiveEntry WritePrimitive(
			GltfBinary binary,
			ConvertedVertices vertices,
			Influences influences,
			int[] sourceIndices,
			bool flipWinding)
		{
			var remap = new Dictionary<int, int>();
			var used = new List<int>();
			var indices = new uint[sourceIndices.Length];
			for (var i = 0; i < sourceIndices.Length; i++)
			{
				var source = sourceIndices[i];
				if (remap.TryGetValue(source, out var compact) == false)
				{
					compact = used.Count;
					remap.Add(source, compact);
					used.Add(source);
				}

				indices[i] = (uint)compact;
			}

			// Mirroring into glTF's space reverses the triangles; flipping them as well leaves them as they are.
			if (flipWinding == false)
			{
				for (var i = 0; i + 2 < indices.Length; i += 3)
				{
					var second = indices[i + 1];
					indices[i + 1] = indices[i + 2];
					indices[i + 2] = second;
				}
			}

			var count = used.Count;
			var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
			var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
			var positionData = new float[count * 3];
			var jointData = new ushort[count * InfluencesPerVertex];
			var weightData = new float[count * InfluencesPerVertex];
			for (var i = 0; i < count; i++)
			{
				var source = used[i];
				var position = vertices.Positions[source];
				min = Vector3.Min(min, position);
				max = Vector3.Max(max, position);
				positionData[(i * 3) + 0] = position.x;
				positionData[(i * 3) + 1] = position.y;
				positionData[(i * 3) + 2] = position.z;

				for (var slot = 0; slot < InfluencesPerVertex; slot++)
				{
					jointData[(i * InfluencesPerVertex) + slot] = influences.Joints[(source * InfluencesPerVertex) + slot];
					weightData[(i * InfluencesPerVertex) + slot] = influences.Weights[(source * InfluencesPerVertex) + slot];
				}
			}

			var primitive = new GltfPrimitiveEntry();
			primitive.Add("POSITION", binary.AddFloats(positionData, count, "VEC3", min, max, ArrayBufferTarget));

			if (vertices.Normals != null)
			{
				var data = new float[count * 3];
				for (var i = 0; i < count; i++)
				{
					var normal = vertices.Normals[used[i]];
					data[(i * 3) + 0] = normal.x;
					data[(i * 3) + 1] = normal.y;
					data[(i * 3) + 2] = normal.z;
				}

				primitive.Add("NORMAL", binary.AddFloats(data, count, "VEC3", null, null, ArrayBufferTarget));
			}

			if (vertices.Tangents != null)
			{
				var data = new float[count * 4];
				for (var i = 0; i < count; i++)
				{
					var tangent = vertices.Tangents[used[i]];
					data[(i * 4) + 0] = tangent.x;
					data[(i * 4) + 1] = tangent.y;
					data[(i * 4) + 2] = tangent.z;
					data[(i * 4) + 3] = tangent.w;
				}

				primitive.Add("TANGENT", binary.AddFloats(data, count, "VEC4", null, null, ArrayBufferTarget));
			}

			if (vertices.Uvs != null)
			{
				var data = new float[count * 2];
				for (var i = 0; i < count; i++)
				{
					var uv = vertices.Uvs[used[i]];
					data[(i * 2) + 0] = uv.x;
					data[(i * 2) + 1] = uv.y;
				}

				primitive.Add("TEXCOORD_0", binary.AddFloats(data, count, "VEC2", null, null, ArrayBufferTarget));
			}

			primitive.Add("JOINTS_0", binary.AddUnsignedShorts(jointData, count, "VEC4", ArrayBufferTarget));
			primitive.Add("WEIGHTS_0", binary.AddFloats(weightData, count, "VEC4", null, null, ArrayBufferTarget));
			primitive.Indices = binary.AddIndices(indices);

			return primitive;
		}

		/// <summary>
		/// The mesh's vertices moved into the rig's space and mirrored into glTF's. Normals move by the inverse transpose,
		/// and a mirroring placement flips the tangents' handedness.
		/// </summary>
		private static ConvertedVertices ConvertVertices(GltfSkinnedRenderer renderer)
		{
			var mesh = renderer.Mesh;
			var meshToRig = renderer.MeshToRig;
			var normalToRig = meshToRig.inverse.transpose;
			var handedness = meshToRig.determinant < 0.0f ? -1.0f : 1.0f;
			var positions = mesh.vertices;
			var normals = mesh.normals;
			var tangents = mesh.tangents;
			var uvs = mesh.uv;
			var vertexCount = positions.Length;

			var converted = new ConvertedVertices
			{
				Positions = new Vector3[vertexCount],
				Normals = normals.Length == vertexCount ? new Vector3[vertexCount] : null,
				Tangents = tangents.Length == vertexCount ? new Vector4[vertexCount] : null,
				Uvs = uvs.Length == vertexCount ? new Vector2[vertexCount] : null
			};

			for (var i = 0; i < vertexCount; i++)
			{
				converted.Positions[i] = Mirror(meshToRig.MultiplyPoint3x4(positions[i]));

				if (converted.Normals != null)
				{
					converted.Normals[i] = Mirror(normalToRig.MultiplyVector(normals[i]).normalized);
				}

				if (converted.Tangents != null)
				{
					var tangent = tangents[i];
					var direction = Mirror(meshToRig.MultiplyVector(new Vector3(tangent.x, tangent.y, tangent.z)).normalized);

					// glTF derives the bitangent with the opposite cross product to Unity's once Z is mirrored.
					var sign = tangent.w * handedness < 0.0f ? 1.0f : -1.0f;
					converted.Tangents[i] = new Vector4(direction.x, direction.y, direction.z, sign);
				}

				if (converted.Uvs != null)
				{
					var uv = uvs[i];
					converted.Uvs[i] = new Vector2(uv.x, 1.0f - uv.y);
				}
			}

			return converted;
		}

		/// <summary>
		/// The four heaviest influences of each vertex as joints and weights that sum to one. Influences on the same joint
		/// are merged first, and a vertex left without any is bound fully to the renderer's fallback joint.
		/// </summary>
		private static Influences ReadInfluences(Mesh mesh, int[] jointOfBone, int fallbackJoint)
		{
			var vertexCount = mesh.vertexCount;
			var bonesPerVertex = mesh.GetBonesPerVertex();
			var boneWeights = mesh.GetAllBoneWeights();
			var hasWeights = bonesPerVertex.Length == vertexCount && boneWeights.Length > 0;
			var result = new Influences
			{
				Joints = new ushort[vertexCount * InfluencesPerVertex],
				Weights = new float[vertexCount * InfluencesPerVertex],
				HasWeights = hasWeights
			};

			var vertexInfluences = new List<KeyValuePair<int, float>>();
			var next = 0;
			for (var vertex = 0; vertex < vertexCount; vertex++)
			{
				vertexInfluences.Clear();
				var count = hasWeights ? bonesPerVertex[vertex] : 0;
				for (var i = 0; i < count; i++)
				{
					var boneWeight = boneWeights[next + i];
					if (boneWeight.weight <= 0.0f)
					{
						continue;
					}

					var joint = boneWeight.boneIndex >= 0 && boneWeight.boneIndex < jointOfBone.Length
						? jointOfBone[boneWeight.boneIndex]
						: -1;
					if (joint < 0)
					{
						result.MissingBoneWeight += boneWeight.weight;
						continue;
					}

					AddInfluence(vertexInfluences, joint, boneWeight.weight);
				}

				next += count;
				vertexInfluences.Sort((a, b) => b.Value.CompareTo(a.Value));
				if (vertexInfluences.Count > InfluencesPerVertex)
				{
					result.TruncatedVertices++;
				}

				var kept = Math.Min(vertexInfluences.Count, InfluencesPerVertex);
				var total = 0.0f;
				for (var i = 0; i < kept; i++)
				{
					total += vertexInfluences[i].Value;
				}

				var offset = vertex * InfluencesPerVertex;
				if (total <= 0.0f)
				{
					result.Joints[offset] = (ushort)fallbackJoint;
					result.Weights[offset] = 1.0f;
					result.UnweightedVertices++;
					continue;
				}

				for (var i = 0; i < kept; i++)
				{
					result.Joints[offset + i] = (ushort)vertexInfluences[i].Key;
					result.Weights[offset + i] = vertexInfluences[i].Value / total;
				}
			}

			return result;
		}

		private static void AddInfluence(List<KeyValuePair<int, float>> influences, int joint, float weight)
		{
			for (var i = 0; i < influences.Count; i++)
			{
				if (influences[i].Key == joint)
				{
					influences[i] = new KeyValuePair<int, float>(joint, influences[i].Value + weight);
					return;
				}
			}

			influences.Add(new KeyValuePair<int, float>(joint, weight));
		}

		private static void ReportInfluences(Influences influences, GltfSkinnedRenderer renderer, string context, List<string> warnings)
		{
			if (influences.HasWeights == false)
			{
				warnings.Add($"'{context}': '{renderer.Name}' has no bone weights; it is bound rigidly to the rig's root.");
				return;
			}

			if (influences.TruncatedVertices > 0)
			{
				warnings.Add($"'{context}': {influences.TruncatedVertices} vertices of '{renderer.Name}' have more than {InfluencesPerVertex} bone influences; the heaviest {InfluencesPerVertex} are kept and renormalised.");
			}

			if (influences.MissingBoneWeight > 0.0f)
			{
				warnings.Add($"'{context}': '{renderer.Name}' weights vertices to bones that are missing from the rig; those influences were dropped.");
			}

			if (influences.UnweightedVertices > 0)
			{
				warnings.Add($"'{context}': {influences.UnweightedVertices} vertices of '{renderer.Name}' have no bone influence; they are bound rigidly to the rig's root.");
			}
		}

		private static Vector3 Mirror(Vector3 value)
		{
			return new Vector3(value.x, value.y, -value.z);
		}

		/// <summary>Writes S·M·S, with S = diag(1, 1, -1, 1), column-major as glTF stores matrices.</summary>
		private static void WriteMirroredMatrix(Matrix4x4 matrix, float[] data, int offset)
		{
			for (var column = 0; column < 4; column++)
			{
				for (var row = 0; row < 4; row++)
				{
					var sign = (row == 2) != (column == 2) ? -1.0f : 1.0f;
					data[offset + (column * 4) + row] = matrix[row, column] * sign;
				}
			}
		}

		private static void WriteNodes(ExportJsonWriter json, GltfSkin skin, List<GltfMeshEntry> meshes)
		{
			var children = new List<int>[skin.Nodes.Count];
			for (var i = 0; i < skin.Nodes.Count; i++)
			{
				children[i] = new List<int>();
			}

			for (var i = 1; i < skin.Nodes.Count; i++)
			{
				children[skin.Nodes[i].Parent].Add(i);
			}

			for (var i = 0; i < meshes.Count; i++)
			{
				children[0].Add(skin.Nodes.Count + i);
			}

			json.BeginArray("nodes");
			for (var i = 0; i < skin.Nodes.Count; i++)
			{
				var node = skin.Nodes[i];
				var rotation = node.Rotation;
				json.BeginObject();
				json.Write("name", node.Name);
				json.Write("translation", Mirror(node.Position));
				json.Write("rotation", new Quaternion(-rotation.x, -rotation.y, rotation.z, rotation.w));
				json.Write("scale", node.Scale);
				if (children[i].Count > 0)
				{
					json.WriteInts("children", children[i]);
				}

				json.EndObject();
			}

			for (var i = 0; i < meshes.Count; i++)
			{
				json.BeginObject();
				json.Write("name", meshes[i].Name);
				json.Write("mesh", i);
				json.Write("skin", 0);
				json.EndObject();
			}

			json.EndArray();
		}

		private static void WriteMeshes(ExportJsonWriter json, List<GltfMeshEntry> meshes)
		{
			json.BeginArray("meshes");
			foreach (var mesh in meshes)
			{
				json.BeginObject();
				json.Write("name", mesh.Name);
				json.BeginArray("primitives");
				foreach (var primitive in mesh.Primitives)
				{
					json.BeginObject();
					json.BeginObject("attributes");
					foreach (var attribute in primitive.Attributes)
					{
						json.Write(attribute.Key, attribute.Value);
					}

					json.EndObject();
					json.Write("indices", primitive.Indices);
					json.Write("mode", 4);
					json.EndObject();
				}

				json.EndArray();
				json.EndObject();
			}

			json.EndArray();
		}

		private sealed class ConvertedVertices
		{
			public Vector3[] Positions;

			public Vector3[] Normals;

			public Vector4[] Tangents;

			public Vector2[] Uvs;
		}

		private sealed class Influences
		{
			public ushort[] Joints;

			public float[] Weights;

			public bool HasWeights;

			public int TruncatedVertices;

			public int UnweightedVertices;

			public float MissingBoneWeight;
		}

		private sealed class GltfMeshEntry
		{
			public string Name;

			public readonly List<GltfPrimitiveEntry> Primitives = new List<GltfPrimitiveEntry>();
		}

		private sealed class GltfPrimitiveEntry
		{
			public readonly List<KeyValuePair<string, int>> Attributes = new List<KeyValuePair<string, int>>();

			public int Indices;

			public void Add(string attribute, int accessor)
			{
				Attributes.Add(new KeyValuePair<string, int>(attribute, accessor));
			}
		}

		/// <summary>The file's one binary buffer, with the buffer views and accessors that read it.</summary>
		private sealed class GltfBinary
		{
			private readonly MemoryStream _stream = new MemoryStream();
			private readonly List<BufferView> _views = new List<BufferView>();
			private readonly List<Accessor> _accessors = new List<Accessor>();

			/// <param name="target">The buffer view's target, or 0 for none, as inverse bind matrices have.</param>
			public int AddFloats(float[] data, int count, string type, Vector3? min, Vector3? max, int target)
			{
				var bytes = new byte[data.Length * 4];
				Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
				var accessor = new Accessor
				{
					View = AddView(bytes, target),
					ComponentType = FloatComponent,
					Count = count,
					Type = type,
					Min = min,
					Max = max
				};

				return AddAccessor(accessor);
			}

			public int AddUnsignedShorts(ushort[] data, int count, string type, int target)
			{
				var bytes = new byte[data.Length * 2];
				Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
				var accessor = new Accessor
				{
					View = AddView(bytes, target),
					ComponentType = UnsignedShortComponent,
					Count = count,
					Type = type
				};

				return AddAccessor(accessor);
			}

			public int AddIndices(uint[] indices)
			{
				var bytes = new byte[indices.Length * 4];
				Buffer.BlockCopy(indices, 0, bytes, 0, bytes.Length);
				var accessor = new Accessor
				{
					View = AddView(bytes, ElementArrayBufferTarget),
					ComponentType = UnsignedIntComponent,
					Count = indices.Length,
					Type = "SCALAR"
				};

				return AddAccessor(accessor);
			}

			public byte[] ToArray()
			{
				return _stream.ToArray();
			}

			public void WriteJson(ExportJsonWriter json, string binFileName)
			{
				json.BeginArray("accessors");
				foreach (var accessor in _accessors)
				{
					json.BeginObject();
					json.Write("bufferView", accessor.View);
					json.Write("componentType", accessor.ComponentType);
					json.Write("count", accessor.Count);
					json.Write("type", accessor.Type);
					if (accessor.Min.HasValue && accessor.Max.HasValue)
					{
						json.Write("min", accessor.Min.Value);
						json.Write("max", accessor.Max.Value);
					}

					json.EndObject();
				}

				json.EndArray();

				json.BeginArray("bufferViews");
				foreach (var view in _views)
				{
					json.BeginObject();
					json.Write("buffer", 0);
					json.Write("byteOffset", view.Offset);
					json.Write("byteLength", view.Length);
					if (view.Target != 0)
					{
						json.Write("target", view.Target);
					}

					json.EndObject();
				}

				json.EndArray();

				json.BeginArray("buffers");
				json.BeginObject();
				json.Write("uri", binFileName);
				json.Write("byteLength", checked((int)_stream.Length));
				json.EndObject();
				json.EndArray();
			}

			private int AddView(byte[] bytes, int target)
			{
				while (_stream.Length % 4 != 0)
				{
					_stream.WriteByte(0);
				}

				var view = new BufferView
				{
					Offset = checked((int)_stream.Length),
					Length = bytes.Length,
					Target = target
				};
				_stream.Write(bytes, 0, bytes.Length);
				_views.Add(view);

				return _views.Count - 1;
			}

			private int AddAccessor(Accessor accessor)
			{
				_accessors.Add(accessor);

				return _accessors.Count - 1;
			}
		}

		private sealed class BufferView
		{
			public int Offset;

			public int Length;

			public int Target;
		}

		private sealed class Accessor
		{
			public int View;

			public int ComponentType;

			public int Count;

			public string Type;

			public Vector3? Min;

			public Vector3? Max;
		}
	}
}
