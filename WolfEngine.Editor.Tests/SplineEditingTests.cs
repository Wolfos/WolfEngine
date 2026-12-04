using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using NSubstitute;
using WolfEngine.AssetPipeline;
using WolfEngine.ECS;
using WolfEngine.Editor.Projects;
using WolfEngine.Editor.UI;
using WolfEngine.Rendering;

namespace WolfEngine.Editor.Tests;

/// <summary>
/// The spline tool's edits through scene authoring with the real undo history, and the migration of water bodies saved
/// with their own points.
/// </summary>
[TestFixture]
public sealed class SplineEditingTests
{
	private EditorScene _scene = null!;
	private EditorUndoRedoService _history = null!;
	private SceneAuthoringService _authoring = null!;

	[SetUp]
	public void SetUp()
	{
		_scene = new EditorScene();
		var interactionState = new EditorInteractionState();
		var workspace = Substitute.For<IEditorSceneWorkspace>();
		workspace.CurrentScene.Returns(_ => _scene);
		var snapshotService = new EditorSceneSnapshotService(CreateTypeResolver());
		_history = new EditorUndoRedoService(
			workspace,
			interactionState,
			snapshotService,
			Substitute.For<IEditorAssetSnapshotService>(),
			Substitute.For<ITerrainAssetPersistenceService>(),
			Substitute.For<IEditorPlaySession>());
		var projectService = Substitute.For<IEditorProjectService>();
		projectService.CurrentAssetCatalog.Returns(Substitute.For<IAssetCatalog>());
		_authoring = new SceneAuthoringService(
			snapshotService,
			_history,
			interactionState,
			projectService,
			Substitute.For<IProjectAssetPipelineService>());
	}

	[Test]
	public void GizmoDrag_MovesOnePointAndUndoRestoresIt()
	{
		var entity = CreateRiver(Matrix4x4.CreateTranslation(new Vector3(10.0f, 0.0f, 0.0f)));
		var original = _scene.World.GetComponent<Spline>(entity).Points;
		var target = new SplinePointGizmoTarget(_scene, entity, 1, _authoring);

		target.BeginEdit();
		target.SetWorldPosition(0, new Vector3(11.0f, 4.0f, 10.0f));
		target.SetWorldPosition(0, new Vector3(12.0f, 3.0f, 10.0f));
		target.EndEdit(commit: true);

		var moved = _scene.World.GetComponent<Spline>(entity).Points;
		Assert.Multiple(() =>
		{
			Assert.That(moved[1], Is.EqualTo(new Vector3(2.0f, 3.0f, 10.0f)));
			Assert.That(moved[0], Is.EqualTo(new Vector3(0.0f, 5.0f, 0.0f)));
			Assert.That(original[1], Is.EqualTo(new Vector3(0.0f, 4.0f, 10.0f)), "The drag must not change the array undo keeps.");
		});

		Assert.That(_history.Undo(), Is.True);
		Assert.That(_scene.World.GetComponent<Spline>(entity).Points[1], Is.EqualTo(new Vector3(0.0f, 4.0f, 10.0f)));
		Assert.That(_history.CanUndo, Is.False, "A drag is one undo step.");
		Assert.That(_history.Redo(), Is.True);
		Assert.That(_scene.World.GetComponent<Spline>(entity).Points[1], Is.EqualTo(new Vector3(2.0f, 3.0f, 10.0f)));
	}

	[Test]
	public void InsertAndDelete_KeepChannelsInStepAndUndo()
	{
		var entity = CreateRiver(Matrix4x4.Identity);

		var inserted = SplineEditing.InsertPoint(_authoring, _scene, entity, 1, 0.5f);

		var spline = _scene.World.GetComponent<Spline>(entity);
		Assert.Multiple(() =>
		{
			Assert.That(inserted, Is.EqualTo(2));
			Assert.That(spline.PointCount, Is.EqualTo(4));
			Assert.That(spline.GetChannelValues(WaterBody.WidthChannel), Is.EqualTo(new[] { 2.0f, 4.0f, 5.0f, 6.0f }));
			Assert.That(spline.Channels.All(channel => channel.Values.Length == 4), Is.True);
		});

		Assert.That(SplineEditing.RemovePoint(_authoring, _scene, entity, 0), Is.True);
		Assert.That(_scene.World.GetComponent<Spline>(entity).GetChannelValues(WaterBody.WidthChannel), Is.EqualTo(new[] { 4.0f, 5.0f, 6.0f }));

		Assert.That(_history.Undo(), Is.True);
		Assert.That(_scene.World.GetComponent<Spline>(entity).PointCount, Is.EqualTo(4));
		Assert.That(_history.Undo(), Is.True);
		Assert.That(_scene.World.GetComponent<Spline>(entity).GetChannelValues(WaterBody.WidthChannel), Is.EqualTo(new[] { 2.0f, 4.0f, 6.0f }));
	}

