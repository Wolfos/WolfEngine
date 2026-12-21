# Audio

WolfEngine audio is provided by `IAudioService` from dependency injection. It plays
SFX, ambience and music clips authored as `AudioClip` assets, either in 2D or from a
position in the world. Positional sounds are usually `AudioSource` components on
entities, heard from an `AudioListener` on the camera.

## Importing clips

Use **Assets > Import Audio...** and choose WAV, FLAC, MP3, or Ogg Vorbis. The
importer stores an `AudioClip` asset, which can be assigned to an
`AssetRef<AudioClip>` field like other runtime assets.

The **Usage** import setting controls cooking:

- **Auto**: clips shorter than 10 seconds are cooked as SFX; clips of 10 seconds
  or longer are cooked as streamed music.
- **Sfx**: decodes the clip to 48 kHz PCM16 during import. This minimizes runtime
  startup latency and supports preloading.
- **Music**: preserves the validated source encoding and decodes it incrementally
  from the editor artifact or the packaged `audio.wolfpack` entry.

Set Usage explicitly whenever duration alone is not the desired behaviour, such as
for a short streamed ambience loop or a long UI sound.

## Volumes

Every volume is in decibels: of a sound, an `AudioSource`, a music layer, a falloff
curve key, a bus and the master. 0 plays a sound as it was authored, -6 is about
half the amplitude, and `AudioVolume.Silence` (-80) or anything below it is silent.
The loudest is `AudioVolume.Maximum` (12). `AudioVolume.FromGain` and `ToGain`
convert from and to a linear multiplier, such as for a settings slider that runs
from 0 to 1.

## Getting the service

Request `IAudioService` from the game service provider or inject it into a system
using the engine's normal dependency-injection pattern.

```csharp
using WolfEngine.Audio;
using WolfEngine.AssetPipeline;

public sealed class PlayerAudio
{
    private readonly IAudioService _audio;

    public PlayerAudio(IAudioService audio) => _audio = audio;

    public AssetRef<AudioClip> JumpSound;
    public AssetRef<AudioClip> BackgroundMusic;
}
```

Check `IsAvailable` only when gameplay needs to react to unavailable output. The
service installs a silent fallback if an output device cannot be opened, so games
can otherwise continue normally.

## Playing SFX

`PlaySfx` returns an `AudioPlaybackHandle`. A handle is safe to retain, but may
become invalid if the sound completes, is stopped, or is stolen to make room for a
higher-priority SFX.

```csharp
var handle = _audio.PlaySfx(JumpSound, new AudioPlaybackOptions
{
    Volume = -2.0f,
    Pitch = 1.05f,
    Priority = 160
});

if (_audio.IsPlaying(handle))
    _audio.SetVolume(handle, -4.0f);
```

SFX use the `Sfx` bus. WolfEngine has 128 voices by default; two are reserved for
music. When SFX capacity is exhausted, a sound takes the voice of one with an equal
or lower priority: of the lowest priority, one that is out of earshot before one
that is heard, and then the oldest. A positional sound that starts out of earshot
only takes the voice of another that is. Music voices are never stolen by SFX.

Use `Loop = true` for looping non-music effects. Stop it when the gameplay state
ends:

```csharp
_audio.Stop(handle);
```

`Stop`, `Pause`, `Resume`, `SetVolume`, and `SetPitch` harmlessly ignore stale or
invalid handles. Pitch is clamped to the supported range of 0.125 to 8.0; volume is
clamped to -80 to 12 decibels.

## Playing music

`PlayMusic` manages the current logical music track. Starting another track replaces
it and crossfades from the outgoing track. Music loops by default and uses a
one-second linear crossfade by default.

```csharp
_audio.PlayMusic(BackgroundMusic, new AudioMusicOptions
{
    Volume = -3.0f,
    Loop = true,
    CrossfadeDuration = TimeSpan.FromSeconds(2)
});

// Fade the active music track out.
_audio.StopMusic(TimeSpan.FromMilliseconds(500));
```

Only one logical music track is active at a time. During a crossfade, the incoming
and outgoing tracks consume the two reserved music voices.

## Music that follows the game

For music chosen by game state, such as exploration themes by time of day that
combat interrupts and dungeons silence, use `IMusicPlayer` instead of `PlayMusic`.
Gameplay adds `MusicLayer`s and removes them; the layer with the highest priority is
heard. Each layer has an `IMusicSelector` holding the game's rules. The player asks it
for a `MusicCue` whenever it needs music: a track and the silence after it, a looping
track, or only a silence. It waits for the track and the silence to end, then asks
again, so the choice can follow the game as it changes.

