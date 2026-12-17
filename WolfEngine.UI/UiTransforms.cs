using System.Globalization;
using System.Numerics;

namespace WolfEngine.UI;

internal enum UiTransformKind
{
	Translate,
	Scale,
	Rotate
}

/// <summary>
/// One function of a <c>transform</c> list. A translation keeps its lengths, because a percentage is of the element's
/// own box, which is only known after layout; scale and rotation are plain numbers.
/// </summary>
internal readonly record struct UiTransformOperation(UiTransformKind Kind, UiLength X, UiLength Y, float Angle)
{
	public static UiTransformOperation Translate(UiLength x, UiLength y) => new(UiTransformKind.Translate, x, y, 0);

	public static UiTransformOperation Scale(float x, float y) =>
		new(UiTransformKind.Scale, UiLength.Pixels(x), UiLength.Pixels(y), 0);

	public static UiTransformOperation Rotate(float radians) =>
		new(UiTransformKind.Rotate, UiLength.Pixels(0), UiLength.Pixels(0), radians);
}

/// <summary>
/// A parsed <c>transform</c>: its functions in authored order. Two transforms are equal when they were written the
/// same, so a restyle that keeps the declaration keeps the retained tree's paint.
/// </summary>
internal sealed class UiTransform : IEquatable<UiTransform>
{
	public static UiTransform None { get; } = new("none", []);

	private UiTransform(string source, UiTransformOperation[] operations)
	{
		Source = source;
		Operations = operations;
	}

	public string Source { get; }

	public IReadOnlyList<UiTransformOperation> Operations { get; }

	public bool IsNone => Operations.Count == 0;

	public static bool TryParse(string value, out UiTransform transform)
	{
		transform = None;
		var source = value.Trim();
		if (source.Equals("none", StringComparison.OrdinalIgnoreCase))
		{
			return true;
		}

		var operations = new List<UiTransformOperation>();
		var position = 0;
		while (position < source.Length)
		{
			if (char.IsWhiteSpace(source[position]))
			{
				position++;
				continue;
			}

			var open = source.IndexOf('(', position);
			var close = open < 0 ? -1 : source.IndexOf(')', open);
			if (open <= position || close < 0)
			{
				return false;
			}

			var name = source[position..open].Trim().ToLowerInvariant();
			var arguments = source[(open + 1)..close]
				.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
			if (TryParseFunction(name, arguments, operations) == false)
			{
				return false;
			}

			position = close + 1;
		}

		if (operations.Count == 0)
		{
			return false;
		}

		transform = new UiTransform(source, operations.ToArray());
		return true;
	}

	/// <summary>
	/// The transform as a matrix in logical pixels, about <paramref name="origin"/>, for an element whose box is
	/// <paramref name="size"/>. CSS applies the last function to the element first; with row vectors that makes the
	/// first function the rightmost factor.
	/// </summary>
	public Matrix3x2 Resolve(Vector2 origin, Vector2 size, float viewportWidth, float viewportHeight, float em, float rem)
	{
		var matrix = Matrix3x2.Identity;
		for (var i = Operations.Count - 1; i >= 0; i--)
		{
			var operation = Operations[i];
			var step = operation.Kind switch
			{
				UiTransformKind.Translate => Matrix3x2.CreateTranslation(
					UiCssValues.Resolve(operation.X, viewportWidth, viewportHeight, em, rem, size.X),
					UiCssValues.Resolve(operation.Y, viewportWidth, viewportHeight, em, rem, size.Y)),
				UiTransformKind.Scale => Matrix3x2.CreateScale(operation.X.Value, operation.Y.Value),
				_ => Matrix3x2.CreateRotation(operation.Angle)
			};
			matrix *= step;
		}

		return Matrix3x2.CreateTranslation(-origin) * matrix * Matrix3x2.CreateTranslation(origin);
	}

	public bool Equals(UiTransform? other) =>
		other is not null &&
		string.Equals(Source, other.Source, StringComparison.Ordinal);

