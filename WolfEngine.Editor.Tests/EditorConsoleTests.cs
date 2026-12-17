using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using WolfEngine.ConsoleCommands;
using WolfEngine.ECS;
using WolfEngine.Editor.UI;
using WolfEngine.Gameplay;
using WolfEngine.Logging;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class EditorConsoleTests
{
	[Test]
	public void Execute_AddsCommandAndResultToTranscriptAndHistory()
	{
		using var fixture = new Fixture();

		fixture.Console.Execute("help");
		fixture.Console.Execute("help");
		fixture.Console.Execute("nope");

		var kinds = fixture.Console.Transcript.Select(entry => entry.Kind).ToArray();
		Assert.That(kinds, Is.EqualTo(new[]
		{
			ConsoleTranscriptKind.Command,
			ConsoleTranscriptKind.Output,
			ConsoleTranscriptKind.Command,
			ConsoleTranscriptKind.Output,
			ConsoleTranscriptKind.Command,
			ConsoleTranscriptKind.Error
		}));
		Assert.That(fixture.Console.Transcript[1].Text, Does.Contain("clear"));
		Assert.That(fixture.Console.History, Is.EqualTo(new[] { "help", "nope" }), "a repeated command is kept once");
	}

	[Test]
	public void UnknownCommandInEditMode_SaysGameplayCommandsNeedPlayMode()
	{
		using var fixture = new Fixture();

		var result = fixture.Console.Execute("time 7.5");

		Assert.That(result.Succeeded, Is.False);
		Assert.That(result.Output, Does.Contain("Unknown command 'time'"));
		Assert.That(result.Output, Does.Contain("Play mode"));
	}

	[Test]
	public void Clear_EmptiesTheTranscriptButKeepsHistory()
	{
		using var fixture = new Fixture();
		fixture.Console.Execute("help");

		var result = fixture.Console.Execute("clear");

		Assert.That(result.Succeeded, Is.True);
		Assert.That(fixture.Console.Transcript, Is.Empty);
		Assert.That(fixture.Console.History, Is.EqualTo(new[] { "help", "clear" }));
	}

	[Test]
	public void ThrowingCommand_IsLoggedWithItsException()
	{
		using var fixture = new Fixture();
		fixture.Registry.Register(ConsoleCommand.Create("boom", "Throws.", _ => throw new InvalidOperationException("kaboom")));

		var result = fixture.Console.Execute("boom");

		Assert.That(result.Succeeded, Is.False);
		fixture.Log.Received(1).Error("'boom' failed: kaboom", Arg.Any<InvalidOperationException>());
	}

	[Test]
	public void PlayMode_RunsGameplayCommandsAgainstTheRuntimeWorldAndServices()
	{
		using var fixture = new Fixture();
		var world = new World(WorldTag.Game);
		fixture.PlaySession.RuntimeScene.Returns(new EditorScene { World = world });
		fixture.GameplayServices.Acquire(new CommandModule("generation 1"), 1);

		var result = fixture.Console.Execute("where");

		Assert.That(result.Succeeded, Is.True, result.Output);
		Assert.That(result.Output, Is.EqualTo($"generation 1 in world {world.Id}"));
	}

	[Test]
	public void GameplayReload_ReplacesCommandsAndPlayStopRemovesThem()
	{
		using var fixture = new Fixture();
		fixture.PlaySession.RuntimeScene.Returns(new EditorScene { World = new World(WorldTag.Game) });

		fixture.GameplayServices.Acquire(new CommandModule("old assembly"), 1);
		fixture.GameplayServices.Acquire(new CommandModule("new assembly"), 2);
		var afterReload = fixture.Console.Execute("where");

		fixture.GameplayServices.Release();
		fixture.PlaySession.RuntimeScene.Returns((EditorScene?)null);
		var afterStop = fixture.Console.Execute("where");

		Assert.That(afterReload.Output, Does.StartWith("new assembly"));
		Assert.That(afterStop.Succeeded, Is.False);
		Assert.That(fixture.Registry.TryGet("where", out _), Is.False);
	}

	private sealed class Fixture : IDisposable
	{
		private readonly ServiceProvider _engine;

		public Fixture()
		{
			Log = Substitute.For<ILogService>();
			_engine = new ServiceCollection()
				.AddSingleton<ConsoleCommandRegistry>()
				.AddSingleton(Log)
				.BuildServiceProvider();
			Registry = _engine.GetRequiredService<ConsoleCommandRegistry>();
			PlaySession = Substitute.For<IEditorPlaySession>();
			PlaySession.RuntimeScene.Returns((EditorScene?)null);
			GameplayServices = new EditorGameplayServices(_engine);
			Console = new EditorConsole(Registry, PlaySession, GameplayServices, _engine, Log);
		}

		public ILogService Log { get; }

		public ConsoleCommandRegistry Registry { get; }

		public IEditorPlaySession PlaySession { get; }

		public EditorGameplayServices GameplayServices { get; }

		public EditorConsole Console { get; }

		public void Dispose()
		{
			GameplayServices.Release();
			_engine.Dispose();
		}
	}

	private sealed record Label(string Text);

	private sealed class WhereCommand(Label label) : ConsoleCommand
	{
		public override string Name => "where";

		public override string Help => "Names the assembly and world.";

		public override ConsoleCommandResult Execute(ConsoleCommandContext context)
		{
			return ConsoleCommandResult.Success($"{label.Text} in world {context.RequireWorld().Id}");
		}
	}

	private sealed class CommandModule(string label) : IGameplayModule
	{
		public void ConfigureServices(IServiceCollection services)
		{
			services.AddSingleton(new Label(label));
			services.AddConsoleCommand<WhereCommand>();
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

[TestFixture]
public sealed class ConsoleWindowModelTests
{
	[Test]
	public void StepHistory_WalksUpToTheOldestAndDownBackToTheNewLine()
	{
		Assert.That(ConsoleWindowModel.StepHistory(-1, 3, up: true), Is.EqualTo(2));
		Assert.That(ConsoleWindowModel.StepHistory(2, 3, up: true), Is.EqualTo(1));
		Assert.That(ConsoleWindowModel.StepHistory(0, 3, up: true), Is.EqualTo(0));
		Assert.That(ConsoleWindowModel.StepHistory(1, 3, up: false), Is.EqualTo(2));
		Assert.That(ConsoleWindowModel.StepHistory(2, 3, up: false), Is.EqualTo(-1));
		Assert.That(ConsoleWindowModel.StepHistory(-1, 3, up: false), Is.EqualTo(-1));
		Assert.That(ConsoleWindowModel.StepHistory(-1, 0, up: true), Is.EqualTo(-1));
	}

	[Test]
	public void Complete_FinishesTheFirstWord()
	{
		IReadOnlyList<string> Names(string prefix) =>
			new[] { "teleport", "tell", "time" }
				.Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
				.ToArray();

		Assert.That(ConsoleWindowModel.Complete("ti", Names).Text, Is.EqualTo("time "));
		Assert.That(ConsoleWindowModel.Complete("te", Names).Text, Is.EqualTo("tel"));
		Assert.That(ConsoleWindowModel.Complete("te", Names).Candidates, Has.Count.EqualTo(2));
		Assert.That(ConsoleWindowModel.Complete("tel", Names).Text, Is.Null, "nothing more in common");
		Assert.That(ConsoleWindowModel.Complete("time 7", Names).Text, Is.Null, "arguments aren't completed");
		Assert.That(ConsoleWindowModel.Complete("x", Names).Candidates, Is.Empty);
	}
}
