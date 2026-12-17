using WolfEngine.ECS;

namespace WolfEngine.Rendering;

/// <summary>
/// Draws a screen-space outline around one placed foliage instance of this entity's terrain, as
/// <see cref="OutlineHighlight"/> does around an entity's own mesh. The editor adds this to the terrain whose foliage
/// instance is selected, since an instance has no entity to put a component on.
/// </summary>
[ExcludeFromEditor, NotSerialized]
internal struct FoliageOutlineHighlight : IEntityComponent
{
	/// <summary>The outlined instance. Nothing is outlined when the terrain has no instance with this id.</summary>
	public FoliageInstanceId Instance;

	public ColorRGBA Color;

	/// <summary>Border width in display pixels, held constant at any distance.</summary>
	public float ThicknessPixels;
}
