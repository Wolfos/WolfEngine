using System.Numerics;
using System.Runtime.InteropServices;

namespace WolfEngine.Rendering;

[StructLayout(LayoutKind.Sequential)]
public struct ColorRGBA : IEquatable<ColorRGBA>
{
	public ColorRGBA(Vector4 value)
		: this(value.X, value.Y, value.Z, value.W)
	{
	}

	public ColorRGBA(float r, float g, float b, float a)
	{
		R = r;
		G = g;
		B = b;
		A = a;
	}

	public float R;
	public float G;
	public float B;
	public float A;

	public Vector4 ToVector4() => new(R, G, B, A);
	public Vector3 ToVector3() => new(R, G, B);

	public static ColorRGBA FromVector4(Vector4 value)
	{
		return new ColorRGBA(r: value.X, g: value.Y, b: value.Z, a: value.W);
	}

	public readonly bool Equals(ColorRGBA other)
	{
		return R.Equals(other.R) &&
		       G.Equals(other.G) &&
		       B.Equals(other.B) &&
		       A.Equals(other.A);
	}

	public override readonly bool Equals(object? obj)
	{
		return obj is ColorRGBA other && Equals(other);
	}

	public override readonly int GetHashCode()
	{
		return HashCode.Combine(R, G, B, A);
	}

	public static bool operator ==(ColorRGBA left, ColorRGBA right)
	{
		return left.Equals(right);
	}

	public static bool operator !=(ColorRGBA left, ColorRGBA right)
	{
		return left.Equals(right) == false;
	}

	public static implicit operator Vector4(ColorRGBA value) => value.ToVector4();
	public static implicit operator Vector3(ColorRGBA value) => value.ToVector3();
	public static implicit operator ColorRGBA(Vector4 value) => FromVector4(value);

	public static ColorRGBA White => new(1.0f, 1.0f, 1.0f, 1.0f);
	public static ColorRGBA Black => new(0.0f, 0.0f, 0.0f, 1.0f);
	public static ColorRGBA Red => new(1.0f, 0.0f, 0.0f, 1.0f);
	public static ColorRGBA Green => new(0.0f, 1.0f, 0.0f, 1.0f);
	public static ColorRGBA Blue => new(0.0f, 0.0f, 1.0f, 1.0f);
	public static ColorRGBA Cyan => new(0.0f, 1.0f, 1.0f, 1.0f);
	public static ColorRGBA Magenta => new(1.0f, 0.0f, 1.0f, 1.0f);
	public static ColorRGBA Yellow => new(1.0f, 1.0f, 0.0f, 1.0f);
}
