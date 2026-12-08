using System.Runtime.CompilerServices;
using WolfEngine.Rendering;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class PackedRangeAllocatorTests
{
	[Test]
	public void ReleasedRanges_AreReusedAndMergeWithTheirNeighbours()
	{
		var ranges = new PackedRangeAllocator();
		var first = ranges.Allocate(48);
		var second = ranges.Allocate(96);
		var third = ranges.Allocate(48);
		ranges.Allocate(48);

		ranges.Release(first, 48);
		ranges.Release(third, 48);
		ranges.Release(second, 96);

		Assert.That(ranges.Allocate(192), Is.EqualTo(first));
		Assert.That(ranges.EndBytes, Is.EqualTo(240));
		Assert.That(ranges.FreeBytes, Is.Zero);
	}

	[Test]
	public void AnAllocation_TakesTheTightestFit()
	{
		var ranges = new PackedRangeAllocator();
		var large = ranges.Allocate(480);
		ranges.Allocate(48);
		var small = ranges.Allocate(96);
		ranges.Allocate(48);
		ranges.Release(large, 480);
		ranges.Release(small, 96);

		Assert.That(ranges.Allocate(48), Is.EqualTo(small));
		Assert.That(ranges.Allocate(480), Is.EqualTo(large));
	}

	[Test]
	public void ReleasingEverything_ShrinksToNothing()
	{
		var ranges = new PackedRangeAllocator();
		var offsets = Enumerable.Range(0, 10).Select(_ => ranges.Allocate(48)).ToArray();

		foreach (var index in new[] { 9, 0, 4, 2, 3, 8, 1, 7, 5, 6 })
		{
			ranges.Release(offsets[index], 48);
		}

		Assert.That(ranges.EndBytes, Is.Zero);
		Assert.That(ranges.FreeBytes, Is.Zero);
	}

	[Test]
	public void RandomUse_NeverOverlaps()
	{
		var random = new Random(1);
		var ranges = new PackedRangeAllocator();
		var used = new List<(ulong Offset, ulong Size)>();
		for (var i = 0; i < 2000; i++)
		{
			if (used.Count > 0 && random.Next(2) == 0)
			{
				var index = random.Next(used.Count);
				ranges.Release(used[index].Offset, used[index].Size);
				used.RemoveAt(index);

				continue;
			}

			var size = (ulong)random.Next(1, 20) * 48;
			var offset = ranges.Allocate(size);
			Assert.That(used.Any(range => offset < range.Offset + range.Size && range.Offset < offset + size), Is.False);
			Assert.That(offset + size, Is.LessThanOrEqualTo(ranges.EndBytes));
			Assert.That(offset % 48, Is.Zero);
			used.Add((offset, size));
		}

		Assert.That(ranges.EndBytes - ranges.FreeBytes, Is.EqualTo((ulong)used.Sum(range => (long)range.Size)));
	}

	[Test]
	public void WeaklyOwnedResources_HandOverWhatACollectedOwnerLeaves()
	{
		var resources = new WeaklyOwnedResources<object, string>();
		var kept = new object();
		resources.Set(kept, "replaced");
		resources.Set(kept, "kept");
		AddUnused(resources);
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();

		Assert.That(resources.TakeOrphans(), Is.EqualTo(new[] { "orphan" }));
		Assert.That(resources.TakeOrphans(), Is.Empty);
		Assert.That(resources.Remove(kept, out var remaining), Is.True);
		Assert.That(remaining, Is.EqualTo("kept"));
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static void AddUnused(WeaklyOwnedResources<object, string> resources)
	{
		resources.Set(new object(), "orphan");
	}
}
