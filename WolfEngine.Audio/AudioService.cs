using System.Collections.Concurrent;
using System.Numerics;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Audio;

/// <summary>A mixer bus. Each bus has its own volume, so players can set them separately, and can be stopped as a whole.</summary>
public enum AudioBus
{
	Sfx,
	Music,

	/// <summary>Environmental loops such as wind, rivers and crowds.</summary>
	Ambient
}

internal static class AudioBuses
{
	public const int Count = 3;

	public static int ToIndex(AudioBus bus)
	{
		var index = (int)bus;
		if (index < 0 || index >= Count)
		{
			return (int)AudioBus.Sfx;
		}

		return index;
	}
}

public readonly record struct AudioPlaybackHandle(int Slot, uint Generation)
{
	public static AudioPlaybackHandle Invalid { get; } = new(-1, 0);
	public bool IsValid => Slot >= 0 && Generation != 0;
}

public sealed class AudioPlaybackOptions
{
	/// <summary>In decibels; 0 plays the clip as authored. See <see cref="AudioVolume"/>.</summary>
	public float Volume { get; set; }

	public float Pitch { get; set; } = 1.0f;
	public bool Loop { get; set; }
	public int Priority { get; set; } = 128;

	/// <summary>The bus the sound plays on. <see cref="AudioBus.Music"/> works too, but only <see cref="IAudioService.PlayMusic"/> uses the reserved music voices.</summary>
	public AudioBus Bus { get; set; } = AudioBus.Sfx;

	/// <summary>Ramps the sound up from silence over this time. Zero starts it at full volume.</summary>
	public TimeSpan FadeIn { get; set; }

	/// <summary>Makes the sound positional, heard from <see cref="Position"/>. Null plays it in 2D.</summary>
	public AudioSpatialSettings? Spatial { get; set; }

	/// <summary>Where a positional sound is, in world space. Move it later with <see cref="IAudioService.SetEmitter"/>.</summary>
	public Vector3 Position { get; set; }

	/// <summary>The sound's velocity in metres per second, for the Doppler effect.</summary>
	public Vector3 Velocity { get; set; }

	/// <summary>
	/// Pauses the sound while the game world is paused, as world sounds should. Leave it off for menu sounds, which must
	/// play while the game is paused.
	/// </summary>
	public bool PausesWithGame { get; set; }

	/// <summary>
	/// Keeps the sound playing when a scene load replaces the scene, such as a stinger that plays through a loading
	/// transition. Stopping Play mode and quitting still stop it.
	/// </summary>
	public bool PersistsAcrossScenes { get; set; }

	/// <summary>Who to tell when another sound takes the voice. Set for the sources of <see cref="SpatialAudioSystem"/>.</summary>
	internal AudioVoiceOwner? Owner { get; set; }
}

/// <summary>Lets whoever started a sound tell a voice that was taken from one that ended or was stopped.</summary>
internal sealed class AudioVoiceOwner
{
	/// <summary>
	/// Another sound took the voice. A sound started again for this owner only takes a voice from one with a lower
	/// priority, so that sounds of equal priority don't keep taking each other's.
	/// </summary>
	public bool LostVoice { get; set; }
}

public sealed class AudioMusicOptions
{
	/// <summary>In decibels; 0 plays the clip as authored. See <see cref="AudioVolume"/>.</summary>
	public float Volume { get; set; }

	public float Pitch { get; set; } = 1.0f;
	public bool Loop { get; set; } = true;
	public TimeSpan CrossfadeDuration { get; set; } = TimeSpan.FromSeconds(1);
}

/// <summary>What a voice is doing, as the audio thread last mixed it.</summary>
public readonly record struct AudioVoiceState
{
	public AudioBus Bus { get; init; }

	/// <summary>False while it waits to start or is paused.</summary>
	public bool IsPlaying { get; init; }

	/// <summary>Paused by <see cref="IAudioService.Pause"/>, by the host pausing all audio, or by the game pause.</summary>
	public bool IsPaused { get; init; }

	public bool IsSpatial { get; init; }

	/// <summary>The volume gameplay set, in decibels, before fades and distance.</summary>
	public float Volume { get; init; }

	/// <summary>The fade envelope, from 0 to 1.</summary>
	public float Fade { get; init; }

	/// <summary>Linear volume multiplier from distance and spatial blend; 1 for 2D sounds.</summary>
	public float SpatialGain { get; init; }

	/// <summary>
	/// The volume the voice is mixed at, in decibels: <see cref="Volume"/> with <see cref="Fade"/> and
	/// <see cref="SpatialGain"/> applied, before bus and master volume.
	/// </summary>
	public float EffectiveVolume { get; init; }

	/// <summary>From -1, fully left, to 1, fully right.</summary>
	public float Pan { get; init; }

	/// <summary>The pitch the voice plays at, including the Doppler shift.</summary>
	public float Pitch { get; init; }

	/// <summary>From the listener to a positional sound, in metres; 0 for 2D sounds.</summary>
	public float Distance { get; init; }

	public Vector3 Position { get; init; }
}

internal interface IAudioContentProvider
{
	AudioContentStream Open(Guid assetId);
}

