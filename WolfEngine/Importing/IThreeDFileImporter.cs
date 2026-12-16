using WolfEngine.AssetPipeline;

namespace WolfEngine.Importing;

public interface IThreeDFileImporter
{
    internal ImportedScene Import(string filename, ModelImportSettings settings);
}
