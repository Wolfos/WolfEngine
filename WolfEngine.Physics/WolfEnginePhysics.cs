using WolfEngine.ECS;

namespace WolfEngine.Physics;

public static class WolfEnginePhysics
{
	/// <summary>
	/// Adds the physics systems in the order they must run: vehicles before the simulation step, character controllers
	/// after it, and bone hitboxes after animation, which the caller registers first.
	/// </summary>
	public static void AddDefaultSystems(IWorldManager worldManager)
	{
		worldManager.AddSystem(new VehicleSystem(), SystemExecutionGroup.Gameplay);
		worldManager.AddSystem(new RigidbodySystem(), SystemExecutionGroup.Gameplay);
		worldManager.AddSystem(new CharacterControllerSystem(), SystemExecutionGroup.Gameplay);
		worldManager.AddSystem(new BoneHitboxSystem(), SystemExecutionGroup.Gameplay);
	}
}