public interface IAudioService
{
	bool IsAvailable { get; }
	AudioPlaybackHandle PlaySfx(AssetRef<AudioClip> clip, AudioPlaybackOptions? options = null);
	AudioPlaybackHandle PlayMusic(AssetRef<AudioClip> clip, AudioMusicOptions? options = null);
	void Stop(AudioPlaybackHandle handle);
	void Pause(AudioPlaybackHandle handle);
	void Resume(AudioPlaybackHandle handle);
	bool IsPlaying(AudioPlaybackHandle handle);

	/// <summary>Sets the sound's volume, in decibels. See <see cref="AudioVolume"/>.</summary>
	void SetVolume(AudioPlaybackHandle handle, float volume);

	void SetPitch(AudioPlaybackHandle handle, float pitch);
	void StopMusic(TimeSpan? fadeDuration = null);
	void StopBus(AudioBus bus);

	/// <summary>Sets a bus's volume, in decibels. See <see cref="AudioVolume"/>.</summary>
	void SetBusVolume(AudioBus bus, float volume);

	/// <summary>Sets the volume of everything, in decibels. See <see cref="AudioVolume"/>.</summary>
	void SetMasterVolume(float volume);

	Task PreloadAsync(AssetRef<AudioClip> clip, CancellationToken cancellationToken = default);
	void Unload(AssetRef<AudioClip> clip);

	/// <summary>
	/// Real time that keeps running while the game is paused, for timers such as a music director's silences. It stops
	/// only while the host pauses all audio, as the editor does when it pauses Play mode.
	/// </summary>
	AudioClock Clock => AudioClock.Shared;

	/// <summary>Fades the sound out over <paramref name="fadeOut"/>, then stops it.</summary>
	void Stop(AudioPlaybackHandle handle, TimeSpan fadeOut) => Stop(handle);

	/// <summary>Ramps the sound's volume to <paramref name="volume"/>, in decibels, over <paramref name="duration"/>.</summary>
	void SetVolume(AudioPlaybackHandle handle, float volume, TimeSpan duration) => SetVolume(handle, volume);

	/// <summary>Moves a positional sound. Ignored for 2D sounds and stale handles.</summary>
	void SetEmitter(AudioPlaybackHandle handle, Vector3 position, Vector3 velocity)
	{
	}

	/// <summary>Changes how a sound is placed in the world. A 2D sound becomes positional.</summary>
	void SetSpatialSettings(AudioPlaybackHandle handle, in AudioSpatialSettings settings)
	{
	}

	/// <summary>The voice's mix as of the audio thread's last update. False once the handle is stale.</summary>
	bool TryGetVoiceState(AudioPlaybackHandle handle, out AudioVoiceState state)
	{
		state = default;

		return false;
	}
}

/// <summary>
/// The host side of the audio service: the editor, the runtime and <see cref="SpatialAudioSystem"/> drive the mixer
/// through it, while gameplay plays sounds through <see cref="IAudioService"/>. Both resolve to the same
/// <see cref="AudioService"/>.
/// </summary>
internal interface IAudioRuntime
{
	// Retained for host loop integration. Audio timing and cleanup are owned by the audio thread.
	void Update(float deltaTime);

	/// <summary>Where positional sounds are heard from. <see cref="SpatialAudioSystem"/> sets it from the <see cref="AudioListener"/> each frame.</summary>
	void SetListener(in AudioListenerState listener);

	/// <summary>Pauses or resumes every sound played with <see cref="AudioPlaybackOptions.PausesWithGame"/>. <see cref="SpatialAudioSystem"/> follows the game world's pause.</summary>
	void SetGamePaused(bool paused);

	/// <summary>Pauses every voice and the <see cref="AudioClock"/>, as when the editor pauses Play mode.</summary>
	void PauseAll();

	/// <summary>Undoes <see cref="PauseAll"/>. Voices paused for another reason stay paused.</summary>
	void ResumeAll();

	/// <summary>Releases every voice and ends a <see cref="PauseAll"/>.</summary>
	void StopAll();

	/// <summary>
	/// Releases the voices that belong to the scene being replaced: positional sounds, and 2D sounds on the
	/// <see cref="AudioBus.Sfx"/> and <see cref="AudioBus.Ambient"/> buses. 2D sounds on the <see cref="AudioBus.Music"/>
	/// bus, including <see cref="IAudioService.PlayMusic"/>, and sounds played with
	/// <see cref="AudioPlaybackOptions.PersistsAcrossScenes"/> keep playing, so music carries on through a scene change.
	/// Only voices that exist when it is called are released, never sounds the next scene starts after it. A
	/// <see cref="PauseAll"/> stays in effect.
	/// </summary>
	void StopSceneAudio();
}

/// <summary>
/// Internal boundary that keeps hardware and native calls on the audio thread. Its volumes are linear multipliers.
/// </summary>
internal interface IAudioBackend : IDisposable
{
	IAudioBackendVoice CreateVoice(AudioContentStream content, AudioBus bus, bool loop, float volume, float pitch);
	void SetBusVolume(AudioBus bus, float volume);
	void SetMasterVolume(float volume);
}

internal interface IAudioBackendVoice : IDisposable
{
	bool IsFinished { get; }
	void Start();
	void Pause();
	void SetVolume(float volume);
	void SetPitch(float pitch);
	void SetPan(float pan);
}

