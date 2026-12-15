using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Gameplay;
using WolfEngine.Runtime;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class RuntimeSceneTransitionTests
{
	[Test]
	public void CookedScenes_LoadAndReplaceInOneSessionWithoutKeepingOldWorldRegistered()
	{
		var root = Path.Combine(Path.GetTempPath(), "RuntimeSceneTransitionTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			var firstId = Guid.NewGuid();
			var secondId = Guid.NewGuid();
			var sources = new List<WolfPackSource>();
			void Scene(Guid id, string name)
			{
				var cellId = Guid.NewGuid();
				sources.Add(new WolfPackSource(id, nameof(AssetType.Scene), JsonSerializer.SerializeToUtf8Bytes(
					new SceneManifestDocument { Version = 1, GlobalCellId = cellId }, AssetJson.SerializerOptions), [cellId]));
				sources.Add(new WolfPackSource(cellId, nameof(AssetType.SceneCell), CookedSceneCell.Write(
					[new CookedEntity { EntityId = Guid.NewGuid(), Name = name }]), []));
			}
			Scene(firstId, "First");
			Scene(secondId, "Second");
			var packPath = Path.Combine(root, "scenes.wolfpack");
			WolfPackFile.Write(packPath, sources);
			var bytes = File.ReadAllBytes(packPath);
			var manifest = new WolfBootstrapManifest
			{
				Target = "test", InitialSceneId = firstId,
				Packs = [new WolfManifestPack { Name = "scenes", FileName = "scenes.wolfpack", ByteSize = bytes.Length,
					Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) }]
			};
			var manifestPath = Path.Combine(root, "bootstrap.wolfmanifest");
			File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, AssetJson.SerializerOptions));
			using var catalog = new WolfPackCatalog(manifestPath);
			var loader = new RuntimeSceneLoader(catalog);
			var manager = new WorldManager();
			var module = new Module();
			using var services = new ServiceCollection().BuildServiceProvider();
			var session = new GameplayWorldSession(manager, module, services, _ => { }, () => { });
			var first = loader.Load(firstId);
			session.Replace(first);
			var second = loader.Load(secondId);
			session.Replace(second);
			Assert.That(Name(first), Is.EqualTo("First"));
			Assert.That(Name(second), Is.EqualTo("Second"));
			Assert.That(module.Unloaded, Is.EqualTo(new[] { first }));
			Assert.That(manager.RemoveWorld(first), Is.False);
			Assert.Throws<InvalidDataException>(() => loader.Load(sources[1].Id));
			Assert.Throws<KeyNotFoundException>(() => loader.Load(Guid.NewGuid()));
			Assert.That(session.World, Is.SameAs(second));
			session.Stop();
			Assert.That(module.Unloaded, Is.EqualTo(new[] { first, second }));
			Assert.That(manager.RemoveWorld(second), Is.False);
		}
		finally { Directory.Delete(root, true); }
	}

	[Test]
	public void CookedSceneWithAStreamingRadius_LoadsItsGlobalCellAndStreamsTheRest()
	{
		var root = Path.Combine(Path.GetTempPath(), "RuntimeSceneTransitionTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		try
		{
			var sceneId = Guid.NewGuid();
			var globalId = Guid.NewGuid();
			var cellId = Guid.NewGuid();
			var document = new SceneManifestDocument
			{
				GlobalCellId = globalId,
				SpatialCells = [new SceneSpatialCellDocument { X = 1, Y = 0, CellId = cellId }],
				SpatialCellSizeMeters = 100.0f,
				StreamCells = true,
				CellStreamingRadius = 1
			};
			var cooked = ContentCooker.CookSceneManifest(sceneId, document, []);
			var packPath = Path.Combine(root, "scenes.wolfpack");
			WolfPackFile.Write(packPath,
			[
				new WolfPackSource(sceneId, nameof(AssetType.Scene), cooked, [globalId, cellId]),
				new WolfPackSource(
					globalId,
					nameof(AssetType.SceneCell),
					CookedSceneCell.Write([new CookedEntity { EntityId = Guid.NewGuid(), Name = "Global" }]),
					[]),
				new WolfPackSource(
					cellId,
					nameof(AssetType.SceneCell),
					CookedSceneCell.Write([new CookedEntity { EntityId = Guid.NewGuid(), Name = "Spatial" }]),
					[])
			]);
			var bytes = File.ReadAllBytes(packPath);
			var manifest = new WolfBootstrapManifest
			{
				Target = "test",
				InitialSceneId = sceneId,
				Packs =
				[
					new WolfManifestPack
					{
						Name = "scenes",
						FileName = "scenes.wolfpack",
						ByteSize = bytes.Length,
						Sha256 = Convert.ToHexString(SHA256.HashData(bytes))
					}
				]
			};
			var manifestPath = Path.Combine(root, "bootstrap.wolfmanifest");
			File.WriteAllBytes(manifestPath, JsonSerializer.SerializeToUtf8Bytes(manifest, AssetJson.SerializerOptions));
			using var catalog = new WolfPackCatalog(manifestPath);
			var manager = new WorldManager();
			var streaming = new CellStreamingService(manager);
			manager.AddSystem(new CellStreamingSystem(streaming));

			var world = new RuntimeSceneLoader(catalog, streaming).Load(sceneId);
			Assert.That(Names(world), Is.EqualTo(new[] { "Global" }));
			Assert.That(world.SceneId, Is.EqualTo(sceneId), "The world knows which scene it holds.");

			var player = world.CreateEntity();
			world.AddTransform(player, System.Numerics.Matrix4x4.Identity);
			world.AddComponent<CellStreamingSource>(player);
			manager.RegisterWorld(world);
			manager.Update(0.016f, WorldTag.Game);
			Assert.That(Names(world), Is.EquivalentTo(new[] { "Global", "Spatial" }));

			Assert.That(Names(new RuntimeSceneLoader(catalog).Load(sceneId)), Has.Count.EqualTo(2), "Without streaming, all of it loads.");
		}
		finally
		{
			Directory.Delete(root, true);
		}
	}

	private static List<string?> Names(World world)
	{
		var names = new List<string?>();
		foreach (var entry in world.View<NameComponent>())
		{
			names.Add(entry.First.Name);
		}

		return names;
	}

	private static string? Name(World world)
	{
		foreach (var entry in world.View<NameComponent>()) return entry.First.Name;
		return null;
	}

	private sealed class Module : IGameplayModule
	{
		public List<World> Unloaded { get; } = [];
		public void OnLoaded(World world) { }
		public void OnUnloading(World world) => Unloaded.Add(world);
		public void Update(float deltaTime, World world) { }
		public void PhysicsUpdate(float fixedDeltaTime, World world) { }
	}
}
