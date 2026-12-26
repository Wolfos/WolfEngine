namespace WolfEngine.Importing;

/// <summary>The PackBits run-length encoding, which both Photoshop and TIFF files use for image rows.</summary>
internal static class PackBits
{
	/// <summary>
	/// Unpacks <paramref name="input"/> until it ends or <paramref name="output"/> is full, and returns how many bytes
	/// were written. Fewer than the output's length means the input was too short.
	/// </summary>
	public static int Unpack(ReadOnlySpan<byte> input, Span<byte> output)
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
				input.Slice(read, length).CopyTo(output[written..]);
				read += header + 1;
				written += length;
			}
			else if (header != -128)
			{
				if (read >= input.Length) break;

				var length = Math.Min(1 - header, output.Length - written);
				output.Slice(written, length).Fill(input[read]);
				read++;
				written += length;
			}
		}

		return written;
	}
}