	[Test]
	public void RemovePoint_RefusesToLeaveTooFewPoints()
	{
		var entity = CreateRiver(Matrix4x4.Identity);
		Assert.That(SplineEditing.RemovePoint(_authoring, _scene, entity, 0), Is.True);

		Assert.That(SplineEditing.RemovePoint(_authoring, _scene, entity, 0), Is.False);
		Assert.That(_scene.World.GetComponent<Spline>(entity).PointCount, Is.EqualTo(2));
	}

	[Test]
	public void SetChannelValue_IsOneUndoStep()
	{
		var entity = CreateRiver(Matrix4x4.Identity);

		Assert.That(SplineEditing.SetChannelValue(_authoring, _scene, entity, WaterBody.FoamChannel, 2, 0.75f), Is.True);

		Assert.That(_scene.World.GetComponent<Spline>(entity).GetChannelValue(WaterBody.FoamChannel, 2, -1.0f), Is.EqualTo(0.75f));
		Assert.That(_history.Undo(), Is.True);
		Assert.That(_scene.World.GetComponent<Spline>(entity).GetChannelValue(WaterBody.FoamChannel, 2, -1.0f), Is.EqualTo(0.0f));
	}

	[Test]
	public void MovePoint_KeepsALakeOutlineFlat()
	{
		var entity = _scene.World.CreateEntity("Lake", Matrix4x4.CreateTranslation(0.0f, 30.0f, 0.0f));
		var corners = new[] { Vector3.Zero, new Vector3(10.0f, 0.0f, 0.0f), new Vector3(10.0f, 0.0f, 10.0f) }
			.Select(position => new WaterBodyPoint { Position = position })
			.ToArray();
		_scene.World.AddComponent(entity, WaterBody.CreateSpline(WaterBodyKind.Lake, corners));
		_scene.World.AddComponent(entity, new WaterBody { Kind = WaterBodyKind.Lake });
		new TransformSystem().PreRender(0.0f, _scene.World);

		Assert.That(SplineEditing.MovePoint(_authoring, _scene, entity, 1, new Vector3(12.0f, 45.0f, -2.0f)), Is.True);

		Assert.That(_scene.World.GetComponent<Spline>(entity).Points[1], Is.EqualTo(new Vector3(12.0f, 0.0f, -2.0f)));
	}

	[Test]
	public void Migration_MovesLegacyPointsOntoASplineOnce()
	{
		var cell = JsonNode.Parse(LegacyCell)!;

		var migrated = WaterSplineMigration.UpgradeNode(cell);
		var again = WaterSplineMigration.UpgradeNode(cell);

		var river = (JsonArray)cell["Entities"]![0]!["Components"]!;
		var lake = (JsonArray)cell["Entities"]![1]!["Components"]!;
		var ocean = (JsonArray)cell["Entities"]![2]!["Components"]!;
		var riverSpline = ReadSpline(river);
		var lakeSpline = ReadSpline(lake);
		Assert.Multiple(() =>
		{
			Assert.That(migrated, Is.EqualTo(3));
			Assert.That(again, Is.EqualTo(0));
			Assert.That(river[0]!["Data"]!.AsObject().ContainsKey("Points"), Is.False);
			Assert.That(river[0]!["Data"]!["Kind"]!.GetValue<string>(), Is.EqualTo("River"));
			Assert.That(riverSpline.Closed, Is.False);
			Assert.That(riverSpline.Interpolation, Is.EqualTo(SplineInterpolation.CatmullRom));
			Assert.That(riverSpline.Points, Is.EqualTo(new[] { new Vector3(1.0f, 2.0f, 3.0f), new Vector3(1.5f, 1.0f, 13.25f) }));
			Assert.That(riverSpline.GetChannelValues(WaterBody.WidthChannel), Is.EqualTo(new[] { 3.5f, 4.0f }));
			Assert.That(riverSpline.GetChannelValues(WaterBody.FlowSpeedChannel), Is.EqualTo(new[] { 0.8726001f, 1.0f }));
			Assert.That(riverSpline.GetChannelValues(WaterBody.FoamChannel), Is.EqualTo(new[] { 0.25f, 0.0f }));
			Assert.That(lakeSpline.Closed, Is.True);
			Assert.That(lakeSpline.Interpolation, Is.EqualTo(SplineInterpolation.Linear));
			Assert.That(lakeSpline.PointCount, Is.EqualTo(3));
			Assert.That(ocean, Has.Count.EqualTo(1), "An ocean has no points and gets no spline.");
			Assert.That(ocean[0]!["Data"]!.AsObject().ContainsKey("Points"), Is.False);
		});
	}