/// <summary>
/// Thread-owned MiniAudio mixer. Public methods never call MiniAudio directly: they queue work for the audio thread,
/// which also runs fades, positional attenuation and panning, and releases finished voices.
/// </summary>
internal sealed class AudioService : IAudioService, IAudioRuntime, IDisposable
{
	public const int DefaultVoiceCount = 128;
	private const int ReservedMusicVoices = 2;
	private const int Empty = 0;
	private const int Pending = 1;
	private const int Playing = 2;
	private const int Paused = 3;
	private const float MaximumTickSeconds = 0.25f;
	private const float VolumeEpsilon = 0.0005f;
	private const float PanEpsilon = 0.001f;
	private const float PitchEpsilon = 0.0005f;

	private readonly object _slotsLock = new();
	private readonly IAudioContentProvider _content;
	private readonly VoiceSlot[] _voices;
	private readonly Dictionary<Guid, byte[]> _preloaded = [];
	private readonly ConcurrentQueue<Action> _commands = new();
	private readonly AutoResetEvent _commandSignal = new(false);
	private readonly ManualResetEventSlim _started = new(false);
	private readonly Thread _thread;
	private readonly Func<IAudioBackend> _backendFactory;
	private readonly AudioClock _clock;
	private readonly List<(VoiceSlot Slot, uint Generation)> _finished = new();
	private volatile bool _acceptingCommands = true;
	private volatile bool _available;
	private IAudioBackend? _engine;
	private AudioPlaybackHandle _currentMusic = AudioPlaybackHandle.Invalid;
	private AudioPlaybackHandle _outgoingMusic = AudioPlaybackHandle.Invalid;
	private AudioListenerState _listener = AudioListenerState.Origin;
	private bool _gamePaused;
	private TimeSpan _lastTick;

	public AudioService(IAudioContentProvider content, int voiceCount = DefaultVoiceCount)
		: this(content, voiceCount, static () => new MiniAudioEngine(), TimeProvider.System)
	{
	}

	internal AudioService(IAudioContentProvider content, int voiceCount, Func<IAudioBackend> backendFactory)
		: this(content, voiceCount, backendFactory, TimeProvider.System)
	{
	}

	internal AudioService(IAudioContentProvider content, int voiceCount, Func<IAudioBackend> backendFactory, TimeProvider time)
	{
		_content = content ?? throw new ArgumentNullException(nameof(content));
		_backendFactory = backendFactory ?? throw new ArgumentNullException(nameof(backendFactory));
		if (voiceCount < ReservedMusicVoices + 1)
		{
			throw new ArgumentOutOfRangeException(nameof(voiceCount));
		}

		_clock = new AudioClock(time ?? throw new ArgumentNullException(nameof(time)));
		_voices = Enumerable.Range(0, voiceCount).Select(_ => new VoiceSlot()).ToArray();
		_thread = new Thread(AudioLoop)
		{
			IsBackground = true,
			Name = "WolfEngine Audio"
		};
		_thread.Start();
		_started.Wait();
	}

	public bool IsAvailable => _available && _acceptingCommands;

	public AudioClock Clock => _clock;

	public AudioPlaybackHandle PlaySfx(AssetRef<AudioClip> clip, AudioPlaybackOptions? options = null)
	{
		options ??= new AudioPlaybackOptions();
		var request = new VoiceRequest(
			clip.NodeId,
			options.Bus,
			options.Volume,
			options.Pitch,
			options.Loop,
			options.Priority,
			ReservedMusic: false,
			FadeInSeconds: ToSeconds(options.FadeIn),
			options.Spatial,
			options.Position,
			options.Velocity,
			options.PausesWithGame,
			options.PersistsAcrossScenes,
			options.Owner);

		return ReserveAndQueue(request, TimeSpan.Zero);
	}

	public AudioPlaybackHandle PlayMusic(AssetRef<AudioClip> clip, AudioMusicOptions? options = null)
	{
		options ??= new AudioMusicOptions();
		var request = new VoiceRequest(
			clip.NodeId,
			AudioBus.Music,
			options.Volume,
			options.Pitch,
			options.Loop,
			int.MaxValue,
			ReservedMusic: true,
			FadeInSeconds: 0.0f,
			Spatial: null,
			Vector3.Zero,
			Vector3.Zero,
			PausesWithGame: false,
			PersistsAcrossScenes: false,
			Owner: null);

		return ReserveAndQueue(request, options.CrossfadeDuration);
	}

	public void Stop(AudioPlaybackHandle handle)
	{
		Enqueue(() => StopOnAudioThread(handle));
	}

	public void Stop(AudioPlaybackHandle handle, TimeSpan fadeOut)
	{
		var seconds = ToSeconds(fadeOut);
		if (seconds <= 0.0f)
		{
			Stop(handle);

			return;
		}

		Enqueue(() =>
		{
			if (TryGet(handle, out var slot))
			{
				FadeOutAndStop(slot, seconds);
			}
		});
	}

	public void Pause(AudioPlaybackHandle handle)
	{
		Enqueue(() =>
		{
			if (TryGet(handle, out var slot))
			{
				SetPauseFlag(slot, PauseFlags.User, true);
			}
		});
	}

	public void Resume(AudioPlaybackHandle handle)
	{
		Enqueue(() =>
		{
			if (TryGet(handle, out var slot))
			{
				SetPauseFlag(slot, PauseFlags.User, false);
			}
		});
	}

