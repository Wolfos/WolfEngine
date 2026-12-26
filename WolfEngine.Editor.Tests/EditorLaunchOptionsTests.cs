namespace WolfEngine.Editor.Tests;

public sealed class EditorLaunchOptionsTests
{
	private string _install = null!;

	[SetUp]
	public void SetUp()
	{
		_install = Path.Combine(Path.GetTempPath(), "wolf-launch-" + Guid.NewGuid().ToString("N"));
		var content = Path.Combine(_install, "WolfEngine");
		Directory.CreateDirectory(Path.Combine(content, "BuiltInContent", "Assets"));
		Directory.CreateDirectory(Path.Combine(content, "Shaders", "Geometry"));
		File.WriteAllText(Path.Combine(content, "Shaders", "Geometry", "gbuffer.slang"), string.Empty);
	}

	[TearDown]
	public void TearDown() => Directory.Delete(_install, true);

	[Test]
	public void TryParse_NoArguments_KeepsTheDefaults()
	{
		Assert.That(EditorLaunchOptions.TryParse([], out var options, out _), Is.True);
		Assert.That(options!.ProjectPath, Is.Null);
		Assert.That(options.CreateProject, Is.False);
		Assert.That(options.EngineContentRoot, Is.Null);
		Assert.That(options.RemainingArguments, Is.Empty);
	}

	[TestCase("")]
	[TestCase("WolfEngine")]
	public void TryParse_ProjectAndContentRoot_AcceptsInstallOrContentFolder(string subfolder)
	{
		var parsed = EditorLaunchOptions.TryParse(
			["--project", "My_Game", "--content-root", Path.Combine(_install, subfolder)], out var options, out var error);

		Assert.That(parsed, Is.True, error);
		Assert.That(options!.ProjectPath, Is.EqualTo(Path.GetFullPath("My_Game")));
		Assert.That(options.EngineContentRoot, Is.EqualTo(Path.Combine(_install, "WolfEngine")));
	}

	[Test]
	public void FindCheckout_ReturnsTheInstallOnlyWhenItHoldsTheEngineProject()
	{
		var content = Path.Combine(_install, "WolfEngine");
		Assert.That(EngineContentLocator.FindCheckout(content), Is.Null);

		File.WriteAllText(Path.Combine(content, "WolfEngine.csproj"), "<Project />");
		Assert.That(EngineContentLocator.FindCheckout(content), Is.EqualTo(_install));
	}

	[Test]
	public void TryParse_CaptureCommand_IsLeftForAutomation()
	{
		string[] capture = ["--project", "My_Game", "--scene", "A.scene.json", "--frames", "1", "--capture", "a.png"];

		Assert.That(EditorLaunchOptions.TryParse([.. capture, "--content-root", _install], out var options, out _), Is.True);
		Assert.That(options!.ProjectPath, Is.Null);
		Assert.That(options.RemainingArguments, Is.EqualTo(capture));
	}

	[Test]
	public void CreateAcceptsContentRootAndMissingParentsWithoutWriting()
	{
		var path = Path.Combine(_install, "New", "Mon jeu 雪");
		Assert.That(EditorLaunchOptions.TryParse(["--content-root", _install, "--create-project", path], out var options, out var error), Is.True, error);
		Assert.That(options!.CreateProject, Is.True);
		Assert.That(options.ProjectPath, Is.EqualTo(path));
		Assert.That(options.EngineContentRoot, Is.EqualTo(Path.Combine(_install, "WolfEngine")));
		Assert.That(Directory.Exists(path), Is.False);
	}

	[Test]
	public void CreateRejectsInvalidOrConflictingDestinations()
	{
		var file = Path.Combine(_install, "file");
		File.WriteAllText(file, "keep");
		foreach (var invalid in new[] { file, _install, "..", "Bad|Name", "NUL", "" })
			Assert.That(EditorLaunchOptions.TryParse(["--create-project", invalid], out _, out _), Is.False);
		Assert.That(EditorLaunchOptions.TryParse(["--create-project"], out _, out _), Is.False);
		Assert.That(EditorLaunchOptions.TryParse(["--project", "A", "--create-project", "B"], out _, out _), Is.False);
		Assert.That(File.ReadAllText(file), Is.EqualTo("keep"));
	}

	[Test]
	public void TryParse_InvalidContentRoot_ReturnsError()
	{
		Assert.That(EditorLaunchOptions.TryParse(["--content-root"], out _, out var missing), Is.False);
		Assert.That(missing, Is.Not.Empty);
		Assert.That(EditorLaunchOptions.TryParse(["--content-root", Path.Combine(_install, "nope")], out _, out var wrong), Is.False);
		Assert.That(wrong, Is.Not.Empty);
	}
}
