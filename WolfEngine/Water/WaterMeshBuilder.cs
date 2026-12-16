using System.Numerics;
using WolfEngine.Rendering;

namespace WolfEngine;

/// <summary>
/// Builds a water body's render meshes in the entity's local space, split into chunks so each is culled on its own, and
/// each with a coarser level of detail. UVs are in metres: along the flow and across it for a river, and X and Z for a
/// lake. The tangent points along U, so the water shader can turn the water map's flow into UV space.
/// </summary>
internal static class WaterMeshBuilder
{
	/// <summary>How far each chunk reaches along a river, or across a lake, in metres.</summary>
	public const float ChunkSizeMeters = 32.0f;

	/// <summary>The widest a river's quads get across the flow, in metres.</summary>
	private const float CrossSpacingMeters = 0.75f;

	private const int MinCrossSegments = 2;
	private const int MaxCrossSegments = 8;

	public static IReadOnlyList<Mesh> BuildRiver(ReadOnlySpan<WaterPathSample> samples)
	{
		if (samples.Length < 2)
		{
			return [];
		}

		var maxWidth = 0.0f;
		for (var i = 0; i < samples.Length; i++)
		{
			maxWidth = Math.Max(maxWidth, samples[i].Width);
		}

		// An even count, so the coarser level keeps every other column and still reaches both banks.
		var crossSegments = Math.Clamp((int)MathF.Ceiling(maxWidth / CrossSpacingMeters), MinCrossSegments, MaxCrossSegments);
		crossSegments += crossSegments % 2;
		var columns = crossSegments + 1;

		var positions = new Vector3[samples.Length * columns];
		var uvs = new Vector2[positions.Length];
		for (var row = 0; row < samples.Length; row++)
		{
			var sample = samples[row];
			for (var column = 0; column < columns; column++)
			{
				var across = (column / (float)crossSegments) - 0.5f;
				var index = (row * columns) + column;
				positions[index] = sample.Position + (sample.Right * (across * sample.Width));
				uvs[index] = new Vector2(sample.Distance, across * sample.Width);
			}
		}

		// Normals and tangents for the whole river before it is split, so chunk seams shade continuously.
		var normals = new Vector3[positions.Length];
		var tangents = new Vector4[positions.Length];
		for (var row = 0; row < samples.Length; row++)
		{
			for (var column = 0; column < columns; column++)
			{
				var index = (row * columns) + column;
				var along = positions[(Math.Min(samples.Length - 1, row + 1) * columns) + column] -
				            positions[(Math.Max(0, row - 1) * columns) + column];
				var acrossVector = positions[(row * columns) + Math.Min(columns - 1, column + 1)] -
				                   positions[(row * columns) + Math.Max(0, column - 1)];
				var tangent = SafeNormalize(along, samples[row].Tangent);
				var right = SafeNormalize(acrossVector, samples[row].Right);
				normals[index] = SafeNormalize(Vector3.Cross(tangent, right), Vector3.UnitY);
				tangents[index] = new Vector4(tangent, 1.0f);
			}
		}

		var chunks = new List<Mesh>();
		var chunkStart = 0;
		while (chunkStart < samples.Length - 1)
		{
			var chunkEnd = chunkStart + 1;
			while (chunkEnd < samples.Length - 1 &&
			       samples[chunkEnd].Distance - samples[chunkStart].Distance < ChunkSizeMeters)
			{
				chunkEnd++;
			}

			chunks.Add(BuildRiverChunk(positions, normals, tangents, uvs, columns, chunkStart, chunkEnd));
			chunkStart = chunkEnd;
		}

		return chunks;
	}

	/// <summary>A lake's meshes inside <paramref name="outline"/>, in local space; only X and Z are read.</summary>
	public static IReadOnlyList<Mesh> BuildLake(ReadOnlySpan<Vector3> outline)
	{
		var polygon = new List<Vector2>(outline.Length);
		for (var i = 0; i < outline.Length; i++)
		{
			var point = new Vector2(outline[i].X, outline[i].Z);
			if (float.IsFinite(point.X) == false || float.IsFinite(point.Y) == false)
			{
				continue;
			}

			if (polygon.Count > 0 && Vector2.DistanceSquared(polygon[^1], point) < 1e-6f)
			{
				continue;
			}

			polygon.Add(point);
		}

		if (polygon.Count > 2 && Vector2.DistanceSquared(polygon[0], polygon[^1]) < 1e-6f)
		{
			polygon.RemoveAt(polygon.Count - 1);
		}

		var triangles = SplineMath.TriangulateXZ(polygon);
		if (triangles.Count == 0)
		{
			return [];
		}

		// Each triangle goes to the chunk its centre is in; a chunk's bounds grow to hold its triangles.
		var chunkTriangles = new Dictionary<(int X, int Z), List<int>>();
		for (var i = 0; i < triangles.Count; i += 3)
		{
			var centre = (polygon[triangles[i]] + polygon[triangles[i + 1]] + polygon[triangles[i + 2]]) / 3.0f;
			var key = ((int)MathF.Floor(centre.X / ChunkSizeMeters), (int)MathF.Floor(centre.Y / ChunkSizeMeters));
			if (chunkTriangles.TryGetValue(key, out var list) == false)
			{
				list = [];
				chunkTriangles.Add(key, list);
			}

			list.Add(triangles[i]);
			list.Add(triangles[i + 1]);
			list.Add(triangles[i + 2]);
		}

		var chunks = new List<Mesh>(chunkTriangles.Count);
		foreach (var key in chunkTriangles.Keys.OrderBy(key => key.Z).ThenBy(key => key.X))
		{
			chunks.Add(BuildLakeChunk(polygon, chunkTriangles[key]));
		}

		return chunks;
	}

