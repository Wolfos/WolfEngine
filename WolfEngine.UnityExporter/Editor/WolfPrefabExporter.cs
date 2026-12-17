using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace WolfEngine.UnityExporter
{
	/// <summary>
	/// Exports prefabs that no exported scene places, such as the ones a game's data spawns, with their meshes and
	/// materials.
	/// </summary>
	/// <remarks>
	/// The folder has the layout <see cref="WolfSceneExporter"/> writes, with a <c>scene.json</c> that holds only prefabs,
	/// meshes, materials and the physics layers. The editor's <c>UnityPrefabImporter</c> imports it.
	/// </remarks>
	public static class WolfPrefabExporter
	{
		/// <summary>Exports the prefabs at <paramref name="prefabPaths"/> to <paramref name="outputFolder"/>.</summary>
		/// <returns>A summary of what was exported, followed by every warning.</returns>
		public static string Export(IReadOnlyList<string> prefabPaths, string outputFolder)
		{
			if (prefabPaths == null) throw new ArgumentNullException(nameof(prefabPaths));
			if (string.IsNullOrWhiteSpace(outputFolder))
			{
				throw new ArgumentException("Choose a folder to export to.", nameof(outputFolder));
			}

			Directory.CreateDirectory(outputFolder);
			var prefabs = new PrefabAssetExporter();
			var json = new ExportJsonWriter();
			json.BeginObject();
			json.Write("formatVersion", WolfSceneExporter.FormatVersion);
			json.Write("unityVersion", Application.unityVersion);
			json.Write("coordinateSystem", "unity: left-handed, +Y up, +Z forward, metres");
			WolfSceneExporter.WritePhysicsLayers(json);
			prefabs.WritePrefabs(json, prefabPaths);
			prefabs.WriteMaterials(json);
			prefabs.WriteMeshes(json, outputFolder);
			var warnings = prefabs.Warnings
				.Concat(prefabs.Components.Warnings)
				.ToArray();
			json.WriteStrings("warnings", warnings);
			json.EndObject();
			json.Save(Path.Combine(outputFolder, "scene.json"));

			var summary = $"{prefabPaths.Distinct().Count()} prefabs, {prefabs.MeshCount} meshes, {prefabs.MaterialCount} materials, " +
			              $"{prefabs.Components.GameComponentCount} game components, {warnings.Length} warnings, written to {outputFolder}";

			return string.Join("\n", new[] { summary }.Concat(warnings));
		}
	}
}
