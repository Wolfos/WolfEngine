using WolfEngine.ECS;

namespace WolfEngine.Rendering;

[DefaultIcon("light")]
public struct Light: IEntityComponent
{
	public Light()
	{
	}

	public LightType Type;
	public float Intensity;
	[Unit("m")]
	public float Range;
	public ColorRGBA Color;
	public bool HorizonFade;

	/// <summary>
	/// How dark this light's shadows are, in 0..1. At 1 a shadow blocks the light completely; at 0.6 the shadowed
	/// side keeps 40% of it. Only the shadowed directional light, the first enabled one, casts shadows.
	/// </summary>
	public float ShadowStrength = 1.0f;

	/// <summary>
	/// Apparent diameter of a directional light in degrees for PCSS shadows. Defaults to 0.545°.
	/// Rendering clamps the angle to 0–20°. Zero uses a single bilinear shadow comparison.
	/// </summary>
	public float AngularDiameter = 0.545f;

	internal static float ClampAngularDiameter(float degrees) =>
		float.IsFinite(degrees) ? Math.Clamp(degrees, 0.0f, 20.0f) : 0.545f;

	/// <summary>
	/// Gives a light added in the editor the defaults above. The editor adds components as zeroed structs, which
	/// would leave a new light without shadows.
	/// </summary>
	public void ApplyDefaultValues(World world, Entity entity)
	{
		this = new Light();
	}
}

public enum LightType
{
	Directional, Point
}
