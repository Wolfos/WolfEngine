using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Physics.Tests;

public static class ConflictingTestLayers
{
	public static readonly PhysicsLayer Usable = new(6, "Usable");
}

public static class TestLayers
{
	public static readonly PhysicsLayer Interactable = new(6, "Interactable");
	public static readonly PhysicsLayer Player = new(9, "Player");
	public static readonly PhysicsLayer Npc = new(8, "NPC");
}

public sealed class PhysicsLayerTests
{
	[Test]
	public void LayersCombineIntoMasks()
	{
		var mask = TestLayers.Player | TestLayers.Npc;

		Assert.That(mask.Value, Is.EqualTo((1u << 9) | (1u << 8)));
		Assert.That(mask.Contains(TestLayers.Npc), Is.True);
		Assert.That(mask.Contains(TestLayers.Interactable), Is.False);
		Assert.That(PhysicsLayerMask.Everything.Except(TestLayers.Player).Contains(TestLayers.Player), Is.False);
		Assert.That(PhysicsLayerMask.Everything.Except(TestLayers.Player).Count, Is.EqualTo(31));
	}

	[Test]
	public void CatalogNamesTheDeclaredLayersAndReportsConflicts()
	{
		var catalog = PhysicsLayerCatalog.Discover([typeof(TestLayers).Assembly]);

		Assert.That(catalog.GetName(0), Is.EqualTo("Default"));
		Assert.That(catalog.GetName(9), Is.EqualTo("Player"));
		Assert.That(catalog.GetName(3), Is.Null);
		Assert.That(catalog.GetDisplayName(3), Is.EqualTo("Layer 3"));
		Assert.That(catalog.GetName(6), Is.EqualTo("Usable"), "the type that sorts first wins");
		Assert.That(catalog.Conflicts, Has.Count.EqualTo(1));
		Assert.That(catalog.Conflicts[0], Does.Contain("'Usable'").And.Contain("'Interactable'"));
	}

	[Test]
	public void CatalogDescribesMasksByName()
	{
		var catalog = PhysicsLayerCatalog.Discover([typeof(TestLayers).Assembly]);

		Assert.That(catalog.Describe(uint.MaxValue), Is.EqualTo("Everything"));
		Assert.That(catalog.Describe(0), Is.EqualTo("Nothing"));
		Assert.That(catalog.Describe((TestLayers.Npc | TestLayers.Player).Value | (1u << 3)), Is.EqualTo("Layer 3, NPC, Player"));
	}

	[Test]
	public void QueryMaskSkipsAColliderOnAnExcludedLayer()
	{
		var world = new World(WorldTag.Game);
		var player = world.CreateEntity("Player", Matrix4x4.Identity);
		world.AddComponent(player, SphereCollider.CreateDefault());
		world.AddComponent(player, CollisionFilter.On(TestLayers.Player, PhysicsLayerMask.Everything));
		var door = world.CreateEntity("Door", Matrix4x4.CreateTranslation(0, 0, 5));
		world.AddComponent(door, SphereCollider.CreateDefault());
		world.AddComponent(door, CollisionFilter.On(TestLayers.Interactable, PhysicsLayerMask.Everything));
		using var system = new RigidbodySystem();
		system.PhysicsUpdate(1.0f / 60.0f, world);

		var ray = new global::WolfEngine.Mathematics.Ray(new Vector3(0, 0, -5), Vector3.UnitZ);
		var hitAny = system.TryRaycast(world, ray, 20, out var anyHit);
		var hitDoor = system.TryRaycast(world, ray, 20, out var doorHit, PhysicsLayerMask.Everything.Except(TestLayers.Player));

		Assert.That(hitAny, Is.True);
		Assert.That(anyHit.Entity, Is.EqualTo(player));
		Assert.That(hitDoor, Is.True);
		Assert.That(doorHit.Entity, Is.EqualTo(door));
	}
}
