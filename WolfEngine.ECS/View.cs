using System.Runtime.CompilerServices;

namespace WolfEngine.ECS;

// Views walk a pool's enabled range, [0, EnabledCount), so a disabled component, or any component of a disabled entity,
// is never visited and nothing is checked per element. A view made with World.ViewIncludingDisabled walks [0, Count).
//
// Removing or switching off the current entity's component swaps the last element of the range into its slot. The
// enumerators notice that the slot no longer holds the entity they returned, visit it again instead of skipping the
// element that moved in, and end the range one element earlier. Components added or switched on during the loop are not
// visited. Changing other entities of the iterated pool during the loop can still skip or repeat one of them, and so can
// switching enabled state inside a ViewIncludingDisabled loop: collect those entities and change them after the loop.

internal static class ViewSlots
{
	/// <summary>Whether the entity a view returned last is no longer in the slot it was returned from.</summary>
	[MethodImpl(MethodImplOptions.NoInlining)]
	public static bool LeftItsSlot(ReadOnlySpan<Entity> entities, int index, Entity current)
	{
		return index >= 0 && index < entities.Length && entities[index] != current;
	}
}

public readonly ref struct View<T1>
	where T1:struct, IEntityComponent
{
	private readonly ComponentPool<T1> _a;
	private readonly bool _includeDisabled;

	internal View(ComponentPool<T1> a) : this(a, false)
	{
	}

	internal View(ComponentPool<T1> a, bool includeDisabled)
	{
		_a = a;
		_includeDisabled = includeDisabled;
	}

	public Enumerator GetEnumerator() => new(_a, _includeDisabled);

	public ref struct Enumerator {
		public readonly ref struct Entry
		{
			private readonly ComponentPool<T1> _a;
			private readonly int _slot;
			public readonly Entity Entity;

			internal Entry(Entity entity, ComponentPool<T1> a) : this(entity, a, -1)
			{
			}

			internal Entry(Entity entity, ComponentPool<T1> a, int slot)
			{
				Entity = entity;
				_a = a;
				_slot = slot;
			}

			internal ComponentPool<T1> Pool => _a;

			public ref T1 First
			{
				[MethodImpl(MethodImplOptions.AggressiveInlining)]
				get => ref _a.GetFromSlot(_slot, Entity);
			}
		}

		private ReadOnlySpan<Entity> _iterEntities;
		private int _index;
		private int _version;

		internal Enumerator(ComponentPool<T1> a, bool includeDisabled)
		{
			_iterEntities = includeDisabled ? a.AllEntitiesSpan : a.EnabledEntitiesSpan;
			_index = -1;
			_version = a.VersionCell.Value;
			Current = new Entry(default, a);
		}

		public Entry Current { get; private set; }

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool MoveNext()
		{
			var index = _index + 1;
			if (_version != Current.Pool.VersionCell.Value)
			{
				_version = Current.Pool.VersionCell.Value;
				if (ViewSlots.LeftItsSlot(_iterEntities, _index, Current.Entity))
				{
					// The current entity left the range and the last element took its slot.
					index = _index;
					_iterEntities = _iterEntities.Slice(0, _iterEntities.Length - 1);
				}
			}

			if (index >= _iterEntities.Length) return false;

			_index = index;
			Current = new Entry(_iterEntities[index], Current.Pool, index);
			return true;
		}
	}
}

