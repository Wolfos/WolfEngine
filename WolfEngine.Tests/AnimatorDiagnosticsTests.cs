using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.ECS;
using WolfEngine.Logging;

namespace WolfEngine.Tests;

public sealed class AnimatorDiagnosticsTests
{
	private readonly Skeleton _skeleton = new(
		"rig",
		["root"],
		[-1],
		[BoneTransform.Identity],
		[Matrix4x4.Identity]);

	[Test]
	public void AnAnimatorThatCannotPlay_LogsWhyOnce()
	{
		var log = new RecordingLog();
		var world = new World(WorldTag.Game);
		var graph = new AnimationGraph
		{
			Version = AnimationGraph.CurrentVersion + 1
		};
		var goblin = world.CreateEntity("Goblin", Matrix4x4.Identity);
		world.AddComponent(goblin, new Animator { Skeleton = _skeleton, Graph = graph });

		// Another of the same prefab fails alike, so it adds nothing to the log.
		var secondGoblin = world.CreateEntity("Goblin (2)", Matrix4x4.Identity);
		world.AddComponent(secondGoblin, new Animator { Skeleton = _skeleton, Graph = graph });
		var system = new AnimationSystem(WorldTag.All, log);

		for (var frame = 0; frame < 5; frame++)
		{
			system.Update(0.1f, world);
		}

		Assert.Multiple(() =>
		{
			Assert.That(log.Warnings, Has.Count.EqualTo(1));
			Assert.That(log.Warnings[0], Does.Contain("'Goblin'"));
			Assert.That(log.Warnings[0], Does.Contain("Unsupported animation asset version"));
			Assert.That(world.GetComponent<Animator>(goblin).Diagnostic, Is.Not.Null);
			Assert.That(world.GetComponent<Animator>(secondGoblin).Diagnostic, Is.Not.Null);
		});
	}

	[Test]
	public void AnAnimatorThatPlays_LogsNothing()
	{
		var log = new RecordingLog();
		var world = new World(WorldTag.Game);
		var entity = world.CreateEntity("Hero", Matrix4x4.Identity);
		world.AddComponent(entity, new Animator { Skeleton = _skeleton });
		var system = new AnimationSystem(WorldTag.All, log);

		system.Update(0.1f, world);

		Assert.That(log.Warnings, Is.Empty);
	}

	private sealed class RecordingLog : ILogService
	{
		public List<string> Warnings { get; } = [];

		public void Info(string message)
		{
		}

		public void Warning(string message)
		{
			Warnings.Add(message);
		}

		public void Error(string message)
		{
			Warnings.Add(message);
		}

		public void Error(string message, Exception exception)
		{
			Warnings.Add(message);
		}
	}
}
