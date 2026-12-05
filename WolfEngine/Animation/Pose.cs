using System.Numerics;

namespace WolfEngine.Animation;

/// <summary>
/// A single bone's local transform. Poses are kept as decomposed TRS rather than matrices
/// because blending and retargeting both need to operate on rotation separately; a baked matrix
/// pose cannot be blended correctly and cannot be retargeted at all.
/// </summary>
public struct BoneTransform
{
	public Vector3 Position;
	public Quaternion Rotation;
	public Vector3 Scale;

	public BoneTransform(Vector3 position, Quaternion rotation, Vector3 scale)
	{
		Position = position;
		Rotation = rotation;
		Scale = scale;
	}

	public static BoneTransform Identity => new(Vector3.Zero, Quaternion.Identity, Vector3.One);

	/// <summary>Composes to a row-vector matrix, matching <c>TransformSystem.ComposeTRS</c>.</summary>
	public readonly Matrix4x4 ToMatrix()
	{
		var matrix = Matrix4x4.CreateFromQuaternion(Rotation);

		// Scale the basis rows and set translation directly: identical row-vector TRS,
		// without two general 4x4 matrix multiplications per bone.
		matrix.M11 *= Scale.X;
		matrix.M12 *= Scale.X;
		matrix.M13 *= Scale.X;
		matrix.M21 *= Scale.Y;
		matrix.M22 *= Scale.Y;
		matrix.M23 *= Scale.Y;
		matrix.M31 *= Scale.Z;
		matrix.M32 *= Scale.Z;
		matrix.M33 *= Scale.Z;
		matrix.M41 = Position.X;
		matrix.M42 = Position.Y;
		matrix.M43 = Position.Z;
		return matrix;
	}

	public static BoneTransform FromMatrix(in Matrix4x4 matrix)
	{
		if (Matrix4x4.Decompose(matrix, out var scale, out var rotation, out var translation) == false)
		{
			return Identity;
		}

		return new BoneTransform(translation, rotation, scale);
	}

	public static BoneTransform Lerp(in BoneTransform a, in BoneTransform b, float weight) =>
		new(
			Vector3.Lerp(a.Position, b.Position, weight),
			QuaternionMath.Nlerp(a.Rotation, b.Rotation, weight),
			Vector3.Lerp(a.Scale, b.Scale, weight));
}

/// <summary>
/// The output of any pose source: local-space bone transforms, local transforms for animated
/// non-bone targets, and the values of any scalar property tracks. All three live in one container
/// deliberately, so that when the animator graph arrives it blends everything a clip can drive
/// through a single code path instead of growing a parallel system per track kind.
/// </summary>
public sealed class Pose
{
	private Matrix4x4[] _modelSpaceScratch = Array.Empty<Matrix4x4>();

	public Pose(int boneCount, int transformCount = 0, int valueCount = 0)
	{
		ArgumentOutOfRangeException.ThrowIfNegative(boneCount);
		ArgumentOutOfRangeException.ThrowIfNegative(transformCount);
		ArgumentOutOfRangeException.ThrowIfNegative(valueCount);
		Bones = new BoneTransform[boneCount];
		Transforms = new BoneTransform[transformCount];
		Values = new float[valueCount];
		ValueWeights = new float[valueCount];
	}

	/// <summary>Local transforms indexed by skeleton bone index.</summary>
	public BoneTransform[] Bones { get; }

	/// <summary>Local transforms for animated targets that are not skeleton bones, indexed by non-bone track slot.</summary>
	public BoneTransform[] Transforms { get; }

	/// <summary>Scalar property values, indexed by property track.</summary>
	public float[] Values { get; }

	/// <summary>
	/// How much of each of <see cref="Values"/> comes from clips that animate it, from 0 to 1: 1 where every
	/// contributing clip has the track or curve, 0 where none does and the value is the default. Blending interpolates
	/// it like the value, and curve blend modes read it to tell a curve a pose lacks from one that is 0.
	/// </summary>
	public float[] ValueWeights { get; }