public readonly ref struct View<T1,T2>
	where T1:struct, IEntityComponent where T2:struct, IEntityComponent
{
	private readonly ComponentPool<T1> _a;
	private readonly ComponentPool<T2> _b;
	private readonly bool _includeDisabled;

	internal View(ComponentPool<T1> a, ComponentPool<T2> b) : this(a, b, false)
	{
	}

	internal View(ComponentPool<T1> a, ComponentPool<T2> b, bool includeDisabled)
	{
		_a = a;
		_b = b;
		_includeDisabled = includeDisabled;
	}

	public Enumerator GetEnumerator() => new(_a, _b, _includeDisabled);

	public ref struct Enumerator {
		public readonly ref struct Entry
		{
			private readonly ComponentPool<T1> _a;
			private readonly ComponentPool<T2> _b;
			private readonly int _slotA;
			private readonly int _slotB;
			public readonly Entity Entity;

			internal Entry(Entity entity, ComponentPool<T1> a, ComponentPool<T2> b) : this(entity, a, b, -1, -1)
			{
			}

			internal Entry(Entity entity, ComponentPool<T1> a, ComponentPool<T2> b, int slotA, int slotB)
			{
				Entity = entity;
				_a = a;
				_b = b;
				_slotA = slotA;
				_slotB = slotB;
			}

			public ref T1 First
			{
				[MethodImpl(MethodImplOptions.AggressiveInlining)]
				get => ref _a.GetFromSlot(_slotA, Entity);
			}

			public ref T2 Second
			{
				[MethodImpl(MethodImplOptions.AggressiveInlining)]
				get => ref _b.GetFromSlot(_slotB, Entity);
			}
		}

		private readonly ComponentPool<T1> _pool1;
		private readonly ComponentPool<T2> _pool2;
		private readonly PoolVersion _drivingVersion;
		private readonly bool _includeDisabled;
		private readonly bool _iteratingPool1;
		private ReadOnlySpan<Entity> _iterEntities;
		private int _index;
		private int _version;
		private Entity _current;

		internal Enumerator(ComponentPool<T1> a, ComponentPool<T2> b, bool includeDisabled)
		{
			_pool1 = a;
			_pool2 = b;
			_includeDisabled = includeDisabled;

			var spanA = includeDisabled ? a.AllEntitiesSpan : a.EnabledEntitiesSpan;
			var spanB = includeDisabled ? b.AllEntitiesSpan : b.EnabledEntitiesSpan;
			_iteratingPool1 = spanA.Length <= spanB.Length;
			_iterEntities = _iteratingPool1 ? spanA : spanB;
			_drivingVersion = _iteratingPool1 ? a.VersionCell : b.VersionCell;
			_version = _drivingVersion.Value;
			_index = -1;
			_current = default;
		}

		public Entry Current => _iteratingPool1
			? new(_current, _pool1, _pool2, _index, -1)
			: new(_current, _pool1, _pool2, -1, _index);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool MoveNext()
		{
			var index = _index + 1;
			if (_version != _drivingVersion.Value)
			{
				_version = _drivingVersion.Value;
				if (ViewSlots.LeftItsSlot(_iterEntities, _index, _current))
				{
					// The current entity left the range and the last element took its slot.
					index = _index;
					_iterEntities = _iterEntities.Slice(0, _iterEntities.Length - 1);
				}
			}

			var entities = _iterEntities;
			for (; index < entities.Length; index++)
			{
				var entity = entities[index];
				var hasOther = _iteratingPool1
					? _pool2.Contains(entity, _includeDisabled)
					: _pool1.Contains(entity, _includeDisabled);
				if (hasOther)
				{
					_index = index;
					_current = entity;
					return true;
				}
			}

			_index = entities.Length;
			_current = default;
			return false;
		}
	}
}

