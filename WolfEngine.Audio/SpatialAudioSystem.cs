using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Audio;

/// <summary>
/// Plays <see cref="AudioSource"/> components from their entities' positions, hears them from the
/// <see cref="AudioListener"/>, and pauses world sounds while the game world is paused.
/// </summary>
/// <remarks>
/// Register it after <see cref="TransformSystem"/>, so sources and the listener use this frame's transforms. It runs for
/// Game worlds whether or not they are paused, so it can see the pause start and end. With no listener it listens from
/// the first <see cref="Camera"/>, and with no camera from the world origin. Only one listener is heard at a time: with
/// several Game worlds, the last world updated sets it.
/// </remarks>
internal sealed class SpatialAudioSystem : IPreRender, IWorldRemovedListener
{
	// A jump faster than this between two frames is a teleport, not motion, and gets no Doppler shift.
	private const float MaximumPlausibleSpeed = 200.0f;

	// A loop starts within its maximum distance and stops a little beyond it, where it is silent, so that a listener on
	// the boundary doesn't restart it over and over.
	private const float ReleaseDistanceScale = 1.1f;

	private readonly IAudioService _audio;
	private readonly IAudioRuntime _runtime;
	private readonly WorldTag _tag;
	private readonly Dictionary<World, WorldAudio> _worlds = new();
	private readonly List<Entity> _removed = new();

	/// <param name="audio">Plays and moves the sources.</param>
	/// <param name="runtime">Hears them from the listener and follows the game pause; the same service as <paramref name="audio"/>.</param>
	/// <param name="tag">The worlds it runs for.</param>
	public SpatialAudioSystem(IAudioService audio, IAudioRuntime runtime, WorldTag tag = WorldTag.AnyGame)
	{
		_audio = audio ?? throw new ArgumentNullException(nameof(audio));
		_runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
		_tag = tag;
	}

	public WorldTag GetTag() => _tag;

	public void PreRender(float deltaTime, World world)
	{
		ArgumentNullException.ThrowIfNull(world);

		using var profile = Profiling.FrameProfiler.Instance.Measure("Spatial audio");

		if (_worlds.TryGetValue(world, out var state) == false)
		{
			state = new WorldAudio();
			_worlds.Add(world, state);
		}

		if (world.IsPaused != state.Paused)
		{
			state.Paused = world.IsPaused;
			_runtime.SetGamePaused(state.Paused);
		}

		UpdateListener(world, state, deltaTime);
		SyncSources(world, state, deltaTime);
	}

	public void OnWorldRemoved(World world)
	{
		if (_worlds.Remove(world, out var state) == false)
		{
			return;
		}

		foreach (var source in state.Sources.Values)
		{
			_audio.Stop(source.Handle);
		}

		if (state.Paused)
		{
			_runtime.SetGamePaused(false);
		}
	}

	private void UpdateListener(World world, WorldAudio state, float deltaTime)
	{
		var found = false;
		var matrix = Matrix4x4.Identity;
		foreach (var entry in world.View<AudioListener>())
		{
			if (TryGetWorldMatrix(world, entry.Entity, out matrix))
			{
				found = true;
				break;
			}
		}

		if (found == false)
		{
			foreach (var entry in world.View<Camera>())
			{
				if (TryGetWorldMatrix(world, entry.Entity, out matrix))
				{
					found = true;
					break;
				}
			}
		}

		var position = Vector3.Zero;
		var rotation = Quaternion.Identity;
		if (found && Matrix4x4.Decompose(matrix, out _, out var decomposedRotation, out var translation))
		{
			position = translation;
			rotation = decomposedRotation;
		}
		else if (found)
		{
			position = matrix.Translation;
		}

		var velocity = EstimateVelocity(state.HasListener, state.ListenerPosition, position, deltaTime);
		state.HasListener = true;
		state.ListenerPosition = position;
		_runtime.SetListener(new AudioListenerState(position, rotation, velocity));
	}

