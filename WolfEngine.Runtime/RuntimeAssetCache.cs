namespace WolfEngine.Runtime;

/// <summary>One asset as one runtime type.</summary>
internal readonly record struct RuntimeAssetKey(Guid Id, Type Type);

/// <summary>
/// The assets a game has loaded. Any thread can load one; threads that want the same one wait for a single load.
/// </summary>
/// <remarks>
/// An asset stays loaded until a <see cref="Hold"/> on it ends, if it ever had one. From then on the cache only
/// remembers it weakly, so it goes once nothing in the game refers to it. Whoever still uses it keeps it, and loading
/// it again while it is around returns the same object.
/// </remarks>
internal sealed class RuntimeAssetCache
{
	private readonly object _sync = new();
	private readonly Dictionary<RuntimeAssetKey, Entry> _entries = [];
	private readonly Dictionary<RuntimeAssetKey, Load> _loads = [];
	private readonly Dictionary<RuntimeAssetKey, int> _holds = [];
	private int _generation;

	public object? GetOrLoad(RuntimeAssetKey key, Func<RuntimeAssetKey, object?> load)
	{
		ArgumentNullException.ThrowIfNull(load);

		while (true)
		{
			Load? current;
			int generation;
			lock (_sync)
			{
				if (TryGet(key, out var cached))
				{
					return cached;
				}

				if (_loads.TryGetValue(key, out current) == false)
				{
					current = new Load();
					_loads.Add(key, current);
				}
				else if (current.ThreadId == Environment.CurrentManagedThreadId)
				{
					throw new InvalidOperationException($"Cooked asset '{key.Id}' refers to itself.");
				}

				generation = _generation;
			}

			if (current.ThreadId != Environment.CurrentManagedThreadId)
			{
				// Looked up again afterwards: if that load failed, this thread finds out why by trying itself.
				current.Done.Task.Wait();

				continue;
			}

			return RunLoad(key, load, current, generation);
		}
	}

	/// <summary>
	/// Keeps assets loaded, those that still have to be loaded included, until as many <see cref="Release"/> calls.
	/// </summary>
	public void Hold(IReadOnlyList<RuntimeAssetKey> keys)
	{
		lock (_sync)
		{
			for (var i = 0; i < keys.Count; i++)
			{
				_holds[keys[i]] = _holds.GetValueOrDefault(keys[i]) + 1;
			}
		}
	}

	public void Release(IReadOnlyList<RuntimeAssetKey> keys)
	{
		lock (_sync)
		{
			for (var i = 0; i < keys.Count; i++)
			{
				var holds = _holds.GetValueOrDefault(keys[i]) - 1;
				if (holds > 0)
				{
					_holds[keys[i]] = holds;

					continue;
				}

				_holds.Remove(keys[i]);
				if (_entries.TryGetValue(keys[i], out var entry) && entry.Value is not null)
				{
					entry.Unused = new WeakReference<object>(entry.Value);
					entry.Value = null;
				}
			}
		}
	}

	public void Clear()
	{
		lock (_sync)
		{
			_generation++;
			_entries.Clear();
		}
	}

	/// <summary>Diagnostic: every loaded object, each once, and how many of them only stay because the game uses them.</summary>
	public (object[] Values, int UnheldCount) GetLoaded()
	{
		lock (_sync)
		{
			var values = new HashSet<object>(ReferenceEqualityComparer.Instance);
			var unheld = 0;
			foreach (var entry in _entries.Values)
			{
				if (entry.Value is not null)
				{
					values.Add(entry.Value);
				}
				else if (entry.Unused is not null && entry.Unused.TryGetTarget(out var unused) && values.Add(unused))
				{
					unheld++;
				}
			}

			return (values.ToArray(), unheld);
		}
	}

	private object? RunLoad(RuntimeAssetKey key, Func<RuntimeAssetKey, object?> load, Load current, int generation)
	{
		try
		{
			var value = load(key);
			lock (_sync)
			{
				if (generation == _generation)
				{
					_entries[key] = new Entry
					{
						Value = value
					};
				}
			}

			return value;
		}
		finally
		{
			lock (_sync)
			{
				_loads.Remove(key);
			}

			current.Done.SetResult();
		}
	}

	private bool TryGet(RuntimeAssetKey key, out object? value)
	{
		value = null;
		if (_entries.TryGetValue(key, out var entry) == false)
		{
			return false;
		}

		if (entry.Unused is null)
		{
			value = entry.Value;

			return true;
		}

		if (entry.Unused.TryGetTarget(out value))
		{
			entry.Value = value;
			entry.Unused = null;

			return true;
		}

		_entries.Remove(key);

		return false;
	}

	private sealed class Load
	{
		public int ThreadId { get; } = Environment.CurrentManagedThreadId;
		public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
	}

	private sealed class Entry
	{
		public object? Value { get; set; }

		/// <summary>Set instead of <see cref="Value"/> once nothing holds the asset any more.</summary>
		public WeakReference<object>? Unused { get; set; }
	}
}
