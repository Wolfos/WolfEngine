using System.Numerics;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.Tooling.Imaging;
using WolfEngine.Importing;
using WolfEngine.Mathematics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Editor.UnityImport;

/// <param name="ExportFolder">The folder the Unity exporter wrote, holding <c>scene.json</c>.</param>
/// <param name="TargetFolder">Project folder, under Assets, that the imported assets are written to.</param>
/// <param name="SceneName">
/// Name of the new scene, saved as <c>Assets/Scenes/Name/Name.scene.json</c> unless <paramref name="ScenePath"/> is given.
/// </param>
/// <param name="UnityProjectPath">The Unity project the export came from, which its textures are read from.</param>
/// <param name="RenderConfigPath">
/// Optional project path of a RenderConfig for the scene's world settings. Ignored when <paramref name="RenderConfig"/> is
/// given.
/// </param>
/// <param name="LightIntensityScale">
/// Multiplies directional light intensities, which HDRP gives in lux, to bring them to WolfEngine's scale. The default,
/// <see cref="UnityLightConversion.DaylightIntensityScale"/>, suits a daylight scene; give a scene Unity shows at
/// another exposure <see cref="UnityLightConversion.GetIntensityScale"/> of its EV100, and the same to
/// <paramref name="LocalLightIntensityScale"/>.
/// </param>
/// <param name="PlacePrefabInstances">
/// Converts the prefabs the scene places and places them, and the scene's other objects, as well as the terrain.
/// </param>
/// <param name="ComponentConverters">
/// A game's converters for its own components and its asset resolver; see <see cref="IUnityComponentConverter"/>. Null
/// converts the built-in components only and reports every game component.
/// </param>
/// <param name="LocalLightIntensityScale">
/// Multiplies the point light intensity <see cref="UnityLightConversion"/> computes, which matches Unity's illuminance
/// in lux. Keep it equal to <paramref name="LightIntensityScale"/> so lamps stay as bright against the sun as in Unity.
/// </param>
/// <param name="ScenePath">
/// Project path of the new scene file, such as <c>Assets/Scenes/Dungeons/Crypt/Crypt.scene.json</c> to follow the Unity
/// scene's folders. Its cells are saved in the same folder, so give each scene a folder of its own. Null saves it as
/// <c>Assets/Scenes/&lt;SceneName&gt;/&lt;SceneName&gt;.scene.json</c>.
/// </param>
/// <param name="Replace">
/// Imports over a scene imported before instead of refusing to. Everything in <paramref name="TargetFolder"/> and the
/// scene's own files belong to the import: files the import writes again keep their ids, and those it no longer writes
/// are deleted. See <see cref="UnityImportIds"/>.
/// </param>
/// <param name="RenderConfig">
/// Optional render config for the scene's world settings, written as <c>&lt;SceneName&gt; Render Config.data.json</c> in
/// <paramref name="TargetFolder"/>.
/// </param>
/// <param name="AdditionalCrestWaterFiles">
/// Files of Crest water from scenes the game loads together with this one, such as an open world's streamed chunks,
/// written by the exporter's <c>CrestWaterExporter.ExportScenes</c>. Their rivers and lakes are added to this scene.
/// </param>
/// <param name="Cells">
/// Which spatial cell each of the export's additional scenes (<see cref="UnitySceneExport.AdditionalScenes"/>) goes into,
/// and the size of the cell grid. Null puts their content in the global cell. Each additional scene's objects go under an
/// entity named after the scene either way.
/// </param>
public sealed record UnitySceneImportRequest(
	string ExportFolder,
	string TargetFolder,
	string SceneName,
	string UnityProjectPath,
	string? RenderConfigPath = null,
	float LightIntensityScale = UnityLightConversion.DaylightIntensityScale,
	bool PlacePrefabInstances = true,
	UnityComponentConverters? ComponentConverters = null,
	float LocalLightIntensityScale = UnitySceneImportRequest.DefaultLocalLightIntensityScale,
	string? ScenePath = null,
	bool Replace = false,
	RenderConfig? RenderConfig = null,
	IReadOnlyList<string>? AdditionalCrestWaterFiles = null,
	UnitySceneCellLayout? Cells = null)
{
	/// <summary>
	/// The default <see cref="LocalLightIntensityScale"/>, the same daylight scale as the default
	/// <see cref="LightIntensityScale"/>.
	/// </summary>
	public const float DefaultLocalLightIntensityScale = UnityLightConversion.DaylightIntensityScale;

	/// <summary>The file name, without extension, of the render config written for <see cref="RenderConfig"/>.</summary>
	public string RenderConfigName => $"{SceneName} Render Config";
}

/// <summary>
/// The spatial cells a Unity scene import puts the export's additional scenes in: a game whose open world streams scenes
/// over a main scene, such as chunks on a grid, keeps each one as a cell of the imported scene.
/// </summary>
/// <param name="CellSizeMeters">
/// The side of a cell, saved as the scene's <see cref="SceneManifestDocument.SpatialCellSizeMeters"/>: cell (X, Y)
/// covers world X from X × size to (X + 1) × size, and Z likewise from Y × size.
/// </param>
/// <param name="CellsByScene">The cell coordinates of each additional scene, by its Unity path.</param>
public sealed record UnitySceneCellLayout(float CellSizeMeters, IReadOnlyDictionary<string, Int2> CellsByScene);

/// <summary>What one of the export's additional scenes became; see <see cref="UnitySceneImportRequest.Cells"/>.</summary>
/// <param name="ScenePath">Its Unity path.</param>
/// <param name="Cell">The spatial cell it went into, or null for the global cell.</param>
/// <param name="PrefabInstances">Prefab instances placed from it, nested ones included.</param>
/// <param name="SceneObjects">Its other GameObjects.</param>
/// <param name="Entities">Entities in its part of the scene, the group entity named after it included.</param>
/// <param name="RootsOutsideCell">
/// Objects at its root placed outside its cell's bounds. They still load with the cell; a streamer that loads cells by
/// distance shows them only when the cell is loaded.
/// </param>
public sealed record UnityAdditionalSceneReport(
	string ScenePath,
	Int2? Cell,
	int PrefabInstances,
	int SceneObjects,
	int Entities,
	int RootsOutsideCell);

/// <param name="UnresolvedTreePrefabs">Unity tree prefabs that could not be converted, and their tree counts.</param>
/// <param name="ConvertedPrefabs">Unity prefab paths and the WolfEngine prefabs they were converted to.</param>
/// <param name="PrefabInstancesPlaced">Unity prefab instances placed in the scene.</param>
/// <param name="SkippedPrefabInstances">Instances not placed, counted per reason and prefab.</param>
/// <param name="InstanceOverrides">
/// Overrides Unity placements made to their prefabs, other than static flags, counted per kind. Placements keep only
/// their transform, so these are what the import leaves out.
/// </param>
/// <param name="TerrainCount">Terrain entities created: Unity terrains on one grid become the tiles of one.</param>
/// <param name="Terrains">Each terrain created, with the Unity terrains it was made from.</param>
/// <param name="DiscardedLayerWeight">Mean layer weight per texel beyond the four layers a texel holds, from 0 to 1.</param>
/// <param name="DetailFits">
/// Per Unity detail prototype converted to detail foliage, how its painted density was fitted to the layers.
/// </param>
/// <param name="SkippedDetailPrototypes">Detail prototypes not converted, with why.</param>
/// <param name="RiversImported">Water surfaces and Crest splines rebuilt as rivers.</param>
/// <param name="LakesImported">Water surfaces and Crest splines rebuilt as lakes.</param>
/// <param name="Components">
/// What the scene's nodes held and what became of it, counted per object in the scene, prefab contents included.
/// </param>
/// <param name="CrestWater">What became of the scene's Crest water.</param>
/// <param name="AdditionalScenes">What each of the export's additional scenes became, in export order.</param>
public sealed record UnitySceneImportReport(
	Guid SceneId,
	string ScenePath,
	int TerrainCount,
	IReadOnlyList<UnityTerrainImportSummary> Terrains,
	int LayerCount,
	int TreesImported,
	int TreesSkipped,
	IReadOnlyDictionary<string, int> UnresolvedTreePrefabs,
	IReadOnlyList<string> CreatedFoliageTypes,
	IReadOnlyDictionary<string, UnityConvertedPrefab> ConvertedPrefabs,
	int PrefabInstancesPlaced,
	IReadOnlyDictionary<string, int> SkippedPrefabInstances,
	IReadOnlyDictionary<string, int> InstanceOverrides,
	float DiscardedLayerWeight,
	IReadOnlyList<UnityDetailPrototypeReport> DetailFits,
	IReadOnlyList<string> SkippedDetailPrototypes,
	int RiversImported,
	int LakesImported,
	UnitySceneComponentReport Components,
	IReadOnlyList<string> Warnings,
	UnityCrestWaterImportSummary? CrestWater = null,
	IReadOnlyList<UnityAdditionalSceneReport>? AdditionalScenes = null);

/// <summary>What a scene's Crest water became.</summary>
/// <param name="Rivers">Splines imported as rivers, by name.</param>
/// <param name="Lakes">Splines imported as lakes, by name.</param>
/// <param name="Ocean">The ocean body's name and sea level, or null without one.</param>
/// <param name="Skipped">Splines that make no water body, each with why.</param>
/// <param name="Approximations">What was approximated or left out, per kind, naming the splines.</param>
public sealed record UnityCrestWaterImportSummary(
	IReadOnlyList<string> Rivers,
	IReadOnlyList<string> Lakes,
	string? Ocean,
	IReadOnlyList<string> Skipped,
	IReadOnlyList<string> Approximations)
{
	public static UnityCrestWaterImportSummary Empty { get; } = new([], [], null, [], []);

	public bool IsEmpty => Rivers.Count == 0 && Lakes.Count == 0 && Ocean is null && Skipped.Count == 0;
}

/// <summary>The components of a scene's objects, counted once per object in the scene, and what the import did with them.</summary>
/// <param name="SceneObjects">GameObjects imported that are not part of a prefab instance's prefab.</param>
/// <param name="InactiveObjects">Scene objects and prefab instance objects that are inactive in Unity, imported disabled.</param>
/// <param name="RemovedPrefabObjects">Prefab objects a placed instance removed, imported disabled.</param>
/// <param name="ConvertedGameComponents">Game components a registered converter handled, per Unity type.</param>
/// <param name="UnconvertedGameComponents">Game components no converter is registered for, per Unity type.</param>
/// <param name="Lights">Lights other than directional ones, per Unity type; all import as point lights.</param>
/// <param name="Colliders">Colliders, per type.</param>
/// <param name="FogVolumes">
/// HDRP local volumetric fogs, imported as fog volumes except those that scale the fog already there, which
/// <see cref="Approximations"/> lists.
/// </param>
/// <param name="SkippedReflectionProbes">Reflection probes, which are not imported since DDGI lights the scene.</param>
/// <param name="Approximations">What converting components approximated, per kind, counted per conversion.</param>
/// <param name="DisabledRenderers">
/// Mesh renderers in the scene imported disabled, as Unity has them, one per submesh: disabled on the prefab, on a
/// scene object, or by a prefab instance's override.
/// </param>
public sealed record UnitySceneComponentReport(
	int SceneObjects,
	int InactiveObjects,
	int RemovedPrefabObjects,
	IReadOnlyDictionary<string, int> ConvertedGameComponents,
	IReadOnlyDictionary<string, int> UnconvertedGameComponents,
	IReadOnlyDictionary<string, int> Lights,
	IReadOnlyDictionary<string, int> Colliders,
	int FogVolumes,
	int SkippedReflectionProbes,
	IReadOnlyDictionary<string, int> Approximations,
	int DisabledRenderers = 0);

