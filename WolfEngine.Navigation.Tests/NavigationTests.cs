using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Physics;
using static WolfEngine.Navigation.Tests.NavigationTestScene;

namespace WolfEngine.Navigation.Tests;

[TestFixture]
public sealed class NavigationTests
{
	private const float FrameTime = 1.0f / 60.0f;

	private readonly INavigationService _navigation = new NavigationService();
	private NavigationTestAssetRegistry _registry = null!;
	private World _world = null!;

	[SetUp]
	public void SetUp()
	{
		_registry = new NavigationTestAssetRegistry();
		_world = new World(WorldTag.Game);
	}

	[TearDown]
	public void TearDown()
	{
		NavigationWorldRegistry.Remove(_world);
		_registry.Dispose();
	}

	[Test]
	public void Build_FloorMakesTilesOfWalkablePolygons()
	{
		CreateFloor(_world);

		var data = BakeInto(_world, _registry);
		var state = _navigation.GetState(_world);

		Assert.Multiple(() =>
		{
			Assert.That(data.Layers, Is.Not.Empty);
			Assert.That(data.TileCountX, Is.EqualTo((int)MathF.Ceiling(40.0f / (64 * 0.3f))));
			Assert.That(state.IsLoaded, Is.True);
			Assert.That(state.PolygonCount, Is.GreaterThan(0));
			Assert.That(state.BuildId, Is.EqualTo(data.BuildId));
		});
	}

	[Test]
	public void Build_WithNothingToBakeThrows()
	{
		Assert.Throws<InvalidOperationException>(() => NavMeshBuilder.Build(_world, NavMeshBuildSettings.CreateDefault()));
	}

	[Test]
	public void Build_LeavesOutDynamicBodiesAndBoundsTheBake()
	{
		CreateFloor(_world);
		var crate = CreateBox(_world, "Crate", new Vector3(5.0f, 1.0f, 5.0f), new Vector3(1.0f));
		var rigidbody = Rigidbody.CreateDefault();
		rigidbody.BodyType = RigidbodyBodyType.Dynamic;
		_world.AddComponent(crate, rigidbody);
		var settings = NavMeshBuildSettings.CreateDefault();
		settings.UseBounds = true;
		settings.BoundsMin = new Vector3(-5.0f, -2.0f, -5.0f);
		settings.BoundsMax = new Vector3(10.0f, 5.0f, 10.0f);

		var input = NavMeshBuildInput.Collect(_world, settings);
		var data = NavMeshBuilder.Build(input, null, CancellationToken.None, out var stats);

		Assert.Multiple(() =>
		{
			Assert.That(input.ColliderCount, Is.EqualTo(1), "Only the static floor is baked.");
			Assert.That(stats.TileCountX, Is.EqualTo((int)MathF.Ceiling(15.0f / (64 * 0.3f))));
			Assert.That(data.Origin.X, Is.EqualTo(-5.0f).Within(0.001f));
		});
	}

	[Test]
	public void TryGetNearest_SnapsAPointAboveTheFloorOntoIt()
	{
		CreateFloor(_world);
		BakeInto(_world, _registry);

		Assert.That(_navigation.TryGetNearest(_world, new Vector3(3.0f, 1.5f, -2.0f), 2.0f, out var hit), Is.True);
		Assert.Multiple(() =>
		{
			Assert.That(hit.Position.X, Is.EqualTo(3.0f).Within(0.01f));
			Assert.That(hit.Position.Z, Is.EqualTo(-2.0f).Within(0.01f));
			Assert.That(hit.Position.Y, Is.EqualTo(0.0f).Within(0.3f));
			Assert.That(_navigation.TryGetNearest(_world, new Vector3(100.0f, 0.0f, 100.0f), 2.0f, out _), Is.False);
		});
	}

	[Test]
	public void TryGetNearest_KeepsAgentRadiusFromTheFloorEdge()
	{
		CreateFloor(_world);
		BakeInto(_world, _registry);

		Assert.That(_navigation.TryGetNearest(_world, new Vector3(25.0f, 0.0f, 0.0f), 10.0f, out var hit), Is.True);
		Assert.That(hit.Position.X, Is.EqualTo(19.5f).Within(0.35f), "The edge is eroded by the agent's radius.");
	}

