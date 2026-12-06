using System.Numerics;
using NUnit.Framework;

namespace WolfEngine.ECS.Tests;

[TestFixture]
public class EnabledComponentTests
{
	[Test]
	public void RandomOperations_MatchANaiveModel()
	{
		for (var seed = 0; seed < 40; seed++)
		{
			RunRandomOperations(seed, 600);
		}
	}

	[Test]
	public void View_SkipsDisabledComponent()
	{
		var world = new World(WorldTag.All);
		var first = CreateWithA(world, 1);
		var second = CreateWithA(world, 2);
		var third = CreateWithA(world, 3);

		world.SetEnabled<TestComponentA>(second, false);

		Assert.That(ViewA(world), Is.EquivalentTo(new[] { first, third }));
		Assert.That(ViewAIncludingDisabled(world), Is.EquivalentTo(new[] { first, second, third }));
	}

	[Test]
	public void PairView_SkipsEntityWhoseOtherComponentIsDisabled()
	{
		var world = new World(WorldTag.All);
		var kept = world.CreateEntity();
		world.AddComponent(kept, new TestComponentA { Value = 1 });
		world.AddComponent(kept, new TestComponentB { Value = 1 });
		var skipped = world.CreateEntity();
		world.AddComponent(skipped, new TestComponentA { Value = 2 });
		world.AddComponent(skipped, new TestComponentB { Value = 2 });

		world.SetEnabled<TestComponentB>(skipped, false);

		var seen = new List<Entity>();
		foreach (var entry in world.View<TestComponentA, TestComponentB>())
		{
			seen.Add(entry.Entity);
		}

		var seenIncludingDisabled = new List<Entity>();
		foreach (var entry in world.ViewIncludingDisabled<TestComponentA, TestComponentB>())
		{
			seenIncludingDisabled.Add(entry.Entity);
		}

		Assert.That(seen, Is.EqualTo(new[] { kept }));
		Assert.That(seenIncludingDisabled, Is.EquivalentTo(new[] { kept, skipped }));
	}

	[Test]
	public void DisabledComponent_IsStillFoundByHasAndGet()
	{
		var world = new World(WorldTag.All);
		var entity = CreateWithA(world, 42);

		world.SetEnabled<TestComponentA>(entity, false);

		Assert.That(world.HasComponent<TestComponentA>(entity), Is.True);
		Assert.That(world.GetComponent<TestComponentA>(entity).Value, Is.EqualTo(42));
		Assert.That(world.IsEnabled<TestComponentA>(entity), Is.False);
		Assert.That(world.IsEffectivelyEnabled<TestComponentA>(entity), Is.False);

		var components = new List<IEntityComponent>();
		world.GetAllComponents(entity, components);
		Assert.That(components.OfType<TestComponentA>().Single().Value, Is.EqualTo(42));
	}

	[Test]
	public void DisablingEntity_DisablesItsComponentsAndRestoresEachOwnSetting()
	{
		var world = new World(WorldTag.All);
		var entity = world.CreateEntity();
		world.AddComponent(entity, new TestComponentA { Value = 1 });
		world.AddComponent(entity, new TestComponentB { Value = 2 });
		world.SetEnabled<TestComponentB>(entity, false);

		world.SetEnabled(entity, false);

		Assert.That(world.IsEffectivelyEnabled<TestComponentA>(entity), Is.False);
		Assert.That(world.IsEffectivelyEnabled<TestComponentB>(entity), Is.False);
		Assert.That(world.IsEnabled<TestComponentA>(entity), Is.True);
		Assert.That(world.IsEnabled<TestComponentB>(entity), Is.False);
		Assert.That(ViewA(world), Is.Empty);

		world.SetEnabled(entity, true);

		Assert.That(world.IsEffectivelyEnabled<TestComponentA>(entity), Is.True);
		Assert.That(world.IsEffectivelyEnabled<TestComponentB>(entity), Is.False);
		Assert.That(world.IsEnabled<TestComponentB>(entity), Is.False);
		Assert.That(world.GetComponent<TestComponentA>(entity).Value, Is.EqualTo(1));
		Assert.That(world.GetComponent<TestComponentB>(entity).Value, Is.EqualTo(2));
	}

	[Test]
	public void EnablingComponentOnDisabledEntity_KeepsItOutOfViewsUntilTheEntityIsEnabled()
	{
		var world = new World(WorldTag.All);
		var entity = CreateWithA(world, 1);
		world.SetEnabled<TestComponentA>(entity, false);
		world.SetEnabled(entity, false);

		world.SetEnabled<TestComponentA>(entity, true);

		Assert.That(world.IsEnabled<TestComponentA>(entity), Is.True);
		Assert.That(ViewA(world), Is.Empty);

		world.SetEnabled(entity, true);

		Assert.That(ViewA(world), Is.EqualTo(new[] { entity }));
	}

