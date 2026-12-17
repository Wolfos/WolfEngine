using System.Buffers.Binary;
using System.IO.Compression;

namespace WolfEngine.Editor.Tooling.Imaging;

/// <summary>
/// Decodes the first image of a TIFF file to 8-bit RGBA. stb_image has no TIFF support, but Unity reads it, so asset
/// packs ship albedo maps as TIFF. Covers the baseline layouts paint tools write: 8- and 16-bit unsigned samples;
/// greyscale, RGB and palette colour; uncompressed, PackBits, LZW and Deflate; the horizontal predictor; strips or tiles;
/// interleaved or planar samples. The first extra sample is alpha, unpremultiplied when the file marks it associated.
/// Anything else throws <see cref="InvalidOperationException"/>, as stb_image does for a format it can't read.
/// </summary>
internal static class TiffDecoder
{
	private const ushort TagImageWidth = 256;
	private const ushort TagImageLength = 257;
	private const ushort TagBitsPerSample = 258;
	private const ushort TagCompression = 259;
	private const ushort TagPhotometric = 262;
	private const ushort TagStripOffsets = 273;
	private const ushort TagSamplesPerPixel = 277;
	private const ushort TagRowsPerStrip = 278;
	private const ushort TagStripByteCounts = 279;
	private const ushort TagPlanarConfiguration = 284;
	private const ushort TagPredictor = 317;
	private const ushort TagColorMap = 320;
	private const ushort TagTileWidth = 322;
	private const ushort TagTileLength = 323;
	private const ushort TagTileOffsets = 324;
	private const ushort TagTileByteCounts = 325;
	private const ushort TagExtraSamples = 338;
	private const ushort TagSampleFormat = 339;

	private const int CompressionNone = 1;
	private const int CompressionLzw = 5;
	private const int CompressionDeflate = 8;
	private const int CompressionPackBits = 32773;
	private const int CompressionAdobeDeflate = 32946;

	private const int PhotometricWhiteIsZero = 0;
	private const int PhotometricBlackIsZero = 1;
	private const int PhotometricRgb = 2;
	private const int PhotometricPalette = 3;

	private const int ExtraSampleAssociatedAlpha = 1;

	/// <summary>Whether the bytes start with a TIFF header, in either byte order.</summary>
	public static bool IsTiff(ReadOnlySpan<byte> data)
	{
		if (data.Length < 4) return false;

		var littleEndian = data[0] == (byte)'I' && data[1] == (byte)'I' && data[2] == 42 && data[3] == 0;
		var bigEndian = data[0] == (byte)'M' && data[1] == (byte)'M' && data[2] == 0 && data[3] == 42;

		return littleEndian || bigEndian;
	}

	/// <summary>Reads the first image's size from its directory, without decoding pixels.</summary>
	public static (int Width, int Height) Identify(byte[] data)
	{
		var directory = ReadDirectory(data);

		return (directory.Width, directory.Height);
	}

	public static RgbaImage Decode(byte[] data)
	{
		var directory = ReadDirectory(data);
		var samples = ReadSamples(data, directory);

		return ToRgba(directory, samples);
	}

	private sealed class ImageFileDirectory
	{
		public required bool LittleEndian { get; init; }
		public required int Width { get; init; }
		public required int Height { get; init; }
		public required int BitsPerSample { get; init; }
		public required int SamplesPerPixel { get; init; }
		public required int Compression { get; init; }
		public required int Photometric { get; init; }
		public required bool Planar { get; init; }
		public required int Predictor { get; init; }
		public required int ChunkWidth { get; init; }
		public required int ChunkHeight { get; init; }
		public required bool Tiled { get; init; }
		public required long[] ChunkOffsets { get; init; }
		public required long[] ChunkByteCounts { get; init; }
		public required ushort[] ColorMap { get; init; }
		public required int AlphaSample { get; init; }
		public required bool AssociatedAlpha { get; init; }

		public int BytesPerSample => BitsPerSample / 8;

		public int SamplesPerChunkPixel => Planar ? 1 : SamplesPerPixel;

		public int Planes => Planar ? SamplesPerPixel : 1;
	}

