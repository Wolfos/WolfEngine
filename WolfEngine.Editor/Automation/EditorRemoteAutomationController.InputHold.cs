using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using WolfEngine.Animation;
using WolfEngine.ECS;
using WolfEngine.Input;
using WolfEngine.Physics;

namespace WolfEngine.Editor.Automation;

/// <summary>Where a Play-mode entity was and how it moved at one moment.</summary>
/// <param name="Time">Real seconds since the hold started.</param>
/// <param name="Position">The entity's world position.</param>
/// <param name="Velocity">The character controller's velocity from its last move, or the change in position since the last frame without one.</param>
/// <param name="IsGrounded">Whether its character controller stood on walkable ground; false without one.</param>
/// <param name="States">The current state of each state machine of the animator on or below it, by name, such as "Base Layer: Movement".</param>
public sealed record AutomationEntityMotionSample(
	float Time,
	float[] Position,
	float[] Velocity,
	bool IsGrounded,
	IReadOnlyList<string> States);

/// <summary>One time the followed entity left the ground and came back to it.</summary>
/// <param name="Start">Real seconds into the hold when it left the ground.</param>
/// <param name="Duration">Seconds in the air, or until the hold ended if it hadn't landed.</param>
/// <param name="Rise">How far it rose above where it left the ground, in metres.</param>
/// <param name="Drop">How far below where it left the ground it came down, in metres.</param>
public sealed record AutomationAirborneInterval(float Start, float Duration, float Rise, float Drop, bool Landed);

/// <param name="Frames">How many editor frames the hold spanned; every one was measured, not only the samples.</param>
/// <param name="HorizontalDistance">How far the entity got across the ground, start to end.</param>
/// <param name="SteadyHorizontalSpeed">The average horizontal speed over the second half of the hold, once speed has settled.</param>
/// <param name="MaxHorizontalSpeed">The fastest horizontal speed seen, from the character controller's velocity where the entity has one.</param>
/// <param name="StateChanges">Every change of the animator's current states, in order, with its time.</param>
public sealed record AutomationInputHoldResult(
	string EntityName,
	int Frames,
	float[] Start,
	float[] End,
	float HorizontalDistance,
	float SteadyHorizontalSpeed,
	float MaxHorizontalSpeed,
	float MinY,
	float MaxY,
	IReadOnlyList<AutomationAirborneInterval> Airborne,
	IReadOnlyList<string> StateChanges,
	IReadOnlyList<AutomationEntityMotionSample> Samples);

/// <summary>Holds gameplay input for a time in real time and follows an entity meanwhile, for validating player movement.</summary>
internal sealed partial class EditorRemoteAutomationController
{
	private const float MaxInputHoldSeconds = 120.0f;

	/// <summary>
	/// Presses <paramref name="bindings"/> through the gameplay input system, taps <paramref name="taps"/> at their
	/// times, follows <paramref name="entity"/> every frame for <paramref name="seconds"/> of real time, then releases
	/// everything it pressed.
	/// </summary>
	/// <param name="taps">Bindings pressed for one frame at a time into the hold, such as <c>KeySpace@1.0</c>.</param>
	/// <param name="entity">A persistent id or entity name in the Play-mode scene; null to follow nothing.</param>
	public async Task<AutomationInputHoldResult> HoldInputAsync(
		IReadOnlyList<string> bindings,
		IReadOnlyList<string> taps,
		float seconds,
		string? entity,
		float sampleInterval,
		CancellationToken cancellationToken)
	{
		if (seconds < 0.0f || seconds > MaxInputHoldSeconds)
		{
			throw new InvalidOperationException($"Hold for 0 to {MaxInputHoldSeconds} seconds.");
		}

		var held = bindings.Select(ParseButtonBinding).ToArray();
		var tapQueue = new Queue<(float Time, InputActionBinding Binding)>(taps.Select(ParseTap).OrderBy(tap => tap.Time));
		var follow = await Enqueue(() => StartInputHold(entity, held), cancellationToken).ConfigureAwait(false);
		var tracker = new InputHoldTracker(follow, sampleInterval);
		var releaseTaps = new List<InputActionBinding>();
		var clock = Stopwatch.StartNew();
		try
		{
			while (true)
			{
				var time = (float)clock.Elapsed.TotalSeconds;
				var finished = time >= seconds;
				var due = new List<InputActionBinding>();
				while (tapQueue.Count > 0 && tapQueue.Peek().Time <= time)
				{
					due.Add(tapQueue.Dequeue().Binding);
				}

				var release = releaseTaps.ToArray();
				releaseTaps.Clear();
				releaseTaps.AddRange(due);
				await Enqueue(() =>
				{
					foreach (var binding in release)
					{
						_inputSystem.SetButton(binding, false);
					}

					foreach (var binding in due)
					{
						_inputSystem.SetButton(binding, true);
					}

					tracker.Measure(time);
				}, cancellationToken).ConfigureAwait(false);

				if (finished && releaseTaps.Count == 0 && tapQueue.Count == 0) break;

				await Task.Delay(2, cancellationToken).ConfigureAwait(false);
			}
		}
		finally
		{
			await Enqueue(() =>
			{
				foreach (var binding in held.Concat(releaseTaps))
				{
					_inputSystem.SetButton(binding, false);
				}
			}, CancellationToken.None).ConfigureAwait(false);
		}

		return tracker.ToResult();
	}