	[Test]
	public void FindPath_GoesAroundAWall()
	{
		CreateFloor(_world);
		CreateWall(_world, endZ: 10.0f);
		BakeInto(_world, _registry);
		var path = new NavMeshPath();

		var status = _navigation.FindPath(_world, new Vector3(-5.0f, 0.0f, 0.0f), new Vector3(5.0f, 0.0f, 0.0f), path);

		Assert.Multiple(() =>
		{
			Assert.That(status, Is.EqualTo(NavMeshPathStatus.Complete));
			Assert.That(path.Corners.Count, Is.GreaterThanOrEqualTo(4), "The path turns at both ends of the wall.");
			Assert.That(path.Corners.Max(corner => corner.Z), Is.GreaterThan(10.0f), "It goes past the wall's end.");
			Assert.That(path.Length, Is.GreaterThan(20.0f));
			Assert.That(path.Corners[^1].X, Is.EqualTo(5.0f).Within(0.01f));
		});

		for (var i = 1; i < path.Corners.Count; i++)
		{
			Assert.That(CrossesWall(path.Corners[i - 1], path.Corners[i], 10.0f), Is.False, $"Segment {i} goes through the wall.");
		}
	}

	[Test]
	public void FindPath_IsPartialWhenTheGoalIsWalledOff()
	{
		CreateFloor(_world);
		CreateWall(_world, endZ: 20.0f);
		BakeInto(_world, _registry);
		var path = new NavMeshPath();

		var status = _navigation.FindPath(_world, new Vector3(-5.0f, 0.0f, 0.0f), new Vector3(5.0f, 0.0f, 0.0f), path);

		Assert.That(status, Is.EqualTo(NavMeshPathStatus.Partial));
		Assert.That(path.Corners[^1].X, Is.LessThan(0.0f), "It ends on the start's side of the wall.");
	}

	[Test]
	public void OffMeshLink_JoinsTwoPlatforms()
	{
		CreateBox(_world, "West", new Vector3(-6.0f, -0.5f, 0.0f), new Vector3(5.0f, 0.5f, 5.0f));
		CreateBox(_world, "East", new Vector3(6.0f, -0.5f, 0.0f), new Vector3(5.0f, 0.5f, 5.0f));
		BakeInto(_world, _registry);
		var path = new NavMeshPath();

		Assert.That(
			_navigation.FindPath(_world, new Vector3(-8.0f, 0.0f, 0.0f), new Vector3(8.0f, 0.0f, 0.0f), path),
			Is.EqualTo(NavMeshPathStatus.Partial),
			"The gap between the platforms can't be walked.");

		var link = _world.CreateEntity("Jump", new Vector3(-2.0f, 0.0f, 0.0f), Quaternion.Identity, Vector3.One);
		var component = NavMeshOffMeshLink.CreateDefault();
		component.EndOffset = new Vector3(4.0f, 0.0f, 0.0f);
		_world.AddComponent(link, component);
		_navigation.Synchronize(_world);

		Assert.That(
			_navigation.FindPath(_world, new Vector3(-8.0f, 0.0f, 0.0f), new Vector3(8.0f, 0.0f, 0.0f), path),
			Is.EqualTo(NavMeshPathStatus.Complete));
		Assert.That(_navigation.GetState(_world).LinkCount, Is.EqualTo(1));

		_world.DestroyEntity(link);
		_navigation.Synchronize(_world);

		Assert.That(
			_navigation.FindPath(_world, new Vector3(-8.0f, 0.0f, 0.0f), new Vector3(8.0f, 0.0f, 0.0f), path),
			Is.EqualTo(NavMeshPathStatus.Partial),
			"Removing the link removes the shortcut.");
	}

	[Test]
	public void OffMeshLink_IsClosedWhileAnObstacleIsInItsWay()
	{
		CreateLinkedPlatforms();
		var door = _world.CreateEntity("Door", Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.4f), Vector3.One);
		var obstacle = NavMeshObstacle.CreateDefault();
		obstacle.Center = new Vector3(0.0f, 1.0f, 0.0f);
		obstacle.Size = new Vector3(0.2f, 2.0f, 1.5f);
		_world.AddComponent(door, obstacle);
		var path = new NavMeshPath();