/// <param name="ExportFolder">The folder the Unity exporter wrote, holding <c>scene.json</c>.</param>
/// <param name="TargetFolder">Project folder, under Assets, that the water materials and textures are written to.</param>
/// <param name="SceneId">The scene to add the water to. Water bodies already in it are replaced.</param>
/// <param name="UnityProjectPath">The Unity project the export came from, which its textures are read from.</param>
/// <param name="AdditionalCrestWaterFiles">See <see cref="UnitySceneImportRequest.AdditionalCrestWaterFiles"/>.</param>
public sealed record UnityWaterImportRequest(
	string ExportFolder,
	string TargetFolder,
	Guid SceneId,
	string UnityProjectPath,
	IReadOnlyList<string>? AdditionalCrestWaterFiles = null);

public sealed record UnityTerrainHolesImportRequest(string ExportFolder, Guid SceneId);

/// <param name="Terrains">Each of the scene's terrains that matched a group of the export's terrains.</param>
/// <param name="Warnings">Terrains that matched no group.</param>
public sealed record UnityTerrainHolesImportReport(
	Guid SceneId,
	IReadOnlyList<UnityTerrainHolesImportSummary> Terrains,
	IReadOnlyList<string> Warnings);

/// <param name="TerrainPath">The terrain asset, project-relative.</param>
/// <param name="TilesWithHoles">Its tiles that now have holes.</param>
/// <param name="HoleCells">Hole cells across all its tiles.</param>
/// <param name="TilesWritten">Tiles whose holes changed, and whose files were written.</param>
public sealed record UnityTerrainHolesImportSummary(
	string TerrainPath,
	int TilesWithHoles,
	int HoleCells,
	int TilesWritten);

/// <param name="ReplacedBodies">Water bodies the scene had before, which the import removed.</param>
/// <param name="OceansImported">Crest oceans imported as ocean bodies: none or one.</param>
public sealed record UnityWaterImportReport(
	Guid SceneId,
	int RiversImported,
	int LakesImported,
	int ReplacedBodies,
	IReadOnlyList<string> Warnings,
	int OceansImported = 0,
	UnityCrestWaterImportSummary? CrestWater = null);

/// <summary>A WolfEngine terrain made from one or more Unity terrains; see <see cref="UnityTerrainGrouping"/>.</summary>
/// <param name="Name">The terrain asset's name.</param>
/// <param name="UnityTerrains">The Unity terrains it was made from, one per tile.</param>
/// <param name="TileMin">The smallest tile coordinate.</param>
/// <param name="TileMax">The largest tile coordinate.</param>
/// <param name="TileWidthMeters">The size of a tile along X.</param>
/// <param name="TileLengthMeters">The size of a tile along Z.</param>
/// <param name="HeightmapResolution">Height samples per tile side.</param>
/// <param name="LayerMapResolution">Layer map texels per tile side.</param>
/// <param name="Layers">Distinct layers across its tiles.</param>
/// <param name="ResampledAlphamaps">Tiles whose Unity alphamap was smaller than the terrain's layer maps, and was resampled.</param>
/// <param name="LargestEdgeStepMeters">
/// The largest height difference between tiles at a sample they share, before the import made them meet at the mean.
/// </param>
/// <param name="HeightsReencoded">Whether the Unity terrains differed in height or height range, so heights were re-encoded.</param>
/// <param name="Trees">Terrain trees placed as foliage.</param>
public sealed record UnityTerrainImportSummary(
	string Name,
	IReadOnlyList<string> UnityTerrains,
	TerrainTileCoordinate TileMin,
	TerrainTileCoordinate TileMax,
	float TileWidthMeters,
	float TileLengthMeters,
	int HeightmapResolution,
	int LayerMapResolution,
	int Layers,
	int ResampledAlphamaps,
	float LargestEdgeStepMeters,
	bool HeightsReencoded,
	int Trees);

/// <summary>How a Unity detail prototype became detail foliage.</summary>
/// <param name="Densities">Plants per square metre on each layer, by layer name, for the layers that grow it.</param>
/// <param name="PaintedPlants">Plants Unity placed across the terrain.</param>
/// <param name="FittedPlants">Plants the layer densities grow across the terrain, before distance and clumping.</param>
/// <param name="RelativeError">
/// Root mean square difference between painted and fitted density across the terrain, as a fraction of the painted root
/// mean square: 0 when the layers explain where plants were painted, 1 when the fit explains none of it.
/// </param>
public sealed record UnityDetailPrototypeReport(
	string Prefab,
	IReadOnlyDictionary<string, float> Densities,
	double PaintedPlants,
	double FittedPlants,
	float RelativeError);

/// <summary>
/// Imports a scene exported from Unity with WolfEngine.UnityExporter into the open project: each terrain with its
/// layers, layer maps and trees, the prefab instances it places and its other objects, the directional lights and the
/// main camera, as a new scene. The prefabs are converted from the export by <see cref="UnityPrefabImporter"/>.
/// </summary>
/// <remarks>
/// From export format 2 the scene keeps Unity's hierarchy: every object becomes an entity under its Unity parent, a
/// prefab instance becomes a linked WolfEngine prefab instance, and what the instance overrides is applied over it.
/// Colliders, local lights, fog volumes and game components (through <see cref="UnitySceneImportRequest.ComponentConverters"/>)
/// are converted on every object. It runs headless as well as in the editor: it needs the project services its
/// constructor takes, not the editor's UI.
/// </remarks>
public sealed class UnitySceneImporter
{
	private const string MetaExtension = ".meta";

	/// <summary>The folder beside a scene file that the editor saves its spatial cells in.</summary>
	private const string SpatialCellFolderName = "cells";

	private readonly IEditorProjectService _projectService;
	private readonly IAssetMetadataStore _metadataStore;
	private readonly IProjectAssetPipelineService _assetPipelineService;
	private readonly ITerrainAssetCreator _terrainAssetCreator;
	private readonly IDataAssetCreator _dataAssetCreator;
	private readonly IEditorSceneFactory _sceneFactory;
	private readonly UnityPrefabImporter _prefabImporter;

	public UnitySceneImporter(
		IEditorProjectService projectService,
		IAssetMetadataStore metadataStore,
		IProjectAssetPipelineService assetPipelineService,
		ITerrainAssetCreator terrainAssetCreator,
		IDataAssetCreator dataAssetCreator,
		IEditorSceneFactory sceneFactory,
		UnityPrefabImporter prefabImporter)
	{
		_projectService = projectService ?? throw new ArgumentNullException(nameof(projectService));
		_metadataStore = metadataStore ?? throw new ArgumentNullException(nameof(metadataStore));
		_assetPipelineService = assetPipelineService ?? throw new ArgumentNullException(nameof(assetPipelineService));
		_terrainAssetCreator = terrainAssetCreator ?? throw new ArgumentNullException(nameof(terrainAssetCreator));
		_dataAssetCreator = dataAssetCreator ?? throw new ArgumentNullException(nameof(dataAssetCreator));
		_sceneFactory = sceneFactory ?? throw new ArgumentNullException(nameof(sceneFactory));
		_prefabImporter = prefabImporter ?? throw new ArgumentNullException(nameof(prefabImporter));
	}

	public UnitySceneImportReport Import(UnitySceneImportRequest request)
	{
		ArgumentNullException.ThrowIfNull(request);

		if (_projectService.HasOpenProject == false)
		{
			throw new InvalidOperationException("Open a project before importing a Unity scene.");
		}

		if (Directory.Exists(request.UnityProjectPath) == false)
		{
			throw new DirectoryNotFoundException($"The Unity project '{request.UnityProjectPath}' was not found.");
		}

		var export = UnitySceneExport.Load(request.ExportFolder);
		var targetFolder = ProjectPathUtility.NormalizeAssetsFolderPath(request.TargetFolder);
		var context = new ImportContext(request, export, targetFolder);
		var scene = _sceneFactory.New();
		scene.Name = request.SceneName;
		scene.RelativeAssetPath = request.ScenePath ??
			$"Assets/Scenes/{request.SceneName}/{request.SceneName}{EditorSceneAssetFile.FileExtension}";
		if (request.Replace)
		{
			ClearForReimport(context, scene.RelativeAssetPath);
		}

		if (File.Exists(_projectService.GetAbsolutePath(scene.RelativeAssetPath)))
		{
			throw new InvalidOperationException($"A scene already exists at '{scene.RelativeAssetPath}'.");
		}

		var prefabPaths = export.Terrains
			.SelectMany(terrain => terrain.TreePrototypes)
			.Select(prototype => prototype.Prefab)
			.Concat(export.Terrains
				.SelectMany(terrain => terrain.DetailPrototypes)
				.Where(prototype => prototype.UsePrototypeMesh)
				.Select(prototype => prototype.Prefab))
			.OfType<string>();
		if (request.PlacePrefabInstances)
		{
			prefabPaths = prefabPaths.Concat(export.PrefabInstances.Select(instance => instance.PrefabPath));
		}

		var groundCoverPrefabPaths = export.Terrains
			.SelectMany(terrain => terrain.DetailPrototypes)
			.Where(prototype => prototype.UsePrototypeMesh)
			.Select(prototype => prototype.Prefab)
			.OfType<string>()
			.ToHashSet(StringComparer.Ordinal);
		var foliagePrefabPaths = export.Terrains
			.SelectMany(terrain => terrain.TreePrototypes)
			.Select(prototype => prototype.Prefab)
			.OfType<string>()
			.Concat(groundCoverPrefabPaths)
			.ToHashSet(StringComparer.Ordinal);
		context.ConvertedPrefabs = _prefabImporter.Import(context.Session, prefabPaths, groundCoverPrefabPaths, foliagePrefabPaths);
		UnityPrefabImporter.ReportMaterialApproximations(context.Session);

		foreach (var group in UnityTerrainGrouping.Group(export.Terrains))
		{
			ImportTerrain(context, scene, group);
		}

		if (request.PlacePrefabInstances && export.FormatVersion >= 2)
		{
			ImportHierarchy(context, scene);
		}
		else if (request.PlacePrefabInstances)
		{
			PlacePrefabInstances(context, scene);
		}

		AddWaterBodies(context, scene);
		AddCrestWater(context, scene);
		AddLights(context, scene);
		AddMainCamera(context, scene);
		AddWorldSettings(context, scene);
		AssignAdditionalSceneCells(context, scene);

		UnityImportIds.AssignEntityIds(scene, scene.RelativeAssetPath, context.NodeKeys);
		_sceneFactory.Save(scene);
		if (request.Replace)
		{
			DeleteStaleAssets(context, scene.RelativeAssetPath);
		}

		return new UnitySceneImportReport(
			scene.AssetId,
			scene.RelativeAssetPath,
			context.Terrains.Count,
			context.Terrains,
			context.LayerCount,
			context.TreesImported,
			context.UnresolvedTreePrefabs.Values.Sum(),
			context.UnresolvedTreePrefabs,
			context.CreatedFoliageTypes,
			context.ConvertedPrefabs,
			context.PrefabInstancesPlaced,
			context.SkippedPrefabInstances,
			context.InstanceOverrides,
			context.DiscardedLayerWeight,
			context.DetailFits,
			context.SkippedDetailPrototypes,
			context.RiversImported,
			context.LakesImported,
			CreateComponentReport(context),
			context.Warnings,
			context.CrestWater,
			context.AdditionalScenes.Select(group => group.Report).ToList());
	}

