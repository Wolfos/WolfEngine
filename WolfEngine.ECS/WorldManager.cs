using WolfEngine.Profiling;

namespace WolfEngine.ECS;

internal interface IWorldManager
{
	public World CreateWorld(WorldTag tag);
	public void RegisterWorld(World world);
	public bool RemoveWorld(World world);
	public void AddSystem<T>(SystemExecutionGroup group = SystemExecutionGroup.Shared) where T : ISystem, new();
	public void AddSystem(ISystem system, SystemExecutionGroup group = SystemExecutionGroup.Shared);
	public bool RemoveSystem(ISystem system);
	public void SetExceptionHandler(SystemExecutionGroup groupMask, Action<ISystem, Exception>? exceptionHandler);

	/// <summary>
	/// Receives exceptions that coroutines of this manager's worlds don't catch, with the coroutine's name. Without a
	/// handler they are thrown from the update that ran the coroutine. See <see cref="CoroutineScheduler"/>.
	/// </summary>
	public void SetCoroutineExceptionHandler(Action<string, Exception>? exceptionHandler);
	public void Update(float deltaTime, WorldTag worldTagMask, SystemExecutionGroup groupMask = SystemExecutionGroup.All);
	public void PhysicsUpdate(float fixedDeltaTime, WorldTag worldTagMask, SystemExecutionGroup groupMask = SystemExecutionGroup.All);
	public void OnPreRender(float deltaTime, WorldTag worldTagMask, SystemExecutionGroup groupMask = SystemExecutionGroup.All);
	public void OnDrawGizmos(WorldTag worldTagMask, SystemExecutionGroup groupMask = SystemExecutionGroup.All);

	/// <summary>Tells every <see cref="ICellListener"/> that a streamed cell finished loading.</summary>
	public void OnCellLoaded(World world, LoadedCell cell);

	/// <summary>Tells every <see cref="ICellListener"/> that a loaded cell is about to unload.</summary>
	public void OnCellUnloading(World world, LoadedCell cell);
}

internal class WorldManager: IWorldManager
{
	private readonly List<World> _worlds = new();
	private readonly List<SystemRegistration> _systems = new();
	private SystemExecutionGroup _recoverableExceptionGroupMask;
	private Action<ISystem, Exception>? _exceptionHandler;
	private readonly CoroutineExceptionRoute _coroutineExceptions = new();

	private readonly record struct SystemRegistration(ISystem System, SystemExecutionGroup Group);
	
	public World CreateWorld(WorldTag tag)
	{
		var world = new World(tag);
		RegisterWorld(world);
		return world;
	}

	public void RegisterWorld(World world)
	{
		ArgumentNullException.ThrowIfNull(world);
		if (_worlds.Contains(world))
		{
			return;
		}

		world.CoroutineExceptionRoute = _coroutineExceptions;
		_worlds.Add(world);
	}

	public bool RemoveWorld(World world)
	{
		ArgumentNullException.ThrowIfNull(world);
		var removed = _worlds.Remove(world);
		if (removed == false)
		{
			return false;
		}

		List<Exception>? failures = null;
		try
		{
			// Before the removal listeners, so coroutines' finally blocks still see the world's systems.
			world.CoroutinesIfCreated?.CancelAll();
		}
		catch (Exception exception)
		{
			(failures ??= []).Add(exception);
		}

		foreach (var registration in _systems.ToArray())
		{
			if (registration.System is not IWorldRemovedListener listener)
			{
				continue;
			}

			try
			{
				listener.OnWorldRemoved(world);
			}
			catch (Exception exception) when (CanRecoverException(registration.Group))
			{
				_exceptionHandler!(registration.System, exception);
			}
			catch (Exception exception)
			{
				(failures ??= []).Add(exception);
			}
		}

		if (failures is not null) throw new AggregateException("World removal listeners failed.", failures);
		return true;
	}

	public void AddSystem<T>(SystemExecutionGroup group = SystemExecutionGroup.Shared) where T : ISystem, new()
	{
		var system = new T();
		AddSystem(system, group);
	}

	public void AddSystem(ISystem system, SystemExecutionGroup group = SystemExecutionGroup.Shared)
	{
		ArgumentNullException.ThrowIfNull(system);
		if (_systems.Exists(registration => ReferenceEquals(registration.System, system)))
		{
			return;
		}

		_systems.Add(new SystemRegistration(system, group));
	}

	public bool RemoveSystem(ISystem system)
	{
		ArgumentNullException.ThrowIfNull(system);
		var removed = false;
		for (var index = _systems.Count - 1; index >= 0; index--)
		{
			if (ReferenceEquals(_systems[index].System, system))
			{
				_systems.RemoveAt(index);
				removed = true;
			}
		}

		return removed;
	}

	public void SetExceptionHandler(SystemExecutionGroup groupMask, Action<ISystem, Exception>? exceptionHandler)
	{
		_recoverableExceptionGroupMask = exceptionHandler is null ? SystemExecutionGroup.None : groupMask;
		_exceptionHandler = exceptionHandler;
	}

	public void SetCoroutineExceptionHandler(Action<string, Exception>? exceptionHandler)
	{
		_coroutineExceptions.Handler = exceptionHandler;
	}

