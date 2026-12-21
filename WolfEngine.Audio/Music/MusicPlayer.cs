using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Logging;

namespace WolfEngine.Audio;

/// <summary>What the layer that is heard is doing.</summary>
internal enum MusicPlaybackPhase
{
	None,

	/// <summary>Waiting for the music before it to fade out.</summary>
	Waiting,

	Playing,

	/// <summary>Quiet between tracks, or for good.</summary>
	Silent
}

/// <param name="IsCurrent">Whether it is the layer that is heard.</param>
/// <param name="IsPaused">Whether a higher layer covers it and it keeps its place to go on from.</param>
internal readonly record struct MusicLayerState(string Name, int Priority, bool IsCurrent, bool IsPaused);

/// <summary>A snapshot of the <see cref="MusicPlayer"/>, for debugging tools such as the <c>music</c> console command.</summary>
/// <param name="CurrentLayer">The name of the layer that is heard, or null when none is added.</param>
/// <param name="Clip">The asset of the track it plays, or <see cref="Guid.Empty"/>.</param>
/// <param name="PhaseRemaining">How long a silence or a wait has left. Zero while a track plays or the silence lasts for good.</param>
/// <param name="Layers">Every added layer, highest priority first.</param>
/// <param name="LastProblem">The last selector error or track that didn't play, or null.</param>
internal sealed record MusicPlayerState(
	string? CurrentLayer,
	MusicPlaybackPhase Phase,
	Guid Clip,
	TimeSpan PhaseRemaining,
	IReadOnlyList<MusicLayerState> Layers,
	string? LastProblem);

/// <summary>
/// Plays the game's music from layers that gameplay adds and removes, such as exploration below combat below a silent
/// dungeon. The highest layer is heard. It plays what its <see cref="IMusicSelector"/> picks, waits for the track and
/// the silence after it to end, and asks again; changes between layers follow the incoming layer's
/// <see cref="MusicLayer.Enter"/> transition.
/// </summary>
/// <remarks>
/// <para>
/// Music plays on the <see cref="AudioBus.Music"/> bus, with the highest voice priority so sound effects never steal it,
/// and keeps playing through scene loads and while the game is paused. Its timers run on <see cref="IAudioService.Clock"/>,
/// so they stop while the host pauses all audio, as the editor does when Play mode is paused.
/// </para>
/// <para>
/// Use it from the main thread. Don't also call <see cref="IAudioService.PlayMusic"/>: that plays a second, separate
/// track. The host clears the layers when gameplay's services are released, such as when Play mode stops.
/// </para>
/// </remarks>
public interface IMusicPlayer
{
	/// <summary>Adds <paramref name="layer"/>, unless it is already added. It is heard from the next update if it is the highest.</summary>
	void Add(MusicLayer layer);

	/// <summary>Removes <paramref name="layer"/>. If it was heard, the layer below takes over with its own transition.</summary>
	void Remove(MusicLayer layer);

	bool Contains(MusicLayer layer);

	/// <summary>
	/// Asks <paramref name="layer"/>'s selector for new music now, changing to it with <paramref name="transition"/>, or
	/// the layer's <see cref="MusicLayer.Enter"/> transition. A layer that isn't heard starts afresh when it is next.
	/// </summary>
	void Repick(MusicLayer layer, MusicTransition? transition = null);
}

internal sealed class MusicPlayer : IMusicPlayer
{
	/// <summary>A track that ends sooner than this after it started is taken not to have played, such as a missing clip.</summary>
	public static readonly TimeSpan MinimumTrackLength = TimeSpan.FromSeconds(1);

	/// <summary>How long a layer is quiet after a track didn't play or its selector failed, before it asks again.</summary>
	public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

	private readonly IAudioService _audio;
	private readonly ILogService? _log;
	private readonly List<Playback> _layers = [];
	private Playback? _current;
	private long _nextOrder;
	private string? _lastProblem;

	public MusicPlayer(IAudioService audio, ILogService? log = null)
	{
		_audio = audio ?? throw new ArgumentNullException(nameof(audio));
		_log = log;
	}

	/// <summary>How the music ends when the last layer is removed.</summary>
	public MusicTransition StopTransition { get; set; } = MusicTransition.Crossfade(TimeSpan.FromSeconds(2));

	private AudioClock Clock => _audio.Clock;

	public void Add(MusicLayer layer)
	{
		ArgumentNullException.ThrowIfNull(layer);

		if (Find(layer) is not null) return;

		_nextOrder++;
		_layers.Add(new Playback(layer, _nextOrder));
	}

