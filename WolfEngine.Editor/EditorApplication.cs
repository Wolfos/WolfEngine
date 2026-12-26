using Microsoft.Extensions.DependencyInjection;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Automation;
using WolfEngine.Editor.Tooling;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.ECS;
using WolfEngine.Physics;
using WolfEngine.Platform;
using WolfEngine.Rendering.UI;
using WolfEngine.Rendering.Shaders;
using WolfEngine.UI;

namespace WolfEngine.Editor;

/// <summary>Reusable host for the editor's service graph, update thread, and render loop.</summary>
internal sealed class EditorApplication : IDisposable
{
	private readonly ServiceProvider _services;
	private bool _disposed;

	private EditorApplication(ServiceProvider services) => _services = services;

	/// <summary>Registers every service the editor runs with, as <see cref="Create"/> does.</summary>
	internal static void AddEditorServices(IServiceCollection services, string engineContentRoot)
	{
		WolfEngine.ConfigureServices(services);
		services.AddWolfEngineGameplayUi();
		services.AddEditorToolingShaders(new EngineShaderOptions
		{
			EngineContentRoot = engineContentRoot,
			NoProjectCacheRoot = EngineShaderOptions.DefaultNoProjectCacheRoot
		});
		services.AddEditorToolingImporter();
		Program.ConfigureServices(services);
		services.AddEngineAssetMount(engineContentRoot);
	}

