using NUnit.Framework;

namespace WolfEngine.ECS.Tests;

[TestFixture]
public sealed class CoroutineTests
{
	private const float FrameTime = 0.1f;
	private static readonly PauseReason Menu = new PauseReason(0);

	[Test]
	public void GameTimeDelayStopsWhilePausedAndRealtimeDelayDoesNot()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var gameDelayDone = false;
		var realtimeDelayDone = false;
		world.StartCoroutine("Game delay", async coroutine =>
		{
			await coroutine.Delay(0.5f);
			gameDelayDone = true;
		});
		world.StartCoroutine("Realtime delay", async coroutine =>
		{
			await coroutine.DelayRealtime(0.5f);
			realtimeDelayDone = true;
		});

		RunFrames(manager, 2);
		world.Pause(Menu);
		RunFrames(manager, 10);

		Assert.That(realtimeDelayDone, Is.True, "real time keeps running while the world is paused");
		Assert.That(gameDelayDone, Is.False, "game time stops while a pause reason is held");

		world.Resume(Menu);
		RunFrames(manager, 2);

		Assert.That(gameDelayDone, Is.False, "only 0.4 s of game time has passed");

		RunFrames(manager, 1);

		Assert.That(gameDelayDone, Is.True);
	}

	[Test]
	public void NextFrameResumesAtTheNextUpdateEvenWhilePaused()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		world.Pause(Menu);
		var frames = 0;
		world.StartCoroutine("Count frames", async coroutine =>
		{
			while (true)
			{
				await coroutine.NextFrame();
				frames++;
			}
		});

		Assert.That(frames, Is.Zero, "the body runs only up to its first await when started");

		RunFrames(manager, 3);

		Assert.That(frames, Is.EqualTo(3), "one resume per update, not several within one");
	}

	[Test]
	public void CoroutinesRunRightAfterTheWorldsSystems()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var events = new List<string>();
		manager.AddSystem(new RecordingSystem(events));
		world.StartCoroutine("Record", async coroutine =>
		{
			await coroutine.NextFrame();
			events.Add("coroutine");
		});

		manager.Update(FrameTime, WorldTag.Game);

		Assert.That(events, Is.EqualTo(new[] { "system", "coroutine" }));
	}

	[Test]
	public void CoroutinesHoldStillWhenTheGameplayGroupDoesNotRun()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var resumed = false;
		world.StartCoroutine("Wait", async coroutine =>
		{
			await coroutine.NextFrame();
			resumed = true;
		});

		manager.Update(FrameTime, WorldTag.Game, SystemExecutionGroup.Shared);

		Assert.That(resumed, Is.False, "the editor's Edit mode and its Play-mode pause run only the shared group");

		manager.Update(FrameTime, WorldTag.Game);

		Assert.That(resumed, Is.True);
	}

	[Test]
	public void UntilResumesOnceTheConditionHolds()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var open = false;
		var passed = false;
		world.StartCoroutine("Wait for gate", async coroutine =>
		{
			await coroutine.Until(() => open);
			passed = true;
		});

		RunFrames(manager, 3);

		Assert.That(passed, Is.False);

		open = true;
		RunFrames(manager, 1);

		Assert.That(passed, Is.True);
	}

	[Test]
	public void NextPhysicsUpdateResumesAfterThePhysicsStep()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var steps = 0;
		world.StartCoroutine("Physics", async coroutine =>
		{
			await coroutine.NextPhysicsUpdate();
			steps++;
			await coroutine.NextPhysicsUpdate();
			steps++;
		});

		manager.Update(FrameTime, WorldTag.Game);

		Assert.That(steps, Is.Zero, "a frame update isn't a physics step");

		manager.PhysicsUpdate(FrameTime, WorldTag.Game);

		Assert.That(steps, Is.EqualTo(1), "a wait registered during a step resumes at the next step");

		manager.PhysicsUpdate(FrameTime, WorldTag.Game);

		Assert.That(steps, Is.EqualTo(2));
	}

	[Test]
	public void RemovingTheWorldCancelsAndRunsFinallyBeforeRemovalListeners()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var events = new List<string>();
		manager.AddSystem(new RemovalListener(events));
		var handle = world.StartCoroutine("Cutscene", async coroutine =>
		{
			try
			{
				await coroutine.Delay(60.0f);
				events.Add("finished");
			}
			catch (OperationCanceledException)
			{
				events.Add("cancelled");
				throw;
			}
			finally
			{
				events.Add($"finally:{coroutine.CancellationToken.IsCancellationRequested}");
			}
		});
		RunFrames(manager, 2);

		manager.RemoveWorld(world);

		Assert.That(events, Is.EqualTo(new[] { "cancelled", "finally:True", "removed" }));
		Assert.That(handle.IsRunning, Is.False);
		Assert.That(world.Coroutines.Count, Is.Zero);
	}

	[Test]
	public void RemovingTheWorldRunsFinallyOfACoroutineAwaitingATaskThatObservesItsToken()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var finallyRan = false;
		var handle = world.StartCoroutine("Download", async coroutine =>
		{
			try
			{
				await Task.Delay(Timeout.Infinite, coroutine.CancellationToken);
			}
			finally
			{
				finallyRan = true;
			}
		});
		RunFrames(manager, 1);

		manager.RemoveWorld(world);

		Assert.That(finallyRan, Is.True);
		Assert.That(handle.IsRunning, Is.False);
	}

	[Test]
	public void CancelAllCancelsEveryCoroutineAndRefusesStartsFromFinallyBlocks()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		Exception? startFailure = null;
		var finallyCount = 0;
		for (var index = 0; index < 3; index++)
		{
			world.StartCoroutine($"Wait {index}", async coroutine =>
			{
				try
				{
					await coroutine.NextFrame();
					await coroutine.Delay(10.0f);
				}
				finally
				{
					finallyCount++;
					try
					{
						world.StartCoroutine("Late", _ => Task.CompletedTask);
					}
					catch (InvalidOperationException exception)
					{
						startFailure = exception;
					}
				}
			});
		}

		RunFrames(manager, 1);
		world.Coroutines.CancelAll();

		Assert.That(finallyCount, Is.EqualTo(3));
		Assert.That(world.Coroutines.Count, Is.Zero);
		Assert.That(startFailure, Is.Not.Null, "a world being unloaded can't gain new coroutines");

		var restarted = world.StartCoroutine("After unload", _ => Task.Delay(Timeout.Infinite));

		Assert.That(restarted.IsRunning, Is.True, "a world that is bound again can run coroutines");
	}

	[Test]
	public void AwaitsInAFinallyBlockAfterCancellationThrowAtOnce()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var secondAwaitThrew = false;
		var handle = world.StartCoroutine("Cleanup", async coroutine =>
		{
			try
			{
				await coroutine.NextFrame();
			}
			finally
			{
				try
				{
					await coroutine.NextFrame();
				}
				catch (OperationCanceledException)
				{
					secondAwaitThrew = true;
				}
			}
		});

		handle.Cancel();

		Assert.That(secondAwaitThrew, Is.True);
		Assert.That(handle.IsRunning, Is.False);
	}

	[Test]
	public void DestroyingTheOwnerCancelsTheCoroutine()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var owner = world.CreateEntity("Duck");
		var bystander = world.CreateEntity("Pond");
		var events = new List<string>();
		var owned = world.StartCoroutine(owner, "Quack", async coroutine =>
		{
			try
			{
				while (true)
				{
					await coroutine.NextFrame();
					events.Add("quack");
				}
			}
			finally
			{
				events.Add("owned finally");
			}
		});
		var unowned = world.StartCoroutine(bystander, "Ripple", async coroutine =>
		{
			while (true)
			{
				await coroutine.NextFrame();
			}
		});
		RunFrames(manager, 2);

		world.DestroyEntity(owner);
		RunFrames(manager, 1);

		Assert.That(events, Is.EqualTo(new[] { "quack", "quack", "owned finally" }));
		Assert.That(owned.IsRunning, Is.False);
		Assert.That(unowned.IsRunning, Is.True);
	}

	[Test]
	public void DestroyingTheOwnerCancelsAPhysicsWait()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var owner = world.CreateEntity("Crate");
		var resumed = false;
		var handle = world.StartCoroutine(owner, "Float", async coroutine =>
		{
			await coroutine.NextPhysicsUpdate();
			resumed = true;
		});

		world.DestroyEntity(owner);
		manager.PhysicsUpdate(FrameTime, WorldTag.Game);

		Assert.That(resumed, Is.False);
		Assert.That(handle.IsRunning, Is.False);
	}

	[Test]
	public void ExceptionsGoToTheHandlerWithTheCoroutinesName()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var reports = new List<(string Name, Exception Exception)>();
		manager.SetCoroutineExceptionHandler((name, exception) => reports.Add((name, exception)));
		var survivorFrames = 0;
		world.StartCoroutine("Broken door", async coroutine =>
		{
			await coroutine.NextFrame();
			throw new InvalidOperationException("hinge missing");
		});
		world.StartCoroutine("Synchronous failure", _ => throw new ArgumentException("bad start"));
		world.StartCoroutine("Survivor", async coroutine =>
		{
			while (true)
			{
				await coroutine.NextFrame();
				survivorFrames++;
			}
		});

		RunFrames(manager, 2);

		Assert.That(reports.Select(report => report.Name), Is.EquivalentTo(new[] { "Synchronous failure", "Broken door" }));
		Assert.That(reports.Single(report => report.Name == "Broken door").Exception.Message, Is.EqualTo("hinge missing"));
		Assert.That(survivorFrames, Is.EqualTo(2), "one coroutine failing doesn't stop the others");
	}

	[Test]
	public void ExceptionsFromAnUntilConditionAreThrownAtTheAwait()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var reports = new List<string>();
		manager.SetCoroutineExceptionHandler((name, _) => reports.Add(name));
		var checks = 0;
		var caught = false;
		world.StartCoroutine("Bad condition", async coroutine =>
		{
			try
			{
				await coroutine.Until(() => ++checks > 1 ? throw new InvalidOperationException("boom") : false);
			}
			catch (InvalidOperationException)
			{
				caught = true;
			}
		});

		RunFrames(manager, 1);

		Assert.That(caught, Is.True);
		Assert.That(reports, Is.Empty);
	}

	[Test]
	public void WithoutAHandlerExceptionsAreThrownFromTheUpdateAfterItsWork()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var survivorResumed = false;
		world.StartCoroutine("Broken", async coroutine =>
		{
			await coroutine.NextFrame();
			throw new InvalidOperationException("broken");
		});
		world.StartCoroutine("Survivor", async coroutine =>
		{
			await coroutine.NextFrame();
			survivorResumed = true;
		});

		var thrown = Assert.Throws<InvalidOperationException>(() => manager.Update(FrameTime, WorldTag.Game));

		Assert.That(thrown!.Message, Does.Contain("Broken"));
		Assert.That(thrown.InnerException!.Message, Is.EqualTo("broken"));
		Assert.That(survivorResumed, Is.True);
	}

	[Test]
	public void ContinuationsOfOtherTasksResumeOnTheMainThreadDuringTheUpdate()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var mainThread = Environment.CurrentManagedThreadId;
		var workerThread = 0;
		var resumedThread = 0;
		var resumedDuringUpdate = false;
		var updating = false;
		world.StartCoroutine("Load data", async coroutine =>
		{
			await Task.Run(() => workerThread = Environment.CurrentManagedThreadId);
			resumedThread = Environment.CurrentManagedThreadId;
			resumedDuringUpdate = updating;
		});

		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
		while (resumedThread == 0 &&
		       DateTime.UtcNow < deadline)
		{
			Thread.Sleep(1);
			updating = true;
			manager.Update(FrameTime, WorldTag.Game);
			updating = false;
		}

		Assert.That(resumedThread, Is.EqualTo(mainThread));
		Assert.That(workerThread, Is.Not.EqualTo(mainThread));
		Assert.That(resumedDuringUpdate, Is.True, "posted continuations run at the world's coroutine update");
	}

	[Test]
	public void StartingFromAnotherThreadIsRefused()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		manager.Update(FrameTime, WorldTag.Game);
		world.StartCoroutine("Bind", _ => Task.CompletedTask);

		var elsewhere = Task.Run(() => world.StartCoroutine("Elsewhere", _ => Task.CompletedTask));

		var failure = Assert.Throws<AggregateException>(elsewhere.Wait);
		Assert.That(failure!.InnerException, Is.TypeOf<InvalidOperationException>());
	}

	[Test]
	public void HandlesAndCoroutineValuesGoStaleWhenTheCoroutineEnds()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		Coroutine leaked = default;
		var first = world.StartCoroutine("First", coroutine =>
		{
			leaked = coroutine;

			return Task.CompletedTask;
		});
		var second = world.StartCoroutine("Second", async coroutine =>
		{
			await coroutine.NextFrame();
		});

		Assert.That(first.IsRunning, Is.False);
		Assert.That(first.Name, Is.Null);
		Assert.That(second.IsRunning, Is.True, "the second coroutine reuses the first one's pooled record");
		Assert.Throws<InvalidOperationException>(() => leaked.NextFrame());

		first.Cancel();

		Assert.That(second.IsRunning, Is.True, "cancelling a stale handle doesn't touch the record's new coroutine");
	}

	[Test]
	public void GetRunningDescribesEachCoroutine()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var owner = world.CreateEntity("Guard");
		world.StartCoroutine(owner, "Patrol", async coroutine =>
		{
			await coroutine.Delay(1.0f);
		});
		world.StartCoroutine("Fade", async coroutine =>
		{
			await coroutine.NextFrame();
			await coroutine.Until(() => false);
		});
		world.StartCoroutine("Download", _ => Task.Delay(Timeout.Infinite));
		RunFrames(manager, 3);

		var running = new List<CoroutineInfo>();
		world.Coroutines.GetRunning(running);

		var patrol = running.Single(info => info.Name == "Patrol");
		Assert.That(patrol.Owner, Is.EqualTo(owner));
		Assert.That(patrol.Wait, Is.EqualTo(CoroutineWait.Delay));
		Assert.That(patrol.WaitRemaining, Is.EqualTo(0.7f).Within(0.001f));
		Assert.That(patrol.RunningTime, Is.EqualTo(0.3f).Within(0.001f));
		Assert.That(running.Single(info => info.Name == "Fade").Wait, Is.EqualTo(CoroutineWait.Until));
		Assert.That(running.Single(info => info.Name == "Download").Wait, Is.EqualTo(CoroutineWait.Other));
	}

	[Test]
	public void WaitingAllocatesNothingOnceWarm()
	{
		var manager = new WorldManager();
		var world = manager.CreateWorld(WorldTag.Game);
		var owner = world.CreateEntity("Owner");
		var ready = true;
		Func<bool> isReady = () => ready;
		var loops = 0;
		for (var index = 0; index < 8; index++)
		{
			world.StartCoroutine(owner, $"Loop {index}", async coroutine =>
			{
				while (true)
				{
					await coroutine.NextFrame();
					await coroutine.Delay(0.05f);
					await coroutine.DelayRealtime(0.05f);
					await coroutine.Until(isReady);
					await coroutine.NextPhysicsUpdate();
					loops++;
				}
			});
		}

		RunFramesWithPhysics(manager, 50);
		var warmLoops = loops;

		var before = GC.GetAllocatedBytesForCurrentThread();
		RunFramesWithPhysics(manager, 200);
		var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

		Assert.That(loops, Is.GreaterThan(warmLoops), "the coroutines kept looping");
		Assert.That(allocated, Is.Zero);
	}

	private static void RunFrames(WorldManager manager, int count)
	{
		for (var index = 0; index < count; index++)
		{
			manager.Update(FrameTime, WorldTag.Game);
		}
	}

	private static void RunFramesWithPhysics(WorldManager manager, int count)
	{
		for (var index = 0; index < count; index++)
		{
			manager.PhysicsUpdate(FrameTime, WorldTag.Game);
			manager.Update(FrameTime, WorldTag.Game);
		}
	}

	private sealed class RecordingSystem(List<string> events) : IUpdate
	{
		public void Update(float deltaTime, World world)
		{
			events.Add("system");
		}

		public WorldTag GetTag() => WorldTag.All;
	}

	private sealed class RemovalListener(List<string> events) : IWorldRemovedListener
	{
		public void OnWorldRemoved(World world)
		{
			events.Add("removed");
		}
	}
}
