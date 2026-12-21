using WolfEngine.AssetPipeline;

namespace WolfEngine.Audio.Tests;

public sealed class MusicPlayerTests
{
	private static readonly AssetRef<AudioClip> TrackA = AudioTestDoubles.Clip(Guid.NewGuid());
	private static readonly AssetRef<AudioClip> TrackB = AudioTestDoubles.Clip(Guid.NewGuid());
	private static readonly AssetRef<AudioClip> CombatTrack = AudioTestDoubles.Clip(Guid.NewGuid());

	[Test]
	public void TheLayerPlaysATrack_WaitsForItAndTheSilenceAfter_ThenAsksAgain()
	{
		var audio = new FakeMusicAudio();
		var player = new MusicPlayer(audio);
		var selector = new ScriptedSelector(
			MusicCue.Track(TrackA, TimeSpan.FromSeconds(10)),
			MusicCue.Track(TrackB));
		player.Add(new MusicLayer("Exploration", 0, selector) { Volume = -9.0f });

		player.Update();

		var first = audio.Played.Single();
		Assert.That(first.Clip, Is.EqualTo(TrackA));
		Assert.That(first.Options.Bus, Is.EqualTo(AudioBus.Music));
		Assert.That(first.Options.Priority, Is.EqualTo(int.MaxValue));
		Assert.That(first.Options.Volume, Is.EqualTo(-9.0f));

		audio.Advance(TimeSpan.FromSeconds(60));
		audio.Finish(first.Handle);
		player.Update();
		audio.Advance(TimeSpan.FromSeconds(9));
		player.Update();

		Assert.That(audio.Played, Has.Count.EqualTo(1));
		Assert.That(player.GetState().Phase, Is.EqualTo(MusicPlaybackPhase.Silent));

		audio.Advance(TimeSpan.FromSeconds(2));
		player.Update();

		Assert.That(audio.Played.Select(played => played.Clip), Is.EqualTo(new[] { TrackA, TrackB }));
		Assert.That(
			selector.Reasons,
			Is.EqualTo(new[] { MusicSelectionReason.Started, MusicSelectionReason.Finished }));
	}

	[Test]
	public void AHigherLayerCutsIn_AndARestartingLayerPicksAfreshAfterTheFadeOnceItIsGone()
	{
		var audio = new FakeMusicAudio();
		var player = new MusicPlayer(audio);
		var exploration = new MusicLayer("Exploration", 0, new ScriptedSelector(MusicCue.Track(TrackA), MusicCue.Track(TrackB)))
		{
			Enter = MusicTransition.FadeOutThenPlay(TimeSpan.FromSeconds(4))
		};
		var combat = new MusicLayer("Combat", 10, new ScriptedSelector(MusicCue.Looping(CombatTrack)))
		{
			Enter = MusicTransition.Cut
		};
		player.Add(exploration);
		player.Update();
		var explorationTrack = audio.Played[0].Handle;

		player.Add(combat);
		player.Update();

		Assert.That(audio.Stopped, Does.Contain((explorationTrack, TimeSpan.Zero)));
		Assert.That(audio.Played[1].Clip, Is.EqualTo(CombatTrack));
		Assert.That(audio.Played[1].Options.Loop, Is.True);
		Assert.That(audio.Played[1].Options.FadeIn, Is.EqualTo(TimeSpan.Zero));

		player.Remove(combat);
		player.Update();
		audio.Advance(TimeSpan.FromSeconds(3.9));
		player.Update();

		Assert.That(audio.Stopped, Does.Contain((audio.Played[1].Handle, TimeSpan.FromSeconds(4))));
		Assert.That(audio.Played, Has.Count.EqualTo(2));
		Assert.That(player.GetState().Phase, Is.EqualTo(MusicPlaybackPhase.Waiting));

		audio.Advance(TimeSpan.FromSeconds(0.2));
		player.Update();

		Assert.That(audio.Played[2].Clip, Is.EqualTo(TrackB));
		Assert.That(audio.Played[2].Options.FadeIn, Is.EqualTo(TimeSpan.Zero));
	}

	[Test]
	public void AContinuingLayerFadesOutAndPausesWhenCovered_AndGoesOnFromThereWhenUncovered()
	{
		var audio = new FakeMusicAudio();
		var player = new MusicPlayer(audio);
		var selector = new ScriptedSelector(MusicCue.Track(TrackA));
		var exploration = new MusicLayer("Exploration", 0, selector)
		{
			Resume = MusicResumeMode.Continue,
			Volume = -6.0f
		};
		var dungeon = MusicLayer.Silence("Dungeon", 100);
		player.Add(exploration);
		player.Update();
		var track = audio.Played[0].Handle;

		player.Add(dungeon);
		player.Update();

		Assert.That(audio.VolumeChanges, Does.Contain((track, AudioVolume.Silence, TimeSpan.FromSeconds(2))));
		Assert.That(audio.Paused, Does.Not.Contain(track));

		audio.Advance(TimeSpan.FromSeconds(2));
		player.Update();

		Assert.That(audio.Paused, Does.Contain(track));
		Assert.That(player.GetState().Layers.Single(layer => layer.Name == "Exploration").IsPaused, Is.True);

		player.Remove(dungeon);
		player.Update();

		Assert.That(audio.Paused, Does.Not.Contain(track));
		Assert.That(audio.VolumeChanges[^1], Is.EqualTo((track, -6.0f, TimeSpan.FromSeconds(2))));
		Assert.That(audio.Played, Has.Count.EqualTo(1));
		Assert.That(selector.Selections, Has.Count.EqualTo(1));
	}