	public void Remove(MusicLayer layer)
	{
		ArgumentNullException.ThrowIfNull(layer);

		var playback = Find(layer);
		if (playback is null) return;

		_layers.Remove(playback);

		// The one that is heard fades out when the next update hands over to the layer below.
		if (ReferenceEquals(playback, _current) == false)
		{
			StopPlayback(playback, TimeSpan.Zero);
		}
	}

	public bool Contains(MusicLayer layer)
	{
		return Find(layer) is not null;
	}

	public void Repick(MusicLayer layer, MusicTransition? transition = null)
	{
		ArgumentNullException.ThrowIfNull(layer);

		var playback = Find(layer);
		if (playback is null) return;

		if (ReferenceEquals(playback, _current))
		{
			playback.RepickPending = true;
			playback.RepickTransition = transition ?? layer.Enter;

			return;
		}

		// A covered layer that would have gone on from its place starts afresh instead.
		StopPlayback(playback, TimeSpan.Zero);
	}

	/// <summary>Hands over between layers and moves the heard layer on. The host calls it once a frame.</summary>
	public void Update()
	{
		var top = FindTop();
		if (ReferenceEquals(top, _current) == false)
		{
			Switch(top);
		}

		PauseFadedOutLayers();

		if (_current is not null)
		{
			Advance(_current);
		}
	}

	/// <summary>Stops all music at once and removes every layer, as when gameplay's services are released.</summary>
	public void Clear()
	{
		foreach (var playback in _layers)
		{
			StopTrack(playback, TimeSpan.Zero);
		}

		if (_current is not null)
		{
			StopTrack(_current, TimeSpan.Zero);
		}

		_layers.Clear();
		_current = null;
		_lastProblem = null;
	}

	/// <summary>What the player is doing now, for debugging tools.</summary>
	internal MusicPlayerState GetState()
	{
		var layers = _layers
			.OrderByDescending(playback => playback.Layer.Priority)
			.ThenByDescending(playback => playback.Order)
			.Select(playback => new MusicLayerState(
				playback.Layer.Name,
				playback.Layer.Priority,
				ReferenceEquals(playback, _current),
				playback.IsCovered))
			.ToList();

		if (_current is not { } current)
		{
			return new MusicPlayerState(null, MusicPlaybackPhase.None, Guid.Empty, TimeSpan.Zero, layers, _lastProblem);
		}

		var remaining = current.Phase is MusicPlaybackPhase.Waiting ||
		                (current.Phase == MusicPlaybackPhase.Silent && current.SilentForever == false)
			? Clock.GetRemaining(current.PhaseEnds)
			: TimeSpan.Zero;
		var clip = current.Phase == MusicPlaybackPhase.Playing
			? current.Clip.NodeId
			: Guid.Empty;

		return new MusicPlayerState(current.Layer.Name, current.Phase, clip, remaining, layers, _lastProblem);
	}

	private Playback? Find(MusicLayer layer)
	{
		foreach (var playback in _layers)
		{
			if (ReferenceEquals(playback.Layer, layer)) return playback;
		}

		return null;
	}

	private Playback? FindTop()
	{
		Playback? top = null;
		foreach (var playback in _layers)
		{
			if (top is null ||
			    playback.Layer.Priority > top.Layer.Priority ||
			    (playback.Layer.Priority == top.Layer.Priority && playback.Order > top.Order))
			{
				top = playback;
			}
		}

		return top;
	}

	private void Switch(Playback? incoming)
	{
		var outgoing = _current;
		var transition = incoming?.Layer.Enter ?? StopTransition;

		// Nothing is heard to fade out, so there is nothing to wait for, as after a silent layer.
		if (transition.Kind == MusicTransitionKind.FadeOutThenPlay &&
		    outgoing?.Phase != MusicPlaybackPhase.Playing)
		{
			transition = MusicTransition.Cut;
		}

		var fade = GetFade(transition);
		if (outgoing is not null)
		{
			if (_layers.Contains(outgoing) &&
			    outgoing.Layer.Resume == MusicResumeMode.Continue)
			{
				Cover(outgoing, fade);
			}
			else
			{
				StopPlayback(outgoing, fade);
			}
		}

		_current = incoming;
		if (incoming is null) return;

		if (incoming.IsCovered)
		{
			Uncover(incoming, transition);
		}
		else
		{
			Begin(incoming, MusicSelectionReason.Started, transition);
		}
	}

