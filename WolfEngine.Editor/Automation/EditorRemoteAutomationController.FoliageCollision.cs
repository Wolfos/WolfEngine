using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Physics;

namespace WolfEngine.Editor.Automation;

/// <param name="PlayMode">Whether the capsule was swept through the Play-mode scene rather than the authoring scene.</param>
/// <param name="EntityId">The persistent id of the entity whose collider was hit, when it has one.</param>
/// <param name="Distance">How far the capsule travelled before it touched, in metres.</param>
internal sealed record PhysicsCapsuleCastResult(
	bool PlayMode,
	bool Hit,
	string? EntityId,
	string? EntityName,
	float[]? Point,
	float[]? Normal,
	float Distance);

/// <param name="Present">Whether the automation observer exists after the call.</param>
internal sealed record PhysicsObserverResult(
	bool Present,
	float[]? Position,
	float Radius);

/// <param name="ActiveCells">Foliage cells with bodies, as "terrain: tile (x, y) cell (x, z)".</param>
internal sealed record FoliageCollisionStateResult(
	bool PlayMode,
	int ObserverCount,
	int TerrainCount,
	int ActiveCellCount,
	int BodyCount,
	int ShapeCount,
	IReadOnlyList<string> ActiveCells);

/// <summary>Physics observers, capsule sweeps and the foliage bodies around observers, for validating foliage collision.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	private const string AutomationObserverName = "Automation Physics Observer";

	private World? _automationObserverWorld;
	private Entity _automationObserver;

	/// <summary>
	/// Places one physics observer in the Play-mode scene, the way the player or an NPC carries one, so placed foliage
	/// near it gets collision. Calling again moves it; a radius of zero removes it.
	/// </summary>
	public Task<PhysicsObserverResult> SetPhysicsObserverAsync(Vector3 position, float radius, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (_playSession.RuntimeScene is not { } scene)
			{
				throw new InvalidOperationException("Physics observers act on the Play-mode scene; enter Play mode first.");
			}

			var world = scene.World;
			var hasObserver = ReferenceEquals(_automationObserverWorld, world) && world.IsAlive(_automationObserver);
			if (radius <= 0.0f)
			{
				if (hasObserver)
				{
					world.DestroyEntity(_automationObserver);
				}

				_automationObserverWorld = null;
				_automationObserver = default;

				return new PhysicsObserverResult(false, null, 0.0f);
			}

			if (hasObserver == false)
			{
				_automationObserver = world.CreateEntity(AutomationObserverName, Matrix4x4.CreateTranslation(position));
				world.AddComponent(_automationObserver, PhysicsObserver.CreateDefault());
				_automationObserverWorld = world;
			}

			world.SetLocalPosition(_automationObserver, position);
			world.GetComponent<PhysicsObserver>(_automationObserver).Radius = radius;

			return new PhysicsObserverResult(true, [position.X, position.Y, position.Z], radius);
		}, cancellationToken);

	/// <summary>
	/// Sweeps an upright capsule through the colliders of the Play-mode scene, or the authoring scene outside Play mode,
	/// the way a character controller tests a move.
	/// </summary>
	public Task<PhysicsCapsuleCastResult> CastCapsuleAsync(
		Vector3 origin,
		Vector3 direction,
		float maxDistance,
		float radius,
		float halfHeight,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var playMode = _playSession.RuntimeScene is not null;
			var scene = _playSession.RuntimeScene ?? _sceneWorkspace.CurrentScene;
			if (direction.LengthSquared() <= 0.0f || maxDistance <= 0.0f || radius <= 0.0f || halfHeight < 0.0f)
			{
				throw new InvalidOperationException("The sweep needs a direction, a positive distance and a positive radius.");
			}

			var capsule = new CapsuleCollider { Radius = radius, HalfHeight = halfHeight };
			var displacement = Vector3.Normalize(direction) * maxDistance;
			if (_rigidbodySystem.TryCastCapsule(scene.World, origin, Quaternion.Identity, capsule, displacement, out var hit) == false)
			{
				return new PhysicsCapsuleCastResult(playMode, false, null, null, null, null, 0.0f);
			}

			var entityId = scene.EntityIds.TryGetValue(hit.Entity, out var id) ? id.ToString("D") : null;
			var name = scene.World.HasComponent<NameComponent>(hit.Entity)
				? scene.World.GetComponent<NameComponent>(hit.Entity).Name
				: null;

			return new PhysicsCapsuleCastResult(
				playMode,
				true,
				entityId,
				name,
				[hit.Point.X, hit.Point.Y, hit.Point.Z],
				[hit.Normal.X, hit.Normal.Y, hit.Normal.Z],
				hit.Fraction * maxDistance);
		}, cancellationToken);

	/// <summary>The Play-mode scene's physics observers and foliage bodies as of its last physics step.</summary>
	public Task<FoliageCollisionStateResult> GetFoliageCollisionStateAsync(CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var playMode = _playSession.RuntimeScene is not null;
			var scene = _playSession.RuntimeScene ?? _sceneWorkspace.CurrentScene;
			var stats = FoliageCollision.GetStats(scene.World);
			var cells = new List<string>();
			foreach (var (terrain, cell) in FoliageCollision.GetActiveCells(scene.World))
			{
				var terrainName = scene.World.HasComponent<NameComponent>(terrain)
					? scene.World.GetComponent<NameComponent>(terrain).Name
					: terrain.ToString();
				cells.Add($"{terrainName}: {cell}");
			}

			cells.Sort(StringComparer.Ordinal);

			return new FoliageCollisionStateResult(
				playMode,
				stats.ObserverCount,
				stats.TerrainCount,
				stats.ActiveCellCount,
				stats.BodyCount,
				stats.ShapeCount,
				cells);
		}, cancellationToken);
}
