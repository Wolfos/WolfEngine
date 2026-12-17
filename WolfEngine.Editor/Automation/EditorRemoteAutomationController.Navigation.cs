using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Navigation;
using WolfEngine.Physics;

namespace WolfEngine.Editor.Automation;

/// <param name="AssetPath">The navmesh data asset the scene's surface now points at.</param>
/// <param name="CompressedKiB">The size of the baked tile-cache layers.</param>
internal sealed record AutomationNavMeshBakeResult(
	string AssetId,
	string AssetPath,
	int TileCountX,
	int TileCountZ,
	int LayerCount,
	int EmptyTiles,
	float CompressedKiB,
	float Seconds,
	int ColliderCount,
	int TerrainCount,
	int FoliageShapeCount,
	int TriangleCount,
	float[] BoundsMin,
	float[] BoundsMax,
	bool SceneSaved,
	AutomationNavMeshState State);

/// <param name="World">"play" for the Play-mode scene, "authoring" otherwise.</param>
internal sealed record AutomationNavMeshState(
	string World,
	bool IsLoaded,
	int TileCount,
	int PolygonCount,
	int TileLayerCount,
	int ObstacleCount,
	int LinkCount,
	int AgentCount,
	bool ObstaclesUpToDate,
	bool DebugDrawEnabled,
	int DebugLinesDrawn);

internal sealed record AutomationNavPathResult(string Status, float Length, int CornerCount, IReadOnlyList<float[]> Corners);

internal sealed record AutomationNavAgentSample(float Time, float[] Position, string Status, float Speed, bool OnLink);

/// <param name="Distance">How far the agent ended up from its destination, horizontally.</param>
internal sealed record AutomationNavAgentResult(
	string? EntityId,
	string EntityName,
	float[] Position,
	float[] Destination,
	string Status,
	float RemainingDistance,
	float Distance,
	bool HasCharacterController,
	IReadOnlyList<AutomationNavAgentSample> Samples);