	private void Advance(Playback playback)
	{
		if (playback.RepickPending)
		{
			playback.RepickPending = false;
			StopTrack(playback, GetFade(playback.RepickTransition));
			Begin(playback, MusicSelectionReason.Repicked, playback.RepickTransition);

			return;
		}

		switch (playback.Phase)
		{
			case MusicPlaybackPhase.None:
				StartCue(playback, MusicSelectionReason.Started, TimeSpan.Zero);
				break;

			case MusicPlaybackPhase.Waiting:
				if (Clock.HasElapsed(playback.PhaseEnds) == false) break;

				if (playback.ResumeWhenWaitEnds)
				{
					ResumeTrack(playback, TimeSpan.Zero);
				}
				else
				{
					StartCue(playback, playback.WaitReason, TimeSpan.Zero);
				}

				break;

			case MusicPlaybackPhase.Playing:
				if (_audio.TryGetVoiceState(playback.Handle, out _) == false)
				{
					OnTrackEnded(playback);
				}

				break;

			case MusicPlaybackPhase.Silent:
				if (playback.SilentForever == false &&
				    Clock.HasElapsed(playback.PhaseEnds))
				{
					StartCue(playback, MusicSelectionReason.Finished, TimeSpan.Zero);
				}

				break;
		}
	}

	/// <summary>Starts the layer's next music the way <paramref name="transition"/> brings it in.</summary>
	private void Begin(Playback playback, MusicSelectionReason reason, MusicTransition transition)
	{
		switch (transition.Kind)
		{
			case MusicTransitionKind.Crossfade:
				StartCue(playback, reason, transition.Duration);
				break;

			case MusicTransitionKind.FadeOutThenPlay when transition.Duration > TimeSpan.Zero:
				playback.Phase = MusicPlaybackPhase.Waiting;
				playback.PhaseEnds = Clock.StartTimer(transition.Duration);
				playback.WaitReason = reason;
				playback.ResumeWhenWaitEnds = false;
				break;

			default:
				StartCue(playback, reason, TimeSpan.Zero);
				break;
		}
	}

	private void StartCue(Playback playback, MusicSelectionReason reason, TimeSpan fadeIn)
	{
		MusicCue cue;
		try
		{
			cue = playback.Layer.Selector.SelectNext(new MusicSelection(reason, playback.Clip));
		}
		catch (Exception exception)
		{
			Report($"Music layer '{playback.Layer.Name}' failed to pick music: {exception.Message}", exception);
			cue = MusicCue.Quiet(RetryDelay);
		}

		playback.SilentForever = false;
		if (cue.HasClip)
		{
			playback.Handle = _audio.PlaySfx(cue.Clip, new AudioPlaybackOptions
			{
				Bus = AudioBus.Music,
				Volume = playback.Layer.Volume,
				Loop = cue.Loop,
				Priority = int.MaxValue,
				FadeIn = fadeIn
			});
			playback.Phase = MusicPlaybackPhase.Playing;
			playback.Clip = cue.Clip;
			playback.StartedAt = Clock.Now;
			playback.SilenceAfter = cue.Silence;

			return;
		}

		playback.Handle = AudioPlaybackHandle.Invalid;
		playback.Phase = MusicPlaybackPhase.Silent;
		playback.SilentForever = cue.IsSilentForever;
		if (cue.IsSilentForever == false)
		{
			playback.PhaseEnds = Clock.StartTimer(cue.Silence);
		}
	}

	private void OnTrackEnded(Playback playback)
	{
		playback.Handle = AudioPlaybackHandle.Invalid;
		var played = Clock.Now - playback.StartedAt;
		if (played < MinimumTrackLength)
		{
			Report(
				$"Music layer '{playback.Layer.Name}' track {playback.Clip.NodeId} stopped after {played.TotalSeconds:0.##} s. " +
				"Its clip may be missing or failed to load.",
				null);
			playback.Phase = MusicPlaybackPhase.Silent;
			playback.SilentForever = false;
			playback.PhaseEnds = Clock.StartTimer(playback.SilenceAfter > RetryDelay ? playback.SilenceAfter : RetryDelay);

			return;
		}

		if (playback.SilenceAfter > TimeSpan.Zero)
		{
			playback.Phase = MusicPlaybackPhase.Silent;
			playback.SilentForever = false;
			playback.PhaseEnds = Clock.StartTimer(playback.SilenceAfter);

			return;
		}

		StartCue(playback, MusicSelectionReason.Finished, TimeSpan.Zero);
	}

	/// <summary>Keeps the place of a layer that a higher one covers: its track fades out and pauses, its timer stops.</summary>
	private void Cover(Playback playback, TimeSpan fade)
	{
		playback.IsCovered = true;
		switch (playback.Phase)
		{
			case MusicPlaybackPhase.Playing:
				if (fade > TimeSpan.Zero)
				{
					_audio.SetVolume(playback.Handle, AudioVolume.Silence, fade);
					playback.PauseAt = Clock.StartTimer(fade);
				}
				else
				{
					_audio.Pause(playback.Handle);
				}

				break;

			case MusicPlaybackPhase.Waiting:
			case MusicPlaybackPhase.Silent:
				playback.CoveredRemaining = Clock.GetRemaining(playback.PhaseEnds);
				break;
		}
	}