	private static ImageFileDirectory ReadDirectory(byte[] data)
	{
		if (IsTiff(data) == false)
		{
			throw new InvalidOperationException("The file does not start with a TIFF header.");
		}

		var littleEndian = data[0] == (byte)'I';
		var reader = new FieldReader(data, littleEndian);
		var directoryOffset = reader.UInt32(4);
		var entryCount = reader.UInt16(directoryOffset);
		var fields = new Dictionary<ushort, long[]>();
		for (var index = 0; index < entryCount; index++)
		{
			var entryOffset = directoryOffset + 2 + (index * 12);
			var tag = (ushort)reader.UInt16(entryOffset);
			var values = reader.Values(entryOffset);
			if (values is not null)
			{
				fields[tag] = values;
			}
		}

		var width = (int)Required(fields, TagImageWidth);
		var height = (int)Required(fields, TagImageLength);
		var samplesPerPixel = (int)Optional(fields, TagSamplesPerPixel, 1);
		var bitsPerSample = BitsPerSample(fields);
		var compression = (int)Optional(fields, TagCompression, CompressionNone);
		var photometric = (int)Required(fields, TagPhotometric);
		var planar = Optional(fields, TagPlanarConfiguration, 1) == 2;
		var predictor = (int)Optional(fields, TagPredictor, 1);
		var colorSamples = photometric == PhotometricRgb ? 3 : 1;
		var extraSamples = fields.TryGetValue(TagExtraSamples, out var extra) ? extra : [];

		if (width <= 0 || height <= 0)
		{
			throw new InvalidOperationException($"The TIFF image is {width}x{height}.");
		}

		if (fields.TryGetValue(TagSampleFormat, out var formats) && formats.Any(format => format != 1))
		{
			throw new InvalidOperationException("Only unsigned integer TIFF samples are supported.");
		}

		if (bitsPerSample != 8 && bitsPerSample != 16)
		{
			throw new InvalidOperationException($"{bitsPerSample}-bit TIFF samples are not supported.");
		}

		if (photometric is not (PhotometricWhiteIsZero or PhotometricBlackIsZero or PhotometricRgb or PhotometricPalette))
		{
			throw new InvalidOperationException($"TIFF photometric interpretation {photometric} is not supported.");
		}

		if (photometric == PhotometricPalette && bitsPerSample != 8)
		{
			throw new InvalidOperationException("Only 8-bit palette TIFF images are supported.");
		}

		if (samplesPerPixel < colorSamples)
		{
			throw new InvalidOperationException($"The TIFF image has {samplesPerPixel} samples per pixel; it needs {colorSamples}.");
		}

		if (compression is not (CompressionNone or CompressionLzw or CompressionDeflate or CompressionAdobeDeflate or CompressionPackBits))
		{
			throw new InvalidOperationException($"TIFF compression {compression} is not supported.");
		}

		if (predictor is not (1 or 2))
		{
			throw new InvalidOperationException($"TIFF predictor {predictor} is not supported.");
		}

		var tiled = fields.ContainsKey(TagTileOffsets);
		var chunkWidth = tiled ? (int)Required(fields, TagTileWidth) : width;
		var chunkHeight = tiled
			? (int)Required(fields, TagTileLength)
			: (int)Math.Min(Optional(fields, TagRowsPerStrip, height), height);
		var offsets = tiled ? fields[TagTileOffsets] : RequiredValues(fields, TagStripOffsets);
		var byteCounts = tiled
			? RequiredValues(fields, TagTileByteCounts)
			: RequiredValues(fields, TagStripByteCounts);
		var colorMap = photometric == PhotometricPalette
			? RequiredValues(fields, TagColorMap).Select(value => (ushort)value).ToArray()
			: [];

		if (chunkWidth <= 0 || chunkHeight <= 0)
		{
			throw new InvalidOperationException($"The TIFF image's {(tiled ? "tiles" : "strips")} are {chunkWidth}x{chunkHeight}.");
		}

		if (photometric == PhotometricPalette && colorMap.Length < 3 * 256)
		{
			throw new InvalidOperationException("The TIFF palette is shorter than its 8-bit samples need.");
		}

		var planes = planar ? samplesPerPixel : 1;
		var chunksAcross = (width + chunkWidth - 1) / chunkWidth;
		var chunksDown = (height + chunkHeight - 1) / chunkHeight;
		var chunkCount = chunksAcross * chunksDown * planes;
		if (offsets.Length < chunkCount || byteCounts.Length < chunkCount)
		{
			throw new InvalidOperationException($"The TIFF image lists {offsets.Length} of its {chunkCount} {(tiled ? "tiles" : "strips")}.");
		}

		var alphaSample = samplesPerPixel > colorSamples && extraSamples.Length > 0 ? colorSamples : -1;
		var associatedAlpha = alphaSample >= 0 && extraSamples[0] == ExtraSampleAssociatedAlpha;

		return new ImageFileDirectory
		{
			LittleEndian = littleEndian,
			Width = width,
			Height = height,
			BitsPerSample = bitsPerSample,
			SamplesPerPixel = samplesPerPixel,
			Compression = compression,
			Photometric = photometric,
			Planar = planar,
			Predictor = predictor,
			ChunkWidth = chunkWidth,
			ChunkHeight = chunkHeight,
			Tiled = tiled,
			ChunkOffsets = offsets,
			ChunkByteCounts = byteCounts,
			ColorMap = colorMap,
			AlphaSample = alphaSample,
			AssociatedAlpha = associatedAlpha
		};
	}

