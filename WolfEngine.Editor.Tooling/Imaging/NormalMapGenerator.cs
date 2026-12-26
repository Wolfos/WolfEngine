using System.Numerics;

namespace WolfEngine.Editor.Tooling.Imaging;

/// <summary>
/// Estimates a tangent-space normal map from a colour texture by reading brightness as height, so bright areas stand out.
/// The result follows the engine's convention: green points up the texture (Y+).
/// </summary>
internal static class NormalMapGenerator
{
	/// <summary>Slope of the surface per unit of brightness change between neighbouring pixels.</summary>
	private const float Strength = 4.0f;

	/// <summary>The texture size at which <see cref="ShapeLayers"/> are measured.</summary>
	private const float ReferenceSize = 1024.0f;

	/// <summary>Softened copies of the height added to the fine detail, so larger shapes get relief too.</summary>
	private static readonly (int Radius, float Weight)[] ShapeLayers =
	[
		(2, 1.0f),
		(6, 2.0f)
	];

	/// <summary>
	/// An opaque texture is treated as tiling, so its edges match up. A cutout one is not, and its hidden colour is padded
	/// first so the silhouette does not turn into a ridge.
	/// </summary>
	public static RgbaImage Generate(RgbaImage color)
	{
		var isCutout = AlphaEdgePadding.HasTransparency(color);
		var source = isCutout ? AlphaEdgePadding.Apply(color) : color;
		var field = new HeightField(source.Width, source.Height, tiles: isCutout == false);
		var height = BuildHeight(source, field);
		var output = new RgbaImage(source.Width, source.Height);

		Parallel.For(0, source.Height, y =>
		{
			for (var x = 0; x < source.Width; x++)
			{
				var gradient = field.Gradient(height, x, y) * Strength;

				// Image rows run down while the normal's Y runs up, which cancels the negation of the slope.
				var normal = Vector3.Normalize(new Vector3(-gradient.X, gradient.Y, 1.0f));
				output[x, y] = new RgbaPixel(Pack(normal.X), Pack(normal.Y), Pack(normal.Z));
			}
		});

		return output;
	}

	private static float[] BuildHeight(RgbaImage source, HeightField field)
	{
		var brightness = new float[source.Width * source.Height];
		for (var index = 0; index < brightness.Length; index++)
		{
			var offset = index * 4;
			brightness[index] =
				((source.Pixels[offset] * 0.2126f) +
				(source.Pixels[offset + 1] * 0.7152f) +
				(source.Pixels[offset + 2] * 0.0722f)) / 255.0f;
		}

		// The same feature spans more pixels in a larger texture, so its shapes are wider and shallower per pixel.
		var scale = MathF.Max(1.0f, Math.Max(source.Width, source.Height) / ReferenceSize);
		var height = (float[])brightness.Clone();
		foreach (var (radius, weight) in ShapeLayers)
		{
			var blurred = field.Blur(brightness, (int)MathF.Round(radius * scale));
			var layerWeight = weight * scale;
			for (var index = 0; index < height.Length; index++)
			{
				height[index] += blurred[index] * layerWeight;
			}
		}

		return height;
	}

	private static byte Pack(float value)
	{
		return (byte)MathF.Round(((value * 0.5f) + 0.5f) * 255.0f);
	}

	/// <summary>Neighbourhood operations on a height image that either wraps around or clamps at its edges.</summary>
	private sealed class HeightField(int width, int height, bool tiles)
	{
		/// <summary>The Sobel gradient per pixel, with Y running down the image.</summary>
		public Vector2 Gradient(float[] values, int x, int y)
		{
			var left = Address(x - 1, width);
			var right = Address(x + 1, width);
			var above = Address(y - 1, height) * width;
			var below = Address(y + 1, height) * width;
			var row = y * width;

			var gradientX =
				(values[above + right] + (2.0f * values[row + right]) + values[below + right]) -
				(values[above + left] + (2.0f * values[row + left]) + values[below + left]);
			var gradientY =
				(values[below + left] + (2.0f * values[below + x]) + values[below + right]) -
				(values[above + left] + (2.0f * values[above + x]) + values[above + right]);

			return new Vector2(gradientX, gradientY) / 8.0f;
		}

		/// <summary>Two box blurs in each direction, which is smooth enough not to leave box-shaped ridges.</summary>
		public float[] Blur(float[] values, int radius)
		{
			var current = values;
			for (var pass = 0; pass < 2; pass++)
			{
				var horizontal = new float[values.Length];
				var input = current;
				Parallel.For(0, height, y => BlurLine(input, horizontal, y * width, 1, width, radius));

				var vertical = new float[values.Length];
				Parallel.For(0, width, x => BlurLine(horizontal, vertical, x, width, height, radius));
				current = vertical;
			}

			return current;
		}

		private void BlurLine(float[] source, float[] destination, int start, int stride, int length, int radius)
		{
			var sum = 0.0;
			for (var offset = -radius; offset <= radius; offset++)
			{
				sum += source[start + (Address(offset, length) * stride)];
			}

			var inverseCount = 1.0 / ((2 * radius) + 1);
			for (var position = 0; position < length; position++)
			{
				destination[start + (position * stride)] = (float)(sum * inverseCount);
				sum += source[start + (Address(position + radius + 1, length) * stride)];
				sum -= source[start + (Address(position - radius, length) * stride)];
			}
		}

		private int Address(int position, int length)
		{
			if ((uint)position < (uint)length) return position;
			if (tiles == false) return Math.Clamp(position, 0, length - 1);

			return ((position % length) + length) % length;
		}
	}
}
