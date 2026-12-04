using System.Numerics;

namespace WolfEngine.Audio;

/// <summary>How a positional sound gets quieter between <see cref="AudioSpatialSettings.MinDistance"/> and <see cref="AudioSpatialSettings.MaxDistance"/>.</summary>
public enum AudioRolloffMode
{
	/// <summary>
	/// Inverse distance, the way real sound falls off: full volume up to the minimum distance, then
	/// <c>MinDistance / distance</c>, so it halves every time the distance doubles. It stops getting quieter at the
	/// maximum distance and stays at that level beyond it.
	/// </summary>
	Logarithmic,

	/// <summary>Full volume at the minimum distance, falling in a straight line to silence at the maximum distance.</summary>
	Linear,

	/// <summary>
	/// Follows <see cref="AudioSpatialSettings.CustomRolloff"/>, whose key distances are a fraction of the maximum
	/// distance: 0 at the source and 1 at <see cref="AudioSpatialSettings.MaxDistance"/>. Beyond the maximum distance
	/// the last key holds.
	/// </summary>
	Custom
}

/// <summary>One point of a custom rolloff curve. The curve is piecewise linear between keys.</summary>
public struct AudioRolloffKey
{
	public AudioRolloffKey(float distance, float gain)
	{
		Distance = distance;
		Gain = gain;
	}

	/// <summary>Distance as a fraction of the maximum distance, from 0 at the source to 1 at the maximum distance.</summary>
	public float Distance;

	/// <summary>Volume at that distance, from 0 to 1.</summary>
	public float Gain;
}

/// <summary>How a sound is placed in the world: how it fades with distance, how much of it is positional, and its Doppler shift.</summary>
public struct AudioSpatialSettings
{
	public const float DefaultMinDistance = 1.0f;
	public const float DefaultMaxDistance = 500.0f;

	/// <summary>
	/// From 0, a plain 2D sound with no attenuation or panning, to 1, fully positional. Values between blend the two,
	/// so a sound can stay partly audible and centred at any distance.
	/// </summary>
	public float SpatialBlend;

	/// <summary>Within this distance, in metres, the sound plays at full volume.</summary>
	public float MinDistance;

	/// <summary>Distance in metres at which attenuation ends: silent for Linear, constant beyond it for Logarithmic.</summary>
	public float MaxDistance;

	public AudioRolloffMode Rolloff;

	/// <summary>Keys for <see cref="AudioRolloffMode.Custom"/>, in any order. Without keys the sound does not attenuate.</summary>
	public AudioRolloffKey[]? CustomRolloff;

	/// <summary>How strongly relative motion shifts the pitch. 0 turns the Doppler effect off and 1 is physically correct.</summary>
	public float DopplerLevel;

	/// <summary>A fully positional sound with logarithmic rolloff from 1 to 500 metres and no Doppler effect.</summary>
	public static AudioSpatialSettings Default => new()
	{
		SpatialBlend = 1.0f,
		MinDistance = DefaultMinDistance,
		MaxDistance = DefaultMaxDistance,
		Rolloff = AudioRolloffMode.Logarithmic
	};
}

/// <summary>Where the sounds are heard from, normally the camera. +X is the listener's right, +Y up and +Z forward.</summary>
public readonly record struct AudioListenerState(Vector3 Position, Quaternion Rotation, Vector3 Velocity)
{
	/// <summary>At the world origin, looking down +Z.</summary>
	public static AudioListenerState Origin { get; } = new(Vector3.Zero, Quaternion.Identity, Vector3.Zero);
}

/// <param name="Distance">From the listener to the source, in metres.</param>
/// <param name="Gain">Volume multiplier from distance, with the spatial blend applied.</param>
/// <param name="Pan">From -1, fully left, through 0, centred, to 1, fully right.</param>
/// <param name="PitchFactor">Pitch multiplier from the Doppler effect; 1 without it.</param>
public readonly record struct AudioSpatialResult(float Distance, float Gain, float Pan, float PitchFactor)
{
	/// <summary>What a non-positional sound gets: full volume, centred and unshifted.</summary>
	public static AudioSpatialResult NonSpatial { get; } = new(0.0f, 1.0f, 0.0f, 1.0f);
}