	private static int BitsPerSample(Dictionary<ushort, long[]> fields)
	{
		if (fields.TryGetValue(TagBitsPerSample, out var bits) == false) return 1;
		if (bits.Distinct().Count() > 1)
		{
			throw new InvalidOperationException($"TIFF samples of different sizes ({string.Join(", ", bits)}) are not supported.");
		}

		return (int)bits[0];
	}

	private static long Required(Dictionary<ushort, long[]> fields, ushort tag)
	{
		return RequiredValues(fields, tag)[0];
	}

	private static long[] RequiredValues(Dictionary<ushort, long[]> fields, ushort tag)
	{
		if (fields.TryGetValue(tag, out var values) == false || values.Length == 0)
		{
			throw new InvalidOperationException($"The TIFF image has no tag {tag}.");
		}

		return values;
	}

	private static long Optional(Dictionary<ushort, long[]> fields, ushort tag, long fallback)
	{
		return fields.TryGetValue(tag, out var values) && values.Length > 0 ? values[0] : fallback;
	}

	/// <summary>
	/// Decodes every strip or tile into one buffer of samples, little-endian, laid out plane by plane, row by row: the
	/// whole image interleaved when the file is, or one plane per sample when it is planar.
	/// </summary>
	private static byte[] ReadSamples(byte[] data, ImageFileDirectory directory)
	{
		var bytesPerSample = directory.BytesPerSample;
		var samplesPerChunkPixel = directory.SamplesPerChunkPixel;
		var imageRowBytes = directory.Width * samplesPerChunkPixel * bytesPerSample;
		var planeBytes = imageRowBytes * directory.Height;
		var samples = new byte[planeBytes * directory.Planes];
		var chunkRowBytes = directory.ChunkWidth * samplesPerChunkPixel * bytesPerSample;
		var chunksAcross = (directory.Width + directory.ChunkWidth - 1) / directory.ChunkWidth;
		var chunksDown = (directory.Height + directory.ChunkHeight - 1) / directory.ChunkHeight;
		var chunksPerPlane = chunksAcross * chunksDown;

		for (var plane = 0; plane < directory.Planes; plane++)
		{
			for (var chunkIndex = 0; chunkIndex < chunksPerPlane; chunkIndex++)
			{
				var chunk = (plane * chunksPerPlane) + chunkIndex;
				var left = (chunkIndex % chunksAcross) * directory.ChunkWidth;
				var top = (chunkIndex / chunksAcross) * directory.ChunkHeight;
				var rows = directory.Tiled ? directory.ChunkHeight : Math.Min(directory.ChunkHeight, directory.Height - top);
				var expected = chunkRowBytes * rows;
				var decoded = DecodeChunk(data, directory, chunk, expected);

				if (bytesPerSample == 2 && directory.LittleEndian == false)
				{
					SwapPairs(decoded);
				}

				if (directory.Predictor == 2)
				{
					UndoHorizontalPredictor(decoded, rows, directory.ChunkWidth, samplesPerChunkPixel, bytesPerSample);
				}

				var copyWidth = Math.Min(directory.ChunkWidth, directory.Width - left);
				var copyRows = Math.Min(rows, directory.Height - top);
				var copyBytes = copyWidth * samplesPerChunkPixel * bytesPerSample;
				for (var row = 0; row < copyRows; row++)
				{
					var source = row * chunkRowBytes;
					var destination = (plane * planeBytes) + ((top + row) * imageRowBytes) + (left * samplesPerChunkPixel * bytesPerSample);
					Buffer.BlockCopy(decoded, source, samples, destination, copyBytes);
				}
			}
		}

		return samples;
	}