	/// <summary>
	/// Imports a group of Unity terrains as one terrain entity whose tiles they are: one layer set for all their layers,
	/// one terrain asset with a tile per Unity terrain, and their trees.
	/// </summary>
	private void ImportTerrain(ImportContext context, EditorScene scene, UnityTerrainGroup group)
	{
		var name = SanitizeFileName(group.Name);
		var terrainFolder = $"{context.TargetFolder}/Terrain";
		var layers = UnityTerrainLayerUnion.Create(group.Tiles.Select(tile => tile.Terrain));
		var layerSetId = ImportLayerSet(context, group, layers, name, terrainFolder);
		var layerSet = new AssetRef<TerrainLayerSet> { NodeId = layerSetId };

		var terrainAsset = new TerrainAsset(
			name,
			group.HeightmapResolution,
			group.HeightmapResolution,
			group.AlphamapResolution,
			group.AlphamapResolution)
		{
			TileSizeMeters = group.TileSizeMeters,
			HeightScaleMeters = group.HeightScaleMeters,
			LayerSet = layerSet
		};
		var (resampled, edgeStep) = AddTerrainTiles(context, group, layers, terrainAsset);
		var trees = ImportTrees(context, group, terrainAsset);
		var terrainFileName = context.Session.ReserveName("terrain", name);
		var terrainPath = $"{terrainFolder}/{terrainFileName}{TerrainAsset.FileExtension}";
		var terrainMetadata = UnityImportIds.CreateMetadata(
			_projectService,
			_metadataStore,
			terrainPath,
			AssetImporterIds.Terrain,
			AssetType.Terrain,
			terrainFileName);
		var terrainAssetId = RequireCreated(
			_terrainAssetCreator.ReplaceTerrainAsset(terrainPath, terrainAsset, terrainMetadata),
			$"terrain '{name}'");

		var entity = scene.World.CreateEntity(name, group.EntityPosition, Quaternion.Identity, Vector3.One);
		var component = new TerrainComponent();
		component.ApplyDefaultValues(scene.World, entity);
		UnityTerrainGrouping.ApplyTo(ref component, group);
		component.TerrainAsset = new AssetRef<TerrainAsset> { NodeId = terrainAssetId };
		component.LayerSetAsset = layerSet;

		scene.World.AddComponent(entity, component);

		terrainAsset.TryGetTileBounds(out var tileMin, out var tileMax);
		context.Terrains.Add(new UnityTerrainImportSummary(
			name,
			group.Tiles.Select(tile => tile.Terrain.Name).ToList(),
			tileMin,
			tileMax,
			group.TileSizeMeters.X,
			group.TileSizeMeters.Y,
			group.HeightmapResolution,
			group.AlphamapResolution,
			layers.Layers.Count,
			resampled,
			edgeStep,
			group.ReencodesHeights,
			trees));
	}

	/// <summary>
	/// Adds a tile per Unity terrain: heights in the group's range with shared edges made to meet, and layer maps in the
	/// group's layer set and resolution.
	/// </summary>
	/// <returns>How many alphamaps were resampled, and the largest step between tiles at a shared sample, in metres.</returns>
	private static (int Resampled, float EdgeStepMeters) AddTerrainTiles(
		ImportContext context,
		UnityTerrainGroup group,
		UnityTerrainLayerUnion layers,
		TerrainAsset terrainAsset)
	{
		var heights = new Dictionary<TerrainTileCoordinate, ushort[]>();
		foreach (var tile in group.Tiles)
		{
			heights.Add(tile.Coordinate, UnityTerrainGrouping.ConvertHeights(group, tile.Terrain, context.Export.ReadHeights(tile.Terrain)));
		}

		var edgeStep = UnityTerrainGrouping.JoinSharedEdges(heights, group.HeightmapResolution) / 65535.0f * group.HeightScaleMeters;
		if (edgeStep > 0.0f)
		{
			context.Warnings.Add($"Terrain '{group.Name}': neighbouring Unity terrains differ by up to {edgeStep:0.###} m along a shared edge; both sides now meet at the mean.");
		}

		if (group.ReencodesHeights)
		{
			context.Warnings.Add($"Terrain '{group.Name}': its Unity terrains differ in height or height range, so heights were re-encoded into {group.HeightScaleMeters:0.##} m from {group.BaseHeight:0.##} m.");
		}

		var resampled = 0;
		foreach (var tile in group.Tiles)
		{
			var terrain = tile.Terrain;
			var alphamaps = context.Export.ReadAlphamaps(terrain);
			if (terrain.AlphamapResolution != group.AlphamapResolution)
			{
				alphamaps = UnityTerrainConversion.ResampleAlphamaps(alphamaps, terrain.AlphamapResolution, terrain.Layers.Count, group.AlphamapResolution);
				resampled++;
				context.Warnings.Add($"Terrain '{group.Name}': '{terrain.Name}' has a {terrain.AlphamapResolution}² alphamap; it was resampled to the other tiles' {group.AlphamapResolution}².");
			}

			var (indices, weights) = UnityTerrainConversion.PackLayerMaps(
				alphamaps,
				group.AlphamapResolution,
				terrain.Layers.Count,
				layers.GetRemap(terrain),
				out var discardedWeight);
			context.DiscardedLayerWeight = MathF.Max(context.DiscardedLayerWeight, discardedWeight);
			var added = UnityTerrainConversion.AddTile(terrainAsset, tile.Coordinate, heights[tile.Coordinate], indices, weights);
			UnityTerrainConversion.ApplyHoles(added, context.Export.ReadHoles(terrain), terrain.HolesResolution);
		}

		return (resampled, edgeStep);
	}

	/// <summary>
	/// Places each Unity prefab instance as a linked WolfEngine prefab instance with its world transform, under one parent
	/// so the hierarchy stays usable. Both engines share a space and converted meshes are Unity's own, so the transform
	/// carries over as it is.
	/// </summary>
	private void PlacePrefabInstances(ImportContext context, EditorScene scene)
	{
		if (context.Export.PrefabInstances.Count == 0) return;

		var world = scene.World;
		var group = world.CreateEntity("Props", Vector3.Zero, Quaternion.Identity, Vector3.One);
		foreach (var instance in context.Export.PrefabInstances)
		{
			foreach (var kind in instance.OverrideKinds)
			{
				// Unity records static flag changes on a placement's children as GameObject overrides; they change nothing here.
				if (string.Equals(kind, "modified GameObject", StringComparison.Ordinal) == false)
				{
					context.InstanceOverrides[kind] = context.InstanceOverrides.GetValueOrDefault(kind) + 1;
				}
			}

			if (context.ConvertedPrefabs.TryGetValue(instance.PrefabPath, out var prefab) == false)
			{
				Skip(context, "not converted", instance.PrefabPath);
				continue;
			}

			if (prefab.RendererCount == 0)
			{
				var components = prefab.UnsupportedComponents.Count > 0 ? string.Join(", ", prefab.UnsupportedComponents) : "nothing";
				Skip(context, $"draws nothing (has {components})", instance.PrefabPath);
				continue;
			}

			var root = _assetPipelineService.InstantiatePrefab(_projectService.ProjectRootPath!, prefab.PrefabId, scene);
			if (root == default)
			{
				Skip(context, "empty prefab", instance.PrefabPath);
				continue;
			}

			world.SetLocalPosition(root, UnitySpace.ToVector3(instance.Position));
			world.SetLocalRotation(root, UnitySpace.ToQuaternion(instance.Rotation));
			world.SetLocalScale(root, UnitySpace.ToVector3(instance.Scale));
			world.SetParent(root, group);
			context.PrefabInstancesPlaced++;
		}
	}

	/// <summary>
	/// Rebuilds Unity's hierarchy from an export of format 2. Every scene object becomes an entity and every prefab
	/// instance a linked prefab instance, each under its Unity parent with its local transform. Then what each instance
	/// overrides is applied, the scene objects' components are converted, the game's converters run, and each entity is
	/// enabled as Unity's activeInHierarchy would be.
	/// </summary>
	private void ImportHierarchy(ImportContext context, EditorScene scene)
	{
		var world = scene.World;
		var session = context.Session;
		var map = new UnityNodeEntityMap();
		var nodeActive = new Dictionary<Entity, bool>();
		var sceneObjects = new List<(UnitySceneObjectExport Node, Entity Entity)>();
		var instances = new List<(UnityPrefabInstanceExport Instance, UnityPrefabExport Prefab, Entity[] Entities)>();
		var prefabsByPath = context.Export.Prefabs.ToDictionary(prefab => prefab.Path, StringComparer.Ordinal);
		CreateAdditionalSceneGroups(context, scene);

		foreach (var node in context.Export.SceneObjects)
		{
			var entity = world.CreateEntity(
				string.IsNullOrWhiteSpace(node.Name) ? "GameObject" : node.Name,
				UnitySpace.ToVector3(node.Position),
				UnitySpace.ToQuaternion(node.Rotation),
				UnitySpace.ToVector3(node.Scale));
			map.AddNode(node.Id, entity);
			nodeActive[entity] = node.Active;
			sceneObjects.Add((node, entity));
			if (node.Renderer is { } renderer)
			{
				if (IsUnityImpostorCard(context.Export, renderer))
				{
					session.Approximate("Unity impostor card on a scene object left out; its level-0 renderers draw at every distance");
				}
				else
				{
					_prefabImporter.AddRenderers(session, scene, entity, node.Name, renderer, null);
				}
			}
		}

		foreach (var instance in context.Export.PrefabInstances)
		{
			if (TryPlaceInstance(context, scene, instance, prefabsByPath, map, nodeActive, out var prefab, out var entities))
			{
				instances.Add((instance, prefab, entities));
			}
		}

		foreach (var (node, entity) in sceneObjects)
		{
			SetParent(context, world, entity, node.Parent, node.Scene, node.Name, map);
			context.SceneObjectEntities.Add(entity);
		}

		foreach (var (instance, _, entities) in instances)
		{
			SetParent(context, world, entities[0], instance.Parent, instance.Scene, instance.Name, map);
			context.InstanceRootEntities.Add(entities[0]);
		}

		var nodes = new UnityNodeComponentConversion(_prefabImporter.GetMeshes);
		foreach (var (node, entity) in sceneObjects)
		{
			nodes.AddBuiltIns(session, world, entity, node, map);
		}

		foreach (var (instance, prefab, entities) in instances)
		{
			for (var i = 0; i < instance.Nodes.Count; i++)
			{
				var node = instance.Nodes[i];
				if (entities[i] != default && (uint)node.PrefabNode < (uint)prefab.Nodes.Count)
				{
					nodes.ApplyInstanceBuiltIns(session, world, entities[i], node, prefab.Nodes[node.PrefabNode], map);
					ApplyRendererEnabledOverride(world, entities[i], node, prefab.Nodes[node.PrefabNode]);
				}
			}
		}

		var resolver = new UnityReferenceResolver(session, map, _prefabImporter.GetMeshes);
		foreach (var (node, entity) in sceneObjects)
		{
			UnityNodeComponentConversion.RunConverters(session, world, entity, node, UnityComponentSite.SceneObject, resolver, _ => true);
		}

		foreach (var (instance, _, entities) in instances)
		{
			for (var i = 0; i < instance.Nodes.Count; i++)
			{
				if (entities[i] != default)
				{
					UnityNodeComponentConversion.RunConverters(
						session,
						world,
						entities[i],
						instance.Nodes[i],
						UnityComponentSite.PrefabInstance,
						resolver,
						component => component.Overridden || component.Added);
				}
			}
		}

		var all = new List<Entity>();
		world.GetAllEntities(all);
		UnityNodeComponentConversion.ApplyActiveStates(world, nodeActive, all);
		foreach (var (entity, key) in map.GetNodeKeys())
		{
			context.NodeKeys.TryAdd(entity, key);
		}

		context.SceneObjectsImported = sceneObjects.Count;
		context.InactiveObjects = nodeActive.Count(entry => entry.Value == false) - context.RemovedPrefabObjects;
		foreach (var entry in world.ViewIncludingDisabled<MeshRenderer>())
		{
			if (world.IsEnabled<MeshRenderer>(entry.Entity) == false)
			{
				context.DisabledRenderers++;
			}
		}
	}

