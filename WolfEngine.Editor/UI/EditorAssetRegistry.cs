using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Audio;
using WolfEngine.Dialogue;
using ImGuiNET;

namespace WolfEngine.Editor.UI;

internal sealed class EditorAssetCreateMenuItem
{
	public required string Label { get; init; }
	public Func<string, EditorAssetCreationResult>? CreateAction { get; init; }
	public IReadOnlyList<EditorAssetCreateMenuItem> Children { get; init; } = [];
}

internal interface IEditorAssetHandler
{
	AssetType AssetType { get; }
	string DisplayName { get; }
	string ThumbnailLabel { get; }
	string GetSubtitle(AssetDatabaseEntry asset);
	IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems();
	void DrawEditor(AssetDatabaseEntry asset);

	/// <summary>Opens the asset in its dedicated editor, as a double-click in Assets does. Returns false when the type has none.</summary>
	bool TryOpen(AssetDatabaseEntry asset)
	{
		return false;
	}
}

internal interface IEditorAssetHandlerRegistry
{
	IReadOnlyList<IEditorAssetHandler> GetAll();
	IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems();
	bool TryGetHandler(AssetType assetType, out IEditorAssetHandler handler);
}

internal sealed class EditorAssetHandlerRegistry : IEditorAssetHandlerRegistry
{
	private readonly IReadOnlyList<IEditorAssetHandler> _handlers;
	private readonly Dictionary<AssetType, IEditorAssetHandler> _handlersByType;

	public EditorAssetHandlerRegistry(IEnumerable<IEditorAssetHandler> handlers)
	{
		_handlers = handlers.OrderBy(handler => handler.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
		_handlersByType = _handlers.ToDictionary(handler => handler.AssetType);
	}

	public IReadOnlyList<IEditorAssetHandler> GetAll() => _handlers;

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems()
	{
		return _handlers
			.SelectMany(handler => handler.GetCreateMenuItems())
			.OrderBy(item => item.Label, StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	public bool TryGetHandler(AssetType assetType, out IEditorAssetHandler handler)
	{
		return _handlersByType.TryGetValue(assetType, out handler!);
	}
}

internal sealed class TextureEditorAssetHandler : IEditorAssetHandler
{
	private readonly TextureAssetEditor _editor;

	public TextureEditorAssetHandler(TextureAssetEditor editor)
	{
		_editor = editor ?? throw new ArgumentNullException(nameof(editor));
	}

	public AssetType AssetType => AssetType.Texture2D;
	public string DisplayName => "Texture";
	public string ThumbnailLabel => "TEX";

	public string GetSubtitle(AssetDatabaseEntry asset)
	{
		return asset.TryGetSummary<TextureAssetSummary>(out var summary) == false
			? "Texture"
			: $"Texture | {summary.Width}x{summary.Height} | {summary.SourceExtension}";
	}

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems() => [];

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		_editor.Draw(asset);
	}
}

internal sealed class ColorLookupTableEditorAssetHandler : IEditorAssetHandler
{
	public AssetType AssetType => AssetType.ColorLookupTable;
	public string DisplayName => "Color LUT";
	public string ThumbnailLabel => "LUT";

	public string GetSubtitle(AssetDatabaseEntry asset)
	{
		return asset.TryGetSummary<ColorLookupTableAssetSummary>(out var summary) == false
			? "Color LUT"
			: $"Color LUT | {summary.Size}^3";
	}

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems() => [];

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		ImGui.TextUnformatted(GetSubtitle(asset));
		if (asset.TryGetSummary<ColorLookupTableAssetSummary>(out var summary) &&
		    string.IsNullOrWhiteSpace(summary.Title) == false)
		{
			ImGui.TextUnformatted($"Title: {summary.Title}");
		}

		ImGui.TextDisabled("Assign it in a Render Config under Color Grading > Lookup Table.");
	}
}

internal sealed class ComputeShaderEditorAssetHandler : IEditorAssetHandler
{
	public AssetType AssetType => AssetType.ComputeShader;
	public string DisplayName => "Compute Shader";
	public string ThumbnailLabel => "CS";

	public string GetSubtitle(AssetDatabaseEntry asset)
	{
		return asset.TryGetSummary<ComputeShaderAssetSummary>(out var summary) == false
			? "Compute Shader"
			: $"Compute Shader | {summary.EntryPoints.Length} kernel{(summary.EntryPoints.Length == 1 ? "" : "s")}";
	}

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems() => [];

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		ImGui.TextUnformatted(GetSubtitle(asset));
		if (asset.TryGetSummary<ComputeShaderAssetSummary>(out var summary))
		{
			foreach (var entryPoint in summary.EntryPoints)
			{
				ImGui.BulletText(entryPoint);
			}
		}

		ImGui.TextDisabled("Run it from a render feature's compute pass.");
	}
}

internal sealed class MaterialEditorAssetHandler : IEditorAssetHandler
{
	private readonly MaterialAssetEditor _editor;
	private readonly IMaterialAssetCreator _materialAssetCreator;

