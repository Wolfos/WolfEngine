using System.Numerics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UnityImport;
using WolfEngine.Importing;
using WolfEngine.Mathematics;
using WolfEngine.Physics;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// The built-in mappings of Unity colliders, lights and fog, and a scene import through the converter hook: a synthetic
/// export of format 2 with a prefab placed twice, once with overrides, and loose objects referring to each other. The
/// scene is saved and loaded again, so what is checked is what a project keeps.
/// </summary>
[TestFixture]
public sealed class UnityComponentImportTests
{
	[Test]
	public void BoxCollider_KeepsUnitysCentreWithHalfItsSize()
	{
		var plan = UnityPhysicsConversion.Describe(Box(center: [0.0f, 1.0f, 0.0f], size: [1.0f, 2.0f, -0.2f]), null)!;

		var box = plan.CreateBox();

		Assert.Multiple(() =>
		{
			Assert.That(plan.Shape, Is.EqualTo(UnityColliderShape.Box));
			Assert.That(box.HalfExtents, Is.EqualTo(new Vector3(0.5f, 1.0f, 0.1f)));
			Assert.That(box.Center, Is.EqualTo(new Vector3(0.0f, 1.0f, 0.0f)));
		});
	}

	[Test]
	public void Capsule_AlongZ_StandsOnAnEntityTurnedOntoZWithTheCylindersHalfHeight()
	{
		var collider = new UnityColliderExport
		{
			Type = "Capsule",
			Center = [0.0f, 0.5f, 0.0f],
			Radius = 0.25f,
			Height = 1.0f,
			Direction = 2
		};

		var plan = UnityPhysicsConversion.Describe(collider, null)!;
		var axis = Vector3.Transform(Vector3.UnitY, plan.Rotation);

		Assert.Multiple(() =>
		{
			Assert.That(plan.NeedsOwnPose, Is.True);
			Assert.That(plan.HalfHeight, Is.EqualTo(0.25f));
			Assert.That(plan.CreateCapsule().Center, Is.EqualTo(Vector3.Zero));
			Assert.That(Vector3.Distance(axis, Vector3.UnitZ), Is.LessThan(0.0001f));
		});
	}

	[Test]
	public void MeshCollider_IsAMeshWhenStaticAndTheBoxOfItsBoundsOnAMovingBody()
	{
		var collider = new UnityColliderExport
		{
			Type = "Mesh",
			Mesh = "Rock_1234abcd_5",
			Convex = true,
			MeshBounds = new UnityBoundsExport
			{
				Center = [0.0f, 1.0f, 0.0f],
				Size = [2.0f, 2.0f, 4.0f]
			}
		};

		var still = UnityPhysicsConversion.Describe(collider, null)!;
		var moving = UnityPhysicsConversion.Describe(collider, new UnityRigidbodyExport())!;

		Assert.Multiple(() =>
		{
			Assert.That(still.Shape, Is.EqualTo(UnityColliderShape.Mesh));
			Assert.That(still.MeshKey, Is.EqualTo("Rock_1234abcd_5"));
			Assert.That(moving.Shape, Is.EqualTo(UnityColliderShape.Box));
			Assert.That(moving.HalfExtents, Is.EqualTo(new Vector3(1.0f, 1.0f, 2.0f)));
			Assert.That(moving.Approximations, Is.Not.Empty);
		});
	}

	[Test]
	public void Trigger_WithoutARigidbody_IsAKinematicSensor_AndASolidColliderHasNoBody()
	{
		var trigger = UnityPhysicsConversion.Describe(Box(isTrigger: true), null)!;
		var solid = UnityPhysicsConversion.Describe(Box(), null)!;
		var dynamicBody = new UnityRigidbodyExport
		{
			Mass = 3.0f,
			UseGravity = false
		};

		var sensor = UnityPhysicsConversion.DescribeBody(null, trigger);
		var body = UnityPhysicsConversion.DescribeBody(dynamicBody, solid);

		Assert.Multiple(() =>
		{
			Assert.That(sensor, Is.Not.Null);
			Assert.That(sensor!.Value.IsSensor, Is.True);
			Assert.That(sensor.Value.BodyType, Is.EqualTo(RigidbodyBodyType.Kinematic));
			Assert.That(UnityPhysicsConversion.DescribeBody(null, solid), Is.Null);
			Assert.That(body!.Value.BodyType, Is.EqualTo(RigidbodyBodyType.Dynamic));
			Assert.That(body.Value.Mass, Is.EqualTo(3.0f));
			Assert.That(body.Value.GravityFactor, Is.Zero);
		});
	}

	[Test]
	public void CollisionFilter_TakesUnitysLayerAndItsRowOfTheCollisionMatrix()
	{
		var physics = new UnityPhysicsLayersExport
		{
			LayerCollisionMasks = Enumerable.Repeat(-1, 32).ToList()
		};
		physics.LayerCollisionMasks[8] = 0b1_0000_0001;

		var filter = UnityPhysicsConversion.DescribeFilter(8, physics);

		Assert.Multiple(() =>
		{
			Assert.That(filter!.Value.Layer, Is.EqualTo(8u));
			Assert.That(filter.Value.CollidesWith, Is.EqualTo(0b1_0000_0001u));
			Assert.That(UnityPhysicsConversion.DescribeFilter(0, physics), Is.Null);
		});
	}

	[Test]
	public void PointLight_MatchesUnitysIlluminanceAtAQuarterOfItsRange()
	{
		var light = new UnityLocalLightExport
		{
			Type = "Point",
			Intensity = 45.0f,
			Range = 12.0f,
			Color = [1.0f, 0.5f, 0.0f, 1.0f]
		};

		var plan = UnityLightConversion.Describe(light, 1.0f, out _)!;
		var referenceDistance = 3.0f;
		var unityIlluminance = 45.0f / (referenceDistance * referenceDistance);
		var wolfIlluminance = plan.Light.Intensity * MathF.Pow(1.0f - (referenceDistance / 12.0f), 2.0f);

		Assert.Multiple(() =>
		{
			Assert.That(plan.Light.Type, Is.EqualTo(LightType.Point));
			Assert.That(plan.Light.Range, Is.EqualTo(12.0f));
			Assert.That(wolfIlluminance, Is.EqualTo(unityIlluminance).Within(0.001f));

			// Colours are sRGB in Unity and linear here.
			Assert.That(plan.Light.Color.G, Is.EqualTo(0.214f).Within(0.001f));
			Assert.That(plan.Approximations, Is.Empty);
		});
	}

	[Test]
	public void DaylightScale_PutsAnHdrpSunOnWolfEnginesScaleAndKeepsTheImage()
	{
		const float sunLux = 106001.48f;
		const float unityEv100 = 13.2f;

		var scale = UnityLightConversion.GetIntensityScale(UnityLightConversion.DaylightEv100);
		var sun = sunLux * scale;
		var wolfEv100 = unityEv100 - UnityLightConversion.DaylightEv100;

		Assert.Multiple(() =>
		{
			Assert.That(scale, Is.EqualTo(UnityLightConversion.DaylightIntensityScale));
			Assert.That(sun, Is.InRange(1.0f, 4.0f));
			Assert.That(UnityLightConversion.GetIntensityScale(0.0f), Is.EqualTo(1.0f));

			// Lights a number of stops down, shown at an EV100 as many stops down, look the same.
			Assert.That(
				sun * ExposureMath.Ev100ToExposure(wolfEv100),
				Is.EqualTo(sunLux * ExposureMath.Ev100ToExposure(unityEv100)).Within(0.001f));
		});
	}

	[Test]
	public void SpotAndAreaLights_BecomePointLightsEmittingTheSameFlux()
	{
		var spot = new UnityLocalLightExport
		{
			Type = "Spot",
			Intensity = 100.0f,
			SpotAngle = 120.0f,
			Range = 10.0f
		};
		var area = new UnityLocalLightExport
		{
			Type = "Rectangle",
			IntensityUnit = "Nits",
			Intensity = 8.0f,
			AreaSize = [2.0f, 0.5f],
			Range = 10.0f
		};

		var spotPlan = UnityLightConversion.Describe(spot, 1.0f, out _)!;
		var areaPlan = UnityLightConversion.Describe(area, 1.0f, out _)!;
		var sun = UnityLightConversion.Describe(new UnityLocalLightExport { Type = "Directional" }, 1.0f, out var skipReason);

		Assert.Multiple(() =>
		{
			// A 120° cone covers a quarter of the sphere.
			Assert.That(spotPlan.LuminousIntensity, Is.EqualTo(25.0f).Within(0.001f));

			// Flux π·L·A spread over 4π steradians.
			Assert.That(areaPlan.LuminousIntensity, Is.EqualTo(2.0f).Within(0.001f));
			Assert.That(spotPlan.Approximations, Is.Not.Empty);
			Assert.That(areaPlan.Approximations, Is.Not.Empty);
			Assert.That(sun, Is.Null);
			Assert.That(skipReason, Is.Not.Null);
		});
	}

