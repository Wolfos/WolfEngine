using System.Numerics;
using WolfEngine.Rendering;

namespace WolfEngine;

/// <summary>
/// The meshes the ocean is drawn with: a square grid around the camera, fine at the centre and twice as coarse in each
/// ring outward, out to <see cref="ExtentMeters"/>. The water shader's ocean path places every vertex itself, so the
/// grid never swims as the camera moves; see the vertex layout below and docs/water.md.
/// </summary>
/// <remarks>
/// <para>
/// Each ring snaps to the camera on its own spacing, so its vertices stay on fixed world positions. A ring's outer edge
/// snaps on the next ring's spacing instead, so it lands on the next ring's inner edge, and every other vertex along it
/// takes the average of its neighbours' waves, so the coarser ring's straight edge and the finer one's agree. Nothing
/// cracks between rings, and no triangle folds over.
/// </para>
/// <para>
/// Vertex layout, read only by the WOLF_WATER vertex shader:
/// <list type="bullet">
/// <item>Position: X and Z in metres from the ring's snapped centre, Y zero.</item>
/// <item>Normal: zero, which marks a vertex as the ocean's; every other water mesh has a unit normal.</item>
/// <item>UV: the spacing the vertex snaps to, and 1 for an outer-edge vertex that averages its neighbours.</item>
/// <item>Tangent: for an averaging vertex, the direction along the edge, and in W how far its neighbours are.</item>
/// </list>
/// </para>
/// The meshes are split into the centre and four strips per ring, so the camera's frustum culls those behind it.
/// </remarks>
internal static class WaterOceanGrid
{
	/// <summary>The spacing of the centre's vertices, in metres.</summary>
	public const float CentreSpacingMeters = 0.5f;

	/// <summary>Quads from the camera to each ring's outer edge, in that ring's spacing.</summary>
	public const int HalfQuads = 32;

	/// <summary>Rings around the centre, each twice as coarse and twice as wide as the one inside it.</summary>
	public const int RingCount = 10;

	/// <summary>How far the grid reaches from the camera, in metres.</summary>
	public const float ExtentMeters = CentreSpacingMeters * HalfQuads * (1 << RingCount);

	/// <summary>
	/// The spacing of the ring at <paramref name="ring"/>: 0 is the centre.
	/// </summary>
	public static float GetSpacing(int ring)
	{
		return CentreSpacingMeters * (1 << ring);
	}

	/// <summary>
	/// The grid's pieces: the centre, then each ring's four strips. <paramref name="verticalReach"/> is how far the
	/// waves raise or lower the surface; each piece's bounds are made that much taller, so it is not culled while a
	/// crest is in view.
	/// </summary>
	public static IReadOnlyList<WaterOceanGridPiece> Build(float verticalReach)
	{
		var reach = float.IsFinite(verticalReach) ? Math.Max(verticalReach, 0.0f) : 0.0f;
		var pieces = new List<WaterOceanGridPiece>(1 + (RingCount * 4));
		pieces.Add(new WaterOceanGridPiece(0, BuildPiece(0, -HalfQuads, HalfQuads, -HalfQuads, HalfQuads, reach)));

		var inner = HalfQuads / 2;
		for (var ring = 1; ring <= RingCount; ring++)
		{
			pieces.Add(new WaterOceanGridPiece(ring, BuildPiece(ring, -HalfQuads, HalfQuads, inner, HalfQuads, reach)));
			pieces.Add(new WaterOceanGridPiece(ring, BuildPiece(ring, -HalfQuads, HalfQuads, -HalfQuads, -inner, reach)));
			pieces.Add(new WaterOceanGridPiece(ring, BuildPiece(ring, inner, HalfQuads, -inner, inner, reach)));
			pieces.Add(new WaterOceanGridPiece(ring, BuildPiece(ring, -HalfQuads, -inner, -inner, inner, reach)));
		}

		return pieces;
	}

	/// <summary>
	/// Where a piece of <paramref name="ring"/> is drawn for a camera: on the camera, snapped to the spacing its outer
	/// edge snaps to, at sea level. The shader places the vertices from the camera itself; this only puts the piece's
	/// bounds where it is drawn, for culling.
	/// </summary>
	public static Matrix4x4 GetPieceTransform(int ring, Vector3 camera, float seaLevel)
	{
		var snap = GetSpacing(ring) * 2.0f;
		var x = MathF.Floor(camera.X / snap) * snap;
		var z = MathF.Floor(camera.Z / snap) * snap;

		return Matrix4x4.CreateTranslation(x, seaLevel, z);
	}