/// <summary>
/// The attenuation, panning and Doppler math for positional sounds. The audio thread runs it for every positional
/// voice; it is public so gameplay and tools can predict what a sound will do.
/// </summary>
public static class AudioSpatializer
{
	/// <summary>Speed of sound in air, in metres per second.</summary>
	public const float SpeedOfSound = 343.0f;

	/// <summary>The smallest distance attenuation divides by, so a minimum distance of 0 doesn't divide by zero.</summary>
	public const float MinimumMinDistance = 0.01f;

	public const float MinimumPitchFactor = 0.5f;
	public const float MaximumPitchFactor = 2.0f;

	private const float CoincidentDistance = 0.0001f;

	// Relative speeds at or above the speed of sound have no meaningful Doppler shift (and would divide by zero).
	private const float MaximumDopplerSpeed = SpeedOfSound * 0.5f;

	/// <summary>Everything the listener hears of a source at <paramref name="sourcePosition"/>.</summary>
	public static AudioSpatialResult Compute(
		Vector3 sourcePosition,
		Vector3 sourceVelocity,
		in AudioSpatialSettings settings,
		in AudioListenerState listener)
	{
		var blend = Math.Clamp(Sanitize(settings.SpatialBlend, 0.0f), 0.0f, 1.0f);
		var distance = Vector3.Distance(sourcePosition, listener.Position);
		if (float.IsFinite(distance) == false)
		{
			return AudioSpatialResult.NonSpatial;
		}

		var attenuation = EvaluateRolloff(distance, settings);
		var pan = ComputePan(sourcePosition, listener);
		var doppler = ComputeDopplerFactor(sourcePosition, sourceVelocity, listener, settings.DopplerLevel);

		var gain = 1.0f + (attenuation - 1.0f) * blend;
		var pitchFactor = 1.0f + (doppler - 1.0f) * blend;

		return new AudioSpatialResult(distance, gain, pan * blend, pitchFactor);
	}

	/// <summary>The volume multiplier, from 0 to 1, that the rolloff gives at <paramref name="distance"/> metres.</summary>
	public static float EvaluateRolloff(float distance, in AudioSpatialSettings settings)
	{
		var minDistance = MathF.Max(Sanitize(settings.MinDistance, AudioSpatialSettings.DefaultMinDistance), MinimumMinDistance);
		var maxDistance = MathF.Max(Sanitize(settings.MaxDistance, AudioSpatialSettings.DefaultMaxDistance), minDistance);
		distance = MathF.Max(Sanitize(distance, 0.0f), 0.0f);

		switch (settings.Rolloff)
		{
			case AudioRolloffMode.Linear:
			{
				if (distance <= minDistance)
				{
					return 1.0f;
				}

				if (distance >= maxDistance)
				{
					return 0.0f;
				}

				return 1.0f - (distance - minDistance) / (maxDistance - minDistance);
			}

			case AudioRolloffMode.Custom:
			{
				return EvaluateCustomRolloff(settings.CustomRolloff, distance / maxDistance);
			}

			default:
			{
				var clamped = Math.Clamp(distance, minDistance, maxDistance);

				return minDistance / clamped;
			}
		}
	}

	/// <summary>
	/// Where the source sits left to right from the listener's point of view: the sine of its angle from straight ahead,
	/// from -1 at the listener's left through 0 ahead or behind to 1 at the right. A source on the listener is centred.
	/// </summary>
	public static float ComputePan(Vector3 sourcePosition, in AudioListenerState listener)
	{
		var offset = sourcePosition - listener.Position;
		var length = offset.Length();
		if (length < CoincidentDistance || float.IsFinite(length) == false)
		{
			return 0.0f;
		}

		var rotation = IsUsableRotation(listener.Rotation)
			? Quaternion.Normalize(listener.Rotation)
			: Quaternion.Identity;
		var local = Vector3.Transform(offset, Quaternion.Conjugate(rotation));

		return Math.Clamp(local.X / length, -1.0f, 1.0f);
	}

