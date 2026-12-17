using System.Numerics;
using DotRecast.Detour.Crowd;
using WolfEngine.ECS;
using WolfEngine.Physics;
using WolfEngine.Profiling;

namespace WolfEngine.Navigation;

/// <summary>
/// Runs a Game world's navigation each frame: loads the navmesh of its <see cref="NavMeshSurface"/>, cuts
/// <see cref="NavMeshObstacle"/>s and adds <see cref="NavMeshOffMeshLink"/>s into it, and walks every
/// <see cref="NavMeshAgent"/> to its destination through DetourCrowd.
/// </summary>
/// <remarks>
/// <para>
/// The crowd plans each agent's velocity along its path and around other agents. The system then moves the entity:
/// as <see cref="ICharacterControllerService.Move"/> does, with gravity, when it has a <see cref="CharacterController"/>,
/// otherwise by placing it on the navmesh. The crowd picks up wherever the entity actually ended up next frame, so walls,
/// steps, pushes and teleports all keep the agent and its entity together. On an off-mesh link the entity is moved
/// along the link directly and <see cref="NavMeshAgent.IsOnOffMeshLink"/> is set.
/// </para>
/// <para>
/// Obstacle cuts rebuild at most <see cref="MaxTileRebuildsPerFrame"/> tiles a frame. In a navmesh too large to build
/// whole, the tiles around agents and along their way are built as they go, for about
/// <see cref="TileBuildMilliseconds"/> a frame, and an agent's path is pending until they are. Register the system after
/// <see cref="CharacterControllerSystem"/>; the editor and <c>RuntimeHost</c> do.
/// </para>
/// </remarks>
internal sealed class NavigationSystem : IUpdate, IWorldRemovedListener
{
	/// <summary>The most navmesh tiles rebuilt for obstacle changes in one frame.</summary>
	public const int MaxTileRebuildsPerFrame = 8;

	/// <summary>The time spent a frame, in milliseconds, on building tiles agents need.</summary>
	public const float TileBuildMilliseconds = 2.0f;

	/// <summary>How far, in metres, an entity may stray from its crowd agent before the agent is placed again.</summary>
	private const float ResyncDistance = 1.0f;

	private const float Gravity = -9.81f;

	/// <summary>The speed, in metres per second, below which a grounded agent stands still.</summary>
	private const float StandingSpeed = 0.01f;

	private const float MaximumDeltaTime = 0.1f;

	private readonly CharacterControllerSystem? _characterControllers;
	private readonly List<Entity> _agentScratch = new();
	private readonly List<Entity> _removedScratch = new();
	private readonly HashSet<Entity> _liveScratch = new();

	public NavigationSystem(CharacterControllerSystem? characterControllers)
	{
		_characterControllers = characterControllers;
	}

	public WorldTag GetTag() => WorldTag.Game;

	public void Update(float deltaTime, World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		using (FrameProfiler.Instance.Measure("Navigation"))
		{
			if (NavigationWorldRegistry.GetOrLoad(world) is not { } runtime)
			{
				MarkAgentsOffNavMesh(world);
				return;
			}

			NavigationWorldRegistry.SynchronizeLinksAndObstacles(world, runtime);
			runtime.Update(MaxTileRebuildsPerFrame);
			runtime.BuildRequestedTiles(TimeSpan.FromMilliseconds(TileBuildMilliseconds));

			deltaTime = float.IsFinite(deltaTime) && deltaTime > 0.0f ? MathF.Min(deltaTime, MaximumDeltaTime) : 1.0f / 60.0f;
			UpdateAgents(world, runtime, deltaTime);
		}
	}

	public void OnWorldRemoved(World world)
	{
		if (world is null)
		{
			return;
		}

		NavigationWorldRegistry.Remove(world);
	}

