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

		foreach (var state in _agents.Values)
		{
			var isCrossing = state.Agent.animation.active;
			if (isCrossing && state.IsCrossingLink == false)
			{
				BeginLinkCrossing(state, deltaTime);
			}

			state.IsCrossingLink = isCrossing;
		}
	}

	/// <summary>
	/// Takes back the first step of a crossing, which Detour takes at its own speed in the update that starts it, and goes
	/// on towards the link's start at the agent's.
	/// </summary>
	private static void BeginLinkCrossing(AgentState state, float deltaTime)
	{
		var crossing = state.Agent.animation;
		var position = NavMeshBuilder.ToVector3(crossing.initPos);
		var approach = NavMeshBuilder.ToVector3(crossing.startPos) - position;
		var step = state.Agent.option.maxSpeed * deltaTime;
		var distance = approach.Length();
		if (distance > step)
		{
			approach *= step / distance;
		}

		state.Agent.npos = NavMeshBuilder.ToRc(position + approach);
		crossing.initPos = state.Agent.npos;
		crossing.t = 0.0f;
	}

	/// <summary>
	/// Moves an agent on an off-mesh link at <paramref name="speed"/> in the next update, or keeps it where it is while that
	/// is zero. Detour sets how long a crossing takes when it starts, at twice the agent's speed then, which never ends for a
	/// speed of zero, and gives the way to the link's start a fixed share of that time however long it is.
	/// </summary>
	public static void PaceLinkCrossing(AgentState state, float speed, float deltaTime)
	{
		// The share of a crossing in which Detour brings the agent to the link's start.
		const float approachShare = 0.15f;
		const float minimumDistance = 0.001f;

		var crossing = state.Agent.animation;
		if (crossing.active == false || deltaTime <= 0.0f) return;

		var step = MathF.Max(speed, 0.0f) * deltaTime;
		if (step < minimumDistance * deltaTime)
		{
			// The update adds it again.
			crossing.t -= deltaTime;

			return;
		}

		var start = NavMeshBuilder.ToVector3(crossing.startPos);
		var approach = MathF.Max(Vector3.Distance(NavMeshBuilder.ToVector3(crossing.initPos), start), minimumDistance);
		var length = MathF.Max(Vector3.Distance(start, NavMeshBuilder.ToVector3(crossing.endPos)), minimumDistance);
		var done = float.IsFinite(crossing.tmax) && crossing.tmax > 0.0f ? MathF.Max(crossing.t / crossing.tmax, 0.0f) : 0.0f;
		var next = done;
		if (next < approachShare)
		{
			var approachLeft = (1.0f - next / approachShare) * approach;
			var approachStep = MathF.Min(step, approachLeft);
			next += approachStep / approach * approachShare;
			step -= approachStep;
		}

		next += step / length * (1.0f - approachShare);

		// The update adds deltaTime to the time, which must then be the next share of the whole.
		crossing.tmax = deltaTime / (next - done);
		crossing.t = done * crossing.tmax;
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

		/// <summary>Whether it was on an off-mesh link after the last update.</summary>
		public bool IsCrossingLink { get; set; }

		public NavMeshAgent LastParams { get; set; }
	}
}