		_navigation.Synchronize(_world);
		_navigation.FindPath(_world, new Vector3(-4.0f, 0.0f, 0.0f), new Vector3(4.0f, 0.0f, 0.0f), path);
		Assert.That(path.Status, Is.EqualTo(NavMeshPathStatus.Partial));

		_world.SetEnabled<NavMeshObstacle>(door, false);
		_navigation.Synchronize(_world);
		_navigation.FindPath(_world, new Vector3(-4.0f, 0.0f, 0.0f), new Vector3(4.0f, 0.0f, 0.0f), path);
		Assert.That(path.Status, Is.EqualTo(NavMeshPathStatus.Complete));
	}

	[Test]
	public void OffMeshLink_IsCrossedAtTheAgentsSpeedAndWaitsWhileThatIsZero()
	{
		CreateLinkedPlatforms();
		var system = new NavigationSystem(null);
		var npc = _world.CreateEntity("Npc", new Vector3(-4.0f, 0.0f, 0.0f), Quaternion.Identity, Vector3.One);
		var settings = NavMeshAgent.CreateDefault();
		settings.Speed = 2.0f;
		_world.AddComponent(npc, settings);
		_world.GetComponent<NavMeshAgent>(npc).SetDestination(new Vector3(4.0f, 0.0f, 0.0f));
		for (var frame = 0; frame < 60 * 10 && _world.GetComponent<NavMeshAgent>(npc).IsOnOffMeshLink == false; frame++)
		{
			system.Update(FrameTime, _world);
		}

		Assert.That(_world.GetComponent<NavMeshAgent>(npc).IsOnOffMeshLink, Is.True);

		var fastest = _world.GetComponent<NavMeshAgent>(npc).Velocity.Length();
		_world.GetComponent<NavMeshAgent>(npc).Speed = 0.0f;
		system.Update(FrameTime, _world);
		var waiting = GetWorldPosition(_world, npc);
		for (var frame = 0; frame < 60; frame++)
		{
			system.Update(FrameTime, _world);
		}

		Assert.That(Vector3.Distance(waiting, GetWorldPosition(_world, npc)), Is.LessThan(0.01f));

		_world.GetComponent<NavMeshAgent>(npc).Speed = 2.0f;
		for (var frame = 0; frame < 60 * 10 && _world.GetComponent<NavMeshAgent>(npc).Status != NavMeshAgentStatus.Arrived; frame++)
		{
			system.Update(FrameTime, _world);
			if (_world.GetComponent<NavMeshAgent>(npc).IsOnOffMeshLink)
			{
				fastest = MathF.Max(fastest, _world.GetComponent<NavMeshAgent>(npc).Velocity.Length());
			}
		}

		Assert.That(_world.GetComponent<NavMeshAgent>(npc).Status, Is.EqualTo(NavMeshAgentStatus.Arrived));
		Assert.That(fastest, Is.EqualTo(2.0f).Within(0.1f));
	}

	/// <summary>Two platforms with a gap of 2 metres at X = 0, and a link across it.</summary>
	private void CreateLinkedPlatforms()
	{
		CreateBox(_world, "West platform", new Vector3(-6.0f, -0.5f, 0.0f), new Vector3(5.0f, 0.5f, 5.0f));
		CreateBox(_world, "East platform", new Vector3(6.0f, -0.5f, 0.0f), new Vector3(5.0f, 0.5f, 5.0f));
		BakeInto(_world, _registry);
		var entity = _world.CreateEntity("Link", new Vector3(-2.0f, 0.0f, 0.0f), Quaternion.Identity, Vector3.One);
		var link = NavMeshOffMeshLink.CreateDefault();
		link.EndOffset = new Vector3(4.0f, 0.0f, 0.0f);
		_world.AddComponent(entity, link);
	}

	[Test]
	public void Obstacle_CutsTheNavmeshUntilItIsRemoved()
	{
		CreateFloor(_world);
		BakeInto(_world, _registry);
		var path = new NavMeshPath();
		var start = new Vector3(-6.0f, 0.0f, 0.0f);
		var end = new Vector3(6.0f, 0.0f, 0.0f);
		_navigation.FindPath(_world, start, end, path);
		Assert.That(path.Corners, Has.Count.EqualTo(2), "Straight across the open floor.");

		var door = _world.CreateEntity("Door", Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f), Vector3.One);
		var obstacle = NavMeshObstacle.CreateDefault();
		obstacle.Center = new Vector3(0.0f, 1.0f, 0.0f);
		obstacle.Size = new Vector3(1.0f, 2.0f, 8.0f);
		_world.AddComponent(door, obstacle);
		_navigation.Synchronize(_world);
		_navigation.FindPath(_world, start, end, path);

		Assert.Multiple(() =>
		{
			Assert.That(path.Corners.Count, Is.GreaterThan(2), "The path bends around the obstacle.");
			Assert.That(_navigation.TryGetNearest(_world, Vector3.Zero, 0.2f, out _), Is.False, "The obstacle's middle is cut out.");
			Assert.That(_navigation.GetState(_world).ObstacleCount, Is.EqualTo(1));
		});

		_world.RemoveComponent<NavMeshObstacle>(door);
		_navigation.Synchronize(_world);
		_navigation.FindPath(_world, start, end, path);

		Assert.That(path.Corners, Has.Count.EqualTo(2), "Straight again once the obstacle is gone.");
	}

	[Test]
	public void Obstacle_BoxTurnsWithItsEntity()
	{
		CreateFloor(_world);
		BakeInto(_world, _registry);
		var yaw = 30.0f * MathF.PI / 180.0f;
		var door = _world.CreateEntity("Door", Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw), Vector3.One);
		var obstacle = NavMeshObstacle.CreateDefault();
		obstacle.Center = new Vector3(0.0f, 1.0f, 0.0f);
		obstacle.Size = new Vector3(0.6f, 2.0f, 10.0f);
		_world.AddComponent(door, obstacle);
		_navigation.Synchronize(_world);

		// Points along the turned slab's long axis are cut out; the same distance along the unturned axis is not.
		var along = Vector3.Transform(new Vector3(0.0f, 0.0f, 4.0f), Quaternion.CreateFromAxisAngle(Vector3.UnitY, yaw));

		Assert.Multiple(() =>
		{
			Assert.That(_navigation.TryGetNearest(_world, along, 0.1f, out _), Is.False, "Cut along the turned slab.");
			Assert.That(_navigation.TryGetNearest(_world, new Vector3(0.0f, 0.0f, 4.0f), 0.1f, out _), Is.True, "Not cut along the unturned axis.");
		});
	}

	[Test]
	public void Build_TerrainHeightfieldFollowsTheGround()
	{
		CreateTerrain(_world, _registry, (x, z) => 2.0f + x * 0.1f);
		BakeInto(_world, _registry);

		Assert.That(_navigation.TryGetNearest(_world, new Vector3(5.0f, 10.0f, 3.0f), 2.0f, out var hit), Is.False, "Too far above.");
		Assert.That(_navigation.TryGetNearest(_world, new Vector3(5.0f, 3.0f, 3.0f), 2.0f, out hit), Is.True);
		Assert.That(hit.Position.Y, Is.EqualTo(2.5f).Within(0.3f));
	}

	[Test]
	public void Agent_WithoutControllerWalksAroundTheWallAndArrives()
	{
		CreateFloor(_world);
		CreateWall(_world, endZ: 6.0f);
		BakeInto(_world, _registry);
		var system = new NavigationSystem(null);
		var npc = _world.CreateEntity("Npc", new Vector3(-5.0f, 0.0f, 0.0f), Quaternion.Identity, Vector3.One);
		_world.AddComponent(npc, NavMeshAgent.CreateDefault());
		_world.GetComponent<NavMeshAgent>(npc).SetDestination(new Vector3(5.0f, 0.0f, 0.0f));

		var maxZ = float.MinValue;
		for (var frame = 0; frame < 60 * 20 && _world.GetComponent<NavMeshAgent>(npc).Status != NavMeshAgentStatus.Arrived; frame++)
		{
			system.Update(FrameTime, _world);
			var position = GetWorldPosition(_world, npc);
			maxZ = MathF.Max(maxZ, position.Z);
			Assert.That(MathF.Abs(position.X) < 0.5f + 0.4f && position.Z < 6.0f, Is.False, $"Frame {frame}: inside the wall at {position}.");
		}

		var agent = _world.GetComponent<NavMeshAgent>(npc);
		Assert.Multiple(() =>
		{
			Assert.That(agent.Status, Is.EqualTo(NavMeshAgentStatus.Arrived));
			Assert.That(Vector3.Distance(GetWorldPosition(_world, npc), new Vector3(5.0f, 0.0f, 0.0f)), Is.LessThan(0.5f));
			Assert.That(maxZ, Is.GreaterThan(6.0f), "It went round the end of the wall.");
		});
	}

	[Test]
	public void Agent_WithCharacterControllerArrivesOnTheGround()
	{
		CreateFloor(_world);
		CreateWall(_world, endZ: 6.0f);
		BakeInto(_world, _registry);
		using var rigidbodies = new RigidbodySystem();
		using var characters = new CharacterControllerSystem();
		var system = new NavigationSystem(characters);
		var npc = _world.CreateEntity("Npc", new Vector3(-5.0f, 0.2f, 0.0f), Quaternion.Identity, Vector3.One);
		var controller = CharacterController.CreateDefault();
		controller.Radius = 0.4f;
		_world.AddComponent(npc, controller);

		_world.AddComponent(npc, NavMeshAgent.CreateDefault());
		_world.GetComponent<NavMeshAgent>(npc).SetDestination(new Vector3(5.0f, 0.0f, 0.0f));

		try
		{
			// The agent starts facing +Z. The path rounds the wall's end at z = 6 and comes back down the far side, so it
			// has to turn more than 90 degrees to face -Z there.
			var turnedAround = false;
			for (var frame = 0; frame < 60 * 20 && _world.GetComponent<NavMeshAgent>(npc).Status != NavMeshAgentStatus.Arrived; frame++)
			{
				rigidbodies.PhysicsUpdate(FrameTime, _world);
				characters.PhysicsUpdate(FrameTime, _world);
				system.Update(FrameTime, _world);

				_world.TryGetCurrentWorldMatrix(npc, out var matrix);
				if (Vector3.TransformNormal(Vector3.UnitZ, matrix).Z < -0.5f)
				{
					turnedAround = true;
				}
			}

			var position = GetWorldPosition(_world, npc);
			Assert.Multiple(() =>
			{
				Assert.That(turnedAround, Is.True, "It turned to face the way it walked.");
				Assert.That(_world.GetComponent<NavMeshAgent>(npc).Status, Is.EqualTo(NavMeshAgentStatus.Arrived));
				Assert.That(new Vector2(position.X - 5.0f, position.Z).Length(), Is.LessThan(0.5f));
				Assert.That(position.Y, Is.EqualTo(0.0f).Within(0.1f), "It walked on the floor.");
				Assert.That(_world.GetComponent<CharacterController>(npc).IsGrounded, Is.True);
			});
		}
		finally
		{
			rigidbodies.OnWorldRemoved(_world);
		}
	}

	[Test]
	public void Agent_WithCharacterControllerStandsStillOnASlope()
	{
		var slope = CreateFloor(_world);
		_world.SetWorldRotation(slope, Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 8.0f * MathF.PI / 180.0f));
		BakeInto(_world, _registry);
		using var rigidbodies = new RigidbodySystem();
		using var characters = new CharacterControllerSystem();
		var system = new NavigationSystem(characters);
		var npc = _world.CreateEntity("Npc", new Vector3(0.0f, 0.3f, 0.0f), Quaternion.Identity, Vector3.One);
		_world.AddComponent(npc, CharacterController.CreateDefault());
		_world.AddComponent(npc, NavMeshAgent.CreateDefault());

		try
		{
			void Run(int frames)
			{
				for (var frame = 0; frame < frames; frame++)
				{
					rigidbodies.PhysicsUpdate(FrameTime, _world);
					characters.PhysicsUpdate(FrameTime, _world);
					system.Update(FrameTime, _world);
				}
			}

			Run(60);
			var landed = GetWorldPosition(_world, npc);
			Run(60 * 10);
			var later = GetWorldPosition(_world, npc);
			var stoodOnGround = _world.GetComponent<CharacterController>(npc).IsGrounded;

			_world.DestroyEntity(slope);
			Run(30);
			var fallen = GetWorldPosition(_world, npc);

			Assert.Multiple(() =>
			{
				Assert.That(stoodOnGround, Is.True);
				Assert.That(Vector3.Distance(landed, later), Is.LessThan(0.01f), "It didn't creep down the slope.");
				Assert.That(fallen.Y, Is.LessThan(later.Y - 0.5f), "It falls once the ground is gone.");
			});
		}
		finally
		{
			rigidbodies.OnWorldRemoved(_world);
		}
	}

	[Test]
	public void ShortAgent_ArrivesWhereTheNavmeshSpansADip()
	{
		const float steepness = 8.0f * MathF.PI / 180.0f;
		foreach (var side in new[] { -1.0f, 1.0f })
		{
			var rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, side * steepness);
			var middle = Vector3.Transform(new Vector3(side * 8.0f, -0.5f, 0.0f), rotation);
			var ramp = CreateBox(_world, "Ramp", middle, new Vector3(8.0f, 0.5f, 8.0f));
			_world.SetWorldRotation(ramp, rotation);
		}

		BakeInto(_world, _registry);
		using var rigidbodies = new RigidbodySystem();
		using var characters = new CharacterControllerSystem();
		var system = new NavigationSystem(characters);
		var hare = _world.CreateEntity("Hare", new Vector3(0.0f, 0.3f, -4.0f), Quaternion.Identity, Vector3.One);
		var agent = NavMeshAgent.CreateDefault();
		agent.Height = 0.3f;
		_world.AddComponent(hare, CharacterController.CreateDefault());
		_world.AddComponent(hare, agent);
		_world.GetComponent<NavMeshAgent>(hare).SetDestination(new Vector3(0.0f, 0.0f, 4.0f));

		try
		{
			for (var frame = 0; frame < 60 * 10; frame++)
			{
				rigidbodies.PhysicsUpdate(FrameTime, _world);
				characters.PhysicsUpdate(FrameTime, _world);
				system.Update(FrameTime, _world);
			}

			var position = GetWorldPosition(_world, hare);
			_navigation.TryGetNearest(_world, position, 2.0f, out var nearest);

			Assert.That(nearest.Position.Y - position.Y, Is.GreaterThan(agent.Height), "The navmesh floats above the dip.");
			Assert.That(_world.GetComponent<NavMeshAgent>(hare).Status, Is.EqualTo(NavMeshAgentStatus.Arrived));
		}
		finally
		{
			rigidbodies.OnWorldRemoved(_world);
		}
	}

	[Test]
	public void Agents_AvoidEachOtherHeadOn()
	{
		CreateFloor(_world);
		BakeInto(_world, _registry);
		var system = new NavigationSystem(null);
		var west = _world.CreateEntity("West", new Vector3(-6.0f, 0.0f, 0.0f), Quaternion.Identity, Vector3.One);
		var east = _world.CreateEntity("East", new Vector3(6.0f, 0.0f, 0.0f), Quaternion.Identity, Vector3.One);
		_world.AddComponent(west, NavMeshAgent.CreateDefault());
		_world.AddComponent(east, NavMeshAgent.CreateDefault());
		_world.GetComponent<NavMeshAgent>(west).SetDestination(new Vector3(6.0f, 0.0f, 0.0f));
		_world.GetComponent<NavMeshAgent>(east).SetDestination(new Vector3(-6.0f, 0.0f, 0.0f));

		var closest = float.MaxValue;
		for (var frame = 0; frame < 60 * 10; frame++)
		{
			system.Update(FrameTime, _world);
			closest = MathF.Min(closest, Vector3.Distance(GetWorldPosition(_world, west), GetWorldPosition(_world, east)));
		}

		Assert.Multiple(() =>
		{
			Assert.That(closest, Is.GreaterThan(0.8f), "Two agents of radius 0.5 kept apart.");
			Assert.That(_world.GetComponent<NavMeshAgent>(west).Status, Is.EqualTo(NavMeshAgentStatus.Arrived));
			Assert.That(_world.GetComponent<NavMeshAgent>(east).Status, Is.EqualTo(NavMeshAgentStatus.Arrived));
			Assert.That(_navigation.GetState(_world).AgentCount, Is.EqualTo(2));
		});
	}

	[Test]
	public void Agent_StopsWhenStopped()
	{
		CreateFloor(_world);
		BakeInto(_world, _registry);
		var system = new NavigationSystem(null);
		var npc = _world.CreateEntity("Npc", new Vector3(-6.0f, 0.0f, 0.0f), Quaternion.Identity, Vector3.One);
		_world.AddComponent(npc, NavMeshAgent.CreateDefault());
		_world.GetComponent<NavMeshAgent>(npc).SetDestination(new Vector3(6.0f, 0.0f, 0.0f));
		for (var frame = 0; frame < 30; frame++)
		{
			system.Update(FrameTime, _world);
		}

		_world.GetComponent<NavMeshAgent>(npc).Stop();
		for (var frame = 0; frame < 60; frame++)
		{
			system.Update(FrameTime, _world);
		}

		var stoppedAt = GetWorldPosition(_world, npc);
		system.Update(FrameTime, _world);

		Assert.Multiple(() =>
		{
			Assert.That(_world.GetComponent<NavMeshAgent>(npc).Status, Is.EqualTo(NavMeshAgentStatus.Idle));
			Assert.That(Vector3.Distance(GetWorldPosition(_world, npc), stoppedAt), Is.LessThan(0.01f));
			Assert.That(stoppedAt.X, Is.LessThan(2.0f));
		});
	}

	[Test]
	public void LargeNavmesh_BuildsOnlyTheTilesAQueryNeeds()
	{
		BakeLargeFloor();

		Assert.That(_navigation.GetState(_world).TileLayerCount, Is.GreaterThan(1024));
		Assert.That(_navigation.GetState(_world).TileCount, Is.Zero);

		Assert.That(_navigation.TryGetNearest(_world, new Vector3(50.0f, 0.5f, 50.0f), 1.0f, out _), Is.True);
		Assert.That(_navigation.GetState(_world).TileCount, Is.InRange(1, 4));
	}

	[Test]
	public void LargeNavmesh_PathGoesRoundAWallThroughTilesBuiltForIt()
	{
		// The way round leads further from the two ends than the tiles that are built at first.
		CreateBox(_world, "Wall", new Vector3(0.0f, 1.0f, 0.0f), new Vector3(0.5f, 1.0f, 30.0f));
		BakeLargeFloor();
		var path = new NavMeshPath();

		var status = _navigation.FindPath(_world, new Vector3(-4.0f, 0.0f, 0.0f), new Vector3(4.0f, 0.0f, 0.0f), path);

		Assert.That(status, Is.EqualTo(NavMeshPathStatus.Complete));
		Assert.That(path.Length, Is.GreaterThan(58.0f));
		Assert.That(_navigation.GetState(_world).TileCount, Is.LessThan(_navigation.GetState(_world).TileLayerCount));
	}

	[Test]
	public void LargeNavmesh_AgentWalksAcrossTilesBuiltOnItsWay()
	{
		BakeLargeFloor();
		var system = new NavigationSystem(null);
		var npc = _world.CreateEntity("Npc", new Vector3(-60.0f, 0.0f, 0.0f), Quaternion.Identity, Vector3.One);
		_world.AddComponent(npc, NavMeshAgent.CreateDefault());
		_world.GetComponent<NavMeshAgent>(npc).SetDestination(new Vector3(20.0f, 0.0f, 0.0f));

		for (var frame = 0; frame < 60 * 40 && _world.GetComponent<NavMeshAgent>(npc).Status != NavMeshAgentStatus.Arrived; frame++)
		{
			system.Update(FrameTime, _world);
		}

		Assert.That(_world.GetComponent<NavMeshAgent>(npc).Status, Is.EqualTo(NavMeshAgentStatus.Arrived));
		Assert.That(GetWorldPosition(_world, npc).X, Is.EqualTo(20.0f).Within(0.5f));
	}

	[Test]
	public void LargeNavmesh_ObstacleCutsTilesBuiltAfterwards()
	{
		BakeLargeFloor();
		var system = new NavigationSystem(null);
		var crate = _world.CreateEntity("Crate", new Vector3(30.0f, 0.0f, 30.0f), Quaternion.Identity, Vector3.One);
		var obstacle = NavMeshObstacle.CreateDefault();
		obstacle.Center = new Vector3(0.0f, 1.0f, 0.0f);
		obstacle.Size = new Vector3(4.0f, 2.0f, 4.0f);
		_world.AddComponent(crate, obstacle);
		system.Update(FrameTime, _world);

		_navigation.TryGetNearest(_world, new Vector3(30.0f, 0.0f, 30.0f), 5.0f, out var hit);

		Assert.That(hit.Distance, Is.GreaterThan(1.8f), "The crate's middle is off the navmesh.");
	}

	/// <summary>A floor of 200 by 200 metres in tiles of 4.8 metres, more than are built when a navmesh loads.</summary>
	private void BakeLargeFloor()
	{
		CreateBox(_world, "Large floor", new Vector3(0.0f, -0.5f, 0.0f), new Vector3(100.0f, 0.5f, 100.0f));
		var settings = NavMeshBuildSettings.CreateDefault();
		settings.TileSizeCells = 16;
		BakeInto(_world, _registry, settings);
	}

	[Test]
	public void Agent_ReportsWhenTheWorldHasNoNavmesh()
	{
		CreateFloor(_world);
		var system = new NavigationSystem(null);
		var npc = _world.CreateEntity("Npc", Vector3.Zero, Quaternion.Identity, Vector3.One);
		_world.AddComponent(npc, NavMeshAgent.CreateDefault());
		_world.GetComponent<NavMeshAgent>(npc).SetDestination(new Vector3(5.0f, 0.0f, 0.0f));

		system.Update(FrameTime, _world);

		Assert.That(_world.GetComponent<NavMeshAgent>(npc).Status, Is.EqualTo(NavMeshAgentStatus.NotOnNavMesh));
	}

	[Test]
	public void Rebake_ReloadsTheWorldsNavmesh()
	{
		CreateFloor(_world);
		var first = BakeInto(_world, _registry);
		Assert.That(_navigation.GetState(_world).BuildId, Is.EqualTo(first.BuildId));

		var second = NavMeshBuilder.Build(_world, NavMeshBuildSettings.CreateDefault());
		foreach (var entry in _world.View<NavMeshSurface>())
		{
			_registry.Register(entry.First.NavMesh.NodeId, second);
		}

		Assert.That(_navigation.GetState(_world).BuildId, Is.EqualTo(second.BuildId));
	}

	[Test]
	public void Debug_CollectsBoundaryLinesNearAPoint()
	{
		CreateFloor(_world);
		BakeInto(_world, _registry);
		var lines = new List<NavMeshDebugLine>();

		var count = NavMeshDebug.CollectLines(_world, Vector3.Zero, 100.0f, 100000, lines);

		Assert.That(count, Is.GreaterThan(0));
		Assert.That(lines.Any(line => line.Kind == NavMeshDebugLineKind.Boundary), Is.True);
	}

	private static bool CrossesWall(Vector3 a, Vector3 b, float wallEndZ)
	{
		if (MathF.Sign(a.X) == MathF.Sign(b.X) || MathF.Abs(a.X - b.X) < 1e-4f)
		{
			return false;
		}

		var t = -a.X / (b.X - a.X);
		var z = a.Z + (b.Z - a.Z) * t;

		return z < wallEndZ;
	}
}