	/// <summary>
	/// Switches the mesh renderers an instance node got from its prefab on or off where the instance does so unlike
	/// its prefab, such as the originals a mesh combiner disabled: those renderers would otherwise draw under the
	/// combined mesh. The entity's own renderer, or for a mesh of several submeshes the renderers on its
	/// <c>&lt;node&gt;_sub&lt;index&gt;</c> children, are switched; a saved scene keeps it as a component enabled override.
	/// </summary>
	private static void ApplyRendererEnabledOverride(
		World world,
		Entity entity,
		UnityPrefabInstanceNodeExport node,
		UnityPrefabNodeExport prefabNode)
	{
		if (node.RendererEnabled is not { } enabled)
		{
			return;
		}

		if (world.HasComponent<MeshRenderer>(entity))
		{
			world.SetEnabled<MeshRenderer>(entity, enabled);

			return;
		}

		if (world.HasComponent<Children>(entity) == false)
		{
			return;
		}

		var submeshPrefix = $"{prefabNode.Name}_sub";
		var child = world.GetComponent<Children>(entity).First;
		while (child.IsValid && world.IsAlive(child))
		{
			if (world.HasComponent<MeshRenderer>(child) &&
			    world.HasComponent<NameComponent>(child) &&
			    world.GetComponent<NameComponent>(child).Name.StartsWith(submeshPrefix, StringComparison.Ordinal))
			{
				world.SetEnabled<MeshRenderer>(child, enabled);
			}

			child = world.HasComponent<Sibling>(child) ? world.GetComponent<Sibling>(child).Next : default;
		}
	}

	/// <summary>
	/// Instantiates the instance's converted prefab and maps the instance's nodes, and the components its prefab put on
	/// entities of their own, to the instance's entities. Each node takes the instance's name; the root takes the
	/// instance's local transform, and every other node the instance's own where the instance overrides it. Prefab nodes
	/// the instance removed are disabled.
	/// </summary>
	private bool TryPlaceInstance(
		ImportContext context,
		EditorScene scene,
		UnityPrefabInstanceExport instance,
		IReadOnlyDictionary<string, UnityPrefabExport> prefabsByPath,
		UnityNodeEntityMap map,
		Dictionary<Entity, bool> nodeActive,
		out UnityPrefabExport prefab,
		out Entity[] entities)
	{
		entities = [];
		prefab = null!;
		if (context.ConvertedPrefabs.TryGetValue(instance.PrefabPath, out var converted) == false ||
		    prefabsByPath.TryGetValue(instance.PrefabPath, out prefab!) == false ||
		    instance.Nodes.Count == 0)
		{
			Skip(context, "not converted", instance.PrefabPath);
			return false;
		}

		var world = scene.World;
		var root = _assetPipelineService.InstantiatePrefab(_projectService.ProjectRootPath!, converted.PrefabId, scene);
		if (root == default)
		{
			Skip(context, "empty prefab", instance.PrefabPath);
			return false;
		}

		var subtree = new List<Entity>();
		UnityNodeComponentConversion.CollectSubtree(world, root, subtree);
		var byPrefabEntity = new Dictionary<Guid, Entity>();
		foreach (var entity in subtree)
		{
			if (scene.EntityPrefabSourcePaths.TryGetValue(entity, out var sourcePath) && sourcePath.Count > 0)
			{
				byPrefabEntity[sourcePath[0].PrefabEntityId] = entity;
			}
		}

		entities = new Entity[instance.Nodes.Count];
		var placedNodes = new HashSet<int>();
		for (var i = 0; i < instance.Nodes.Count; i++)
		{
			var node = instance.Nodes[i];
			var prefabEntityId = (uint)node.PrefabNode < (uint)converted.NodeEntityIds.Count
				? converted.NodeEntityIds[node.PrefabNode]
				: Guid.Empty;
			if (byPrefabEntity.TryGetValue(prefabEntityId, out var entity) == false)
			{
				continue;
			}

			entities[i] = entity;
			placedNodes.Add(node.PrefabNode);
			map.AddNode(node.Id, entity);
			nodeActive[entity] = node.Active;
			if (string.IsNullOrEmpty(node.Name) == false &&
			    world.HasComponent<NameComponent>(entity) &&
			    string.Equals(world.GetComponent<NameComponent>(entity).Name, node.Name, StringComparison.Ordinal) == false)
			{
				world.GetComponent<NameComponent>(entity).Name = node.Name;
			}
			if (i == 0 || node.TransformOverridden)
			{
				world.SetLocalTransform(
					entity,
					UnitySpace.ToVector3(node.Position),
					UnitySpace.ToQuaternion(node.Rotation),
					UnitySpace.ToVector3(node.Scale));
			}

			foreach (var ((prefabNode, type, index), componentEntityId) in converted.ComponentEntityIds)
			{
				if (prefabNode == node.PrefabNode &&
				    node.Id is { } nodeId &&
				    byPrefabEntity.TryGetValue(componentEntityId, out var componentEntity))
				{
					map.AddComponent(new UnityComponentSlot(nodeId, type, index), componentEntity);
				}
			}
		}

		if (entities[0] == default)
		{
			entities[0] = root;
		}

		for (var prefabNode = 0; prefabNode < converted.NodeEntityIds.Count; prefabNode++)
		{
			if (placedNodes.Contains(prefabNode) == false &&
			    byPrefabEntity.TryGetValue(converted.NodeEntityIds[prefabNode], out var removed))
			{
				nodeActive[removed] = false;
				context.RemovedPrefabObjects++;
			}
		}

		context.PrefabInstancesPlaced++;

		return true;
	}

	/// <summary>
	/// Hangs the entity from its Unity parent; an object at the root of an additional scene, from that scene's group
	/// entity.
	/// </summary>
	private static void SetParent(
		ImportContext context,
		World world,
		Entity entity,
		string? parentId,
		string? additionalScene,
		string name,
		UnityNodeEntityMap map)
	{
		if (parentId is null)
		{
			if (additionalScene is not null)
			{
				world.SetParent(entity, GetAdditionalSceneGroup(context, world, additionalScene).Entity);
			}

			return;
		}

		if (map.TryGetNode(parentId, out var parent) == false)
		{
			context.Warnings.Add($"'{name}' hangs from node '{parentId}', which was not imported; it is placed at the scene root.");
			return;
		}

		world.SetParent(entity, parent);
	}

	/// <summary>
	/// An entity per additional scene of the export, named after the scene and at the origin, which the scene's root
	/// objects go under, so their local transforms stay their world transforms. Its id derives from the scene's GUID.
	/// </summary>
	private static void CreateAdditionalSceneGroups(ImportContext context, EditorScene scene)
	{
		foreach (var additional in context.Export.AdditionalScenes)
		{
			var group = GetAdditionalSceneGroup(context, scene.World, additional.Path);
			if (string.IsNullOrEmpty(additional.Guid) == false)
			{
				context.NodeKeys[group.Entity] = $"scene:{additional.Guid}";
			}
		}
	}

	private static AdditionalSceneGroup GetAdditionalSceneGroup(ImportContext context, World world, string scenePath)
	{
		foreach (var existing in context.AdditionalScenes)
		{
			if (string.Equals(existing.ScenePath, scenePath, StringComparison.Ordinal))
			{
				return existing;
			}
		}

		var entity = world.CreateEntity(
			Path.GetFileNameWithoutExtension(scenePath),
			Vector3.Zero,
			Quaternion.Identity,
			Vector3.One);
		var group = new AdditionalSceneGroup(scenePath, entity);
		context.NodeKeys[entity] = $"scene:{scenePath}";
		context.AdditionalScenes.Add(group);

		return group;
	}

	/// <summary>
	/// Puts each additional scene's group entity and everything under it in the spatial cell
	/// <see cref="UnitySceneImportRequest.Cells"/> gives the scene, or leaves it in the global cell, and reports what
	/// each scene became.
	/// </summary>
	private static void AssignAdditionalSceneCells(ImportContext context, EditorScene scene)
	{
		var layout = context.Request.Cells;
		if (layout is not null)
		{
			scene.SpatialCellSizeMeters = layout.CellSizeMeters;
		}

		var world = scene.World;
		var rootPositions = GetAdditionalSceneRootPositions(context);
		foreach (var group in context.AdditionalScenes)
		{
			Int2? cell = null;
			if (layout is not null && layout.CellsByScene.TryGetValue(group.ScenePath, out var coordinates))
			{
				cell = coordinates;
			}
			else if (layout is not null)
			{
				context.Warnings.Add($"'{group.ScenePath}' has no cell in the layout; its content is in the global cell.");
			}

			var subtree = new List<Entity>();
			UnityNodeComponentConversion.CollectSubtree(world, group.Entity, subtree);
			if (cell is { } key)
			{
				if (scene.SpatialCells.ContainsKey(key) == false)
				{
					scene.SpatialCells[key] = new Cell();
				}

				foreach (var entity in subtree)
				{
					scene.EntityCellKeys[entity] = SceneCellKey.Spatial(key);
				}
			}

			var outside = 0;
			if (cell is { } bounds && layout is not null)
			{
				var (min, max) = SceneManifestDocument.GetSpatialCellBounds(bounds.X, bounds.Y, layout.CellSizeMeters);
				foreach (var position in rootPositions.GetValueOrDefault(group.ScenePath) ?? [])
				{
					if (position.X < min.X || position.X >= max.X || position.Z < min.Y || position.Z >= max.Y)
					{
						outside++;
					}
				}
			}

			group.Report = new UnityAdditionalSceneReport(
				group.ScenePath,
				cell,
				subtree.Count(context.InstanceRootEntities.Contains),
				subtree.Count(context.SceneObjectEntities.Contains),
				subtree.Count,
				outside);
		}
	}