	private static Mesh BuildRiverChunk(
		Vector3[] positions,
		Vector3[] normals,
		Vector4[] tangents,
		Vector2[] uvs,
		int columns,
		int firstRow,
		int lastRow)
	{
		var mesh = BuildGrid(positions, normals, tangents, uvs, columns, firstRow, lastRow, step: 1);
		if (lastRow - firstRow >= 2)
		{
			mesh.SetLodLevels([BuildGrid(positions, normals, tangents, uvs, columns, firstRow, lastRow, step: 2)]);
		}

		return mesh;
	}

	/// <summary>
	/// A chunk's rows and columns, keeping every <paramref name="step"/>th one. The chunk's last row is always kept, so
	/// a coarser chunk still meets its neighbour.
	/// </summary>
	private static Mesh BuildGrid(
		Vector3[] positions,
		Vector3[] normals,
		Vector4[] tangents,
		Vector2[] uvs,
		int columns,
		int firstRow,
		int lastRow,
		int step)
	{
		var rows = new List<int>();
		for (var row = firstRow; row < lastRow; row += step)
		{
			rows.Add(row);
		}

		rows.Add(lastRow);

		var keptColumns = new List<int>();
		for (var column = 0; column < columns; column += step)
		{
			keptColumns.Add(column);
		}

		if (keptColumns[^1] != columns - 1)
		{
			keptColumns.Add(columns - 1);
		}

		var vertexCount = rows.Count * keptColumns.Count;
		var chunkPositions = new Vector4[vertexCount];
		var chunkNormals = new Vector3[vertexCount];
		var chunkTangents = new Vector4[vertexCount];
		var chunkUvs = new Vector2[vertexCount];
		for (var r = 0; r < rows.Count; r++)
		{
			for (var c = 0; c < keptColumns.Count; c++)
			{
				var source = (rows[r] * columns) + keptColumns[c];
				var target = (r * keptColumns.Count) + c;
				chunkPositions[target] = new Vector4(positions[source], 1.0f);
				chunkNormals[target] = normals[source];
				chunkTangents[target] = tangents[source];
				chunkUvs[target] = uvs[source];
			}
		}

		// Counter-clockwise seen from the side the normal faces: along the flow, then across it to the right.
		var indices = new List<uint>((rows.Count - 1) * (keptColumns.Count - 1) * 6);
		for (var r = 0; r < rows.Count - 1; r++)
		{
			for (var c = 0; c < keptColumns.Count - 1; c++)
			{
				var v00 = (uint)((r * keptColumns.Count) + c);
				var v01 = v00 + 1;
				var v10 = v00 + (uint)keptColumns.Count;
				var v11 = v10 + 1;
				indices.Add(v00);
				indices.Add(v10);
				indices.Add(v01);
				indices.Add(v01);
				indices.Add(v10);
				indices.Add(v11);
			}
		}

		return new Mesh(chunkPositions, indices, chunkNormals, chunkUvs, chunkTangents);
	}

	private static Mesh BuildLakeChunk(List<Vector2> polygon, List<int> triangles)
	{
		var remap = new Dictionary<int, uint>();
		var positions = new List<Vector4>();
		var indices = new List<uint>(triangles.Count);
		for (var i = 0; i < triangles.Count; i++)
		{
			if (remap.TryGetValue(triangles[i], out var index) == false)
			{
				index = (uint)positions.Count;
				remap.Add(triangles[i], index);
				var point = polygon[triangles[i]];
				positions.Add(new Vector4(point.X, 0.0f, point.Y, 1.0f));
			}

			indices.Add(index);
		}

		// V runs along +Z, and cross(up, +X) is -Z, so the bitangent sign flips it back.
		var normals = Enumerable.Repeat(Vector3.UnitY, positions.Count).ToArray();
		var tangents = Enumerable.Repeat(new Vector4(1.0f, 0.0f, 0.0f, -1.0f), positions.Count).ToArray();
		var uvs = positions.Select(position => new Vector2(position.X, position.Z)).ToArray();

		return new Mesh(positions, indices, normals, uvs, tangents);
	}

	private static Vector3 SafeNormalize(Vector3 value, Vector3 fallback)
	{
		var lengthSquared = value.LengthSquared();

		return lengthSquared > 1e-12f ? value / MathF.Sqrt(lengthSquared) : fallback;
	}
}