	/// <summary>Decompresses one strip or tile to exactly <paramref name="expected"/> bytes, zero-padding a short one.</summary>
	private static byte[] DecodeChunk(byte[] data, ImageFileDirectory directory, int chunk, int expected)
	{
		var offset = directory.ChunkOffsets[chunk];
		var count = directory.ChunkByteCounts[chunk];
		if (offset < 0 || count < 0 || offset + count > data.Length)
		{
			throw new InvalidOperationException($"TIFF {(directory.Tiled ? "tile" : "strip")} {chunk} lies outside the file.");
		}

		var compressed = new ReadOnlySpan<byte>(data, (int)offset, (int)count);
		var output = new byte[expected];
		switch (directory.Compression)
		{
			case CompressionNone:
				compressed[..Math.Min(compressed.Length, expected)].CopyTo(output);
				break;

			case CompressionPackBits:
				UnpackBits(compressed, output);
				break;

			case CompressionLzw:
				DecodeLzw(compressed, output);
				break;

			default:
				Inflate(compressed, output);
				break;
		}

		return output;
	}

	private static void UnpackBits(ReadOnlySpan<byte> input, byte[] output)
	{
		var read = 0;
		var written = 0;
		while (read < input.Length && written < output.Length)
		{
			var header = (sbyte)input[read];
			read++;

			if (header >= 0)
			{
				var length = Math.Min(header + 1, Math.Min(input.Length - read, output.Length - written));
				input.Slice(read, length).CopyTo(output.AsSpan(written));
				read += header + 1;
				written += length;
			}
			else if (header != -128)
			{
				if (read >= input.Length) break;

				var length = Math.Min(1 - header, output.Length - written);
				output.AsSpan(written, length).Fill(input[read]);
				read++;
				written += length;
			}
		}
	}

