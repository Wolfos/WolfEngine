namespace WolfEngine.Editor.UI;

internal interface IIconManager
{
	nint Get(string name);
	bool TryGet(string name, out nint textureId);
	IReadOnlyList<string> GetNames();
}