	public override bool Equals(object? obj) => obj is UiTransform other && Equals(other);

	public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Source);

	private static bool TryParseFunction(string name, string[] arguments, List<UiTransformOperation> operations)
	{
		switch (name)
		{
			case "translate":
			{
				if (arguments.Length is < 1 or > 2 ||
				    TryTranslation(arguments[0], out var x) == false)
				{
					return false;
				}

				var y = UiLength.Pixels(0);
				if (arguments.Length == 2 &&
				    TryTranslation(arguments[1], out y) == false)
				{
					return false;
				}

				operations.Add(UiTransformOperation.Translate(x, y));
				return true;
			}

			case "translatex":
			case "translatey":
			{
				if (arguments.Length != 1 ||
				    TryTranslation(arguments[0], out var length) == false)
				{
					return false;
				}

				var zero = UiLength.Pixels(0);
				operations.Add(name == "translatex"
					? UiTransformOperation.Translate(length, zero)
					: UiTransformOperation.Translate(zero, length));
				return true;
			}

			case "scale":
			{
				if (arguments.Length is < 1 or > 2 ||
				    TryNumber(arguments[0], out var x) == false)
				{
					return false;
				}

				var y = x;
				if (arguments.Length == 2 &&
				    TryNumber(arguments[1], out y) == false)
				{
					return false;
				}

				operations.Add(UiTransformOperation.Scale(x, y));
				return true;
			}

			case "scalex":
			case "scaley":
			{
				if (arguments.Length != 1 ||
				    TryNumber(arguments[0], out var factor) == false)
				{
					return false;
				}

				operations.Add(name == "scalex"
					? UiTransformOperation.Scale(factor, 1)
					: UiTransformOperation.Scale(1, factor));
				return true;
			}

			case "rotate":
			{
				if (arguments.Length != 1 ||
				    TryAngle(arguments[0], out var radians) == false)
				{
					return false;
				}

				operations.Add(UiTransformOperation.Rotate(radians));
				return true;
			}

			default:
				return false;
		}
	}

	/// <summary>A length or percentage; <c>auto</c> is not a translation.</summary>
	private static bool TryTranslation(string value, out UiLength length)
	{
		return UiCssValues.TryLength(value, out length) &&
		       length.Unit != UiLengthUnit.Auto;
	}

	/// <summary>A scale factor: a number, or a percentage of one.</summary>
	private static bool TryNumber(string value, out float number)
	{
		var percent = value.EndsWith('%');
		var text = percent ? value[..^1] : value;
		if (float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number) == false ||
		    float.IsFinite(number) == false)
		{
			return false;
		}

		if (percent)
		{
			number /= 100.0f;
		}

		return true;
	}

	/// <summary>An angle in <c>deg</c>, <c>rad</c>, <c>grad</c> or <c>turn</c>; a bare zero is allowed, as in CSS.</summary>
	private static bool TryAngle(string value, out float radians)
	{
		radians = 0;
		var (suffix, toRadians) = value switch
		{
			_ when value.EndsWith("deg", StringComparison.Ordinal) => ("deg", MathF.PI / 180.0f),
			_ when value.EndsWith("grad", StringComparison.Ordinal) => ("grad", MathF.PI / 200.0f),
			_ when value.EndsWith("rad", StringComparison.Ordinal) => ("rad", 1.0f),
			_ when value.EndsWith("turn", StringComparison.Ordinal) => ("turn", MathF.Tau),
			_ => ("", 0.0f)
		};

		if (float.TryParse(value[..^suffix.Length], NumberStyles.Float, CultureInfo.InvariantCulture, out var number) == false ||
		    float.IsFinite(number) == false)
		{
			return false;
		}

		if (suffix.Length == 0)
		{
			return number == 0;
		}

		radians = number * toRadians;
		return true;
	}
}

internal static class UiTransforms
{
	public static UiBackgroundPosition CenterOrigin { get; } = new(
		new UiLength(50, UiLengthUnit.Percent),
		new UiLength(50, UiLengthUnit.Percent));
}
