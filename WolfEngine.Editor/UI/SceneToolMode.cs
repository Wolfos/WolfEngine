namespace WolfEngine.Editor.UI;

internal enum SceneToolMode
{
	Transform,
	Terrain
}

internal enum TerrainTool
{
	RaiseLower,
	Flatten,
	Smooth,
	Brush,
	Eyedropper,
	Pen,
	Foliage,

	/// <summary>Adds and removes the terrain's tiles. See <see cref="TerrainTileToolController"/>.</summary>
	Tiles
}