	/// <summary>
	/// The pitch multiplier from the listener and source moving towards or away from each other: above 1 while they
	/// close in, below 1 while they separate. 1 when <paramref name="dopplerLevel"/> is 0.
	/// </summary>
	public static float ComputeDopplerFactor(
		Vector3 sourcePosition,
		Vector3 sourceVelocity,
		in AudioListenerState listener,
		float dopplerLevel)
	{
		dopplerLevel = Sanitize(dopplerLevel, 0.0f);
		if (dopplerLevel <= 0.0f)
		{
			return 1.0f;
		}

		var offset = sourcePosition - listener.Position;
		var length = offset.Length();
		if (length < CoincidentDistance || float.IsFinite(length) == false)
		{
			return 1.0f;
		}

		// Both speeds are measured along the line from the listener to the source: positive means moving away from the
		// listener for the source, and towards the source for the listener.
		var direction = offset / length;
		var sourceSpeed = ClampSpeed(Vector3.Dot(Sanitize(sourceVelocity), direction) * dopplerLevel);
		var listenerSpeed = ClampSpeed(Vector3.Dot(Sanitize(listener.Velocity), direction) * dopplerLevel);
		var factor = (SpeedOfSound + listenerSpeed) / (SpeedOfSound + sourceSpeed);

		return Math.Clamp(factor, MinimumPitchFactor, MaximumPitchFactor);
	}

	private static float EvaluateCustomRolloff(AudioRolloffKey[]? keys, float normalizedDistance)
	{
		if (keys is null || keys.Length == 0)
		{
			return 1.0f;
		}

		// Authored keys may be in any order. Curves are a handful of keys, so finding the neighbours directly is cheaper
		// than sorting a copy on the audio thread.
		var hasBelow = false;
		var hasAbove = false;
		var below = default(AudioRolloffKey);
		var above = default(AudioRolloffKey);
		for (var i = 0; i < keys.Length; i++)
		{
			var key = keys[i];
			if (float.IsFinite(key.Distance) == false || float.IsFinite(key.Gain) == false)
			{
				continue;
			}

			if (key.Distance <= normalizedDistance)
			{
				if (hasBelow == false || key.Distance >= below.Distance)
				{
					below = key;
					hasBelow = true;
				}
			}
			else if (hasAbove == false || key.Distance < above.Distance)
			{
				above = key;
				hasAbove = true;
			}
		}

		float gain;
		if (hasBelow && hasAbove)
		{
			var span = above.Distance - below.Distance;
			var blend = span > 0.0f ? (normalizedDistance - below.Distance) / span : 1.0f;
			gain = below.Gain + (above.Gain - below.Gain) * blend;
		}
		else if (hasBelow)
		{
			gain = below.Gain;
		}
		else if (hasAbove)
		{
			gain = above.Gain;
		}
		else
		{
			return 1.0f;
		}

		return Math.Clamp(gain, 0.0f, 1.0f);
	}

	private static bool IsUsableRotation(Quaternion rotation)
	{
		var lengthSquared = rotation.LengthSquared();

		return float.IsFinite(lengthSquared) && lengthSquared > 1e-6f;
	}

	private static float ClampSpeed(float speed) => Math.Clamp(speed, -MaximumDopplerSpeed, MaximumDopplerSpeed);

	private static float Sanitize(float value, float fallback) => float.IsFinite(value) ? value : fallback;

	private static Vector3 Sanitize(Vector3 value)
	{
		if (float.IsFinite(value.X) == false ||
		    float.IsFinite(value.Y) == false ||
		    float.IsFinite(value.Z) == false)
		{
			return Vector3.Zero;
		}

		return value;
	}
}