	/// <summary>
	/// TIFF's LZW: codes read most significant bit first, 256 clears the table and 257 ends the strip, and the code width
	/// grows one code early, at 511, 1023 and 2047 entries. The old least-significant-first variant is not supported.
	/// </summary>
	private static void DecodeLzw(ReadOnlySpan<byte> input, byte[] output)
	{
		const int clearCode = 256;
		const int endCode = 257;
		const int tableSize = 4096;

		if (input.Length >= 2 && input[0] == 0 && (input[1] & 0x01) != 0)
		{
			throw new InvalidOperationException("Old-style TIFF LZW is not supported.");
		}

		var prefix = new short[tableSize];
		var suffix = new byte[tableSize];
		var length = new short[tableSize];
		for (var code = 0; code < 256; code++)
		{
			prefix[code] = -1;
			suffix[code] = (byte)code;
			length[code] = 1;
		}

		var nextCode = 258;
		var codeWidth = 9;
		var previous = -1;
		var bitBuffer = 0;
		var bitCount = 0;
		var read = 0;
		var written = 0;

		while (written < output.Length)
		{
			while (bitCount < codeWidth && read < input.Length)
			{
				bitBuffer = (bitBuffer << 8) | input[read];
				read++;
				bitCount += 8;
			}

			if (bitCount < codeWidth) break;

			var current = (bitBuffer >> (bitCount - codeWidth)) & ((1 << codeWidth) - 1);
			bitCount -= codeWidth;
			bitBuffer &= (1 << bitCount) - 1;

			if (current == endCode) break;

			if (current == clearCode)
			{
				nextCode = 258;
				codeWidth = 9;
				previous = -1;
				continue;
			}

			if (previous == -1)
			{
				if (current >= 256)
				{
					throw new InvalidOperationException("A TIFF LZW strip starts with a code that is not a byte.");
				}

				output[written] = (byte)current;
				written++;
				previous = current;
				continue;
			}

			if (current > nextCode)
			{
				throw new InvalidOperationException($"TIFF LZW code {current} is past the table's {nextCode} entries.");
			}

			if (nextCode < tableSize)
			{
				// A code not in the table yet is the previous string followed by its own first byte.
				var firstByte = current < nextCode ? FirstByte(prefix, suffix, current) : FirstByte(prefix, suffix, previous);
				prefix[nextCode] = (short)previous;
				suffix[nextCode] = firstByte;
				length[nextCode] = (short)(length[previous] + 1);
				nextCode++;
			}

			written = WriteString(prefix, suffix, length, current, output, written);
			previous = current;

			if (nextCode + 1 >= 1 << codeWidth && codeWidth < 12)
			{
				codeWidth++;
			}
		}
	}

	private static byte FirstByte(short[] prefix, byte[] suffix, int code)
	{
		while (prefix[code] >= 0)
		{
			code = prefix[code];
		}

		return suffix[code];
	}

	private static int WriteString(short[] prefix, byte[] suffix, short[] length, int code, byte[] output, int written)
	{
		var stringLength = length[code];
		var end = Math.Min(written + stringLength, output.Length);
		var position = written + stringLength - 1;
		while (code >= 0)
		{
			if (position < end)
			{
				output[position] = suffix[code];
			}

			position--;
			code = prefix[code];
		}

		return end;
	}

	private static void Inflate(ReadOnlySpan<byte> input, byte[] output)
	{
		using var compressed = new MemoryStream(input.ToArray());
		using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
		try
		{
			zlib.ReadAtLeast(output, output.Length, throwOnEndOfStream: false);
		}
		catch (InvalidDataException exception)
		{
			throw new InvalidOperationException($"A Deflate-compressed TIFF strip is corrupt ({exception.Message}).", exception);
		}
	}

	private static void SwapPairs(byte[] bytes)
	{
		for (var index = 0; index + 1 < bytes.Length; index += 2)
		{
			(bytes[index], bytes[index + 1]) = (bytes[index + 1], bytes[index]);
		}
	}

	/// <summary>Each sample after a row's first pixel is stored as its difference from the same sample one pixel left.</summary>
	private static void UndoHorizontalPredictor(byte[] chunk, int rows, int width, int samplesPerPixel, int bytesPerSample)
	{
		var rowSamples = width * samplesPerPixel;
		for (var row = 0; row < rows; row++)
		{
			var rowStart = row * rowSamples;
			for (var sample = samplesPerPixel; sample < rowSamples; sample++)
			{
				var index = rowStart + sample;
				var left = index - samplesPerPixel;
				if (bytesPerSample == 1)
				{
					chunk[index] = (byte)(chunk[index] + chunk[left]);
				}
				else
				{
					var value = (ushort)(BinaryPrimitives.ReadUInt16LittleEndian(chunk.AsSpan(index * 2)) + BinaryPrimitives.ReadUInt16LittleEndian(chunk.AsSpan(left * 2)));
					BinaryPrimitives.WriteUInt16LittleEndian(chunk.AsSpan(index * 2), value);
				}
			}
		}
	}

