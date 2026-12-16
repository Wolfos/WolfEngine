using WolfEngine.ECS;

namespace WolfEngine.Physics;

/// <summary>
/// The engine's <see cref="IPhysicsSensors"/>. Registrations go into the world's physics state, so whichever
/// <see cref="RigidbodySystem"/> steps the world dispatches them, and they end with the world.
/// </summary>
internal sealed class PhysicsSensorService : IPhysicsSensors, IDisposable
{
	private int _disposed;

	/// <summary>Keeps the physics engine running while registrations can create world states.</summary>
	public PhysicsSensorService()
	{
		PhysicsWorldRegistry.AcquireOwner();
	}

	public IDisposable RegisterSensorCallback<TSensor, TOther>(World world, Action<World, Entity, Entity, PhysicsContactEvent> callback)
		where TSensor : struct, IEntityComponent
		where TOther : struct, IEntityComponent
	{
		ArgumentNullException.ThrowIfNull(world);
		ArgumentNullException.ThrowIfNull(callback);
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

		var registration = new PhysicsSensorCallbackRegistration<TSensor, TOther>(callback);

		return PhysicsWorldRegistry.GetOrCreateWorldState(world).SensorCallbacks.Add(registration);
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
		{
			return;
		}

		PhysicsWorldRegistry.ReleaseOwner();
	}
}
