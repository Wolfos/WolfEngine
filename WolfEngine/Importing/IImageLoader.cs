namespace WolfEngine.Importing;

internal interface IImageLoader
{
	ImportedTexture Load(string path, TextureSemantic semantic);
	ImportedTexture LoadEmbedded(byte[] data, TextureSemantic semantic, string nameHint);
}