/// <summary>Navmesh baking, path queries and a navmesh agent, for validating navigation.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	private const string AutomationNavAgentName = "Automation Nav Agent";

	private readonly NavMeshBakeService _navMeshBake;
	private readonly NavMeshGizmoDrawer _navMeshGizmos;
	private readonly INavigationService _navigation;
	private World? _navAgentWorld;
	private Entity _navAgent;

	/// <summary>
	/// Bakes the authoring scene's navmesh, adding a surface when it has none, optionally within a box and with other cell
	/// and agent sizes, and saves the scene so the surface keeps the new asset.
	/// </summary>
	public Task<AutomationNavMeshBakeResult> BakeNavMeshAsync(
		Vector3? boundsMin,
		Vector3? boundsMax,
		float? cellSize,
		float? agentRadius,
		bool saveScene,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (_playSession.IsActive)
			{
				throw new InvalidOperationException("Stop Play mode before baking the navmesh.");
			}

			var scene = _sceneWorkspace.CurrentScene;
			var surface = _navMeshBake.FindSurface(scene);
			var settings = surface.IsValid
				? scene.World.GetComponent<NavMeshSurface>(surface).Build
				: NavMeshBuildSettings.CreateDefault();
			if (boundsMin is { } min && boundsMax is { } max)
			{
				settings.UseBounds = true;
				settings.BoundsMin = min;
				settings.BoundsMax = max;
			}

			if (cellSize is { } cell)
			{
				settings.CellSize = cell;
				settings.CellHeight = MathF.Min(settings.CellHeight, cell);
			}

			if (agentRadius is { } radius)
			{
				settings.AgentRadius = radius;
			}

			var result = _navMeshBake.Bake(settings, cancellationToken);
			var saved = saveScene && _commandService.SaveScene();

			return new AutomationNavMeshBakeResult(
				result.AssetId.ToString("D"),
				result.AssetPath,
				result.Stats.TileCountX,
				result.Stats.TileCountZ,
				result.Stats.LayerCount,
				result.Stats.EmptyTiles,
				result.Stats.CompressedBytes / 1024.0f,
				(float)result.Stats.Duration.TotalSeconds,
				result.ColliderCount,
				result.TerrainCount,
				result.FoliageShapeCount,
				result.TriangleCount,
				ToNavArray(result.BoundsMin),
				ToNavArray(result.BoundsMax),
				saved,
				DescribeNavMesh());
		}, cancellationToken);

	/// <summary>Turns the navmesh debug view in the scene viewport on or off, and sets how far around the camera it draws.</summary>
	public Task<AutomationNavMeshState> SetNavMeshDebugDrawAsync(bool enabled, float radius, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			_navMeshGizmos.Enabled = enabled;
			if (radius > 0.0f)
			{
				_navMeshGizmos.Radius = radius;
			}

			return DescribeNavMesh();
		}, cancellationToken);

	/// <summary>The loaded navmesh of the Play-mode scene, or of the authoring scene outside Play mode.</summary>
	public Task<AutomationNavMeshState> GetNavMeshStateAsync(CancellationToken cancellationToken) =>
		Enqueue(DescribeNavMesh, cancellationToken);

	/// <summary>Finds a path on the navmesh of the Play-mode scene, or of the authoring scene outside Play mode.</summary>
	public Task<AutomationNavPathResult> FindNavPathAsync(Vector3 start, Vector3 end, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var path = new NavMeshPath();
			var status = _navigation.FindPath(GetNavigationWorld(), start, end, path);

			return new AutomationNavPathResult(
				status.ToString(),
				path.Length,
				path.Corners.Count,
				path.Corners.Select(ToNavArray).ToList());
		}, cancellationToken);

	/// <summary>
	/// Makes an entity of the Play-mode scene a navmesh agent, or a new one with a character controller, at a point.
	/// Calling again replaces the previous automation agent.
	/// </summary>
	public Task<AutomationNavAgentResult> PlaceNavAgentAsync(
		Vector3 position,
		Guid? entityId,
		bool withCharacterController,
		float speed,
		float angularSpeed,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (_playSession.RuntimeScene is not { } scene)
			{
				throw new InvalidOperationException("Agents walk in the Play-mode scene; enter Play mode first.");
			}

			var world = scene.World;
			Entity entity;
			if (entityId is { } id)
			{
				if (scene.TryGetEntity(id, out entity) == false)
				{
					throw new InvalidOperationException($"Entity '{id:D}' was not found in the Play-mode scene.");
				}
			}
			else
			{
				entity = world.CreateEntity(AutomationNavAgentName, Matrix4x4.CreateTranslation(position));
			}

			if (withCharacterController && world.HasComponent<CharacterController>(entity) == false)
			{
				var controller = CharacterController.CreateDefault();
				controller.Radius = 0.4f;
				controller.Height = 1.8f;
				controller.Center = new Vector3(0.0f, 0.9f, 0.0f);
				world.AddComponent(entity, controller);
				if (world.HasComponent<PhysicsObserver>(entity) == false)
				{
					world.AddComponent(entity, PhysicsObserver.CreateDefault());
				}
			}

			var agent = world.HasComponent<NavMeshAgent>(entity)
				? world.GetComponent<NavMeshAgent>(entity)
				: NavMeshAgent.CreateDefault();
			agent.Speed = speed;
			agent.AngularSpeed = angularSpeed;
			agent.Stop();
			if (world.HasComponent<NavMeshAgent>(entity))
			{
				world.GetComponent<NavMeshAgent>(entity) = agent;
			}
			else
			{
				world.AddComponent(entity, agent);
			}

			world.SetWorldPosition(entity, position);
			_navAgentWorld = world;
			_navAgent = entity;

			return DescribeNavAgent(scene, entity, []);
		}, cancellationToken);

	/// <summary>
	/// Sends the automation agent to a point, then waits in real time while Play mode runs it, until it arrives, fails or
	/// <paramref name="timeoutSeconds"/> pass, sampling where it is along the way.
	/// </summary>
	public async Task<AutomationNavAgentResult> MoveNavAgentAsync(
		Vector3 destination,
		float timeoutSeconds,
		float sampleInterval,
		CancellationToken cancellationToken)
	{
		await Enqueue(() =>
		{
			var (world, entity) = GetNavAgent();
			world.GetComponent<NavMeshAgent>(entity).SetDestination(destination);

			return true;
		}, cancellationToken).ConfigureAwait(false);

		var samples = new List<AutomationNavAgentSample>();
		var started = DateTime.UtcNow;
		var interval = TimeSpan.FromSeconds(Math.Clamp(sampleInterval, 0.05f, 5.0f));
		var timeout = TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 0.1f, 300.0f));
		while (true)
		{
			var done = await Enqueue(() =>
			{
				var (world, entity) = GetNavAgent();
				var agent = world.GetComponent<NavMeshAgent>(entity);
				world.TryGetCurrentWorldMatrix(entity, out var matrix);
				samples.Add(new AutomationNavAgentSample(
					(float)(DateTime.UtcNow - started).TotalSeconds,
					ToNavArray(matrix.Translation),
					agent.Status.ToString(),
					new Vector2(agent.Velocity.X, agent.Velocity.Z).Length(),
					agent.IsOnOffMeshLink));

				return agent.Status is NavMeshAgentStatus.Arrived or NavMeshAgentStatus.Failed or NavMeshAgentStatus.NotOnNavMesh;
			}, cancellationToken).ConfigureAwait(false);
			if (done || DateTime.UtcNow - started > timeout)
			{
				break;
			}

			await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
		}

		return await Enqueue(() =>
		{
			var (world, entity) = GetNavAgent();

			return DescribeNavAgent(_playSession.RuntimeScene!, entity, samples);
		}, cancellationToken).ConfigureAwait(false);
	}

	private (World World, Entity Entity) GetNavAgent()
	{
		if (_playSession.RuntimeScene is not { } scene ||
		    ReferenceEquals(_navAgentWorld, scene.World) == false ||
		    scene.World.IsAlive(_navAgent) == false ||
		    scene.World.HasComponent<NavMeshAgent>(_navAgent) == false)
		{
			throw new InvalidOperationException("Place an agent with place_nav_agent in the current Play-mode scene first.");
		}

		return (scene.World, _navAgent);
	}

	private AutomationNavAgentResult DescribeNavAgent(EditorScene scene, Entity entity, IReadOnlyList<AutomationNavAgentSample> samples)
	{
		var world = scene.World;
		var agent = world.GetComponent<NavMeshAgent>(entity);
		world.TryGetCurrentWorldMatrix(entity, out var matrix);
		var position = matrix.Translation;
		var offset = agent.Destination - position;

		return new AutomationNavAgentResult(
			scene.EntityIds.TryGetValue(entity, out var id) ? id.ToString("D") : null,
			world.HasComponent<NameComponent>(entity) ? world.GetComponent<NameComponent>(entity).Name : AutomationNavAgentName,
			ToNavArray(position),
			ToNavArray(agent.Destination),
			agent.Status.ToString(),
			agent.RemainingDistance,
			new Vector2(offset.X, offset.Z).Length(),
			world.HasComponent<CharacterController>(entity),
			samples);
	}

	private World GetNavigationWorld()
	{
		return _playSession.RuntimeScene?.World ?? _sceneWorkspace.CurrentScene.World;
	}

	private AutomationNavMeshState DescribeNavMesh()
	{
		var state = _navigation.GetState(GetNavigationWorld());

		return new AutomationNavMeshState(
			_playSession.RuntimeScene is null ? "authoring" : "play",
			state.IsLoaded,
			state.TileCount,
			state.PolygonCount,
			state.TileLayerCount,
			state.ObstacleCount,
			state.LinkCount,
			state.AgentCount,
			state.ObstaclesUpToDate,
			_navMeshGizmos.Enabled,
			_navMeshGizmos.LastLineCount);
	}

	private static float[] ToNavArray(Vector3 value)
	{
		return [value.X, value.Y, value.Z];
	}
}
