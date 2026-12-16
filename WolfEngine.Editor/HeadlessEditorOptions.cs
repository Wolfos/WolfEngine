using System.Reflection;

namespace WolfEngine.Editor;

/// <summary>How <see cref="HeadlessEditor.Open"/> opens a project.</summary>
public sealed class HeadlessEditorOptions
{
	/// <summary>
	/// The project's gameplay assembly, when the tool references the gameplay project. Its types are named the way the
	/// editor names gameplay types, so the scenes, prefabs and data assets the tool writes with them load in the editor.
	/// When null, the project's gameplay project is built and loaded the way the editor does, the first time a gameplay
	/// type is needed.
	/// </summary>
	public Assembly? GameplayAssembly { get; init; }

	/// <summary>
	/// The engine project folder, which holds the engine's shader sources and built-in content. When null, it is found
	/// beside the executable, or in the nearest folder above the executable or else above the project that holds the
	/// engine, as in a game that has the engine as a submodule.
	/// </summary>
	public string? EngineContentRoot { get; init; }

	/// <summary>
	/// Where the engine's built-in content is imported to, or null for the cache the editor uses. Tests point it at a
	/// folder of their own.
	/// </summary>
	internal string? EngineAssetCacheRoot { get; init; }
}
