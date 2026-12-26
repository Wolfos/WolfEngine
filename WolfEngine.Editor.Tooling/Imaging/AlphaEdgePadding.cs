namespace WolfEngine.Editor.Tooling.Imaging;

/// <summary>
/// Extends the colour of a cutout texture, such as foliage, under its transparent pixels and leaves its alpha as it was.
/// Paint tools leave white, black or arbitrary colour there, which filtering, mips and block compression blend into the
/// visible edge as a halo.
/// </summary>
internal static class AlphaEdgePadding
{
	/// <summary>Alpha from which a pixel counts as fully opaque, allowing for lossy sources.</summary>
	private const byte SolidAlpha = 250;

	/// <summary>Alpha from which a pixel's colour is reliable enough to extend outward.</summary>
	private const byte SeedAlpha = 32;

	/// <summary>
	/// How far from a solid pixel an antialiased edge reaches. Within it a soft pixel's colour is taken from the solid
	/// one, because it is often already mixed with the background. Soft pixels further out are real translucency.
	/// </summary>
	private const int SoftEdgeDistance = 3;

	/// <summary>Whether any pixel is translucent.</summary>
	public static bool HasTransparency(RgbaImage image)
	{
		return HasPixel(image, alpha => alpha < SolidAlpha);
	}

	/// <summary>Whether any pixel is not fully transparent, so that there is a colour to extend.</summary>
	public static bool HasVisiblePixels(RgbaImage image)
	{
		return HasPixel(image, alpha => alpha > 0);
	}

	/// <summary>
	/// Returns a copy in which every transparent pixel has the colour of the nearest visible one. Alpha is unchanged. An
	/// image without any visible pixel is returned as it is.
	/// </summary>
	public static RgbaImage Apply(RgbaImage image)
	{
		var output = image.Clone();
		CleanSoftEdges(output);
		FillTransparent(output);

		return output;
	}

	private static void CleanSoftEdges(RgbaImage image)
	{
		var pixels = image.Pixels;
		var nearestSolid = NearestSeedMap.Build(image.Width, image.Height, index => Alpha(pixels, index) >= SolidAlpha);
		if (nearestSolid is null) return;

		ForEachPixel(image, index =>
		{
			var alpha = Alpha(pixels, index);
			if (alpha == 0 || alpha >= SolidAlpha) return;

			if (nearestSolid.DistanceSquared(index) <= SoftEdgeDistance * SoftEdgeDistance)
			{
				CopyColor(pixels, nearestSolid[index], index);
			}
		});
	}

	private static void FillTransparent(RgbaImage image)
	{
		var pixels = image.Pixels;
		var threshold = SeedAlpha;
		var nearest = NearestSeedMap.Build(image.Width, image.Height, index => Alpha(pixels, index) >= threshold);
		if (nearest is null)
		{
			// A very faint image has no reliable pixels, so any visible one has to do.
			threshold = 1;
			nearest = NearestSeedMap.Build(image.Width, image.Height, index => Alpha(pixels, index) >= threshold);
		}

		if (nearest is null) return;

		ForEachPixel(image, index =>
		{
			if (Alpha(pixels, index) < threshold)
			{
				CopyColor(pixels, nearest[index], index);
			}
		});
	}

	private static bool HasPixel(RgbaImage image, Func<byte, bool> matches)
	{
		for (var offset = 3; offset < image.Pixels.Length; offset += 4)
		{
			if (matches(image.Pixels[offset])) return true;
		}

		return false;
	}

	private static void ForEachPixel(RgbaImage image, Action<int> action)
	{
		Parallel.For(0, image.Height, y =>
		{
			var end = (y + 1) * image.Width;
			for (var index = y * image.Width; index < end; index++)
			{
				action(index);
			}
		});
	}

	private static byte Alpha(byte[] pixels, int index)
	{
		return pixels[(index * 4) + 3];
	}

	private static void CopyColor(byte[] pixels, int source, int destination)
	{
		pixels.AsSpan(source * 4, 3).CopyTo(pixels.AsSpan(destination * 4, 3));
	}
}
