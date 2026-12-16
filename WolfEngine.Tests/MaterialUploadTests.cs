using System.Numerics;
using Moq;
using WolfEngine.ECS;
using WolfEngine.Rendering;
using WolfEngine.Rendering.Abstraction;
using WolfEngine.Rendering.Passes;

namespace WolfEngine.Tests;

/// <summary>
/// Materials reach the GPU without being asked for: a draw that starts using one gets it tracked, and a tracked material
/// queues itself when it changes. See docs/material-upload.md.
/// </summary>
[TestFixture]
public sealed class MaterialUploadTests
{
	[Test]
	public void ATrackedMaterialIsBuiltOnTheNextUpload()
	{
		var queue = new MaterialUploadQueue();
		var target = new CountingTarget();
		var material = CreateMaterial();

		queue.Track(material);
		var uploaded = Upload(queue, target);

		Assert.Multiple(() =>
		{
			Assert.That(uploaded, Is.EqualTo(new[] { material }));
			Assert.That(target.BuildCount, Is.EqualTo(1));
			Assert.That(material.HasGpuResources, Is.True);
			Assert.That(material.ResourceRevision, Is.EqualTo(1));
		});
	}

	[Test]
	public void AChangedMaterialIsRebuiltOnce()
	{
		var queue = new MaterialUploadQueue();
		var target = new CountingTarget();
		var material = CreateMaterial();
		queue.Track(material);
		Upload(queue, target);

		material.Color = new ColorRGBA(1.0f, 0.0f, 0.0f, 1.0f);
		material.EmissiveIntensity = 4.0f;

		Assert.That(queue.PendingCount, Is.EqualTo(1), "several changes queue the material once");

		var uploaded = Upload(queue, target);
		Upload(queue, target);

		Assert.Multiple(() =>
		{
			Assert.That(uploaded, Is.EqualTo(new[] { material }));
			Assert.That(target.BuildCount, Is.EqualTo(2));
			Assert.That(material.ResourceRevision, Is.EqualTo(2));
			Assert.That(material.NeedsGpuResourceRebuild(), Is.False);
		});
	}

	[Test]
	public void AnUnchangedMaterialIsNotRebuilt()
	{
		var queue = new MaterialUploadQueue();
		var target = new CountingTarget();
		var material = CreateMaterial();
		queue.Track(material);
		Upload(queue, target);

		material.Color = material.Color;
		var uploaded = Upload(queue, target);

		Assert.Multiple(() =>
		{
			Assert.That(queue.PendingCount, Is.Zero);
			Assert.That(uploaded, Is.Empty);
			Assert.That(target.BuildCount, Is.EqualTo(1));
		});
	}

	[Test]
	public void ARequeuedMaterialThatDidNotChangeIsNotRebuilt()
	{
		var queue = new MaterialUploadQueue();
		var target = new CountingTarget();
		var material = CreateMaterial();
		queue.Track(material);
		Upload(queue, target);

		queue.Track(material);
		var uploaded = Upload(queue, target);

		Assert.That(uploaded, Is.Empty);
		Assert.That(target.BuildCount, Is.EqualTo(1));
	}

	[Test]
	public void AnUntrackedMaterialQueuesNothingWhenItChanges()
	{
		var queue = new MaterialUploadQueue();
		var material = CreateMaterial();

		material.Color = new ColorRGBA(0.0f, 1.0f, 0.0f, 1.0f);

		Assert.Multiple(() =>
		{
			Assert.That(queue.PendingCount, Is.Zero);
			Assert.That(queue.IsTracking(material), Is.False);
			Assert.That(material.UploadQueue, Is.Null);
		});
	}

	[Test]
	public void AFactorChangeKeepsTheMaterialDrawableUntilTheRebuild()
	{
		var queue = new MaterialUploadQueue();
		var material = CreateMaterial();
		queue.Track(material);
		Upload(queue, new CountingTarget());

		material.RoughnessFactor = 0.25f;

		Assert.That(material.HasGpuResources, Is.True);
		Assert.That(material.NeedsGpuResourceRebuild(), Is.True);
	}

	[Test]
	public void ATextureChangeDropsTheResourcesBuiltFromTheOldTexture()
	{
		var queue = new MaterialUploadQueue();
		var material = CreateMaterial();
		queue.Track(material);
		Upload(queue, new CountingTarget());

		material.AlbedoTexture = CreateTexture("Replacement", uploaded: true);

		Assert.Multiple(() =>
		{
			Assert.That(material.HasGpuResources, Is.False);
			Assert.That(material.Resources, Is.Null);
			Assert.That(queue.PendingCount, Is.EqualTo(1));
		});
	}

