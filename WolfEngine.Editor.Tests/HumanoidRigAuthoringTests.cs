using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using NSubstitute;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;
using WolfEngine.Editor.Projects;
using WolfEngine.Importing;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// Sets the humanoid description of a skeleton imported through the real model import (Assimp), from a small skinned
/// glTF whose joints are the fifteen required humanoid bones plus a prop bone.
/// </summary>
[TestFixture]
public sealed class HumanoidRigAuthoringTests
{
	private const string ModelPath = "Assets/Rig/Humanoid.gltf";

	/// <summary>Joint names, parents and positions; every joint is also the bone of the role of the same name, except Prop.</summary>
	private static readonly (string Name, int Parent, Vector3 Position)[] Joints =
	[
		("Hips", -1, new Vector3(0, 1.0f, 0)),
		("Spine", 0, new Vector3(0, 0.2f, 0)),
		("Head", 1, new Vector3(0, 0.5f, 0)),
		("LeftUpperArm", 1, new Vector3(-0.2f, 0.3f, 0)),
		("LeftLowerArm", 3, new Vector3(-0.3f, 0, 0)),
		("LeftHand", 4, new Vector3(-0.25f, 0, 0)),
		("RightUpperArm", 1, new Vector3(0.2f, 0.3f, 0)),
		("RightLowerArm", 6, new Vector3(0.3f, 0, 0)),
		("RightHand", 7, new Vector3(0.25f, 0, 0)),
		("LeftUpperLeg", 0, new Vector3(-0.1f, -0.05f, 0)),
		("LeftLowerLeg", 9, new Vector3(0, -0.45f, 0)),
		("LeftFoot", 10, new Vector3(0, -0.42f, 0)),
		("RightUpperLeg", 0, new Vector3(0.1f, -0.05f, 0)),
		("RightLowerLeg", 12, new Vector3(0, -0.45f, 0)),
		("RightFoot", 13, new Vector3(0, -0.42f, 0)),
		("Prop", 5, new Vector3(-0.1f, 0, 0))
	];

	private string _parent = "";
	private AssetMetadataStore _metadataStore = null!;
	private EditorProjectService _projectService = null!;

	[SetUp]
	public void SetUp()
	{
		_parent = Path.Combine(Path.GetTempPath(), "humanoid-rig-" + Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_parent);
		_metadataStore = new AssetMetadataStore();
		var pipeline = new ProjectAssetPipelineService(
			new AssetPipelineIndex(),
			_metadataStore,
			Substitute.For<IImageLoader>(),
			new DataAssetStore(),
			new MaterialAssetStore(),
			new ThreeDFileImporter(Substitute.For<IImageLoader>()),
			Substitute.For<ITextureGpuCompressionService>());
		_projectService = new EditorProjectService(pipeline, Substitute.For<IAssetInstanceRegistry>());
		if (_projectService.CreateProject(_parent, "Project", out var errorMessage) == false)
		{
			throw new AssertionException(errorMessage);
		}

		var absolutePath = _projectService.GetAbsolutePath(ModelPath);
		Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
		File.WriteAllText(absolutePath, WriteGltf(), new UTF8Encoding(false));
		_projectService.RefreshAssetSource(ModelPath);
	}

	[TearDown]
	public void TearDown()
	{
		_projectService.CloseProject();
		SqliteConnection.ClearAllPools();
		Directory.Delete(_parent, recursive: true);
	}