	[Test]
	public void AddingComponentToDisabledEntity_StartsItDisabled()
	{
		var world = new World(WorldTag.All);
		var entity = world.CreateEntity();
		world.SetEnabled(entity, false);

		world.AddComponent(entity, new TestComponentA { Value = 5 });

		Assert.That(world.IsEnabled<TestComponentA>(entity), Is.True);
		Assert.That(world.IsEffectivelyEnabled<TestComponentA>(entity), Is.False);
		Assert.That(ViewA(world), Is.Empty);

		world.SetEnabled(entity, true);

		Assert.That(ViewA(world), Is.EqualTo(new[] { entity }));
	}

	[Test]
	public void ReplacingDisabledComponent_KeepsItDisabled()
	{
		var world = new World(WorldTag.All);
		var entity = CreateWithA(world, 1);
		world.SetEnabled<TestComponentA>(entity, false);

		world.AddComponent(entity, new TestComponentA { Value = 2 });

		Assert.That(world.IsEnabled<TestComponentA>(entity), Is.False);
		Assert.That(world.GetComponent<TestComponentA>(entity).Value, Is.EqualTo(2));
	}

	[Test]
	public void RemovingAndAddingAgain_StartsEnabled()
	{
		var world = new World(WorldTag.All);
		var entity = CreateWithA(world, 1);
		world.SetEnabled<TestComponentA>(entity, false);

		world.RemoveComponent<TestComponentA>(entity);
		world.AddComponent(entity, new TestComponentA { Value = 2 });

		Assert.That(world.IsEnabled<TestComponentA>(entity), Is.True);
		Assert.That(ViewA(world), Is.EqualTo(new[] { entity }));
	}

	[Test]
	public void SetEnabledOnMissingComponent_Throws()
	{
		var world = new World(WorldTag.All);
		var entity = world.CreateEntity();

		Assert.Throws<InvalidOperationException>(() => world.SetEnabled<TestComponentA>(entity, false));
		Assert.Throws<InvalidOperationException>(() => world.SetComponentEnabled(entity, typeof(TestComponentA), false));
		Assert.That(world.IsEnabled<TestComponentA>(entity), Is.False);
	}

	[Test]
	public void ComponentEnabledByType_MatchesGenericApi()
	{
		var world = new World(WorldTag.All);
		var entity = CreateWithA(world, 1);

		world.SetComponentEnabled(entity, typeof(TestComponentA), false);

		Assert.That(world.IsEnabled<TestComponentA>(entity), Is.False);
		Assert.That(world.IsComponentEnabled(entity, typeof(TestComponentA)), Is.False);
		Assert.That(world.IsComponentEffectivelyEnabled(entity, typeof(TestComponentA)), Is.False);

		world.SetComponentEnabled(entity, typeof(TestComponentA), true);

		Assert.That(world.IsComponentEffectivelyEnabled(entity, typeof(TestComponentA)), Is.True);
	}

	[Test]
	public void DisablingCurrentEntityDuringIteration_VisitsEveryOtherEntityOnce()
	{
		var world = new World(WorldTag.All);
		var entities = new List<Entity>();
		for (var i = 0; i < 20; i++)
		{
			entities.Add(CreateWithA(world, i));
		}

		var visited = new List<Entity>();
		foreach (var entry in world.View<TestComponentA>())
		{
			Assert.That(world.IsEffectivelyEnabled<TestComponentA>(entry.Entity), Is.True);
			visited.Add(entry.Entity);
			if (entry.First.Value % 3 == 0)
			{
				world.SetEnabled(entry.Entity, false);
			}
		}

		Assert.That(visited, Is.EquivalentTo(entities));
		Assert.That(visited.Distinct().Count(), Is.EqualTo(entities.Count));
	}

	[Test]
	public void RemovingCurrentComponentDuringPairIteration_VisitsEveryOtherEntityOnce()
	{
		var world = new World(WorldTag.All);
		var entities = new List<Entity>();
		for (var i = 0; i < 20; i++)
		{
			var entity = CreateWithA(world, i);
			world.AddComponent(entity, new TestComponentB { Value = i });
			entities.Add(entity);
		}

		world.SetEnabled<TestComponentA>(entities[7], false);
		var visited = new List<Entity>();
		foreach (var entry in world.View<TestComponentA, TestComponentB>())
		{
			visited.Add(entry.Entity);
			Assert.That(entry.Second.Value, Is.EqualTo(entry.First.Value));
			if (entry.First.Value % 2 == 0)
			{
				world.RemoveComponent<TestComponentA>(entry.Entity);
			}
		}

		Assert.That(visited, Is.EquivalentTo(entities.Where(entity => entity != entities[7])));
	}

