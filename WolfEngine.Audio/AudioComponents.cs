using System.Text.Json.Serialization;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;

namespace WolfEngine.Audio;

/// <summary>
/// A sound that plays from its entity's position, such as a waterfall, a torch or ambience in a room.
/// <see cref="SpatialAudioSystem"/> plays it while <see cref="Playing"/> is set and follows the entity as it moves.
/// </summary>
/// <remarks>
/// Set <see cref="Playing"/> to start and stop the sound from gameplay; a sound that is not looping clears it when it
/// ends. Volume and pitch changes take effect the next frame. For one-off sounds at a point, such as an impact, call
/// <see cref="IAudioService.PlaySfx"/> with <see cref="AudioPlaybackOptions.Spatial"/> instead.
/// A looping sound holds no voice while the listener is beyond <see cref="MaxDistance"/>, and starts from the beginning
/// when the listener comes within it again. A looping sound whose voice another sound took starts again when one is free.
/// </remarks>
public struct AudioSource : IEntityComponent
{
	public AssetRef<AudioClip> Clip;

	/// <summary>Whether the sound should be playing. Set in the scene to play it as soon as the scene starts.</summary>
	public bool Playing;

	public bool Loop;

	public AudioBus Bus;

	/// <summary>In decibels; 0 plays the clip as authored. See <see cref="AudioVolume"/>.</summary>
	[Unit("dB")]
	public float Volume;

	/// <summary>Playback speed, from 0.125 to 8.</summary>
	public float Pitch;

	/// <summary>When voices run out, a sound steals a voice from one with an equal or lower priority.</summary>
	public int Priority;

	/// <summary>From 0, a plain 2D sound, to 1, fully positional.</summary>
	public float SpatialBlend;

	public AudioFalloff Falloff;

	/// <summary>Within this distance, in metres, the sound plays at full volume.</summary>
	[Unit("m")]
	public float MinDistance;

	/// <summary>Distance in metres from which the positional sound is silent, whatever the falloff.</summary>
	[Unit("m")]
	public float MaxDistance;

	/// <summary>The curve for <see cref="AudioFalloff.Curve"/>; key distances are a fraction of <see cref="MaxDistance"/>.</summary>
	public AudioFalloffKey[] FalloffCurve;

	/// <summary>How strongly motion shifts the pitch. 0 turns the Doppler effect off and 1 is physically correct.</summary>
	public float DopplerLevel;

	/// <summary>Seconds to fade in over when the sound starts.</summary>
	[Unit("s")]
	public float FadeInSeconds;

	/// <summary>Seconds to fade out over when <see cref="Playing"/> is cleared or the entity is disabled.</summary>
	[Unit("s")]
	public float FadeOutSeconds;

	/// <summary>Keeps playing while the game world is paused, as a menu's own sounds should. World sounds leave it off.</summary>
	public bool IgnoreGamePause;

	/// <summary>
	/// The voice playing this sound, for <see cref="IAudioService.TryGetVoiceState"/>; invalid while it isn't playing and
	/// while a looping sound holds no voice.
	/// </summary>
	[JsonIgnore]
	public AudioPlaybackHandle Handle { get; internal set; }

	public void ApplyDefaultValues(World world, Entity entity)
	{
		Bus = AudioBus.Sfx;
		Volume = 0.0f;
		Pitch = 1.0f;
		Priority = 128;
		SpatialBlend = 1.0f;
		Falloff = AudioFalloff.InverseDistance;
		MinDistance = AudioSpatialSettings.DefaultMinDistance;
		MaxDistance = AudioSpatialSettings.DefaultMaxDistance;
		FalloffCurve = [];
	}

	public static AudioSource CreateDefault()
	{
		var source = new AudioSource();
		source.ApplyDefaultValues(null!, new Entity());

		return source;
	}

	/// <summary>The positional settings the voice uses, from this component's fields.</summary>
	public readonly AudioSpatialSettings GetSpatialSettings()
	{
		return new AudioSpatialSettings
		{
			SpatialBlend = SpatialBlend,
			MinDistance = MinDistance,
			MaxDistance = MaxDistance,
			Falloff = Falloff,
			FalloffCurve = FalloffCurve,
			DopplerLevel = DopplerLevel
		};
	}
}

/// <summary>
/// Where positional sounds are heard from, normally the camera's entity. With several listeners the first enabled one
/// is used; with none, <see cref="SpatialAudioSystem"/> listens from the first camera.
/// </summary>
public struct AudioListener : IEntityComponent
{
}
