using System.Numerics;
using DotRecast.Detour.Crowd;
using WolfEngine.ECS;

namespace WolfEngine.Navigation;

/// <summary>DetourCrowd for one world's agents: path following with local avoidance between agents.</summary>
internal sealed class NavMeshCrowd
{
	private readonly DtCrowd _crowd;
	private readonly Dictionary<Entity, AgentState> _agents = new();

	public NavMeshCrowd(NavMeshRuntime runtime, float maxAgentRadius)
	{
		MaxAgentRadius = maxAgentRadius;
		var config = new DtCrowdConfig(maxAgentRadius);
		_crowd = new DtCrowd(config, runtime.NavMesh, _ => runtime.Filter);
		var avoidance = new DtObstacleAvoidanceParams();
		_crowd.SetObstacleAvoidanceParams(0, avoidance);
	}

	public float MaxAgentRadius { get; }

	public int AgentCount => _agents.Count;

	public IReadOnlyDictionary<Entity, AgentState> Agents => _agents;

	public bool TryGet(Entity entity, out AgentState state)
	{
		return _agents.TryGetValue(entity, out state!);
	}

	public AgentState? Add(Entity entity, Vector3 position, in NavMeshAgent agent)
	{
		var crowdAgent = _crowd.AddAgent(NavMeshBuilder.ToRc(position), CreateParams(agent));
		if (crowdAgent is null || crowdAgent.state == DtCrowdAgentState.DT_CROWDAGENT_STATE_INVALID)
		{
			if (crowdAgent is not null)
			{
				_crowd.RemoveAgent(crowdAgent);
			}

			return null;
		}

		var state = new AgentState(crowdAgent);
		_agents.Add(entity, state);

		return state;
	}

	public void Remove(Entity entity)
	{
		if (_agents.Remove(entity, out var state))
		{
			_crowd.RemoveAgent(state.Agent);
		}
	}

	public void UpdateParams(AgentState state, in NavMeshAgent agent)
	{
		_crowd.UpdateAgentParameters(state.Agent, CreateParams(agent));
	}

	public bool RequestMoveTarget(AgentState state, long polygon, Vector3 target)
	{
		return _crowd.RequestMoveTarget(state.Agent, polygon, NavMeshBuilder.ToRc(target));
	}

	public void ResetMoveTarget(AgentState state)
	{
		_crowd.ResetMoveTarget(state.Agent);
	}

	public void Update(float deltaTime)
	{
		_crowd.Update(deltaTime, null);
	}

	private DtCrowdAgentParams CreateParams(in NavMeshAgent agent)
	{
		var radius = Math.Clamp(agent.Radius, 0.05f, MaxAgentRadius);
		var flags = DtCrowdAgentUpdateFlags.DT_CROWD_ANTICIPATE_TURNS |
		            DtCrowdAgentUpdateFlags.DT_CROWD_OPTIMIZE_VIS |
		            DtCrowdAgentUpdateFlags.DT_CROWD_OPTIMIZE_TOPO |
		            DtCrowdAgentUpdateFlags.DT_CROWD_SEPARATION;
		if (agent.AvoidOtherAgents)
		{
			flags |= DtCrowdAgentUpdateFlags.DT_CROWD_OBSTACLE_AVOIDANCE;
		}

		return new DtCrowdAgentParams
		{
			radius = radius,
			height = MathF.Max(0.1f, agent.Height),
			maxAcceleration = MathF.Max(0.1f, agent.Acceleration),
			maxSpeed = MathF.Max(0.0f, agent.Speed),
			collisionQueryRange = radius * 12.0f,
			pathOptimizationRange = radius * 30.0f,
			separationWeight = 2.0f,
			updateFlags = flags,
			obstacleAvoidanceType = 0,
			queryFilterType = 0
		};
	}

	/// <summary>One agent's crowd entry and what the system last asked of it.</summary>
	internal sealed class AgentState
	{
		public AgentState(DtCrowdAgent agent)
		{
			Agent = agent;
		}

		public DtCrowdAgent Agent { get; }

		/// <summary>The <see cref="NavMeshAgent.RequestVersion"/> last applied.</summary>
		public int AppliedRequest { get; set; } = -1;

		/// <summary>The navmesh point the agent is heading for.</summary>
		public Vector3 Target { get; set; }

		public bool Partial { get; set; }

		public NavMeshAgent LastParams { get; set; }
	}
}