	private void UpdateAgents(World world, NavMeshRuntime runtime, float deltaTime)
	{
		_agentScratch.Clear();
		foreach (var entry in world.View<NavMeshAgent>())
		{
			_agentScratch.Add(entry.Entity);
		}

		if (_agentScratch.Count == 0 && runtime.Crowd is null)
		{
			return;
		}

		var maxRadius = MathF.Max(runtime.Settings.AgentRadius, 0.1f);
		foreach (var entity in _agentScratch)
		{
			maxRadius = MathF.Max(maxRadius, world.GetComponent<NavMeshAgent>(entity).Radius);
		}

		if (runtime.Crowd is null || runtime.Crowd.MaxAgentRadius < maxRadius)
		{
			runtime.Crowd = new NavMeshCrowd(runtime, maxRadius);
		}

		var crowd = runtime.Crowd;
		RemoveStaleAgents(crowd);

		foreach (var entity in _agentScratch)
		{
			PrepareAgent(world, runtime, crowd, entity, deltaTime);
		}

		crowd.Update(deltaTime);

		foreach (var entity in _agentScratch)
		{
			ApplyAgent(world, runtime, crowd, entity, deltaTime);
		}
	}

	private void RemoveStaleAgents(NavMeshCrowd crowd)
	{
		_liveScratch.Clear();
		foreach (var entity in _agentScratch)
		{
			_liveScratch.Add(entity);
		}

		_removedScratch.Clear();
		foreach (var entity in crowd.Agents.Keys)
		{
			if (_liveScratch.Contains(entity) == false)
			{
				_removedScratch.Add(entity);
			}
		}

		foreach (var entity in _removedScratch)
		{
			crowd.Remove(entity);
		}
	}

	private static void PrepareAgent(World world, NavMeshRuntime runtime, NavMeshCrowd crowd, Entity entity, float deltaTime)
	{
		ref var agent = ref world.GetComponent<NavMeshAgent>(entity);
		var position = GetPosition(world, entity);
		var placementExtents = PlacementExtents(agent);

		// The tiles next to its own, so it doesn't take the edge of what is built for a wall.
		var surroundings = new Vector3(runtime.TileSizeMeters);
		var areTilesBuilt = runtime.RequestTiles(position - surroundings, position + surroundings);
		if (crowd.TryGet(entity, out var state) == false)
		{
			if (areTilesBuilt == false)
			{
				agent.Status = agent.HasDestination ? NavMeshAgentStatus.PathPending : NavMeshAgentStatus.Idle;
				agent.Velocity = Vector3.Zero;
				return;
			}

			if (runtime.TryFindNearest(position, placementExtents, out _, out var placed) == false ||
			    crowd.Add(entity, placed, agent) is not { } added)
			{
				agent.Status = NavMeshAgentStatus.NotOnNavMesh;
				agent.Velocity = Vector3.Zero;
				return;
			}

			state = added;
			state.LastParams = agent;
		}

		if (ParamsChanged(state.LastParams, agent))
		{
			crowd.UpdateParams(state, agent);
			state.LastParams = agent;
		}

		NavMeshCrowd.PaceLinkCrossing(state, agent.Speed, deltaTime);
		var crowdAgent = state.Agent;
		if (crowdAgent.state == DtCrowdAgentState.DT_CROWDAGENT_STATE_WALKING)
		{
			var offset = position - NavMeshBuilder.ToVector3(crowdAgent.npos);
			var horizontal = new Vector2(offset.X, offset.Z).Length();
			if (horizontal > ResyncDistance || MathF.Abs(offset.Y) > runtime.Settings.AgentHeight)
			{
				if (runtime.TryFindNearest(position, placementExtents, out var polygon, out var placed))
				{
					crowdAgent.corridor.Reset(polygon, NavMeshBuilder.ToRc(placed));
					crowdAgent.boundary.Reset();
					crowdAgent.npos = NavMeshBuilder.ToRc(placed);
					state.AppliedRequest = agent.RequestVersion - 1;
				}
			}
			else
			{
				crowdAgent.corridor.MovePosition(NavMeshBuilder.ToRc(position), runtime.Query, runtime.Filter);
				crowdAgent.npos = crowdAgent.corridor.GetPos();
			}
		}

		if (state.AppliedRequest == agent.RequestVersion)
		{
			return;
		}

		// It carries on as it was, such as towards where its target stood before, until the way there is built.
		if (agent.HasDestination && runtime.RequestTilesForPath(position, agent.Destination) == false)
		{
			if (agent.Status != NavMeshAgentStatus.Moving)
			{
				agent.Status = NavMeshAgentStatus.PathPending;
			}

			return;
		}

		state.AppliedRequest = agent.RequestVersion;
		if (agent.HasDestination == false)
		{
			crowd.ResetMoveTarget(state);
			agent.Status = NavMeshAgentStatus.Idle;
			return;
		}

		if (runtime.TryFindNearest(agent.Destination, placementExtents, out var targetPolygon, out var target) == false ||
		    crowd.RequestMoveTarget(state, targetPolygon, target) == false)
		{
			crowd.ResetMoveTarget(state);
			agent.Status = NavMeshAgentStatus.Failed;
			return;
		}

		state.Target = target;
		agent.Status = NavMeshAgentStatus.PathPending;
	}

