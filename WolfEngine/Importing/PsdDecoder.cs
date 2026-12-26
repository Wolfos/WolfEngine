using System.Buffers.Binary;

namespace WolfEngine.Importing;

/// <summary>An image decoded to 8-bit RGBA with straight alpha, in row-major order.</summary>
internal readonly record struct PsdImage(int Width, int Height, byte[] Rgba);

/// <summary>
/// Decodes the merged image of a Photoshop document to 8-bit RGBA with straight colour. Covers what stb_image reads:
/// RGB documents with 8 or 16 bits per channel, uncompressed or PackBits. Anything else throws
/// <see cref="InvalidOperationException"/>, as stb_image does for a format it can't read.
/// </summary>
/// <remarks>
/// stb_image is not used for these files because it takes every fourth channel for the document's own transparency.
/// Photoshop blends the merged colour with white only in that case. An alpha channel the artist saved, which is how
/// cutout textures are usually authored, leaves the colour as painted, and removing a white matte that was never there
/// corrupts every partially transparent texel.
/// </remarks>
internal static class PsdDecoder
{
	private const int HeaderBytes = 26;
	private const int ColorModeRgb = 3;
	private const int CompressionNone = 0;
	private const int CompressionPackBits = 1;
	private const int RgbaChannels = 4;
	private const int AlphaChannel = 3;

	/// <summary>Whether <paramref name="data"/> starts with a Photoshop document header.</summary>
	public static bool IsPsd(ReadOnlySpan<byte> data)
	{
		return data.StartsWith("8BPS"u8);
	}

	/// <summary>
	/// Decodes the merged image. The first channel after RGB, if there is one, becomes alpha; an image without one is
	/// opaque.
	/// </summary>
	public static PsdImage Decode(ReadOnlySpan<byte> data)
	{
		var header = ReadHeader(data);

		// Three sections, each led by its length, sit between the header and the merged image: colour mode data, image
		// resources, and layers and masks.
		var offset = HeaderBytes;
		ReadSection(data, ref offset);
		ReadSection(data, ref offset);
		var layerSection = ReadSection(data, ref offset);

		var rgba = ReadMergedImage(data[offset..], header);
		if (header.Channels > AlphaChannel && HasMergedTransparency(layerSection))
		{
			RemoveWhiteMatte(rgba);
		}

		return new PsdImage(header.Width, header.Height, rgba);
	}

	private readonly record struct Header(int Width, int Height, int Channels, int BytesPerSample);

	private static Header ReadHeader(ReadOnlySpan<byte> data)
	{
		if (IsPsd(data) == false || data.Length < HeaderBytes)
		{
			throw new InvalidOperationException("The file does not start with a Photoshop document header.");
		}

		var version = BinaryPrimitives.ReadUInt16BigEndian(data[4..]);
		var channels = BinaryPrimitives.ReadUInt16BigEndian(data[12..]);
		var height = BinaryPrimitives.ReadUInt32BigEndian(data[14..]);
		var width = BinaryPrimitives.ReadUInt32BigEndian(data[18..]);
		var bitsPerChannel = BinaryPrimitives.ReadUInt16BigEndian(data[22..]);
		var colorMode = BinaryPrimitives.ReadUInt16BigEndian(data[24..]);

		if (version != 1)
		{
			throw new InvalidOperationException($"Photoshop document version {version} is not supported. Large documents (PSB) must be saved as PSD.");
		}

		if (colorMode != ColorModeRgb)
		{
			throw new InvalidOperationException($"Photoshop colour mode {colorMode} is not supported. Convert the document to RGB.");
		}

		if (channels < AlphaChannel)
		{
			throw new InvalidOperationException($"The Photoshop document has {channels} channels; an RGB image needs {AlphaChannel}.");
		}

		if (bitsPerChannel != 8 && bitsPerChannel != 16)
		{
			throw new InvalidOperationException($"{bitsPerChannel}-bit Photoshop documents are not supported. Convert the document to 8 or 16 bits per channel.");
		}

		if (width == 0 || height == 0 || (ulong)width * height > (ulong)(Array.MaxLength / RgbaChannels))
		{
			throw new InvalidOperationException($"The Photoshop document is {width}x{height}.");
		}

		return new Header((int)width, (int)height, channels, bitsPerChannel / 8);
	}

