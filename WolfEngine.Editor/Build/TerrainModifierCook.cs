using System.Numerics;
using System.Text.Json;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.UI;
using WolfEngine.Serialization;

namespace WolfEngine.Editor.Build;

internal sealed class TerrainModifierCook(TerrainModifiers modifiersService)
{
	private readonly Dictionary<Guid, (TerrainComponent Component, List<TerrainPath> Paths)> _targets = [];

	private static bool IsComponent<T>(ComponentDocument documentComponent) =>
		documentComponent.Type.Split(',')[0] == typeof(T).FullName;

	internal static T Strip<T>(T document)
	{
		var entities = document switch
		{
			SceneCellDocument cell => cell.Entities,
			PrefabDocument prefab => prefab.Entities,
			_ => throw new ArgumentException(nameof(document))
		};

		foreach (var entity in entities)
		{
			entity.Components.RemoveAll(component =>
				IsComponent<TerrainModifier>(component) || IsComponent<SplineFoliage>(component));
		}

		return document;
	}

	internal void AddScene(IEnumerable<EntityDocument> documents)
	{
		var entities = documents.ToDictionary(candidate => candidate.EntityId);
		var modifiers = entities.Values
			.Where(entity => entity.Enabled && entity.Components.Any(IsComponent<TerrainModifier>))
			.ToArray();

		foreach (var owner in entities.Values.Where(candidate => candidate.Components.Any(IsComponent<TerrainComponent>)))
		{
			var component = Read<TerrainComponent>(owner);
			var assetId = component.TerrainAsset.NodeId;

			if (assetId == Guid.Empty)
			{
				continue;
			}

			var paths = new List<TerrainPath>();

			foreach (var entity in modifiers)
			{
				var modifier = Read<TerrainModifier>(entity);

				if (modifier.Terrain.NodeId != assetId)
				{
					continue;
				}

				var shape = Read<Spline>(entity);

				if (shape.Points is not { Length: >= 2 })
				{
					continue;
				}

				if (Matrix4x4.Invert(WorldMatrix(owner, entities), out var worldToTerrain) == false)
				{
					throw new InvalidDataException("Invalid terrain transform.");
				}

				var splineToTerrain = WorldMatrix(entity, entities) * worldToTerrain;
				var row = Read<SplineFoliage>(entity);
				paths.Add(new TerrainPath(entity.EntityId, modifier, row, shape, splineToTerrain));
			}

			if (_targets.TryGetValue(assetId, out var previous) && (paths.Count > 0 || previous.Paths.Count > 0))
			{
				throw new InvalidDataException($"Terrain {assetId} has multiple owners. Give modified terrain a unique asset or bake its paths.");
			}

			_targets[assetId] = (component, paths);
		}
	}

	internal TerrainAsset Evaluate(Guid assetId, TerrainAsset source) =>
		_targets.TryGetValue(assetId, out var target) && target.Paths.Count > 0
			? modifiersService.Evaluate(source, target.Component, target.Paths)
			: source;

	private static T Read<T>(EntityDocument entity)
		where T : struct
	{
		var component = entity.Components.FirstOrDefault(item => item.Enabled && IsComponent<T>(item));

		return component?.Data.Deserialize<T>(AssetJson.SerializerOptions) ?? default;
	}

	private static Matrix4x4 WorldMatrix(EntityDocument entity, Dictionary<Guid, EntityDocument> entities)
	{
		var value = entity.LocalTransform ?? Matrix4x4.Identity;
		int remaining = entities.Count;
		while (entity.ParentEntityId is Guid parent && entities.TryGetValue(parent, out var ancestor))
		{
			if (--remaining <= 0)
			{
				throw new InvalidDataException("Cyclic terrain path hierarchy.");
			}

			entity = ancestor;
			value *= entity.LocalTransform ?? Matrix4x4.Identity;
		}

		return value;
	}
}