	[Test]
	public void DirectionalLight_TakesTheDirectionalScaleAndKeepsItsColour()
	{
		var sun = new UnityLocalLightExport
		{
			Type = "Directional",
			Intensity = 106001.48f,
			IntensityUnit = "Lux",
			Color = [0.5f, 1.0f, 1.0f, 1.0f]
		};

		var light = UnityLightConversion.DescribeDirectional(sun, UnityLightConversion.DaylightIntensityScale);

		Assert.Multiple(() =>
		{
			Assert.That(light.Type, Is.EqualTo(LightType.Directional));
			Assert.That(light.Intensity, Is.EqualTo(106001.48f / 32768.0f).Within(0.0001f));
			Assert.That(light.Color.R, Is.EqualTo(0.5f));
			Assert.That(light.HorizonFade, Is.True);
		});
	}

	[Test]
	public void DisabledLight_KeepsItsIntensity()
	{
		// The import adds the light as a disabled component, so switching it on lights it as Unity would.
		var enabled = new UnityLocalLightExport
		{
			Type = "Point",
			Intensity = 45.0f
		};
		var disabled = new UnityLocalLightExport
		{
			Type = "Point",
			Intensity = 45.0f,
			Enabled = false
		};

		Assert.That(
			UnityLightConversion.Describe(disabled, 1.0f, out _)!.Light.Intensity,
			Is.EqualTo(UnityLightConversion.Describe(enabled, 1.0f, out _)!.Light.Intensity));
	}

	[Test]
	public void FogVolume_HasOneOverTheMeanFreePathAsExtinctionAndFadesByTheMeanFace()
	{
		var fog = new UnityFogVolumeExport
		{
			Size = [10.0f, 4.0f, 10.0f],
			Albedo = [0.5f, 0.6f, 0.7f, 1.0f],
			MeanFreePath = 20.0f,
			PositiveFade = [0.1f, 0.25f, 0.1f],
			NegativeFade = [0.1f, 0.25f, 0.1f],
			HasMask = true
		};
		var approximations = new List<string>();

		var volume = UnityFogConversion.Convert(fog, approximations)!.Value;

		Assert.Multiple(() =>
		{
			Assert.That(volume.Size, Is.EqualTo(new Vector3(10.0f, 4.0f, 10.0f)));
			Assert.That(volume.Extinction, Is.EqualTo(0.05f).Within(0.0001f));
			Assert.That(volume.Albedo, Is.EqualTo(new Vector3(0.5f, 0.6f, 0.7f)));
			Assert.That(volume.BlendDistance, Is.EqualTo(1.0f).Within(0.0001f));
			Assert.That(approximations, Has.Count.EqualTo(1));
		});
	}

	[Test]
	public void FogVolume_ThatMultipliesTheFogIsLeftOutWithItsFactor()
	{
		// BCAB's valley volumes: a mean free path of 5 m blended by multiplying thins the fog to a fifth, rather than
		// filling the box with 0.2/m of fog.
		var fog = new UnityFogVolumeExport
		{
			Size = [6000.0f, 300.0f, 4000.0f],
			MeanFreePath = 5.0f,
			BlendingMode = "Multiply"
		};
		var approximations = new List<string>();

		var volume = UnityFogConversion.Convert(fog, approximations);

		Assert.Multiple(() =>
		{
			Assert.That(volume, Is.Null);
			Assert.That(UnityFogConversion.ScalesExistingFog(fog), Is.True);
			Assert.That(UnityFogConversion.GetDensityFactor(fog), Is.EqualTo(0.2f).Within(0.0001f));
			Assert.That(approximations, Has.Count.EqualTo(1));
			Assert.That(approximations[0], Does.Contain("0.2"));
		});
	}

	[Test]
	public void Import_AgainWithReplace_RewritesTheSameFiles()
	{
		using var environment = new ImportEnvironment();
		environment.WriteTerrainFixture();
		environment.Import(null, replace: true);
		var first = environment.ReadImportedFiles();

		environment.Import(null, replace: true);
		var second = environment.ReadImportedFiles();

		Assert.Multiple(() =>
		{
			Assert.That(second.Keys, Is.EquivalentTo(first.Keys));
			foreach (var (path, content) in first)
			{
				Assert.That(second[path], Is.EqualTo(content), path);
			}
		});
	}

	[Test]
	public void Import_WithReplace_DeletesAssetsTheExportNoLongerHas()
	{
		using var environment = new ImportEnvironment();
		environment.Import(null, replace: true);
		var kept = environment.GetAbsolutePath("Assets/Imported/Prefabs/Door.prefab.json");
		var stale = environment.GetAbsolutePath("Assets/Imported/Prefabs/Removed.prefab.json");
		File.Copy(kept, stale);
		var meta = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(kept + ".meta"))!.AsObject();
		meta["SourceId"] = Guid.NewGuid().ToString();
		meta["SubAssets"]![0]!["NodeId"] = Guid.NewGuid().ToString();
		File.WriteAllText(stale + ".meta", meta.ToJsonString());

		var report = environment.Import(null, replace: true);

