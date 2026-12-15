using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.ConsoleCommands;
using WolfEngine.ECS;
using WolfEngine.Gameplay;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class ConsoleCommandRegistryTests
{
	private ServiceProvider _engine = null!;

	[SetUp]
	public void SetUp()
	{
		_engine = new ServiceCollection()
			.AddSingleton<ConsoleCommandRegistry>()
			.BuildServiceProvider();
	}

	[TearDown]
	public void TearDown()
	{
		_engine.Dispose();
	}

	[Test]
	public void Execute_ParsesTypedArgumentsBeforeTheHandlerRuns()
	{
		var registry = new ConsoleCommandRegistry();
		ConsoleArguments? received = null;
		registry.Register(ConsoleCommand.Create(
			"spawn",
			"Spawns things.",
			context =>
			{
				received = context.Arguments;

				return ConsoleCommandResult.Success("spawned");
			},
			new ConsoleCommandParameter("what", ConsoleArgumentKind.Text),
			new ConsoleCommandParameter("count", ConsoleArgumentKind.Integer),
			new ConsoleCommandParameter("scale", ConsoleArgumentKind.Float),
			new ConsoleCommandParameter("hostile", ConsoleArgumentKind.Boolean, IsOptional: true)));

		var result = registry.Execute("SPAWN \"giant rat\" 3 1.5 on", Target());

		Assert.That(result.Succeeded, Is.True, result.Output);
		Assert.That(result.Output, Is.EqualTo("spawned"));
		Assert.That(received!.GetText("what"), Is.EqualTo("giant rat"));
		Assert.That(received.GetInteger("count"), Is.EqualTo(3));
		Assert.That(received.GetFloat("scale"), Is.EqualTo(1.5f));
		Assert.That(received.GetBoolean("hostile"), Is.True);
		Assert.That(received.Tokens, Is.EqualTo(new[] { "giant rat", "3", "1.5", "on" }));

		registry.Execute("spawn rat 1 2", Target());

		Assert.That(received.Has("hostile"), Is.False);
		Assert.That(received.GetOrDefault("hostile", true), Is.True);
	}

	[TestCase("teleport", "Missing argument 'x'.")]
	[TestCase("teleport 1", "Missing argument 'y'.")]
	[TestCase("teleport 1 2 3", "takes at most 2 arguments")]
	[TestCase("teleport one 2", "'one' is not a number for 'x'.")]
	[TestCase("teleport 1 NaN", "'NaN' is not a number for 'y'.")]
	[TestCase("teleport \"1 2", "A quote is not closed.")]
	public void Execute_RefusesArgumentsThatDontMatchAndShowsUsage(string line, string expected)
	{
		var registry = new ConsoleCommandRegistry();
		var ran = false;
		registry.Register(ConsoleCommand.Create(
			"teleport",
			"Moves the player.",
			_ =>
			{
				ran = true;

				return ConsoleCommandResult.Success();
			},
			new ConsoleCommandParameter("x", ConsoleArgumentKind.Float),
			new ConsoleCommandParameter("y", ConsoleArgumentKind.Float)));

		var result = registry.Execute(line, Target());

		Assert.That(ran, Is.False);
		Assert.That(result.Succeeded, Is.False);
		Assert.That(result.Output, Does.Contain(expected));
		if (line.Contains('"') == false)
		{
			Assert.That(result.Output, Does.Contain("Usage: teleport <x> <y>"));
		}
	}

	[Test]
	public void Execute_ReportsUnknownCommandsAndEmptyLines()
	{
		var registry = new ConsoleCommandRegistry();

		var unknown = registry.Execute("fly", Target());
		var empty = registry.Execute("   ", Target());

		Assert.That(unknown.Succeeded, Is.False);
		Assert.That(unknown.Output, Does.Contain("Unknown command 'fly'"));
		Assert.That(empty.Succeeded, Is.False);
	}

	[Test]
	public void Execute_TurnsExceptionsIntoFailures()
	{
		var registry = new ConsoleCommandRegistry();
		registry.Register(ConsoleCommand.Create("boom", "Throws.", _ => throw new InvalidOperationException("kaboom")));
		registry.Register(ConsoleCommand.Create("world", "Needs the game.", context => ConsoleCommandResult.Success(context.RequireWorld().Id.ToString())));

		var boom = registry.Execute("boom", Target());
		var world = registry.Execute("world", Target());

		Assert.That(boom.Succeeded, Is.False);
		Assert.That(boom.Output, Is.EqualTo("'boom' failed: kaboom"));
		Assert.That(boom.Exception, Is.TypeOf<InvalidOperationException>());
		Assert.That(world.Succeeded, Is.False);
		Assert.That(world.Output, Does.Contain("Enter Play mode"));
		Assert.That(world.Exception, Is.Null, "an expected failure is shown without a stack trace");
	}

	[Test]
	public void Execute_PassesTheTargetWorldAndServices()
	{
		var registry = new ConsoleCommandRegistry();
		ConsoleCommandContext? received = null;
		registry.Register(ConsoleCommand.Create(
			"look",
			"Looks.",
			context =>
			{
				received = context;

				return ConsoleCommandResult.Success();
			}));
		var world = new World(WorldTag.Game);

		registry.Execute("look", new ConsoleCommandTarget(world, _engine));

		Assert.That(received!.World, Is.SameAs(world));
		Assert.That(received.RequireWorld(), Is.SameAs(world));
		Assert.That(received.Services, Is.SameAs(_engine));
		Assert.That(received.Registry, Is.SameAs(registry));
	}

	[Test]
	public void Register_RefusesDuplicateAndInvalidCommands()
	{
		var registry = new ConsoleCommandRegistry();
		registry.Register(ConsoleCommand.Create("time", "Sets the time.", _ => ConsoleCommandResult.Success()));

		Assert.Throws<InvalidOperationException>(() => registry.Register(ConsoleCommand.Create("TIME", "Again.", _ => ConsoleCommandResult.Success())));
		Assert.Throws<InvalidOperationException>(() => registry.Register(ConsoleCommand.Create("help", "Mine.", _ => ConsoleCommandResult.Success())));
		Assert.Throws<ArgumentException>(() => registry.Register(ConsoleCommand.Create("two words", "Bad.", _ => ConsoleCommandResult.Success())));
		Assert.Throws<ArgumentException>(() => registry.Register(ConsoleCommand.Create(
			"order",
			"Bad.",
			_ => ConsoleCommandResult.Success(),
			new ConsoleCommandParameter("a", ConsoleArgumentKind.Text, IsOptional: true),
			new ConsoleCommandParameter("b", ConsoleArgumentKind.Text))));
	}

	[Test]
	public void DisposingARegistration_RemovesOnlyThatCommand()
	{
		var registry = new ConsoleCommandRegistry();
		var first = ConsoleCommand.Create("time", "First.", _ => ConsoleCommandResult.Success("first"));
		var second = ConsoleCommand.Create("time", "Second.", _ => ConsoleCommandResult.Success("second"));
		var firstRegistration = registry.Register(first);
		var revision = registry.Revision;

		firstRegistration.Dispose();
		Assert.That(registry.TryGet("time", out _), Is.False);
		Assert.That(registry.Revision, Is.GreaterThan(revision));

		using var secondRegistration = registry.Register(second);
		firstRegistration.Dispose();

		Assert.That(registry.TryGet("time", out var current), Is.True, "a stale handle doesn't remove the newer command");
		Assert.That(current, Is.SameAs(second));
	}

	[Test]
	public void Help_ListsCommandsAndDescribesOne()
	{
		var registry = new ConsoleCommandRegistry();
		registry.Register(ConsoleCommand.Create(
			"time",
			"Sets the hour of the day.",
			_ => ConsoleCommandResult.Success(),
			new ConsoleCommandParameter("hour", ConsoleArgumentKind.Float, "Hours since midnight.")));

		var list = registry.Execute("help", Target());
		var one = registry.Execute("help time", Target());

		Assert.That(list.Succeeded, Is.True);
		Assert.That(list.Output, Does.Contain("help [command]"));
		Assert.That(list.Output, Does.Contain("time <hour>"));
		Assert.That(list.Output, Does.Contain("Sets the hour of the day."));
		Assert.That(list.Output, Does.Contain("Play mode"), "without a world, help says where gameplay commands are");
		Assert.That(one.Output, Does.Contain("hour (a number): Hours since midnight."));
		Assert.That(registry.Execute("help nothing", Target()).Succeeded, Is.False);
	}

	[Test]
	public void CompleteName_MatchesPrefixesIgnoringCase()
	{
		var registry = new ConsoleCommandRegistry();
		registry.Register(ConsoleCommand.Create("time", "", _ => ConsoleCommandResult.Success()));
		registry.Register(ConsoleCommand.Create("teleport", "", _ => ConsoleCommandResult.Success()));

		Assert.That(registry.CompleteName("T"), Is.EqualTo(new[] { "teleport", "time" }));
		Assert.That(registry.CompleteName("ti"), Is.EqualTo(new[] { "time" }));
		Assert.That(registry.CompleteName("x"), Is.Empty);
	}

	[Test]
	public void GameplayCommands_AreConstructedWithServicesAndRemovedWithThem()
	{
		var registry = _engine.GetRequiredService<ConsoleCommandRegistry>();
		var module = new CommandModule("generation 1");
		var gameplay = GameplayServices.Create(module, _engine);

		var errors = gameplay.RegisterConsoleCommands(registry);
		var result = registry.Execute("time 7.5", Target());

		Assert.That(errors, Is.Empty);
		Assert.That(result.Succeeded, Is.True, result.Output);
		Assert.That(result.Output, Is.EqualTo("generation 1: 7.5"));
		Assert.That(gameplay.Provider.GetRequiredService<Clock>().Hours, Is.EqualTo(7.5f), "the command changed the gameplay service");

		gameplay.Dispose();

		Assert.That(registry.TryGet("time", out _), Is.False, "disposing the gameplay services removes their commands");
		Assert.That(registry.TryGet("help", out _), Is.True, "engine commands stay");
	}

	[Test]
	public void GameplayReload_ReplacesTheOldAssemblysCommandsWithTheNewOnes()
	{
		var registry = _engine.GetRequiredService<ConsoleCommandRegistry>();
		var oldGameplay = GameplayServices.Create(new CommandModule("old assembly"), _engine);
		oldGameplay.RegisterConsoleCommands(registry);
		registry.TryGet("time", out var oldCommand);

		// The host disposes the old assembly's services before it creates the reloaded ones.
		oldGameplay.Dispose();
		using var newGameplay = GameplayServices.Create(new CommandModule("new assembly"), _engine);
		var errors = newGameplay.RegisterConsoleCommands(registry);
		var result = registry.Execute("time 20", Target());

		Assert.That(errors, Is.Empty);
		Assert.That(result.Output, Is.EqualTo("new assembly: 20"));
		Assert.That(registry.TryGet("time", out var newCommand), Is.True);
		Assert.That(newCommand, Is.Not.SameAs(oldCommand));
		Assert.That(registry.Commands.Count(command => command.Name == "time"), Is.EqualTo(1), "no stale handler is left behind");

		oldGameplay.Dispose();
		Assert.That(registry.TryGet("time", out _), Is.True, "disposing the old services again leaves the new commands alone");
	}

	[Test]
	public void GameplayCommands_ThatClashAreSkippedAndReported()
	{
		var registry = _engine.GetRequiredService<ConsoleCommandRegistry>();
		var module = new ConfiguredModule(services =>
		{
			services.AddConsoleCommand(_ => ConsoleCommand.Create("help", "Clashes with the engine's.", _ => ConsoleCommandResult.Success()));
			services.AddConsoleCommand(_ => ConsoleCommand.Create("god", "Fine.", _ => ConsoleCommandResult.Success()));
		});
		using var gameplay = GameplayServices.Create(module, _engine);

		var errors = gameplay.RegisterConsoleCommands(registry);

		Assert.That(errors, Has.Count.EqualTo(1));
		Assert.That(errors[0], Does.Contain("'help' is already registered"));
		Assert.That(registry.TryGet("god", out _), Is.True);
	}

	[Test]
	public void GameplayCommands_ThatCantBeConstructedAreReported()
	{
		var registry = _engine.GetRequiredService<ConsoleCommandRegistry>();
		var module = new ConfiguredModule(services =>
		{
			services.AddConsoleCommand(_ => throw new InvalidOperationException("no clock"));
		});
		using var gameplay = GameplayServices.Create(module, _engine);

		var errors = gameplay.RegisterConsoleCommands(registry);

		Assert.That(errors, Has.Count.EqualTo(1));
		Assert.That(errors[0], Does.Contain("no clock"));
	}

	private ConsoleCommandTarget Target()
	{
		return new ConsoleCommandTarget(null, _engine);
	}

	private sealed class Clock
	{
		public float Hours { get; set; }
	}

	private sealed record Label(string Text);

	// Registered by type, so it is constructed with the module's services.
	private sealed class TimeCommand(Clock clock, Label label) : ConsoleCommand
	{
		public override string Name => "time";

		public override string Help => "Sets the hour.";

		public override IReadOnlyList<ConsoleCommandParameter> Parameters { get; } =
		[
			new("hour", ConsoleArgumentKind.Float)
		];

		public override ConsoleCommandResult Execute(ConsoleCommandContext context)
		{
			clock.Hours = context.Arguments.GetFloat("hour");

			return ConsoleCommandResult.Success(string.Create(CultureInfo.InvariantCulture, $"{label.Text}: {clock.Hours}"));
		}
	}

	private sealed class CommandModule(string label) : IGameplayModule
	{
		public void ConfigureServices(IServiceCollection services)
		{
			services.AddSingleton<Clock>();
			services.AddSingleton(new Label(label));
			services.AddConsoleCommand<TimeCommand>();
		}

		public void OnLoaded(World world)
		{
		}

		public void OnUnloading(World world)
		{
		}

		public void PhysicsUpdate(float fixedDeltaTime, World world)
		{
		}

		public void Update(float deltaTime, World world)
		{
		}
	}

	private sealed class ConfiguredModule(Action<IServiceCollection> configure) : IGameplayModule
	{
		public void ConfigureServices(IServiceCollection services)
		{
			configure(services);
		}

		public void OnLoaded(World world)
		{
		}

		public void OnUnloading(World world)
		{
		}

		public void PhysicsUpdate(float fixedDeltaTime, World world)
		{
		}

		public void Update(float deltaTime, World world)
		{
		}
	}
}