	public bool IsPlaying(AudioPlaybackHandle handle)
	{
		return TryGet(handle, out var slot) && Volatile.Read(ref slot.State) == Playing;
	}

	public void SetVolume(AudioPlaybackHandle handle, float volume)
	{
		SetVolume(handle, volume, TimeSpan.Zero);
	}

	public void SetVolume(AudioPlaybackHandle handle, float volume, TimeSpan duration)
	{
		var target = AudioVolume.ToGain(volume);
		var seconds = ToSeconds(duration);
		Enqueue(() =>
		{
			if (TryGet(handle, out var slot) == false)
			{
				return;
			}

			lock (_slotsLock)
			{
				slot.Volume.StartRamp(target, seconds);
			}

			ApplyMix(slot);
		});
	}

	public void SetPitch(AudioPlaybackHandle handle, float pitch)
	{
		var target = ClampPitch(pitch);
		Enqueue(() =>
		{
			if (TryGet(handle, out var slot) == false)
			{
				return;
			}

			lock (_slotsLock)
			{
				slot.Pitch = target;
			}

			ApplyMix(slot);
		});
	}

	public void SetListener(in AudioListenerState listener)
	{
		lock (_slotsLock)
		{
			_listener = listener;
		}
	}

	public void SetEmitter(AudioPlaybackHandle handle, Vector3 position, Vector3 velocity)
	{
		lock (_slotsLock)
		{
			if (TryGet(handle, out var slot) == false || slot.Spatial is null)
			{
				return;
			}

			slot.Position = position;
			slot.Velocity = velocity;
		}
	}

	public void SetSpatialSettings(AudioPlaybackHandle handle, in AudioSpatialSettings settings)
	{
		lock (_slotsLock)
		{
			if (TryGet(handle, out var slot))
			{
				slot.Spatial = settings;
			}
		}
	}

	public void SetGamePaused(bool paused)
	{
		Enqueue(() =>
		{
			if (_gamePaused == paused)
			{
				return;
			}

			_gamePaused = paused;
			foreach (var slot in _voices)
			{
				if (slot.PausesWithGame && Volatile.Read(ref slot.State) != Empty)
				{
					SetPauseFlag(slot, PauseFlags.Game, paused);
				}
			}
		});
	}

	public bool TryGetVoiceState(AudioPlaybackHandle handle, out AudioVoiceState state)
	{
		lock (_slotsLock)
		{
			if (TryGet(handle, out var slot) == false)
			{
				state = default;

				return false;
			}

			var stateValue = Volatile.Read(ref slot.State);
			state = new AudioVoiceState
			{
				Bus = slot.Bus,
				IsPlaying = stateValue == Playing,
				IsPaused = slot.Pause != PauseFlags.None,
				IsSpatial = slot.Spatial is not null,
				Volume = AudioVolume.FromGain(slot.Volume.Current),
				Fade = slot.Fade.Current,
				SpatialGain = slot.SpatialGain,
				EffectiveVolume = AudioVolume.FromGain(slot.AppliedVolume),
				Pan = slot.AppliedPan,
				Pitch = slot.AppliedPitch,
				Distance = slot.Distance,
				Position = slot.Position
			};

			return true;
		}
	}

	public void StopMusic(TimeSpan? fadeDuration = null)
	{
		var seconds = ToSeconds(fadeDuration ?? TimeSpan.Zero);
		Enqueue(() => StopMusicOnAudioThread(seconds));
	}

	public void StopBus(AudioBus bus)
	{
		Enqueue(() =>
		{
			foreach (var slot in _voices)
			{
				if (slot.Bus == bus && Volatile.Read(ref slot.State) != Empty)
				{
					Release(slot);
				}
			}
		});
	}

	public void SetBusVolume(AudioBus bus, float volume)
	{
		Enqueue(() => _engine?.SetBusVolume(bus, AudioVolume.ToGain(volume)));
	}

	public void SetMasterVolume(float volume)
	{
		Enqueue(() => _engine?.SetMasterVolume(AudioVolume.ToGain(volume)));
	}

	public void Update(float deltaTime)
	{
		// The dedicated loop owns cleanup and fades.
	}

	public void PauseAll()
	{
		// At once, so timers stop with the caller's pause rather than when the audio thread gets to it.
		_clock.Pause();
		Enqueue(() =>
		{
			foreach (var slot in _voices)
			{
				if (Volatile.Read(ref slot.State) != Empty)
				{
					SetPauseFlag(slot, PauseFlags.Host, true);
				}
			}
		});
	}

	public void ResumeAll()
	{
		_clock.Resume();
		Enqueue(() =>
		{
			foreach (var slot in _voices)
			{
				if (Volatile.Read(ref slot.State) != Empty)
				{
					SetPauseFlag(slot, PauseFlags.Host, false);
				}
			}
		});
	}

	public void StopAll()
	{
		// Nothing is left to be paused, so a host pause ends here too. The editor stops Play mode from paused with
		// StopAll alone, and a clock left paused would freeze fades and one-shot lifetimes in the next session.
		_clock.Resume();
		Enqueue(() =>
		{
			foreach (var slot in _voices)
			{
				Release(slot);
			}

			_currentMusic = AudioPlaybackHandle.Invalid;
			_outgoingMusic = AudioPlaybackHandle.Invalid;
			_gamePaused = false;
		});
	}