	/// <summary>Where a Play-mode entity is and how it moves now, as one sample of <see cref="HoldInputAsync"/>.</summary>
	public Task<AutomationEntityMotionSample> GetEntityMotionAsync(string entity, CancellationToken cancellationToken) =>
		Enqueue(() =>
		{
			if (_playSession.RuntimeScene is not { } scene)
			{
				throw new InvalidOperationException("Entity motion is read in Play mode; enter Play mode first.");
			}

			var follow = new InputHoldFollow(scene.World, ResolvePlayModeEntity(scene, entity));
			var tracker = new InputHoldTracker(follow, 0.0f);
			tracker.Measure(0.0f);

			return tracker.ToResult().Samples[0];
		}, cancellationToken);

	private InputHoldFollow StartInputHold(string? entity, InputActionBinding[] held)
	{
		if (_playSession.State != EditorPlayState.Playing || _playSession.RuntimeScene is not { } scene)
		{
			throw new InvalidOperationException("Input is held in a running Play-mode scene; enter or resume Play mode first.");
		}

		var world = scene.World;
		var followed = default(Entity);
		if (string.IsNullOrWhiteSpace(entity) == false)
		{
			followed = ResolvePlayModeEntity(scene, entity);
		}

		foreach (var binding in held)
		{
			_inputSystem.SetButton(binding, true);
		}

		return new InputHoldFollow(world, followed);
	}

	/// <summary>A Play-mode entity by persistent id, or else by name; the first by name when several share it.</summary>
	private static Entity ResolvePlayModeEntity(EditorScene scene, string entity)
	{
		if (Guid.TryParse(entity, out var id))
		{
			if (scene.TryGetEntity(id, out var byId)) return byId;

			throw new InvalidOperationException($"Entity '{id:D}' was not found in the Play-mode scene.");
		}

		foreach (var entry in scene.World.View<NameComponent>())
		{
			if (string.Equals(entry.First.Name, entity, StringComparison.Ordinal)) return entry.Entity;
		}

		throw new InvalidOperationException($"No entity named '{entity}' in the Play-mode scene.");
	}

	private static InputActionBinding ParseButtonBinding(string binding)
	{
		if (Enum.TryParse<InputActionBinding>(binding, ignoreCase: true, out var parsed) == false ||
		    parsed == InputActionBinding.None)
		{
			throw new InvalidOperationException($"Unknown input button binding '{binding}'.");
		}

		return parsed;
	}

	private static (float Time, InputActionBinding Binding) ParseTap(string tap)
	{
		var parts = tap.Split('@', 2, StringSplitOptions.TrimEntries);
		if (parts.Length != 2 || float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var time) == false)
		{
			throw new InvalidOperationException($"'{tap}' is not binding@seconds, such as KeySpace@1.0.");
		}