```csharp
public sealed class ExplorationSelector(GameClock clock, ExplorationMusic music) : IMusicSelector
{
    public MusicCue SelectNext(in MusicSelection selection)
    {
        var track = music.PickFor(clock.Now, avoid: selection.Previous);

        return MusicCue.Track(track, TimeSpan.FromSeconds(Random.Shared.Next(10, 50)));
    }
}

var exploration = new MusicLayer("Exploration", 0, new ExplorationSelector(clock, music))
{
    Volume = -9.0f,
    Enter = MusicTransition.FadeOutThenPlay(TimeSpan.FromSeconds(4))
};
var combat = new MusicLayer("Combat", 10, new CombatSelector(music)) { Enter = MusicTransition.Cut };
var dungeon = MusicLayer.Silence("Dungeon", 100);

_music.Add(exploration);
_music.Add(combat);    // Cuts in.
_music.Remove(combat); // Combat fades out over 4 s, then exploration picks a new track.
_music.Repick(exploration); // Entering a town with its own theme.
```

A layer's `Enter` transition says how it takes over: a cut, a crossfade, or a fade
out of the old music before it starts. Its `Resume` mode says what happens when a
higher layer covered it and goes away: `Restart` asks its selector again, while
`Continue` pauses its track and goes on from there. Music from the player keeps
playing through scene loads and game pauses, and is never stolen by sound effects.
The `music` console command shows which layer is heard and what it plays.

## Buses and master volume

There are three buses, each with its own volume: `Sfx` (the default for
`PlaySfx`), `Music` (used by `PlayMusic`) and `Ambient`, for environmental loops
such as wind, rivers and crowds. Choose a sound's bus with
`AudioPlaybackOptions.Bus` or `AudioSource.Bus`. Use buses for user settings and
broad gameplay changes:

```csharp
_audio.SetMasterVolume(-1.0f);
_audio.SetBusVolume(AudioBus.Sfx, -2.5f);
_audio.SetBusVolume(AudioBus.Music, AudioVolume.FromGain(musicSlider));
_audio.SetBusVolume(AudioBus.Ambient, AudioVolume.Silence);

// Immediately releases all voices on the selected bus.
_audio.StopBus(AudioBus.Sfx);
```

User-defined buses are not supported yet.

## Positional audio

Add an `AudioSource` component to an entity to play a clip from the entity's
position, and an `AudioListener` to the entity that hears it, normally the camera.
The engine, in the editor and in the built game, plays the source while its
`Playing` field is set and follows the entity as it moves. Set
`Playing` in the scene to start a sound with the scene, or from gameplay:

```csharp
ref var torch = ref world.GetComponent<AudioSource>(entity);
torch.Playing = true;
```

A source that doesn't loop clears `Playing` when the clip ends, so setting it again
replays it. Clearing it, or disabling or destroying the entity, stops the sound,
fading out over `FadeOutSeconds`. `FadeInSeconds` fades it in when it starts.
Changes to `Volume`, `Pitch` and the distance settings take effect the next frame.
Sources play only in Play mode and the built game, not in the authoring scene.

With no `AudioListener`, sounds are heard from the first camera, and with no camera
from the world origin. Only the first enabled listener is heard.

How a source sounds with distance:

- `MinDistance`: within this distance, in metres, it plays at full volume.
- `MaxDistance`: from this distance on it is silent.
- `Falloff`:
  - `InverseDistance` (the default) halves the amplitude every time the distance
    doubles beyond `MinDistance`, the way real sound falls off, and also fades
    evenly towards `MaxDistance`, which matters only as it gets close.
  - `Linear` falls in a straight line to silence at `MaxDistance`.
  - `Curve` follows `FalloffCurve`, whose keys give a volume at a distance as a
    fraction of `MaxDistance`: 0 is at the source and 1 at `MaxDistance`. End it at
    `AudioVolume.Silence`, or the sound cuts off at `MaxDistance`.
- `SpatialBlend` mixes from 0, a plain 2D sound, to 1, fully positional. In between,
  part of the sound stays centred and at full volume at any distance.
- `DopplerLevel` shifts the pitch while the source and listener close in or move
  apart. It is 0, off, by default; 1 is physically correct.

A looping source holds no voice while the listener is beyond `MaxDistance`, so a
large world can have any number of torches and waterfalls. It starts from the
beginning when the listener comes within range. Its `Playing` stays set and its
`Handle` is invalid meanwhile. A looping source also keeps playing when another
sound takes its voice: it starts again once one is free. A source that doesn't loop
keeps its voice while out of range, so it ends when it should.