	[Test]
	public void ValidMapping_IsStoredInTheModelAndImportedIntoTheSkeleton()
	{
		var skeletonId = GetSkeletonId();

		var result = HumanoidRigAuthoring.SetMapping(_projectService, _metadataStore, skeletonId, RequiredMapping());

		Assert.That(result.Changed, Is.True);
		Assert.That(result.IsHumanoid, Is.True);
		Assert.That(result.Errors, Is.Empty);

		var skeleton = ReadSkeleton(skeletonId).ToSkeleton();
		Assert.That(skeleton.Humanoid, Is.Not.Null);
		Assert.That(skeleton.BoneNames[skeleton.Humanoid!.GetBoneIndex(HumanoidBone.LeftHand)], Is.EqualTo("LeftHand"));
		Assert.That(skeleton.Humanoid.MappedCount, Is.EqualTo(15));
		Assert.That(Summary(skeletonId).HumanoidRoleCount, Is.EqualTo(15));
		Assert.That(Summary(skeletonId).HumanoidErrors, Is.Empty);
		Assert.That(HumanoidRigAuthoring.GetMapping(_projectService, _metadataStore, skeletonId), Is.EquivalentTo(RequiredMapping()));
	}

	[Test]
	public void SameMappingAgain_ChangesNothing()
	{
		var skeletonId = GetSkeletonId();
		HumanoidRigAuthoring.SetMapping(_projectService, _metadataStore, skeletonId, RequiredMapping());
		var metaPath = _projectService.GetAbsolutePath(ModelPath + ".meta");
		var written = File.ReadAllText(metaPath);

		var result = HumanoidRigAuthoring.SetMapping(_projectService, _metadataStore, skeletonId, RequiredMapping());

		Assert.That(result.Changed, Is.False);
		Assert.That(result.IsHumanoid, Is.True);
		Assert.That(File.ReadAllText(metaPath), Is.EqualTo(written));
	}

	[Test]
	public void IncompleteMapping_IsStoredButLeavesTheSkeletonNonHumanoid()
	{
		var skeletonId = GetSkeletonId();
		var mapping = RequiredMapping();
		mapping.Remove("Head");
		mapping["Left Thumb Proximal"] = "Prop";
		mapping["Tail"] = "Prop";

		var result = HumanoidRigAuthoring.SetMapping(_projectService, _metadataStore, skeletonId, mapping);

		Assert.That(result.IsHumanoid, Is.False);
		Assert.That(result.Errors.Single(), Does.Contain("Head"));
		Assert.That(result.Warnings.Single(), Does.Contain("'Tail'"));
		Assert.That(ReadSkeleton(skeletonId).ToSkeleton().Humanoid, Is.Null);
		Assert.That(Summary(skeletonId).HumanoidRoleCount, Is.Zero);
		Assert.That(Summary(skeletonId).HumanoidErrors.Single(), Does.Contain("Head"));

		var stored = HumanoidRigAuthoring.GetMapping(_projectService, _metadataStore, skeletonId);
		Assert.That(stored["LeftThumbProximal"], Is.EqualTo("Prop"), "role names are stored as HumanoidBone names");
		Assert.That(stored.ContainsKey("Tail"), Is.False);
	}

	[Test]
	public void EmptyMapping_RemovesTheDescription()
	{
		var skeletonId = GetSkeletonId();
		HumanoidRigAuthoring.SetMapping(_projectService, _metadataStore, skeletonId, RequiredMapping());

		var result = HumanoidRigAuthoring.SetMapping(_projectService, _metadataStore, skeletonId, new Dictionary<string, string>());

		Assert.That(result.Changed, Is.True);
		Assert.That(result.IsHumanoid, Is.False);
		Assert.That(result.Errors, Is.Empty);
		Assert.That(ReadSkeleton(skeletonId).ToSkeleton().Humanoid, Is.Null);
		Assert.That(HumanoidRigAuthoring.GetMapping(_projectService, _metadataStore, skeletonId), Is.Empty);
	}