	[Test]
	public void ALayerThatFadesTheOldMusicOutStartsAtOnceWhenTheLayerBeforeWasSilent()
	{
		var audio = new FakeMusicAudio();
		var player = new MusicPlayer(audio);
		var dungeon = MusicLayer.Silence("Dungeon", 100);
		player.Add(dungeon);
		player.Add(new MusicLayer("Exploration", 0, new ScriptedSelector(MusicCue.Track(TrackA)))
		{
			Enter = MusicTransition.FadeOutThenPlay(TimeSpan.FromSeconds(4))
		});
		player.Update();

		player.Remove(dungeon);
		player.Update();

		Assert.That(audio.Played.Single().Clip, Is.EqualTo(TrackA));
		Assert.That(MusicConsoleCommand.Describe(player.GetState()), Does.Contain("Exploration"));
	}

	[Test]
	public void ARepickChangesTheTrackWithTheTransitionAskedFor()
	{
		var audio = new FakeMusicAudio();
		var player = new MusicPlayer(audio);
		var selector = new ScriptedSelector(MusicCue.Track(TrackA), MusicCue.Track(TrackB));
		var exploration = new MusicLayer("Exploration", 0, selector);
		player.Add(exploration);
		player.Update();

		player.Repick(exploration, MusicTransition.Crossfade(TimeSpan.FromSeconds(3)));
		player.Update();

		Assert.That(audio.Stopped, Does.Contain((audio.Played[0].Handle, TimeSpan.FromSeconds(3))));
		Assert.That(audio.Played[1].Clip, Is.EqualTo(TrackB));
		Assert.That(audio.Played[1].Options.FadeIn, Is.EqualTo(TimeSpan.FromSeconds(3)));
		Assert.That(selector.Selections[1].Reason, Is.EqualTo(MusicSelectionReason.Repicked));
		Assert.That(selector.Selections[1].Previous, Is.EqualTo(TrackA));
	}

	[Test]
	public void ATrackThatStopsAtOnceIsReported_AndTheLayerWaitsBeforeAskingAgain()
	{
		var audio = new FakeMusicAudio();
		var player = new MusicPlayer(audio);
		var selector = new ScriptedSelector(MusicCue.Track(TrackA), MusicCue.Track(TrackB));
		player.Add(new MusicLayer("Exploration", 0, selector));
		player.Update();

		audio.Finish(audio.Played[0].Handle);
		player.Update();
		audio.Advance(MusicPlayer.RetryDelay - TimeSpan.FromSeconds(1));
		player.Update();

		Assert.That(player.GetState().LastProblem, Does.Contain("Exploration"));
		Assert.That(audio.Played, Has.Count.EqualTo(1));

		audio.Advance(TimeSpan.FromSeconds(2));
		player.Update();

		Assert.That(audio.Played, Has.Count.EqualTo(2));
	}

	[Test]
	public void ASelectorThatThrowsLeavesTheLayerQuietForAWhile()
	{
		var audio = new FakeMusicAudio();
		var player = new MusicPlayer(audio);
		player.Add(new MusicLayer("Broken", 0, new ThrowingSelector()));

		player.Update();

		var state = player.GetState();
		Assert.That(state.Phase, Is.EqualTo(MusicPlaybackPhase.Silent));
		Assert.That(state.PhaseRemaining, Is.EqualTo(MusicPlayer.RetryDelay));
		Assert.That(state.LastProblem, Does.Contain("Broken"));
	}

	[Test]
	public void RemovingTheLastLayerFadesTheMusicOut_AndClearStopsEverythingAtOnce()
	{
		var audio = new FakeMusicAudio();
		var player = new MusicPlayer(audio);
		var exploration = new MusicLayer("Exploration", 0, new ScriptedSelector(MusicCue.Track(TrackA), MusicCue.Track(TrackB)));
		player.Add(exploration);
		player.Update();

		player.Remove(exploration);
		player.Update();

		Assert.That(audio.Stopped, Does.Contain((audio.Played[0].Handle, player.StopTransition.Duration)));
		Assert.That(player.GetState().CurrentLayer, Is.Null);

		player.Add(exploration);
		player.Update();
		player.Clear();

		Assert.That(audio.Stopped[^1], Is.EqualTo((audio.Played[1].Handle, TimeSpan.Zero)));
		Assert.That(player.GetState().Layers, Is.Empty);
	}

