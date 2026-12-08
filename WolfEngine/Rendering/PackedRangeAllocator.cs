namespace WolfEngine.Rendering;

/// <summary>Where one mesh's geometry is in the packed vertex and index buffers. A part it doesn't own has no bytes.</summary>
internal readonly record struct PackedMeshRanges(
	ulong VertexOffsetBytes,
	ulong VertexBytes,
	ulong IndexOffsetBytes,
	ulong IndexBytes);

/// <summary>
/// Hands out ranges of a packed geometry buffer and reuses those given back, so streaming meshes in and out doesn't
/// grow the buffer forever. Ranges follow each other without padding: allocate multiples of the buffer's element size
/// and every offset is one too.
/// </summary>
internal sealed class PackedRangeAllocator
{
	// Offset to size. Neighbouring ranges are always merged.
	private readonly SortedList<ulong, ulong> _freeRanges = [];

	/// <summary>Where the last range in use ends: how large the buffer has to be, and what to copy when it grows.</summary>
	public ulong EndBytes { get; private set; }

	/// <summary>Bytes before <see cref="EndBytes"/> that are free.</summary>
	public ulong FreeBytes { get; private set; }

	public ulong Allocate(ulong sizeBytes)
	{
		// The tightest fit, so that large ranges stay available for large meshes.
		var best = -1;
		for (var i = 0; i < _freeRanges.Count; i++)
		{
			var size = _freeRanges.Values[i];
			if (size >= sizeBytes && (best < 0 || size < _freeRanges.Values[best]))
			{
				best = i;
			}
		}

		if (sizeBytes == 0 || best < 0)
		{
			var end = EndBytes;
			EndBytes = checked(end + sizeBytes);

			return end;
		}

		var offset = _freeRanges.Keys[best];
		var remaining = _freeRanges.Values[best] - sizeBytes;
		_freeRanges.RemoveAt(best);
		if (remaining > 0)
		{
			_freeRanges.Add(offset + sizeBytes, remaining);
		}

		FreeBytes -= sizeBytes;

		return offset;
	}

	/// <summary>Gives back a range from <see cref="Allocate"/>. The GPU must be done with it.</summary>
	public void Release(ulong offsetBytes, ulong sizeBytes)
	{
		if (sizeBytes == 0)
		{
			return;
		}

		_freeRanges.Add(offsetBytes, sizeBytes);
		FreeBytes += sizeBytes;
		var index = _freeRanges.IndexOfKey(offsetBytes);
		MergeWithNext(index);
		if (index > 0 && MergeWithNext(index - 1))
		{
			index--;
		}

		var start = _freeRanges.Keys[index];
		var size = _freeRanges.Values[index];
		if (start + size == EndBytes)
		{
			_freeRanges.RemoveAt(index);
			FreeBytes -= size;
			EndBytes = start;
		}
	}

	public void Clear()
	{
		_freeRanges.Clear();
		EndBytes = 0;
		FreeBytes = 0;
	}

	private bool MergeWithNext(int index)
	{
		if (index + 1 >= _freeRanges.Count)
		{
			return false;
		}

		var offset = _freeRanges.Keys[index];
		var size = _freeRanges.Values[index];
		if (offset + size != _freeRanges.Keys[index + 1])
		{
			return false;
		}

		_freeRanges.SetValueAtIndex(index, size + _freeRanges.Values[index + 1]);
		_freeRanges.RemoveAt(index + 1);

		return true;
	}
}
