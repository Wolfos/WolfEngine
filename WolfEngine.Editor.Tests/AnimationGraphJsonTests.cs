using System.Text.Json;
using WolfEngine.Animation;
using WolfEngine.AssetPipeline;

namespace WolfEngine.Editor.Tests;

/// <summary>The editor writes animation graphs with <see cref="AnimationAssetJson"/>, and the runtime reads them back.</summary>
[TestFixture]
public sealed class AnimationGraphJsonTests
{
	[Test]
	public void TriggerParameters_RoundTripThroughTheEditorAndRuntimeSerializers()
	{
		var graph = new AnimationGraph { Parameters = [new() { Name = "Attack", Type = AnimationParameterType.Trigger }] };
		var runtimeJson = JsonSerializer.Serialize(graph, EngineJsonContext.Default.AnimationGraph);
		var editorJson = JsonSerializer.Serialize(graph, AnimationAssetJson.Options);

		Assert.Multiple(() =>
		{
			Assert.That(runtimeJson, Does.Contain("\"Trigger\""));
			Assert.That(JsonSerializer.Deserialize(editorJson, EngineJsonContext.Default.AnimationGraph)!.Parameters.Single().Type, Is.EqualTo(AnimationParameterType.Trigger));
			Assert.That(JsonSerializer.Deserialize<AnimationGraph>(runtimeJson, AnimationAssetJson.Options)!.Parameters.Single().Type, Is.EqualTo(AnimationParameterType.Trigger));
		});
	}

	[Test]
	public void SyncRate_RoundTrips_AndGraphsWrittenWithoutItKeepSpeedMatchedLocomotion()
	{
		var node = new AnimationNode { Kind = AnimationNodeKind.Locomotion1D, SyncRate = AnimationSyncRate.BlendedLength };
		var graph = new AnimationGraph { Nodes = [node] };
		var runtimeJson = JsonSerializer.Serialize(graph, EngineJsonContext.Default.AnimationGraph);
		var editorJson = JsonSerializer.Serialize(graph, AnimationAssetJson.Options);
		const string olderJson = """
			{
				"Version": 2,
				"Parameters": [ { "Name": "Speed", "Type": "Float", "Default": 0 } ],
				"Nodes": [ { "Id": "8d0f6c5e-2a1b-4c3d-9e8f-0a1b2c3d4e5f", "Kind": "Locomotion1D", "Parameter": "Speed", "Thresholds": [ 0, 2 ] } ],
				"Output": "8d0f6c5e-2a1b-4c3d-9e8f-0a1b2c3d4e5f",
				"Layout": []
			}
			""";

		Assert.Multiple(() =>
		{
			Assert.That(runtimeJson, Does.Contain("\"BlendedLength\""));
			Assert.That(JsonSerializer.Deserialize(editorJson, EngineJsonContext.Default.AnimationGraph)!.Nodes.Single().SyncRate, Is.EqualTo(AnimationSyncRate.BlendedLength));
			Assert.That(JsonSerializer.Deserialize<AnimationGraph>(runtimeJson, AnimationAssetJson.Options)!.Nodes.Single().SyncRate, Is.EqualTo(AnimationSyncRate.BlendedLength));
			Assert.That(JsonSerializer.Deserialize(olderJson, EngineJsonContext.Default.AnimationGraph)!.Nodes.Single().SyncRate, Is.EqualTo(AnimationSyncRate.MatchSpeed));
			Assert.That(JsonSerializer.Deserialize<AnimationGraph>(olderJson, AnimationAssetJson.Options)!.Nodes.Single().SyncRate, Is.EqualTo(AnimationSyncRate.MatchSpeed));
		});
	}
}
