namespace WolfEngine.Importing;

/// <summary>Reads a 3D source file (glTF, FBX, OBJ and the other formats Assimp reads) into an imported scene.</summary>
internal interface IThreeDFileImporter
{
	/// <param name="filename">The source file, absolute or relative to the application folder.</param>
	/// <param name="scaleFactor">
	/// The uniform scale baked into the scene's vertices, bone offsets, animation position keys and node translations,
	/// so the imported hierarchy carries no scale. Positive and finite.
	/// </param>
	ImportedScene Import(string filename, float scaleFactor);
}