	private void ApplyAgent(World world, NavMeshRuntime runtime, NavMeshCrowd crowd, Entity entity, float deltaTime)
	{
		if (crowd.TryGet(entity, out var state) == false)
		{
			return;
		}

		ref var agent = ref world.GetComponent<NavMeshAgent>(entity);
		var crowdAgent = state.Agent;
		var position = GetPosition(world, entity);
		var desired = NavMeshBuilder.ToVector3(crowdAgent.npos);
		var onLink = crowdAgent.state == DtCrowdAgentState.DT_CROWDAGENT_STATE_OFFMESH;
		agent.IsOnOffMeshLink = onLink;

		if (onLink)
		{
			world.SetWorldPosition(entity, desired);
			agent.FallSpeed = 0.0f;
		}
		else if (world.HasComponent<CharacterController>(entity) && _characterControllers is not null)
		{
			MoveCharacter(world, entity, ref agent, new Vector3(desired.X - position.X, 0.0f, desired.Z - position.Z), deltaTime);
		}
		else if (Vector3.DistanceSquared(desired, position) > 1e-10f)
		{
			world.SetWorldPosition(entity, desired);
		}

		var moved = GetPosition(world, entity);
		agent.Velocity = (moved - position) / deltaTime;
		TurnTowards(world, entity, agent, agent.Velocity, deltaTime);
		UpdateStatus(ref agent, state, crowd, moved, runtime.Settings.AgentHeight);
	}

	private void MoveCharacter(World world, Entity entity, ref NavMeshAgent agent, Vector3 horizontal, float deltaTime)
	{
		var controller = world.GetComponent<CharacterController>(entity);
		if (controller.IsGrounded)
		{
			agent.FallSpeed = 0.0f;
		}

		// Pushed down while it stands, it would creep along the slightest slope. A move by nothing still finds out when the
		// ground is gone.
		var isStanding = controller.IsGrounded &&
		                 horizontal.Length() < StandingSpeed * deltaTime;
		if (isStanding)
		{
			horizontal = Vector3.Zero;
		}
		else
		{
			agent.FallSpeed += Gravity * deltaTime;
		}

		var motion = horizontal + Vector3.UnitY * (agent.FallSpeed * deltaTime);
		_characterControllers!.Move(world, entity, motion, deltaTime);
		if (world.GetComponent<CharacterController>(entity).IsGrounded)
		{
			agent.FallSpeed = 0.0f;
		}
	}

