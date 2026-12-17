using System.Numerics;

namespace WolfEngine.Animation;

/// <summary>
/// A clip's <see cref="RootMotionCurves"/> as pieces of constant velocity and yaw rate, integrated between two clip
/// times.
/// </summary>
/// <remarks>
/// Pieces split at every key of the four curves. Each takes its curves' values at its midpoint, which is exact for the
/// step curves the Unity import writes and for linear curves; a cubic curve is approximated per key interval. Within a
/// piece the translation is taken in the frame the piece starts in, as the Unity bake measured each frame, so turning
/// clips follow their arc.
/// </remarks>
internal sealed class RootMotionTrack
{
	/// <summary>A bound on the pieces one integration walks, so a huge time step cannot stall a frame.</summary>
	private const int MaximumPieces = 1 << 16;

	private const float DegreesToRadians = MathF.PI / 180.0f;

	private readonly float[] _starts;
	private readonly Vector3[] _velocities;

	/// <summary>Radians per second.</summary>
	private readonly float[] _yawRates;

	private readonly float _duration;

	private RootMotionTrack(float[] starts, Vector3[] velocities, float[] yawRates, float duration)
	{
		_starts = starts;
		_velocities = velocities;
		_yawRates = yawRates;
		_duration = duration;
	}

	/// <summary>The clip's root motion, or null when it has none of the curves or no length.</summary>
	public static RootMotionTrack? Create(AnimationClip clip)
	{
		ArgumentNullException.ThrowIfNull(clip);

		var x = Find(clip, RootMotionCurves.VelocityX);
		var y = Find(clip, RootMotionCurves.VelocityY);
		var z = Find(clip, RootMotionCurves.VelocityZ);
		var yaw = Find(clip, RootMotionCurves.YawRate);
		if (x is null && y is null && z is null && yaw is null) return null;

		var duration = clip.Duration;
		if (duration <= 0.0f || float.IsFinite(duration) == false) return null;

		var boundaries = new SortedSet<float> { 0.0f };
		AddKeys(boundaries, x, duration);
		AddKeys(boundaries, y, duration);
		AddKeys(boundaries, z, duration);
		AddKeys(boundaries, yaw, duration);

		var starts = boundaries.ToArray();
		var velocities = new Vector3[starts.Length];
		var yawRates = new float[starts.Length];
		var cursorX = 0;
		var cursorY = 0;
		var cursorZ = 0;
		var cursorYaw = 0;
		var moves = false;
		for (var i = 0; i < starts.Length; i++)
		{
			var end = i + 1 < starts.Length ? starts[i + 1] : duration;
			var middle = (starts[i] + end) * 0.5f;
			velocities[i] = new Vector3(
				Evaluate(x, middle, ref cursorX),
				Evaluate(y, middle, ref cursorY),
				Evaluate(z, middle, ref cursorZ));
			yawRates[i] = Evaluate(yaw, middle, ref cursorYaw) * DegreesToRadians;
			if (velocities[i] != Vector3.Zero || yawRates[i] != 0.0f)
			{
				moves = true;
			}
		}

		return moves ? new RootMotionTrack(starts, velocities, yawRates, duration) : null;
	}

	/// <summary>
	/// Adds the motion from clip time <paramref name="from"/> to <paramref name="to"/> onto <paramref name="translation"/>
	/// and <paramref name="yaw"/>. Translation is added in the frame <paramref name="yaw"/> describes, and the yaw grows as
	/// the clip turns. A looping clip wraps; any other holds still outside its length. Time running backwards, as after a
	/// seek, adds nothing.
	/// </summary>
	public void Integrate(float from, float to, bool loop, ref Vector3 translation, ref float yaw)
	{
		if (float.IsFinite(from) == false || float.IsFinite(to) == false || to <= from)
		{
			return;
		}

		float local;
		float remaining;
		if (loop)
		{
			local = from - MathF.Floor(from / _duration) * _duration;
			remaining = to - from;
		}
		else
		{
			local = Math.Clamp(from, 0.0f, _duration);
			remaining = Math.Clamp(to, 0.0f, _duration) - local;
		}

		if (local >= _duration)
		{
			if (loop == false)
			{
				return;
			}

			local = 0.0f;
		}

		var piece = FindPiece(local);
		for (var walked = 0; remaining > 0.0f && walked < MaximumPieces; walked++)
		{
			var end = piece + 1 < _starts.Length ? _starts[piece + 1] : _duration;
			var length = MathF.Min(end - local, remaining);
			if (length > 0.0f)
			{
				var velocity = _velocities[piece];
				if (velocity != Vector3.Zero)
				{
					translation += Vector3.Transform(velocity * length, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));
				}

				yaw += _yawRates[piece] * length;
				remaining -= length;
			}

			local = end;
			piece++;
			if (piece < _starts.Length)
			{
				continue;
			}

			if (loop == false)
			{
				return;
			}

			local = 0.0f;
			piece = 0;
		}
	}

	private int FindPiece(float time)
	{
		var low = 0;
		var high = _starts.Length - 1;
		while (low < high)
		{
			var middle = (low + high + 1) / 2;
			if (_starts[middle] <= time)
			{
				low = middle;
			}
			else
			{
				high = middle - 1;
			}
		}

		return low;
	}

	private static FloatCurve? Find(AnimationClip clip, string name)
	{
		foreach (var curve in clip.Curves)
		{
			if (string.Equals(curve.Name, name, StringComparison.Ordinal) && curve.Times.Length > 0)
			{
				return curve.Compile();
			}
		}

		return null;
	}

	private static void AddKeys(SortedSet<float> boundaries, FloatCurve? curve, float duration)
	{
		if (curve is null) return;

		foreach (var time in curve.Times)
		{
			if (time > 0.0f && time < duration)
			{
				boundaries.Add(time);
			}
		}
	}

	private static float Evaluate(FloatCurve? curve, float time, ref int cursor)
	{
		return curve is null ? 0.0f : curve.Evaluate(time, ref cursor);
	}
}
