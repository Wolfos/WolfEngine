using System.Numerics;
using WolfEngine.Editor.UI;
using WolfEngine.ECS;

namespace WolfEngine.Editor.Tests;

[TestFixture]
internal sealed class TerrainToolTargetTests
{
	private World _world = null!;
	private Entity _other;
	private Entity _firstTerrain;
	private Entity _secondTerrain;

	[SetUp]
	public void SetUp()
	{
		_world = new World(WorldTag.Authoring);
		_other = CreateEntity("Other");
		_firstTerrain = CreateTerrain("First");
		_secondTerrain = CreateTerrain("Second");
	}

	[Test]
	public void TryResolve_WithNothingSelected_ReturnsTheFirstTerrain()
	{
		Assert.That(TerrainToolTarget.TryResolve(_world, [], out var terrain), Is.True);
		Assert.That(terrain, Is.EqualTo(_firstTerrain));
	}

	[Test]
	public void TryResolve_WithAnotherEntitySelected_ReturnsTheFirstTerrain()
	{
		Assert.That(TerrainToolTarget.TryResolve(_world, [_other], out var terrain), Is.True);
		Assert.That(terrain, Is.EqualTo(_firstTerrain));
	}

	[Test]
	public void TryResolve_WithATerrainSelected_ReturnsIt()
	{
		Assert.That(TerrainToolTarget.TryResolve(_world, [_other, _secondTerrain], out var terrain), Is.True);
		Assert.That(terrain, Is.EqualTo(_secondTerrain));
	}

	[Test]
	public void TryResolve_AfterTerrainsAreRemoved_KeepsTheFirstOfTheRest()
	{
		CreateTerrain("Third");
		_world.DestroyEntity(_firstTerrain);

		Assert.That(TerrainToolTarget.TryResolve(_world, [_firstTerrain], out var terrain), Is.True);
		Assert.That(terrain, Is.EqualTo(_secondTerrain));
	}

	[Test]
	public void TryResolve_WithoutTerrains_ReturnsFalse()
	{
		_world.DestroyEntity(_firstTerrain);
		_world.DestroyEntity(_secondTerrain);

		Assert.That(TerrainToolTarget.TryResolve(_world, [_other], out _), Is.False);
	}

	private Entity CreateTerrain(string name)
	{
		var entity = CreateEntity(name);
		_world.AddComponent(entity, new TerrainComponent());

		return entity;
	}

	private Entity CreateEntity(string name)
	{
		var entity = _world.CreateEntity(name);
		_world.AddTransform(entity, Matrix4x4.Identity);

		return entity;
	}
}