	[Test]
	public void OfEqualPriorities_TheLayerAddedLastIsHeard()
	{
		var audio = new FakeMusicAudio();
		var player = new MusicPlayer(audio);
		player.Add(new MusicLayer("First", 5, new ScriptedSelector(MusicCue.Track(TrackA))));
		player.Add(new MusicLayer("Second", 5, new ScriptedSelector(MusicCue.Track(TrackB))));

		player.Update();

		Assert.That(player.GetState().CurrentLayer, Is.EqualTo("Second"));
		Assert.That(audio.Played.Single().Clip, Is.EqualTo(TrackB));
	}

	/// <summary>Answers with its cues in turn, repeating the last.</summary>
	private sealed class ScriptedSelector(params MusicCue[] cues) : IMusicSelector
	{
		public List<MusicSelection> Selections { get; } = [];

		public IEnumerable<MusicSelectionReason> Reasons => Selections.Select(selection => selection.Reason);

		public MusicCue SelectNext(in MusicSelection selection)
		{
			Selections.Add(selection);

			return cues[Math.Min(Selections.Count - 1, cues.Length - 1)];
		}
	}

	private sealed class ThrowingSelector : IMusicSelector
	{
		public MusicCue SelectNext(in MusicSelection selection) => throw new InvalidOperationException("no music");
	}
}

/// <summary>Records what the music player asks of the audio service. Voices play until <see cref="Finish"/> or a stop.</summary>
internal sealed class FakeMusicAudio : IAudioService
{
	private readonly ManualTimeProvider _time = new();
	private readonly HashSet<AudioPlaybackHandle> _alive = [];
	private int _nextSlot;

	public FakeMusicAudio()
	{
		Clock = new AudioClock(_time);
	}

	public AudioClock Clock { get; }

	public List<(AudioPlaybackHandle Handle, AssetRef<AudioClip> Clip, AudioPlaybackOptions Options)> Played { get; } = [];
	public List<(AudioPlaybackHandle Handle, TimeSpan Fade)> Stopped { get; } = [];
	public List<(AudioPlaybackHandle Handle, float Volume, TimeSpan Duration)> VolumeChanges { get; } = [];
	public HashSet<AudioPlaybackHandle> Paused { get; } = [];

	public bool IsAvailable => true;

	public void Advance(TimeSpan duration)
	{
		_time.Advance(duration);
	}

	public void Finish(AudioPlaybackHandle handle)
	{
		_alive.Remove(handle);
	}

	public AudioPlaybackHandle PlaySfx(AssetRef<AudioClip> clip, AudioPlaybackOptions? options = null)
	{
		_nextSlot++;
		var handle = new AudioPlaybackHandle(_nextSlot, 1);
		_alive.Add(handle);
		Played.Add((handle, clip, options ?? new AudioPlaybackOptions()));

		return handle;
	}

	public AudioPlaybackHandle PlayMusic(AssetRef<AudioClip> clip, AudioMusicOptions? options = null)
	{
		throw new InvalidOperationException("The music player plays its tracks as sounds on the Music bus.");
	}

	public void Stop(AudioPlaybackHandle handle)
	{
		Stop(handle, TimeSpan.Zero);
	}

	public void Stop(AudioPlaybackHandle handle, TimeSpan fadeOut)
	{
		Stopped.Add((handle, fadeOut));
		_alive.Remove(handle);
		Paused.Remove(handle);
	}

	public void Pause(AudioPlaybackHandle handle)
	{
		Paused.Add(handle);
	}

	public void Resume(AudioPlaybackHandle handle)
	{
		Paused.Remove(handle);
	}

	public bool IsPlaying(AudioPlaybackHandle handle) => _alive.Contains(handle) && Paused.Contains(handle) == false;

	public void SetVolume(AudioPlaybackHandle handle, float volume)
	{
		SetVolume(handle, volume, TimeSpan.Zero);
	}

	public void SetVolume(AudioPlaybackHandle handle, float volume, TimeSpan duration)
	{
		VolumeChanges.Add((handle, volume, duration));
	}

	public bool TryGetVoiceState(AudioPlaybackHandle handle, out AudioVoiceState state)
	{
		state = new AudioVoiceState { Bus = AudioBus.Music, IsPaused = Paused.Contains(handle) };

		return _alive.Contains(handle);
	}

	public void SetPitch(AudioPlaybackHandle handle, float pitch)
	{
	}

	public void StopMusic(TimeSpan? fadeDuration = null)
	{
	}

	public void StopBus(AudioBus bus)
	{
	}

	public void SetBusVolume(AudioBus bus, float volume)
	{
	}

	public void SetMasterVolume(float volume)
	{
	}

	public Task PreloadAsync(AssetRef<AudioClip> clip, CancellationToken cancellationToken = default) => Task.CompletedTask;

	public void Unload(AssetRef<AudioClip> clip)
	{
	}
}
