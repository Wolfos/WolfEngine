using WolfEngine.ECS;

namespace WolfEngine.Physics;

internal interface IPhysicsSensorCallbackRegistration
{
	void TryDispatch(World world, Entity sensorEntity, Entity otherEntity, PhysicsContactEvent contactEvent);
}

internal sealed class PhysicsSensorCallbackRegistration<TSensor, TOther> : IPhysicsSensorCallbackRegistration
	where TSensor : struct, IEntityComponent
	where TOther : struct, IEntityComponent
{
	private readonly Action<World, Entity, Entity, PhysicsContactEvent> _callback;

	public PhysicsSensorCallbackRegistration(Action<World, Entity, Entity, PhysicsContactEvent> callback)
	{
		_callback = callback;
	}

	public void TryDispatch(World world, Entity sensorEntity, Entity otherEntity, PhysicsContactEvent contactEvent)
	{
		if (world.IsAlive(sensorEntity) == false ||
		    world.IsAlive(otherEntity) == false ||
		    world.HasComponent<TSensor>(sensorEntity) == false ||
		    world.HasComponent<TOther>(otherEntity) == false)
		{
			return;
		}

		_callback(world, sensorEntity, otherEntity, contactEvent);
	}
}

/// <summary>
/// The sensor callbacks registered for one world through <see cref="IPhysicsSensors"/>, kept in its
/// <see cref="PhysicsWorldState"/>. Callbacks may register and unregister from any thread, including from a callback.
/// </summary>
internal sealed class PhysicsSensorCallbackList
{
	private readonly Lock _sync = new();
	private readonly List<IPhysicsSensorCallbackRegistration> _registrations = new();

	public IDisposable Add(IPhysicsSensorCallbackRegistration registration)
	{
		lock (_sync)
		{
			_registrations.Add(registration);
		}

		return new PhysicsSensorCallbackSubscription(this, registration);
	}

	public void Remove(IPhysicsSensorCallbackRegistration registration)
	{
		lock (_sync)
		{
			_registrations.Remove(registration);
		}
	}

	public void Clear()
	{
		lock (_sync)
		{
			_registrations.Clear();
		}
	}

	/// <summary>Copies the registrations, so a callback can register or unregister while they are dispatched.</summary>
	/// <returns>False when there are none.</returns>
	public bool TryCopy(out IPhysicsSensorCallbackRegistration[] registrations)
	{
		lock (_sync)
		{
			if (_registrations.Count == 0)
			{
				registrations = [];

				return false;
			}

			registrations = _registrations.ToArray();

			return true;
		}
	}
}

internal sealed class PhysicsSensorCallbackSubscription : IDisposable
{
	private PhysicsSensorCallbackList? _callbacks;
	private IPhysicsSensorCallbackRegistration? _registration;

	public PhysicsSensorCallbackSubscription(PhysicsSensorCallbackList callbacks, IPhysicsSensorCallbackRegistration registration)
	{
		_callbacks = callbacks;
		_registration = registration;
	}

	public void Dispose()
	{
		var callbacks = Interlocked.Exchange(ref _callbacks, null);
		var registration = Interlocked.Exchange(ref _registration, null);
		if (callbacks is not null && registration is not null)
		{
			callbacks.Remove(registration);
		}
	}
}
