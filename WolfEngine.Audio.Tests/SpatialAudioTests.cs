using System.Numerics;
using WolfEngine.ECS;

namespace WolfEngine.Audio.Tests;

public sealed class SpatialAudioTests
{
	private const float Tolerance = 1e-4f;

	private static readonly AudioListenerState ListenerAtOrigin = AudioListenerState.Origin;

	[TestCase(0.5f, 1.0f)]
	[TestCase(2.0f, 1.0f)]
	[TestCase(4.0f, 0.5f)]
	[TestCase(8.0f, 0.25f)]
	[TestCase(50.0f, 0.04f)]
	[TestCase(1000.0f, 0.04f)]
	public void Logarithmic_IsFullWithinMinDistanceThenInverseUntilMaxDistance(float distance, float expected)
	{
		var settings = Settings(AudioRolloffMode.Logarithmic, 2.0f, 50.0f);

		Assert.That(AudioSpatializer.EvaluateRolloff(distance, settings), Is.EqualTo(expected).Within(Tolerance));
	}

	[TestCase(1.0f, 1.0f)]
	[TestCase(6.0f, 0.5f)]
	[TestCase(11.0f, 0.0f)]
	[TestCase(100.0f, 0.0f)]
	public void Linear_FallsToSilenceAtMaxDistance(float distance, float expected)
	{
		var settings = Settings(AudioRolloffMode.Linear, 1.0f, 11.0f);

		Assert.That(AudioSpatializer.EvaluateRolloff(distance, settings), Is.EqualTo(expected).Within(Tolerance));
	}

	[TestCase(0.0f, 1.0f)]
	[TestCase(25.0f, 0.75f)]
	[TestCase(50.0f, 0.5f)]
	[TestCase(75.0f, 0.25f)]
	[TestCase(500.0f, 0.0f)]
	public void Custom_InterpolatesKeysAsAFractionOfMaxDistance(float distance, float expected)
	{
		var settings = Settings(AudioRolloffMode.Custom, 1.0f, 100.0f);
		// Out of order on purpose: authored curves need not be sorted.
		settings.CustomRolloff =
		[
			new AudioRolloffKey(1.0f, 0.0f),
			new AudioRolloffKey(0.0f, 1.0f),
			new AudioRolloffKey(0.5f, 0.5f)
		];

		Assert.That(AudioSpatializer.EvaluateRolloff(distance, settings), Is.EqualTo(expected).Within(Tolerance));
	}

	[Test]
	public void Custom_WithoutKeysDoesNotAttenuate()
	{
		var settings = Settings(AudioRolloffMode.Custom, 1.0f, 100.0f);

		Assert.That(AudioSpatializer.EvaluateRolloff(80.0f, settings), Is.EqualTo(1.0f));
	}

	[Test]
	public void SpatialBlend_MixesTowardsUnattenuatedCentredSound()
	{
		var settings = Settings(AudioRolloffMode.Linear, 1.0f, 11.0f);
		var source = new Vector3(6.0f, 0.0f, 0.0f);

		settings.SpatialBlend = 0.0f;
		var flat = AudioSpatializer.Compute(source, Vector3.Zero, settings, ListenerAtOrigin);
		settings.SpatialBlend = 0.5f;
		var half = AudioSpatializer.Compute(source, Vector3.Zero, settings, ListenerAtOrigin);
		settings.SpatialBlend = 1.0f;
		var full = AudioSpatializer.Compute(source, Vector3.Zero, settings, ListenerAtOrigin);

		Assert.Multiple(() =>
		{
			Assert.That(flat.Gain, Is.EqualTo(1.0f).Within(Tolerance));
			Assert.That(flat.Pan, Is.EqualTo(0.0f).Within(Tolerance));
			Assert.That(half.Gain, Is.EqualTo(0.75f).Within(Tolerance));
			Assert.That(half.Pan, Is.EqualTo(0.5f).Within(Tolerance));
			Assert.That(full.Gain, Is.EqualTo(0.5f).Within(Tolerance));
			Assert.That(full.Pan, Is.EqualTo(1.0f).Within(Tolerance));
			Assert.That(full.Distance, Is.EqualTo(6.0f).Within(Tolerance));
		});
	}