		return (time, ParseButtonBinding(parts[0]));
	}

	private sealed record InputHoldFollow(World World, Entity Entity);

	/// <summary>Measures the followed entity every frame and keeps a sample every interval.</summary>
	private sealed class InputHoldTracker(InputHoldFollow follow, float sampleInterval)
	{
		private readonly List<AutomationEntityMotionSample> _samples = [];
		private readonly List<AutomationAirborneInterval> _airborne = [];
		private readonly List<string> _stateChanges = [];
		private Vector3 _start;
		private Vector3 _last;
		private float _lastTime;
		private float _nextSample;
		private int _frames;
		private float _minY = float.PositiveInfinity;
		private float _maxY = float.NegativeInfinity;
		private float _maxHorizontalSpeed;
		private readonly List<(float Time, Vector3 Position)> _track = [];
		private string _lastStates = string.Empty;
		private bool _wasGrounded = true;
		private float _airStart;
		private float _airStartY;
		private float _airMaxY;
		private float _airMinY;

		public void Measure(float time)
		{
			var world = follow.World;
			var entity = follow.Entity;
			if (entity.IsValid == false || world.IsAlive(entity) == false) return;

			var position = world.TryGetCurrentWorldMatrix(entity, out var matrix) ? matrix.Translation : Vector3.Zero;
			var grounded = false;
			Vector3 velocity;
			if (world.HasComponent<CharacterController>(entity))
			{
				var controller = world.GetComponent<CharacterController>(entity);
				grounded = controller.IsGrounded;
				velocity = controller.Velocity;
			}
			else
			{
				velocity = _frames > 0 && time > _lastTime ? (position - _last) / (time - _lastTime) : Vector3.Zero;
			}

			if (_frames == 0)
			{
				_start = position;
				_wasGrounded = grounded;
			}

			// Real time between two samples is not the frame's simulated time step, so a speed taken from positions
			// spikes; the controller's own velocity does not.
			if (_frames > 0 || world.HasComponent<CharacterController>(entity))
			{
				var horizontal = new Vector2(velocity.X, velocity.Z).Length();
				_maxHorizontalSpeed = MathF.Max(_maxHorizontalSpeed, horizontal);
			}

			TrackAirborne(time, position, grounded);
			var states = DescribeStates(world, entity);
			var joined = string.Join(", ", states);
			if (joined != _lastStates)
			{
				_stateChanges.Add($"{time:0.000}s {joined}");
				_lastStates = joined;
			}

			if (time >= _nextSample)
			{
				_samples.Add(new AutomationEntityMotionSample(time, ToArray(position), ToArray(velocity), grounded, states));
				_nextSample = time + MathF.Max(sampleInterval, 0.0f);
			}

			_track.Add((time, position));
			_minY = MathF.Min(_minY, position.Y);
			_maxY = MathF.Max(_maxY, position.Y);
			_last = position;
			_lastTime = time;
			_frames++;
		}

		public AutomationInputHoldResult ToResult()
		{
			if (_wasGrounded == false)
			{
				_airborne.Add(new AutomationAirborneInterval(_airStart, _lastTime - _airStart, _airMaxY - _airStartY, _airStartY - _airMinY, false));
			}

			var name = follow.Entity.IsValid && follow.World.HasComponent<NameComponent>(follow.Entity)
				? follow.World.GetComponent<NameComponent>(follow.Entity).Name
				: string.Empty;

			return new AutomationInputHoldResult(
				name,
				_frames,
				ToArray(_start),
				ToArray(_last),
				new Vector2(_last.X - _start.X, _last.Z - _start.Z).Length(),
				GetSteadySpeed(),
				_maxHorizontalSpeed,
				_frames > 0 ? _minY : 0.0f,
				_frames > 0 ? _maxY : 0.0f,
				_airborne,
				_stateChanges,
				_samples);
		}

		private void TrackAirborne(float time, Vector3 position, bool grounded)
		{
			if (_frames == 0) return;

			if (_wasGrounded && grounded == false)
			{
				_airStart = _lastTime;
				_airStartY = _last.Y;
				_airMaxY = position.Y;
				_airMinY = position.Y;
			}
			else if (grounded == false)
			{
				_airMaxY = MathF.Max(_airMaxY, position.Y);
				_airMinY = MathF.Min(_airMinY, position.Y);
			}
			else if (_wasGrounded == false)
			{
				_airMaxY = MathF.Max(_airMaxY, position.Y);
				_airMinY = MathF.Min(_airMinY, position.Y);
				_airborne.Add(new AutomationAirborneInterval(_airStart, time - _airStart, _airMaxY - _airStartY, _airStartY - _airMinY, true));
			}

			_wasGrounded = grounded;
		}

		private float GetSteadySpeed()
		{
			if (_track.Count < 2) return 0.0f;

			var half = _track[^1].Time * 0.5f;
			var first = _track.FindIndex(entry => entry.Time >= half);
			if (first < 0 || first >= _track.Count - 1) return 0.0f;

			var from = _track[first];
			var to = _track[^1];
			var duration = to.Time - from.Time;

			return duration > 0.0f
				? new Vector2(to.Position.X - from.Position.X, to.Position.Z - from.Position.Z).Length() / duration
				: 0.0f;
		}

		private static IReadOnlyList<string> DescribeStates(World world, Entity entity)
		{
			var rootMotion = new RootMotion();
			if (RootMotion.TryResolveAnimator(world, entity, ref rootMotion, out var animatorEntity) == false) return [];

			var instance = world.GetComponent<Animator>(animatorEntity).GraphInstance;
			if (instance is null) return [];

			var nodes = instance.Program.Nodes;
			var states = new List<string>();
			foreach (var inspection in instance.States)
			{
				var machine = Array.Find(nodes, node => node.Id == inspection.NodeId);
				if (machine is null) continue;

				var state = inspection.State >= 0 && inspection.State < machine.Inputs.Count
					? Array.Find(nodes, node => node.Id == machine.Inputs[inspection.State])?.Name
					: null;
				states.Add($"{machine.Name}: {state ?? inspection.State.ToString(CultureInfo.InvariantCulture)}");
			}

			return states;
		}

		private static float[] ToArray(Vector3 value) => [value.X, value.Y, value.Z];
	}
}
