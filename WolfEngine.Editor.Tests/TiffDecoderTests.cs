using System.Buffers.Binary;
using System.IO.Compression;
using WolfEngine.Editor.Tooling.Imaging;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// TIFF albedo maps, which Unity reads and stb_image does not, decode with their alpha. Each test writes a TIFF in one
/// layout and checks every decoded pixel.
/// </summary>
[TestFixture]
public sealed class TiffDecoderTests
{
	private const int None = 1;
	private const int Lzw = 5;
	private const int Deflate = 8;
	private const int PackBits = 32773;

	[Test]
	public void PhotoshopRgbaWithUnspecifiedAlpha_KeepsTheCutoutInAlpha()
	{
		// The By Coin and Blade grass albedo's layout: uncompressed, one strip, the fourth sample unspecified extra.
		var pixels = RandomSamples(32 * 16 * 4, 8, seed: 1);
		var tiff = new TiffWriter(32, 16, 8, photometric: 2, samplesPerPixel: 4) { ExtraSamples = [0] }.Write(pixels);

		var image = TiffDecoder.Decode(tiff);

		Assert.That(image.Width, Is.EqualTo(32));
		Assert.That(image.Height, Is.EqualTo(16));
		Assert.That(image.Pixels, Is.EqualTo(ToBytes(pixels)));
	}

	[Test]
	public void BigEndian_DecodesTheSamePixels()
	{
		var pixels = RandomSamples(9 * 7 * 4, 8, seed: 2);
		var tiff = new TiffWriter(9, 7, 8, photometric: 2, samplesPerPixel: 4) { BigEndian = true, ExtraSamples = [2], RowsPerStrip = 3 }.Write(pixels);

		var image = TiffDecoder.Decode(tiff);

		Assert.That(image.Pixels, Is.EqualTo(ToBytes(pixels)));
	}

	[TestCase(Lzw, 1)]
	[TestCase(Lzw, 2)]
	[TestCase(Deflate, 2)]
	[TestCase(PackBits, 1)]
	public void CompressedStrips_DecodeExactly(int compression, int predictor)
	{
		// Noise fills the LZW table past every code width change and its clear; the flat rows exercise long runs.
		var pixels = RandomSamples(64 * 48 * 4, 8, seed: 3);
		Array.Fill(pixels, (ushort)200, 0, 64 * 4 * 5);
		var writer = new TiffWriter(64, 48, 8, photometric: 2, samplesPerPixel: 4)
		{
			Compression = compression,
			Predictor = predictor,
			ExtraSamples = [2],
			RowsPerStrip = 7
		};

		var image = TiffDecoder.Decode(writer.Write(pixels));

		Assert.That(image.Pixels, Is.EqualTo(ToBytes(pixels)));
	}

	[Test]
	public void SixteenBitRgb_RoundsToEightBitsAndIsOpaque()
	{
		var samples = new ushort[] { 0, 65535, 32896, 257, 1000, 64000 };
		var tiff = new TiffWriter(2, 1, 16, photometric: 2, samplesPerPixel: 3) { BigEndian = true, Compression = Deflate, Predictor = 2 }.Write(samples);

		var image = TiffDecoder.Decode(tiff);

		Assert.That(image[0, 0], Is.EqualTo(new RgbaPixel(0, 255, 128, 255)));
		Assert.That(image[1, 0], Is.EqualTo(new RgbaPixel(1, 4, 249, 255)));
	}

	[Test]
	public void TiledPlanarRgba_PlacesEveryTileAndClipsTheEdges()
	{
		const int width = 40;
		const int height = 24;
		var pixels = RandomSamples(width * height * 4, 8, seed: 4);
		var writer = new TiffWriter(width, height, 8, photometric: 2, samplesPerPixel: 4)
		{
			Compression = Lzw,
			Planar = true,
			TileSize = 16,
			ExtraSamples = [2]
		};

		var image = TiffDecoder.Decode(writer.Write(pixels));

		Assert.That(image.Pixels, Is.EqualTo(ToBytes(pixels)));
	}

	[Test]
	public void Greyscale_ExpandsToRgb_AndWhiteIsZeroInverts()
	{
		var samples = new ushort[] { 0, 64, 255 };
		var blackIsZero = TiffDecoder.Decode(new TiffWriter(3, 1, 8, photometric: 1, samplesPerPixel: 1) { Compression = PackBits }.Write(samples));
		var whiteIsZero = TiffDecoder.Decode(new TiffWriter(3, 1, 8, photometric: 0, samplesPerPixel: 1).Write(samples));

		Assert.That(blackIsZero[1, 0], Is.EqualTo(new RgbaPixel(64, 64, 64, 255)));
		Assert.That(whiteIsZero[0, 0], Is.EqualTo(new RgbaPixel(255, 255, 255, 255)));
		Assert.That(whiteIsZero[1, 0], Is.EqualTo(new RgbaPixel(191, 191, 191, 255)));
	}