	public void StopSceneAudio()
	{
		// Chosen now rather than when the audio thread gets to it, so a sound the next scene starts in between is kept.
		var handles = new List<AudioPlaybackHandle>();
		lock (_slotsLock)
		{
			for (var index = 0; index < _voices.Length; index++)
			{
				var slot = _voices[index];
				if (Volatile.Read(ref slot.State) != Empty &&
				    BelongsToScene(slot))
				{
					handles.Add(new AudioPlaybackHandle(index, slot.Generation));
				}
			}
		}

		if (handles.Count == 0)
		{
			return;
		}

		Enqueue(() =>
		{
			foreach (var handle in handles)
			{
				StopOnAudioThread(handle);
			}
		});
	}

	public async Task PreloadAsync(AssetRef<AudioClip> clip, CancellationToken cancellationToken = default)
	{
		if (clip.NodeId == Guid.Empty) return;

		lock (_slotsLock)
		{
			if (_preloaded.ContainsKey(clip.NodeId))
			{
				return;
			}
		}

		var bytes = await Task.Run<byte[]?>(() =>
		{
			using var opened = _content.Open(clip.NodeId);
			// Streaming assets intentionally remain range-backed; preloading them would defeat music streaming.
			if (opened.Header.StorageMode != AudioStorageMode.Predecoded)
			{
				return null;
			}

			using var artifact = new MemoryStream();
			AudioArtifact.WriteTo(artifact, opened.Header, opened.Payload);

			return artifact.ToArray();
		}, cancellationToken).ConfigureAwait(false);

		if (bytes is not null)
		{
			lock (_slotsLock)
			{
				_preloaded[clip.NodeId] = bytes;
			}
		}
	}

	public void Unload(AssetRef<AudioClip> clip)
	{
		lock (_slotsLock)
		{
			_preloaded.Remove(clip.NodeId);
		}
	}

	public void Dispose()
	{
		if (_acceptingCommands == false) return;

		_acceptingCommands = false;
		_commandSignal.Set();
		_thread.Join();
		_commandSignal.Dispose();
		_started.Dispose();
	}

	private AudioPlaybackHandle ReserveAndQueue(VoiceRequest request, TimeSpan crossfade)
	{
		if (IsAvailable == false || request.AssetId == Guid.Empty) return AudioPlaybackHandle.Invalid;

		AudioPlaybackHandle handle;
		lock (_slotsLock)
		{
			var index = FindSlot(request);
			if (index < 0)
			{
				return AudioPlaybackHandle.Invalid;
			}

			var slot = _voices[index];
			if (Volatile.Read(ref slot.State) != Empty && slot.Owner is { } loser)
			{
				loser.LostVoice = true;
			}

			slot.Owner = request.Owner;
			if (request.Owner is not null)
			{
				request.Owner.LostVoice = false;
			}

			slot.Generation = NextGeneration(slot.Generation);
			slot.AssetId = request.AssetId;
			slot.Bus = Enum.IsDefined(request.Bus) ? request.Bus : AudioBus.Sfx;
			slot.Priority = request.Priority;
			slot.Volume = new Ramp(AudioVolume.ToGain(request.Volume));
			slot.Fade = new Ramp(1.0f);
			slot.Pitch = ClampPitch(request.Pitch);
			slot.Loop = request.Loop;
			slot.Sequence = DateTime.UtcNow.Ticks;
			slot.FadeInSeconds = request.FadeInSeconds;
			slot.StopWhenFaded = false;
			slot.Spatial = request.Spatial;
			slot.Position = request.Position;
			slot.Velocity = request.Velocity;
			slot.PausesWithGame = request.PausesWithGame;
			slot.PersistsAcrossScenes = request.PersistsAcrossScenes;
			slot.Pause = PauseFlags.None;
			slot.DurationSeconds = 0.0;
			slot.PlayedSeconds = 0.0;
			slot.SpatialGain = 1.0f;
			slot.Distance = 0.0f;
			slot.AppliedVolume = 0.0f;
			slot.AppliedPan = 0.0f;
			slot.AppliedPitch = slot.Pitch;
			Volatile.Write(ref slot.State, Pending);
			handle = new AudioPlaybackHandle(index, slot.Generation);
		}

		Enqueue(() => StartOnAudioThread(handle, request.ReservedMusic, crossfade));

		return handle;
	}