	private Entity CreateRiver(Matrix4x4 localToWorld)
	{
		var entity = _scene.World.CreateEntity("River", localToWorld);
		var points = new[]
		{
			new WaterBodyPoint { Position = new Vector3(0.0f, 5.0f, 0.0f), Width = 2.0f },
			new WaterBodyPoint { Position = new Vector3(0.0f, 4.0f, 10.0f), Width = 4.0f },
			new WaterBodyPoint { Position = new Vector3(0.0f, 3.0f, 20.0f), Width = 6.0f }
		};
		_scene.World.AddComponent(entity, WaterBody.CreateSpline(WaterBodyKind.River, points));
		_scene.World.AddComponent(entity, new WaterBody());
		new TransformSystem().PreRender(0.0f, _scene.World);

		return entity;
	}

	private static Spline ReadSpline(JsonArray components)
	{
		var spline = components.Single(component => component!["Type"]!.GetValue<string>().StartsWith("WolfEngine.Spline,", StringComparison.Ordinal));

		return spline!["Data"].Deserialize<Spline>(AssetJson.SerializerOptions);
	}

	private const string LegacyCell = """
	{
		"Version": 1,
		"Entities": [
			{
				"Name": "River",
				"Components": [
					{
						"Type": "WolfEngine.WaterBody, WolfEngine, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
						"TypeId": "WolfEngine.WaterBody, WolfEngine, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
						"Data": {
							"IsValid": true,
							"Enabled": true,
							"Kind": "River",
							"Material": { "NodeId": "6e3e5e92-12f0-44e4-9873-e19381f16317" },
							"Points": [
								{ "Position": { "X": 1, "Y": 2, "Z": 3 }, "Width": 3.5, "FlowSpeed": 0.8726001, "Foam": 0.25 },
								{ "Position": { "X": 1.5, "Y": 1, "Z": 13.25 }, "Width": 4, "FlowSpeed": 1, "Foam": 0 }
							]
						}
					}
				]
			},
			{
				"Name": "Lake",
				"Components": [
					{
						"Type": "WolfEngine.WaterBody, WolfEngine, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
						"TypeId": "WolfEngine.WaterBody, WolfEngine, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
						"Data": {
							"Kind": "Lake",
							"Points": [
								{ "Position": { "X": 0, "Y": 0, "Z": 0 }, "Width": 4, "FlowSpeed": 1, "Foam": 0 },
								{ "Position": { "X": 10, "Y": 0, "Z": 0 }, "Width": 4, "FlowSpeed": 1, "Foam": 0 },
								{ "Position": { "X": 10, "Y": 0, "Z": 10 }, "Width": 4, "FlowSpeed": 1, "Foam": 0 }
							]
						}
					}
				]
			},
			{
				"Name": "Sea",
				"Components": [
					{
						"Type": "WolfEngine.WaterBody, WolfEngine, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
						"TypeId": "WolfEngine.WaterBody, WolfEngine, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null",
						"Data": { "Kind": "Ocean", "Points": [] }
					}
				]
			}
		]
	}
	""";

	private static IProjectTypeResolver CreateTypeResolver()
	{
		var resolver = Substitute.For<IProjectTypeResolver>();
		resolver.GetTypeName(Arg.Any<Type>()).Returns(call => call.Arg<Type>().AssemblyQualifiedName);
		resolver.GetStableTypeId(Arg.Any<Type>()).Returns(call => call.Arg<Type>().FullName);
		resolver.TryResolveType(Arg.Any<string>(), out Arg.Any<Type>())
			.Returns(call =>
			{
				var type = Type.GetType(call.ArgAt<string>(0));
				call[1] = type;
				return type is not null;
			});
		resolver.TryResolveStableTypeId(Arg.Any<string>(), out Arg.Any<Type>())
			.Returns(call =>
			{
				var type = AppDomain.CurrentDomain.GetAssemblies()
					.Select(assembly => assembly.GetType(call.ArgAt<string>(0)))
					.FirstOrDefault(candidate => candidate is not null);
				call[1] = type;
				return type is not null;
			});

		return resolver;
	}
}