Panning is stereo: a source to the listener's right plays in the right channel.
The listener's +X axis is its right and +Z its forward.

For a one-off sound at a point, such as an impact, play it directly with spatial
options instead of creating an entity:

```csharp
_audio.PlaySfx(HitSound, new AudioPlaybackOptions
{
    Spatial = AudioSpatialSettings.Default,
    Position = hitPoint,
    PausesWithGame = true
});
```

Move such a sound later with `SetEmitter`, or change its settings with
`SetSpatialSettings`.

## Fades and ambience

Any sound can fade in, change volume gradually and fade out:

```csharp
var wind = _audio.PlaySfx(Wind, new AudioPlaybackOptions
{
    Bus = AudioBus.Ambient,
    Loop = true,
    FadeIn = TimeSpan.FromSeconds(3)
});

_audio.SetVolume(wind, -10.0f, TimeSpan.FromSeconds(2));
_audio.Stop(wind, TimeSpan.FromSeconds(4));
```

For ambience tied to an area, such as a river or a tavern, put a looping
`AudioSource` on the `Ambient` bus with fade times, and set `Playing` as the player
enters and leaves the area.

## Pausing

Sounds pause for three reasons, and play only when none applies:

- Gameplay paused that one sound with `Pause`.
- The game world is paused, such as by a menu. The engine follows the world's
  pause and pauses every sound played with `PausesWithGame`. `AudioSource`
  sounds do this unless `IgnoreGamePause` is set; 2D sounds played with `PlaySfx`
  don't unless asked, so menu sounds and music keep playing.
- The host paused all audio: the editor does when it pauses Play mode.

`Resume` and the end of a pause lift only their own reason, so a sound gameplay
paused stays paused when Play mode resumes.

## Timers that ignore the game pause

`IAudioService.Clock` is real time that keeps running while the game is paused, so
a music director can time the silence between tracks without a menu holding it up.
It stops only while the host pauses all audio, so its timers stay in step with the
music they time.

```csharp
var clip = Track.Asset;
_audio.PlayMusic(Track, new AudioMusicOptions { Loop = false });
_silenceEnds = _audio.Clock.StartTimer(
    TimeSpan.FromSeconds(clip!.Summary!.DurationSeconds + _random.Next(10, 50)));

// Later, in a system that runs while paused (WorldTag.AnyGame) or not:
if (_audio.Clock.HasElapsed(_silenceEnds))
{
    PlayNextTrack();
}
```

## Inspecting the mix

`TryGetVoiceState` reports what the audio thread last did with a sound: its fade,
distance, spatial gain, effective volume, pan and pitch, and whether it is playing
or paused. An `AudioSource` keeps its sound's handle in `Handle`. In the editor,
the automation tools `play_audio_source`, `place_audio_listener` and
`get_audio_state` expose the same values.

## Preloading SFX

Preload frequently used, predecoded SFX before a sequence that cannot tolerate its
first file access:

```csharp
await _audio.PreloadAsync(JumpSound, cancellationToken);
```

Preloading is intentionally ignored for streamed music: keeping music range-backed
is what avoids extracting or materializing large packaged assets. Release cached
SFX data when it is no longer useful:

```csharp
_audio.Unload(JumpSound);
```

## Threading and lifecycle

Gameplay code can call `IAudioService` from its normal update thread. Calls queue
work to the dedicated WolfEngine audio thread; gameplay code must not call MiniAudio
directly. The native output callback is owned by MiniAudio separately.

The editor pauses active voices when Play mode pauses and resumes them when Play mode
resumes. Stopping Play mode, reloading gameplay code and shutting down release every
voice.

## Scene changes

Loading a scene, in the editor's Play mode or the built game, releases only the
outgoing scene's sounds: positional sounds, `AudioSource` sounds, and 2D sounds on
the `Sfx` and `Ambient` buses. Music started with `PlayMusic`, and other 2D sounds on
the `Music` bus, play on, so a music director can carry a track through a dungeon
transition, or crossfade to the next scene's music, without a gap.

To keep another sound playing through a scene change, such as a stinger over a
loading screen, play it with `PersistsAcrossScenes`:

```csharp
_audio.PlaySfx(TransitionWhoosh, new AudioPlaybackOptions
{
    PersistsAcrossScenes = true
});
```

Gameplay systems should still stop state-specific loops explicitly rather than
relying on scene cleanup.
