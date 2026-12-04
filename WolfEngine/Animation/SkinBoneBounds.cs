using System.Numerics;
using System.Runtime.CompilerServices;

namespace WolfEngine.Animation;

/// <summary>
/// The bind-space box of the vertices each bone of a skinned mesh moves. A skinned vertex is a weighted average of where
/// its bones move it, so every vertex of a pose lies within the union of these boxes, each moved by its bone's skinning
/// matrix. Bounds found that way are in the space the skin is drawn in, so they hold whatever the units of the mesh and
/// its rig, and whatever its bind placement.
/// </summary>
internal sealed class SkinBoneBounds
{
	private static readonly ConditionalWeakTable<Mesh, SkinBoneBounds> Cache = new();

	private readonly int[] _bones;
	private readonly Vector3[] _centers;
	private readonly Vector3[] _extents;

	private SkinBoneBounds(int[] bones, Vector3[] centers, Vector3[] extents)
	{
		_bones = bones;
		_centers = centers;
		_extents = extents;
	}

	/// <summary>How many bones move any vertex.</summary>
	public int BoneCount => _bones.Length;

	/// <summary>The boxes of a skinned mesh, measured once per mesh. A skinned instance shares its source's.</summary>
	public static SkinBoneBounds Get(Mesh mesh)
	{
		ArgumentNullException.ThrowIfNull(mesh);

		return Cache.GetValue(mesh.SkinningSource ?? mesh, Measure);
	}

	/// <summary>Measures the box of each bone that moves a vertex of <paramref name="mesh"/>, from its bind pose.</summary>
	public static SkinBoneBounds Measure(Mesh mesh)
	{
		ArgumentNullException.ThrowIfNull(mesh);

		if (mesh.IsSkinned == false)
		{
			return new SkinBoneBounds([], [], []);
		}

		var vertices = mesh.Vertices;
		var boneIndices = mesh.BoneIndices;
		var boneWeights = mesh.BoneWeights;
		var boneCount = 0;
		for (var i = 0; i < boneIndices.Length; i++)
		{
			if (boneWeights[i] > 0.0f)
			{
				boneCount = Math.Max(boneCount, (int)boneIndices[i] + 1);
			}
		}

		var min = new Vector3[boneCount];
		var max = new Vector3[boneCount];
		var used = new bool[boneCount];
		for (var vertex = 0; vertex < vertices.Length; vertex++)
		{
			var position = new Vector3(vertices[vertex].X, vertices[vertex].Y, vertices[vertex].Z);
			for (var slot = 0; slot < Mesh.InfluencesPerVertex; slot++)
			{
				var influence = (vertex * Mesh.InfluencesPerVertex) + slot;
				if (boneWeights[influence] <= 0.0f)
				{
					continue;
				}

				var bone = (int)boneIndices[influence];
				if (used[bone] == false)
				{
					used[bone] = true;
					min[bone] = position;
					max[bone] = position;
					continue;
				}

				min[bone] = Vector3.Min(min[bone], position);
				max[bone] = Vector3.Max(max[bone], position);
			}
		}

		var bones = new List<int>();
		var centers = new List<Vector3>();
		var extents = new List<Vector3>();
		for (var bone = 0; bone < boneCount; bone++)
		{
			if (used[bone] == false)
			{
				continue;
			}

			bones.Add(bone);
			centers.Add((min[bone] + max[bone]) * 0.5f);
			extents.Add((max[bone] - min[bone]) * 0.5f);
		}

		return new SkinBoneBounds(bones.ToArray(), centers.ToArray(), extents.ToArray());
	}

	/// <summary>
	/// The box holding the mesh posed by <paramref name="palette"/>, in the space the palette maps into. False when the
	/// mesh has no weighted vertex, the palette lacks a bone the mesh uses, or the pose is not finite.
	/// </summary>
	public bool TryGetPoseBounds(ReadOnlySpan<Matrix4x4> palette, out Vector3 min, out Vector3 max)
	{
		min = new Vector3(float.MaxValue);
		max = new Vector3(float.MinValue);
		if (_bones.Length == 0)
		{
			return false;
		}

		for (var i = 0; i < _bones.Length; i++)
		{
			var bone = _bones[i];
			if (bone >= palette.Length)
			{
				return false;
			}

			// Row vectors: an output axis gathers each input axis's extent through the matrix's column for it.
			ref readonly var matrix = ref palette[bone];
			var extent = _extents[i];
			var center = Vector3.Transform(_centers[i], matrix);
			var reach = new Vector3(
				(MathF.Abs(matrix.M11) * extent.X) + (MathF.Abs(matrix.M21) * extent.Y) + (MathF.Abs(matrix.M31) * extent.Z),
				(MathF.Abs(matrix.M12) * extent.X) + (MathF.Abs(matrix.M22) * extent.Y) + (MathF.Abs(matrix.M32) * extent.Z),
				(MathF.Abs(matrix.M13) * extent.X) + (MathF.Abs(matrix.M23) * extent.Y) + (MathF.Abs(matrix.M33) * extent.Z));
			min = Vector3.Min(min, center - reach);
			max = Vector3.Max(max, center + reach);
		}

		return float.IsFinite(min.X) &&
		       float.IsFinite(min.Y) &&
		       float.IsFinite(min.Z) &&
		       float.IsFinite(max.X) &&
		       float.IsFinite(max.Y) &&
		       float.IsFinite(max.Z);
	}
}
