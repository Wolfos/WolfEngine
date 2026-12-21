namespace WolfEngine.Audio;

/// <summary>
/// Volumes are in decibels. 0 plays a sound as it was authored, every -6 about halves its amplitude, and
/// <see cref="Silence"/> is silent. Use this to convert from and to a linear multiplier, such as for a settings slider
/// that runs from 0 to 1.
/// </summary>
/// <remarks>
/// <code>audio.SetBusVolume(AudioBus.Music, AudioVolume.FromGain(musicSlider));</code>
/// </remarks>
public static class AudioVolume
{
	/// <summary>The quietest volume. It and anything below it is silent.</summary>
	public const float Silence = -80.0f;

	/// <summary>The loudest volume, about four times the amplitude.</summary>
	public const float Maximum = 12.0f;

	/// <summary>The linear multiplier of a volume in decibels. 0 is 1, and <see cref="Silence"/> is 0.</summary>
	public static float ToGain(float volume)
	{
		if (float.IsNaN(volume)) return 1.0f;
		if (volume <= Silence) return 0.0f;

		return MathF.Pow(10.0f, MathF.Min(volume, Maximum) / 20.0f);
	}

	/// <summary>The volume in decibels of a linear multiplier. 1 is 0, and 0 is <see cref="Silence"/>.</summary>
	public static float FromGain(float gain)
	{
		if (float.IsNaN(gain)) return 0.0f;
		if (gain <= 0.0f) return Silence;

		return Math.Clamp(20.0f * MathF.Log10(gain), Silence, Maximum);
	}
}
