using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

/// <summary>Where a <see cref="NavMeshAgent"/> is in reaching its destination.</summary>
public enum NavMeshAgentStatus
{
	/// <summary>No destination, or it was stopped.</summary>
	Idle,

	/// <summary>The world has no navmesh, or the agent is too far from it to be placed.</summary>
	NotOnNavMesh,

	/// <summary>A path to the destination is being found.</summary>
	PathPending,

	/// <summary>Following a path.</summary>
	Moving,

	/// <summary>Within <see cref="NavMeshAgent.StoppingDistance"/> of the destination.</summary>
	Arrived,

	/// <summary>No path reaches the destination's polygon; the agent walks as close as it can get.</summary>
	Partial,

	/// <summary>The destination is not near the navmesh.</summary>
	Failed
}

/// <summary>
/// Walks an entity along navmesh paths to a destination, avoiding other agents (DetourCrowd's RVO-like avoidance). With
/// a <see cref="Physics.CharacterController"/> on the entity, <see cref="NavigationSystem"/> moves it through
/// <see cref="Physics.ICharacterControllerService.Move"/> with gravity, so it collides like any character; without one it
/// places the entity on the navmesh.
/// </summary>
/// <example>
/// <code>
/// ref var agent = ref world.GetComponent&lt;NavMeshAgent&gt;(npc);
/// agent.SetDestination(target);
/// // Later frames: agent.Status, agent.RemainingDistance, agent.Velocity.
/// </code>
/// </example>
public struct NavMeshAgent : IEntityComponent
{
	/// <summary>Top speed in metres per second.</summary>
	[Unit("m/s")]
	public float Speed;

	/// <summary>How fast it speeds up and slows down, in metres per second squared.</summary>
	[Unit("m/s²")]
	public float Acceleration;

	/// <summary>How fast it turns to face where it walks, in degrees per second; 0 leaves the rotation alone.</summary>
	[Unit("°/s")]
	public float AngularSpeed;

	/// <summary>It counts as arrived this close to its destination, in metres.</summary>
	[Unit("m")]
	public float StoppingDistance;

	/// <summary>Its radius for avoiding other agents. The navmesh keeps walls <see cref="NavMeshBuildSettings.AgentRadius"/> away.</summary>
	[Unit("m")]
	public float Radius;

	[Unit("m")]
	public float Height;

	/// <summary>Whether it steers around other agents. Without it agents only separate when they overlap.</summary>
	public bool AvoidOtherAgents;

	/// <summary>How far from the navmesh, in metres, a destination or the agent's own position may be and still be used.</summary>
	[Unit("m")]
	public float PlacementRange;

	/// <summary>The destination of the last <see cref="SetDestination"/>.</summary>
	[NotSerialized]
	[HideFromEditor]
	public Vector3 Destination { readonly get; internal set; }

	/// <summary>How the agent is doing, as of the last navigation update.</summary>
	[NotSerialized]
	[HideFromEditor]
	public NavMeshAgentStatus Status { readonly get; internal set; }

	/// <summary>The velocity it moved at in the last navigation update, in metres per second.</summary>
	[NotSerialized]
	[HideFromEditor]
	public Vector3 Velocity { readonly get; internal set; }

	/// <summary>The distance left along its path, in metres, as of the last navigation update.</summary>
	[NotSerialized]
	[HideFromEditor]
	public float RemainingDistance { readonly get; internal set; }

	/// <summary>Whether it is crossing an off-mesh link, so gameplay can play a jump or climb.</summary>
	[NotSerialized]
	[HideFromEditor]
	public bool IsOnOffMeshLink { readonly get; internal set; }

	[NotSerialized]
	[HideFromEditor]
	internal int RequestVersion;

	[NotSerialized]
	[HideFromEditor]
	internal bool HasDestination;

	[NotSerialized]
	[HideFromEditor]
	internal float FallSpeed;

	/// <summary>Sends the agent to a point. The path is found during the next navigation update.</summary>
	public void SetDestination(Vector3 destination)
	{
		Destination = destination;
		HasDestination = true;
		RequestVersion++;
		Status = NavMeshAgentStatus.PathPending;
	}

	/// <summary>Stops the agent where it is.</summary>
	public void Stop()
	{
		HasDestination = false;
		RequestVersion++;
		Status = NavMeshAgentStatus.Idle;
	}

	public void ApplyDefaultValues(World world, Entity entity)
	{
		Speed = 3.5f;
		Acceleration = 8.0f;
		AngularSpeed = 540.0f;
		StoppingDistance = 0.2f;
		Radius = 0.5f;
		Height = 2.0f;
		AvoidOtherAgents = true;
		PlacementRange = 2.0f;
	}

	public static NavMeshAgent CreateDefault()
	{
		var agent = new NavMeshAgent();
		agent.ApplyDefaultValues(null!, new Entity());

		return agent;
	}
}
