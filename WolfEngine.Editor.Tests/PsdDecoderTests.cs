using System.Buffers.Binary;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.Importing;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// Photoshop documents decode to the colour the artist painted, whatever the alpha. Each test writes a PSD in one layout
/// and checks every decoded pixel.
/// </summary>
[TestFixture]
public sealed class PsdDecoderTests
{
	private const int Width = 32;
	private const int Height = 24;

	[TestCase(false, 0)]
	[TestCase(false, 2)]
	[TestCase(true, 0)]
	[TestCase(true, 2)]
	public void SavedAlphaChannel_KeepsTheColourOfPartiallyTransparentTexels(bool packed, int layerCount)
	{
		var pixels = PixelsWithEveryAlpha();
		var psd = new PsdWriter(Width, Height, channels: 4) { Packed = packed, LayerCount = layerCount }.Write(pixels);

		var texture = new StbImageLoader().LoadEmbedded(psd, TextureSemantic.BaseColorTransparent, "leaves");

		Assert.That(texture.Width, Is.EqualTo(Width));
		Assert.That(texture.Height, Is.EqualTo(Height));
		Assert.That(texture.IsSrgb, Is.True);
		Assert.That(texture.MipLevels, Has.Length.EqualTo(1));
		Assert.That(texture.MipLevels[0].Data, Is.EqualTo(pixels));
	}

	[Test]
	public void ToolingImage_DecodesTheSameColourAsTheTextureImport()
	{
		var pixels = PixelsWithEveryAlpha();
		var psd = new PsdWriter(Width, Height, channels: 4) { Packed = true, LayerCount = 1 }.Write(pixels);
		var path = Path.Combine(Path.GetTempPath(), $"wolf-psd-{Guid.NewGuid():N}.psd");
		try
		{
			File.WriteAllBytes(path, psd);

			Assert.That(RgbaImage.Load(path).Pixels, Is.EqualTo(pixels));
			Assert.That(RgbaImage.Identify(path), Is.EqualTo((Width, Height)));
		}
		finally
		{
			File.Delete(path);
		}
	}

