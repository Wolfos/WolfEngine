using System.Numerics;
using System.Runtime.CompilerServices;
using JoltPhysicsSharp;

namespace WolfEngine.Physics;

/// <summary>
/// One unscaled collision shape per mesh, which every collider of that mesh scales. Building one sorts all of the mesh's
/// triangles into a tree, too slow to repeat for every wall of a town that streams in.
/// </summary>
internal static class PhysicsMeshShapes
{
	private static readonly ConditionalWeakTable<Mesh, MeshShape> Shapes = new();

	public static Shape CreateScaled(Mesh mesh, Vector3 scale)
	{
		return new ScaledShape(Shapes.GetValue(mesh, Build), scale);
	}

	/// <summary>Lets go of every shape, which must happen before Jolt shuts down.</summary>
	public static void Clear()
	{
		foreach (var entry in Shapes)
		{
			entry.Value.Dispose();
		}

		Shapes.Clear();
	}

	private static MeshShape Build(Mesh mesh)
	{
		var vertices = new Vector3[mesh.Vertices.Length];
		for (var i = 0; i < vertices.Length; i++)
		{
			var vertex = mesh.Vertices[i];
			vertices[i] = new Vector3(vertex.X, vertex.Y, vertex.Z);
		}

		var triangles = new IndexedTriangle[mesh.Indices.Length / 3];
		for (var i = 0; i < triangles.Length; i++)
		{
			var baseIndex = i * 3;
			triangles[i] = new IndexedTriangle(
				mesh.Indices[baseIndex],
				mesh.Indices[baseIndex + 1],
				mesh.Indices[baseIndex + 2]);
		}

		using var settings = new MeshShapeSettings(vertices, triangles);
		settings.Sanitize();

		return new MeshShape(settings);
	}
}