	/// <summary>
	/// Whether a scene object's renderer draws a Unity impostor. Prefab impostor levels are rebaked
	/// (<see cref="UnityImpostorConversion"/>), but a scene object's level of detail group is not exported, so its
	/// impostor would draw as a white card over its own level-0 meshes at every distance.
	/// </summary>
	private static bool IsUnityImpostorCard(UnitySceneExport export, UnityRendererExport renderer)
	{
		foreach (var key in renderer.Materials)
		{
			var material = export.Materials.FirstOrDefault(candidate => candidate.Key == key);
			if (UnityImpostorConversion.IsUnityImpostor(material))
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>The world positions of the objects at the root of each additional scene, by scene path.</summary>
	private static Dictionary<string, List<Vector3>> GetAdditionalSceneRootPositions(ImportContext context)
	{
		var positions = new Dictionary<string, List<Vector3>>(StringComparer.Ordinal);
		foreach (var node in context.Export.SceneObjects)
		{
			if (node.Scene is not null && node.Parent is null)
			{
				Add(node.Scene, UnitySpace.ToVector3(node.Position));
			}
		}

		foreach (var instance in context.Export.PrefabInstances)
		{
			if (instance.Scene is not null && instance.Parent is null)
			{
				Add(instance.Scene, UnitySpace.ToVector3(instance.Position));
			}
		}

		return positions;

		void Add(string scenePath, Vector3 position)
		{
			if (positions.TryGetValue(scenePath, out var list) == false)
			{
				list = [];
				positions.Add(scenePath, list);
			}

			list.Add(position);
		}
	}

	/// <summary>
	/// Counts what the scene's objects held, once per object: scene objects and the objects of each placed instance,
	/// with the instance's values.
	/// </summary>
	private static UnitySceneComponentReport CreateComponentReport(ImportContext context)
	{
		var converted = new SortedDictionary<string, int>(StringComparer.Ordinal);
		var unconverted = new SortedDictionary<string, int>(StringComparer.Ordinal);
		var lights = new SortedDictionary<string, int>(StringComparer.Ordinal);
		var colliders = new SortedDictionary<string, int>(StringComparer.Ordinal);
		var fogVolumes = 0;
		var converters = context.Request.ComponentConverters;
		var nodes = context.Export.SceneObjects
			.Cast<UnityNodeExport>()
			.Concat(context.Export.PrefabInstances.SelectMany(instance => instance.Nodes));
		foreach (var node in nodes)
		{
			foreach (var component in node.Components)
			{
				var counts = converters is not null && converters.TryGet(component.Type, out _) ? converted : unconverted;
				counts[component.Type] = counts.GetValueOrDefault(component.Type) + 1;
			}

			foreach (var collider in node.Colliders)
			{
				colliders[collider.Type] = colliders.GetValueOrDefault(collider.Type) + 1;
			}

			if (node.Light is { } light && string.Equals(light.Type, "Directional", StringComparison.Ordinal) == false)
			{
				lights[light.Type] = lights.GetValueOrDefault(light.Type) + 1;
			}

			if (node.FogVolume is not null)
			{
				fogVolumes++;
			}
		}

		return new UnitySceneComponentReport(
			context.SceneObjectsImported,
			Math.Max(context.InactiveObjects, 0),
			context.RemovedPrefabObjects,
			converted,
			unconverted,
			lights,
			colliders,
			fogVolumes,
			context.Export.Skipped?.ReflectionProbes ?? 0,
			new SortedDictionary<string, int>(context.Session.Approximations, StringComparer.Ordinal),
			context.DisabledRenderers);
	}

	private static void Skip(ImportContext context, string reason, string prefabPath)
	{
		var key = $"{reason}: {Path.GetFileName(prefabPath)}";
		context.SkippedPrefabInstances[key] = context.SkippedPrefabInstances.GetValueOrDefault(key) + 1;
	}

	private Guid ImportLayerSet(
		ImportContext context,
		UnityTerrainGroup group,
		UnityTerrainLayerUnion layers,
		string terrainName,
		string terrainFolder)
	{
		var layerSet = new TerrainLayerSet
		{
			ActiveLayerCount = Math.Max(layers.Layers.Count, 1),
			Layers = []
		};
		foreach (var layer in layers.Layers)
		{
			layerSet.Layers.Add(ImportLayer(context, layer, $"{terrainFolder}/Textures"));
		}

		var biomes = ImportDetailBiomes(context, group, layers, terrainName, terrainFolder);
		for (var i = 0; i < biomes.Length; i++)
		{
			layerSet.Layers[i].Biome = biomes[i];
		}

		context.LayerCount += layers.Layers.Count;

		return RequireCreated(
			WriteDataAsset(context, typeof(TerrainLayerSet), terrainFolder, $"{terrainName} Layers", layerSet),
			$"the layer set of '{terrainName}'");
	}

	/// <summary>
	/// A layer set entry for a Unity terrain layer. A layer several terrains use, such as a tiled terrain and a background
	/// terrain, converts its textures once; each layer set gets its own entry, since biomes are per terrain.
	/// </summary>
	private TerrainLayerDefinition ImportLayer(ImportContext context, UnityTerrainLayerExport layer, string textureFolder)
	{
		var key = string.IsNullOrEmpty(layer.Asset) ? $"{layer.Name}\n{layer.DiffuseTexture}" : layer.Asset;
		if (layer.Missing == false && context.ConvertedLayers.TryGetValue(key, out var converted))
		{
			return new TerrainLayerDefinition
			{
				Name = converted.Name,
				Scale = converted.Scale,
				Albedo = converted.Albedo,
				Normal = converted.Normal,
				Orm = converted.Orm,
				Height = converted.Height
			};
		}

		var definition = ConvertLayer(context, layer, textureFolder);
		if (layer.Missing == false)
		{
			context.ConvertedLayers.Add(key, definition);
		}

		return definition;
	}

	private TerrainLayerDefinition ConvertLayer(ImportContext context, UnityTerrainLayerExport layer, string textureFolder)
	{
		var definition = new TerrainLayerDefinition
		{
			Name = layer.Name,
			Scale = layer.TileSize.Length > 0 ? layer.TileSize[0] : 1.0f
		};
		if (layer.Missing)
		{
			context.Warnings.Add("A terrain layer slot is empty in Unity; it imports as an empty layer.");
			return definition;
		}

		if (layer.TileSize.Length > 1 && MathF.Abs(layer.TileSize[0] - layer.TileSize[1]) > 0.001f)
		{
			context.Warnings.Add($"Layer '{layer.Name}' tiles {layer.TileSize[0]} × {layer.TileSize[1]} m; WolfEngine layers tile squarely, so it uses {layer.TileSize[0]} m.");
		}

		if (MathF.Abs(layer.NormalScale - 1.0f) > 0.001f)
		{
			context.Warnings.Add($"Layer '{layer.Name}' scales its normals by {layer.NormalScale}; the normal map imports unscaled.");
		}

		var baseName = SanitizeFileName(layer.Name);
		var diffuse = LoadUnityImage(context, layer.DiffuseTexture);
		if (diffuse is not null)
		{
			definition.Albedo = WriteTexture(CreateAlbedo(diffuse, layer), $"{textureFolder}/{baseName}_Albedo.png", TextureSemantic.BaseColor);
		}

		var normal = LoadUnityImage(context, layer.NormalTexture);
		if (normal is not null)
		{
			definition.Normal = WriteTexture(normal, $"{textureFolder}/{baseName}_Normal.png", TextureSemantic.Normal);
		}

		var mask = LoadUnityImage(context, layer.MaskTexture);
		if (mask is not null)
		{
			definition.Orm = WriteTexture(CreateOrm(mask, layer), $"{textureFolder}/{baseName}_ORM.png", TextureSemantic.MetallicRoughness);
			definition.Height = WriteTexture(CreateHeight(mask, layer), $"{textureFolder}/{baseName}_Height.png", TextureSemantic.Occlusion);
		}
		else
		{
			context.Warnings.Add($"Layer '{layer.Name}' has no mask map, so it imports without ORM and height.");
		}

		return definition;
	}

	/// <summary>The diffuse colour with Unity's remap applied, opaque. Its alpha holds smoothness, which the ORM map carries.</summary>
	private static RgbaImage CreateAlbedo(RgbaImage diffuse, UnityTerrainLayerExport layer)
	{
		var output = new RgbaImage(diffuse.Width, diffuse.Height);
		for (var y = 0; y < diffuse.Height; y++)
		{
			for (var x = 0; x < diffuse.Width; x++)
			{
				var pixel = diffuse[x, y];
				output[x, y] = new RgbaPixel(
					Remap(pixel.R, layer.DiffuseRemapMin, layer.DiffuseRemapMax, 0),
					Remap(pixel.G, layer.DiffuseRemapMin, layer.DiffuseRemapMax, 1),
					Remap(pixel.B, layer.DiffuseRemapMin, layer.DiffuseRemapMax, 2));
			}
		}

		return output;
	}

	/// <summary>
	/// Unity mask maps hold metallic, occlusion, height and smoothness in R, G, B and A, each remapped into the layer's
	/// mask range. WolfEngine's ORM map holds occlusion, roughness and metallic.
	/// </summary>
	private static RgbaImage CreateOrm(RgbaImage mask, UnityTerrainLayerExport layer)
	{
		var output = new RgbaImage(mask.Width, mask.Height);
		for (var y = 0; y < mask.Height; y++)
		{
			for (var x = 0; x < mask.Width; x++)
			{
				var pixel = mask[x, y];
				var smoothness = Remap(pixel.A, layer.MaskMapRemapMin, layer.MaskMapRemapMax, 3);
				output[x, y] = new RgbaPixel(
					Remap(pixel.G, layer.MaskMapRemapMin, layer.MaskMapRemapMax, 1),
					(byte)(255 - smoothness),
					Remap(pixel.R, layer.MaskMapRemapMin, layer.MaskMapRemapMax, 0));
			}
		}

		return output;
	}

	private static RgbaImage CreateHeight(RgbaImage mask, UnityTerrainLayerExport layer)
	{
		var output = new RgbaImage(mask.Width, mask.Height);
		for (var y = 0; y < mask.Height; y++)
		{
			for (var x = 0; x < mask.Width; x++)
			{
				var height = Remap(mask[x, y].B, layer.MaskMapRemapMin, layer.MaskMapRemapMax, 2);
				output[x, y] = new RgbaPixel(height, height, height);
			}
		}

		return output;
	}

	private static byte Remap(byte value, float[] min, float[] max, int channel)
	{
		var low = channel < min.Length ? min[channel] : 0.0f;
		var high = channel < max.Length ? max[channel] : 1.0f;
		var remapped = low + ((value / 255.0f) * (high - low));

		return (byte)Math.Clamp((int)MathF.Round(remapped * 255.0f), 0, 255);
	}

	/// <summary>
	/// Places every tile's terrain trees as the terrain asset's placed foliage, in its entity's space, so each tree is
	/// stored on the tile it stands on. Tree prototypes are matched across tiles by prefab, so each prefab is one foliage
	/// type in the terrain's type list.
	/// </summary>
	/// <returns>The trees placed.</returns>
	private int ImportTrees(ImportContext context, UnityTerrainGroup group, TerrainAsset terrainAsset)
	{
		var foliage = terrainAsset.Foliage;
		var typeIndicesByPrefab = new Dictionary<string, int>(StringComparer.Ordinal);
		var instances = new List<FoliageInstance>();
		foreach (var tile in group.Tiles)
		{
			var terrain = tile.Terrain;
			if (terrain.Trees.Count == 0)
			{
				continue;
			}

			var typeIndices = new int[terrain.TreePrototypes.Count];
			for (var i = 0; i < terrain.TreePrototypes.Count; i++)
			{
				typeIndices[i] = ResolveTreeType(context, foliage, typeIndicesByPrefab, terrain.TreePrototypes[i].Prefab);
			}

			foreach (var tree in terrain.Trees)
			{
				var typeIndex = (uint)tree.Prototype < (uint)typeIndices.Length ? typeIndices[tree.Prototype] : -1;
				if (typeIndex < 0)
				{
					var prefabPath = (uint)tree.Prototype < (uint)terrain.TreePrototypes.Count
						? terrain.TreePrototypes[tree.Prototype].Prefab ?? "(no prefab)"
						: $"(prototype {tree.Prototype})";
					context.UnresolvedTreePrefabs[prefabPath] = context.UnresolvedTreePrefabs.GetValueOrDefault(prefabPath) + 1;
					continue;
				}

				instances.Add(UnityTerrainGrouping.CreateTreeInstance(group, tile, tree, typeIndex));
			}
		}

		if (foliage.Types.Count == 0 || instances.Count == 0) return 0;

		foliage.AddInstances(terrainAsset.GetLayout(group.TileSizeMeters), instances);
		context.TreesImported += instances.Count;

		return instances.Count;
	}

	/// <summary>The foliage type index drawing a tree prototype's prefab, adding the type on first use, or -1 when it did not convert.</summary>
	private int ResolveTreeType(
		ImportContext context,
		TerrainFoliageData foliage,
		Dictionary<string, int> typeIndicesByPrefab,
		string? prefabPath)
	{
		if (string.IsNullOrWhiteSpace(prefabPath)) return -1;
		if (typeIndicesByPrefab.TryGetValue(prefabPath, out var known)) return known;

		var index = -1;
		if (context.ConvertedPrefabs.TryGetValue(prefabPath, out var converted) &&
		    _projectService.TryGetAsset(converted.PrefabId, out var prefab))
		{
			index = foliage.AddType(GetOrCreateFoliageType(context, prefab));
		}

		typeIndicesByPrefab.Add(prefabPath, index);

		return index;
	}

	/// <summary>
	/// Converts the tiles' mesh detail prototypes into detail foliage types, fits each one's painted density to the
	/// terrain's layers over every tile that paints it, and writes a biome per layer that grows anything. Unity's detail
	/// maps themselves are not kept.
	/// </summary>
	/// <remarks>
	/// Prototypes are matched across tiles by prefab. A biome grows on its layer wherever the layer is, so a plant Unity
	/// painted on some tiles only also grows on the others where they have its layers; the summary says how many tiles
	/// painted it.
	/// </remarks>
	/// <returns>Per layer set entry, its biome, or an empty reference for a layer that grows no detail.</returns>
	private AssetRef<FoliageBiome>[] ImportDetailBiomes(
		ImportContext context,
		UnityTerrainGroup group,
		UnityTerrainLayerUnion layers,
		string terrainName,
		string terrainFolder)
	{
		var layerCount = layers.Layers.Count;
		var biomes = new AssetRef<FoliageBiome>[layerCount];
		if (layerCount == 0) return biomes;

		var fits = new Dictionary<string, DetailFitInProgress>(StringComparer.Ordinal);
		var skipped = new HashSet<string>(StringComparer.Ordinal);
		foreach (var tile in group.Tiles)
		{
			var terrain = tile.Terrain;
			if (terrain.Layers.Count == 0) continue;

			var details = context.Export.ReadDetails(terrain);
			if (details.Length == 0) continue;

			var size = terrain.GetSize();
			var terrainArea = size.X * size.Z;
			var cellArea = terrainArea / ((float)terrain.DetailResolution * terrain.DetailResolution);
			var coverage = string.Equals(terrain.DetailScatterMode, "CoverageMode", StringComparison.Ordinal);
			var planeSize = terrain.DetailResolution * terrain.DetailResolution;
			UnityDetailBlocks? blocks = null;
			for (var prototypeIndex = 0; prototypeIndex < terrain.DetailPrototypes.Count; prototypeIndex++)
			{
				var prototype = terrain.DetailPrototypes[prototypeIndex];
				var label = prototype.Prefab ?? prototype.Texture ?? $"(prototype {prototypeIndex})";
				if (prototype.UsePrototypeMesh == false || string.IsNullOrWhiteSpace(prototype.Prefab))
				{
					skipped.Add($"{label}: grass billboards are not supported; only mesh detail converts");
					continue;
				}

				if (fits.TryGetValue(prototype.Prefab, out var fit) == false)
				{
					if (context.ConvertedPrefabs.TryGetValue(prototype.Prefab, out var converted) == false ||
					    _projectService.TryGetAsset(converted.PrefabId, out var prefab) == false)
					{
						skipped.Add($"{label}: the prefab did not convert");
						continue;
					}

					fit = new DetailFitInProgress(prototype, prefab, new UnityDetailFitAccumulator(layerCount));
					fits.Add(prototype.Prefab, fit);
				}

				blocks ??= UnityDetailConversion.MeasureBlocks(
					context.Export.ReadAlphamaps(terrain),
					terrain.AlphamapResolution,
					terrain.Layers.Count,
					layers.GetRemap(terrain).ToArray(),
					layerCount,
					terrain.DetailResolution,
					terrainArea);
				fit.Accumulator.Add(
					blocks,
					details.AsSpan(prototypeIndex * planeSize, planeSize),
					GetDetailDensityPerValue(terrain, prototype, cellArea, coverage));
				// A tile can list the same prefab more than once; it still counts as one tile painting it.
				if (ReferenceEquals(fit.LastTerrain, terrain) == false)
				{
					fit.Tiles++;
					fit.LastTerrain = terrain;
				}

				fit.Distance = MathF.Max(fit.Distance, terrain.DetailObjectDistance);
			}
		}

		context.SkippedDetailPrototypes.AddRange(skipped.Order(StringComparer.Ordinal));

		var entries = new List<FoliageBiomeEntry>[layerCount];
		for (var i = 0; i < entries.Length; i++)
		{
			entries[i] = [];
		}

		foreach (var (prefabPath, inProgress) in fits)
		{
			var fit = inProgress.Accumulator.Solve();
			var label = group.Tiles.Count > 1 ? $"{prefabPath} ({inProgress.Tiles} of {group.Tiles.Count} tiles)" : prefabPath;
			if (fit.PaintedPlants <= 0.0)
			{
				context.SkippedDetailPrototypes.Add($"{label}: not painted anywhere");
				continue;
			}

			var type = GetOrCreateDetailFoliageType(context, inProgress.Prefab, inProgress.Distance);
			var densities = new Dictionary<string, float>(StringComparer.Ordinal);
			for (var layer = 0; layer < layerCount; layer++)
			{
				var density = fit.Densities[layer];
				if (density < MinimumDetailDensity)
				{
					continue;
				}

				densities[layers.Layers[layer].Name] = density;
				entries[layer].Add(CreateBiomeEntry(inProgress.Prototype, type, density));
			}

			context.DetailFits.Add(new UnityDetailPrototypeReport(
				label,
				densities,
				fit.PaintedPlants,
				fit.FittedPlants,
				fit.RelativeError));
		}

		for (var layer = 0; layer < layerCount; layer++)
		{
			if (entries[layer].Count == 0)
			{
				continue;
			}

			var layerName = SanitizeFileName(string.IsNullOrWhiteSpace(layers.Layers[layer].Name) ? $"Layer {layer}" : layers.Layers[layer].Name);
			var biome = new FoliageBiome
			{
				Entries = entries[layer]
			};
			var biomeId = RequireCreated(
				WriteDataAsset(context, typeof(FoliageBiome), $"{terrainFolder}/Biomes", $"{terrainName} {layerName}", biome),
				$"the biome of layer '{layerName}'");
			biomes[layer] = new AssetRef<FoliageBiome> { NodeId = biomeId };
		}

		return biomes;
	}

	/// <summary>One detail prototype's fit across the tiles that paint it, by prefab.</summary>
	private sealed class DetailFitInProgress
	{
		public DetailFitInProgress(UnityDetailPrototypeExport prototype, AssetDatabaseEntry prefab, UnityDetailFitAccumulator accumulator)
		{
			Prototype = prototype;
			Prefab = prefab;
			Accumulator = accumulator;
		}

		/// <summary>The prototype as the first tile that paints it has it, which gives the plant's size range.</summary>
		public UnityDetailPrototypeExport Prototype { get; }
		public AssetDatabaseEntry Prefab { get; }
		public UnityDetailFitAccumulator Accumulator { get; }
		public int Tiles { get; set; }

		/// <summary>The last tile that painted the prototype, so a tile listing it twice counts once.</summary>
		public UnityTerrainExport? LastTerrain { get; set; }

		/// <summary>The farthest any of its tiles draws detail.</summary>
		public float Distance { get; set; }
	}

	/// <summary>Below this many plants per square metre a fitted layer density is noise from the fit, and dropped.</summary>
	private const float MinimumDetailDensity = 0.01f;

	/// <summary>
	/// Plants per square metre one unit of a detail map value stands for. In instance count mode a value is a plant count
	/// per cell. In coverage mode it is coverage out of 255, which Unity turns into plants by the prototype's density
	/// relative to its size; that is approximated as density plants per square metre at full coverage.
	/// </summary>
	private static float GetDetailDensityPerValue(
		UnityTerrainExport terrain,
		UnityDetailPrototypeExport prototype,
		float cellArea,
		bool coverage)
	{
		var scale = prototype.UseDensityScaling ? Math.Clamp(terrain.DetailObjectDensity, 0.0f, 1.0f) : 1.0f;
		if (coverage)
		{
			return prototype.Density * scale / 255.0f;
		}

		return cellArea > 0.0f ? scale / cellArea : 0.0f;
	}

	/// <summary>
	/// Unity scales detail by a width and a height picked from their ranges with the same noise, so wide plants are also
	/// tall ones. The entry keeps the height range and the width as a ratio of it.
	/// </summary>
	private static FoliageBiomeEntry CreateBiomeEntry(UnityDetailPrototypeExport prototype, AssetRef<FoliageType> type, float density)
	{
		var minHeight = MathF.Max(prototype.MinHeight, 0.01f);
		var maxHeight = MathF.Max(prototype.MaxHeight, minHeight);
		var minRatio = prototype.MinWidth / minHeight;
		var maxRatio = prototype.MaxWidth / maxHeight;

		return new FoliageBiomeEntry
		{
			Type = type,
			Density = density,
			MinHeightScale = minHeight,
			MaxHeightScale = maxHeight,
			MinWidthRatio = MathF.Max(0.01f, MathF.Min(minRatio, maxRatio)),
			MaxWidthRatio = MathF.Max(0.01f, MathF.Max(minRatio, maxRatio)),
			AlignToNormal = Math.Clamp(prototype.AlignToGround, 0.0f, 1.0f)
		};
	}

	/// <summary>
	/// Creates a foliage type for drawing a prefab as detail: out to Unity's detail distance, shadowed near the camera
	/// only, and never ray traced. Kept apart from a tree type for the same prefab, whose distances differ.
	/// </summary>
	private AssetRef<FoliageType> GetOrCreateDetailFoliageType(ImportContext context, AssetDatabaseEntry prefab, float distance)
	{
		if (context.DetailTypesByPrefab.TryGetValue(prefab.Id, out var known))
		{
			return known;
		}

		var cullDistance = MathF.Max(distance, 1.0f);
		var name = $"{GetPrefabFileName(prefab)} Detail";
		var type = new FoliageType
		{
			Prefab = new AssetRef<Prefab> { NodeId = prefab.Id },
			CullDistance = cullDistance,
			ShadowDistance = MathF.Min(DetailShadowDistance, cullDistance),
			RayTracingDistance = 0.0f,
			DetailFadeDistance = cullDistance * 0.25f
		};
		var typeId = RequireCreated(
			WriteDataAsset(context, typeof(FoliageType), $"{context.TargetFolder}/Foliage Types", name, type),
			$"the detail foliage type for '{name}'");
		var created = new AssetRef<FoliageType> { NodeId = typeId };
		context.DetailTypesByPrefab.Add(prefab.Id, created);
		context.CreatedFoliageTypes.Add(name);

		return created;
	}

	/// <summary>How far imported detail casts shadows, in metres: the nearest cascade or two.</summary>
	private const float DetailShadowDistance = 25.0f;

	private static string GetPrefabFileName(AssetDatabaseEntry entry)
	{
		var fileName = Path.GetFileName(entry.RelativeSourcePath);
		const string extension = ".prefab.json";

		return fileName.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? fileName[..^extension.Length] : fileName;
	}

	/// <summary>Uses a project foliage type that already draws the prefab, or creates one with default distances.</summary>
	private AssetRef<FoliageType> GetOrCreateFoliageType(ImportContext context, AssetDatabaseEntry prefab)
	{
		if (context.FoliageTypesByPrefab.TryGetValue(prefab.Id, out var known))
		{
			return known;
		}

		foreach (var mounted in _projectService.CurrentAssetCatalog.Assets)
		{
			if (FoliageAssetTypes.IsFoliageType(mounted.Asset) == false ||
			    mounted.Asset.RelativeSourcePath.StartsWith(context.TargetFolder + "/", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			var reference = new AssetRef<FoliageType> { NodeId = mounted.Asset.Id };
			if (reference.Asset is { } existing && existing.Prefab.NodeId == prefab.Id)
			{
				context.FoliageTypesByPrefab.Add(prefab.Id, reference);
				return reference;
			}
		}

		var name = GetPrefabFileName(prefab);
		var type = new FoliageType
		{
			Prefab = new AssetRef<Prefab> { NodeId = prefab.Id }
		};
		var typeId = RequireCreated(
			WriteDataAsset(context, typeof(FoliageType), $"{context.TargetFolder}/Foliage Types", name, type),
			$"the foliage type for '{name}'");
		var created = new AssetRef<FoliageType> { NodeId = typeId };
		context.FoliageTypesByPrefab.Add(prefab.Id, created);
		context.CreatedFoliageTypes.Add(name);

		return created;
	}

	/// <summary>
	/// Adds an export's water to a scene imported before water was, or replaces the water it has, and saves the scene.
	/// Nothing else in the scene changes.
	/// </summary>
	/// <summary>
	/// Cuts the holes of a Unity export's terrains into a scene's terrains that an earlier import made, without importing
	/// anything else: each terrain whose tiles are exactly a group of the export's terrains (see
	/// <see cref="UnityTerrainGrouping"/>) takes those terrains' holes, and the tile files whose holes changed are
	/// written and the terrain reimported. The scene itself is not changed.
	/// </summary>
	public UnityTerrainHolesImportReport ImportTerrainHoles(UnityTerrainHolesImportRequest request)
	{
		ArgumentNullException.ThrowIfNull(request);

		if (_projectService.HasOpenProject == false)
		{
			throw new InvalidOperationException("Open a project before importing terrain holes.");
		}

		var export = UnitySceneExport.Load(request.ExportFolder);
		var groups = UnityTerrainGrouping.Group(export.Terrains);
		var scene = _sceneFactory.Load(request.SceneId);
		var terrainIds = new HashSet<Guid>();
		foreach (var entry in scene.World.ViewIncludingDisabled<TerrainComponent>())
		{
			if (entry.First.TerrainAsset.NodeId != Guid.Empty)
			{
				terrainIds.Add(entry.First.TerrainAsset.NodeId);
			}
		}

		var terrains = new List<UnityTerrainHolesImportSummary>();
		var warnings = new List<string>();
		foreach (var terrainId in terrainIds)
		{
			if (_projectService.TryGetAsset(terrainId, out var asset) == false ||
			    asset.Type != AssetType.Terrain)
			{
				continue;
			}

			var path = _projectService.GetAbsoluteAssetPath(asset.Id, asset.RelativeAssetPath);
			var terrainAsset = TerrainAssetSerializer.Read(path, Path.GetFileNameWithoutExtension(path));
			var group = FindGroupForTiles(groups, terrainAsset);
			if (group is null)
			{
				warnings.Add($"Terrain '{asset.RelativeAssetPath}': no group of the export's terrains has exactly its tiles, so its holes were left as they are.");
				continue;
			}

			var changedTiles = 0;
			var holeCells = 0;
			foreach (var groupTile in group.Tiles)
			{
				var tile = terrainAsset.GetTile(groupTile.Coordinate);
				var before = tile.HolesVersion;
				holeCells += UnityTerrainConversion.ApplyHoles(tile, export.ReadHoles(groupTile.Terrain), groupTile.Terrain.HolesResolution);
				if (tile.HolesVersion == before)
				{
					continue;
				}

				TerrainAssetSerializer.WriteTile(path, tile);
				changedTiles++;
			}

			if (changedTiles > 0)
			{
				_projectService.RefreshAssetSource(asset.RelativeAssetPath);
			}

			terrains.Add(new UnityTerrainHolesImportSummary(
				asset.RelativeAssetPath,
				group.Tiles.Count(tile => terrainAsset.GetTile(tile.Coordinate).HasHoles),
				holeCells,
				changedTiles));
		}

		return new UnityTerrainHolesImportReport(scene.AssetId, terrains, warnings);
	}

	private static UnityTerrainGroup? FindGroupForTiles(IReadOnlyList<UnityTerrainGroup> groups, TerrainAsset terrainAsset)
	{
		foreach (var group in groups)
		{
			if (group.Tiles.Count != terrainAsset.TileCount ||
			    group.HeightmapResolution != terrainAsset.HeightmapWidth)
			{
				continue;
			}

			if (group.Tiles.All(tile => terrainAsset.ContainsTile(tile.Coordinate)))
			{
				return group;
			}
		}

		return null;
	}

	public UnityWaterImportReport ImportWater(UnityWaterImportRequest request)
	{
		ArgumentNullException.ThrowIfNull(request);

		if (_projectService.HasOpenProject == false)
		{
			throw new InvalidOperationException("Open a project before importing water.");
		}

		var export = UnitySceneExport.Load(request.ExportFolder);
		var targetFolder = ProjectPathUtility.NormalizeAssetsFolderPath(request.TargetFolder);
		var context = new ImportContext(
			new UnitySceneImportRequest(
				request.ExportFolder,
				targetFolder,
				string.Empty,
				request.UnityProjectPath,
				AdditionalCrestWaterFiles: request.AdditionalCrestWaterFiles),
			export,
			targetFolder);
		var scene = _sceneFactory.Load(request.SceneId);

		var existing = new List<Entity>();
		foreach (var entry in scene.World.ViewIncludingDisabled<WaterBody>())
		{
			existing.Add(entry.Entity);
		}

		for (var i = 0; i < existing.Count; i++)
		{
			scene.World.DestroyEntity(existing[i]);
		}

		AddWaterBodies(context, scene);
		AddCrestWater(context, scene);
		_sceneFactory.Save(scene);

		return new UnityWaterImportReport(
			scene.AssetId,
			context.RiversImported,
			context.LakesImported,
			existing.Count,
			context.Warnings,
			context.CrestWater.Ocean is null ? 0 : 1,
			context.CrestWater);
	}

	/// <summary>
	/// Adds the scene's Crest water and that of <see cref="UnitySceneImportRequest.AdditionalCrestWaterFiles"/>: an
	/// ocean body for the ocean and a river or lake for each spline that sets the water's height, all drawn with one
	/// Water material made from Crest's ocean material, as Crest draws them. See <see cref="UnityCrestWaterConversion"/>.
	/// </summary>
	private void AddCrestWater(ImportContext context, EditorScene scene)
	{
		var sources = new List<(UnityCrestWaterExport Water, string? Label)>();
		if (context.Export.CrestWater is { IsEmpty: false } own)
		{
			sources.Add((own, null));
		}

		foreach (var file in context.Request.AdditionalCrestWaterFiles ?? [])
		{
			foreach (var sceneWater in UnityCrestWaterFile.Load(file).Scenes)
			{
				sources.Add((sceneWater.CrestWater, Path.GetFileNameWithoutExtension(sceneWater.ScenePath)));
			}
		}

		if (sources.Count == 0)
		{
			return;
		}

		var rivers = new List<string>();
		var lakes = new List<string>();
		var skipped = new List<string>();
		var notes = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
		string? oceanName = null;
		Guid? materialId = null;
		var materialOcean = sources.Select(source => source.Water.Ocean).FirstOrDefault(ocean => ocean is not null);
		foreach (var (water, label) in sources)
		{
			var plan = UnityCrestWaterConversion.Describe(water, label, notes);
			skipped.AddRange(plan.Skipped);
			if (plan.Bodies.Count == 0 && plan.Ocean is null)
			{
				continue;
			}

			materialId ??= ImportCrestMaterial(context, materialOcean);
			foreach (var body in plan.Bodies)
			{
				var entity = scene.World.CreateEntity(body.Body.Name, body.Body.Origin, Quaternion.Identity, Vector3.One);
				UnityWaterConversion.AddBody(scene.World, entity, body.Body, materialId.Value);
				context.NodeKeys[entity] = body.Key;
				if (body.Body.Kind == WaterBodyKind.River)
				{
					context.RiversImported++;
					rivers.Add(body.Body.Name);
				}
				else
				{
					context.LakesImported++;
					lakes.Add(body.Body.Name);
				}
			}

			if (plan.Ocean is not null && label is null)
			{
				var ocean = scene.World.CreateEntity(
					plan.Ocean.Name,
					new Vector3(0.0f, plan.Ocean.SeaLevel, 0.0f),
					Quaternion.Identity,
					Vector3.One);
				scene.World.AddComponent(ocean, new WaterBody
				{
					Kind = WaterBodyKind.Ocean,
					Material = new AssetRef<Material> { NodeId = materialId.Value },
					Ocean = plan.Ocean.Waves
				});
				context.NodeKeys[ocean] = plan.Ocean.Key;
				oceanName = string.Create(
					System.Globalization.CultureInfo.InvariantCulture,
					$"{plan.Ocean.Name} at {plan.Ocean.SeaLevel:0.###} m");
			}
			else if (plan.Ocean is not null)
			{
				skipped.Add($"Crest ocean '{plan.Ocean.Name}' in {label}: a world has one ocean, the imported scene's");
			}
		}

		var approximations = UnityCrestWaterConversion.FormatApproximations(notes);
		context.CrestWater = new UnityCrestWaterImportSummary(rivers, lakes, oceanName, skipped, approximations);
	}

	/// <summary>
	/// The Water material Crest's water is drawn with, from the ocean's material, or from Crest's defaults when no scene
	/// has an ocean.
	/// </summary>
	private Guid ImportCrestMaterial(ImportContext context, UnityCrestOceanExport? ocean)
	{
		var name = ocean?.Material is { } path ? Path.GetFileNameWithoutExtension(path) : "Crest Water";
		var properties = ocean?.MaterialProperties ?? new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
		var plan = UnityCrestWaterConversion.DescribeMaterial(name, properties);

		return _prefabImporter.ImportWaterMaterial(
			context.Export,
			context.Request.UnityProjectPath,
			context.TargetFolder,
			plan,
			context.Warnings);
	}

	/// <summary>
	/// Rebuilds the scene's water surfaces as water bodies, rivers from their strips and lakes from their outlines, each
	/// with a Water material converted from its Unity material.
	/// </summary>
	private void AddWaterBodies(ImportContext context, EditorScene scene)
	{
		var materials = new Dictionary<string, Guid>(StringComparer.Ordinal);
		foreach (var surface in context.Export.WaterSurfaces)
		{
			if (UnityWaterConversion.IsWaterShader(surface.Shader) == false)
			{
				continue;
			}

			var plan = UnityWaterConversion.Describe(surface, out var reason);
			if (plan is null)
			{
				context.Warnings.Add($"Water surface '{surface.Name}' was skipped: {reason}.");
				continue;
			}

			var materialKey = surface.Material ?? surface.Name;
			if (materials.TryGetValue(materialKey, out var materialId) == false)
			{
				var materialPlan = UnityWaterConversion.DescribeMaterial(
					Path.GetFileNameWithoutExtension(materialKey),
					surface.Shader,
					surface.WaterMaterial);
				materialId = _prefabImporter.ImportWaterMaterial(
					context.Export,
					context.Request.UnityProjectPath,
					context.TargetFolder,
					materialPlan,
					context.Warnings);
				materials.Add(materialKey, materialId);
			}

			var entity = scene.World.CreateEntity(plan.Name, plan.Origin, Quaternion.Identity, Vector3.One);
			UnityWaterConversion.AddBody(scene.World, entity, plan, materialId);

			if (plan.Kind == WaterBodyKind.River)
			{
				context.RiversImported++;
			}
			else
			{
				context.LakesImported++;
			}
		}
	}

	private static void AddLights(ImportContext context, EditorScene scene)
	{
		foreach (var light in context.Export.Lights)
		{
			// From format 2 every light comes with the node it sits on, directional lights too, so a sun stays a child of
			// whatever turns it, such as a day and night cycle. The list remains for format 1, which has only these.
			if (context.Export.FormatVersion >= 2)
			{
				continue;
			}

			if (string.Equals(light.Type, "Directional", StringComparison.Ordinal) == false)
			{
				context.Warnings.Add($"Light '{light.Name}' is a {light.Type} light; this export format carries only directional lights.");

				continue;
			}

			var color = UnityLightConversion.GetDirectionalColor(light.Color, light.UseColorTemperature, light.ColorTemperature);
			var entity = scene.World.CreateEntity(
				string.IsNullOrWhiteSpace(light.Name) ? "Sun" : light.Name,
				UnitySpace.ToVector3(light.Position),
				UnitySpace.ToQuaternion(light.Rotation),
				Vector3.One);
			scene.World.AddComponent(entity, new Light
			{
				Type = LightType.Directional,
				Intensity = light.Intensity * context.Request.LightIntensityScale,
				Range = UnityLightConversion.DirectionalRange,
				Color = color,
				HorizonFade = true
			});
		}
	}

	private static void AddMainCamera(ImportContext context, EditorScene scene)
	{
		var exported = context.Export.Cameras.FirstOrDefault(camera => camera.IsMain) ?? context.Export.Cameras.FirstOrDefault();
		if (exported is null) return;

		var entity = scene.World.CreateEntity(
			string.IsNullOrWhiteSpace(exported.Name) ? "Main Camera" : exported.Name,
			UnitySpace.ToVector3(exported.Position),
			UnitySpace.ToQuaternion(exported.Rotation),
			Vector3.One);
		var camera = new Camera();
		camera.ApplyDefaultValues(scene.World, entity);
		camera.NearPlane = exported.NearClip;
		camera.FarPlane = exported.FarClip;
		camera.SetPerspective(exported.FieldOfView);
		scene.World.AddComponent(entity, camera);
	}

	private void AddWorldSettings(ImportContext context, EditorScene scene)
	{
		Guid renderConfigId;
		if (context.Request.RenderConfig is { } renderConfig)
		{
			renderConfigId = RequireCreated(
				WriteDataAsset(context, typeof(RenderConfig), context.TargetFolder, context.Request.RenderConfigName, renderConfig),
				"the scene's render config");
		}
		else if (string.IsNullOrWhiteSpace(context.Request.RenderConfigPath))
		{
			return;
		}
		else if (_assetPipelineService.TryGetPrimaryNodeIdForRelativeSourcePath(
			         _projectService.ProjectRootPath!,
			         context.Request.RenderConfigPath,
			         out renderConfigId) == false)
		{
			context.Warnings.Add($"Render config '{context.Request.RenderConfigPath}' was not found; the scene uses default settings.");
			return;
		}

		var entity = scene.World.CreateEntity("World Settings", Vector3.Zero, Quaternion.Identity, Vector3.One);
		scene.World.AddComponent(entity, new WorldSettings
		{
			RenderConfigAsset = new AssetRef<RenderConfig> { NodeId = renderConfigId }
		});
	}

	private RgbaImage? LoadUnityImage(ImportContext context, string? unityAssetPath)
	{
		if (string.IsNullOrWhiteSpace(unityAssetPath)) return null;

		var path = Path.Combine(context.Request.UnityProjectPath, unityAssetPath);
		if (File.Exists(path) == false)
		{
			context.Warnings.Add($"Texture '{unityAssetPath}' was not found in the Unity project.");
			return null;
		}

		return UnityImageFiles.TryLoad(path, unityAssetPath, context.Warnings, out var image) ? image : null;
	}

	private AssetRef<Texture> WriteTexture(RgbaImage image, string relativePath, TextureSemantic semantic)
	{
		var ids = UnityImportIds.GetAssetIds(_projectService, _metadataStore, relativePath);
		GeneratedTextureWriter.Write(_projectService, _metadataStore, image, relativePath, semantic);
		var nodeId = UnityImportIds.Restamp(_projectService, _metadataStore, relativePath, ids);
		_projectService.RefreshAssetSource(relativePath);

		return new AssetRef<Texture> { NodeId = nodeId };
	}

	/// <summary>
	/// Writes a data asset under <paramref name="baseName"/>, numbered when this import already wrote one of that name,
	/// keeping the ids of one written there before.
	/// </summary>
	private EditorAssetCreationResult WriteDataAsset(
		ImportContext context,
		Type dataAssetType,
		string folder,
		string baseName,
		IDataAsset content)
	{
		var name = context.Session.ReserveName($"data:{folder}", baseName);
		var relativePath = $"{ProjectPathUtility.NormalizeAssetsFolderPath(folder)}/{name}{DataAssetFile.FileExtension}";
		var metadata = UnityImportIds.CreateMetadata(
			_projectService,
			_metadataStore,
			relativePath,
			AssetImporterIds.DataAsset,
			AssetType.DataAsset,
			name);

		return _dataAssetCreator.ReplaceDataAsset(dataAssetType, relativePath, content, metadata);
	}

	/// <summary>
	/// Deletes what an earlier import of this scene wrote, apart from meta files, so that what this import writes again
	/// keeps its ids and nothing it no longer writes is left behind. <see cref="DeleteStaleAssets"/> removes the meta
	/// files left without an asset afterwards.
	/// </summary>
	private void ClearForReimport(ImportContext context, string scenePath)
	{
		if (string.Equals(context.TargetFolder, AssetPipelinePaths.AssetsFolderName, StringComparison.OrdinalIgnoreCase))
		{
			throw new InvalidOperationException("Replacing an import needs a target folder of its own, not the Assets folder.");
		}

		foreach (var file in EnumerateImportFiles(context, scenePath))
		{
			if (file.EndsWith(MetaExtension, StringComparison.OrdinalIgnoreCase) == false)
			{
				File.Delete(file);
			}
		}
	}

	/// <summary>Deletes, with their meta files, the assets an earlier import wrote that this one did not write again.</summary>
	private void DeleteStaleAssets(ImportContext context, string scenePath)
	{
		var stale = new List<string>();
		foreach (var file in EnumerateImportFiles(context, scenePath))
		{
			if (file.EndsWith(MetaExtension, StringComparison.OrdinalIgnoreCase) &&
			    File.Exists(file[..^MetaExtension.Length]) == false)
			{
				stale.Add(file[..^MetaExtension.Length]);
			}
		}

		var projectRoot = _projectService.ProjectRootPath!;
		foreach (var source in stale)
		{
			_projectService.DeleteAssetSource(Path.GetRelativePath(projectRoot, source).Replace('\\', '/'));
		}

		if (stale.Count > 0)
		{
			context.Warnings.Add($"Deleted {stale.Count} assets an earlier import wrote that this one no longer does.");
		}
	}

	/// <summary>The files under the target folder and the scene's own: its file and its cells beside it and in <c>cells/</c>.</summary>
	private IEnumerable<string> EnumerateImportFiles(ImportContext context, string scenePath)
	{
		var files = new SortedSet<string>(StringComparer.Ordinal);
		var targetFolder = _projectService.GetAbsolutePath(context.TargetFolder);
		if (Directory.Exists(targetFolder))
		{
			files.UnionWith(Directory.EnumerateFiles(targetFolder, "*", SearchOption.AllDirectories));
		}

		var absoluteScene = _projectService.GetAbsolutePath(scenePath);
		var sceneFolder = Path.GetDirectoryName(absoluteScene)!;
		if (Directory.Exists(sceneFolder))
		{
			files.UnionWith(Directory.EnumerateFiles(sceneFolder, $"*{Cell.FileExtension}*", SearchOption.TopDirectoryOnly));
			var spatialCellFolder = Path.Combine(sceneFolder, SpatialCellFolderName);
			if (Directory.Exists(spatialCellFolder))
			{
				files.UnionWith(Directory.EnumerateFiles(spatialCellFolder, $"*{Cell.FileExtension}*", SearchOption.TopDirectoryOnly));
			}
		}

		files.Add(absoluteScene);
		files.Add(AssetFileExtensions.GetMetaPath(absoluteScene));

		return files.Where(File.Exists).ToList();
	}

	private static Guid RequireCreated(EditorAssetCreationResult result, string what)
	{
		if (result.Success == false || result.AssetId is not { } id)
		{
			throw new InvalidOperationException($"Could not create {what}: {result.ErrorMessage}");
		}

		return id;
	}

	private static string SanitizeFileName(string name)
	{
		var invalid = Path.GetInvalidFileNameChars();
		var cleaned = new string(name.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim();

		return cleaned.Length == 0 ? "Imported" : cleaned;
	}

	private sealed class ImportContext
	{
		public ImportContext(UnitySceneImportRequest request, UnitySceneExport export, string targetFolder)
		{
			Request = request;
			Export = export;
			TargetFolder = targetFolder;
			Session = UnityPrefabImporter.CreateSession(
				export,
				request.UnityProjectPath,
				targetFolder,
				Warnings,
				request.ComponentConverters,
				request.LocalLightIntensityScale,
				request.LightIntensityScale);
		}

		public UnitySceneImportRequest Request { get; }
		public UnitySceneExport Export { get; }
		public string TargetFolder { get; }
		public UnityImportSession Session { get; }
		public int SceneObjectsImported { get; set; }
		public int InactiveObjects { get; set; }
		public int RemovedPrefabObjects { get; set; }
		public int DisabledRenderers { get; set; }
		public Dictionary<Guid, AssetRef<FoliageType>> FoliageTypesByPrefab { get; } = new();
		public Dictionary<Guid, AssetRef<FoliageType>> DetailTypesByPrefab { get; } = new();
		public List<UnityDetailPrototypeReport> DetailFits { get; } = [];
		public List<string> SkippedDetailPrototypes { get; } = [];
		public Dictionary<string, int> UnresolvedTreePrefabs { get; } = new(StringComparer.Ordinal);
		public List<string> CreatedFoliageTypes { get; } = [];
		public IReadOnlyDictionary<string, UnityConvertedPrefab> ConvertedPrefabs { get; set; } = new Dictionary<string, UnityConvertedPrefab>();
		public Dictionary<string, int> SkippedPrefabInstances { get; } = new(StringComparer.Ordinal);
		public Dictionary<string, int> InstanceOverrides { get; } = new(StringComparer.Ordinal);
		public int PrefabInstancesPlaced { get; set; }
		public List<string> Warnings { get; } = [];
		public int LayerCount { get; set; }
		public List<UnityTerrainImportSummary> Terrains { get; } = [];

		/// <summary>Terrain layers converted so far, by Unity layer asset, so a layer shared by terrains writes its textures once.</summary>
		public Dictionary<string, TerrainLayerDefinition> ConvertedLayers { get; } = new(StringComparer.Ordinal);
		public int TreesImported { get; set; }
		public int RiversImported { get; set; }
		public int LakesImported { get; set; }
		public UnityCrestWaterImportSummary CrestWater { get; set; } = UnityCrestWaterImportSummary.Empty;
		public float DiscardedLayerWeight { get; set; }

		/// <summary>The Unity export id of each entity made from a Unity object, which its id derives from.</summary>
		public Dictionary<Entity, string> NodeKeys { get; } = new();

		/// <summary>The group entity of each of the export's additional scenes, in the order they were met.</summary>
		public List<AdditionalSceneGroup> AdditionalScenes { get; } = [];

		/// <summary>The root entities of the placed prefab instances, for counting them per additional scene.</summary>
		public HashSet<Entity> InstanceRootEntities { get; } = [];

		/// <summary>The entities made from scene objects, for counting them per additional scene.</summary>
		public HashSet<Entity> SceneObjectEntities { get; } = [];
	}

	private sealed class AdditionalSceneGroup
	{
		public AdditionalSceneGroup(string scenePath, Entity entity)
		{
			ScenePath = scenePath;
			Entity = entity;
			Report = new UnityAdditionalSceneReport(scenePath, null, 0, 0, 0, 0);
		}

		public string ScenePath { get; }
		public Entity Entity { get; }
		public UnityAdditionalSceneReport Report { get; set; }
	}
}