	[Test]
	public void AMaterialWaitsForItsTexturesAndThenBuilds()
	{
		var queue = new MaterialUploadQueue();
		var target = new CountingTarget();
		var albedo = CreateTexture("Albedo", uploaded: false);
		var material = CreateMaterial(albedo);
		queue.Track(material);

		var first = Upload(queue, target);

		Assert.Multiple(() =>
		{
			Assert.That(first, Is.Empty);
			Assert.That(queue.PendingCount, Is.EqualTo(1), "it stays queued while a texture uploads");
			Assert.That(target.RequestedTextures, Does.Contain(albedo));
		});

		albedo.MarkGpuResourcesCreated(Mock.Of<ITextureResources>());
		var second = Upload(queue, target);

		Assert.That(second, Is.EqualTo(new[] { material }));
	}

	[Test]
	public void AMaterialMissingATextureLeavesTheQueueUntilOneIsSet()
	{
		var queue = new MaterialUploadQueue();
		var target = new CountingTarget();
		var material = new Material("shader");
		queue.Track(material);

		Upload(queue, target);

		Assert.That(queue.PendingCount, Is.Zero, "it cannot build, so it is not looked at every frame");

		SetTextures(material);

		Assert.That(queue.PendingCount, Is.EqualTo(1));
		Assert.That(Upload(queue, target), Is.EqualTo(new[] { material }));
	}

	[Test]
	public void AChangeMadeWhileBuildingIsBuiltOnTheNextUpload()
	{
		var queue = new MaterialUploadQueue();
		var material = CreateMaterial();
		var target = new CountingTarget
		{
			DuringBuild = built => built.MetallicFactor = 0.5f
		};
		queue.Track(material);

		Upload(queue, target);
		target.DuringBuild = null;

		Assert.Multiple(() =>
		{
			Assert.That(queue.PendingCount, Is.EqualTo(1));
			Assert.That(material.NeedsGpuResourceRebuild(), Is.True);
		});

		Upload(queue, target);

		Assert.That(target.BuildCount, Is.EqualTo(2));
		Assert.That(material.NeedsGpuResourceRebuild(), Is.False);
	}

	[Test]
	public void AMaterialTrackedByAnotherQueueMovesToTheNewOne()
	{
		var previous = new MaterialUploadQueue();
		var current = new MaterialUploadQueue();
		var material = CreateMaterial();
		previous.Track(material);
		Upload(previous, new CountingTarget());

		current.Track(material);
		Upload(current, new CountingTarget());
		material.Color = new ColorRGBA(0.0f, 0.0f, 1.0f, 1.0f);

		Assert.Multiple(() =>
		{
			Assert.That(current.IsTracking(material), Is.True);
			Assert.That(previous.IsTracking(material), Is.False);
			Assert.That(current.PendingCount, Is.EqualTo(1));
			Assert.That(previous.PendingCount, Is.Zero);
		});
	}

	[Test]
	public void AShaderReloadRebuildsEveryTrackedMaterial()
	{
		var queue = new MaterialUploadQueue();
		var target = new CountingTarget();
		var first = CreateMaterial();
		var second = CreateMaterial();
		queue.Track(first);
		queue.Track(second);
		Upload(queue, target);

		queue.InvalidateAll();

		Assert.That(Upload(queue, target), Is.EquivalentTo(new[] { first, second }));
		Assert.That(target.BuildCount, Is.EqualTo(4));
	}

	[Test]
	public void AReuploadedTextureRebuildsOnlyTheMaterialsSamplingIt()
	{
		var queue = new MaterialUploadQueue();
		var target = new CountingTarget();
		var shared = CreateTexture("Shared", uploaded: true);
		var sampling = CreateMaterial(shared);
		var other = CreateMaterial();
		queue.Track(sampling);
		queue.Track(other);
		Upload(queue, target);

		queue.InvalidateDependents([shared]);

		Assert.That(Upload(queue, target), Is.EqualTo(new[] { sampling }));
	}

	[Test]
	public void ADrawReportsAMaterialTheFirstTimeTheDatabaseSeesIt()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateMesh();
		var material = CreateMaterial();

		database.BeginSync();
		database.TouchMesh(new Entity(1, 1), mesh, material, Matrix4x4.Identity);
		database.TouchMesh(new Entity(2, 1), mesh, material, Matrix4x4.Identity);
		database.EndSync();

