using WolfEngine.ECS;

namespace WolfEngine.Editor.Automation;

/// <summary>One coroutine running on the Play-mode world, as the Coroutines window lists it.</summary>
/// <param name="Wait">NextFrame, Delay, DelayRealtime, Until, NextPhysicsUpdate or Other.</param>
/// <param name="WaitRemaining">Seconds left of a Delay or DelayRealtime.</param>
/// <param name="RunningTime">Real seconds since it started.</param>
internal sealed record AutomationCoroutineResult(
	string Name,
	string Owner,
	string Wait,
	float WaitRemaining,
	float RunningTime,
	bool IsCancelling);

/// <summary>A coroutine started by <c>start_coroutine_probe</c>, and what it has done so far.</summary>
/// <param name="Ticks">How many of its waits have completed.</param>
/// <param name="Cancelled">Whether its wait threw <see cref="OperationCanceledException"/>.</param>
/// <param name="FinallyRan">Whether its <c>finally</c> block has run, which ends it.</param>
internal sealed record AutomationCoroutineProbeResult(
	string Name,
	string Wait,
	float Seconds,
	int WorldId,
	int Ticks,
	bool Running,
	bool Cancelled,
	bool FinallyRan);

/// <param name="GameTime">The world's coroutine game time, which stops while a pause reason is held.</param>
/// <param name="RealTime">The world's coroutine real time.</param>
internal sealed record AutomationCoroutineStateResult(
	bool PlayMode,
	int WorldId,
	double GameTime,
	double RealTime,
	uint GamePauseReasons,
	IReadOnlyList<AutomationCoroutineResult> Coroutines,
	IReadOnlyList<AutomationCoroutineProbeResult> Probes);

/// <summary>Coroutine automation: probe coroutines on the Play-mode world, and the world's running coroutines.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	private readonly List<CoroutineProbe> _coroutineProbes = new();

	/// <summary>
	/// Starts a coroutine on the Play-mode world that repeats one wait and counts each completion, so automation can
	/// see time advance, pause and cancellation as gameplay coroutines see them.
	/// </summary>
	public Task<AutomationCoroutineProbeResult> StartCoroutineProbeAsync(
		string name,
		string wait,
		float seconds,
		Guid? ownerEntityId,
		CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var scene = _playSession.RuntimeScene
				?? throw new InvalidOperationException("Coroutines run in Play mode. Call enter_play_mode first.");
			if (Enum.TryParse<CoroutineWait>(wait, ignoreCase: true, out var kind) == false ||
			    kind == CoroutineWait.Other ||
			    kind == CoroutineWait.Until)
			{
				throw new InvalidOperationException("Use NextFrame, Delay, DelayRealtime or NextPhysicsUpdate.");
			}

			var world = scene.World;
			var probe = new CoroutineProbe(name, kind, seconds, world.Id);
			if (ownerEntityId is { } id)
			{
				if (scene.TryGetEntity(id, out var owner) == false)
				{
					throw new InvalidOperationException($"Entity '{id:D}' was not found in the Play-mode scene.");
				}

				probe.Handle = world.StartCoroutine(owner, name, probe.Run);
			}
			else
			{
				probe.Handle = world.StartCoroutine(name, probe.Run);
			}

			_coroutineProbes.Add(probe);

			return probe.Describe();
		}, cancellationToken);

	/// <summary>The Play-mode world's running coroutines, and every probe started since the editor started.</summary>
	public Task<AutomationCoroutineStateResult> GetCoroutineStateAsync(CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			var probes = _coroutineProbes.Select(probe => probe.Describe()).ToList();
			if (_playSession.RuntimeScene is not { } scene)
			{
				return new AutomationCoroutineStateResult(false, 0, 0.0, 0.0, 0, [], probes);
			}

			var world = scene.World;
			var running = new List<CoroutineInfo>();
			world.Coroutines.GetRunning(running);
			var coroutines = running
				.Select(info => new AutomationCoroutineResult(
					info.Name,
					UI.CoroutinesWindow.DescribeOwner(world, info.Owner),
					info.Wait.ToString(),
					info.WaitRemaining,
					info.RunningTime,
					info.IsCancelling))
				.ToList();

			return new AutomationCoroutineStateResult(
				true,
				world.Id,
				world.Coroutines.GameTime,
				world.Coroutines.RealTime,
				world.PauseReasons,
				coroutines,
				probes);
		}, cancellationToken);

	private sealed class CoroutineProbe(string name, CoroutineWait wait, float seconds, int worldId)
	{
		public CoroutineHandle Handle;
		private int _ticks;
		private bool _cancelled;
		private bool _finallyRan;

		public async Task Run(Coroutine coroutine)
		{
			try
			{
				while (true)
				{
					switch (wait)
					{
						case CoroutineWait.Delay:
							await coroutine.Delay(seconds);
							break;

						case CoroutineWait.DelayRealtime:
							await coroutine.DelayRealtime(seconds);
							break;

						case CoroutineWait.NextPhysicsUpdate:
							await coroutine.NextPhysicsUpdate();
							break;

						default:
							await coroutine.NextFrame();
							break;
					}

					_ticks++;
				}
			}
			catch (OperationCanceledException)
			{
				_cancelled = true;
				throw;
			}
			finally
			{
				_finallyRan = true;
			}
		}

		public AutomationCoroutineProbeResult Describe()
		{
			return new AutomationCoroutineProbeResult(
				name,
				wait.ToString(),
				seconds,
				worldId,
				_ticks,
				Handle.IsRunning,
				_cancelled,
				_finallyRan);
		}
	}
}