	/// <summary>Returns the section at <paramref name="offset"/>, without its length, and moves the offset past it.</summary>
	private static ReadOnlySpan<byte> ReadSection(ReadOnlySpan<byte> data, ref int offset)
	{
		var remaining = data[offset..];
		if (TryReadBlock(remaining, out var section) == false)
		{
			throw new InvalidOperationException("The Photoshop document ends inside its header sections.");
		}

		offset += sizeof(uint) + section.Length;

		return section;
	}

	/// <summary>Reads a block led by its 32-bit length. Returns false if the data ends before the block does.</summary>
	private static bool TryReadBlock(ReadOnlySpan<byte> data, out ReadOnlySpan<byte> block)
	{
		block = default;
		if (data.Length < sizeof(uint)) return false;

		var length = BinaryPrimitives.ReadUInt32BigEndian(data);
		if (length > (uint)(data.Length - sizeof(uint))) return false;

		block = data.Slice(sizeof(uint), (int)length);

		return true;
	}

	/// <summary>
	/// Whether the first alpha channel is the transparency of the merged layers, rather than a channel saved by the
	/// artist. Photoshop marks this with a negative layer count, or with a block of its own in documents that keep their
	/// layers in tagged blocks, as those with 16 bits per channel do.
	/// </summary>
	private static bool HasMergedTransparency(ReadOnlySpan<byte> layerSection)
	{
		if (TryReadBlock(layerSection, out var layerInfo) == false) return false;
		if (HasNegativeLayerCount(layerInfo)) return true;

		var remaining = layerSection[(sizeof(uint) + layerInfo.Length)..];
		if (TryReadBlock(remaining, out var globalMask) == false) return false;

		remaining = remaining[(sizeof(uint) + globalMask.Length)..];

		return HasMergedTransparencyBlock(remaining);
	}

	private static bool HasMergedTransparencyBlock(ReadOnlySpan<byte> taggedBlocks)
	{
		const int keyOffset = 4;
		const int lengthOffset = 8;

		var remaining = taggedBlocks;
		while (remaining.Length > lengthOffset)
		{
			var key = remaining.Slice(keyOffset, sizeof(uint));
			if (TryReadBlock(remaining[lengthOffset..], out var block) == false) return false;

			if (key.SequenceEqual("Mtrn"u8) ||
			    key.SequenceEqual("Mt16"u8) ||
			    key.SequenceEqual("Mt32"u8))
			{
				return true;
			}

			var isLayerInfo =
				key.SequenceEqual("Layr"u8) ||
				key.SequenceEqual("Lr16"u8) ||
				key.SequenceEqual("Lr32"u8);
			if (isLayerInfo && HasNegativeLayerCount(block)) return true;

			// Blocks are padded to four bytes, which their length does not count.
			var paddedLength = ((long)block.Length + 3) & ~3L;
			var blockEnd = lengthOffset + sizeof(uint) + paddedLength;
			remaining = remaining[(int)Math.Min(blockEnd, remaining.Length)..];
		}

		return false;
	}

	private static bool HasNegativeLayerCount(ReadOnlySpan<byte> layerInfo)
	{
		return layerInfo.Length >= sizeof(short) &&
		       BinaryPrimitives.ReadInt16BigEndian(layerInfo) < 0;
	}

