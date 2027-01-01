using WolfEngine.Profiling;
using WolfEngine.Rendering.Backend.Metal;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class MetalStageTimestampTests
{
	[Test]
	public void ReusedFragmentCountersDoNotExtendTheFrame()
	{
		var scopes = new List<GpuProfileScope>();
		MetalStageTimestamps.Append(scopes, "Compute", [100_000_000, 104_000_000]);
		MetalStageTimestamps.Append(scopes, null, [105_000_000, 106_000_000, 50_000_000, 51_000_000]);
		var frame = new GpuProfileFrame(1, [new GpuProfilePass("Pass", scopes)]);

		Assert.That(scopes.Select(scope => scope.Name), Is.EqualTo(new[] { "Compute", "Vertex stage" }));
		Assert.That(frame.DurationMs, Is.EqualTo(5));
		Assert.That(frame.ElapsedMs, Is.EqualTo(6));
		Assert.That(frame.UnaccountedMs, Is.EqualTo(1));
	}

	[Test]
	public void FragmentStageCanStartBeforeVertexStageEnds()
	{
		var scopes = new List<GpuProfileScope>();
		MetalStageTimestamps.Append(scopes, null, [1_000_000, 4_000_000, 2_000_000, 6_000_000]);
		var frame = new GpuProfileFrame(1, [new GpuProfilePass("Pass", scopes)]);

		Assert.That(scopes[1].Name, Is.EqualTo("Fragment stage"));
		Assert.That(frame.DurationMs, Is.EqualTo(7));
		Assert.That(frame.ElapsedMs, Is.EqualTo(5));
		Assert.That(frame.UnaccountedMs, Is.Zero);
	}

	[Test]
	public void EmptyOrInvalidSamplesLeaveOtherStagesIntact()
	{
		var scopes = new List<GpuProfileScope>();
		MetalStageTimestamps.Append(scopes, "Empty", [0, 0]);
		MetalStageTimestamps.Append(scopes, "Reversed", [10, 5]);
		MetalStageTimestamps.Append(scopes, null, [20, 25, 0, 0]);
		MetalStageTimestamps.Append(scopes, null, [30, 35, 40, ulong.MaxValue]);

		Assert.That(scopes, Has.Count.EqualTo(2));
		Assert.That(scopes.All(scope => scope.Name == "Vertex stage"), Is.True);
	}
}
