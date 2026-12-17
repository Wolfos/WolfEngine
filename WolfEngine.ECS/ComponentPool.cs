using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace WolfEngine.ECS;

internal interface IComponentPool
{
	bool Has(Entity entity);
	bool TryGetComponent(Entity entity, [MaybeNullWhen(false)] out IEntityComponent component);
	void Remove(Entity entity);

	/// <summary>The component's own enabled setting, regardless of its entity's. False when the entity doesn't have it.</summary>
	bool IsEnabled(Entity entity);

	/// <summary>Whether the component sits in the enabled range: it and its entity are both enabled.</summary>
	bool IsEffectivelyEnabled(Entity entity);

	/// <summary>Sets the component's own setting. Returns whether its effective enabled state changed.</summary>
	bool SetEnabled(Entity entity, bool enabled, bool entityEnabled);

	/// <summary>Moves the component to follow its entity's enabled state. Returns whether its effective state changed.</summary>
	bool SetEntityEnabled(Entity entity, bool entityEnabled);
}

/// <summary>A pool's move counter, shared with the views iterating it without knowing its component type.</summary>
internal sealed class PoolVersion
{
	public int Value;
}

/// <summary>
/// The components of one type, as a sparse set partitioned by enabled state. The dense arrays hold the effectively
/// enabled components in <c>[0, EnabledCount)</c> and the disabled ones in <c>[EnabledCount, Count)</c>, so iteration
/// walks the enabled range without checking anything per element. Switching a component on or off swaps it across the
/// boundary in O(1), the way <see cref="Remove"/> swaps the last element into a removed slot, so dense order changes and
/// a <c>ref</c> into the pool does not survive a switch.
/// </summary>
/// <remarks>
/// A component is effectively enabled when its own setting and its entity are both enabled. The own setting is kept on
/// the sparse side, one bit per entity index, so a component disabled by itself stays disabled across its entity being
/// disabled and enabled again. Iteration never reads it.
/// </remarks>
internal class ComponentPool<T> : IComponentPool where T:struct, IEntityComponent
{
	// SparseSet: maps entity index -> dense slot + 1 (or 0 if absent)
	private int[] _sparse = Array.Empty<int>();

	// One bit per entity index: set when the component's own setting is disabled.
	private ulong[] _selfDisabled = Array.Empty<ulong>();

	private Entity[] _entities = Array.Empty<Entity>();
	private T[] _data = Array.Empty<T>();

	/// <summary>Every component in the pool, enabled or not.</summary>
	public int Count { get; private set; }

	/// <summary>The effectively enabled components, which sit at the front of the dense arrays.</summary>
	public int EnabledCount { get; private set; }

	/// <summary>Changes whenever an element moves in the dense arrays, so a view can tell its slot may have changed.</summary>
	internal PoolVersion VersionCell { get; } = new();

	/// <summary>The entities whose component is effectively enabled, in dense order. This is what views iterate.</summary>
	internal ReadOnlySpan<Entity> EnabledEntitiesSpan => _entities.AsSpan(0, EnabledCount);

	/// <summary>Every entity with the component, enabled ones first. For serialization and editor code that means all.</summary>
	internal ReadOnlySpan<Entity> AllEntitiesSpan => _entities.AsSpan(0, Count);

	/// <summary>The components of <see cref="AllEntitiesSpan"/>, for scans that need no per-entity lookup.</summary>
	internal Span<T> DataSpan => _data.AsSpan(0, Count);

	bool IComponentPool.Has(Entity entity) => Has(entity);

	bool IComponentPool.TryGetComponent(Entity entity, [MaybeNullWhen(false)] out IEntityComponent component)
	{
		if (Has(entity) == false)
		{
			component = default;
			return false;
		}

		component = Get(entity);
		return true;
	}

	/// <summary>Adds an enabled component to an enabled entity, or replaces the value of an existing one.</summary>
	public void Add(Entity e, in T value) => Add(e, value, true);

	/// <summary>
	/// Adds a component whose own setting is enabled, effectively enabled when <paramref name="entityEnabled"/>. Replacing
	/// the value of a component the entity already has keeps its enabled state.
	/// </summary>
	public void Add(Entity e, in T value, bool entityEnabled)
	{
		EnsureSparseSize(e.Index + 1);
		var slot = _sparse[e.Index] - 1;
		if (slot >= 0 && slot < Count)
		{
			if (_entities[slot] == e)
			{
				_data[slot] = value;
				return;
			}

			// A stale entity with the same index still owns the slot; the new one takes its place and state.
			VersionCell.Value++;
			_entities[slot] = e;
			_data[slot] = value;
			SetSelfDisabledBit(e.Index, false);
			MoveAcrossBoundary(slot, entityEnabled);
			return;
		}

		EnsureCapacity(Count + 1);

		slot = Count;
		_entities[slot] = e;
		_data[slot] = value;
		_sparse[e.Index] = slot + 1;
		SetSelfDisabledBit(e.Index, false);
		Count++;

		if (entityEnabled)
		{
			MoveToEnabledRange(slot);
		}
	}

	public bool Has(Entity e) => TryGetSlot(e, out _);

	/// <summary>Whether the entity has the component and it is in the enabled range.</summary>
	public bool HasEnabled(Entity e) => TryGetSlot(e, out var slot) && slot < EnabledCount;

	public ref T Get(Entity e)
	{
		if (TryGetSlot(e, out var slot) == false)
		{
			if (e.IsValid == false)
			{
				throw new InvalidOperationException("GetComponent used on invalid entity");
			}

			throw new InvalidOperationException($"Component {typeof(T).Name} not found for entity {e.Index}:{e.Generation}.");
		}

		return ref _data[slot];
	}

