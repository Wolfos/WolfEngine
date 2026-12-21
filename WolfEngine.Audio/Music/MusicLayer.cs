using WolfEngine.AssetPipeline;

namespace WolfEngine.Audio;

/// <summary>Why a <see cref="IMusicSelector"/> is asked for music.</summary>
public enum MusicSelectionReason
{
	/// <summary>The layer starts to play: it was added on top, or the layer above it went away.</summary>
	Started,

	/// <summary>The last track and the silence after it are over.</summary>
	Finished,

	/// <summary>Gameplay asked for a new pick with <see cref="IMusicPlayer.Repick"/>, such as on entering a town.</summary>
	Repicked
}

/// <param name="Reason">Why music is asked for.</param>
/// <param name="Previous">The track the layer played last, or an invalid reference if none.</param>
public readonly record struct MusicSelection(MusicSelectionReason Reason, AssetRef<AudioClip> Previous);

/// <summary>
/// Chooses what a <see cref="MusicLayer"/> plays next. The game's rules live here, such as tracks for a time of day or a
/// place; the <see cref="IMusicPlayer"/> asks each time it needs music, so the answer can follow the game as it changes.
/// </summary>
public interface IMusicSelector
{
	MusicCue SelectNext(in MusicSelection selection);
}

/// <summary>How music changes when a layer takes over, or when a layer picks a new track.</summary>
public enum MusicTransitionKind
{
	/// <summary>The old music stops and the new music starts at once.</summary>
	Cut,

	/// <summary>The old music fades out while the new music fades in, over the same time.</summary>
	Crossfade,

	/// <summary>The old music fades out, and the new music starts at full volume once it is gone.</summary>
	FadeOutThenPlay
}

public readonly record struct MusicTransition(MusicTransitionKind Kind, TimeSpan Duration)
{
	public static MusicTransition Cut { get; } = new(MusicTransitionKind.Cut, TimeSpan.Zero);

	public static MusicTransition Crossfade(TimeSpan duration) => new(MusicTransitionKind.Crossfade, duration);

	public static MusicTransition FadeOutThenPlay(TimeSpan duration) => new(MusicTransitionKind.FadeOutThenPlay, duration);
}

/// <summary>What a layer does when a higher layer has covered it and then goes away.</summary>
public enum MusicResumeMode
{
	/// <summary>Its track stops when it is covered, and it asks its selector for new music when it plays again.</summary>
	Restart,

	/// <summary>Its track is paused when it is covered and goes on from there, as does a silence between tracks.</summary>
	Continue
}

/// <summary>
/// One source of music that gameplay adds to the <see cref="IMusicPlayer"/>, such as exploration, combat or a cutscene.
/// Of the layers added, only the one with the highest <see cref="Priority"/> is heard; among equal priorities, the one
/// added last. A layer is a description and can be added again after it was removed.
/// </summary>
public sealed class MusicLayer
{
	public MusicLayer(string name, int priority, IMusicSelector selector)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ArgumentNullException.ThrowIfNull(selector);

		Name = name;
		Priority = priority;
		Selector = selector;
	}

	/// <summary>Shown when the player's state is inspected, such as by the <c>music</c> console command.</summary>
	public string Name { get; }

	public int Priority { get; }

	public IMusicSelector Selector { get; }

	/// <summary>
	/// The volume its tracks play at, in decibels, before the Music bus and master volume. See <see cref="AudioVolume"/>.
	/// </summary>
	public float Volume { get; init; }

	/// <summary>How the layer takes over from the music that played before it: when it is added on top, or uncovered.</summary>
	public MusicTransition Enter { get; init; } = MusicTransition.Crossfade(TimeSpan.FromSeconds(2));

	public MusicResumeMode Resume { get; init; } = MusicResumeMode.Restart;

	/// <summary>A layer that plays nothing, to keep the layers below it quiet, such as in a dungeon or a cutscene.</summary>
	public static MusicLayer Silence(string name, int priority, MusicTransition? enter = null)
	{
		return new MusicLayer(name, priority, SilenceSelector.Instance)
		{
			Enter = enter ?? MusicTransition.Crossfade(TimeSpan.FromSeconds(2))
		};
	}

	private sealed class SilenceSelector : IMusicSelector
	{
		public static readonly SilenceSelector Instance = new();

		public MusicCue SelectNext(in MusicSelection selection) => MusicCue.SilenceForever;
	}
}
