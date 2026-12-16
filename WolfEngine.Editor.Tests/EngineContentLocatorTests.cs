namespace WolfEngine.Editor.Tests;

/// <summary>A process that is not the packaged editor finds the engine's content in the source tree.</summary>
[TestFixture]
public sealed class EngineContentLocatorTests
{
	private string _root = string.Empty;

	[SetUp]
	public void SetUp()
	{
		_root = Path.Combine(Path.GetTempPath(), "WolfEngineContentLocatorTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_root);
	}

	[TearDown]
	public void TearDown()
	{
		if (Directory.Exists(_root))
		{
			Directory.Delete(_root, recursive: true);
		}
	}

	[Test]
	public void AToolInAGame_FindsTheEngineSubmoduleAboveIt()
	{
		var engineProject = CreateEngineProject(Path.Combine(_root, "Game", "WolfEngine", "WolfEngine"));
		var toolOutput = CreateFolder(Path.Combine(_root, "Game", "Tools", "Importer", "bin", "Debug", "net10.0"));

		var found = EngineContentLocator.Find(toolOutput, Path.Combine(_root, "Game"));

		Assert.That(found, Is.EqualTo(engineProject));
	}

	[Test]
	public void AnEngineBuild_FindsTheEngineProjectBesideIt()
	{
		var engineProject = CreateEngineProject(Path.Combine(_root, "Engine", "WolfEngine"));
		var editorOutput = CreateFolder(Path.Combine(_root, "Engine", "WolfEngine.Editor", "bin", "Debug", "net10.0"));

		var found = EngineContentLocator.Find(editorOutput, Path.Combine(_root, "Game"));

		Assert.That(found, Is.EqualTo(engineProject));
	}

	[Test]
	public void AToolBuiltOutsideTheSourceTree_FindsTheEngineAboveTheProject()
	{
		var engineProject = CreateEngineProject(Path.Combine(_root, "Game", "WolfEngine", "WolfEngine"));
		var toolOutput = CreateFolder(Path.Combine(_root, "Cache", "Tool", "bin"));

		var found = EngineContentLocator.Find(toolOutput, Path.Combine(_root, "Game"));

		Assert.That(found, Is.EqualTo(engineProject));
	}

	[Test]
	public void APackagedEditor_UsesTheContentBesideIt()
	{
		var packaged = CreateFolder(Path.Combine(_root, "Editor"));
		CreateFolder(Path.Combine(packaged, "BuiltInContent", "Assets"));
		CreateFolder(Path.Combine(packaged, "Shaders", "Geometry"));
		File.WriteAllText(Path.Combine(packaged, "Shaders", "Geometry", "gbuffer.slang"), string.Empty);

		var found = EngineContentLocator.Find(packaged, Path.Combine(_root, "Game"));

		Assert.That(found, Is.EqualTo(packaged));
	}

	[Test]
	public void NoEngineAnywhere_Throws()
	{
		var toolOutput = CreateFolder(Path.Combine(_root, "Tool", "bin"));
		var project = CreateFolder(Path.Combine(_root, "Game"));

		Assert.Throws<DirectoryNotFoundException>(() => EngineContentLocator.Find(toolOutput, project));
	}

	private static string CreateEngineProject(string folder)
	{
		CreateFolder(folder);
		File.WriteAllText(Path.Combine(folder, "WolfEngine.csproj"), "<Project />");

		return Path.GetFullPath(folder);
	}

	private static string CreateFolder(string folder)
	{
		Directory.CreateDirectory(folder);

		return Path.GetFullPath(folder);
	}
}