	[TestCase(false)]
	[TestCase(true)]
	public void NoAlphaChannel_IsOpaque(bool packed)
	{
		var pixels = PixelsWithEveryAlpha();
		var psd = new PsdWriter(Width, Height, channels: 3) { Packed = packed, LayerCount = -1 }.Write(pixels);

		var image = PsdDecoder.Decode(psd);

		Assert.That(image.Rgba, Is.EqualTo(WithAlpha(pixels, 255)));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void SixteenBitChannels_DecodeToTheirHighByte(bool packed)
	{
		var pixels = PixelsWithEveryAlpha();
		var psd = new PsdWriter(Width, Height, channels: 4) { Packed = packed, BytesPerSample = 2 }.Write(pixels);

		var image = PsdDecoder.Decode(psd);

		Assert.That(image.Rgba, Is.EqualTo(pixels));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void SeveralSavedChannels_UseTheFirstAsAlpha(bool packed)
	{
		var pixels = PixelsWithEveryAlpha();
		var psd = new PsdWriter(Width, Height, channels: 6) { Packed = packed }.Write(pixels);

		var image = PsdDecoder.Decode(psd);

		Assert.That(image.Rgba, Is.EqualTo(pixels));
	}

	[TestCase(-2, null)]
	[TestCase(0, "Mtrn")]
	[TestCase(0, "Mt16")]
	[TestCase(0, "Mt32")]
	public void MergedTransparency_HasItsWhiteMatteRemoved(int layerCount, string? taggedBlock)
	{
		var pixels = PixelsWithEveryAlpha();
		var psd = new PsdWriter(Width, Height, channels: 4) { LayerCount = layerCount, TaggedBlock = taggedBlock }
			.Write(BlendWithWhite(pixels));

		var image = PsdDecoder.Decode(psd);

		for (var offset = 0; offset < pixels.Length; offset += 4)
		{
			var alpha = pixels[offset + 3];
			Assert.That(image.Rgba[offset + 3], Is.EqualTo(alpha));
			if (alpha == 0) continue;

			// The file holds the blend rounded to 8 bits, so half a level there is worth more the lower the alpha is.
			var tolerance = (int)MathF.Ceiling(0.5f * 255.0f / alpha + 0.5f);
			for (var channel = 0; channel < 3; channel++)
			{
				Assert.That(
					(int)image.Rgba[offset + channel],
					Is.EqualTo((int)pixels[offset + channel]).Within(alpha == 255 ? 0 : tolerance),
					$"Channel {channel} at alpha {alpha}.");
			}
		}
	}

	[TestCase("Lr16")]
	[TestCase("Lr32")]
	public void LayersInATaggedBlock_MarkTransparencyByTheirCount(string key)
	{
		var pixels = WithAlpha(PixelsWithEveryAlpha(), 128);
		var saved = new PsdWriter(Width, Height, channels: 4) { TaggedBlock = key, TaggedLayerCount = 1 }.Write(pixels);
		var merged = new PsdWriter(Width, Height, channels: 4) { TaggedBlock = key, TaggedLayerCount = -1 }.Write(pixels);

		Assert.That(PsdDecoder.Decode(saved).Rgba, Is.EqualTo(pixels));
		Assert.That(PsdDecoder.Decode(merged).Rgba, Is.Not.EqualTo(pixels));
	}

	[TestCase(false)]
	[TestCase(true)]
	public void TruncatedImage_Throws(bool packed)
	{
		var psd = new PsdWriter(Width, Height, channels: 4) { Packed = packed }.Write(PixelsWithEveryAlpha());

		Assert.Throws<InvalidOperationException>(() => PsdDecoder.Decode(psd.AsSpan(0, psd.Length - 1)));
		Assert.Throws<InvalidOperationException>(() => PsdDecoder.Decode(psd.AsSpan(0, 30)));
		Assert.Throws<InvalidOperationException>(() => PsdDecoder.Decode(psd.AsSpan(0, 10)));
	}

	[TestCase(4, 2, TestName = "LargeDocument_Throws")]
	[TestCase(24, 4, TestName = "CmykDocument_Throws")]
	[TestCase(22, 32, TestName = "ThirtyTwoBitDocument_Throws")]
	public void UnsupportedDocument_Throws(int headerOffset, int value)
	{
		var psd = new PsdWriter(Width, Height, channels: 4).Write(PixelsWithEveryAlpha());
		BinaryPrimitives.WriteUInt16BigEndian(psd.AsSpan(headerOffset), (ushort)value);

		Assert.Throws<InvalidOperationException>(() => PsdDecoder.Decode(psd));
	}

	/// <summary>Noise in every channel, with rows of flat colour for long runs and every alpha from 0 to 255.</summary>
	private static byte[] PixelsWithEveryAlpha()
	{
		var pixels = new byte[Width * Height * 4];
		new Random(1).NextBytes(pixels);
		Array.Fill(pixels, (byte)40, 0, Width * 4 * 3);
		for (var index = 0; index < Width * Height; index++)
		{
			pixels[(index * 4) + 3] = (byte)index;
		}

		return pixels;
	}

	private static byte[] WithAlpha(byte[] pixels, byte alpha)
	{
		var result = (byte[])pixels.Clone();
		for (var offset = 3; offset < result.Length; offset += 4)
		{
			result[offset] = alpha;
		}

		return result;
	}

	private static byte[] BlendWithWhite(byte[] pixels)
	{
		var result = (byte[])pixels.Clone();
		for (var offset = 0; offset < result.Length; offset += 4)
		{
			var alpha = result[offset + 3] / 255.0f;
			for (var channel = 0; channel < 3; channel++)
			{
				result[offset + channel] = (byte)MathF.Round((result[offset + channel] * alpha) + (255.0f * (1.0f - alpha)));
			}
		}

		return result;
	}

	/// <summary>
	/// Writes RGBA pixels as the merged image of a Photoshop document. Channels past the fourth hold a constant, and the
	/// layer section holds a layer count without layer records, which the decoder does not read.
	/// </summary>
	private sealed class PsdWriter(int width, int height, int channels)
	{
		private const byte ExtraChannelValue = 77;

		public bool Packed { get; init; }
		public int BytesPerSample { get; init; } = 1;
		public int LayerCount { get; init; }
		public string? TaggedBlock { get; init; }
		public int? TaggedLayerCount { get; init; }

		public byte[] Write(byte[] pixels)
		{
			using var stream = new MemoryStream();
			stream.Write("8BPS"u8);
			WriteUInt16(stream, 1);
			stream.Write(new byte[6]);
			WriteUInt16(stream, channels);
			WriteUInt32(stream, height);
			WriteUInt32(stream, width);
			WriteUInt16(stream, BytesPerSample * 8);
			WriteUInt16(stream, 3);

			// Colour mode data is empty in an RGB document. The image resources are arbitrary bytes the decoder skips.
			WriteUInt32(stream, 0);
			WriteUInt32(stream, 6);
			stream.Write(new byte[6]);

			var layerSection = WriteLayerSection();
			WriteUInt32(stream, layerSection.Length);
			stream.Write(layerSection);

			WriteMergedImage(stream, pixels);

			return stream.ToArray();
		}

		private byte[] WriteLayerSection()
		{
			using var stream = new MemoryStream();
			if (LayerCount == 0 && TaggedBlock is null) return [];

			if (LayerCount == 0)
			{
				WriteUInt32(stream, 0);
			}
			else
			{
				WriteUInt32(stream, 4);
				WriteUInt16(stream, LayerCount);
				WriteUInt16(stream, 0);
			}

			// The global layer mask, then a block with an odd length so that the next one follows its padding.
			WriteUInt32(stream, 0);
			if (TaggedBlock is not null)
			{
				WriteTaggedBlock(stream, "Patt", new byte[5]);
				WriteTaggedBlock(stream, TaggedBlock, TaggedLayerCount is { } count ? [(byte)(count >> 8), (byte)count] : []);
			}

			return stream.ToArray();
		}

		private static void WriteTaggedBlock(Stream stream, string key, byte[] data)
		{
			stream.Write("8BIM"u8);
			stream.Write(System.Text.Encoding.ASCII.GetBytes(key));
			WriteUInt32(stream, data.Length);
			stream.Write(data);
			stream.Write(new byte[(4 - (data.Length % 4)) % 4]);
		}

		private void WriteMergedImage(Stream stream, byte[] pixels)
		{
			var rows = new List<byte[]>();
			for (var channel = 0; channel < channels; channel++)
			{
				for (var y = 0; y < height; y++)
				{
					var row = Row(pixels, channel, y);
					rows.Add(Packed ? Pack(row) : row);
				}
			}

			WriteUInt16(stream, Packed ? 1 : 0);
			if (Packed)
			{
				foreach (var row in rows)
				{
					WriteUInt16(stream, row.Length);
				}
			}

			foreach (var row in rows)
			{
				stream.Write(row);
			}
		}

		private byte[] Row(byte[] pixels, int channel, int y)
		{
			var row = new byte[width * BytesPerSample];
			for (var x = 0; x < width; x++)
			{
				var value = channel < 4
					? pixels[(((y * width) + x) * 4) + channel]
					: ExtraChannelValue;
				row[x * BytesPerSample] = value;
				if (BytesPerSample == 2)
				{
					// A low byte that would show up if the decoder read the samples in the wrong order.
					row[(x * BytesPerSample) + 1] = (byte)(x * 7);
				}
			}

			return row;
		}

		/// <summary>Packs repeats of two bytes and up as runs, and everything between them as literals.</summary>
		private static byte[] Pack(byte[] row)
		{
			var packed = new List<byte>();
			var position = 0;
			while (position < row.Length)
			{
				var run = RunLength(row, position);
				if (run > 1)
				{
					packed.Add((byte)(1 - run));
					packed.Add(row[position]);
					position += run;
					continue;
				}

				var literalStart = position;
				while (position < row.Length && position - literalStart < 128 && RunLength(row, position) == 1)
				{
					position++;
				}

				packed.Add((byte)(position - literalStart - 1));
				packed.AddRange(row[literalStart..position]);
			}

			return [.. packed];
		}

		private static int RunLength(byte[] row, int start)
		{
			var length = 1;
			while (length < 128 && start + length < row.Length && row[start + length] == row[start])
			{
				length++;
			}

			return length;
		}

		private static void WriteUInt16(Stream stream, int value)
		{
			Span<byte> bytes = stackalloc byte[2];
			BinaryPrimitives.WriteInt16BigEndian(bytes, unchecked((short)value));
			stream.Write(bytes);
		}

		private static void WriteUInt32(Stream stream, int value)
		{
			Span<byte> bytes = stackalloc byte[4];
			BinaryPrimitives.WriteInt32BigEndian(bytes, value);
			stream.Write(bytes);
		}
	}
}
