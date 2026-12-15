using WolfEngine.AssetPipeline;

namespace WolfEngine.Audio;

/// <summary>
/// What a <see cref="IMusicSelector"/> answers: a track to play, then a silence before it is asked again; or only a
/// silence. Make one with <see cref="Track"/>, <see cref="Looping"/> or <see cref="Quiet"/>.
/// </summary>
public readonly record struct MusicCue
{
	/// <summary>The track, or an invalid reference for a cue that is only silence.</summary>
	public AssetRef<AudioClip> Clip { get; init; }

	/// <summary>Plays the track until the layer is covered or repicks, instead of once.</summary>
	public bool Loop { get; init; }

	/// <summary>The silence after the track, or the whole cue when it has no track.</summary>
	public TimeSpan Silence { get; init; }

	/// <summary>The silence lasts until the layer is covered or repicks.</summary>
	public bool IsSilentForever { get; init; }

	public bool HasClip => Clip.IsValid;

	/// <summary>Silence until something changes, as a <see cref="MusicLayer.Silence"/> layer plays.</summary>
	public static MusicCue SilenceForever { get; } = new() { IsSilentForever = true };

	/// <summary>Plays <paramref name="clip"/> once, then is quiet for <paramref name="silenceAfter"/>.</summary>
	public static MusicCue Track(AssetRef<AudioClip> clip, TimeSpan silenceAfter = default)
	{
		return new MusicCue
		{
			Clip = clip,
			Silence = silenceAfter < TimeSpan.Zero ? TimeSpan.Zero : silenceAfter
		};
	}

	/// <summary>Plays <paramref name="clip"/> over and over.</summary>
	public static MusicCue Looping(AssetRef<AudioClip> clip)
	{
		return new MusicCue
		{
			Clip = clip,
			Loop = true
		};
	}

	/// <summary>Is quiet for <paramref name="duration"/>, then asks again.</summary>
	public static MusicCue Quiet(TimeSpan duration)
	{
		return new MusicCue
		{
			Silence = duration < TimeSpan.Zero ? TimeSpan.Zero : duration
		};
	}
}