	public static EditorApplication Create(string? engineContentRoot = null)
	{
		var services = new ServiceCollection();
		engineContentRoot ??= Directory.Exists(Path.Combine(AppContext.BaseDirectory, "BuiltInContent", "Assets")) &&
		                      File.Exists(Path.Combine(AppContext.BaseDirectory, "Shaders", "Geometry", "gbuffer.slang"))
			? AppContext.BaseDirectory
			: Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "WolfEngine"));
		AddEditorServices(services, engineContentRoot);
		var provider = services.BuildServiceProvider();
		provider.GetRequiredService<IUiFrameProvider>().DisableAutomaticIniPersistence();
		EditorPreferences.Load();
		return new EditorApplication(provider);
	}

	public EditorAutomationController CreateCaptureController(EditorAutomationOptions options) =>
		ActivatorUtilities.CreateInstance<EditorAutomationController>(_services, options);

	public EditorRemoteAutomationController CreateAutomationController(string projectPath) =>
		ActivatorUtilities.CreateInstance<EditorRemoteAutomationController>(_services, Path.GetFullPath(projectPath));

	public void Run(EditorAutomationController? captureController = null, EditorRemoteAutomationController? automationController = null,
		global::WolfEngine.Mathematics.Int2? windowSize = null, string? projectPath = null, bool createProject = false)
	{
		ObjectDisposedException.ThrowIf(_disposed, this);
		// The editor thread and the render thread, which also handles the window's messages, should never be busy
		// for longer than this. Each time one is, its slowest scopes go to standard output.
		Profiling.FrameProfiler.Instance.StallThresholdMilliseconds = 200.0;
		Profiling.FrameProfiler.Instance.StallObserver = static report =>
			Console.Out.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {report}");
		var worldManager = _services.GetRequiredService<IWorldManager>();
		worldManager.AddSystem(new VehicleSystem(), SystemExecutionGroup.Gameplay);
		worldManager.AddSystem(_services.GetRequiredService<RigidbodySystem>(), SystemExecutionGroup.Gameplay);
		worldManager.AddSystem(_services.GetRequiredService<CharacterControllerSystem>(), SystemExecutionGroup.Gameplay);
		worldManager.AddSystem(new BoneHitboxSystem(), SystemExecutionGroup.Gameplay);
		worldManager.AddSystem(_services.GetRequiredService<Navigation.NavigationSystem>(), SystemExecutionGroup.Gameplay);
		worldManager.AddSystem(_services.GetRequiredService<NavMeshGizmoDrawer>());
		AssetDatabase.SetInstanceRegistry(_services.GetRequiredService<IAssetInstanceRegistry>());
		_services.GetRequiredService<IUiFrameProvider>();
		_services.GetRequiredService<IIconManager>();

		var editor = _services.GetRequiredService<WolfEngineEditor>();
		if (windowSize is { } size) _services.GetRequiredService<IRenderer>().SetWindowSize(size);
		if (captureController is not null)
		{
			_services.GetRequiredService<IRenderer>().SetWindowSize(captureController.Resolution);
			editor.SetAutomationController(captureController);
		}
		if (automationController is not null) editor.SetRemoteAutomationController(automationController);

		var lastProjectPath = captureController is null && automationController is null
			? projectPath ?? EditorPreferences.GetLastProjectPath()
			: null;
		// Arm the loading state before the editor thread starts so its very first
		// submitted frame is the loading screen. The worker waits until the renderer
		// has created its graphics device because asset import may dispatch GPU work.
		var rendererReady = new ManualResetEventSlim(false);
		if (string.IsNullOrWhiteSpace(lastProjectPath) == false)
		{
			var projects = _services.GetRequiredService<IEditorProjectService>();
			var gameplay = _services.GetRequiredService<IGameplayAssemblyHost>();
			var notifications = _services.GetRequiredService<IEditorNotificationService>();
			_services.GetRequiredService<IEditorOperationService>().TryStart(
				"Opening project",
				progress =>
				{
					rendererReady.Wait();
					progress.Report("Loading project assets...");
					var opened = createProject
						? projects.CreateProject(Path.GetDirectoryName(lastProjectPath)!, Path.GetFileName(lastProjectPath), out var error)
						: projects.OpenProject(lastProjectPath, out error);
					if (!opened) throw new InvalidOperationException(error);
					progress.Report("Loading gameplay assembly...");
					var gameplayLoad = gameplay.EnsureLoaded();
					if (gameplayLoad.BuildFailureOutput is { } buildFailureOutput)
					{
						if (createProject) throw new InvalidOperationException($"Failed to build the new gameplay project. {buildFailureOutput}");
						notifications.ReportError(GameplayStaleBuildMessage.Create(buildFailureOutput));
					}
				},
				completed: () =>
				{
					_services.GetRequiredService<IEditorCommandService>().RestoreLastDocuments();
					if (projectPath != null) ReportStartup("OK");
				},
				failed: exception =>
				{
					var message = $"Failed to open project: {exception.Message}";
					if (projectPath != null) ReportStartup(message);
					if (!createProject)
					{
						notifications.ReportError(message);
						return;
					}
					Console.Error.WriteLine(message);
					Environment.ExitCode = 1;
					_services.GetRequiredService<IRenderer>().RequestShutdown();
				});
		}
		var editorThread = new Thread(editor.Run) { IsBackground = true, Name = "EditorThread" };
		editorThread.Start();
		try
		{
			_services.GetRequiredService<IRenderPipeline>().Run(() =>
			{
				rendererReady.Set();
			});
		}
		finally
		{
			editor.Stop();
			editorThread.Join();
			AssetDatabase.ClearInstanceRegistry();
			automationController?.NotifyStopped();
		}
	}

	/// <summary>
	/// Shows the process as an application, in the Dock and the app switcher, or takes it out of them. A host that
	/// outlives its editor, such as the automation host between runs, hides itself: nothing handles macOS events while no
	/// editor runs, and macOS would mark a visible application as not responding. Does nothing on other platforms.
	/// </summary>
	public static void SetShownAsApplication(bool shown)
	{
		if (OperatingSystem.IsMacOS() == false) return;

		new NSApplicationInstance().SetActivationPolicy(shown
			? NSApplicationActivationPolicy.Regular
			: NSApplicationActivationPolicy.Prohibited);
	}

	// Optional one-shot acknowledgement for a parent process. The editor owns its lifetime and standard streams.
	private static void ReportStartup(string result)
	{
		if (Environment.GetEnvironmentVariable("WOLF_EDITOR_STARTUP_PIPE") is not { } name) return;
		try
		{
			using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", name, System.IO.Pipes.PipeDirection.Out);
			pipe.Connect(500);
			using var writer = new StreamWriter(pipe);
			writer.WriteLine(result);
		}
		catch (Exception ex) { Console.Error.WriteLine($"Could not report startup: {ex.Message}"); }
	}

	public void Dispose()
	{
		if (_disposed) return;
		_disposed = true;
		_services.Dispose();
	}
}
