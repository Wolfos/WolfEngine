using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace WolfEngine.Rendering;

/// <summary>
/// GPU resources that belong to assets, such as the geometry of a <see cref="Mesh"/>, without keeping those assets
/// alive. Once an asset has been garbage collected, <see cref="TakeOrphans"/> hands over its resources to be released.
/// Not thread-safe.
/// </summary>
internal sealed class WeaklyOwnedResources<TOwner, TResources>
	where TOwner : class
{
	private readonly ConditionalWeakTable<TOwner, Entry> _entriesByOwner = new();
	private readonly HashSet<Entry> _entries = [];

	/// <summary>The owners that are still around.</summary>
	public IEnumerable<TOwner> Owners
	{
		get
		{
			foreach (var entry in _entries)
			{
				if (entry.Owner.TryGetTarget(out var owner))
				{
					yield return owner;
				}
			}
		}
	}

	public bool Contains(TOwner owner)
	{
		return _entriesByOwner.TryGetValue(owner, out _);
	}

	/// <summary>Gives <paramref name="owner"/> its resources, replacing any it had.</summary>
	public void Set(TOwner owner, TResources resources)
	{
		Remove(owner, out _);
		var entry = new Entry(owner, resources);
		_entriesByOwner.Add(owner, entry);
		_entries.Add(entry);
	}

	public bool Remove(TOwner owner, [MaybeNullWhen(false)] out TResources resources)
	{
		if (_entriesByOwner.TryGetValue(owner, out var entry) == false)
		{
			resources = default;

			return false;
		}

		_entriesByOwner.Remove(owner);
		_entries.Remove(entry);
		resources = entry.Resources;

		return true;
	}

	/// <summary>Forgets the resources whose owner has been garbage collected, and returns them.</summary>
	public List<TResources> TakeOrphans()
	{
		var orphans = new List<TResources>();
		_entries.RemoveWhere(entry =>
		{
			if (entry.Owner.TryGetTarget(out _))
			{
				return false;
			}

			orphans.Add(entry.Resources);

			return true;
		});

		return orphans;
	}

	public void Clear()
	{
		_entriesByOwner.Clear();
		_entries.Clear();
	}

	private sealed class Entry(TOwner owner, TResources resources)
	{
		public WeakReference<TOwner> Owner { get; } = new(owner);
		public TResources Resources { get; } = resources;
	}
}
