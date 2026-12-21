using System.Numerics;
using System.Text.Json;
using System.Text.Json.Nodes;
using WolfEngine.AssetPipeline;
using WolfEngine.Audio;
using WolfEngine.Editor.Projects;
using WolfEngine.Physics;

namespace WolfEngine.Editor.Tests;

[TestFixture]
public sealed class ComponentFieldRenameMigrationTests
{
	private string _projectRoot = null!;

	[SetUp]
	public void SetUp()
	{
		_projectRoot = Path.Combine(Path.GetTempPath(), "WolfEngineFieldRenameTests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(Path.Combine(_projectRoot, "Assets"));
	}

	[TearDown]
	public void TearDown()
	{
		Directory.Delete(_projectRoot, true);
	}

	[Test]
	public void SavedValuesLoadUnderTheNewNames()
	{
		var path = WriteEntityFile(
			"global.cell.json",
			Component(typeof(AudioSource), """{ "FadeInSeconds": 1.5, "FadeOutSeconds": 2.5 }"""),
			Component(typeof(TerrainComponent), """
				{ "WorldSizeMeters": { "X": 256, "Y": 128 }, "HeightScaleMeters": 90, "ChunkSizeMeters": 32, "LodDistancesMeters": [40, 80] }
				"""),
			Component(typeof(Vehicle), """
				{ "EngineMinRpm": 800, "EngineMaxRpm": 7000, "TransmissionShiftUpRpm": 5000, "TransmissionShiftDownRpm": 2000 }
				"""),
			Component(typeof(WaterBody), """{ "Ocean": { "DirectionDegrees": 45, "DirectionSpreadDegrees": 20 } }"""));

		Assert.That(ComponentFieldRenameMigration.UpgradeProject(_projectRoot), Is.EqualTo(4));

		var audio = Read<AudioSource>(path, 0);
		var terrain = Read<TerrainComponent>(path, 1);
		var vehicle = Read<Vehicle>(path, 2);
		var water = Read<WaterBody>(path, 3);
		Assert.Multiple(() =>
		{
			Assert.That(audio.FadeIn, Is.EqualTo(1.5f));
			Assert.That(audio.FadeOut, Is.EqualTo(2.5f));
			Assert.That(terrain.WorldSize, Is.EqualTo(new Vector2(256.0f, 128.0f)));
			Assert.That(terrain.HeightScale, Is.EqualTo(90.0f));
			Assert.That(terrain.ChunkSize, Is.EqualTo(32.0f));
			Assert.That(terrain.LodDistances, Is.EqualTo(new[] { 40.0f, 80.0f }));
			Assert.That(vehicle.EngineMinSpeed, Is.EqualTo(800.0f));
			Assert.That(vehicle.EngineMaxSpeed, Is.EqualTo(7000.0f));
			Assert.That(vehicle.TransmissionShiftUpEngineSpeed, Is.EqualTo(5000.0f));
			Assert.That(vehicle.TransmissionShiftDownEngineSpeed, Is.EqualTo(2000.0f));
			Assert.That(water.Ocean.Direction, Is.EqualTo(45.0f));
			Assert.That(water.Ocean.DirectionSpread, Is.EqualTo(20.0f));
		});
	}

	[Test]
	public void APrefabIsMigratedOnceAndKeepsItsPropertyOrder()
	{
		var path = WriteEntityFile(
			"Speaker.prefab.json",
			Component(typeof(AudioSource), """{ "Loop": true, "FadeInSeconds": 1, "Priority": 3 }"""));

		Assert.That(ComponentFieldRenameMigration.UpgradeProject(_projectRoot), Is.EqualTo(1));
		var migrated = File.ReadAllText(path);

		Assert.That(Data(path, 0).Select(pair => pair.Key), Is.EqualTo(new[] { "Loop", "FadeIn", "Priority" }));
		Assert.That(ComponentFieldRenameMigration.UpgradeProject(_projectRoot), Is.Zero);
		Assert.That(File.ReadAllText(path), Is.EqualTo(migrated));
	}

	[Test]
	public void AGameComponentWithTheSameFieldNameIsLeftAlone()
	{
		var path = WriteEntityFile(
			"global.cell.json",
			"""{ "Type": "Game.MusicZone, Game", "Data": { "FadeOutSeconds": 4 } }""");
		var original = File.ReadAllText(path);

		Assert.That(ComponentFieldRenameMigration.UpgradeProject(_projectRoot), Is.Zero);
		Assert.That(File.ReadAllText(path), Is.EqualTo(original));
	}

	private string WriteEntityFile(string name, params string[] components)
	{
		var path = Path.Combine(_projectRoot, "Assets", name);
		File.WriteAllText(path, $$"""{ "Entities": [ { "Components": [ {{string.Join(",", components)}} ] } ] }""");

		return path;
	}

	private static string Component(Type type, string data)
	{
		return $$"""{ "Type": "{{type.AssemblyQualifiedName}}", "Data": {{data}} }""";
	}

	private static JsonObject Data(string path, int component)
	{
		var root = JsonNode.Parse(File.ReadAllText(path))!;

		return (JsonObject)root["Entities"]![0]!["Components"]![component]!["Data"]!;
	}

	private static T Read<T>(string path, int component)
	{
		return Data(path, component).Deserialize<T>(AssetJson.SerializerOptions)!;
	}
}