	private void Uncover(Playback playback, MusicTransition transition)
	{
		playback.IsCovered = false;
		switch (playback.Phase)
		{
			case MusicPlaybackPhase.Playing:
				if (_audio.TryGetVoiceState(playback.Handle, out _) == false)
				{
					OnTrackEnded(playback);

					break;
				}

				if (transition.Kind == MusicTransitionKind.FadeOutThenPlay &&
				    transition.Duration > TimeSpan.Zero)
				{
					if (playback.PauseAt is not null)
					{
						_audio.Pause(playback.Handle);
						playback.PauseAt = null;
					}

					playback.Phase = MusicPlaybackPhase.Waiting;
					playback.PhaseEnds = Clock.StartTimer(transition.Duration);
					playback.ResumeWhenWaitEnds = true;

					break;
				}

				ResumeTrack(playback, GetFade(transition));
				break;

			case MusicPlaybackPhase.Waiting:
			case MusicPlaybackPhase.Silent:
				playback.PhaseEnds = Clock.StartTimer(playback.CoveredRemaining);
				break;
		}
	}

	private void ResumeTrack(Playback playback, TimeSpan fadeIn)
	{
		playback.PauseAt = null;
		playback.ResumeWhenWaitEnds = false;
		playback.Phase = MusicPlaybackPhase.Playing;
		_audio.Resume(playback.Handle);
		_audio.SetVolume(playback.Handle, playback.Layer.Volume, fadeIn);
	}

	private void PauseFadedOutLayers()
	{
		foreach (var playback in _layers)
		{
			if (playback.PauseAt is not { } pauseAt ||
			    Clock.HasElapsed(pauseAt) == false)
			{
				continue;
			}

			_audio.Pause(playback.Handle);
			playback.PauseAt = null;
		}
	}

	private void StopPlayback(Playback playback, TimeSpan fade)
	{
		// A paused voice doesn't fade, so a covered track stops at once.
		StopTrack(playback, playback.IsCovered ? TimeSpan.Zero : fade);
		playback.Phase = MusicPlaybackPhase.None;
		playback.IsCovered = false;
		playback.PauseAt = null;
		playback.ResumeWhenWaitEnds = false;
		playback.RepickPending = false;
	}

	private void StopTrack(Playback playback, TimeSpan fade)
	{
		if (playback.Handle.IsValid == false) return;

		if (fade > TimeSpan.Zero)
		{
			_audio.Stop(playback.Handle, fade);
		}
		else
		{
			_audio.Stop(playback.Handle);
		}

		playback.Handle = AudioPlaybackHandle.Invalid;
	}

	private void Report(string problem, Exception? exception)
	{
		_lastProblem = problem;
		if (exception is null)
		{
			_log?.Warning(problem);
		}
		else
		{
			_log?.Error(problem, exception);
		}
	}

	private static TimeSpan GetFade(MusicTransition transition)
	{
		return transition.Kind == MusicTransitionKind.Cut || transition.Duration < TimeSpan.Zero
			? TimeSpan.Zero
			: transition.Duration;
	}

	private sealed class Playback(MusicLayer layer, long order)
	{
		public MusicLayer Layer { get; } = layer;

		/// <summary>When it was added, to rank layers of equal priority.</summary>
		public long Order { get; } = order;

		public MusicPlaybackPhase Phase;
		public AudioPlaybackHandle Handle = AudioPlaybackHandle.Invalid;

		/// <summary>The last track it played.</summary>
		public AssetRef<AudioClip> Clip;

		public TimeSpan StartedAt;
		public TimeSpan SilenceAfter;
		public bool SilentForever;

		/// <summary>When a silence or a wait ends.</summary>
		public AudioTimer PhaseEnds;

		public MusicSelectionReason WaitReason;
		public bool ResumeWhenWaitEnds;

		/// <summary>Covered by a higher layer, keeping its place to go on from.</summary>
		public bool IsCovered;

		public TimeSpan CoveredRemaining;

		/// <summary>When a covered track has faded out and is paused.</summary>
		public AudioTimer? PauseAt;

		public bool RepickPending;
		public MusicTransition RepickTransition;
	}
}

/// <summary>Runs the <see cref="MusicPlayer"/> every frame of a game world, also while it is paused, so menus keep their music.</summary>
internal sealed class MusicPlayerSystem(MusicPlayer player) : IUpdate
{
	private readonly MusicPlayer _player = player ?? throw new ArgumentNullException(nameof(player));

	public WorldTag GetTag() => WorldTag.AnyGame;

	public void Update(float deltaTime, World world)
	{
		_player.Update();
	}
}
