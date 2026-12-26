using WolfEngine.ECS;
using WolfEngine.Rendering;

namespace WolfEngine;

/// <summary>
/// Separate flakes on a surface that flash as they face the sun, such as metallic paint, sand or snow. Close by, single
/// flakes sparkle; further away, more of them share a pixel and they blend into the surface's smooth highlight.
/// </summary>
/// <remarks>
/// Set it on <see cref="Material.Glints"/>. Glints break up the surface's own highlight and add no light, so they show
/// where that highlight falls: a rougher surface sparkles over a wider area, but with fewer flakes at a time. Only the sun, the first directional light,
/// makes them, and only on opaque and alpha-tested surfaces.
/// </remarks>
public readonly record struct GlintShading
{
	public GlintShading(float flakeSize, float brightness)
	{
		FlakeSize = flakeSize;
		Brightness = brightness;
	}

	/// <summary>The size of a flake in millimetres. Smaller flakes are more numerous, and blend together sooner.</summary>
	public float FlakeSize { get; }

	/// <summary>
	/// How many times brighter a flake is than the sun's highlight on a polished surface, whatever the roughness of the
	/// surface it is in. Flakes get rarer by as much as they get brighter.
	/// </summary>
	public float Brightness { get; }
}

/// <summary>The glints of a material or a terrain layer; see <see cref="GlintShading"/> for what each setting does.</summary>
public sealed class GlintSettings
{
	[Unit("mm")]
	public float FlakeSize { get; set; } = 0.5f;

	public float Brightness { get; set; } = 10.0f;

	internal GlintShading ToShading()
	{
		return new GlintShading(
			Math.Clamp(FlakeSize, GpuGlints.MinFlakeSize, GpuGlints.MaxFlakeSize),
			Math.Clamp(Brightness, GpuGlints.MinBrightness, GpuGlints.MaxBrightness));
	}
}
