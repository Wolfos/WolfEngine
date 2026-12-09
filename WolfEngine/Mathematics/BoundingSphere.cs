using System.Numerics;

namespace WolfEngine.Mathematics;

/// <remarks>
/// Implements equality itself: the default for a struct of floats compares by reflection and boxes every field.
/// </remarks>
public readonly struct BoundingSphere : IEquatable<BoundingSphere>
{
	public BoundingSphere(Vector3 center, float radius)
	{
		Center = center;
		Radius = radius;
	}

	public Vector3 Center { get; }

	public float Radius { get; }

	public bool Equals(BoundingSphere other)
	{
		return Center.Equals(other.Center) && Radius.Equals(other.Radius);
	}

	public override bool Equals(object? obj)
	{
		return obj is BoundingSphere other && Equals(other);
	}

	public override int GetHashCode()
	{
		return HashCode.Combine(Center, Radius);
	}

	public static bool operator ==(BoundingSphere left, BoundingSphere right)
	{
		return left.Equals(right);
	}

	public static bool operator !=(BoundingSphere left, BoundingSphere right)
	{
		return left.Equals(right) == false;
	}
}
