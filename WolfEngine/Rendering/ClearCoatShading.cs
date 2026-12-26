namespace WolfEngine;

/// <summary>
/// A thin, clear layer over a material's surface that reflects on its own, such as varnish on wood, lacquer on paint
/// or glaze on pottery. The surface under it keeps its own colour, metalness and roughness.
/// </summary>
/// <remarks>
/// Set it on <see cref="Material.ClearCoat"/>. The coat follows the material's normal map, so it cannot be smooth over a
/// bumpy surface. The alpha channel of <see cref="Material.OrmTexture"/> scales <see cref="Strength"/>, to coat only part
/// of a surface.
/// </remarks>
public readonly record struct ClearCoatShading
{
	public ClearCoatShading(float strength, float roughness)
	{
		Strength = strength;
		Roughness = roughness;
	}

	/// <summary>How much of the coat there is, from 0 for none to 1 for a full layer.</summary>
	public float Strength { get; }

	/// <summary>How blurred the coat's reflections are, from 0 for a polished coat to 1 for a dull one.</summary>
	public float Roughness { get; }
}