	/// <summary>
	/// <see cref="Get"/> for a view that knows where the entity was: reads the slot directly while the entity is still
	/// there, and looks it up again if it moved.
	/// </summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal ref T GetFromSlot(int slot, Entity e)
	{
		if ((uint)slot < (uint)Count && _entities[slot] == e)
		{
			return ref _data[slot];
		}

		return ref Get(e);
	}

	public void Remove(Entity e)
	{
		if (TryGetSlot(e, out var slot) == false) return;

		if (slot < EnabledCount)
		{
			// Keep the partition: the last enabled element fills the hole, and the removed one moves to the boundary.
			var lastEnabled = EnabledCount - 1;
			Swap(slot, lastEnabled);
			slot = lastEnabled;
			EnabledCount--;
		}

		var last = Count - 1;
		VersionCell.Value++;
		if (slot != last)
		{
			_data[slot] = _data[last];
			var movedEntity = _entities[last];
			_entities[slot] = movedEntity;
			_sparse[movedEntity.Index] = slot + 1;
		}

		_data[last] = default;
		_entities[last] = default;
		_sparse[e.Index] = 0;
		SetSelfDisabledBit(e.Index, false);
		Count--;
	}

	/// <summary>Whether the entity has the component, in the enabled range unless <paramref name="includeDisabled"/>.</summary>
	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal bool Contains(Entity e, bool includeDisabled)
	{
		if ((uint)e.Index >= (uint)_sparse.Length)
		{
			return false;
		}

		// EnabledCount <= Count, so one unsigned compare against the range's end also rejects absent (-1) slots.
		var slot = _sparse[e.Index] - 1;
		var end = includeDisabled ? Count : EnabledCount;
		return (uint)slot < (uint)end && _entities[slot] == e;
	}

	public bool IsEnabled(Entity e) => TryGetSlot(e, out _) && IsSelfDisabled(e.Index) == false;

	public bool IsEffectivelyEnabled(Entity e) => HasEnabled(e);

	public bool SetEnabled(Entity e, bool enabled, bool entityEnabled)
	{
		if (TryGetSlot(e, out var slot) == false)
		{
			throw new InvalidOperationException($"Component {typeof(T).Name} not found for entity {e.Index}:{e.Generation}.");
		}

		SetSelfDisabledBit(e.Index, enabled == false);
		return MoveAcrossBoundary(slot, enabled && entityEnabled);
	}

	public bool SetEntityEnabled(Entity e, bool entityEnabled)
	{
		if (TryGetSlot(e, out var slot) == false) return false;

		var effective = entityEnabled && IsSelfDisabled(e.Index) == false;
		return MoveAcrossBoundary(slot, effective);
	}

	private bool MoveAcrossBoundary(int slot, bool effectivelyEnabled)
	{
		var isEnabled = slot < EnabledCount;
		if (isEnabled == effectivelyEnabled)
		{
			return false;
		}

		if (effectivelyEnabled)
		{
			MoveToEnabledRange(slot);
		}
		else
		{
			MoveToDisabledRange(slot);
		}

		return true;
	}

	// The slot is disabled: swap it with the first disabled element and grow the enabled range over it.
	private void MoveToEnabledRange(int slot)
	{
		Swap(slot, EnabledCount);
		EnabledCount++;
	}

	// The slot is enabled: swap it with the last enabled element and shrink the enabled range off it.
	private void MoveToDisabledRange(int slot)
	{
		var lastEnabled = EnabledCount - 1;
		Swap(slot, lastEnabled);
		EnabledCount--;
	}

	private void Swap(int a, int b)
	{
		VersionCell.Value++;
		if (a == b) return;

		(_data[a], _data[b]) = (_data[b], _data[a]);
		var entityA = _entities[a];
		var entityB = _entities[b];
		_entities[a] = entityB;
		_entities[b] = entityA;
		_sparse[entityB.Index] = a + 1;
		_sparse[entityA.Index] = b + 1;
	}

	private bool IsSelfDisabled(int entityIndex)
	{
		var word = entityIndex >> 6;
		return word < _selfDisabled.Length && (_selfDisabled[word] & (1UL << (entityIndex & 63))) != 0;
	}

	private void SetSelfDisabledBit(int entityIndex, bool disabled)
	{
		var word = entityIndex >> 6;
		if (word >= _selfDisabled.Length)
		{
			if (disabled == false) return;

			var newLength = Math.Max(word + 1, _selfDisabled.Length * 2);
			Array.Resize(ref _selfDisabled, newLength);
		}

		if (disabled)
		{
			_selfDisabled[word] |= 1UL << (entityIndex & 63);
		}
		else
		{
			_selfDisabled[word] &= ~(1UL << (entityIndex & 63));
		}
	}

	internal bool TryGetSlot(Entity entity, out int slot)
	{
		if ((uint)entity.Index >= (uint)_sparse.Length)
		{
			slot = -1;
			return false;
		}

		slot = _sparse[entity.Index] - 1;
		if ((uint)slot >= (uint)Count || _entities[slot] != entity)
		{
			slot = -1;
			return false;
		}

		return true;
	}

	private void EnsureSparseSize(int size)
	{
		if (_sparse.Length >= size) return;

		var newSize = _sparse.Length > 0 ? _sparse.Length : 4;
		while (newSize < size) newSize *= 2;
		Array.Resize(ref _sparse, newSize);
	}

	private void EnsureCapacity(int size)
	{
		if (_entities.Length >= size) return;

		var newSize = _entities.Length > 0 ? _entities.Length : 4;
		while (newSize < size) newSize *= 2;

		Array.Resize(ref _entities, newSize);
		Array.Resize(ref _data, newSize);
	}
}
