using System.Numerics;
using WolfEngine.ECS;
using WolfEngine.Gameplay;
using WolfEngine.Serialization;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class CellStreamerTests
{
	private const float CellSize = 100.0f;

	[Test]
	public void FirstUpdate_LoadsTheBlockAroundTheSourceAndNothingElse()
	{
		var test = new Fixture(-3, 3);

		test.Update(At(0, 0));

		Assert.That(test.LoadedCells(), Is.EquivalentTo(Block(0, 0, 1)));
		Assert.That(test.AliveNames().Count, Is.EqualTo(9 * 3));
		Assert.That(test.Listener.Loaded, Has.Count.EqualTo(9));
	}

	[TestCase(-0.5f, -1)]
	[TestCase(0.5f, 0)]
	[TestCase(99.5f, 0)]
	[TestCase(100.5f, 1)]
	public void CellsAreCentredOnTheCellThatHoldsTheSource(float x, int expected)
	{
		var test = new Fixture(-3, 3, radius: 0);

		test.Update(new Vector3(x, 0.0f, 50.0f));

		Assert.That(test.LoadedCells(), Is.EquivalentTo(new[] { (expected, 0) }));
	}

	[Test]
	public void MovingOneCell_KeepsTheRowBehindUntilItIsTwoAway()
	{
		var test = new Fixture(-3, 4);
		test.Update(At(0, 0));

		test.Settle(At(1, 0));
		Assert.That(test.LoadedCells(), Does.Contain((-1, 0)), "One further out than it loads, so it stays.");
		Assert.That(test.LoadedCells(), Does.Contain((2, 0)));

		test.Settle(At(2, 0));
		Assert.That(test.LoadedCells(), Does.Not.Contain((-1, 0)));
		Assert.That(test.LoadedCells(), Does.Contain((0, 0)));
		Assert.That(test.AliveNames().Any(name => name.StartsWith("-1,0")), Is.False);
	}

	[Test]
	public void ACellsAssets_AreHeldWhileItIsLoaded()
	{
		var test = new Fixture(-3, 8);
		test.Update(At(0, 0));
		Assert.That(test.Source.HeldAssetCount, Is.EqualTo(9));

		test.Settle(At(6, 0));
		Assert.That(test.Source.HeldAssetCount, Is.EqualTo(9));

		test.Streamer.Cancel();
		Assert.That(test.Source.HeldAssetCount, Is.Zero, "The world is gone.");
	}

	[Test]
	public void AReadThatIsAbandoned_LetsItsAssetsGo()
	{
		var test = new Fixture(-3, 8, radius: 0);
		test.Update(At(0, 0));
		test.Source.BlockReads();
		test.Update(At(5, 0));
		Assert.That(test.Stage(5, 0), Is.EqualTo(CellStreamingStage.Reading));

		test.Update(At(0, 0));
		test.Source.AllowReads();
		test.Settle(At(0, 0));

		Assert.That(() => test.Source.HeldAssetCount, Is.EqualTo(1).After(2000, 5));
		Assert.That(test.LoadedCells(), Is.EquivalentTo(new[] { (0, 0) }));
	}

	[Test]
	public void LoadingWithinBudget_SpreadsOverFramesAndEntitiesStayDisabledUntilTheWholeCellExists()
	{
		var test = new Fixture(-1, 8, radius: 0, extraChildren: 50);
		test.Update(At(0, 0));
		test.Streamer.Budget = TimeSpan.Zero;
		var sawPartialCell = false;
		for (var frame = 0; frame < 5000 && test.LoadedCells().Contains((5, 0)) == false; frame++)
		{
			test.Update(At(5, 0));
			var stage = test.Stage(5, 0);
			if (stage is CellStreamingStage.Creating or CellStreamingStage.Populating)
			{
				sawPartialCell = true;
				Assert.That(test.EnabledNames().Any(name => name.StartsWith("5,0")), Is.False);
			}

			Thread.Yield();
		}

		Assert.That(sawPartialCell, Is.True);
		Assert.That(test.LoadedCells(), Does.Contain((5, 0)));
		Assert.That(test.EnabledNames().Count(name => name.StartsWith("5,0")), Is.EqualTo(52));
	}

	[Test]
	public void LoadedEntities_HaveParentsReferencesAndTheirSavedEnabledState()
	{
		var test = new Fixture(0, 0);
		test.Update(At(0, 0));

		var root = test.Find("0,0 root");
		var child = test.Find("0,0 child");
		var off = test.Find("0,0 off");
		Assert.That(test.World.GetComponent<Parent>(child).Value, Is.EqualTo(root));
		Assert.That(test.World.GetComponent<TestLink>(child).Target, Is.EqualTo(root));
		Assert.That(test.World.GetComponent<TestLink>(root).Target, Is.EqualTo(test.Source.Global));
		Assert.That(test.World.IsEnabled(root), Is.True);
		Assert.That(test.World.IsEnabled(off), Is.False);
	}

	[Test]
	public void Unloading_TellsListenersFirstAndDestroysOnlyTheCellsOwnEntities()
	{
		var test = new Fixture(0, 5, radius: 0);
		test.Update(At(0, 0));
		var spawned = test.World.CreateEntity("spawned");
		var aliveAtUnload = 0;
		test.Listener.Unloading = cell => aliveAtUnload = cell.Entities.Count(entity => test.World.IsAlive(entity.Entity));

		test.Settle(At(3, 0));

		Assert.That(aliveAtUnload, Is.EqualTo(3));
		Assert.That(test.World.IsAlive(spawned), Is.True);
		Assert.That(test.World.IsAlive(test.Source.Global), Is.True);
		Assert.That(test.AliveNames().Any(name => name.StartsWith("0,0")), Is.False);
		Assert.That(test.Source.Recorded.Count, Is.EqualTo(3), "The source forgets destroyed entities.");
	}

	[Test]
	public void ComingBack_LoadsTheCellAsAuthored()
	{
		var test = new Fixture(0, 5, radius: 0);
		test.Update(At(0, 0));
		test.World.DestroyEntity(test.Find("0,0 child"));

		test.Settle(At(3, 0));
		test.Settle(At(0, 0));

		Assert.That(test.World.IsAlive(test.Find("0,0 child")), Is.True);
	}

	[Test]
	public void LeavingWhileACellLoads_TakesItOutWithoutTellingListeners()
	{
		var test = new Fixture(0, 9, radius: 0, extraChildren: 20);
		test.Update(At(0, 0));
		test.Streamer.Budget = TimeSpan.Zero;
		for (var frame = 0; frame < 5000 && test.Stage(4, 0) != CellStreamingStage.Populating; frame++)
		{
			test.Update(At(4, 0));
			Thread.Yield();
		}

		test.Listener.Unloaded.Clear();
		test.Streamer.Budget = TimeSpan.FromSeconds(1);
		test.Settle(At(9, 0));

		Assert.That(test.Stage(4, 0), Is.EqualTo(CellStreamingStage.Unloaded));
		Assert.That(test.AliveNames().Any(name => name.StartsWith("4,0")), Is.False);
		Assert.That(test.Listener.Unloaded, Does.Not.Contain((4, 0)));
	}

	[Test]
	public void Request_LoadsAndKeepsCellsUntilDisposed()
	{
		var test = new Fixture(0, 9, radius: 0);
		test.Update(At(0, 0));
		var request = test.Streamer.Request(At(6, 0), immediate: false);
		Assert.That(request.IsLoaded, Is.False);

		test.Settle(At(0, 0));
		Assert.That(request.IsLoaded, Is.True);
		Assert.That(request.Loaded.IsCompletedSuccessfully, Is.True);
		Assert.That(test.LoadedCells(), Is.EquivalentTo(new[] { (0, 0), (6, 0) }));

		request.Dispose();
		test.Settle(At(0, 0));
		Assert.That(test.LoadedCells(), Is.EquivalentTo(new[] { (0, 0) }));
	}

	[Test]
	public void ImmediateRequest_IsLoadedAfterOneUpdateWhateverTheBudget()
	{
		var test = new Fixture(0, 9, radius: 0, extraChildren: 100);
		test.Update(At(0, 0));
		test.Streamer.Budget = TimeSpan.Zero;
		using var request = test.Streamer.Request(At(6, 0), immediate: true);

		test.Update(At(0, 0));

		Assert.That(request.IsLoaded, Is.True);
	}

	[Test]
	public void DisposingARequestThatIsStillLoading_CancelsIt()
	{
		var test = new Fixture(0, 9, radius: 0);
		test.Update(At(0, 0));
		var request = test.Streamer.Request(At(6, 0), immediate: false);

		request.Dispose();

		Assert.That(request.Loaded.IsCanceled, Is.True);
	}

	[Test]
	public void ACellThatCannotBeRead_IsReportedOnceAndDoesNotBlockTheRest()
	{
		var test = new Fixture(-1, 1);
		test.Source.Broken = (1, 0);

		test.Update(At(0, 0));
		test.Update(At(0, 0));

		Assert.That(test.Listener.Failed, Is.EqualTo(new[] { (1, 0) }));
		Assert.That(test.LoadedCells(), Has.Count.EqualTo(8));
		Assert.That(test.Streamer.IsLoaded(At(0, 0)), Is.True, "Nobody should wait for a cell that never comes.");
	}

	[Test]
	public void ReleasedEntities_OutliveTheirCellWhereTheyWere()
	{
		var test = new Fixture(0, 5, radius: 0);
		test.Update(At(0, 0));
		var child = test.Find("0,0 child");
		test.World.SetLocalPosition(test.Find("0,0 root"), new Vector3(10.0f, 0.0f, 0.0f));

		Assert.That(test.Streamer.Release(child), Is.True);
		test.Settle(At(3, 0));

		Assert.That(test.World.IsAlive(child), Is.True);
		Assert.That(test.World.HasComponent<Parent>(child), Is.False);
		Assert.That(test.World.GetComponent<LocalTransform>(child).LocalPosition, Is.EqualTo(new Vector3(11.0f, 0.0f, 0.0f)));
		Assert.That(test.Streamer.Release(child), Is.False);
	}

	[Test]
	public void Targets_AreRegisteredWhileTheirCellIsLoaded()
	{
		var test = new Fixture(0, 5, radius: 0);
		test.Update(At(0, 0));
		var id = Fixture.EntityId(0, 0, 1);
		Assert.That(test.World.SceneTargets.TryGet(id, out var target), Is.True);
		Assert.That(target, Is.EqualTo(test.Find("0,0 child")));

		test.Settle(At(3, 0));

		Assert.That(test.World.SceneTargets.TryGet(id, out _), Is.False);
	}

	[Test]
	public void Order_PutsParentsFirstAndKeepsObjectsWhole()
	{
		// 0 is the root; 3 and its child 1 are one object, 2 another.
		var content = new ListContent(
		[
			new Saved(Id(0), null, "root"),
			new Saved(Id(1), Id(3), "grandchild"),
			new Saved(Id(2), Id(0), "second"),
			new Saved(Id(3), Id(0), "first")
		]);

		var order = CellEntityOrder.Build(content);

		Assert.That(order.Indices, Is.EqualTo(new[] { 0, 2, 3, 1 }));
		Assert.That(order.EndsObject, Is.EqualTo(new[] { true, true, false, true }));
	}

	[Test]
	public void Service_StreamsAroundSourcesAndTellsSystems()
	{
		var manager = new WorldManager();
		var service = new CellStreamingService(manager);
		var listener = new ListenerSystem();
		manager.AddSystem(new CellStreamingSystem(service));
		manager.AddSystem(listener);
		var world = manager.CreateWorld(WorldTag.Game);
		var source = new ListSource(world, 0);
		var streamer = new CellStreamer(world, Guid.NewGuid(), Fixture.Cells(0, 5), CellSize, 0, source);
		service.Attach(world, streamer);
		var player = world.CreateEntity("player", At(2, 0), Quaternion.Identity, Vector3.One);
		world.AddComponent<CellStreamingSource>(player);

		manager.Update(0.016f, WorldTag.Game);

		Assert.That(listener.Loaded, Is.EqualTo(new[] { (2, 0) }));
		Assert.That(service.IsStreaming(world), Is.True);
		Assert.That(service.IsLoaded(world, At(2, 0)), Is.True);
		Assert.That(service.IsLoaded(world, At(4, 0)), Is.False);

		var request = service.Request(world, At(5, 0));
		manager.RemoveWorld(world);
		Assert.That(request.Loaded.IsCanceled, Is.True);
		Assert.That(service.IsStreaming(world), Is.False);
	}

	[Test]
	public void Service_ReportsAWorldThatDoesNotStreamAsLoaded()
	{
		var service = new CellStreamingService(new WorldManager());
		var world = new World(WorldTag.Game);

		using var request = service.Request(world, Vector3.Zero);

		Assert.That(request.IsLoaded, Is.True);
		Assert.That(service.IsLoaded(world, Vector3.Zero), Is.True);
	}

	private static Vector3 At(int x, int y)
	{
		return new Vector3((x + 0.5f) * CellSize, 0.0f, (y + 0.5f) * CellSize);
	}

	private static List<(int, int)> Block(int x, int y, int radius)
	{
		var cells = new List<(int, int)>();
		for (var dx = -radius; dx <= radius; dx++)
		{
			for (var dy = -radius; dy <= radius; dy++)
			{
				cells.Add((x + dx, y + dy));
			}
		}

		return cells;
	}

	private static Guid Id(int value)
	{
		return new Guid(value + 1, 0, 0, new byte[8]);
	}

	private struct TestLink : IEntityComponent
	{
		public Entity Target;
	}

	private sealed record Saved(
		Guid Id,
		Guid? Parent,
		string Name,
		bool Enabled = true,
		Guid? Link = null,
		bool IsTarget = false,
		Vector3 Position = default);

	private sealed class ListContent(List<Saved> entities) : CellContent
	{
		public override int EntityCount => entities.Count;

		public override Guid GetEntityId(int index) => entities[index].Id;

		public override Guid? GetParentId(int index) => entities[index].Parent;

		public override bool IsEnabled(int index) => entities[index].Enabled;

		public override void Initialize(World world, int index, Entity entity)
		{
			world.AddComponent(entity, new NameComponent { Name = entities[index].Name });
			world.AddTransform(entity, Matrix4x4.CreateTranslation(entities[index].Position));
		}

		public override void AddComponents(World world, int index, Entity entity, IEntityReferenceDecoder references)
		{
			if (entities[index].Link is { } link)
			{
				world.AddComponent(entity, new TestLink { Target = references.Decode(link) });
			}

			if (entities[index].IsTarget)
			{
				world.AddComponent<SceneEntityTarget>(entity);
			}
		}
	}

	private sealed class ListSource : ICellSource
	{
		private static readonly Guid GlobalId = Guid.NewGuid();
		private readonly int _extraChildren;
		private readonly ManualResetEventSlim _readGate = new(true);
		private int _heldAssets;

		public ListSource(World world, int extraChildren)
		{
			_extraChildren = extraChildren;
			Global = world.CreateEntity("global");
		}

		public Entity Global { get; }

		/// <summary>How many cells' assets are loaded.</summary>
		public int HeldAssetCount => Volatile.Read(ref _heldAssets);

		public void BlockReads() => _readGate.Reset();

		public void AllowReads() => _readGate.Set();

		public (int X, int Y)? Broken { get; set; }
		public HashSet<Entity> Recorded { get; } = [];

		public CellContent Read(StreamingCell cell)
		{
			if (Broken == (cell.X, cell.Y))
			{
				throw new InvalidDataException("broken");
			}

			var root = Fixture.EntityId(cell.X, cell.Y, 0);
			var prefix = $"{cell.X},{cell.Y}";

			// The children come before their parent, as they can in a saved cell.
			var entities = new List<Saved>
			{
				new(Fixture.EntityId(cell.X, cell.Y, 1), root, $"{prefix} child", true, root, true, Vector3.UnitX),
				new(Fixture.EntityId(cell.X, cell.Y, 2), root, $"{prefix} off", false),
				new(root, null, $"{prefix} root", true, GlobalId)
			};
			for (var i = 0; i < _extraChildren; i++)
			{
				entities.Add(new Saved(Fixture.EntityId(cell.X, cell.Y, 3 + i), root, $"{prefix} extra"));
			}

			_readGate.Wait();
			Interlocked.Increment(ref _heldAssets);

			return new ListContent(entities)
			{
				Assets = new HeldAssets(this)
			};
		}

		public Entity ResolveGlobalEntity(Guid id) => id == GlobalId ? Global : default;

		public void OnEntityCreated(StreamingCell cell, CellContent content, int index, Entity entity) => Recorded.Add(entity);

		public void OnEntityDestroyed(Entity entity) => Recorded.Remove(entity);

		private sealed class HeldAssets(ListSource source) : IDisposable
		{
			private int _disposed;

			public void Dispose()
			{
				if (Interlocked.Exchange(ref _disposed, 1) == 0)
				{
					Interlocked.Decrement(ref source._heldAssets);
				}
			}
		}
	}

	private sealed class Events : ICellStreamerEvents
	{
		public List<(int, int)> Loaded { get; } = [];
		public List<(int, int)> Unloaded { get; } = [];
		public List<(int, int)> Failed { get; } = [];
		public Action<LoadedCell>? Unloading { get; set; }

		public void OnCellLoaded(World world, LoadedCell cell) => Loaded.Add((cell.X, cell.Y));

		public void OnCellUnloading(World world, LoadedCell cell)
		{
			Unloaded.Add((cell.X, cell.Y));
			Unloading?.Invoke(cell);
		}

		public void OnCellFailed(StreamingCell cell, Exception exception) => Failed.Add((cell.X, cell.Y));
	}

	private sealed class ListenerSystem : ICellListener
	{
		public List<(int, int)> Loaded { get; } = [];

		public void OnCellLoaded(World world, LoadedCell cell) => Loaded.Add((cell.X, cell.Y));

		public void OnCellUnloading(World world, LoadedCell cell)
		{
		}
	}

	private sealed class Fixture
	{
		public Fixture(int min, int max, int radius = 1, int extraChildren = 0)
		{
			World = new World(WorldTag.Game);
			Source = new ListSource(World, extraChildren);
			Streamer = new CellStreamer(World, Guid.NewGuid(), Cells(min, max), CellSize, radius, Source)
			{
				Budget = TimeSpan.FromSeconds(1),
				Events = Listener
			};
		}

		public World World { get; }
		public ListSource Source { get; }
		public CellStreamer Streamer { get; }
		public Events Listener { get; } = new();

		public static Guid EntityId(int x, int y, int index) => new(x, (short)y, (short)index, new byte[8]);

		public static List<StreamingCell> Cells(int min, int max)
		{
			var cells = new List<StreamingCell>();
			for (var x = min; x <= max; x++)
			{
				for (var y = min; y <= max; y++)
				{
					cells.Add(new StreamingCell(x, y, Guid.NewGuid()));
				}
			}

			return cells;
		}

		public void Update(Vector3 position)
		{
			Streamer.Update([position]);
		}

		public void Settle(Vector3 position)
		{
			for (var i = 0; i < 2000; i++)
			{
				Update(position);
				var isBusy = Streamer.GetState().Any(cell => cell.Stage is not
					(CellStreamingStage.Unloaded or CellStreamingStage.Loaded or CellStreamingStage.Failed));
				if (isBusy == false && Streamer.IsLoaded(position))
				{
					return;
				}

				Thread.Sleep(1);
			}

			Assert.Fail("The streamer didn't settle.");
		}

		public CellStreamingStage Stage(int x, int y)
		{
			return Streamer.GetState().Single(cell => cell.Cell.X == x && cell.Cell.Y == y).Stage;
		}

		public List<(int, int)> LoadedCells()
		{
			return Streamer.GetState()
				.Where(cell => cell.Stage == CellStreamingStage.Loaded)
				.Select(cell => (cell.Cell.X, cell.Cell.Y))
				.ToList();
		}

		public List<string> AliveNames()
		{
			var names = new List<string>();
			foreach (var entry in World.ViewIncludingDisabled<NameComponent>())
			{
				if (entry.First.Name is { } name && name.Contains(','))
				{
					names.Add(name);
				}
			}

			return names;
		}

		public List<string> EnabledNames()
		{
			var names = new List<string>();
			foreach (var entry in World.View<NameComponent>())
			{
				names.Add(entry.First.Name ?? string.Empty);
			}

			return names;
		}

		public Entity Find(string name)
		{
			foreach (var entry in World.ViewIncludingDisabled<NameComponent>())
			{
				if (entry.First.Name == name)
				{
					return entry.Entity;
				}
			}

			throw new InvalidOperationException($"No entity named '{name}'.");
		}
	}
}
