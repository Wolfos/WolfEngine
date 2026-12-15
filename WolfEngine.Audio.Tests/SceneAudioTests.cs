namespace WolfEngine.Audio.Tests;

public sealed class SceneAudioTests
{
	[Test]
	public async Task StopSceneAudio_KeepsMusicAndPersistentSoundsAndStopsTheWorldsSounds()
	{
		var backend = new FakeBackend();
		using var service = new AudioService(new TestContentProvider(), 16, () => backend);
		var music = service.PlayMusic(AudioTestDoubles.Clip(Guid.NewGuid()));
		var musicBusStinger = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions
		{
			Bus = AudioBus.Music
		});
		var persistent = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions
		{
			Loop = true,
			PersistsAcrossScenes = true
		});
		var sfx = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions
		{
			Loop = true
		});
		var ambience = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions
		{
			Bus = AudioBus.Ambient,
			Loop = true
		});
		var positional = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions
		{
			Loop = true,
			Spatial = AudioSpatialSettings.Default
		});
		var positionalMusic = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions
		{
			Bus = AudioBus.Music,
			Loop = true,
			Spatial = AudioSpatialSettings.Default
		});
		await AudioTestDoubles.Eventually(() => backend.VoiceCount == 7);

		service.StopSceneAudio();

		await AudioTestDoubles.Eventually(() => IsStopped(service, sfx) &&
		                                        IsStopped(service, ambience) &&
		                                        IsStopped(service, positional) &&
		                                        IsStopped(service, positionalMusic));
		Assert.Multiple(() =>
		{
			Assert.That(service.IsPlaying(music), Is.True, "Music plays on through the scene change.");
			Assert.That(service.IsPlaying(musicBusStinger), Is.True, "2D sounds on the Music bus play on.");
			Assert.That(service.IsPlaying(persistent), Is.True, "A sound marked to persist plays on.");
		});

		service.StopAll();

		await AudioTestDoubles.Eventually(() => IsStopped(service, music) &&
		                                        IsStopped(service, musicBusStinger) &&
		                                        IsStopped(service, persistent));
	}

	[Test]
	public async Task StopSceneAudio_KeepsSoundsTheNextSceneStartsBeforeTheAudioThreadRuns()
	{
		var backend = new FakeBackend();
		using var service = new AudioService(new TestContentProvider(), 8, () => backend);
		var outgoing = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions
		{
			Loop = true
		});
		await AudioTestDoubles.Eventually(() => service.IsPlaying(outgoing));

		service.StopSceneAudio();
		var incoming = service.PlaySfx(AudioTestDoubles.Clip(Guid.NewGuid()), new AudioPlaybackOptions
		{
			Loop = true
		});

		await AudioTestDoubles.Eventually(() => IsStopped(service, outgoing) &&
		                                        service.IsPlaying(incoming));
	}

	[Test]
	public async Task StopSceneAudio_LeavesAHostPauseInPlace()
	{
		var time = new ManualTimeProvider();
		var backend = new FakeBackend();
		using var service = new AudioService(new TestContentProvider(), 8, () => backend, time);
		var music = service.PlayMusic(AudioTestDoubles.Clip(Guid.NewGuid()));
		await AudioTestDoubles.Eventually(() => service.IsPlaying(music));
		service.PauseAll();

		service.StopSceneAudio();
		var before = service.Clock.Now;
		time.Advance(TimeSpan.FromSeconds(2));

		await AudioTestDoubles.Eventually(() => service.TryGetVoiceState(music, out var state) && state.IsPaused);
		Assert.That(service.Clock.Now, Is.EqualTo(before), "The clock stays stopped with the host pause.");
	}

	private static bool IsStopped(AudioService service, AudioPlaybackHandle handle)
	{
		return service.TryGetVoiceState(handle, out _) == false;
	}
}
