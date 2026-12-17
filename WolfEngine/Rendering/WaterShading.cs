using System.Numerics;

namespace WolfEngine;

/// <summary>
/// The water shading model of a material: a transparent surface that refracts and absorbs what is under it, reflects
/// the sky, and moves its normals and foam with the water map's flow. The material's colour is the light the water
/// scatters back, its normal texture the ripples and its albedo texture the foam. See docs/water.md.
/// </summary>
public readonly record struct WaterShading
{
	public WaterShading(
		Vector3 absorptionPerMeter,
		float foamAmount,
		float normalTilingMeters,
		float refractionStrength,
		float shoreFadeMeters,
		float flowNormalStrength)
	{
		AbsorptionPerMeter = absorptionPerMeter;
		FoamAmount = foamAmount;
		NormalTilingMeters = normalTilingMeters;
		RefractionStrength = refractionStrength;
		ShoreFadeMeters = shoreFadeMeters;
		FlowNormalStrength = flowNormalStrength;
	}

	/// <summary>
	/// How much of each colour the water absorbs per metre light travels through it. Clear water absorbs red most, so
	/// deep water turns blue-green; sediment adds blue absorption and turns it brown.
	/// </summary>
	public Vector3 AbsorptionPerMeter { get; }

	/// <summary>Scales all foam: from the body's points, from steep stretches and along the shore.</summary>
	public float FoamAmount { get; }

	/// <summary>How many metres the normal texture covers before it repeats.</summary>
	public float NormalTilingMeters { get; }

	/// <summary>How far the ripples bend what is seen through the surface, as a fraction of the screen.</summary>
	public float RefractionStrength { get; }

	/// <summary>How deep the water is where its edge has faded in fully, in metres, so it meets the shore softly.</summary>
	public float ShoreFadeMeters { get; }

	/// <summary>How strongly fast flow stretches and sharpens the ripples, 0 to 1.</summary>
	public float FlowNormalStrength { get; }
}
