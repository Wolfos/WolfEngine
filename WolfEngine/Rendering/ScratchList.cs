namespace WolfEngine.Rendering;

/// <summary>
/// A list refilled every frame whose storage is kept, so a pass can hand out what it built as memory without
/// copying it to a new array.
/// </summary>
/// <remarks>What <see cref="AsMemory"/> and <see cref="AsSpan"/> return is only valid until the next <see cref="Clear"/>.</remarks>
internal sealed class ScratchList<T>
{
	private T[] _items;

	public ScratchList(int initialCapacity = 8)
	{
		_items = new T[Math.Max(initialCapacity, 1)];
	}

	public int Count { get; private set; }

	public void Clear()
	{
		Array.Clear(_items, 0, Count);
		Count = 0;
	}

	public void Add(in T item)
	{
		if (Count == _items.Length)
		{
			Array.Resize(ref _items, _items.Length * 2);
		}

		_items[Count] = item;
		Count++;
	}

	public ReadOnlyMemory<T> AsMemory() => new(_items, 0, Count);

	public ReadOnlySpan<T> AsSpan() => new(_items, 0, Count);
}
