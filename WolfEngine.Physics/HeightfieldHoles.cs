using System.Numerics;

namespace WolfEngine.Physics;

/// <summary>
/// Cuts a terrain tile's holes into a Jolt heightfield, cell for cell.
/// </summary>
/// <remarks>
/// <para>
/// Jolt has no hole per cell: a sample set to <see cref="NoCollisionValue"/> removes every triangle that uses it, the
/// six around it. Jolt splits cell (x, y) along its diagonal from sample (x, y) to (x + 1, y + 1), so marking either end
/// of that diagonal removes both of the cell's triangles, along with triangles of the cells around it.
/// </para>
/// <para>
/// Samples are marked so that every hole cell loses both triangles: first every sample whose four cells are all holes,
/// which removes nothing else, then a diagonal end of each hole cell still standing. The solid triangles the second step
/// removes with it are handed back as <see cref="HeightfieldHoleCut.PatchTriangles"/>, a small mesh the collider adds
/// beside the heightfield, so the collision has exactly the cells the renderer cuts out.
/// </para>
/// </remarks>
internal static class HeightfieldHoles
{
	/// <summary>The sample value Jolt treats as no collision (its HeightFieldShapeConstants::cNoCollisionValue).</summary>
	public const float NoCollisionValue = float.MaxValue;

	/// <summary>
	/// Marks a square heightfield's hole samples in place and returns the solid triangles that marking removed, in
	/// sample space: (x, height, z) with x and z in samples and height as stored.
	/// </summary>
	/// <param name="samples">Heights, <paramref name="sampleCount"/> squared, row by row along Z.</param>
	/// <param name="isHole">Whether cell (x, z), between samples x to x + 1 and z to z + 1, is a hole.</param>
	public static HeightfieldHoleCut Cut(float[] samples, int sampleCount, Func<int, int, bool> isHole)
	{
		ArgumentNullException.ThrowIfNull(samples);
		ArgumentNullException.ThrowIfNull(isHole);

		var cells = sampleCount - 1;
		if (cells < 1 ||
		    samples.Length != sampleCount * sampleCount)
		{
			throw new ArgumentException($"A heightfield of {sampleCount} samples a side needs {sampleCount * sampleCount} samples.", nameof(samples));
		}

		var holes = new bool[cells * cells];
		var minX = int.MaxValue;
		var minZ = int.MaxValue;
		var maxX = int.MinValue;
		var maxZ = int.MinValue;
		for (var z = 0; z < cells; z++)
		{
			for (var x = 0; x < cells; x++)
			{
				if (isHole(x, z) == false)
				{
					continue;
				}

				holes[z * cells + x] = true;
				minX = Math.Min(minX, x);
				minZ = Math.Min(minZ, z);
				maxX = Math.Max(maxX, x);
				maxZ = Math.Max(maxZ, z);
			}
		}

		if (minX > maxX)
		{
			return new HeightfieldHoleCut(0, []);
		}

		var original = samples.ToArray();
		var marked = new bool[samples.Length];

		// Samples inside a hole: every cell around them is a hole, so marking them removes nothing solid.
		for (var z = Math.Max(minZ, 1); z <= Math.Min(maxZ + 1, cells - 1); z++)
		{
			for (var x = Math.Max(minX, 1); x <= Math.Min(maxX + 1, cells - 1); x++)
			{
				if (holes[(z - 1) * cells + x - 1] &&
				    holes[(z - 1) * cells + x] &&
				    holes[z * cells + x - 1] &&
				    holes[z * cells + x])
				{
					marked[z * sampleCount + x] = true;
				}
			}
		}

		// Hole cells on the edge of a hole: neither diagonal end is marked yet.
		for (var z = minZ; z <= maxZ; z++)
		{
			for (var x = minX; x <= maxX; x++)
			{
				if (holes[z * cells + x] == false ||
				    marked[z * sampleCount + x] ||
				    marked[(z + 1) * sampleCount + x + 1])
				{
					continue;
				}

				marked[z * sampleCount + x] = true;
			}
		}

		var markedSamples = 0;
		for (var i = 0; i < marked.Length; i++)
		{
			if (marked[i])
			{
				samples[i] = NoCollisionValue;
				markedSamples++;
			}
		}

		// Solid triangles that lost a sample, within one cell of the marked samples.
		var patch = new List<Vector3>();
		for (var z = Math.Max(minZ - 1, 0); z <= Math.Min(maxZ + 1, cells - 1); z++)
		{
			for (var x = Math.Max(minX - 1, 0); x <= Math.Min(maxX + 1, cells - 1); x++)
			{
				if (holes[z * cells + x])
				{
					continue;
				}

				var s00 = z * sampleCount + x;
				var s10 = s00 + 1;
				var s01 = s00 + sampleCount;
				var s11 = s01 + 1;

				// Jolt's triangles, wound so their normals face up: (x, z), (x, z + 1), (x + 1, z + 1) and
				// (x, z), (x + 1, z + 1), (x + 1, z).
				if (marked[s00] || marked[s01] || marked[s11])
				{
					AddTriangle(x, z, s00, x, z + 1, s01, x + 1, z + 1, s11);
				}

				if (marked[s00] || marked[s11] || marked[s10])
				{
					AddTriangle(x, z, s00, x + 1, z + 1, s11, x + 1, z, s10);
				}
			}
		}

		return new HeightfieldHoleCut(markedSamples, patch.ToArray());

		void AddTriangle(int ax, int az, int a, int bx, int bz, int b, int cx, int cz, int c)
		{
			patch.Add(new Vector3(ax, original[a], az));
			patch.Add(new Vector3(bx, original[b], bz));
			patch.Add(new Vector3(cx, original[c], cz));
		}
	}
}

/// <summary>
/// What cutting holes into a heightfield did: how many samples it marked, and the solid triangles that took with them,
/// three corners each, in sample space.
/// </summary>
internal readonly record struct HeightfieldHoleCut(int MarkedSampleCount, Vector3[] PatchTriangles);
