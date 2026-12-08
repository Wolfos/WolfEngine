namespace WolfEngine.Gameplay;

/// <summary>
/// The order a cell's entities are enabled in: parents before children, and each object whole. An object is an entity
/// directly below one of the cell's roots, with everything under it, such as a placed prefab; enabling it in one frame
/// keeps a body from simulating before its colliders are there.
/// </summary>
internal sealed class CellEntityOrder
{
	private CellEntityOrder(int[] indices, bool[] endsObject)
	{
		Indices = indices;
		EndsObject = endsObject;
	}

	/// <summary>Entity indices, parents first.</summary>
	public int[] Indices { get; }

	/// <summary>Whether the entity at the same place in <see cref="Indices"/> is the last one of its object.</summary>
	public bool[] EndsObject { get; }

	public static CellEntityOrder Build(CellContent content)
	{
		var count = content.EntityCount;
		var indicesById = new Dictionary<Guid, int>(count);
		for (var i = 0; i < count; i++)
		{
			if (indicesById.TryAdd(content.GetEntityId(i), i) == false)
			{
				throw new InvalidDataException($"The cell contains entity '{content.GetEntityId(i)}' more than once.");
			}
		}

		var roots = new List<int>();
		var children = new List<int>?[count];
		for (var i = 0; i < count; i++)
		{
			if (content.GetParentId(i) is { } parentId && indicesById.TryGetValue(parentId, out var parent))
			{
				(children[parent] ??= []).Add(i);
			}
			else
			{
				roots.Add(i);
			}
		}

		var indices = new int[count];
		var endsObject = new bool[count];
		var written = 0;
		var stack = new Stack<(int Index, int Depth)>();
		for (var i = roots.Count - 1; i >= 0; i--)
		{
			stack.Push((roots[i], 0));
		}

		while (stack.TryPop(out var item))
		{
			indices[written] = item.Index;
			if (item.Depth <= 1 && written > 0)
			{
				endsObject[written - 1] = true;
			}

			written++;
			if (children[item.Index] is not { } itemChildren)
			{
				continue;
			}

			for (var i = itemChildren.Count - 1; i >= 0; i--)
			{
				stack.Push((itemChildren[i], item.Depth + 1));
			}
		}

		if (written != count)
		{
			throw new InvalidDataException("The cell contains entities that are their own ancestors.");
		}

		if (count > 0)
		{
			endsObject[count - 1] = true;
		}

		return new CellEntityOrder(indices, endsObject);
	}
}