	private static RgbaImage ToRgba(ImageFileDirectory directory, byte[] samples)
	{
		var pixelCount = directory.Width * directory.Height;
		var pixels = new byte[pixelCount * 4];
		for (var pixel = 0; pixel < pixelCount; pixel++)
		{
			var output = pixel * 4;
			byte red;
			byte green;
			byte blue;
			switch (directory.Photometric)
			{
				case PhotometricRgb:
					red = Sample(directory, samples, pixel, 0);
					green = Sample(directory, samples, pixel, 1);
					blue = Sample(directory, samples, pixel, 2);
					break;

				case PhotometricPalette:
					var entry = Sample(directory, samples, pixel, 0);
					red = (byte)(directory.ColorMap[entry] >> 8);
					green = (byte)(directory.ColorMap[256 + entry] >> 8);
					blue = (byte)(directory.ColorMap[512 + entry] >> 8);
					break;

				case PhotometricWhiteIsZero:
					red = (byte)(255 - Sample(directory, samples, pixel, 0));
					green = red;
					blue = red;
					break;

				default:
					red = Sample(directory, samples, pixel, 0);
					green = red;
					blue = red;
					break;
			}

			var alpha = directory.AlphaSample >= 0 ? Sample(directory, samples, pixel, directory.AlphaSample) : (byte)255;
			if (directory.AssociatedAlpha && alpha > 0 && alpha < 255)
			{
				red = Unpremultiply(red, alpha);
				green = Unpremultiply(green, alpha);
				blue = Unpremultiply(blue, alpha);
			}

			pixels[output] = red;
			pixels[output + 1] = green;
			pixels[output + 2] = blue;
			pixels[output + 3] = alpha;
		}

		return new RgbaImage(directory.Width, directory.Height, pixels);
	}

	/// <summary>One sample of one pixel at 8 bits; 16-bit samples are rounded to the nearest 8-bit value.</summary>
	private static byte Sample(ImageFileDirectory directory, byte[] samples, int pixel, int sample)
	{
		var pixelCount = directory.Width * directory.Height;
		var index = directory.Planar
			? (sample * pixelCount) + pixel
			: (pixel * directory.SamplesPerPixel) + sample;
		if (directory.BytesPerSample == 1)
		{
			return samples[index];
		}

		var value = BinaryPrimitives.ReadUInt16LittleEndian(samples.AsSpan(index * 2));

		return (byte)(((value * 255) + 32767) / 65535);
	}

	private static byte Unpremultiply(byte value, byte alpha)
	{
		return (byte)Math.Min(255, ((value * 255) + (alpha / 2)) / alpha);
	}

	/// <summary>Reads directory entries in the file's byte order.</summary>
	private readonly struct FieldReader(byte[] data, bool littleEndian)
	{
		public int UInt16(long offset)
		{
			var span = Slice(offset, 2);

			return littleEndian ? BinaryPrimitives.ReadUInt16LittleEndian(span) : BinaryPrimitives.ReadUInt16BigEndian(span);
		}

		public long UInt32(long offset)
		{
			var span = Slice(offset, 4);

			return littleEndian ? BinaryPrimitives.ReadUInt32LittleEndian(span) : BinaryPrimitives.ReadUInt32BigEndian(span);
		}

		/// <summary>An entry's values when they are integers (BYTE, SHORT or LONG); null for any other type.</summary>
		public long[]? Values(long entryOffset)
		{
			var type = UInt16(entryOffset + 2);
			var count = UInt32(entryOffset + 4);
			var size = type switch
			{
				1 => 1,
				3 => 2,
				4 => 4,
				_ => 0
			};
			if (size == 0) return null;
			if (count > data.Length)
			{
				throw new InvalidOperationException($"A TIFF directory entry claims {count} values.");
			}

			var valuesOffset = size * count <= 4 ? entryOffset + 8 : UInt32(entryOffset + 8);
			var values = new long[count];
			for (var index = 0; index < count; index++)
			{
				var offset = valuesOffset + (index * size);
				values[index] = size switch
				{
					1 => Slice(offset, 1)[0],
					2 => UInt16(offset),
					_ => UInt32(offset)
				};
			}

			return values;
		}

		private ReadOnlySpan<byte> Slice(long offset, int length)
		{
			if (offset < 0 || offset + length > data.Length)
			{
				throw new InvalidOperationException("A TIFF directory points outside the file.");
			}

			return new ReadOnlySpan<byte>(data, (int)offset, length);
		}
	}
}