	/// <param name="heightTolerance">
	/// How far above or below its target, in metres, an agent has still arrived. The navmesh spans dips and bumps, so this
	/// is the height the navmesh was built for and not the agent's own, which a small animal's is less than.
	/// </param>
	private static void UpdateStatus(
		ref NavMeshAgent agent,
		NavMeshCrowd.AgentState state,
		NavMeshCrowd crowd,
		Vector3 position,
		float heightTolerance)
	{
		var crowdAgent = state.Agent;
		if (agent.HasDestination == false)
		{
			if (agent.Status != NavMeshAgentStatus.Arrived)
			{
				agent.Status = NavMeshAgentStatus.Idle;
			}

			agent.RemainingDistance = 0.0f;
			return;
		}

		var toTarget = state.Target - position;
		var horizontalDistance = new Vector2(toTarget.X, toTarget.Z).Length();
		agent.RemainingDistance = RemainingDistance(crowdAgent, position, state.Target);
		if (horizontalDistance <= MathF.Max(agent.StoppingDistance, 0.01f) && MathF.Abs(toTarget.Y) < heightTolerance)
		{
			agent.HasDestination = false;
			agent.Status = NavMeshAgentStatus.Arrived;
			crowd.ResetMoveTarget(state);
			state.AppliedRequest = agent.RequestVersion;
			return;
		}

		agent.Status = crowdAgent.targetState switch
		{
			DtMoveRequestState.DT_CROWDAGENT_TARGET_FAILED => NavMeshAgentStatus.Failed,
			DtMoveRequestState.DT_CROWDAGENT_TARGET_REQUESTING or
			DtMoveRequestState.DT_CROWDAGENT_TARGET_WAITING_FOR_QUEUE or
			DtMoveRequestState.DT_CROWDAGENT_TARGET_WAITING_FOR_PATH => NavMeshAgentStatus.PathPending,
			DtMoveRequestState.DT_CROWDAGENT_TARGET_VALID when crowdAgent.partial => NavMeshAgentStatus.Partial,
			DtMoveRequestState.DT_CROWDAGENT_TARGET_VALID => NavMeshAgentStatus.Moving,
			_ => agent.Status
		};
	}

	private static float RemainingDistance(DtCrowdAgent crowdAgent, Vector3 position, Vector3 target)
	{
		var distance = 0.0f;
		var previous = position;
		for (var i = 0; i < crowdAgent.ncorners; i++)
		{
			var corner = NavMeshBuilder.ToVector3(crowdAgent.corners[i].pos);
			distance += Vector3.Distance(previous, corner);
			previous = corner;
		}

		if (crowdAgent.ncorners == 0 || Vector3.DistanceSquared(previous, target) > 0.01f)
		{
			distance += Vector3.Distance(previous, target);
		}

		return distance;
	}

	private static void TurnTowards(World world, Entity entity, in NavMeshAgent agent, Vector3 velocity, float deltaTime)
	{
		var horizontal = new Vector3(velocity.X, 0.0f, velocity.Z);
		if (agent.AngularSpeed <= 0.0f ||
		    horizontal.LengthSquared() < 0.01f ||
		    world.TryGetCurrentWorldMatrix(entity, out var matrix) == false ||
		    Matrix4x4.Decompose(matrix, out _, out var current, out _) == false)
		{
			return;
		}

		var desired = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Atan2(horizontal.X, horizontal.Z));
		var dot = MathF.Min(1.0f, MathF.Abs(Quaternion.Dot(Quaternion.Normalize(current), desired)));
		var angle = 2.0f * MathF.Acos(dot);
		var maximum = agent.AngularSpeed * MathF.PI / 180.0f * deltaTime;
		var rotation = angle <= maximum || angle <= 1e-4f
			? desired
			: Quaternion.Slerp(Quaternion.Normalize(current), desired, maximum / angle);
		world.SetWorldRotation(entity, rotation);
	}

	private static void MarkAgentsOffNavMesh(World world)
	{
		foreach (var entry in world.View<NavMeshAgent>())
		{
			entry.First.Status = NavMeshAgentStatus.NotOnNavMesh;
			entry.First.Velocity = Vector3.Zero;
		}
	}

	private static Vector3 PlacementExtents(in NavMeshAgent agent)
	{
		var range = float.IsFinite(agent.PlacementRange) && agent.PlacementRange > 0.0f ? agent.PlacementRange : 2.0f;

		return new Vector3(range, MathF.Max(range, NavigationService.DefaultVerticalSearch), range);
	}

	private static bool ParamsChanged(in NavMeshAgent previous, in NavMeshAgent current)
	{
		return previous.Speed != current.Speed ||
		       previous.Acceleration != current.Acceleration ||
		       previous.Radius != current.Radius ||
		       previous.Height != current.Height ||
		       previous.AvoidOtherAgents != current.AvoidOtherAgents;
	}

	private static Vector3 GetPosition(World world, Entity entity)
	{
		return world.TryGetCurrentWorldMatrix(entity, out var matrix) ? matrix.Translation : Vector3.Zero;
	}
}