	[Test]
	public void Pan_IsRelativeToTheListenersFacing()
	{
		// +X is the listener's right and +Z forward.
		var turnedAround = new AudioListenerState(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI), Vector3.Zero);
		var facingRight = new AudioListenerState(Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f), Vector3.Zero);
		var listenerToTheLeft = new AudioListenerState(new Vector3(-5.0f, 0.0f, 0.0f), Quaternion.Identity, Vector3.Zero);

		Assert.Multiple(() =>
		{
			Assert.That(AudioSpatializer.ComputePan(new Vector3(3.0f, 0.0f, 0.0f), ListenerAtOrigin), Is.EqualTo(1.0f).Within(Tolerance));
			Assert.That(AudioSpatializer.ComputePan(new Vector3(-3.0f, 0.0f, 0.0f), ListenerAtOrigin), Is.EqualTo(-1.0f).Within(Tolerance));
			Assert.That(AudioSpatializer.ComputePan(new Vector3(0.0f, 0.0f, 3.0f), ListenerAtOrigin), Is.EqualTo(0.0f).Within(Tolerance));
			Assert.That(AudioSpatializer.ComputePan(new Vector3(3.0f, 0.0f, 3.0f), ListenerAtOrigin), Is.EqualTo(MathF.Sqrt(0.5f)).Within(Tolerance));
			Assert.That(AudioSpatializer.ComputePan(new Vector3(3.0f, 0.0f, 0.0f), turnedAround), Is.EqualTo(-1.0f).Within(Tolerance));
			// Turned to face +X, a source at +Z is on the left.
			Assert.That(AudioSpatializer.ComputePan(new Vector3(0.0f, 0.0f, 3.0f), facingRight), Is.EqualTo(-1.0f).Within(Tolerance));
			Assert.That(AudioSpatializer.ComputePan(Vector3.Zero, listenerToTheLeft), Is.EqualTo(1.0f).Within(Tolerance));
			Assert.That(AudioSpatializer.ComputePan(Vector3.Zero, ListenerAtOrigin), Is.EqualTo(0.0f));
		});
	}

	[Test]
	public void Doppler_RaisesPitchWhileClosingInAndLowersItWhileSeparating()
	{
		var source = new Vector3(0.0f, 0.0f, 100.0f);
		var approaching = new Vector3(0.0f, 0.0f, -34.3f);
		var listenerApproaching = new AudioListenerState(Vector3.Zero, Quaternion.Identity, new Vector3(0.0f, 0.0f, 34.3f));

		Assert.Multiple(() =>
		{
			Assert.That(AudioSpatializer.ComputeDopplerFactor(source, approaching, ListenerAtOrigin, 1.0f), Is.EqualTo(343.0f / (343.0f - 34.3f)).Within(Tolerance));
			Assert.That(AudioSpatializer.ComputeDopplerFactor(source, -approaching, ListenerAtOrigin, 1.0f), Is.EqualTo(343.0f / (343.0f + 34.3f)).Within(Tolerance));
			Assert.That(AudioSpatializer.ComputeDopplerFactor(source, Vector3.Zero, listenerApproaching, 1.0f), Is.EqualTo((343.0f + 34.3f) / 343.0f).Within(Tolerance));
			Assert.That(AudioSpatializer.ComputeDopplerFactor(source, approaching, ListenerAtOrigin, 0.0f), Is.EqualTo(1.0f));
			Assert.That(AudioSpatializer.ComputeDopplerFactor(source, new Vector3(0.0f, 0.0f, -10000.0f), ListenerAtOrigin, 1.0f), Is.LessThanOrEqualTo(AudioSpatializer.MaximumPitchFactor));
		});
	}

	[Test]
	public async Task Service_MixesPositionalVoicesFromTheListener()
	{
		var backend = new FakeBackend();
		using var service = new AudioService(new TestContentProvider(), 8, () => backend);
		var settings = Settings(AudioRolloffMode.Linear, 1.0f, 11.0f);
		var handle = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions
		{
			Volume = 0.8f,
			Loop = true,
			Spatial = settings,
			Position = new Vector3(6.0f, 0.0f, 0.0f)
		});
		await AudioTestDoubles.Eventually(() => backend.VoiceCount == 1);
		var voice = backend.Voice(0);

		Assert.Multiple(() =>
		{
			Assert.That(voice.Volume, Is.EqualTo(0.4f).Within(Tolerance), "half way along a linear rolloff");
			Assert.That(voice.Pan, Is.EqualTo(1.0f).Within(Tolerance), "the source is on the listener's right");
		});

		service.SetListener(new AudioListenerState(new Vector3(12.0f, 0.0f, 0.0f), Quaternion.Identity, Vector3.Zero));
		await AudioTestDoubles.Eventually(() => MathF.Abs(voice.Pan + 1.0f) < Tolerance);
		service.SetEmitter(handle, new Vector3(12.0f, 0.0f, 1.0f), Vector3.Zero);
		await AudioTestDoubles.Eventually(() => MathF.Abs(voice.Volume - 0.8f) < Tolerance);

		Assert.That(service.TryGetVoiceState(handle, out var state), Is.True);
		Assert.Multiple(() =>
		{
			Assert.That(state.IsSpatial, Is.True);
			Assert.That(state.Distance, Is.EqualTo(1.0f).Within(Tolerance));
			Assert.That(state.SpatialGain, Is.EqualTo(1.0f).Within(Tolerance));
			Assert.That(state.EffectiveVolume, Is.EqualTo(0.8f).Within(Tolerance));
			Assert.That(state.Pan, Is.EqualTo(0.0f).Within(Tolerance), "straight ahead");
		});
	}

	[Test]
	public async Task Service_RoutesSoundsToTheirBus()
	{
		var backend = new FakeBackend();
		using var service = new AudioService(new TestContentProvider(), 8, () => backend);
		var ambient = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions { Bus = AudioBus.Ambient, Loop = true });
		var sfx = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions { Loop = true });
		await AudioTestDoubles.Eventually(() => service.IsPlaying(ambient) && service.IsPlaying(sfx));
		service.SetBusVolume(AudioBus.Ambient, 0.3f);
		service.StopBus(AudioBus.Ambient);
		await AudioTestDoubles.Eventually(() => service.IsPlaying(ambient) == false);

		Assert.Multiple(() =>
		{
			Assert.That(backend.Voice(0).Bus, Is.EqualTo(AudioBus.Ambient));
			Assert.That(backend.Voice(1).Bus, Is.EqualTo(AudioBus.Sfx));
			Assert.That(backend.GetBusVolume(AudioBus.Ambient), Is.EqualTo(0.3f));
			Assert.That(backend.Voice(0).Disposed, Is.True);
			Assert.That(service.IsPlaying(sfx), Is.True, "stopping one bus leaves the others playing");
		});
	}

	[Test]
	public async Task Service_GamePausePausesOnlyWorldSounds()
	{
		var backend = new FakeBackend();
		using var service = new AudioService(new TestContentProvider(), 8, () => backend);
		var world = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions { Loop = true, PausesWithGame = true });
		var menu = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions { Loop = true });
		await AudioTestDoubles.Eventually(() => service.IsPlaying(world) && service.IsPlaying(menu));

		service.SetGamePaused(true);
		await AudioTestDoubles.Eventually(() => service.IsPlaying(world) == false);
		Assert.That(service.IsPlaying(menu), Is.True);

		// A world sound started during the pause waits for it to end.
		var late = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions { Loop = true, PausesWithGame = true });
		await AudioTestDoubles.Eventually(() => backend.VoiceCount == 3);
		Assert.That(service.TryGetVoiceState(late, out var lateState) && lateState.IsPaused, Is.True);

		service.SetGamePaused(false);
		await AudioTestDoubles.Eventually(() => service.IsPlaying(world) && service.IsPlaying(late));
	}

	[Test]
	public async Task Service_ResumeAllLeavesVoicesPausedForOtherReasons()
	{
		var backend = new FakeBackend();
		using var service = new AudioService(new TestContentProvider(), 8, () => backend);
		var userPaused = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions { Loop = true });
		var gamePaused = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions { Loop = true, PausesWithGame = true });
		var other = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions { Loop = true });
		await AudioTestDoubles.Eventually(() => service.IsPlaying(other) && service.IsPlaying(gamePaused) && service.IsPlaying(userPaused));
		service.Pause(userPaused);
		service.SetGamePaused(true);
		service.PauseAll();
		await AudioTestDoubles.Eventually(() => service.IsPlaying(other) == false);

		service.ResumeAll();
		await AudioTestDoubles.Eventually(() => service.IsPlaying(other));

		Assert.Multiple(() =>
		{
			Assert.That(service.IsPlaying(userPaused), Is.False);
			Assert.That(service.IsPlaying(gamePaused), Is.False);
		});
	}

	[Test]
	public async Task Clock_KeepsRunningThroughGamePauseAndStopsForPauseAll()
	{
		var time = new ManualTimeProvider();
		using var service = new AudioService(new TestContentProvider(), 8, () => new FakeBackend(), time);
		var timer = service.Clock.StartTimer(TimeSpan.FromSeconds(10));

		service.SetGamePaused(true);
		time.Advance(TimeSpan.FromSeconds(4));
		Assert.That(service.Clock.GetRemaining(timer), Is.EqualTo(TimeSpan.FromSeconds(6)));

		service.PauseAll();
		time.Advance(TimeSpan.FromSeconds(100));
		Assert.That(service.Clock.HasElapsed(timer), Is.False);

		service.ResumeAll();
		time.Advance(TimeSpan.FromSeconds(6));
		Assert.That(service.Clock.HasElapsed(timer), Is.True);
		await Task.CompletedTask;
	}

	[Test]
	public void Clock_StopAllEndsAHostPause()
	{
		var time = new ManualTimeProvider();
		using var service = new AudioService(new TestContentProvider(), 8, () => new FakeBackend(), time);
		service.PauseAll();
		service.StopAll();
		var before = service.Clock.Now;
		time.Advance(TimeSpan.FromSeconds(2));

		Assert.That(service.Clock.Now - before, Is.EqualTo(TimeSpan.FromSeconds(2)));
	}

	[Test]
	public async Task Fades_RampInAndStopAfterFadingOut()
	{
		var time = new ManualTimeProvider();
		var backend = new FakeBackend();
		using var service = new AudioService(new TestContentProvider(), 8, () => backend, time);
		var handle = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions
		{
			Loop = true,
			Bus = AudioBus.Ambient,
			FadeIn = TimeSpan.FromSeconds(1)
		});
		await AudioTestDoubles.Eventually(() => backend.VoiceCount == 1);
		var voice = backend.Voice(0);
		Assert.That(voice.Volume, Is.EqualTo(0.0f));

		time.Advance(TimeSpan.FromSeconds(0.1));
		await AudioTestDoubles.Eventually(() => voice.Volume > 0.05f);
		Assert.That(voice.Volume, Is.LessThan(0.5f));

		// One step per audio tick: a tick advances at most a quarter of a second.
		for (var i = 0; i < 5; i++)
		{
			time.Advance(TimeSpan.FromSeconds(0.2));
			await Task.Delay(20);
		}

		await AudioTestDoubles.Eventually(() => MathF.Abs(voice.Volume - 1.0f) < Tolerance);

		service.Stop(handle, TimeSpan.FromSeconds(0.2));
		await Task.Delay(30);
		Assert.That(voice.Disposed, Is.False, "the voice plays until its fade-out ends");
		time.Advance(TimeSpan.FromSeconds(0.25));
		await AudioTestDoubles.Eventually(() => voice.Disposed);
		Assert.That(service.TryGetVoiceState(handle, out _), Is.False);
	}

	[Test]
	public async Task OneShots_EndAfterTheirDurationOfPlayingTime()
	{
		var time = new ManualTimeProvider();
		var backend = new FakeBackend();
		using var service = new AudioService(new TestContentProvider(durationSeconds: 0.2), 8, () => backend, time);
		var handle = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()));
		await AudioTestDoubles.Eventually(() => service.IsPlaying(handle));

		service.Pause(handle);
		await AudioTestDoubles.Eventually(() => service.IsPlaying(handle) == false);
		time.Advance(TimeSpan.FromSeconds(0.1));
		time.Advance(TimeSpan.FromSeconds(0.1));
		time.Advance(TimeSpan.FromSeconds(0.1));
		await Task.Delay(30);
		Assert.That(service.TryGetVoiceState(handle, out _), Is.True, "time spent paused doesn't count");

		service.Resume(handle);
		await AudioTestDoubles.Eventually(() => service.IsPlaying(handle));
		time.Advance(TimeSpan.FromSeconds(0.1));
		await Task.Delay(30);
		time.Advance(TimeSpan.FromSeconds(0.15));
		await AudioTestDoubles.Eventually(() => service.TryGetVoiceState(handle, out _) == false);
	}

	[Test]
	public async Task System_PlaysSourcesFromTheirEntitiesHeardFromTheListener()
	{
		var backend = new FakeBackend();
		using var service = new AudioService(new TestContentProvider(), 8, () => backend);
		var system = new SpatialAudioSystem(service, service);
		var transforms = new TransformSystem();
		var world = new World(WorldTag.Game);
		var listener = world.CreateEntity("Listener", Matrix4x4.CreateTranslation(0.0f, 0.0f, -2.0f));
		world.AddComponent(listener, new AudioListener());
		var emitter = world.CreateEntity("Emitter", Matrix4x4.Identity);
		var source = AudioSource.CreateDefault();
		source.Clip = AudioTestDoubles.Clip(Guid.NewGuid());
		source.Loop = true;
		source.Playing = true;
		world.AddComponent(emitter, source);

		Step(world, transforms, system);
		await AudioTestDoubles.Eventually(() => backend.VoiceCount == 1);
		var handle = world.GetComponent<AudioSource>(emitter).Handle;
		await AudioTestDoubles.Eventually(() => service.TryGetVoiceState(handle, out var s) && MathF.Abs(s.Distance - 2.0f) < Tolerance);
		service.TryGetVoiceState(handle, out var near);

		world.SetWorldPosition(listener, new Vector3(-20.0f, 0.0f, 0.0f));
		Step(world, transforms, system);
		await AudioTestDoubles.Eventually(() => service.TryGetVoiceState(handle, out var s) && MathF.Abs(s.Distance - 20.0f) < Tolerance);
		service.TryGetVoiceState(handle, out var farLeftOfSource);

		world.SetWorldPosition(listener, new Vector3(20.0f, 0.0f, 0.0f));
		Step(world, transforms, system);
		await AudioTestDoubles.Eventually(() => service.TryGetVoiceState(handle, out var s) && s.Pan < -0.5f);

		Assert.Multiple(() =>
		{
			Assert.That(near.SpatialGain, Is.EqualTo(0.5f).Within(Tolerance));
			Assert.That(near.Pan, Is.EqualTo(0.0f).Within(Tolerance));
			Assert.That(farLeftOfSource.SpatialGain, Is.EqualTo(0.05f).Within(Tolerance), "quieter further away");
			Assert.That(farLeftOfSource.Pan, Is.EqualTo(1.0f).Within(Tolerance), "a listener left of the source hears it on the right");
		});

		world.Pause(new PauseReason(3));
		Step(world, transforms, system);
		await AudioTestDoubles.Eventually(() => service.TryGetVoiceState(handle, out var s) && s.IsPaused);
		world.Resume(new PauseReason(3));
		Step(world, transforms, system);
		await AudioTestDoubles.Eventually(() => service.IsPlaying(handle));

		ref var component = ref world.GetComponent<AudioSource>(emitter);
		component.Playing = false;
		Step(world, transforms, system);
		await AudioTestDoubles.Eventually(() => backend.Voice(0).Disposed);
		Assert.That(world.GetComponent<AudioSource>(emitter).Handle.IsValid, Is.False);
	}

	[Test]
	public async Task System_ClearsPlayingWhenAOneShotEndsAndStopsSourcesOfRemovedEntities()
	{
		var backend = new FakeBackend();
		using var service = new AudioService(new TestContentProvider(durationSeconds: 0.05), 8, () => backend);
		var system = new SpatialAudioSystem(service, service);
		var transforms = new TransformSystem();
		var world = new World(WorldTag.Game);
		var oneShot = world.CreateEntity("One shot", Matrix4x4.Identity);
		var looping = world.CreateEntity("Loop", Matrix4x4.Identity);
		var source = AudioSource.CreateDefault();
		source.Clip = AudioTestDoubles.Clip(Guid.NewGuid());
		source.Playing = true;
		world.AddComponent(oneShot, source);
		source.Loop = true;
		world.AddComponent(looping, source);

		Step(world, transforms, system);
		await AudioTestDoubles.Eventually(() => backend.VoiceCount == 2);
		var loopHandle = world.GetComponent<AudioSource>(looping).Handle;
		await Task.Delay(150);
		Step(world, transforms, system);
		Assert.That(world.GetComponent<AudioSource>(oneShot).Playing, Is.False);

		world.DestroyEntity(looping);
		Step(world, transforms, system);
		await AudioTestDoubles.Eventually(() => service.TryGetVoiceState(loopHandle, out _) == false);
	}

	private static void Step(World world, TransformSystem transforms, SpatialAudioSystem system)
	{
		transforms.PreRender(1.0f / 60.0f, world);
		system.PreRender(1.0f / 60.0f, world);
	}

	private static AudioSpatialSettings Settings(AudioRolloffMode rolloff, float minDistance, float maxDistance)
	{
		var settings = AudioSpatialSettings.Default;
		settings.Rolloff = rolloff;
		settings.MinDistance = minDistance;
		settings.MaxDistance = maxDistance;

		return settings;
	}
}