	public MaterialEditorAssetHandler(MaterialAssetEditor editor, IMaterialAssetCreator materialAssetCreator)
	{
		_editor = editor ?? throw new ArgumentNullException(nameof(editor));
		_materialAssetCreator = materialAssetCreator ?? throw new ArgumentNullException(nameof(materialAssetCreator));
	}

	public AssetType AssetType => AssetType.Material;
	public string DisplayName => "Material";
	public string ThumbnailLabel => "MAT";

	public string GetSubtitle(AssetDatabaseEntry asset)
	{
		return asset.TryGetSummary<MaterialAssetSummary>(out var summary) == false
			? "Material"
			: $"Material | {summary.MaterialType}";
	}

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems()
	{
		return
		[
			new EditorAssetCreateMenuItem
			{
				Label = "Material",
				CreateAction = targetRelativeFolderPath => _materialAssetCreator.CreateMaterial(targetRelativeFolderPath)
			}
		];
	}

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		_editor.Draw(asset);
	}
}

internal sealed class DataEditorAssetHandler : IEditorAssetHandler
{
	private readonly DataAssetEditor _editor;
	private readonly IDataAssetCreator _dataAssetCreator;
	private readonly IDataAssetTypeRegistry _dataAssetTypeRegistry;

	public DataEditorAssetHandler(
		DataAssetEditor editor,
		IDataAssetCreator dataAssetCreator,
		IDataAssetTypeRegistry dataAssetTypeRegistry)
	{
		_editor = editor ?? throw new ArgumentNullException(nameof(editor));
		_dataAssetCreator = dataAssetCreator ?? throw new ArgumentNullException(nameof(dataAssetCreator));
		_dataAssetTypeRegistry = dataAssetTypeRegistry ?? throw new ArgumentNullException(nameof(dataAssetTypeRegistry));
	}

	public AssetType AssetType => AssetType.DataAsset;
	public string DisplayName => "Data Asset";
	public string ThumbnailLabel => "DATA";

	public string GetSubtitle(AssetDatabaseEntry asset)
	{
		return asset.TryGetSummary<DataAssetSummary>(out var summary) == false
			? "Data Asset"
			: $"Data Asset | {summary.DisplayName}";
	}

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems()
	{
		var children = _dataAssetTypeRegistry.GetAll()
			.Select(descriptor => new EditorAssetCreateMenuItem
			{
				Label = descriptor.DisplayName,
				CreateAction = targetRelativeFolderPath => _dataAssetCreator.CreateDataAsset(descriptor.Type, targetRelativeFolderPath)
			})
			.ToList();

		return
		[
			new EditorAssetCreateMenuItem
			{
				Label = "Data Asset",
				Children = children
			}
		];
	}

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		_editor.Draw(asset);
	}
}

internal sealed class TerrainEditorAssetHandler : IEditorAssetHandler
{
	private readonly ITerrainAssetCreator _terrainAssetCreator;
	private readonly TerrainAssetEditor _editor;

	public TerrainEditorAssetHandler(ITerrainAssetCreator terrainAssetCreator, TerrainAssetEditor editor)
	{
		_terrainAssetCreator = terrainAssetCreator ?? throw new ArgumentNullException(nameof(terrainAssetCreator));
		_editor = editor ?? throw new ArgumentNullException(nameof(editor));
	}

	public AssetType AssetType => AssetType.Terrain;
	public string DisplayName => "Terrain";
	public string ThumbnailLabel => "TRN";

	public string GetSubtitle(AssetDatabaseEntry asset)
	{
		return asset.TryGetSummary<TerrainAssetSummary>(out var summary) == false
			? "Terrain"
			: $"Terrain | {summary.TileCount} {(summary.TileCount == 1 ? "tile" : "tiles")} | H {summary.HeightmapWidth}x{summary.HeightmapHeight} | L {summary.LayerMapWidth}x{summary.LayerMapHeight}";
	}

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems()
	{
		return
		[
			new EditorAssetCreateMenuItem
			{
				Label = "Terrain Asset",
				CreateAction = targetRelativeFolderPath => _terrainAssetCreator.CreateTerrainAsset(targetRelativeFolderPath)
			}
		];
	}

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		_editor.Draw(asset);
	}
}

internal sealed class SceneEditorAssetHandler : IEditorAssetHandler
{
	private readonly SceneAssetEditor _editor;

	public SceneEditorAssetHandler(SceneAssetEditor editor)
	{
		_editor = editor ?? throw new ArgumentNullException(nameof(editor));
	}

	public AssetType AssetType => AssetType.Scene;
	public string DisplayName => "Scene";
	public string ThumbnailLabel => "SCN";

	public string GetSubtitle(AssetDatabaseEntry asset)
	{
		return asset.TryGetSummary<SceneAssetSummary>(out var summary) == false
			? "Scene"
			: $"Scene | {summary.SpatialCellCount} spatial cells";
	}

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems() => [];

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		_editor.Draw(asset);
	}
}

internal sealed class PrefabEditorAssetHandler : IEditorAssetHandler
{
	private readonly PrefabAssetEditor _editor;

	public PrefabEditorAssetHandler(PrefabAssetEditor editor)
	{
		_editor = editor ?? throw new ArgumentNullException(nameof(editor));
	}