	[Test]
	public void Palette_LooksUpEachIndex()
	{
		var colorMap = new ushort[3 * 256];
		colorMap[5] = 0xFF00;
		colorMap[256 + 5] = 0x8000;
		colorMap[512 + 5] = 0x1000;
		var tiff = new TiffWriter(1, 1, 8, photometric: 3, samplesPerPixel: 1) { ColorMap = colorMap }.Write([5]);

		var image = TiffDecoder.Decode(tiff);

		Assert.That(image[0, 0], Is.EqualTo(new RgbaPixel(255, 128, 16, 255)));
	}

	[Test]
	public void AssociatedAlpha_IsUnpremultiplied()
	{
		var tiff = new TiffWriter(1, 1, 8, photometric: 2, samplesPerPixel: 4) { ExtraSamples = [1] }.Write([50, 100, 0, 128]);

		var image = TiffDecoder.Decode(tiff);

		Assert.That(image[0, 0], Is.EqualTo(new RgbaPixel(100, 199, 0, 128)));
	}

	[Test]
	public void UnsupportedCompression_ThrowsWhatAnUnreadableImageThrows()
	{
		var tiff = new TiffWriter(1, 1, 8, photometric: 2, samplesPerPixel: 3).Write([1, 2, 3]);
		var compressionEntry = FindEntry(tiff, 259);
		BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(compressionEntry + 8), 7);

