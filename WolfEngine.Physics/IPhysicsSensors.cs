using WolfEngine.ECS;

namespace WolfEngine.Physics;

/// <summary>
/// Calls gameplay back when a collider touches a sensor: a collider whose <see cref="Rigidbody.IsSensor"/> is set, such
/// as a trigger zone or a booster pad.
/// </summary>
/// <remarks>
/// The engine registers an implementation for gameplay: take this interface as a constructor parameter. A game can
/// replace it by registering its own in <c>IGameplayModule.ConfigureServices</c>.
/// </remarks>
/// <example>
/// <code>
/// // Registered in IGameplayModule.OnLoaded, once the scene's world exists, and disposed in OnUnloading.
/// _boosterSubscription = sensors.RegisterSensorCallback&lt;BoosterPad, Vehicle&gt;(world, (world, booster, vehicle, contact) =&gt;
/// {
/// 	if (contact.EventType == PhysicsContactEventType.Added)
/// 	{
/// 		Boost(world, vehicle, world.GetComponent&lt;BoosterPad&gt;(booster));
/// 	}
/// });
/// </code>
/// </example>
public interface IPhysicsSensors
{
	/// <summary>
	/// Calls <paramref name="callback"/> for each contact in <paramref name="world"/> between a sensor on an entity with
	/// <typeparamref name="TSensor"/> and a collider on an entity with <typeparamref name="TOther"/>: when the contact
	/// starts, each step it persists, and when it ends, as long as both entities are alive and have those components.
	/// </summary>
	/// <remarks>
	/// <para>
	/// The callback runs on the thread that steps the world's physics, after the simulation step, once dynamic bodies
	/// have been written back to the world, so it may change components and transforms.
	/// </para>
	/// <para>
	/// The registration belongs to <paramref name="world"/>: it ends when the subscription is disposed or the world is
	/// removed, whichever comes first, and never sees another world's contacts. Register again for the next scene.
	/// </para>
	/// </remarks>
	/// <param name="world">The world whose contacts to report.</param>
	/// <param name="callback">Called with the world, the sensor entity, the other entity and the contact.</param>
	/// <typeparam name="TSensor">A component the sensor's entity has.</typeparam>
	/// <typeparam name="TOther">A component the other entity has.</typeparam>
	/// <returns>The subscription. Dispose it to stop the callbacks; disposing it again, or after the world is gone, does nothing.</returns>
	IDisposable RegisterSensorCallback<TSensor, TOther>(World world, Action<World, Entity, Entity, PhysicsContactEvent> callback)
		where TSensor : struct, IEntityComponent
		where TOther : struct, IEntityComponent;
}