	public AssetType AssetType => AssetType.Prefab;
	public string DisplayName => "Prefab";
	public string ThumbnailLabel => "PFB";

	public string GetSubtitle(AssetDatabaseEntry asset)
	{
		return asset.TryGetSummary<PrefabAssetSummary>(out var summary) == false
			? "Prefab"
			: $"Prefab | {summary.EntityCount} entities";
	}

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems() => [];

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		_editor.Draw(asset);
	}
}

internal sealed class ModelEditorAssetHandler : IEditorAssetHandler
{
	private readonly ModelAssetEditor _editor;

	public ModelEditorAssetHandler(ModelAssetEditor editor)
	{
		_editor = editor ?? throw new ArgumentNullException(nameof(editor));
	}

	public AssetType AssetType => AssetType.Model3D;
	public string DisplayName => "3D Model";
	public string ThumbnailLabel => "3D";

	public string GetSubtitle(AssetDatabaseEntry asset)
	{
		return asset.TryGetSummary<Model3DAssetSummary>(out var summary) == false
			? "3D Model"
			: $"3D Model | {summary.RootNodeCount} root node(s) | {summary.AnimationCount} animation(s)";
	}

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems() => [];

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		_editor.Draw(asset);
	}
}

internal sealed class AudioEditorAssetHandler : IEditorAssetHandler
{
	private readonly AudioAssetEditor _editor;
	public AudioEditorAssetHandler(AudioAssetEditor editor) => _editor = editor;
	public AssetType AssetType => AssetType.AudioClip;
	public string DisplayName => "Audio Clip";
	public string ThumbnailLabel => "AUD";
	public string GetSubtitle(AssetDatabaseEntry asset) => asset.TryGetSummary<AudioClipSummary>(out var summary)
		? $"Audio | {summary.DurationSeconds:F1}s | {summary.StorageMode}"
		: "Audio";
	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems() => [];
	public void DrawEditor(AssetDatabaseEntry asset) => _editor.Draw(asset);
}

internal sealed class YarnProjectEditorAssetHandler : IEditorAssetHandler
{
	public AssetType AssetType => AssetType.YarnProject;
	public string DisplayName => "Yarn Project";
	public string ThumbnailLabel => "YARN";

	public string GetSubtitle(AssetDatabaseEntry asset) => asset.TryGetSummary<YarnProjectSummary>(out var summary)
		? $"Dialogue | {summary.NodeNames.Length} node{(summary.NodeNames.Length == 1 ? "" : "s")} | {summary.LineCount} line{(summary.LineCount == 1 ? "" : "s")}"
		: "Dialogue";

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems() => [];

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		ImGui.TextUnformatted(GetSubtitle(asset));
		if (!asset.TryGetSummary<YarnProjectSummary>(out var summary)) return;

		ImGui.SeparatorText("Nodes");
		foreach (var node in summary.NodeNames) ImGui.BulletText(node);

		ImGui.SeparatorText("Sources");
		foreach (var source in summary.SourceFiles) ImGui.BulletText(source);

		ImGui.TextDisabled("Edit the .yarn files in VS Code with the Yarn Spinner extension; compile errors show in the log.");
	}
}

internal sealed class YarnScriptEditorAssetHandler : IEditorAssetHandler
{
	private readonly IEditorProjectService _project;

	public YarnScriptEditorAssetHandler(IEditorProjectService project) => _project = project;

	public AssetType AssetType => AssetType.YarnScript;
	public string DisplayName => "Yarn Script";
	public string ThumbnailLabel => "YARN";

	public string GetSubtitle(AssetDatabaseEntry asset) => asset.TryGetSummary<YarnScriptSummary>(out var summary)
		? $"Yarn script | {summary.NodeNames.Length} node{(summary.NodeNames.Length == 1 ? "" : "s")}"
		: "Yarn script";

	public IReadOnlyList<EditorAssetCreateMenuItem> GetCreateMenuItems() => [];

	public void DrawEditor(AssetDatabaseEntry asset)
	{
		ImGui.TextUnformatted(GetSubtitle(asset));
		if (asset.TryGetSummary<YarnScriptSummary>(out var summary))
		{
			ImGui.SeparatorText("Nodes");
			foreach (var node in summary.NodeNames) ImGui.BulletText(node);
		}

		ImGui.TextDisabled("Compiled by its .yarnproject. Double-click to open it in your default editor.");
	}

	/// <summary>Opens the script in the app the system associates with .yarn files, such as VS Code.</summary>
	public bool TryOpen(AssetDatabaseEntry asset)
	{
		if (_project.ProjectRootPath is not { } root || string.IsNullOrWhiteSpace(asset.RelativeSourcePath)) return false;

		var path = Path.Combine(root, asset.RelativeSourcePath.Replace('/', Path.DirectorySeparatorChar));
		if (!File.Exists(path)) return false;

		try
		{
			System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
			return true;
		}
		catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
		{
			Console.Error.WriteLine($"Could not open '{asset.RelativeSourcePath}': {exception.Message}");
			return false;
		}
	}
}