public readonly ref struct View<T1,T2,T3>
	where T1:struct, IEntityComponent where T2:struct, IEntityComponent where T3:struct, IEntityComponent
{
	private readonly ComponentPool<T1> _a;
	private readonly ComponentPool<T2> _b;
	private readonly ComponentPool<T3> _c;
	private readonly bool _includeDisabled;

	internal View(ComponentPool<T1> a, ComponentPool<T2> b, ComponentPool<T3> c) : this(a, b, c, false)
	{
	}

	internal View(ComponentPool<T1> a, ComponentPool<T2> b, ComponentPool<T3> c, bool includeDisabled)
	{
		_a = a;
		_b = b;
		_c = c;
		_includeDisabled = includeDisabled;
	}

	public Enumerator GetEnumerator() => new(_a, _b, _c, _includeDisabled);

	public ref struct Enumerator {
		public readonly ref struct Entry
		{
			private readonly ComponentPool<T1> _a;
			private readonly ComponentPool<T2> _b;
			private readonly ComponentPool<T3> _c;
			private readonly int _slotA;
			private readonly int _slotB;
			private readonly int _slotC;
			public readonly Entity Entity;

			internal Entry(Entity entity, ComponentPool<T1> a, ComponentPool<T2> b, ComponentPool<T3> c) : this(entity, a, b, c, -1, -1, -1)
			{
			}

			internal Entry(
				Entity entity,
				ComponentPool<T1> a,
				ComponentPool<T2> b,
				ComponentPool<T3> c,
				int slotA,
				int slotB,
				int slotC)
			{
				Entity = entity;
				_a = a;
				_b = b;
				_c = c;
				_slotA = slotA;
				_slotB = slotB;
				_slotC = slotC;
			}

			public ref T1 First
			{
				[MethodImpl(MethodImplOptions.AggressiveInlining)]
				get => ref _a.GetFromSlot(_slotA, Entity);
			}

			public ref T2 Second
			{
				[MethodImpl(MethodImplOptions.AggressiveInlining)]
				get => ref _b.GetFromSlot(_slotB, Entity);
			}

			public ref T3 Third
			{
				[MethodImpl(MethodImplOptions.AggressiveInlining)]
				get => ref _c.GetFromSlot(_slotC, Entity);
			}
		}

		private readonly ComponentPool<T1> _pool1;
		private readonly ComponentPool<T2> _pool2;
		private readonly ComponentPool<T3> _pool3;
		private readonly PoolVersion _drivingVersion;
		private readonly bool _includeDisabled;
		private readonly byte _iteratingPool;
		private ReadOnlySpan<Entity> _iterEntities;
		private int _index;
		private int _version;
		private Entity _current;

		internal Enumerator(ComponentPool<T1> a, ComponentPool<T2> b, ComponentPool<T3> c, bool includeDisabled)
		{
			_pool1 = a;
			_pool2 = b;
			_pool3 = c;
			_includeDisabled = includeDisabled;

			var spanA = includeDisabled ? a.AllEntitiesSpan : a.EnabledEntitiesSpan;
			var spanB = includeDisabled ? b.AllEntitiesSpan : b.EnabledEntitiesSpan;
			var spanC = includeDisabled ? c.AllEntitiesSpan : c.EnabledEntitiesSpan;
			if (spanA.Length <= spanB.Length && spanA.Length <= spanC.Length)
			{
				_iteratingPool = 1;
				_iterEntities = spanA;
				_drivingVersion = a.VersionCell;
			}
			else if (spanB.Length <= spanC.Length)
			{
				_iteratingPool = 2;
				_iterEntities = spanB;
				_drivingVersion = b.VersionCell;
			}
			else
			{
				_iteratingPool = 3;
				_iterEntities = spanC;
				_drivingVersion = c.VersionCell;
			}

			_version = _drivingVersion.Value;
			_index = -1;
			_current = default;
		}

		public Entry Current => new(
			_current,
			_pool1,
			_pool2,
			_pool3,
			_iteratingPool == 1 ? _index : -1,
			_iteratingPool == 2 ? _index : -1,
			_iteratingPool == 3 ? _index : -1);

		[MethodImpl(MethodImplOptions.AggressiveInlining)]
		public bool MoveNext()
		{
			var index = _index + 1;
			if (_version != _drivingVersion.Value)
			{
				_version = _drivingVersion.Value;
				if (ViewSlots.LeftItsSlot(_iterEntities, _index, _current))
				{
					// The current entity left the range and the last element took its slot.
					index = _index;
					_iterEntities = _iterEntities.Slice(0, _iterEntities.Length - 1);
				}
			}

			var entities = _iterEntities;
			for (; index < entities.Length; index++)
			{
				var entity = entities[index];
				bool hasOthers;
				switch (_iteratingPool)
				{
					case 1:
						hasOthers = _pool2.Contains(entity, _includeDisabled) && _pool3.Contains(entity, _includeDisabled);
						break;

					case 2:
						hasOthers = _pool1.Contains(entity, _includeDisabled) && _pool3.Contains(entity, _includeDisabled);
						break;

					default:
						hasOthers = _pool1.Contains(entity, _includeDisabled) && _pool2.Contains(entity, _includeDisabled);
						break;
				}

				if (hasOthers)
				{
					_index = index;
					_current = entity;
					return true;
				}
			}

			_index = entities.Length;
			_current = default;
			return false;
		}
	}
}