	private void StartOnAudioThread(AudioPlaybackHandle handle, bool music, TimeSpan crossfade)
	{
		if (TryGet(handle, out var slot) == false || Volatile.Read(ref slot.State) != Pending || _engine is null)
		{
			return;
		}

		// Releases a stolen voice after its handle was invalidated by reservation.
		ReleaseNativeOnly(slot);
		try
		{
			AudioContentStream content;
			lock (_slotsLock)
			{
				content = _preloaded.TryGetValue(slot.AssetId, out var cached)
					? AudioArtifact.Open(new MemoryStream(cached, writable: false))
					: _content.Open(slot.AssetId);
			}

			var crossfadeSeconds = ToSeconds(crossfade);
			var fadeInSeconds = slot.FadeInSeconds;
			if (music && crossfadeSeconds > 0.0f && IsHandleActive(_currentMusic))
			{
				fadeInSeconds = crossfadeSeconds;
			}

			PauseFlags pause;
			lock (_slotsLock)
			{
				if (fadeInSeconds > 0.0f)
				{
					slot.Fade = new Ramp(0.0f);
					slot.Fade.StartRamp(1.0f, fadeInSeconds);
				}

				if (slot.PausesWithGame && _gamePaused)
				{
					slot.Pause |= PauseFlags.Game;
				}

				pause = slot.Pause;
				ComputeSpatialUnlocked(slot, _listener);
			}

			var mix = ComputeMix(slot);
			slot.Native = _engine.CreateVoice(content, slot.Bus, slot.Loop, mix.Volume, mix.Pitch);
			slot.Native.SetPan(mix.Pan);
			StoreApplied(slot, mix);

			// Do not poll ma_sound_at_end immediately after start. With a custom streaming data source it can report
			// completion before the mixer has consumed its first buffer, which truncates one-shots to a chirp. Cooking
			// records duration, so the time the voice has played is a stable lifetime source for non-looping voices.
			slot.DurationSeconds = slot.Loop ? 0.0 : Math.Max(content.Header.DurationSeconds, 0.0);
			if (pause == PauseFlags.None)
			{
				slot.Native.Start();
				Volatile.Write(ref slot.State, Playing);
			}
			else
			{
				Volatile.Write(ref slot.State, Paused);
			}

			if (music)
			{
				BeginMusicCrossfade(handle, crossfadeSeconds);
			}
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"Failed to play audio asset '{slot.AssetId:D}': {ex.Message}");
			Release(slot, handle.Generation);
		}
	}

	private void BeginMusicCrossfade(AudioPlaybackHandle next, float seconds)
	{
		if (IsHandleActive(_outgoingMusic))
		{
			StopOnAudioThread(_outgoingMusic);
		}

		var previous = IsHandleActive(_currentMusic) ? _currentMusic : AudioPlaybackHandle.Invalid;
		_currentMusic = next;
		_outgoingMusic = AudioPlaybackHandle.Invalid;
		if (TryGet(previous, out var outgoing) == false)
		{
			return;
		}

		if (seconds <= 0.0f)
		{
			StopOnAudioThread(previous);

			return;
		}

		_outgoingMusic = previous;
		FadeOutAndStop(outgoing, seconds);
	}

	private void StopMusicOnAudioThread(float fadeSeconds)
	{
		if (TryGet(_currentMusic, out var slot) == false)
		{
			_currentMusic = AudioPlaybackHandle.Invalid;

			return;
		}

		if (fadeSeconds <= 0.0f)
		{
			StopOnAudioThread(_currentMusic);
		}
		else
		{
			FadeOutAndStop(slot, fadeSeconds);
		}

		_currentMusic = AudioPlaybackHandle.Invalid;
	}

	private void FadeOutAndStop(VoiceSlot slot, float seconds)
	{
		lock (_slotsLock)
		{
			slot.Fade.StartRamp(0.0f, seconds);
			slot.StopWhenFaded = true;
		}
	}

	/// <summary>Whether <see cref="StopSceneAudio"/> releases the slot's voice. Call it holding <see cref="_slotsLock"/>.</summary>
	private static bool BelongsToScene(VoiceSlot slot)
	{
		if (slot.PersistsAcrossScenes)
		{
			return false;
		}

		return slot.Spatial is not null ||
		       slot.Bus != AudioBus.Music;
	}

	private void StopOnAudioThread(AudioPlaybackHandle handle)
	{
		if (TryGet(handle, out var slot))
		{
			Release(slot, handle.Generation);
		}

		if (_currentMusic == handle)
		{
			_currentMusic = AudioPlaybackHandle.Invalid;
		}

		if (_outgoingMusic == handle)
		{
			_outgoingMusic = AudioPlaybackHandle.Invalid;
		}
	}

	private void SetPauseFlag(VoiceSlot slot, PauseFlags flag, bool set)
	{
		PauseFlags pause;
		lock (_slotsLock)
		{
			slot.Pause = set ? slot.Pause | flag : slot.Pause & ~flag;
			pause = slot.Pause;
		}

		var state = Volatile.Read(ref slot.State);
		if (slot.Native is null || state == Empty || state == Pending)
		{
			// A voice that hasn't started yet picks its flags up when it does.
			return;
		}

		if (pause == PauseFlags.None && state == Paused)
		{
			slot.Native.Start();
			Volatile.Write(ref slot.State, Playing);
		}
		else if (pause != PauseFlags.None && state == Playing)
		{
			slot.Native.Pause();
			Volatile.Write(ref slot.State, Paused);
		}
	}

	private void AudioLoop()
	{
		try
		{
			_engine = _backendFactory();
			_available = true;
		}
		catch (Exception ex)
		{
			Console.Error.WriteLine($"Audio output is unavailable: {ex.Message}");
		}
		finally
		{
			_lastTick = _clock.Now;
			_started.Set();
		}

		while (_acceptingCommands)
		{
			_commandSignal.WaitOne(5);
			while (_commands.TryDequeue(out var command))
			{
				command();
			}

			TickOnAudioThread();
		}

		while (_commands.TryDequeue(out var command))
		{
			command();
		}

		foreach (var slot in _voices)
		{
			Release(slot);
		}

		_engine?.Dispose();
		_available = false;
	}

	private void TickOnAudioThread()
	{
		var now = _clock.Now;
		var deltaSeconds = (float)Math.Clamp((now - _lastTick).TotalSeconds, 0.0, MaximumTickSeconds);
		_lastTick = now;

		_finished.Clear();
		lock (_slotsLock)
		{
			var listener = _listener;
			foreach (var slot in _voices)
			{
				var state = Volatile.Read(ref slot.State);
				if (slot.Native is null || (state != Playing && state != Paused))
				{
					continue;
				}

				var playing = slot.Pause == PauseFlags.None;
				if (playing)
				{
					slot.Volume.Advance(deltaSeconds);
					slot.Fade.Advance(deltaSeconds);
				}

				ComputeSpatialUnlocked(slot, listener);
				var mix = ComputeMix(slot);
				ApplyMixUnlocked(slot, mix);

				if (playing)
				{
					slot.PlayedSeconds += deltaSeconds * mix.Pitch;
				}

				var fadedOut = slot.StopWhenFaded && slot.Fade.IsRamping == false;
				var ended = slot.Loop == false && slot.DurationSeconds > 0.0 && slot.PlayedSeconds >= slot.DurationSeconds;
				if (fadedOut || ended)
				{
					_finished.Add((slot, slot.Generation));
				}
			}
		}

		for (var i = 0; i < _finished.Count; i++)
		{
			Release(_finished[i].Slot, _finished[i].Generation);
		}

		_finished.Clear();
	}

	private void ApplyMix(VoiceSlot slot)
	{
		lock (_slotsLock)
		{
			ComputeSpatialUnlocked(slot, _listener);
			ApplyMixUnlocked(slot, ComputeMix(slot));
		}
	}

	private static void ComputeSpatialUnlocked(VoiceSlot slot, in AudioListenerState listener)
	{
		if (slot.Spatial is not { } spatial)
		{
			slot.SpatialGain = 1.0f;
			slot.SpatialPan = 0.0f;
			slot.SpatialPitch = 1.0f;
			slot.Distance = 0.0f;

			return;
		}

		var result = AudioSpatializer.Compute(slot.Position, slot.Velocity, spatial, listener);
		slot.SpatialGain = result.Gain;
		slot.SpatialPan = result.Pan;
		slot.SpatialPitch = result.PitchFactor;
		slot.Distance = result.Distance;
	}

	private static Mix ComputeMix(VoiceSlot slot)
	{
		var volume = slot.Volume.Current * slot.Fade.Current * slot.SpatialGain;
		var pitch = ClampPitch(slot.Pitch * slot.SpatialPitch);

		return new Mix(volume, slot.SpatialPan, pitch);
	}

	private static void ApplyMixUnlocked(VoiceSlot slot, Mix mix)
	{
		var native = slot.Native;
		if (native is null)
		{
			return;
		}

		if (MathF.Abs(mix.Volume - slot.AppliedVolume) > VolumeEpsilon)
		{
			native.SetVolume(mix.Volume);
			slot.AppliedVolume = mix.Volume;
		}

		if (MathF.Abs(mix.Pan - slot.AppliedPan) > PanEpsilon)
		{
			native.SetPan(mix.Pan);
			slot.AppliedPan = mix.Pan;
		}

		if (MathF.Abs(mix.Pitch - slot.AppliedPitch) > PitchEpsilon)
		{
			native.SetPitch(mix.Pitch);
			slot.AppliedPitch = mix.Pitch;
		}
	}

	private void StoreApplied(VoiceSlot slot, Mix mix)
	{
		lock (_slotsLock)
		{
			slot.AppliedVolume = mix.Volume;
			slot.AppliedPan = mix.Pan;
			slot.AppliedPitch = mix.Pitch;
		}
	}

	/// <summary>
	/// A free voice, or else the one to take: of the lowest priority, one out of earshot before one that is heard, and
	/// then the oldest. -1 when there is none to take. Call it holding <see cref="_slotsLock"/>.
	/// </summary>
	private int FindSlot(in VoiceRequest request)
	{
		var start = request.ReservedMusic ? _voices.Length - ReservedMusicVoices : 0;
		var end = request.ReservedMusic ? _voices.Length : _voices.Length - ReservedMusicVoices;
		for (var i = start; i < end; i++)
		{
			if (Volatile.Read(ref _voices[i].State) == Empty)
			{
				return i;
			}
		}

		if (request.ReservedMusic)
		{
			return -1;
		}

		// A sound that can't be heard where it starts takes no voice from one that can.
		var outOfEarshot = request.Spatial is { } spatial &&
		                   AudioSpatializer.Compute(request.Position, Vector3.Zero, spatial, _listener).Gain <= 0.0f;
		var takesFromEqualPriority = request.Owner?.LostVoice != true;
		var victim = -1;
		for (var i = start; i < end; i++)
		{
			var slot = _voices[i];
			if (slot.Priority > request.Priority ||
			    (slot.Priority == request.Priority && takesFromEqualPriority == false) ||
			    (outOfEarshot && slot.SpatialGain > 0.0f))
			{
				continue;
			}

			if (victim < 0 || IsBetterToTake(slot, _voices[victim]))
			{
				victim = i;
			}
		}

		return victim;
	}

	private static bool IsBetterToTake(VoiceSlot candidate, VoiceSlot current)
	{
		if (candidate.Priority != current.Priority)
		{
			return candidate.Priority < current.Priority;
		}

		var candidateSilent = candidate.SpatialGain <= 0.0f;
		if (candidateSilent != current.SpatialGain <= 0.0f)
		{
			return candidateSilent;
		}

		return candidate.Sequence < current.Sequence;
	}

	private bool TryGet(AudioPlaybackHandle handle, out VoiceSlot slot)
	{
		slot = null!;
		if (handle.IsValid == false || handle.Slot >= _voices.Length) return false;

		var candidate = _voices[handle.Slot];
		if (candidate.Generation != handle.Generation || Volatile.Read(ref candidate.State) == Empty)
		{
			return false;
		}

		slot = candidate;

		return true;
	}

	private bool IsHandleActive(AudioPlaybackHandle handle) => TryGet(handle, out _);

	private static void ReleaseNativeOnly(VoiceSlot slot)
	{
		slot.Native?.Dispose();
		slot.Native = null;
	}

	/// <summary>Releases the slot whatever it holds, as for stopping everything.</summary>
	private void Release(VoiceSlot slot)
	{
		Release(slot, slot.Generation);
	}

	/// <summary>
	/// Releases the voice of <paramref name="generation"/>. If another thread reserved the slot for a new sound since,
	/// only the old native voice goes; the new reservation stays.
	/// </summary>
	private void Release(VoiceSlot slot, uint generation)
	{
		ReleaseNativeOnly(slot);
		lock (_slotsLock)
		{
			if (slot.Generation != generation)
			{
				return;
			}

			slot.AssetId = Guid.Empty;
			slot.Owner = null;
			slot.StopWhenFaded = false;
			slot.Spatial = null;
			slot.Pause = PauseFlags.None;
			Volatile.Write(ref slot.State, Empty);
		}
	}

	private void Enqueue(Action action)
	{
		if (_acceptingCommands == false) return;

		_commands.Enqueue(action);
		_commandSignal.Set();
	}

	private static uint NextGeneration(uint current) => current == uint.MaxValue ? 1 : current + 1;

	private static float ClampPitch(float value) => float.IsFinite(value) ? Math.Clamp(value, 0.125f, 8) : 1;

	private static float ToSeconds(TimeSpan duration)
	{
		var seconds = (float)duration.TotalSeconds;

		return float.IsFinite(seconds) && seconds > 0.0f ? seconds : 0.0f;
	}

	[Flags]
	private enum PauseFlags : byte
	{
		None = 0,
		User = 1,
		Host = 2,
		Game = 4
	}

	private readonly record struct VoiceRequest(
		Guid AssetId,
		AudioBus Bus,
		float Volume,
		float Pitch,
		bool Loop,
		int Priority,
		bool ReservedMusic,
		float FadeInSeconds,
		AudioSpatialSettings? Spatial,
		Vector3 Position,
		Vector3 Velocity,
		bool PausesWithGame,
		bool PersistsAcrossScenes,
		AudioVoiceOwner? Owner);

	private readonly record struct Mix(float Volume, float Pan, float Pitch);

	/// <summary>A value that moves linearly to a target over a time, advanced by the audio thread.</summary>
	private struct Ramp
	{
		private float _from;
		private float _to;
		private float _elapsed;
		private float _duration;

		public Ramp(float value)
		{
			Current = value;
			_from = value;
			_to = value;
			_elapsed = 0.0f;
			_duration = 0.0f;
		}

		public float Current { get; private set; }

		public readonly bool IsRamping => _duration > 0.0f;

		public void StartRamp(float target, float seconds)
		{
			if (seconds <= 0.0f)
			{
				Current = target;
				_from = target;
				_to = target;
				_duration = 0.0f;

				return;
			}

			_from = Current;
			_to = target;
			_elapsed = 0.0f;
			_duration = seconds;
		}

		public void Advance(float seconds)
		{
			if (_duration <= 0.0f)
			{
				return;
			}

			_elapsed += seconds;
			if (_elapsed >= _duration)
			{
				Current = _to;
				_duration = 0.0f;

				return;
			}

			Current = _from + (_to - _from) * (_elapsed / _duration);
		}
	}

	private sealed class VoiceSlot
	{
		public uint Generation;
		public int State;
		public Guid AssetId;
		public AudioVoiceOwner? Owner;
		public AudioBus Bus;
		public int Priority;
		public long Sequence;
		public Ramp Volume;
		public Ramp Fade;
		public float Pitch;
		public bool Loop;
		public float FadeInSeconds;
		public bool StopWhenFaded;
		public PauseFlags Pause;
		public bool PausesWithGame;
		public bool PersistsAcrossScenes;
		public AudioSpatialSettings? Spatial;
		public Vector3 Position;
		public Vector3 Velocity;
		public float SpatialGain = 1.0f;
		public float SpatialPan;
		public float SpatialPitch = 1.0f;
		public float Distance;
		public float AppliedVolume;
		public float AppliedPan;
		public float AppliedPitch = 1.0f;
		public double DurationSeconds;
		public double PlayedSeconds;
		public IAudioBackendVoice? Native;
	}
}
