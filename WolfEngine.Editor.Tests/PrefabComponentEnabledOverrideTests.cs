using System.Text.Json;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// A prefab instance switching a component on or off is an override of its own, apart from the component's data, so
/// the instance follows later edits to the prefab's data and the prefab's enabled setting where it does not override.
/// </summary>
[TestFixture]
public sealed class PrefabComponentEnabledOverrideTests
{
	private const string RendererTypeId = "test:renderer";
	private const string LightTypeId = "test:light";

	[Test]
	public void ComputePrefabOverrides_RecordsAnEnabledChangeApartFromTheData()
	{
		var source = CreateEntity(Component(RendererTypeId, 1, enabled: true), Component(LightTypeId, 5, enabled: true));
		var instance = CreateEntity(Component(RendererTypeId, 1, enabled: false), Component(LightTypeId, 6, enabled: true));

		var overrides = EditorPrefabUtility.ComputePrefabOverrides(instance, source);

		Assert.Multiple(() =>
		{
			Assert.That(overrides.EnabledComponentTypeIds, Is.EqualTo(new[] { RendererTypeId }));
			Assert.That(overrides.ComponentTypeIds, Is.EqualTo(new[] { LightTypeId }));
		});
	}

	[Test]
	public void ComputePrefabOverrides_WithoutEnabledChanges_WritesNoEnabledList()
	{
		var source = CreateEntity(Component(RendererTypeId, 1, enabled: false));
		var instance = CreateEntity(Component(RendererTypeId, 1, enabled: false));

		var overrides = EditorPrefabUtility.ComputePrefabOverrides(instance, source);
		var json = JsonSerializer.Serialize(overrides, AssetJson.SerializerOptions);

		Assert.That(overrides.EnabledComponentTypeIds, Is.Null);
		Assert.That(json, Does.Not.Contain("EnabledComponentTypeIds"));
	}

	[Test]
	public void MergePrefabSourceEntity_TakesTheOverriddenEnabledStateWithThePrefabsData()
	{
		var source = CreateEntity(Component(RendererTypeId, 2, enabled: true), Component(LightTypeId, 5, enabled: false));
		var instance = CreateEntity(Component(RendererTypeId, 1, enabled: false), Component(LightTypeId, 5, enabled: true));
		instance.PrefabOverrides = new SavedPrefabOverrides
		{
			EnabledComponentTypeIds = [RendererTypeId]
		};

		var merged = EditorPrefabUtility.MergePrefabSourceEntity(instance, source);

		var renderer = merged.Components.Single(component => component.TypeId == RendererTypeId);
		var light = merged.Components.Single(component => component.TypeId == LightTypeId);
		Assert.Multiple(() =>
		{
			// The renderer's switch is overridden; its data still follows the prefab.
			Assert.That(renderer.Enabled, Is.False);
			Assert.That(renderer.Data.GetProperty("Value").GetInt32(), Is.EqualTo(2));

			// The light is not overridden, so the prefab's setting wins over the stale instance copy.
			Assert.That(light.Enabled, Is.False);
		});
	}

	[Test]
	public void SavedEntity_RoundTripsComponentEnabledAndItsOverride()
	{
		var entity = CreateEntity(Component(RendererTypeId, 1, enabled: false), Component(LightTypeId, 2, enabled: true));
		entity.PrefabOverrides = new SavedPrefabOverrides
		{
			EnabledComponentTypeIds = [RendererTypeId]
		};

		var json = JsonSerializer.Serialize(entity, AssetJson.SerializerOptions);
		var read = JsonSerializer.Deserialize<SavedEntity>(json, AssetJson.SerializerOptions)!;

		Assert.Multiple(() =>
		{
			Assert.That(read.Components[0].Enabled, Is.False);
			Assert.That(read.Components[1].Enabled, Is.True);
			Assert.That(read.PrefabOverrides.HasComponentEnabledOverride(RendererTypeId), Is.True);
			Assert.That(read.PrefabOverrides.HasComponentEnabledOverride(LightTypeId), Is.False);

			// Only the disabled component carries the member, so files of enabled components are unchanged.
			var compact = JsonSerializer.Serialize(entity.Components, AssetJson.SerializerOptions).Replace(" ", string.Empty);
			Assert.That(compact.Split("\"Enabled\":false").Length - 1, Is.EqualTo(1));
		});
	}

	private static SavedEntity CreateEntity(params SavedComponent[] components)
	{
		return new SavedEntity
		{
			EntityId = Guid.NewGuid(),
			Components = components.ToList()
		};
	}

	private static SavedComponent Component(string typeId, int value, bool enabled)
	{
		return new SavedComponent
		{
			Type = typeId,
			TypeId = typeId,
			Enabled = enabled,
			Data = JsonSerializer.SerializeToElement(new { Value = value })
		};
	}
}