		Assert.That(() => TiffDecoder.Decode(tiff), Throws.InvalidOperationException.With.Message.Contains("compression 7"));
	}

	[Test]
	public void RgbaImage_LoadsAndIdentifiesTiffFiles()
	{
		var path = Path.Combine(Path.GetTempPath(), $"WolfEngineTiff_{Guid.NewGuid():N}.tif");
		var pixels = RandomSamples(5 * 3 * 4, 8, seed: 5);
		File.WriteAllBytes(path, new TiffWriter(5, 3, 8, photometric: 2, samplesPerPixel: 4) { ExtraSamples = [2] }.Write(pixels));
		try
		{
			Assert.That(RgbaImage.Identify(path), Is.EqualTo((5, 3)));
			Assert.That(RgbaImage.Load(path).Pixels, Is.EqualTo(ToBytes(pixels)));
		}
		finally
		{
			File.Delete(path);
		}
	}

	private static ushort[] RandomSamples(int count, int bits, int seed)
	{
		var random = new Random(seed);
		var samples = new ushort[count];
		for (var index = 0; index < count; index++)
		{
			samples[index] = (ushort)random.Next(1 << bits);
		}

		return samples;
	}

	private static byte[] ToBytes(ushort[] samples)
	{
		return samples.Select(sample => (byte)sample).ToArray();
	}

	/// <summary>The byte offset of a little-endian file's first-directory entry for a tag.</summary>
	private static int FindEntry(byte[] tiff, ushort tag)
	{
		var directory = (int)BinaryPrimitives.ReadUInt32LittleEndian(tiff.AsSpan(4));
		var count = BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(directory));
		for (var index = 0; index < count; index++)
		{
			var entry = directory + 2 + (index * 12);
			if (BinaryPrimitives.ReadUInt16LittleEndian(tiff.AsSpan(entry)) == tag) return entry;
		}

		throw new InvalidOperationException($"Tag {tag} is not in the file.");
	}

	/// <summary>Writes one TIFF image from interleaved samples, in whichever layout the test sets.</summary>
	private sealed class TiffWriter(int width, int height, int bits, int photometric, int samplesPerPixel)
	{
		public bool BigEndian { get; init; }
		public int Compression { get; init; } = None;
		public int Predictor { get; init; } = 1;
		public bool Planar { get; init; }
		public int? TileSize { get; init; }
		public int RowsPerStrip { get; init; } = int.MaxValue;
		public ushort[] ExtraSamples { get; init; } = [];
		public ushort[] ColorMap { get; init; } = [];

		public byte[] Write(ushort[] samples)
		{
			var chunkWidth = TileSize ?? width;
			var chunkHeight = TileSize ?? Math.Min(RowsPerStrip, height);
			var planes = Planar ? samplesPerPixel : 1;
			var samplesPerChunkPixel = Planar ? 1 : samplesPerPixel;
			var chunksAcross = (width + chunkWidth - 1) / chunkWidth;
			var chunksDown = (height + chunkHeight - 1) / chunkHeight;
			var chunks = new List<byte[]>();

			for (var plane = 0; plane < planes; plane++)
			{
				for (var chunkY = 0; chunkY < chunksDown; chunkY++)
				{
					for (var chunkX = 0; chunkX < chunksAcross; chunkX++)
					{
						var rows = TileSize is null ? Math.Min(chunkHeight, height - (chunkY * chunkHeight)) : chunkHeight;
						var values = new ushort[chunkWidth * rows * samplesPerChunkPixel];
						for (var row = 0; row < rows; row++)
						{
							for (var column = 0; column < chunkWidth; column++)
							{
								var x = (chunkX * chunkWidth) + column;
								var y = (chunkY * chunkHeight) + row;
								if (x >= width || y >= height) continue;

								for (var sample = 0; sample < samplesPerChunkPixel; sample++)
								{
									var source = (((y * width) + x) * samplesPerPixel) + (Planar ? plane : sample);
									values[(((row * chunkWidth) + column) * samplesPerChunkPixel) + sample] = samples[source];
								}
							}
						}

						if (Predictor == 2)
						{
							ApplyPredictor(values, rows, chunkWidth * samplesPerChunkPixel, samplesPerChunkPixel);
						}

						chunks.Add(Compress(Serialize(values)));
					}
				}
			}

			return Assemble(chunks, chunkWidth, chunkHeight);
		}

		private void ApplyPredictor(ushort[] values, int rows, int rowSamples, int stride)
		{
			var mask = (1 << bits) - 1;
			for (var row = 0; row < rows; row++)
			{
				for (var sample = rowSamples - 1; sample >= stride; sample--)
				{
					var index = (row * rowSamples) + sample;
					values[index] = (ushort)((values[index] - values[index - stride]) & mask);
				}
			}
		}

		private byte[] Serialize(ushort[] values)
		{
			if (bits == 8)
			{
				return values.Select(value => (byte)value).ToArray();
			}

			var bytes = new byte[values.Length * 2];
			for (var index = 0; index < values.Length; index++)
			{
				if (BigEndian)
				{
					BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(index * 2), values[index]);
				}
				else
				{
					BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(index * 2), values[index]);
				}
			}

			return bytes;
		}

		private byte[] Compress(byte[] raw)
		{
			switch (Compression)
			{
				case Lzw:
					return EncodeLzw(raw);

				case Deflate:
					using (var output = new MemoryStream())
					{
						using (var zlib = new ZLibStream(output, CompressionLevel.Optimal))
						{
							zlib.Write(raw);
						}

						return output.ToArray();
					}

				case PackBits:
					return EncodePackBits(raw);

				default:
					return raw;
			}
		}

		private byte[] Assemble(List<byte[]> chunks, int chunkWidth, int chunkHeight)
		{
			var body = new List<byte>();
			var entries = new SortedDictionary<ushort, (ushort Type, uint[] Values)>();
			var offsets = new uint[chunks.Count];
			for (var index = 0; index < chunks.Count; index++)
			{
				offsets[index] = (uint)(8 + body.Count);
				body.AddRange(chunks[index]);
				if (body.Count % 2 == 1)
				{
					body.Add(0);
				}
			}

			entries[256] = (4, [(uint)width]);
			entries[257] = (4, [(uint)height]);
			entries[258] = (3, Enumerable.Repeat((uint)bits, samplesPerPixel).ToArray());
			entries[259] = (3, [(uint)Compression]);
			entries[262] = (3, [(uint)photometric]);
			entries[277] = (3, [(uint)samplesPerPixel]);
			entries[284] = (3, [Planar ? 2u : 1u]);
			if (Predictor != 1)
			{
				entries[317] = (3, [(uint)Predictor]);
			}

			if (ColorMap.Length > 0)
			{
				entries[320] = (3, ColorMap.Select(value => (uint)value).ToArray());
			}

			if (ExtraSamples.Length > 0)
			{
				entries[338] = (3, ExtraSamples.Select(value => (uint)value).ToArray());
			}

			var counts = chunks.Select(chunk => (uint)chunk.Length).ToArray();
			if (TileSize is null)
			{
				entries[273] = (4, offsets);
				entries[278] = (4, [(uint)chunkHeight]);
				entries[279] = (4, counts);
			}
			else
			{
				entries[322] = (3, [(uint)chunkWidth]);
				entries[323] = (3, [(uint)chunkHeight]);
				entries[324] = (4, offsets);
				entries[325] = (4, counts);
			}

			// Values that don't fit in an entry go after the image data, then the directory.
			var outOfLine = new Dictionary<ushort, uint>();
			foreach (var (tag, (type, values)) in entries)
			{
				var size = type == 3 ? 2 : 4;
				if (size * values.Length <= 4) continue;

				outOfLine[tag] = (uint)(8 + body.Count);
				foreach (var value in values)
				{
					body.AddRange(Encode(value, size));
				}
			}

			var directoryOffset = (uint)(8 + body.Count);
			var file = new List<byte>();
			file.AddRange(BigEndian ? "MM"u8.ToArray() : "II"u8.ToArray());
			file.AddRange(Encode(42, 2));
			file.AddRange(Encode(directoryOffset, 4));
			file.AddRange(body);
			file.AddRange(Encode((uint)entries.Count, 2));
			foreach (var (tag, (type, values)) in entries)
			{
				var size = type == 3 ? 2 : 4;
				file.AddRange(Encode(tag, 2));
				file.AddRange(Encode(type, 2));
				file.AddRange(Encode((uint)values.Length, 4));
				if (outOfLine.TryGetValue(tag, out var offset))
				{
					file.AddRange(Encode(offset, 4));
				}
				else
				{
					var inline = values.SelectMany(value => Encode(value, size)).ToList();
					while (inline.Count < 4)
					{
						inline.Add(0);
					}

					file.AddRange(inline);
				}
			}

			file.AddRange(Encode(0, 4));

			return file.ToArray();
		}

		private byte[] Encode(uint value, int size)
		{
			var bytes = new byte[size];
			if (size == 2)
			{
				if (BigEndian)
				{
					BinaryPrimitives.WriteUInt16BigEndian(bytes, (ushort)value);
				}
				else
				{
					BinaryPrimitives.WriteUInt16LittleEndian(bytes, (ushort)value);
				}
			}
			else if (BigEndian)
			{
				BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
			}
			else
			{
				BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
			}

			return bytes;
		}

		/// <summary>TIFF LZW as libtiff writes it: widths grow when the table reaches 512, 1024 and 2048, clearing at 4093.</summary>
		private static byte[] EncodeLzw(byte[] raw)
		{
			const int clearCode = 256;
			const int endCode = 257;
			var output = new List<byte>();
			var bitBuffer = 0L;
			var bitCount = 0;
			var width = 9;
			var nextCode = 258;
			var table = new Dictionary<(int Prefix, byte Suffix), int>();

			void Emit(int code)
			{
				bitBuffer = (bitBuffer << width) | (uint)code;
				bitCount += width;
				while (bitCount >= 8)
				{
					output.Add((byte)(bitBuffer >> (bitCount - 8)));
					bitCount -= 8;
				}
			}

			void Grow()
			{
				nextCode++;
				if (nextCode >= 1 << width && width < 12)
				{
					width++;
				}
			}

			Emit(clearCode);
			var current = -1;
			foreach (var value in raw)
			{
				if (current == -1)
				{
					current = value;
					continue;
				}

				if (table.TryGetValue((current, value), out var known))
				{
					current = known;
					continue;
				}

				Emit(current);
				table[(current, value)] = nextCode;
				Grow();
				if (nextCode == 4093)
				{
					Emit(clearCode);
					table.Clear();
					nextCode = 258;
					width = 9;
				}

				current = value;
			}

			if (current != -1)
			{
				Emit(current);
				Grow();
			}

			Emit(endCode);
			if (bitCount > 0)
			{
				output.Add((byte)(bitBuffer << (8 - bitCount)));
			}

			return output.ToArray();
		}

		private static byte[] EncodePackBits(byte[] raw)
		{
			var output = new List<byte>();
			var index = 0;
			while (index < raw.Length)
			{
				var run = 1;
				while (index + run < raw.Length && run < 128 && raw[index + run] == raw[index])
				{
					run++;
				}

				if (run >= 3)
				{
					output.Add((byte)(sbyte)(1 - run));
					output.Add(raw[index]);
					index += run;
					continue;
				}

				var start = index;
				while (index < raw.Length && index - start < 128)
				{
					if (index + 2 < raw.Length && raw[index] == raw[index + 1] && raw[index] == raw[index + 2]) break;

					index++;
				}

				output.Add((byte)(index - start - 1));
				output.AddRange(raw[start..index]);
			}

			return output.ToArray();
		}
	}
}
