namespace WolfEngine;

/// <summary>Which view directions an impostor's frames cover.</summary>
public enum ImpostorProjection
{
	/// <summary>
	/// Directions from above the horizon only, mapped by a hemi-octahedron: twice the frames per direction of
	/// <see cref="Sphere"/> for objects never seen from below, such as trees.
	/// </summary>
	Hemisphere = 0,

	/// <summary>Every direction, mapped by a full octahedron.</summary>
	Sphere = 1
}

/// <summary>
/// The impostor shading model of a material: an octahedral impostor, a camera-facing card that shows an object baked
/// from a grid of view directions. Its albedo texture holds albedo and coverage, its normal texture the object-space
/// normal and depth, and its ORM texture occlusion, roughness, metallic and foliage translucency, each as a grid of
/// <see cref="FramesPerSide"/> by <see cref="FramesPerSide"/> frames. It draws in the impostor lane, which blends the
/// three frames nearest the view direction, offsets them by depth and writes the surface's depth, so it is lit and
/// shadowed like the meshes it replaces. The card's entity maps the baked bounding sphere to the unit sphere. See
/// docs/impostors.md.
/// </summary>
public readonly record struct ImpostorShading
{
	public const int MinFramesPerSide = 2;

	/// <summary>The most frames per side the lane's frame indices can name.</summary>
	public const int MaxFramesPerSide = 32;

	public ImpostorShading(int framesPerSide, ImpostorProjection projection, float atlasCoverage = 1.0f)
	{
		FramesPerSide = Math.Clamp(framesPerSide, MinFramesPerSide, MaxFramesPerSide);
		Projection = projection;
		AtlasCoverage = float.IsFinite(atlasCoverage) ? Math.Clamp(atlasCoverage, 0.01f, 1.0f) : 1.0f;
	}

	/// <summary>Frames along each side of the atlas.</summary>
	public int FramesPerSide { get; }

	public ImpostorProjection Projection { get; }

	/// <summary>
	/// The fraction of each atlas side the frames fill, from its top-left corner. A frame count that does not divide the
	/// atlas leaves a few unused texels, rather than giving the atlas a size that does not halve into whole mips.
	/// </summary>
	public float AtlasCoverage { get; }
}
