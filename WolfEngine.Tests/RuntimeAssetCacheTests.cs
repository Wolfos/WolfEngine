using System.Runtime.CompilerServices;
using WolfEngine.Runtime;

namespace WolfEngine.Tests;

[TestFixture]
public sealed class RuntimeAssetCacheTests
{
	private static readonly RuntimeAssetKey Key = new(Guid.NewGuid(), typeof(object));

	[Test]
	public void AnAssetNobodyHeld_StaysLoaded()
	{
		var cache = new RuntimeAssetCache();
		var loaded = Load(cache);

		Collect();

		Assert.That(IsAlive(loaded), Is.True);
	}

	[Test]
	public void AnAsset_GoesOnceItsLastHoldEndsAndNothingUsesIt()
	{
		var cache = new RuntimeAssetCache();
		cache.Hold([Key]);
		cache.Hold([Key]);
		var loaded = Load(cache);

		cache.Release([Key]);
		Collect();
		Assert.That(IsAlive(loaded), Is.True, "Another cell still holds it.");

		cache.Release([Key]);
		Collect();
		Assert.That(IsAlive(loaded), Is.False);
	}

	[Test]
	public void AnAssetStillInUse_IsFoundAgainInsteadOfLoadedTwice()
	{
		var cache = new RuntimeAssetCache();
		cache.Hold([Key]);
		var inUse = cache.GetOrLoad(Key, _ => new object());
		cache.Release([Key]);
		Collect();

		var again = cache.GetOrLoad(Key, _ => new object());

		Assert.That(again, Is.SameAs(inUse));
	}

	[Test]
	public void ThreadsThatWantTheSameAsset_ShareOneLoad()
	{
		var cache = new RuntimeAssetCache();
		var loads = 0;
		var results = new object?[8];

		Parallel.For(0, results.Length, i =>
		{
			results[i] = cache.GetOrLoad(Key, _ =>
			{
				Interlocked.Increment(ref loads);
				Thread.Sleep(20);

				return new object();
			});
		});

		Assert.That(loads, Is.EqualTo(1));
		Assert.That(results.Distinct().Count(), Is.EqualTo(1));
	}

	[Test]
	public void AFailedLoad_CanBeTriedAgain()
	{
		var cache = new RuntimeAssetCache();
		Assert.Throws<InvalidDataException>(() => cache.GetOrLoad(Key, _ => throw new InvalidDataException()));

		Assert.That(cache.GetOrLoad(Key, _ => "loaded"), Is.EqualTo("loaded"));
	}

	[Test]
	public void AnAssetThatRefersToItself_FailsInsteadOfWaitingForever()
	{
		var cache = new RuntimeAssetCache();

		Assert.Throws<InvalidOperationException>(() =>
			cache.GetOrLoad(Key, key => cache.GetOrLoad(key, _ => new object())));
	}

	// Not inlined, so that no local of the test keeps the asset alive.
	[MethodImpl(MethodImplOptions.NoInlining)]
	private static WeakReference<object> Load(RuntimeAssetCache cache)
	{
		return new WeakReference<object>(cache.GetOrLoad(Key, _ => new object())!);
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static bool IsAlive(WeakReference<object> asset)
	{
		return asset.TryGetTarget(out _);
	}

	private static void Collect()
	{
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
	}
}