	public void Update(float deltaTime, WorldTag worldTagMask, SystemExecutionGroup groupMask = SystemExecutionGroup.All)
	{
		foreach (var world in _worlds)
		{
			if ((world.Tag & worldTagMask) == 0)
			{
				continue;
			}
			
			for (var index = 0; index < _systems.Count; index++)
			{
				var registration = _systems[index];
				if ((registration.Group & groupMask) == 0 ||
				    registration.System is not IUpdate updateable)
				{
					continue;
				}

				try
				{
					if ((updateable.GetTag() & world.ExecutionTag) != 0)
					{
						using(FrameProfiler.Instance.Measure(updateable.GetType().Name))
						{
							updateable.Update(deltaTime, world);
						}
					}
				}
				catch (Exception exception) when (CanRecoverException(registration.Group))
				{
					_exceptionHandler!(registration.System, exception);
				}
			}

			// Right after the world's systems. Coroutines are gameplay, so they hold still when that group doesn't run.
			if ((groupMask & SystemExecutionGroup.Gameplay) != 0 &&
			    world.CoroutinesIfCreated is { } coroutines)
			{
				using (FrameProfiler.Instance.Measure("Coroutines"))
				{
					coroutines.Update(deltaTime);
				}
			}
		}
	}

	public void PhysicsUpdate(float fixedDeltaTime, WorldTag worldTagMask, SystemExecutionGroup groupMask = SystemExecutionGroup.All)
	{
		foreach (var world in _worlds)
		{
			if ((world.Tag & worldTagMask) == 0)
			{
				continue;
			}

			for (var index = 0; index < _systems.Count; index++)
			{
				var registration = _systems[index];
				if ((registration.Group & groupMask) == 0 ||
				    registration.System is not IPhysicsUpdate physicsUpdate)
				{
					continue;
				}

				try
				{
					if ((physicsUpdate.GetTag() & world.ExecutionTag) != 0)
					{
						using (FrameProfiler.Instance.Measure(physicsUpdate.GetType().Name))
						{
							physicsUpdate.PhysicsUpdate(fixedDeltaTime, world);
						}
					}
				}
				catch (Exception exception) when (CanRecoverException(registration.Group))
				{
					_exceptionHandler!(registration.System, exception);
				}
			}

			if ((groupMask & SystemExecutionGroup.Gameplay) != 0)
			{
				world.CoroutinesIfCreated?.PhysicsUpdate();
			}
		}
	}

	public void OnPreRender(float deltaTime, WorldTag worldTagMask, SystemExecutionGroup groupMask = SystemExecutionGroup.All)
	{
		foreach (var world in _worlds)
		{
			if ((world.Tag & worldTagMask) == 0)
			{
				continue;
			}

			TransformSystem? transforms = null;
			for (var index = 0; index < _systems.Count; index++)
			{
				var registration = _systems[index];
				if ((registration.Group & groupMask) == 0 ||
				    registration.System is not IPreRender preRender)
				{
					continue;
				}

				if (preRender is TransformSystem transformSystem)
				{
					transforms = transformSystem;
				}

				try
				{
					if ((preRender.GetTag() & world.ExecutionTag) != 0)
					{
						using (FrameProfiler.Instance.Measure(preRender.GetType().Name))
						{
							preRender.PreRender(deltaTime, world);
						}
					}
				}
				catch (Exception exception) when (CanRecoverException(registration.Group))
				{
					_exceptionHandler!(registration.System, exception);
				}
			}

			// Systems registered after the transform system, as all gameplay's are, may have moved entities since it ran.
			// Left dirty, those would be drawn a frame late: a gameplay camera would trail what it follows by a frame.
			transforms?.PreRender(deltaTime, world);
		}
	}

	public void OnCellLoaded(World world, LoadedCell cell)
	{
		NotifyCellListeners(listener => listener.OnCellLoaded(world, cell));
	}

	public void OnCellUnloading(World world, LoadedCell cell)
	{
		NotifyCellListeners(listener => listener.OnCellUnloading(world, cell));
	}

	private void NotifyCellListeners(Action<ICellListener> notify)
	{
		for (var index = 0; index < _systems.Count; index++)
		{
			var registration = _systems[index];
			if (registration.System is not ICellListener listener)
			{
				continue;
			}

			try
			{
				notify(listener);
			}
			catch (Exception exception) when (CanRecoverException(registration.Group))
			{
				_exceptionHandler!(registration.System, exception);
			}
		}
	}

	private bool CanRecoverException(SystemExecutionGroup systemGroup)
	{
		return _exceptionHandler is not null &&
		       (systemGroup & _recoverableExceptionGroupMask) != 0;
	}

	public void OnDrawGizmos(WorldTag worldTagMask, SystemExecutionGroup groupMask = SystemExecutionGroup.All)
	{
		foreach (var world in _worlds)
		{
			if ((world.Tag & worldTagMask) == 0)
			{
				continue;
			}

			for (var index = 0; index < _systems.Count; index++)
			{
				var registration = _systems[index];
				if ((registration.Group & groupMask) == 0 ||
				    registration.System is not IOnDrawGizmos gizmoDrawer)
				{
					continue;
				}

				try
				{
					if ((gizmoDrawer.GetTag() & world.ExecutionTag) != 0)
					{
						gizmoDrawer.OnDrawGizmos(world);
					}
				}
				catch (Exception exception) when (CanRecoverException(registration.Group))
				{
					_exceptionHandler!(registration.System, exception);
				}
			}
		}
	}
}