		Assert.That(database.NewMaterials, Is.EqualTo(new[] { material }));

		database.BeginSync();
		database.TouchMesh(new Entity(1, 1), mesh, material, Matrix4x4.CreateTranslation(1.0f, 0.0f, 0.0f));
		database.TouchMesh(new Entity(2, 1), mesh, material, Matrix4x4.Identity);
		database.EndSync();

		Assert.That(database.NewMaterials, Is.Empty, "a steady frame reports nothing");
	}

	[Test]
	public void ADrawSwitchingToAnotherMaterialReportsIt()
	{
		var database = new GpuDrawDatabase();
		var mesh = CreateMesh();
		var entity = new Entity(1, 1);
		database.BeginSync();
		database.TouchMesh(entity, mesh, CreateMaterial(), Matrix4x4.Identity);
		database.EndSync();

		var flash = CreateMaterial();
		database.BeginSync();
		database.TouchMesh(entity, mesh, flash, Matrix4x4.Identity);
		database.EndSync();

		Assert.That(database.NewMaterials, Is.EqualTo(new[] { flash }));
	}

	[Test]
	public void ADebugPrimitiveReportsNoMaterial()
	{
		var database = new GpuDrawDatabase();

		database.BeginSync();
		database.TouchDebugPrimitive(
			new Entity(1, 1),
			CreateMesh(),
			ColorRGBA.White,
			AlphaMode.Opaque,
			Matrix4x4.Identity);
		database.EndSync();

		Assert.That(database.NewMaterials, Is.Empty);
	}

	[Test]
	public void PublishingASnapshotTracksAMaterialARendererStartedUsing()
	{
		var (graph, _) = ScreenSpaceDecalPassTests.CreateSchedulingFixture(new RenderGraphResourceRegistry());
		var world = new World(WorldTag.All);
		var entity = world.CreateEntity();
		var material = CreateMaterial();
		world.AddComponent(entity, new WorldTransform { LocalToWorld = Matrix4x4.Identity });
		world.AddComponent(entity, new MeshRenderer
		{
			Mesh = CreateMesh(),
			Material = material
		});
		world.MarkWorldTransformChanged(entity);

		new RenderPipeline(graph).PublishSnapshot(
			new Camera(),
			new WorldTransform { LocalToWorld = Matrix4x4.Identity },
			new RenderConfig(),
			[world]);

		Assert.Multiple(() =>
		{
			Assert.That(graph.MaterialUploads.IsTracking(material), Is.True);
			Assert.That(graph.MaterialUploads.PendingCount, Is.EqualTo(1));
		});
	}

	private static List<Material> Upload(MaterialUploadQueue queue, IMaterialUploadTarget target)
	{
		var uploaded = new List<Material>();
		queue.Upload(target, uploaded);
		return uploaded;
	}

	private static Material CreateMaterial(Texture? albedo = null)
	{
		var material = new Material("shader");
		SetTextures(material, albedo);
		return material;
	}

	private static void SetTextures(Material material, Texture? albedo = null)
	{
		material.AlbedoTexture = albedo ?? CreateTexture("Albedo", uploaded: true);
		material.OrmTexture = CreateTexture("Orm", uploaded: true);
		material.NormalTexture = CreateTexture("Normal", uploaded: true);
		material.EmissiveTexture = CreateTexture("Emissive", uploaded: true);
	}

	private static Texture CreateTexture(string name, bool uploaded)
	{
		var texture = new Texture(
			name,
			1,
			1,
			true,
			TextureFormat.Rgba8Unorm,
			[new TextureMipData(1, 1, [255, 255, 255, 255])]);
		if (uploaded)
		{
			texture.MarkGpuResourcesCreated(Mock.Of<ITextureResources>());
		}

		return texture;
	}

	private static Mesh CreateMesh() =>
		new(
			[new Vector4(0, 0, 0, 1), new Vector4(1, 0, 0, 1), new Vector4(0, 1, 0, 1)],
			[0, 1, 2]);

	private sealed class CountingTarget : IMaterialUploadTarget
	{
		public int BuildCount { get; private set; }

		public List<Texture> RequestedTextures { get; } = new();

		public Action<Material>? DuringBuild { get; set; }

		public void RequestTexture(Texture texture)
		{
			RequestedTextures.Add(texture);
		}

		public IMaterialResources CreateMaterialResources(Material material)
		{
			BuildCount++;
			DuringBuild?.Invoke(material);

			return Mock.Of<IMaterialResources>();
		}
	}
}