	private void SyncSources(World world, WorldAudio state, float deltaTime)
	{
		var frame = ++state.Frame;
		foreach (var entry in world.View<AudioSource>())
		{
			ref var component = ref entry.First;
			var entity = entry.Entity;
			var position = TryGetWorldMatrix(world, entity, out var matrix) ? matrix.Translation : Vector3.Zero;
			state.Sources.TryGetValue(entity, out var current);

			// A sound that is not looping ends by itself; let gameplay see that and play it again. A loop whose voice
			// another sound took keeps playing, and gets a voice again below.
			if (current.Active && _audio.TryGetVoiceState(current.Handle, out _) == false)
			{
				component.Handle = AudioPlaybackHandle.Invalid;
				if (component.Loop && current.Owner!.LostVoice)
				{
					current.Active = false;
				}
				else
				{
					current = default;
					component.Playing = false;
				}
			}

			var wanted = component.Playing && component.Clip.IsValid;
			if (current.Active && (wanted == false || current.AssetId != component.Clip.NodeId))
			{
				_audio.Stop(current.Handle, TimeSpan.FromSeconds(Math.Max(component.FadeOutSeconds, 0.0f)));
				current = default;
				component.Handle = AudioPlaybackHandle.Invalid;
			}

			if (wanted == false)
			{
				current = default;
			}

			var settings = component.GetSpatialSettings();

			// A loop nobody can hear holds no voice. Other sounds are short, and keep theirs so they end when they should.
			var audible = component.Loop == false || IsInEarshot(settings, position, state.ListenerPosition, current.Active);
			if (current.Active && audible == false)
			{
				_audio.Stop(current.Handle);
				current = default;
				component.Handle = AudioPlaybackHandle.Invalid;
			}

			if (wanted && audible && current.Active == false)
			{
				var owner = current.Owner ?? new AudioVoiceOwner();
				var handle = _audio.PlaySfx(component.Clip, new AudioPlaybackOptions
				{
					Owner = owner,
					Volume = component.Volume,
					Pitch = component.Pitch,
					Loop = component.Loop,
					Priority = component.Priority,
					Bus = component.Bus,
					FadeIn = TimeSpan.FromSeconds(Math.Max(component.FadeInSeconds, 0.0f)),
					Spatial = settings,
					Position = position,
					PausesWithGame = component.IgnoreGamePause == false
				});

				if (handle.IsValid)
				{
					current = new ActiveSource(handle, owner, component.Clip.NodeId, true, position, component.Volume, component.Pitch, settings, frame);
				}

				component.Handle = handle;
			}
			else if (current.Active)
			{
				var velocity = EstimateVelocity(true, current.Position, position, deltaTime);
				_audio.SetEmitter(current.Handle, position, velocity);
				if (current.Volume != component.Volume)
				{
					_audio.SetVolume(current.Handle, component.Volume);
					current.Volume = component.Volume;
				}

				if (current.Pitch != component.Pitch)
				{
					_audio.SetPitch(current.Handle, component.Pitch);
					current.Pitch = component.Pitch;
				}

				if (SameSettings(current.Settings, settings) == false)
				{
					_audio.SetSpatialSettings(current.Handle, settings);
					current.Settings = settings;
				}

				current.Position = position;
			}

			// A loop waiting for a voice is remembered, so it doesn't take one from an equal when it asks again.
			if (current.Active || current.Owner is { LostVoice: true })
			{
				current.SeenFrame = frame;
				state.Sources[entity] = current;
			}
			else
			{
				state.Sources.Remove(entity);
			}
		}

		_removed.Clear();
		foreach (var (entity, source) in state.Sources)
		{
			if (source.SeenFrame == frame)
			{
				continue;
			}

			// The component or its entity is gone or disabled; views skip both.
			_audio.Stop(source.Handle);
			_removed.Add(entity);
			if (world.IsAlive(entity) && world.HasComponent<AudioSource>(entity))
			{
				world.GetComponent<AudioSource>(entity).Handle = AudioPlaybackHandle.Invalid;
			}
		}

		for (var i = 0; i < _removed.Count; i++)
		{
			state.Sources.Remove(_removed[i]);
		}
	}

	private static bool IsInEarshot(in AudioSpatialSettings settings, Vector3 source, Vector3 listener, bool hasVoice)
	{
		// The part of a sound that is 2D is heard at any distance.
		if (settings.SpatialBlend < 1.0f) return true;

		var limit = AudioSpatializer.GetMaxDistance(settings);
		if (hasVoice)
		{
			limit *= ReleaseDistanceScale;
		}

		if (Vector3.Distance(source, listener) >= limit) return false;

		return true;
	}

	private static bool TryGetWorldMatrix(World world, Entity entity, out Matrix4x4 matrix)
	{
		if (world.HasComponent<WorldTransform>(entity))
		{
			matrix = world.GetComponent<WorldTransform>(entity).LocalToWorld;

			return true;
		}

		matrix = Matrix4x4.Identity;

		return false;
	}

	private static Vector3 EstimateVelocity(bool hasPrevious, Vector3 previous, Vector3 current, float deltaTime)
	{
		if (hasPrevious == false || deltaTime <= 0.0f || float.IsFinite(deltaTime) == false)
		{
			return Vector3.Zero;
		}

		var velocity = (current - previous) / deltaTime;
		if (velocity.Length() > MaximumPlausibleSpeed || float.IsFinite(velocity.LengthSquared()) == false)
		{
			return Vector3.Zero;
		}

		return velocity;
	}

	private static bool SameSettings(in AudioSpatialSettings a, in AudioSpatialSettings b)
	{
		return a.SpatialBlend == b.SpatialBlend &&
		       a.MinDistance == b.MinDistance &&
		       a.MaxDistance == b.MaxDistance &&
		       a.Falloff == b.Falloff &&
		       ReferenceEquals(a.FalloffCurve, b.FalloffCurve) &&
		       a.DopplerLevel == b.DopplerLevel;
	}

	private sealed class WorldAudio
	{
		public readonly Dictionary<Entity, ActiveSource> Sources = new();
		public long Frame;
		public bool Paused;
		public bool HasListener;
		public Vector3 ListenerPosition;
	}

	private record struct ActiveSource(
		AudioPlaybackHandle Handle,
		AudioVoiceOwner? Owner,
		Guid AssetId,
		bool Active,
		Vector3 Position,
		float Volume,
		float Pitch,
		AudioSpatialSettings Settings,
		long SeenFrame);
}