	[Test]
	public void ReferencePose_IsStoredAndCompiledIntoTheSkeleton_AndKeptByAMappingEdit()
	{
		var skeletonId = GetSkeletonId();
		var bind = ReadSkeleton(skeletonId).BindPoseLocal;
		var names = ReadSkeleton(skeletonId).BoneNames;
		var arm = Array.IndexOf(names, "LeftUpperArm");
		var level = new BoneTransform(
			bind[arm].Position,
			Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.8f) * bind[arm].Rotation),
			bind[arm].Scale);
		var pose = new Dictionary<string, BoneTransform>
		{
			["LeftUpperArm"] = level,
			["Missing"] = BoneTransform.Identity
		};

		var result = HumanoidRigAuthoring.SetDescription(_projectService, _metadataStore, skeletonId, RequiredMapping(), pose);

		Assert.That(result.Changed, Is.True);
		Assert.That(result.IsHumanoid, Is.True);
		Assert.That(result.Warnings.Single(), Does.Contain("Missing"));
		var reference = ReadSkeleton(skeletonId).ToSkeleton().Humanoid!.ReferencePoseLocal;
		Assert.That(reference, Is.Not.Null);
		Assert.That(Quaternion.Dot(reference![arm].Rotation, level.Rotation), Is.GreaterThan(0.9999f));
		var hand = Array.IndexOf(names, "LeftHand");
		Assert.That(reference[hand], Is.EqualTo(ReadSkeleton(skeletonId).BindPoseLocal[hand]), "unposed bones keep their bind transform");

		var again = HumanoidRigAuthoring.SetDescription(_projectService, _metadataStore, skeletonId, RequiredMapping(), pose);
		Assert.That(again.Changed, Is.False);

		var mapping = RequiredMapping();
		mapping["LeftThumbProximal"] = "Prop";
		HumanoidRigAuthoring.SetMapping(_projectService, _metadataStore, skeletonId, mapping);
		Assert.That(ReadSkeleton(skeletonId).ToSkeleton().Humanoid!.ReferencePoseLocal, Is.Not.Null, "a mapping edit keeps the reference pose");

		HumanoidRigAuthoring.SetDescription(_projectService, _metadataStore, skeletonId, mapping, new Dictionary<string, BoneTransform>());
		Assert.That(ReadSkeleton(skeletonId).ToSkeleton().Humanoid!.ReferencePoseLocal, Is.Null, "an empty pose makes the bind pose the reference");
	}

	[Test]
	public void AnotherAsset_IsRefused()
	{
		var metadata = _metadataStore.Load(_projectService.GetAbsolutePath(ModelPath + ".meta"));
		var modelId = metadata.SubAssets.Single(subAsset => subAsset.Type == AssetType.Model3D).NodeId;

		Assert.Throws<ArgumentException>(() => HumanoidRigAuthoring.SetMapping(_projectService, _metadataStore, modelId, RequiredMapping()));
	}

	private static Dictionary<string, string> RequiredMapping()
	{
		return HumanoidBones.Required.ToDictionary(role => role.ToString(), role => role.ToString());
	}

	private Guid GetSkeletonId()
	{
		var metadata = _metadataStore.Load(_projectService.GetAbsolutePath(ModelPath + ".meta"));

		return metadata.SubAssets.Single(subAsset => subAsset.Type == AssetType.Skeleton).NodeId;
	}

	private ImportedSkeletonAssetFile ReadSkeleton(Guid skeletonId)
	{
		Assert.That(_projectService.TryGetAsset(skeletonId, out var entry), Is.True);

		return SkeletonSerializer.Read(_projectService.GetAbsolutePath(entry.RelativeAssetPath));
	}

	private SkeletonAssetSummary Summary(Guid skeletonId)
	{
		Assert.That(_projectService.TryGetAsset(skeletonId, out var entry), Is.True);

		return entry.GetRequiredSummary<SkeletonAssetSummary>();
	}

	/// <summary>One triangle skinned to the hips, under a skin whose joints are <see cref="Joints"/>, all unrotated.</summary>
	private static string WriteGltf()
	{
		var bytes = new List<byte>();
		var views = new JsonArray();
		var accessors = new JsonArray();

		int Add(float[]? floats, byte[]? raw, int componentType, int count, string type)
		{
			while (bytes.Count % 4 != 0)
			{
				bytes.Add(0);
			}

			var data = raw ?? floats!.SelectMany(BitConverter.GetBytes).ToArray();
			views.Add(new JsonObject
			{
				["buffer"] = 0,
				["byteOffset"] = bytes.Count,
				["byteLength"] = data.Length
			});
			bytes.AddRange(data);
			var accessor = new JsonObject
			{
				["bufferView"] = views.Count - 1,
				["componentType"] = componentType,
				["count"] = count,
				["type"] = type
			};
			accessors.Add(accessor);

			return accessors.Count - 1;
		}

		float[] positions = [0, 0.9f, 0, 0.1f, 1.0f, 0, -0.1f, 1.0f, 0];
		var position = Add(positions, null, 5126, 3, "VEC3");
		accessors[position]!["min"] = new JsonArray(-0.1f, 0.9f, 0);
		accessors[position]!["max"] = new JsonArray(0.1f, 1.0f, 0);
		var joints = Add(null, new byte[12], 5121, 3, "VEC4");
		var weights = Add([1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0], null, 5126, 3, "VEC4");

		var world = new Vector3[Joints.Length];
		var inverseBinds = new List<float>();
		for (var i = 0; i < Joints.Length; i++)
		{
			world[i] = Joints[i].Parent >= 0 ? world[Joints[i].Parent] + Joints[i].Position : Joints[i].Position;
			var inverse = Matrix4x4.CreateTranslation(-world[i]);
			inverseBinds.AddRange(
			[
				inverse.M11, inverse.M12, inverse.M13, inverse.M14,
				inverse.M21, inverse.M22, inverse.M23, inverse.M24,
				inverse.M31, inverse.M32, inverse.M33, inverse.M34,
				inverse.M41, inverse.M42, inverse.M43, inverse.M44
			]);
		}

		var inverseBindAccessor = Add(inverseBinds.ToArray(), null, 5126, Joints.Length, "MAT4");

		// Node 0 is the character root; joints follow at 1 + their index, then the mesh node.
		var nodes = new JsonArray();
		nodes.Add(new JsonObject
		{
			["name"] = "Character",
			["children"] = new JsonArray(1, Joints.Length + 1)
		});
		for (var i = 0; i < Joints.Length; i++)
		{
			var node = new JsonObject
			{
				["name"] = Joints[i].Name,
				["translation"] = new JsonArray(Joints[i].Position.X, Joints[i].Position.Y, Joints[i].Position.Z)
			};
			var children = Enumerable.Range(0, Joints.Length)
				.Where(child => Joints[child].Parent == i)
				.Select(child => (JsonNode)(child + 1))
				.ToArray();
			if (children.Length > 0)
			{
				node["children"] = new JsonArray(children);
			}

			nodes.Add(node);
		}

		nodes.Add(new JsonObject
		{
			["name"] = "Body",
			["mesh"] = 0,
			["skin"] = 0
		});

		var gltf = new JsonObject
		{
			["asset"] = new JsonObject { ["version"] = "2.0" },
			["scene"] = 0,
			["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) }),
			["nodes"] = nodes,
			["meshes"] = new JsonArray(new JsonObject
			{
				["name"] = "Body",
				["primitives"] = new JsonArray(new JsonObject
				{
					["attributes"] = new JsonObject
					{
						["POSITION"] = position,
						["JOINTS_0"] = joints,
						["WEIGHTS_0"] = weights
					}
				})
			}),
			["skins"] = new JsonArray(new JsonObject
			{
				["inverseBindMatrices"] = inverseBindAccessor,
				["joints"] = new JsonArray(Enumerable.Range(1, Joints.Length).Select(index => (JsonNode)index).ToArray()),
				["skeleton"] = 1
			}),
			["accessors"] = accessors,
			["bufferViews"] = views,
			["buffers"] = new JsonArray(new JsonObject
			{
				["uri"] = "data:application/octet-stream;base64," + Convert.ToBase64String(bytes.ToArray()),
				["byteLength"] = bytes.Count
			})
		};

		return gltf.ToJsonString();
	}
}