	public int BoneCount => Bones.Length;

	public void SetToBindPose(Skeleton skeleton)
	{
		ArgumentNullException.ThrowIfNull(skeleton);
		var count = Math.Min(Bones.Length, skeleton.BoneCount);
		for (var i = 0; i < count; i++)
		{
			Bones[i] = skeleton.BindPoseLocal[i];
		}

		for (var i = 0; i < Transforms.Length; i++)
		{
			Transforms[i] = BoneTransform.Identity;
		}

		Array.Clear(Values);
		Array.Clear(ValueWeights);
	}

	public void CopyFrom(Pose other)
	{
		ArgumentNullException.ThrowIfNull(other);
		Array.Copy(other.Bones, Bones, Math.Min(other.Bones.Length, Bones.Length));
		Array.Copy(other.Transforms, Transforms, Math.Min(other.Transforms.Length, Transforms.Length));
		CopyValuesFrom(other);
	}

	/// <summary>Copies <see cref="Values"/> and <see cref="ValueWeights"/> only, leaving bones and transforms as they are.</summary>
	public void CopyValuesFrom(Pose other)
	{
		ArgumentNullException.ThrowIfNull(other);
		var count = Math.Min(other.Values.Length, Values.Length);
		Array.Copy(other.Values, Values, count);
		Array.Copy(other.ValueWeights, ValueWeights, count);
	}

	/// <summary>
	/// Per-element interpolation from <paramref name="a"/> to <paramref name="b"/>.
	/// </summary>
	public static void Blend(Pose a, Pose b, float weight, Pose destination, ReadOnlySpan<float> boneMask = default)
	{
		ArgumentNullException.ThrowIfNull(a);
		ArgumentNullException.ThrowIfNull(b);
		ArgumentNullException.ThrowIfNull(destination);

		var boneCount = Math.Min(destination.Bones.Length, Math.Min(a.Bones.Length, b.Bones.Length));
		if (boneMask.IsEmpty == false && boneMask.Length < boneCount)
		{
			throw new ArgumentException("Mask must cover every blended bone.", nameof(boneMask));
		}

		for (var i = 0; i < boneCount; i++)
		{
			var boneWeight = boneMask.IsEmpty ? weight : weight * boneMask[i];
			destination.Bones[i] = boneWeight == 0 ? a.Bones[i] : boneWeight == 1 ? b.Bones[i] : BoneTransform.Lerp(a.Bones[i], b.Bones[i], boneWeight);
		}

		var transformCount = Math.Min(destination.Transforms.Length, Math.Min(a.Transforms.Length, b.Transforms.Length));
		for (var i = 0; i < transformCount; i++)
		{
			destination.Transforms[i] = weight == 0 ? a.Transforms[i] : weight == 1 ? b.Transforms[i] : BoneTransform.Lerp(a.Transforms[i], b.Transforms[i], weight);
		}

		BlendValues(a, b, weight, destination);
	}

	/// <summary>
	/// Blends <see cref="Values"/> and <see cref="ValueWeights"/> only, each value by its mode in
	/// <paramref name="modes"/>, or by <see cref="AnimationCurveBlendMode.BlendByWeight"/> where that is empty.
	/// </summary>
	public static void BlendValues(Pose a, Pose b, float weight, Pose destination, ReadOnlySpan<AnimationCurveBlendMode> modes = default)
	{
		ArgumentNullException.ThrowIfNull(a);
		ArgumentNullException.ThrowIfNull(b);
		ArgumentNullException.ThrowIfNull(destination);

		var valueCount = Math.Min(destination.Values.Length, Math.Min(a.Values.Length, b.Values.Length));
		if (modes.IsEmpty == false && modes.Length < valueCount)
		{
			throw new ArgumentException("Modes must cover every blended value.", nameof(modes));
		}

		for (var i = 0; i < valueCount; i++)
		{
			var mode = modes.IsEmpty ? AnimationCurveBlendMode.BlendByWeight : modes[i];
			BlendValue(
				mode,
				a.Values[i],
				a.ValueWeights[i],
				b.Values[i],
				b.ValueWeights[i],
				weight,
				out destination.Values[i],
				out destination.ValueWeights[i]);
		}
	}

