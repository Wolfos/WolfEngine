using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using static WolfEngine.Physics.Tests.PhysicsTestScene;

namespace WolfEngine.Physics.Tests;

/// <summary>Terrain holes in the heightfield collider: exactly the hole cells are open, every other cell stays solid.</summary>
[TestFixture]
public sealed class TerrainHoleCollisionTests
{
	private const int Cells = 4;

	private World _world = null!;
	private RigidbodySystem _rigidbodies = null!;
	private CharacterControllerSystem _characters = null!;

	[SetUp]
	public void SetUp()
	{
		_world = new World(WorldTag.Game);
		_rigidbodies = new RigidbodySystem();
		_characters = new CharacterControllerSystem();
	}

	[TearDown]
	public void TearDown()
	{
		_rigidbodies.OnWorldRemoved(_world);
		_characters.Dispose();
		_rigidbodies.Dispose();
		AssetDatabase.ClearInstanceRegistry();
	}

	private static IEnumerable<TestCaseData> HolePatterns()
	{
		yield return new TestCaseData((object)new[] { (1, 1) }).SetName("Holes_OneInnerCell");
		yield return new TestCaseData((object)new[] { (0, 0), (3, 3), (3, 0) }).SetName("Holes_CornerCells");
		yield return new TestCaseData((object)new[] { (1, 1), (2, 1), (1, 2), (2, 2) }).SetName("Holes_ABlockWithAnInnerSample");
		yield return new TestCaseData((object)new[] { (0, 1), (1, 2), (2, 1), (3, 2) }).SetName("Holes_DiagonalNeighbours");
		yield return new TestCaseData((object)new[] { (1, 0), (0, 1), (2, 3) }).SetName("Holes_AntiDiagonalNeighbours");
	}

	[TestCaseSource(nameof(HolePatterns))]
	public void Raycasts_FallThroughHoleCellsAndHitEverySolidCellOnItsSurface((int X, int Z)[] holeCells)
	{
		using var registry = new PhysicsTestAssetRegistry();
		var terrain = CreateTerrain(_world, registry, [TerrainTileCoordinate.Origin], Plane);
		SetHoles(terrain, holeCells);
		_rigidbodies.PhysicsUpdate(FixedDeltaTime, _world);

		// Each cell is split along its diagonal from (x, z) to (x + 1, z + 1), so probe both of its triangles, also just
		// beside the diagonal, where a removed heightfield triangle meets the patch that stands in for it.
		var probes = new[]
		{
			new Vector2(0.25f, 0.75f),
			new Vector2(0.75f, 0.25f),
			new Vector2(0.48f, 0.52f),
			new Vector2(0.52f, 0.48f),
			new Vector2(0.1f, 0.9f),
			new Vector2(0.9f, 0.1f)
		};
		for (var z = 0; z < Cells; z++)
		{
			for (var x = 0; x < Cells; x++)
			{
				var isHole = holeCells.Contains((x, z));
				foreach (var probe in probes)
				{
					var worldX = -2.0f + x + probe.X;
					var worldZ = -2.0f + z + probe.Y;
					var hitSomething = _rigidbodies.TryRaycast(_world, new Vector3(worldX, 10.0f, worldZ), new Vector3(0.0f, -20.0f, 0.0f), out var hit);
					Assert.That(hitSomething, Is.EqualTo(isHole == false), $"Cell ({x}, {z}) at ({worldX}, {worldZ}).");
					if (hitSomething)
					{
						Assert.That(hit.Point.Y, Is.EqualTo(Plane(worldX, worldZ)).Within(0.01f), $"Cell ({x}, {z}) at ({worldX}, {worldZ}).");
						Assert.That(hit.Entity, Is.EqualTo(terrain));
					}
				}
			}
		}
	}

	[Test]
	public void Character_FallsThroughAHoleAndStandsBesideIt()
	{
		using var registry = new PhysicsTestAssetRegistry();
		var terrain = CreateTerrain(_world, registry, [TerrainTileCoordinate.Origin], (_, _) => 1.0f);
		SetHoles(terrain, [(1, 1), (2, 1), (1, 2), (2, 2)]);
		var falling = CreateCharacter(_world, new Vector3(0.0f, 1.5f, 0.0f), SmallCharacter());
		var standing = CreateCharacter(_world, new Vector3(-1.6f, 1.5f, 1.6f), SmallCharacter());

		var fallSpeed = 0.0f;
		for (var step = 0; step < 90; step++)
		{
			fallSpeed += -9.81f * FixedDeltaTime;
			var motion = new Vector3(0.0f, fallSpeed * FixedDeltaTime, 0.0f);
			_characters.Move(_world, falling, motion, FixedDeltaTime);
			_characters.Move(_world, standing, motion, FixedDeltaTime);
			_rigidbodies.PhysicsUpdate(FixedDeltaTime, _world);
			_characters.PhysicsUpdate(FixedDeltaTime, _world);
		}

		Assert.Multiple(() =>
		{
			Assert.That(GetWorldPosition(_world, falling).Y, Is.LessThan(0.0f), "The hole spans 2 m, so the character drops through it.");
			Assert.That(GetWorldPosition(_world, standing).Y, Is.EqualTo(1.0f).Within(0.05f));
			Assert.That(_world.GetComponent<CharacterController>(standing).IsGrounded, Is.True);
		});
	}

	private static float Plane(float x, float z)
	{
		return 1.0f + x * 0.1f + z * 0.05f;
	}

	private static CharacterController SmallCharacter()
	{
		var controller = CharacterController.CreateDefault();
		controller.Radius = 0.25f;
		controller.Height = 1.0f;
		controller.Center = new Vector3(0.0f, 0.5f, 0.0f);

		return controller;
	}

	private void SetHoles(Entity terrain, IReadOnlyCollection<(int X, int Z)> holeCells)
	{
		var asset = _world.GetComponent<TerrainComponent>(terrain).TerrainAsset.Asset!;
		var holes = new bool[Cells * Cells];
		foreach (var (x, z) in holeCells)
		{
			holes[z * Cells + x] = true;
		}

		asset.GetTile(TerrainTileCoordinate.Origin).SetHoles(holes);
	}
}