	/// <summary>
	/// Reads the merged image, which stores its channels one after the other. Samples are big-endian, so the first byte
	/// of a 16-bit sample is its 8-bit value.
	/// </summary>
	private static byte[] ReadMergedImage(ReadOnlySpan<byte> data, Header header)
	{
		if (data.Length < sizeof(ushort))
		{
			throw new InvalidOperationException("The Photoshop document has no merged image.");
		}

		var compression = BinaryPrimitives.ReadUInt16BigEndian(data);
		if (compression != CompressionNone && compression != CompressionPackBits)
		{
			throw new InvalidOperationException($"Photoshop image compression {compression} is not supported.");
		}

		var rgba = new byte[header.Width * header.Height * RgbaChannels];
		if (header.Channels <= AlphaChannel)
		{
			FillAlpha(rgba);
		}

		var rows = new RowReader(data[sizeof(ushort)..], header, compression == CompressionPackBits);
		var channels = Math.Min(header.Channels, RgbaChannels);
		for (var channel = 0; channel < channels; channel++)
		{
			for (var y = 0; y < header.Height; y++)
			{
				var row = rows.ReadNext();
				var destination = (y * header.Width * RgbaChannels) + channel;
				for (var source = 0; source < row.Length; source += header.BytesPerSample)
				{
					rgba[destination] = row[source];
					destination += RgbaChannels;
				}
			}
		}

		return rgba;
	}

	/// <summary>Reads the rows of the merged image in file order: every row of the first channel, then the next channel.</summary>
	private ref struct RowReader
	{
		private readonly ReadOnlySpan<byte> _packedLengths;
		private readonly ReadOnlySpan<byte> _rows;
		private readonly byte[] _unpackedRow;
		private readonly bool _packed;
		private int _row;
		private int _offset;

		/// <param name="data">The merged image after its compression field.</param>
		public RowReader(ReadOnlySpan<byte> data, Header header, bool packed)
		{
			// A packed image starts with the packed length of every row of every channel, including those past alpha.
			var tableBytes = packed
				? (long)header.Height * header.Channels * sizeof(ushort)
				: 0L;
			if (tableBytes > data.Length) throw Truncated();

			_packedLengths = data[..(int)tableBytes];
			_rows = data[(int)tableBytes..];
			_unpackedRow = new byte[header.Width * header.BytesPerSample];
			_packed = packed;
		}

		/// <summary>Returns the next row's samples. A packed row is only valid until the next call.</summary>
		public ReadOnlySpan<byte> ReadNext()
		{
			var length = _packed
				? BinaryPrimitives.ReadUInt16BigEndian(_packedLengths[(_row * sizeof(ushort))..])
				: _unpackedRow.Length;
			if (length > _rows.Length - _offset) throw Truncated();

			var row = _rows.Slice(_offset, length);
			_offset += length;
			_row++;

			if (_packed == false) return row;

			if (PackBits.Unpack(row, _unpackedRow) != _unpackedRow.Length) throw Truncated();

			return _unpackedRow;
		}

		private static InvalidOperationException Truncated()
		{
			return new InvalidOperationException("The Photoshop document's merged image is incomplete.");
		}
	}

	private static void FillAlpha(byte[] rgba)
	{
		for (var offset = AlphaChannel; offset < rgba.Length; offset += RgbaChannels)
		{
			rgba[offset] = byte.MaxValue;
		}
	}

	/// <summary>
	/// Recovers the colour Photoshop blended with white by the document's transparency. The blend is already rounded to
	/// 8 bits in the file, so the result is less precise the more transparent a texel is.
	/// </summary>
	private static void RemoveWhiteMatte(byte[] rgba)
	{
		for (var offset = 0; offset < rgba.Length; offset += RgbaChannels)
		{
			var alpha = rgba[offset + AlphaChannel];
			if (alpha is 0 or byte.MaxValue) continue;

			for (var channel = 0; channel < AlphaChannel; channel++)
			{
				var distanceFromWhite = byte.MaxValue - rgba[offset + channel];
				var unblended = ((distanceFromWhite * byte.MaxValue) + (alpha / 2)) / alpha;
				rgba[offset + channel] = (byte)(byte.MaxValue - Math.Min(unblended, byte.MaxValue));
			}
		}
	}
}