	/// <summary>
	/// Combines one value of a base pose with an overlay's under <paramref name="mode"/>. A pose's value is already scaled
	/// by its weight, since a clip without the curve contributes 0, so the overlay's own value where it has the curve is
	/// <paramref name="overlay"/> / <paramref name="overlayWeight"/>.
	/// </summary>
	public static void BlendValue(
		AnimationCurveBlendMode mode,
		float baseValue,
		float baseWeight,
		float overlay,
		float overlayWeight,
		float weight,
		out float value,
		out float valueWeight)
	{
		if (weight <= 0)
		{
			value = baseValue;
			valueWeight = baseWeight;
			return;
		}

		switch (mode)
		{
			case AnimationCurveBlendMode.UseBaseWhenMissing:
			{
				var share = weight * overlayWeight;
				value = baseValue * (1 - share) + overlay * weight;
				valueWeight = baseWeight * (1 - share) + share;
				break;
			}

			case AnimationCurveBlendMode.Override:
			{
				value = baseValue * (1 - overlayWeight) + overlay;
				valueWeight = baseWeight * (1 - overlayWeight) + overlayWeight;
				break;
			}

			case AnimationCurveBlendMode.Max:
			{
				value = overlayWeight > 0 ? MathF.Max(baseValue, overlay) : baseValue;
				valueWeight = MathF.Max(baseWeight, overlayWeight);
				break;
			}

			default:
			{
				value = weight >= 1 ? overlay : float.Lerp(baseValue, overlay, weight);
				valueWeight = weight >= 1 ? overlayWeight : float.Lerp(baseWeight, overlayWeight, weight);
				break;
			}
		}
	}

	/// <summary>
	/// Converts local bone transforms into the matrices the skinning shader consumes.
	/// One forward pass suffices because <see cref="Skeleton"/> guarantees parents precede children.
	/// </summary>
	public void ComputeSkinningMatrices(Skeleton skeleton, Span<Matrix4x4> destination)
	{
		ArgumentNullException.ThrowIfNull(skeleton);
		var boneCount = skeleton.BoneCount;
		if (destination.Length < boneCount)
		{
			throw new ArgumentException(
				$"Destination must hold at least {boneCount} matrices, but holds {destination.Length}.",
				nameof(destination));
		}

		if (Bones.Length < boneCount)
		{
			throw new InvalidOperationException(
				$"Pose holds {Bones.Length} bones but skeleton '{skeleton.Name}' has {boneCount}.");
		}

		if (_modelSpaceScratch.Length < boneCount)
		{
			_modelSpaceScratch = new Matrix4x4[boneCount];
		}

		var parents = skeleton.ParentIndices;
		var inverseBind = skeleton.InverseBindMatrices;
		for (var i = 0; i < boneCount; i++)
		{
			var local = Bones[i].ToMatrix();
			var parentIndex = parents[i];
			_modelSpaceScratch[i] = parentIndex >= 0
				? local * _modelSpaceScratch[parentIndex]
				: local;

			destination[i] = inverseBind[i] * _modelSpaceScratch[i];
		}
	}

	/// <summary>Model-space matrix of a single bone. Valid only after <see cref="ComputeSkinningMatrices"/>.</summary>
	public Matrix4x4 GetModelSpaceMatrix(int boneIndex)
	{
		if (boneIndex < 0 || boneIndex >= _modelSpaceScratch.Length)
		{
			return Matrix4x4.Identity;
		}

		return _modelSpaceScratch[boneIndex];
	}
}