	[Test]
	public void EntryReadsFollowTheEntityAfterItsSlotMoves()
	{
		var world = new World(WorldTag.All);
		var first = CreateWithA(world, 1);
		CreateWithA(world, 2);
		CreateWithA(world, 3);

		foreach (var entry in world.View<TestComponentA>())
		{
			if (entry.Entity != first)
			{
				continue;
			}

			world.SetEnabled<TestComponentA>(first, false);

			Assert.That(entry.First.Value, Is.EqualTo(1));
		}
	}

	[Test]
	public void DisablingEntityWithTransform_RecordsARemovalAndEnablingMarksItDirty()
	{
		var world = new World(WorldTag.All);
		var entity = world.CreateEntity("Renderer", Matrix4x4.Identity);
		new TransformSystem().PreRender(0, world);
		world.PruneWorldTransformRemovals(0);
		world.RemoveComponent<DirtyWorldTransform>(entity);

		world.SetEnabled(entity, false);

		Assert.That(world.WorldTransformRemovals.ToArray().Select(removal => removal.Entity), Has.Member(entity));

		world.SetEnabled(entity, true);

		Assert.That(world.IsEffectivelyEnabled<DirtyWorldTransform>(entity), Is.True);
	}

	[Test]
	public void DisablingWorldTransform_RecordsARemoval()
	{
		var world = new World(WorldTag.All);
		var entity = world.CreateEntity("Renderer", Matrix4x4.Identity);

		world.SetEnabled<WorldTransform>(entity, false);

		Assert.That(world.WorldTransformRemovals.ToArray().Select(removal => removal.Entity), Has.Member(entity));
	}

	[Test]
	public void EnabledChildOfDisabledParent_FollowsTheParent()
	{
		var world = new World(WorldTag.All);
		var system = new TransformSystem();
		var parent = world.CreateEntity("Parent", Vector3.Zero, Quaternion.Identity, Vector3.One);
		var child = world.CreateEntity("Child", new Vector3(1, 0, 0), Quaternion.Identity, Vector3.One);
		world.SetParent(child, parent);
		system.PreRender(0, world);

		world.SetEnabled(parent, false);
		world.SetLocalPosition(parent, new Vector3(10, 0, 0));
		system.PreRender(0, world);

		Assert.That(world.IsEnabled(child), Is.True);
		Assert.That(world.GetComponent<WorldTransform>(child).Position, Is.EqualTo(new Vector3(11, 0, 0)));
		Assert.That(world.GetComponent<WorldTransform>(parent).Position, Is.EqualTo(new Vector3(10, 0, 0)));
	}

	[Test]
	public void DestroyingDisabledEntity_LeavesThePartitionConsistent()
	{
		var world = new World(WorldTag.All);
		var kept = CreateWithA(world, 1);
		var destroyed = CreateWithA(world, 2);
		var disabled = CreateWithA(world, 3);
		world.SetEnabled(destroyed, false);
		world.SetEnabled<TestComponentA>(disabled, false);

		world.DestroyEntity(destroyed);

		Assert.That(ViewA(world), Is.EqualTo(new[] { kept }));
		Assert.That(ViewAIncludingDisabled(world), Is.EquivalentTo(new[] { kept, disabled }));
		Assert.That(world.GetEnabledComponentCount<TestComponentA>(), Is.EqualTo(1));
		Assert.That(world.GetComponentCount<TestComponentA>(), Is.EqualTo(2));
	}

	private static void RunRandomOperations(int seed, int operationCount)
	{
		var random = new Random(seed);
		var world = new World(WorldTag.All);
		var model = new Dictionary<Entity, ModelEntity>();
		var nextValue = 1;

		for (var step = 0; step < operationCount; step++)
		{
			var operation = random.Next(9);
			var entities = model.Keys.ToList();
			var entity = entities.Count > 0 ? entities[random.Next(entities.Count)] : default;
			switch (operation)
			{
				case 0:
				{
					var created = world.CreateEntity();
					model[created] = new ModelEntity();
					break;
				}

				case 1:
				{
					if (entities.Count == 0) continue;

					world.AddComponent(entity, new TestComponentA { Value = nextValue });
					if (model[entity].A is null)
					{
						model[entity].A = new ModelComponent();
					}

					model[entity].A!.Value = nextValue;
					nextValue++;
					break;
				}

				case 2:
				{
					if (entities.Count == 0) continue;

					world.AddComponent(entity, new TestComponentB { Value = nextValue });
					if (model[entity].B is null)
					{
						model[entity].B = new ModelComponent();
					}

					model[entity].B!.Value = nextValue;
					nextValue++;
					break;
				}

				case 3:
				{
					if (entities.Count == 0) continue;

					world.RemoveComponent<TestComponentA>(entity);
					model[entity].A = null;
					break;
				}

				case 4:
				{
					if (entities.Count == 0 || model[entity].A is null) continue;

					var enabled = random.Next(2) == 0;
					world.SetEnabled<TestComponentA>(entity, enabled);
					model[entity].A!.Enabled = enabled;
					break;
				}

				case 5:
				{
					if (entities.Count == 0 || model[entity].B is null) continue;

					var enabled = random.Next(2) == 0;
					world.SetEnabled<TestComponentB>(entity, enabled);
					model[entity].B!.Enabled = enabled;
					break;
				}

				case 6:
				case 7:
				{
					if (entities.Count == 0) continue;

					var enabled = random.Next(2) == 0;
					world.SetEnabled(entity, enabled);
					model[entity].Enabled = enabled;
					break;
				}

				default:
				{
					if (entities.Count == 0 || random.Next(3) != 0) continue;

					world.DestroyEntity(entity);
					model.Remove(entity);
					break;
				}
			}

			AssertMatchesModel(world, model, seed, step);
		}
	}