	/// <summary>
	/// The grid vertex's world X and Z for a camera, as the vertex shader places it: its offset from the camera snapped
	/// to the vertex's spacing. Mirrors OceanGridVertexPosition in water_common.slang.
	/// </summary>
	public static Vector2 GetVertexPosition(Vector4 position, Vector2 uv, Vector3 camera)
	{
		var snap = uv.X;
		var x = (MathF.Floor(camera.X / snap) * snap) + position.X;
		var z = (MathF.Floor(camera.Z / snap) * snap) + position.Z;

		return new Vector2(x, z);
	}

	/// <summary>
	/// One piece of a ring: the lattice from <paramref name="minX"/> to <paramref name="maxX"/> and
	/// <paramref name="minZ"/> to <paramref name="maxZ"/>, in quads of the ring's spacing.
	/// </summary>
	private static Mesh BuildPiece(int ring, int minX, int maxX, int minZ, int maxZ, float reach)
	{
		var spacing = GetSpacing(ring);
		var columns = maxX - minX + 1;
		var rows = maxZ - minZ + 1;
		var vertexCount = columns * rows;

		// Two vertices past the end that no triangle uses, only to make the bounds as tall as the waves.
		var positions = new Vector4[vertexCount + 2];
		var normals = new Vector3[positions.Length];
		var uvs = new Vector2[positions.Length];
		var tangents = new Vector4[positions.Length];
		for (var row = 0; row < rows; row++)
		{
			for (var column = 0; column < columns; column++)
			{
				var index = (row * columns) + column;
				var x = minX + column;
				var z = minZ + row;
				positions[index] = new Vector4(x * spacing, 0.0f, z * spacing, 1.0f);
				normals[index] = Vector3.Zero;

				var onOuterX = Math.Abs(x) == HalfQuads;
				var onOuterZ = Math.Abs(z) == HalfQuads;
				if (onOuterX == false && onOuterZ == false)
				{
					uvs[index] = new Vector2(spacing, 0.0f);
					tangents[index] = new Vector4(1.0f, 0.0f, 0.0f, 0.0f);
					continue;
				}

				// On the outer edge: snapped on the next ring's spacing, and every other vertex along the edge averages
				// its neighbours. A corner is on both edges and lands on the coarser lattice, so it never averages.
				var along = onOuterX ? z : x;
				var averages = (along & 1) != 0 && (onOuterX && onOuterZ) == false;
				uvs[index] = new Vector2(spacing * 2.0f, averages ? 1.0f : 0.0f);
				tangents[index] = averages
					? new Vector4(onOuterX ? 0.0f : 1.0f, 0.0f, onOuterX ? 1.0f : 0.0f, spacing)
					: new Vector4(1.0f, 0.0f, 0.0f, 0.0f);
			}
		}

		var centre = new Vector2(
			(minX + maxX) * 0.5f * spacing,
			(minZ + maxZ) * 0.5f * spacing);
		positions[vertexCount] = new Vector4(centre.X, reach, centre.Y, 1.0f);
		positions[vertexCount + 1] = new Vector4(centre.X, -reach, centre.Y, 1.0f);
		uvs[vertexCount] = new Vector2(spacing, 0.0f);
		uvs[vertexCount + 1] = new Vector2(spacing, 0.0f);
		tangents[vertexCount] = new Vector4(1.0f, 0.0f, 0.0f, 0.0f);
		tangents[vertexCount + 1] = new Vector4(1.0f, 0.0f, 0.0f, 0.0f);

		// Counter-clockwise seen from above.
		var indices = new uint[(columns - 1) * (rows - 1) * 6];
		var cursor = 0;
		for (var row = 0; row < rows - 1; row++)
		{
			for (var column = 0; column < columns - 1; column++)
			{
				var v00 = (uint)((row * columns) + column);
				var v01 = v00 + 1;
				var v10 = v00 + (uint)columns;
				var v11 = v10 + 1;
				indices[cursor] = v00;
				indices[cursor + 1] = v10;
				indices[cursor + 2] = v01;
				indices[cursor + 3] = v01;
				indices[cursor + 4] = v10;
				indices[cursor + 5] = v11;
				cursor += 6;
			}
		}

		return new Mesh(positions, indices, normals, uvs, tangents);
	}
}

/// <summary>One mesh of the ocean grid, and which ring it belongs to: 0 for the centre.</summary>
internal sealed record WaterOceanGridPiece(int Ring, Mesh Mesh);