		Assert.Multiple(() =>
		{
			Assert.That(File.Exists(stale), Is.False);
			Assert.That(File.Exists(stale + ".meta"), Is.False);
			Assert.That(File.Exists(kept), Is.True);
			Assert.That(report.Warnings, Has.Some.Contains("no longer"));
		});
	}

	[Test]
	public void Import_WithoutReplace_RefusesAnExistingScene()
	{
		using var environment = new ImportEnvironment();
		environment.Import(null);

		Assert.Throws<InvalidOperationException>(() => environment.Import(null));
	}

	[Test]
	public void Import_IntoTwoProjects_GivesEntitiesAndPrefabsTheSameIds()
	{
		using var first = new ImportEnvironment();
		using var second = new ImportEnvironment();

		var firstScene = first.Load(first.Import(null).SceneId);
		var secondScene = second.Load(second.Import(null).SceneId);

		Assert.Multiple(() =>
		{
			Assert.That(secondScene.EntityIds.Values, Is.EquivalentTo(firstScene.EntityIds.Values));
			Assert.That(
				File.ReadAllText(second.GetAbsolutePath("Assets/Imported/Prefabs/Door.prefab.json.meta")),
				Is.EqualTo(File.ReadAllText(first.GetAbsolutePath("Assets/Imported/Prefabs/Door.prefab.json.meta"))));
		});
	}

	[Test]
	public void References_ReadSceneObjectsAndAssetsApart()
	{
		using var document = JsonDocument.Parse("""
			{
				"scene": { "sceneObject": "s4", "type": "UnityEngine.BoxCollider", "componentIndex": 1 },
				"asset": { "assetPath": "Assets/Game Data/Sword.asset", "key": "Sword_0a1b2c3d_11400000", "type": "Items.ItemData" },
				"none": { "assetPath": null, "key": null, "type": null }
			}
			""");
		var root = document.RootElement;

		Assert.Multiple(() =>
		{
			Assert.That(UnitySceneObjectReference.TryRead(root.GetProperty("scene"), out var scene), Is.True);
			Assert.That(scene, Is.EqualTo(new UnitySceneObjectReference("s4", "UnityEngine.BoxCollider", 1)));
			Assert.That(UnityAssetReference.TryRead(root.GetProperty("scene"), out _), Is.False);
			Assert.That(UnityAssetReference.TryRead(root.GetProperty("asset"), out var asset), Is.True);
			Assert.That(asset!.Key, Is.EqualTo("Sword_0a1b2c3d_11400000"));
			Assert.That(UnityAssetReference.TryRead(root.GetProperty("none"), out _), Is.False);
		});
	}

	[Test]
	public void Import_RunsConvertersOnThePrefabAndOnOverriddenInstancesWithReferencesResolved()
	{
		using var environment = new ImportEnvironment();
		var calls = new List<(string Type, UnityComponentSite Site)>();
		var converters = new UnityComponentConverters()
			.Register("Game.Door", context =>
			{
				calls.Add((context.TypeName, context.Site));
				context.TryGetField("id", out var id);
				context.TryGetField("hinge", out var hinge);
				context.TryGetField("trigger", out var trigger);
				context.TryGetField("lever", out var lever);
				context.Set(new TestDoor
				{
					Id = id.GetString() ?? string.Empty,
					Hinge = context.ResolveEntity(hinge),
					Trigger = context.ResolveEntity(trigger),
					Lever = lever.ValueKind == JsonValueKind.Object ? context.ResolveEntity(lever) : default
				});
			})
			.Register("Game.Lever", context =>
			{
				calls.Add((context.TypeName, context.Site));
				context.TryGetField("door", out var door);
				context.Set(new TestLever
				{
					Door = context.ResolveEntity(door)
				});
			});

		var report = environment.Import(converters);
		var scene = environment.Load(report.SceneId);
		var world = scene.World;
		var doorA = Find(scene, "Door A");
		var doorB = Find(scene, "Door B");
		var lever = Find(scene, "Lever");
		var hingeA = ChildNamed(world, doorA, "Hinge");
		var hingeB = ChildNamed(world, doorB, "Hinge");

		Assert.Multiple(() =>
		{
			// Once on the prefab, once on the instance that overrides the door, and once on the loose lever.
			Assert.That(calls, Is.EquivalentTo(new[]
			{
				("Game.Door", UnityComponentSite.PrefabAsset),
				("Game.Door", UnityComponentSite.PrefabInstance),
				("Game.Lever", UnityComponentSite.SceneObject)
			}));

			var a = world.GetComponent<TestDoor>(doorA);
			Assert.That(a.Id, Is.EqualTo("door-a"));
			Assert.That(a.Hinge, Is.EqualTo(hingeA));
			Assert.That(a.Trigger, Is.EqualTo(ChildNamed(world, hingeA, "Hinge Box Collider 2")));
			Assert.That(a.Lever, Is.EqualTo(lever));

			// Not overridden: the prefab's values, with its references to its own entities pointing into this instance.
			var b = world.GetComponent<TestDoor>(doorB);
			Assert.That(b.Id, Is.EqualTo("prefab-id"));
			Assert.That(b.Hinge, Is.EqualTo(hingeB));

			Assert.That(world.GetComponent<TestLever>(lever).Door, Is.EqualTo(doorA));
		});
	}

	[Test]
	public void Import_KeepsDisabledRenderersAndCollidersAsDisabledComponents()
	{
		using var environment = new ImportEnvironment();
		environment.WriteDisabledComponentFixture();

		// Mesh renderers resolve their assets when read; nothing here needs them loaded.
		AssetDatabase.SetInstanceRegistry(Substitute.For<IAssetInstanceRegistry>());
		UnitySceneImportReport report;
		EditorScene scene;
		try
		{
			report = environment.Import(null);

			// Loaded from the saved scene, so the instance's override goes through the prefab override path.
			scene = environment.Load(report.SceneId);
		}
		finally
		{
			AssetDatabase.ClearInstanceRegistry();
		}

		var world = scene.World;
		var wallA = Find(scene, "Wall A");
		var wallB = Find(scene, "Wall B");
		var originalA = ChildNamed(world, wallA, "Original");
		var beamA = ChildNamed(world, wallA, "Beam");
		var beamB = ChildNamed(world, wallB, "Beam");
		var combined = ChildNamed(world, wallA, "Combined");

		Assert.Multiple(() =>
		{
			// Disabled on the prefab: the renderer is there, switched off, on an enabled entity.
			Assert.That(world.HasComponent<MeshRenderer>(originalA), Is.True);
			Assert.That(world.IsEnabled(originalA), Is.True);
			Assert.That(world.IsEnabled<MeshRenderer>(originalA), Is.False);

			// Disabled by Wall A's override only, the way a mesh combiner leaves the originals of a placed prefab.
			Assert.That(world.IsEnabled<MeshRenderer>(beamA), Is.False);
			Assert.That(world.IsEnabled<MeshRenderer>(beamB), Is.True);
			Assert.That(world.IsEnabled<MeshRenderer>(combined), Is.True);

			// A disabled collider is kept, disabled; the enabled one stays enabled.
			Assert.That(world.HasComponent<BoxCollider>(beamA), Is.True);
			Assert.That(world.IsEnabled<BoxCollider>(beamA), Is.False);
			Assert.That(world.IsEnabled<SphereCollider>(originalA), Is.True);

			// Original on both walls, and Wall A's beam.
			Assert.That(report.Components.DisabledRenderers, Is.EqualTo(3));
			Assert.That(report.Components.Approximations.Keys, Has.None.Contains("disabled colliders"));
		});

		// The scene's entities are saved in its cell files, next to it.
		var sceneFolder = Path.GetDirectoryName(environment.GetAbsolutePath(report.ScenePath))!;
		var savedJson = string.Concat(Directory
			.GetFiles(sceneFolder, "*.json", SearchOption.AllDirectories)
			.Select(File.ReadAllText));
		Assert.That(savedJson, Does.Contain("\"EnabledComponentTypeIds\""));
	}

	[Test]
	public void Import_ConvertsBuiltInsAndKeepsUnitysHierarchyAndActiveState()
	{
		using var environment = new ImportEnvironment();

		var report = environment.Import(null);
		var scene = environment.Load(report.SceneId);
		var world = scene.World;
		var doorA = Find(scene, "Door A");
		var doorB = Find(scene, "Door B");
		var hingeA = ChildNamed(world, doorA, "Hinge");
		var hingeB = ChildNamed(world, doorB, "Hinge");
		var trigger = ChildNamed(world, hingeA, "Hinge Box Collider 2");
		var torch = Find(scene, "Added Torch");
		var lever = Find(scene, "Lever");
		var group = Find(scene, "Group");
		var dayNight = Find(scene, "Day Night");

		Assert.Multiple(() =>
		{
			Assert.That(world.GetComponent<BoxCollider>(hingeA).HalfExtents, Is.EqualTo(new Vector3(0.5f, 1.0f, 0.1f)));
			Assert.That(world.HasComponent<Rigidbody>(hingeA), Is.False);

			// The instance only changes its GameObject's layer, which moves all of its colliders.
			Assert.That(world.GetComponent<CollisionFilter>(hingeB).Layer, Is.EqualTo(8u));
			Assert.That(world.GetComponent<CollisionFilter>(hingeA).Layer, Is.EqualTo(6u));
			Assert.That(world.GetComponent<CollisionFilter>(trigger).Layer, Is.EqualTo(6u));
			Assert.That(world.GetComponent<Rigidbody>(trigger).IsSensor, Is.True);
			Assert.That(world.GetComponent<BoxCollider>(trigger).Center, Is.EqualTo(new Vector3(0.0f, 1.0f, 1.0f)));

			// The instance doubles the prefab's light.
			var prefabLight = world.GetComponent<Light>(hingeB);
			var instanceLight = world.GetComponent<Light>(hingeA);
			Assert.That(instanceLight.Type, Is.EqualTo(LightType.Point));
			Assert.That(instanceLight.Intensity, Is.EqualTo(prefabLight.Intensity * 2.0f).Within(0.0001f));

			// An object added under an instance hangs from the instance's entity.
			Assert.That(world.GetComponent<Parent>(torch).Value, Is.EqualTo(hingeA));
			Assert.That(world.GetComponent<Light>(torch).Type, Is.EqualTo(LightType.Point));

			// A capsule along Z sits on an entity of its own.
			Assert.That(world.HasComponent<CapsuleCollider>(lever), Is.False);
			Assert.That(world.HasComponent<CapsuleCollider>(ChildNamed(world, lever, "Lever Capsule Collider 1")), Is.True);

			// Door B hangs from the inactive Group, and the instance removed its hinge.
			Assert.That(world.GetComponent<Parent>(doorB).Value, Is.EqualTo(group));
			Assert.That(world.IsEnabled(group), Is.False);
			Assert.That(world.IsEnabled(doorB), Is.False);
			Assert.That(world.IsEnabled(hingeB), Is.False);
			Assert.That(world.IsEnabled(doorA), Is.True);
			Assert.That(world.GetComponent<LocalTransform>(doorA).LocalPosition, Is.EqualTo(new Vector3(5.0f, 0.0f, 0.0f)));

			var components = report.Components;
			// From format 2 a directional light comes on its node, so a sun stays under what turns it, and the scene's light
			// list adds no second one.
			var suns = new List<Entity>();
			foreach (var entry in world.ViewIncludingDisabled<NameComponent>())
			{
				if (entry.First.Name == "Sun")
				{
					suns.Add(entry.Entity);
				}
			}

			Assert.That(suns, Has.Count.EqualTo(1));
			Assert.That(world.GetComponent<Parent>(suns[0]).Value, Is.EqualTo(dayNight));
			Assert.That(world.GetComponent<Light>(suns[0]).Type, Is.EqualTo(LightType.Directional));
			Assert.That(world.GetComponent<Light>(suns[0]).Intensity, Is.EqualTo(1.0f).Within(0.0001f));

			Assert.That(components.SceneObjects, Is.EqualTo(5));
			Assert.That(components.RemovedPrefabObjects, Is.EqualTo(1));
			Assert.That(components.Lights, Is.EqualTo(new Dictionary<string, int> { ["Point"] = 1, ["Spot"] = 1 }));
			Assert.That(components.Colliders, Is.EqualTo(new Dictionary<string, int> { ["Box"] = 2, ["Capsule"] = 1 }));
			Assert.That(components.ConvertedGameComponents, Is.Empty);
			Assert.That(components.UnconvertedGameComponents, Is.EqualTo(new Dictionary<string, int>
			{
				["Game.Door"] = 2,
				["Game.Lever"] = 1,
				["Game.Unknown"] = 2
			}));
			Assert.That(components.Approximations.Keys, Has.Some.Contains("Spot light became a point light"));
		});
	}

	[Test]
	public void Import_JoinsTerrainsAsTilesAndPlacesTreesOnTheTileTheyStandOn()
	{
		using var environment = new ImportEnvironment();
		environment.WriteTerrainFixture();

		var report = environment.Import(null);
		var scene = environment.Load(report.SceneId);
		var world = scene.World;
		var entity = Find(scene, "Terrain");
		var component = world.GetComponent<TerrainComponent>(entity);
		var terrain = TerrainAssetSerializer.Read(environment.GetAbsolutePath("Assets/Imported/Terrain/Terrain.terrain"), "Terrain");

		Assert.Multiple(() =>
		{
			Assert.That(report.TerrainCount, Is.EqualTo(1));
			Assert.That(report.TreesImported, Is.EqualTo(2));

			// Tile (0, 0) is the Unity terrain at the origin, centred on the entity.
			Assert.That(world.GetComponent<LocalTransform>(entity).LocalPosition, Is.EqualTo(new Vector3(5.0f, 0.0f, 5.0f)));
			Assert.That(component.Foliage.IsValid, Is.False);
			Assert.That(terrain.Tiles.Select(tile => tile.Coordinate), Is.EquivalentTo(new[]
			{
				new TerrainTileCoordinate(0, 0),
				new TerrainTileCoordinate(1, 0)
			}));

			// The door prefab is the one tree type; each tree is stored on the tile it stands on.
			Assert.That(terrain.Foliage.Types, Has.Count.EqualTo(1));
			Assert.That(terrain.Foliage.TryGetTile(new TerrainTileCoordinate(0, 0), out var origin), Is.True);
			Assert.That(origin.InstanceCount, Is.EqualTo(1));
			Assert.That(terrain.Foliage.TryGetTile(new TerrainTileCoordinate(1, 0), out var east), Is.True);
			Assert.That(east.InstanceCount, Is.EqualTo(1));

			// The east tree stands half way across its tile, at half the height range, in the entity's space.
			var tree = east.Cells.Single().GetInstance(0);
			Assert.That(Vector3.Distance(tree.Position, new Vector3(10.0f, 10.0f, -2.5f)), Is.LessThan(0.001f));
		});
	}

	[Test]
	public void Import_CarriesUnityTerrainHolesOntoTheirTile()
	{
		using var environment = new ImportEnvironment();

		// Unity rows run along +Z: the first byte is the cell at the terrain's south-west corner.
		environment.WriteTerrainFixture(originHoles: [1, 0, 0, 1]);

		environment.Import(null);
		var terrain = TerrainAssetSerializer.Read(environment.GetAbsolutePath("Assets/Imported/Terrain/Terrain.terrain"), "Terrain");
		var origin = terrain.GetTile(new TerrainTileCoordinate(0, 0));

		Assert.Multiple(() =>
		{
			Assert.That(origin.IsHole(0, 0), Is.True);
			Assert.That(origin.IsHole(1, 1), Is.True);
			Assert.That(origin.IsHole(1, 0), Is.False);
			Assert.That(origin.IsHole(0, 1), Is.False);
			Assert.That(terrain.GetTile(new TerrainTileCoordinate(1, 0)).HasHoles, Is.False);
		});
	}

	[Test]
	public void ImportTerrainHoles_AddsHolesToAnImportedSceneAndKeepsEverythingElse()
	{
		using var environment = new ImportEnvironment();
		environment.WriteTerrainFixture();
		var report = environment.Import(null);
		var terrainPath = environment.GetAbsolutePath("Assets/Imported/Terrain/Terrain.terrain");
		var before = TerrainAssetSerializer.Read(terrainPath, "Terrain");
		Assert.That(before.Tiles.Any(tile => tile.HasHoles), Is.False);

		environment.WriteTerrainFixture(originHoles: [0, 1, 0, 0]);
		var holes = environment.ImportTerrainHoles(report.SceneId);
		var after = TerrainAssetSerializer.Read(terrainPath, "Terrain");

		Assert.Multiple(() =>
		{
			Assert.That(holes.Warnings, Is.Empty);
			Assert.That(holes.Terrains.Single().TilesWithHoles, Is.EqualTo(1));
			Assert.That(holes.Terrains.Single().HoleCells, Is.EqualTo(1));
			Assert.That(holes.Terrains.Single().TilesWritten, Is.EqualTo(1));
			Assert.That(after.GetTile(new TerrainTileCoordinate(0, 0)).IsHole(1, 0), Is.True);
			Assert.That(after.GetTile(new TerrainTileCoordinate(0, 0)).IsHole(0, 0), Is.False);
			Assert.That(after.Foliage.Types, Has.Count.EqualTo(before.Foliage.Types.Count));
			Assert.That(
				after.GetTile(new TerrainTileCoordinate(0, 0)).Heightmap.MipLevels[0].Data,
				Is.EqualTo(before.GetTile(new TerrainTileCoordinate(0, 0)).Heightmap.MipLevels[0].Data));
		});

		var again = environment.ImportTerrainHoles(report.SceneId);
		Assert.That(again.Terrains.Single().TilesWritten, Is.Zero, "Holes already in place leave the files alone.");
	}

	[Test]
	public void ApplyHoles_ResamplesUnityHolesOntoAFinerTile()
	{
		var terrain = new TerrainAsset("Fine", 5, 5, 4, 4);
		var tile = terrain.AddTile(TerrainTileCoordinate.Origin);

		var count = UnityTerrainConversion.ApplyHoles(tile, [0, 0, 1, 0], 2);

		Assert.Multiple(() =>
		{
			Assert.That(count, Is.EqualTo(4));
			Assert.That(tile.IsHole(0, 2) && tile.IsHole(1, 3), Is.True);
			Assert.That(tile.IsHole(2, 2) || tile.IsHole(0, 1), Is.False);
			Assert.That(UnityTerrainConversion.ApplyHoles(tile, null, 0), Is.Zero);
			Assert.That(tile.HasHoles, Is.False);
		});
	}

	[Test]
	public void Import_TurnsCrestWaterIntoAnOceanRiversAndLakes_WithStableIds()
	{
		using var environment = new ImportEnvironment();
		var chunkFile = environment.WriteCrestFixture();

		var first = environment.Import(null, replace: true, crestWaterFiles: [chunkFile]);
		var scene = environment.Load(first.SceneId);
		var world = scene.World;
		var river = Find(scene, "River");
		var lake = Find(scene, "Pond (Chunk 1, 1)");
		var ocean = Find(scene, "Sea");
		var firstIds = new[] { scene.EntityIds[river], scene.EntityIds[lake], scene.EntityIds[ocean] };
		var firstFiles = environment.ReadImportedFiles();

		Assert.Multiple(() =>
		{
			Assert.That(first.RiversImported, Is.EqualTo(1));
			Assert.That(first.LakesImported, Is.EqualTo(1));
			Assert.That(first.CrestWater!.Ocean, Is.EqualTo("Sea at 16.8 m"));
			Assert.That(first.CrestWater.Skipped, Has.Count.EqualTo(1));
			Assert.That(first.CrestWater.Skipped[0], Does.Contain("Foam trail"));

			Assert.That(world.GetComponent<WaterBody>(river).Kind, Is.EqualTo(WaterBodyKind.River));
			Assert.That(world.GetComponent<Spline>(river).Points![1], Is.EqualTo(new Vector3(0.0f, 20.0f, 50.0f)));
			Assert.That(world.GetComponent<WaterBody>(lake).Kind, Is.EqualTo(WaterBodyKind.Lake));
			Assert.That(world.GetComponent<LocalTransform>(lake).LocalPosition.Y, Is.EqualTo(19.0f));
			Assert.That(world.GetComponent<WaterBody>(ocean).Kind, Is.EqualTo(WaterBodyKind.Ocean));
			Assert.That(world.GetComponent<LocalTransform>(ocean).LocalPosition.Y, Is.EqualTo(16.8f));

			// All three are drawn with the one Water material made from Crest's ocean material, as in Crest.
			var material = world.GetComponent<WaterBody>(ocean).Material.NodeId;
			Assert.That(material, Is.Not.EqualTo(Guid.Empty));
			Assert.That(world.GetComponent<WaterBody>(river).Material.NodeId, Is.EqualTo(material));
			Assert.That(world.GetComponent<WaterBody>(lake).Material.NodeId, Is.EqualTo(material));
		});

		var second = environment.Import(null, replace: true, crestWaterFiles: [chunkFile]);
		var again = environment.Load(second.SceneId);
		var secondIds = new[] { again.EntityIds[Find(again, "River")], again.EntityIds[Find(again, "Pond (Chunk 1, 1)")], again.EntityIds[Find(again, "Sea")] };

		Assert.Multiple(() =>
		{
			Assert.That(secondIds, Is.EqualTo(firstIds));
			Assert.That(environment.ReadImportedFiles(), Is.EqualTo(firstFiles));
		});
	}

	[Test]
	public void Import_PutsEachAdditionalSceneInItsCell_WithStableIds()
	{
		using var environment = new ImportEnvironment();
		environment.WriteAdditionalSceneFixture();
		var cell = new Int2(1, 0);
		var layout = new UnitySceneCellLayout(200.0f, new Dictionary<string, Int2>
		{
			["Assets/Scenes/Chunks/Chunk 16, 15.unity"] = cell
		});

		var first = environment.Import(null, replace: true, cells: layout);
		var scene = environment.Load(first.SceneId);
		var world = scene.World;
		var group = Find(scene, "Chunk 16, 15");
		var chunkDoor = Find(scene, "Chunk Door");
		var hinge = ChildNamed(world, chunkDoor, "Hinge");
		var rock = Find(scene, "Rock");
		var stray = Find(scene, "Stray");
		var doorA = Find(scene, "Door A");
		var firstIds = new[] { scene.EntityIds[group], scene.EntityIds[chunkDoor], scene.EntityIds[hinge], scene.EntityIds[rock] };
		var firstFiles = environment.ReadImportedFiles();

		Assert.Multiple(() =>
		{
			Assert.That(first.AdditionalScenes, Has.Count.EqualTo(1));
			var report = first.AdditionalScenes![0];
			Assert.That(report.ScenePath, Is.EqualTo("Assets/Scenes/Chunks/Chunk 16, 15.unity"));
			Assert.That(report.Cell, Is.EqualTo(cell));
			Assert.That(report.PrefabInstances, Is.EqualTo(1));
			Assert.That(report.SceneObjects, Is.EqualTo(3), "Rock, its impostor child and the stray rock.");
			Assert.That(report.RootsOutsideCell, Is.EqualTo(1), "The stray rock lies east of the chunk.");

			// The chunk's roots hang from an entity named after its scene, at the origin, so they keep their world transforms.
			Assert.That(world.GetComponent<Parent>(chunkDoor).Value, Is.EqualTo(group));
			Assert.That(world.GetComponent<Parent>(rock).Value, Is.EqualTo(group));
			Assert.That(world.GetComponent<LocalTransform>(chunkDoor).LocalPosition, Is.EqualTo(new Vector3(250.0f, 0.0f, 50.0f)));

			// The chunk's content is in its cell, prefab contents included; the main scene's stays global.
			Assert.That(scene.SpatialCellSizeMeters, Is.EqualTo(200.0f));
			Assert.That(scene.SpatialCellIds.Keys, Is.EquivalentTo(new[] { cell }));
			foreach (var entity in new[] { group, chunkDoor, hinge, rock, stray })
			{
				Assert.That(scene.EntityCellKeys[entity], Is.EqualTo(SceneCellKey.Spatial(cell)));
			}

			Assert.That(scene.EntityCellKeys[doorA], Is.EqualTo(SceneCellKey.Global));
			Assert.That(File.Exists(environment.GetAbsolutePath("Assets/Imported/cells/1_0.cell.json")), Is.True);

			// A scene object's level of detail group is not exported, so its Unity impostor card is left out rather than
			// drawn white over the rock at every distance.
			Assert.That(world.HasComponent<MeshRenderer>(ChildNamed(world, rock, "Impostor")), Is.False);
			Assert.That(first.Components.Approximations.Keys, Has.Some.StartsWith("Unity impostor card on a scene object"));
		});

		var second = environment.Import(null, replace: true, cells: layout);
		var again = environment.Load(second.SceneId);
		var againHinge = ChildNamed(again.World, Find(again, "Chunk Door"), "Hinge");
		var secondIds = new[]
		{
			again.EntityIds[Find(again, "Chunk 16, 15")],
			again.EntityIds[Find(again, "Chunk Door")],
			again.EntityIds[againHinge],
			again.EntityIds[Find(again, "Rock")]
		};

		Assert.Multiple(() =>
		{
			Assert.That(secondIds, Is.EqualTo(firstIds));
			Assert.That(environment.ReadImportedFiles(), Is.EqualTo(firstFiles));
		});
	}

	[Test]
	public void Import_WithoutACellLayout_KeepsAdditionalScenesInTheGlobalCell()
	{
		using var environment = new ImportEnvironment();
		environment.WriteAdditionalSceneFixture();

		var report = environment.Import(null);
		var scene = environment.Load(report.SceneId);

		Assert.Multiple(() =>
		{
			Assert.That(report.AdditionalScenes![0].Cell, Is.Null);
			Assert.That(scene.SpatialCellIds, Is.Empty);
			Assert.That(scene.SpatialCellSizeMeters, Is.EqualTo(0.0f));
			Assert.That(scene.World.GetComponent<Parent>(Find(scene, "Chunk Door")).Value, Is.EqualTo(Find(scene, "Chunk 16, 15")));
		});
	}

	private static UnityColliderExport Box(float[]? center = null, float[]? size = null, bool isTrigger = false)
	{
		return new UnityColliderExport
		{
			Type = "Box",
			Center = center ?? [0.0f, 0.0f, 0.0f],
			Size = size ?? [1.0f, 1.0f, 1.0f],
			IsTrigger = isTrigger
		};
	}

	private static Entity Find(EditorScene scene, string name)
	{
		foreach (var entry in scene.World.ViewIncludingDisabled<NameComponent>())
		{
			if (entry.First.Name == name)
			{
				return entry.Entity;
			}
		}

		throw new AssertionException($"No entity is named '{name}'.");
	}

	private static Entity ChildNamed(World world, Entity parent, string name)
	{
		var subtree = new List<Entity>();
		CollectChildren(world, parent, subtree);
		foreach (var entity in subtree)
		{
			if (world.HasComponent<NameComponent>(entity) && world.GetComponent<NameComponent>(entity).Name == name)
			{
				return entity;
			}
		}

		throw new AssertionException($"No child of the entity is named '{name}'.");
	}

	private static void CollectChildren(World world, Entity parent, List<Entity> entities)
	{
		if (world.HasComponent<Children>(parent) == false) return;

		var child = world.GetComponent<Children>(parent).First;
		while (child.IsValid)
		{
			entities.Add(child);
			child = world.HasComponent<Sibling>(child) ? world.GetComponent<Sibling>(child).Next : default;
		}
	}

	private struct TestDoor : IEntityComponent
	{
		public string Id;
		public Entity Hinge;
		public Entity Trigger;
		public Entity Lever;
	}

	private struct TestLever : IEntityComponent
	{
		public Entity Door;
	}

	/// <summary>A project with the services the importers take, and the fixture export beside it.</summary>
	private sealed class ImportEnvironment : IDisposable
	{
		private readonly string _parent;
		private readonly EditorProjectService _projectService;
		private readonly EditorSceneFactory _sceneFactory;
		private readonly UnitySceneImporter _importer;

		public ImportEnvironment()
		{
			_parent = Path.Combine(Path.GetTempPath(), "unity-component-import-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(_parent);
			var metadataStore = new AssetMetadataStore();
			var typeResolver = new ProjectTypeCatalog(() => _projectService!);
			var pipeline = new ProjectAssetPipelineService(
				new AssetPipelineIndex(),
				metadataStore,
				Substitute.For<IImageLoader>(),
				new DataAssetStore(),
				new MaterialAssetStore(),
				new ThreeDFileImporter(Substitute.For<IImageLoader>()),
				Substitute.For<ITextureGpuCompressionService>(),
				typeResolver);
			_projectService = new EditorProjectService(pipeline, Substitute.For<IAssetInstanceRegistry>());
			if (_projectService.CreateProject(_parent, "Project", out var errorMessage) == false)
			{
				throw new AssertionException(errorMessage);
			}

			_sceneFactory = new EditorSceneFactory(_projectService, pipeline, typeResolver);
			var prefabCreator = new PrefabAssetCreator(
				_projectService,
				metadataStore,
				pipeline,
				new EditorSceneSnapshotService(typeResolver),
				typeResolver);
			var prefabImporter = new UnityPrefabImporter(_projectService, metadataStore, new MaterialAssetStore(), prefabCreator, _sceneFactory);
			_importer = new UnitySceneImporter(
				_projectService,
				metadataStore,
				pipeline,
				new TerrainAssetCreator(_projectService, metadataStore, pipeline),
				new DataAssetCreator(_projectService, new DataAssetStore(), metadataStore, pipeline),
				_sceneFactory,
				prefabImporter);
			ExportFolder = Path.Combine(_parent, "Export");
			UnityProject = Path.Combine(_parent, "UnityProject");
			Directory.CreateDirectory(ExportFolder);
			Directory.CreateDirectory(UnityProject);
			File.WriteAllText(Path.Combine(ExportFolder, UnitySceneExport.SceneFileName), SceneFixture);
		}

		public string ExportFolder { get; }
		public string UnityProject { get; }

		public UnitySceneImportReport Import(
			UnityComponentConverters? converters,
			bool replace = false,
			IReadOnlyList<string>? crestWaterFiles = null,
			UnitySceneCellLayout? cells = null)
		{
			return _importer.Import(new UnitySceneImportRequest(
				ExportFolder,
				"Assets/Imported",
				"Dungeon",
				UnityProject,
				ComponentConverters: converters,
				ScenePath: "Assets/Imported/Dungeon.scene.json",
				Replace: replace,
				AdditionalCrestWaterFiles: crestWaterFiles,
				Cells: cells));
		}

		public UnityTerrainHolesImportReport ImportTerrainHoles(Guid sceneId)
		{
			return _importer.ImportTerrainHoles(new UnityTerrainHolesImportRequest(ExportFolder, sceneId));
		}

		/// <summary>
		/// Adds a chunk scene exported with the fixture, <c>Chunk 16, 15</c> over (200, 0) to (400, 200): a door placed in
		/// it, a rock, and a stray rock east of the chunk. Their ids start with the chunk's GUID, and the door's own ids
		/// repeat Door A's, as file ids in another scene may.
		/// </summary>
		public void WriteAdditionalSceneFixture()
		{
			var scene = System.Text.Json.Nodes.JsonNode.Parse(SceneFixture)!.AsObject();
			scene["additionalScenes"] = System.Text.Json.Nodes.JsonNode.Parse("""
				[ { "path": "Assets/Scenes/Chunks/Chunk 16, 15.unity", "guid": "c4a1" } ]
				""");
			scene["prefabInstances"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""
				{
					"id": "c4a1/s1", "parent": null, "scene": "Assets/Scenes/Chunks/Chunk 16, 15.unity", "name": "Chunk Door", "prefabPath": "Assets/Door.prefab",
					"position": [250, 0, 50], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
					"nodes": [
						{
							"id": "c4a1/s1", "prefabNode": 0, "parent": -1, "name": "Chunk Door", "active": true,
							"position": [250, 0, 50], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "transformOverridden": true,
							"components": [], "colliders": []
						},
						{
							"id": "c4a1/s2", "prefabNode": 1, "parent": 0, "name": "Hinge", "active": true,
							"position": [1, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "layer": 8,
							"components": [], "colliders": []
						}
					]
				}
				"""));
			var sceneObjects = scene["sceneObjects"]!.AsArray();
			sceneObjects.Add(System.Text.Json.Nodes.JsonNode.Parse("""
				{
					"id": "c4a1/s0", "parent": null, "scene": "Assets/Scenes/Chunks/Chunk 16, 15.unity", "name": "Rock", "active": true,
					"position": [390, 3, 10], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "components": [], "colliders": []
				}
				"""));
			sceneObjects.Add(System.Text.Json.Nodes.JsonNode.Parse("""
				{
					"id": "c4a1/s3", "parent": null, "scene": "Assets/Scenes/Chunks/Chunk 16, 15.unity", "name": "Stray", "active": true,
					"position": [420, 3, 10], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "components": [], "colliders": []
				}
				"""));
			sceneObjects.Add(System.Text.Json.Nodes.JsonNode.Parse("""
				{
					"id": "c4a1/s4", "parent": "c4a1/s0", "name": "Impostor", "active": true,
					"position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "components": [], "colliders": [],
					"renderer": { "enabled": true, "mesh": "Rock_Impostor_mesh", "materials": [ "Assets/Impostors/Rock_Impostor.asset" ] }
				}
				"""));
			scene["materials"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""
				{ "key": "Assets/Impostors/Rock_Impostor.asset", "name": "Rock_Impostor", "shader": "Hidden/Amplify Impostors/Octahedron Impostor HDRP" }
				"""));
			File.WriteAllText(Path.Combine(ExportFolder, UnitySceneExport.SceneFileName), scene.ToJsonString());
		}

		/// <summary>
		/// Adds a wall prefab with a mesh renderer on each of its two children: Original's is disabled on the prefab and
		/// Beam's is enabled, with a disabled box collider. Wall A disables Beam's renderer by override and has a combined
		/// mesh added under it; Wall B places the prefab as it is.
		/// </summary>
		public void WriteDisabledComponentFixture()
		{
			Directory.CreateDirectory(Path.Combine(ExportFolder, "meshes"));
			WriteTriangleGltf(Path.Combine(ExportFolder, "meshes", "Wall.gltf"));
			var scene = System.Text.Json.Nodes.JsonNode.Parse(SceneFixture)!.AsObject();
			scene["meshes"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""
				{ "key": "Wall_mesh", "name": "Wall", "file": "meshes/Wall.gltf", "subMeshCount": 1, "vertexCount": 3 }
				"""));
			scene["prefabs"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""
				{
					"path": "Assets/Wall.prefab",
					"guid": "wa11",
					"nodes": [
						{
							"id": "wa11:0", "name": "Wall", "parent": -1, "active": true,
							"position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
							"components": [], "colliders": [], "otherComponents": []
						},
						{
							"id": "wa11:1", "name": "Original", "parent": 0, "active": true,
							"position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
							"components": [], "otherComponents": [],
							"colliders": [
								{ "type": "Sphere", "enabled": true, "isTrigger": false, "center": [0, 0, 0], "layer": 0, "radius": 0.5 }
							],
							"renderer": { "enabled": false, "mesh": "Wall_mesh", "materials": [ null ] }
						},
						{
							"id": "wa11:2", "name": "Beam", "parent": 0, "active": true,
							"position": [0, 2, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
							"components": [], "otherComponents": [],
							"colliders": [
								{ "type": "Box", "enabled": false, "isTrigger": false, "center": [0, 0, 0], "layer": 0, "size": [1, 1, 1] }
							],
							"renderer": { "enabled": true, "mesh": "Wall_mesh", "materials": [ null ] }
						}
					]
				}
				"""));
			var walls = new[]
			{
				(Id: "w1", Name: "Wall A", X: 10, BeamOverride: ", \"rendererEnabled\": false"),
				(Id: "w4", Name: "Wall B", X: 20, BeamOverride: string.Empty)
			};
			foreach (var wall in walls)
			{
				scene["prefabInstances"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse($$"""
					{
						"id": "{{wall.Id}}", "parent": null, "name": "{{wall.Name}}", "prefabPath": "Assets/Wall.prefab",
						"position": [{{wall.X}}, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
						"nodes": [
							{
								"id": "{{wall.Id}}", "prefabNode": 0, "parent": -1, "name": "{{wall.Name}}", "active": true,
								"position": [{{wall.X}}, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "transformOverridden": true,
								"components": [], "colliders": []
							},
							{
								"id": "{{wall.Id}}a", "prefabNode": 1, "parent": 0, "name": "Original", "active": true,
								"position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
								"components": [],
								"colliders": [
									{ "type": "Sphere", "enabled": true, "isTrigger": false, "center": [0, 0, 0], "layer": 0, "radius": 0.5 }
								]
							},
							{
								"id": "{{wall.Id}}b", "prefabNode": 2, "parent": 0, "name": "Beam", "active": true,
								"position": [0, 2, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1]{{wall.BeamOverride}},
								"components": [],
								"colliders": [
									{ "type": "Box", "enabled": false, "isTrigger": false, "center": [0, 0, 0], "layer": 0, "size": [1, 1, 1] }
								]
							}
						]
					}
					"""));
			}

			scene["sceneObjects"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""
				{
					"id": "w9", "parent": "w1", "name": "Combined", "active": true,
					"position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "components": [], "colliders": [],
					"renderer": { "enabled": true, "mesh": "Wall_mesh", "materials": [ null ] }
				}
				"""));
			File.WriteAllText(Path.Combine(ExportFolder, UnitySceneExport.SceneFileName), scene.ToJsonString());
		}

		/// <summary>One triangle as the exporter writes a mesh: a node and a mesh named <c>sub0</c>.</summary>
		private static void WriteTriangleGltf(string path)
		{
			var positions = new[] { 0.0f, 0.0f, 0.0f, 1.0f, 0.0f, 0.0f, 0.0f, 1.0f, 0.0f };
			var indices = new ushort[] { 0, 1, 2, 0 };
			var bytes = new byte[positions.Length * 4 + indices.Length * 2];
			Buffer.BlockCopy(positions, 0, bytes, 0, positions.Length * 4);
			Buffer.BlockCopy(indices, 0, bytes, positions.Length * 4, indices.Length * 2);
			var binPath = Path.ChangeExtension(path, ".bin");
			File.WriteAllBytes(binPath, bytes);
			File.WriteAllText(path, $$"""
				{
					"asset": { "version": "2.0" },
					"scene": 0,
					"scenes": [ { "nodes": [ 0 ] } ],
					"nodes": [ { "name": "sub0", "mesh": 0 } ],
					"meshes": [ { "name": "sub0", "primitives": [ { "attributes": { "POSITION": 0 }, "indices": 1, "mode": 4 } ] } ],
					"buffers": [ { "uri": "{{Path.GetFileName(binPath)}}", "byteLength": {{bytes.Length}} } ],
					"bufferViews": [
						{ "buffer": 0, "byteOffset": 0, "byteLength": 36 },
						{ "buffer": 0, "byteOffset": 36, "byteLength": 6 }
					],
					"accessors": [
						{ "bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [0, 0, 0], "max": [1, 1, 0] },
						{ "bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR" }
					]
				}
				""");
		}

		/// <summary>
		/// Adds Crest water to the fixture: an ocean at 16.8 m, a flowing river and a spline that only feeds foam; and
		/// writes a chunk scene's file with a level, still pond. Returns the chunk file's path.
		/// </summary>
		public string WriteCrestFixture()
		{
			var scene = System.Text.Json.Nodes.JsonNode.Parse(SceneFixture)!.AsObject();
			scene["crestWater"] = System.Text.Json.Nodes.JsonNode.Parse("""
				{
					"formatVersion": 1,
					"ocean": { "id": "g5_0", "name": "Sea", "active": true, "seaLevel": 16.8, "globalWindSpeedKmh": 20, "material": "Assets/Crest/Ocean High.mat", "materialProperties": {} },
					"waves": [],
					"splines": [
						{
							"id": "g6_0", "name": "River", "active": true, "closed": false, "offset": "Center", "radius": 20, "subdivisions": 1,
							"inputs": [ { "type": "Crest.RegisterHeightInput", "kind": "height", "enabled": true }, { "type": "Crest.RegisterFlowInput", "kind": "flow", "enabled": true } ],
							"points": [ { "position": [0, 30, 0], "flowVelocity": 1 }, { "position": [0, 20, 50] } ]
						},
						{
							"id": "g7_0", "name": "Foam trail", "active": true, "closed": false, "offset": "Center", "radius": 20, "subdivisions": 1,
							"inputs": [ { "type": "Crest.RegisterFoamInput", "kind": "foam", "enabled": true } ],
							"points": [ { "position": [0, 0, 0] }, { "position": [0, 0, 10] } ]
						}
					],
					"spectra": []
				}
				""");
			File.WriteAllText(Path.Combine(ExportFolder, UnitySceneExport.SceneFileName), scene.ToJsonString());

			var chunkFile = Path.Combine(ExportFolder, "chunk-crest-water.json");
			File.WriteAllText(chunkFile, """
				{
					"formatVersion": 1,
					"scenes": [
						{
							"scenePath": "Assets/Scenes/Chunks/Chunk 1, 1.unity",
							"crestWater": {
								"formatVersion": 1, "ocean": null, "waves": [], "spectra": [],
								"splines": [
									{
										"id": "g6_0", "name": "Pond", "active": true, "closed": false, "offset": "Center", "radius": 20, "subdivisions": 1,
										"inputs": [ { "type": "Crest.RegisterHeightInput", "kind": "height", "enabled": true } ],
										"points": [ { "position": [100, 19, 0] }, { "position": [130, 19, 0] } ]
									}
								]
							}
						}
					]
				}
				""");

			return chunkFile;
		}

		/// <summary>Every file under the import's folder, by its path there, with its content.</summary>
		public Dictionary<string, byte[]> ReadImportedFiles()
		{
			var folder = GetAbsolutePath("Assets/Imported");

			return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
				.ToDictionary(path => Path.GetRelativePath(folder, path), File.ReadAllBytes);
		}

		public string GetAbsolutePath(string relativePath)
		{
			return _projectService.GetAbsolutePath(relativePath);
		}

		/// <summary>
		/// Adds two 10 m Unity terrains side by side to the fixture, each with one tree of the door prefab: one at the
		/// origin and one east of it.
		/// </summary>
		/// <param name="originHoles">
		/// Unity hole cells of the origin terrain, 2 by 2 and 1 for a hole, or null for a terrain without holes.
		/// </param>
		public void WriteTerrainFixture(byte[]? originHoles = null)
		{
			var scene = System.Text.Json.Nodes.JsonNode.Parse(SceneFixture)!.AsObject();
			var terrains = new System.Text.Json.Nodes.JsonArray();
			for (var i = 0; i < 2; i++)
			{
				var stem = $"terrain_{i}";
				File.WriteAllBytes(Path.Combine(ExportFolder, $"{stem}_heights.r16"), new byte[3 * 3 * 2]);
				File.WriteAllBytes(Path.Combine(ExportFolder, $"{stem}_alphamaps.u8"), [255, 255, 255, 255]);
				var holes = string.Empty;
				if (i == 0 &&
				    originHoles is not null)
				{
					File.WriteAllBytes(Path.Combine(ExportFolder, $"{stem}_holes.u8"), originHoles);
					holes = $"\"holesResolution\": 2, \"holesFile\": \"{stem}_holes.u8\",";
				}

				terrains.Add(System.Text.Json.Nodes.JsonNode.Parse($$"""
					{
						"name": "Terrain_({{i * 10}}, 0)",
						"position": [{{i * 10}}, 0, 0],
						"size": [10, 20, 10],
						"heightmapResolution": 3,
						"heightsFile": "{{stem}}_heights.r16",
						"alphamapResolution": 2,
						"alphamapFile": "{{stem}}_alphamaps.u8",
						{{holes}}
						"layers": [ { "name": "Grass", "asset": "Assets/Grass.terrainlayer" } ],
						"treePrototypes": [ { "prefab": "Assets/Door.prefab" } ],
						"trees": [ { "prototype": 0, "position": [0.5, 0.5, 0.25], "rotation": 0, "widthScale": 1, "heightScale": 1 } ]
					}
					"""));
			}

			scene["terrains"] = terrains;
			File.WriteAllText(Path.Combine(ExportFolder, UnitySceneExport.SceneFileName), scene.ToJsonString());
		}

		public EditorScene Load(Guid sceneId)
		{
			return _sceneFactory.Load(sceneId);
		}

		public void Dispose()
		{
			_projectService.CloseProject();
			SqliteConnection.ClearAllPools();
			Directory.Delete(_parent, recursive: true);
		}
	}

	/// <summary>
	/// A door prefab, whose hinge has a solid box, a trigger box and a point light, placed twice: Door A overrides the
	/// door's id and refers to a loose lever, and doubles the light; Door B hangs from an inactive group and removed its
	/// hinge. A torch with a spot light was added under Door A's hinge.
	/// </summary>
	private const string SceneFixture = """
		{
			"formatVersion": 2,
			"unityVersion": "6000.0.69f1",
			"scenePath": "Assets/Scenes/Test.unity",
			"physics": {
				"layerNames": [],
				"layerCollisionMasks": [-1, -1, -1, -1, -1, -1, -1, -1, 257, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1]
			},
			"prefabs": [
				{
					"path": "Assets/Door.prefab",
					"guid": "d00r",
					"nodes": [
						{
							"id": "d00r:0", "name": "Door", "parent": -1, "active": true,
							"position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "layer": 0,
							"components": [
								{
									"type": "Game.Door", "enabled": true,
									"fields": {
										"id": "prefab-id",
										"hinge": { "sceneObject": "d00r:1", "type": "UnityEngine.Transform", "componentIndex": 0 },
										"trigger": { "sceneObject": "d00r:1", "type": "UnityEngine.BoxCollider", "componentIndex": 1 },
										"lever": { "assetPath": null, "key": null, "type": null }
									}
								},
								{ "type": "Game.Unknown", "enabled": true, "fields": {} }
							],
							"colliders": [], "otherComponents": []
						},
						{
							"id": "d00r:1", "name": "Hinge", "parent": 0, "active": true,
							"position": [1, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "layer": 8,
							"components": [],
							"colliders": [
								{ "type": "Box", "enabled": true, "isTrigger": false, "center": [0, 1, 0], "layer": 8, "size": [1, 2, 0.2] },
								{ "type": "Box", "enabled": true, "isTrigger": true, "center": [0, 1, 1], "layer": 8, "size": [2, 2, 2] }
							],
							"light": { "type": "Point", "enabled": true, "color": [1, 1, 1, 1], "intensity": 45, "intensityUnit": "Candela", "range": 12 },
							"otherComponents": []
						}
					]
				}
			],
			"prefabInstances": [
				{
					"id": "s1", "parent": null, "name": "Door A", "prefabPath": "Assets/Door.prefab",
					"position": [5, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
					"nodes": [
						{
							"id": "s1", "prefabNode": 0, "parent": -1, "name": "Door A", "active": true,
							"position": [5, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "transformOverridden": true,
							"components": [
								{
									"type": "Game.Door", "enabled": true, "overridden": true,
									"fields": {
										"id": "door-a",
										"hinge": { "sceneObject": "s2", "type": "UnityEngine.Transform", "componentIndex": 0 },
										"trigger": { "sceneObject": "s2", "type": "UnityEngine.BoxCollider", "componentIndex": 1 },
										"lever": { "sceneObject": "s0", "type": "Game.Lever", "componentIndex": 0 }
									}
								},
								{ "type": "Game.Unknown", "enabled": true, "fields": {} }
							],
							"colliders": []
						},
						{
							"id": "s2", "prefabNode": 1, "parent": 0, "name": "Hinge", "active": true,
							"position": [1, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "layer": 6,
							"components": [],
							"colliders": [
								{ "type": "Box", "enabled": true, "isTrigger": false, "center": [0, 1, 0], "layer": 6, "size": [1, 2, 0.2] },
								{ "type": "Box", "enabled": true, "isTrigger": true, "center": [0, 1, 1], "layer": 6, "size": [2, 2, 2] }
							],
							"light": { "type": "Point", "enabled": true, "color": [1, 1, 1, 1], "intensity": 90, "intensityUnit": "Candela", "range": 12, "overridden": true }
						}
					]
				},
				{
					"id": "s4", "parent": "s3", "name": "Door B", "prefabPath": "Assets/Door.prefab",
					"position": [-5, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
					"nodes": [
						{
							"id": "s4", "prefabNode": 0, "parent": -1, "name": "Door B", "active": true,
							"position": [-5, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1], "transformOverridden": true,
							"components": [
								{
									"type": "Game.Door", "enabled": true,
									"fields": {
										"id": "prefab-id",
										"hinge": { "sceneObject": null, "type": "UnityEngine.Transform", "componentIndex": 0 },
										"trigger": { "sceneObject": null, "type": "UnityEngine.BoxCollider", "componentIndex": 1 },
										"lever": { "assetPath": null, "key": null, "type": null }
									}
								},
								{ "type": "Game.Unknown", "enabled": true, "fields": {} }
							],
							"colliders": []
						}
					]
				}
			],
			"sceneObjects": [
				{
					"id": "s0", "parent": null, "name": "Lever", "active": true,
					"position": [0, 0, 3], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
					"components": [
						{ "type": "Game.Lever", "enabled": true, "fields": { "door": { "sceneObject": "s1", "type": "Game.Door", "componentIndex": 0 } } }
					],
					"colliders": [
						{ "type": "Capsule", "enabled": true, "isTrigger": false, "center": [0, 0.5, 0], "layer": 0, "radius": 0.25, "height": 1, "direction": 2 }
					]
				},
				{
					"id": "s3", "parent": null, "name": "Group", "active": false,
					"position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
					"components": [], "colliders": []
				},
				{
					"id": "s5", "parent": "s2", "name": "Added Torch", "active": true,
					"position": [0, 2, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
					"components": [], "colliders": [],
					"light": { "type": "Spot", "enabled": true, "color": [1, 0.8, 0.6, 1], "intensity": 800, "intensityUnit": "Candela", "range": 20, "spotAngle": 60 }
				},
				{
					"id": "s6", "parent": null, "name": "Day Night", "active": true,
					"position": [0, 0, 0], "rotation": [0, 0, 0, 1], "scale": [1, 1, 1],
					"components": [], "colliders": []
				},
				{
					"id": "s7", "parent": "s6", "name": "Sun", "active": true,
					"position": [0, 0, 0], "rotation": [0.5, 0, 0, 0.8660254], "scale": [1, 1, 1],
					"components": [], "colliders": [],
					"light": { "type": "Directional", "enabled": true, "color": [1, 1, 1, 1], "intensity": 32768, "intensityUnit": "Lux", "range": 10 }
				}
			],
			"lights": [
				{ "name": "Sun", "type": "Directional", "position": [0, 0, 0], "rotation": [0.5, 0, 0, 0.8660254], "scale": [1, 1, 1], "color": [1, 1, 1, 1], "intensity": 32768, "range": 10 }
			],
			"meshes": [],
			"materials": []
		}
		""";
}