	private static void AssertMatchesModel(World world, Dictionary<Entity, ModelEntity> model, int seed, int step)
	{
		var context = $"seed {seed}, step {step}";
		var expectedA = new HashSet<Entity>();
		var expectedAllA = new HashSet<Entity>();
		var expectedPair = new HashSet<Entity>();
		foreach (var (entity, state) in model)
		{
			Assert.That(world.IsEnabled(entity), Is.EqualTo(state.Enabled), context);
			Assert.That(world.HasComponent<TestComponentA>(entity), Is.EqualTo(state.A is not null), context);
			Assert.That(world.HasComponent<TestComponentB>(entity), Is.EqualTo(state.B is not null), context);
			if (state.A is { } a)
			{
				Assert.That(world.GetComponent<TestComponentA>(entity).Value, Is.EqualTo(a.Value), context);
				Assert.That(world.IsEnabled<TestComponentA>(entity), Is.EqualTo(a.Enabled), context);
				Assert.That(world.IsEffectivelyEnabled<TestComponentA>(entity), Is.EqualTo(a.Enabled && state.Enabled), context);
				expectedAllA.Add(entity);
				if (a.Enabled && state.Enabled)
				{
					expectedA.Add(entity);
				}
			}

			if (state.B is { } b)
			{
				Assert.That(world.GetComponent<TestComponentB>(entity).Value, Is.EqualTo(b.Value), context);
				Assert.That(world.IsEffectivelyEnabled<TestComponentB>(entity), Is.EqualTo(b.Enabled && state.Enabled), context);
			}

			if (state.A is { Enabled: true } &&
			    state.B is { Enabled: true } &&
			    state.Enabled)
			{
				expectedPair.Add(entity);
			}
		}

		var viewed = new List<Entity>();
		foreach (var entry in world.View<TestComponentA>())
		{
			viewed.Add(entry.Entity);
			Assert.That(entry.First.Value, Is.EqualTo(model[entry.Entity].A!.Value), context);
		}

		var viewedPair = new List<Entity>();
		foreach (var entry in world.View<TestComponentA, TestComponentB>())
		{
			viewedPair.Add(entry.Entity);
			Assert.That(entry.Second.Value, Is.EqualTo(model[entry.Entity].B!.Value), context);
		}

		Assert.That(viewed, Is.EquivalentTo(expectedA), context);
		Assert.That(viewed.Count, Is.EqualTo(viewed.Distinct().Count()), context);
		Assert.That(ViewAIncludingDisabled(world), Is.EquivalentTo(expectedAllA), context);
		Assert.That(viewedPair, Is.EquivalentTo(expectedPair), context);
		Assert.That(world.GetEnabledComponentCount<TestComponentA>(), Is.EqualTo(expectedA.Count), context);
		Assert.That(world.GetComponentCount<TestComponentA>(), Is.EqualTo(expectedAllA.Count), context);
	}

	private static Entity CreateWithA(World world, int value)
	{
		var entity = world.CreateEntity();
		world.AddComponent(entity, new TestComponentA { Value = value });
		return entity;
	}

	private static List<Entity> ViewA(World world)
	{
		var entities = new List<Entity>();
		foreach (var entry in world.View<TestComponentA>())
		{
			entities.Add(entry.Entity);
		}

		return entities;
	}

	private static List<Entity> ViewAIncludingDisabled(World world)
	{
		var entities = new List<Entity>();
		foreach (var entry in world.ViewIncludingDisabled<TestComponentA>())
		{
			entities.Add(entry.Entity);
		}

		return entities;
	}

	private sealed class ModelEntity
	{
		public bool Enabled = true;
		public ModelComponent? A;
		public ModelComponent? B;
	}

	private sealed class ModelComponent
	{
		public int Value;
		public bool Enabled = true;
	}
}
