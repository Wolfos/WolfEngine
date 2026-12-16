using WolfEngine.AssetPipeline;

namespace WolfEngine.Importing;

/// <summary>Reads a 3D source file (glTF, FBX, OBJ and the other formats Assimp reads) into an imported scene.</summary>
internal interface IThreeDFileImporter
{
	ImportedScene Import(string filename, ModelImportSettings settings);
}
