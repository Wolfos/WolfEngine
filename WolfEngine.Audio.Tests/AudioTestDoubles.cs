using WolfEngine.AssetPipeline;

namespace WolfEngine.Audio.Tests;

internal static class AudioTestDoubles
{
	public static AssetRef<AudioClip> Clip(Guid id) => new() { NodeId = id };

	public static async Task Eventually(Func<bool> condition, int timeoutMilliseconds = 500)
	{
		var until = Environment.TickCount64 + timeoutMilliseconds;
		while (condition() == false && Environment.TickCount64 < until)
		{
			await Task.Delay(5);
		}

		Assert.That(condition(), Is.True, "Timed out waiting for the audio thread.");
	}
}

internal sealed class TestContentProvider(AudioStorageMode storageMode = AudioStorageMode.Predecoded, double durationSeconds = 0.0) : IAudioContentProvider
{
	private int _openCount;

	public int OpenCount => Volatile.Read(ref _openCount);

	public AudioContentStream Open(Guid assetId)
	{
		Interlocked.Increment(ref _openCount);

		return new AudioContentStream
		{
			Header = new AudioArtifactHeader
			{
				Codec = "wav-pcm16",
				StorageMode = storageMode,
				Channels = 1,
				SampleRate = 48000,
				DurationSeconds = durationSeconds
			},
			Payload = new MemoryStream("fake"u8.ToArray())
		};
	}
}

/// <summary>A clock the test moves by hand.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
	private long _ticks;

	public override long TimestampFrequency => TimeSpan.TicksPerSecond;

	public override long GetTimestamp() => Interlocked.Read(ref _ticks);

	public void Advance(TimeSpan duration)
	{
		Interlocked.Add(ref _ticks, duration.Ticks);
	}
}

internal sealed class FakeBackend : IAudioBackend
{
	private readonly object _lock = new();

	public List<FakeVoice> Voices { get; } = [];
	public List<int> ThreadIds { get; } = [];
	public List<int> VoiceCreateThreadIds { get; } = [];
	public Dictionary<AudioBus, float> BusVolumes { get; } = [];

	public int VoiceCount
	{
		get
		{
			lock (_lock)
			{
				return Voices.Count;
			}
		}
	}

	public float MasterVolume { get; private set; }

	public float SfxVolume => GetBusVolume(AudioBus.Sfx);

	public FakeVoice Voice(int index)
	{
		lock (_lock)
		{
			return Voices[index];
		}
	}

	public float GetBusVolume(AudioBus bus)
	{
		lock (_lock)
		{
			return BusVolumes.TryGetValue(bus, out var volume) ? volume : 0.0f;
		}
	}

	public IAudioBackendVoice CreateVoice(AudioContentStream content, AudioBus bus, bool loop, float volume, float pitch)
	{
		TrackThread();
		var voice = new FakeVoice(content, bus, volume, pitch);
		lock (_lock)
		{
			VoiceCreateThreadIds.Add(Environment.CurrentManagedThreadId);
			Voices.Add(voice);
		}

		return voice;
	}

	public void SetBusVolume(AudioBus bus, float volume)
	{
		TrackThread();
		lock (_lock)
		{
			BusVolumes[bus] = volume;
		}
	}

	public void SetMasterVolume(float volume)
	{
		TrackThread();
		MasterVolume = volume;
	}

	public void Dispose()
	{
		TrackThread();
	}

	private void TrackThread()
	{
		lock (_lock)
		{
			ThreadIds.Add(Environment.CurrentManagedThreadId);
		}
	}
}

internal sealed class FakeVoice(AudioContentStream content, AudioBus bus, float volume, float pitch) : IAudioBackendVoice
{
	private volatile bool _disposed;
	private volatile bool _started;
	private float _volume = volume;
	private float _pitch = pitch;
	private float _pan;

	public AudioBus Bus { get; } = bus;
	public bool Disposed => _disposed;
	public bool Started => _started;
	public float Volume => Volatile.Read(ref _volume);
	public float Pitch => Volatile.Read(ref _pitch);
	public float Pan => Volatile.Read(ref _pan);
	public bool IsFinished => false;

	public void Start()
	{
		_started = true;
	}

	public void Pause()
	{
		_started = false;
	}

	public void SetVolume(float value)
	{
		Volatile.Write(ref _volume, value);
	}

	public void SetPitch(float value)
	{
		Volatile.Write(ref _pitch, value);
	}

	public void SetPan(float value)
	{
		Volatile.Write(ref _pan, value);
	}

	public void Dispose()
	{
		_disposed = true;
		content.Dispose();
	}
}
