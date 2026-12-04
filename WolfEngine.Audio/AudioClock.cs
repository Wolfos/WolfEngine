namespace WolfEngine.Audio;

/// <summary>A moment on an <see cref="AudioClock"/>, such as the end of a silence between music tracks.</summary>
public readonly record struct AudioTimer(TimeSpan End);

/// <summary>
/// Real time as the audio hears it. It keeps running while the game world is paused, so a menu doesn't hold up a music
/// director's silence, and it stops only while the host pauses all audio, such as when the editor pauses Play mode,
/// so timers stay in step with the music they time.
/// </summary>
/// <remarks>Safe to read from any thread.</remarks>
public sealed class AudioClock
{
	private readonly TimeProvider _time;
	private readonly object _lock = new();
	private long _runningSinceTimestamp;
	private TimeSpan _elapsedBeforeRun;
	private bool _paused;

	public AudioClock()
		: this(TimeProvider.System)
	{
	}

	public AudioClock(TimeProvider time)
	{
		_time = time ?? throw new ArgumentNullException(nameof(time));
		_runningSinceTimestamp = _time.GetTimestamp();
	}

	/// <summary>
	/// A clock that never pauses, for <see cref="IAudioService"/> implementations without their own, such as test
	/// doubles.
	/// </summary>
	public static AudioClock Shared { get; } = new();

	/// <summary>Time since the clock was created, not counting while it was paused.</summary>
	public TimeSpan Now
	{
		get
		{
			lock (_lock)
			{
				if (_paused)
				{
					return _elapsedBeforeRun;
				}

				return _elapsedBeforeRun + _time.GetElapsedTime(_runningSinceTimestamp);
			}
		}
	}

	public bool IsPaused
	{
		get
		{
			lock (_lock)
			{
				return _paused;
			}
		}
	}

	/// <summary>A timer that elapses <paramref name="duration"/> from now.</summary>
	public AudioTimer StartTimer(TimeSpan duration)
	{
		if (duration < TimeSpan.Zero)
		{
			duration = TimeSpan.Zero;
		}

		return new AudioTimer(Now + duration);
	}

	public bool HasElapsed(AudioTimer timer) => Now >= timer.End;

	/// <summary>How long until <paramref name="timer"/> elapses; zero once it has.</summary>
	public TimeSpan GetRemaining(AudioTimer timer)
	{
		var remaining = timer.End - Now;

		return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
	}

	internal void Pause()
	{
		lock (_lock)
		{
			if (_paused)
			{
				return;
			}

			_elapsedBeforeRun += _time.GetElapsedTime(_runningSinceTimestamp);
			_paused = true;
		}
	}

	internal void Resume()
	{
		lock (_lock)
		{
			if (_paused == false)
			{
				return;
			}

			_runningSinceTimestamp = _time.GetTimestamp();
			_paused = false;
		}
	}
}
