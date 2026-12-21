# Sound effects (SFX)

Use an **AudioSource** for a sound that belongs to an entity, such as a crackling fire or a moving cart. For a single sound such as a sword hitting a shield, call [`PlaySfx`](#play-a-sound-on-impact) at the moment of impact.

## Make a campfire crackle

1. [Import a clip](Audio.md#import-a-clip) of a fire that sounds continuous when it repeats.
2. In **Scene**, select the camera. In **Components**, click **Add Component** and choose **AudioListener**.
3. Right-click an empty area in **Entities**, choose **Create > Entity**, and name it `Campfire`. Place it two metres in front of the camera.
4. Add **AudioSource** to Campfire. Click the **Clip** field and choose the recording.
5. Turn on **Playing** and **Loop**. Set **Bus** to **Ambient** and **Volume** to **−6**.
6. Leave **SpatialBlend** at **1**. Choose **Linear** for **Falloff**, set **MinDistance** to **2** and **MaxDistance** to **10**. Set **FadeIn** to **1** and **FadeOut** to **2**.

![The Campfire AudioSource loops on the Ambient bus with linear falloff from 2 to 10 metres.](images/audio/campfire.png)

Enter Play mode. The fire should fade in over one second. Move the listener away from the fire. If your game has no camera controls, stop Play mode, change the camera's position, and play again.

With the fire at the origin and the camera facing along positive Z, try these camera positions. Wait for the fade to finish each time.

| Camera position (X, Y, Z) | Distance | What you hear |
| --- | --- | --- |
| 0, 0, −2 | 2 m | The fire at its set volume of −6 dB |
| 0, 0, −6 | 6 m | Half the amplitude, about −12 dB |
| 0, 0, −10 | 10 m | Silence |

Move the fire to the camera's right to hear it in the right channel. The sound follows the entity as it moves.

## Change how far a sound carries

**SpatialBlend** controls how much the listener's position matters. At **1** the sound is fully positional. At **0** it stays centred at full volume. At **0.5** half the sound stays centred even beyond **MaxDistance**.

| Falloff | How the positional sound changes with distance |
| --- | --- |
| **InverseDistance** | The default. Plays at full volume up to **MinDistance**. Beyond it, each doubling of distance halves the amplitude, with an additional fade to silence at **MaxDistance**. |
| **Linear** | Plays at full volume up to **MinDistance**, then reduces the amplitude in a straight line to zero at **MaxDistance**. |
| **Curve** | Uses the keys in **FalloffCurve**. Each key sets a volume in dB at a fraction of **MaxDistance**. |

For a custom curve on the campfire, keep **MaxDistance** at **10**. Set keys at **0** and **0.5** with a volume of **0** to keep the fire at its set volume for the first five metres. End at **1** with a volume of **−80** so the sound reaches silence smoothly.

For a passing vehicle, set **DopplerLevel** to **1**. The pitch rises as the vehicle approaches and falls as it moves away. The default of **0** turns this off.

## Start and stop a source

To put out the fire, clear **Playing**. With **FadeOut** set to **2**, the crackling fades away over two seconds.

```csharp
ref var fire = ref world.GetComponent<AudioSource>(campfire);
fire.Playing = false;
```

Set `fire.Playing` to `true` to start it again. A clip with **Loop** off clears **Playing** when it finishes. Changes to **Volume**, **Pitch**, and the distance settings take effect on the next frame.

A **voice** plays one instance of a sound. A fully positional loop releases its voice a little beyond **MaxDistance**. **Playing** stays on. When the listener comes back within range, the loop starts from the beginning. A sound that plays once keeps its voice out of range so it ends on time.

## Play a sound on impact

Add [ShieldSounds](Audio.md#use-clips-in-game-code) to the shield and assign an impact clip. Call `PlaySfx` when the hit lands. For a sword swing, you can use a [Hit marker](AnimationGraphs.md#markers) to time the sound.

```csharp
var sounds = world.GetComponent<ShieldSounds>(shield);
var handle = audio.PlaySfx(sounds.Impact, new AudioPlaybackOptions
{
	Spatial = AudioSpatialSettings.Default,
	Position = hitPoint,
	PausesWithGame = true,
	Priority = 160
});
```

Here, `hitPoint` is the world position of the hit. The default spatial settings use **InverseDistance** from 1 to 500 metres. Use `audio.SetEmitter(handle, position, velocity)` to move the sound and `SetSpatialSettings` to change its range.

For a menu click, leave out the spatial settings. `audio.PlaySfx(Click)` plays a 2D sound on **Sfx**, even while the game is paused.

## Fade a loop from game code

For wind that follows the weather everywhere, play a 2D loop on **Ambient**. Keep the handle so you can change the volume when the wind drops and stop the sound when the storm ends.

```csharp
var wind = audio.PlaySfx(Wind, new AudioPlaybackOptions
{
	Bus = AudioBus.Ambient,
	Loop = true,
	FadeIn = TimeSpan.FromSeconds(3),
	PausesWithGame = true
});

// When the wind drops
audio.SetVolume(wind, -10.0f, TimeSpan.FromSeconds(2));

// When the storm ends
audio.Stop(wind, TimeSpan.FromSeconds(4));
```

Use `SetPitch` to change playback speed. **1** is normal speed. The range is **0.125** to **8**. Check `audio.IsPlaying(handle)` if you need to know whether the sound is still playing. Once it ends, calls to change or stop it have no effect.

## Pause or change scenes

- **Pause one sound.** Call `audio.Pause(handle)`. If you then pause and resume the game, the sound still waits for `audio.Resume(handle)`.
- **Open a pause menu.** **AudioSource** sounds pause with the game unless **IgnoreGamePause** is on. For `PlaySfx`, set `PausesWithGame` to `true` for sounds that should pause.
- **Pause Play mode.** The editor pauses all sounds, including music. Stopping Play mode or reloading gameplay code releases them.
- **Load another scene.** Scene sources, positional sounds, and 2D sounds on **Sfx** and **Ambient** stop. To carry an effect across a loading screen, set `PersistsAcrossScenes` to `true` in its playback options.

## Check a sound

- **The scene is silent.** Check **Clip** and **Playing**, then enter Play mode. Only the first enabled **AudioListener** is used. Without one, WolfEngine listens from the first camera, or from the origin if there is no camera. If the output device cannot open, `audio.IsAvailable` is false and the game runs silently.
- **A sound is too quiet.** Call `audio.TryGetVoiceState(source.Handle, out var state)`. When it returns true, check `Distance`, `SpatialGain`, `Fade`, and `Pan`. `EffectiveVolume` includes the fade and distance, before the [bus and master volumes](Audio.md#adjust-the-mix).
- **The first hit sounds late.** Set **Usage** to **Sfx** and call `await audio.PreloadAsync(sounds.Impact, cancellationToken)` before the fight. Release the cached clip with `audio.Unload(sounds.Impact)`. Preloading skips streamed clips.
- **A sound cuts out in a busy scene.** WolfEngine has 128 voices by default, with two reserved for `PlayMusic`. A new effect can take a voice of equal or lower **Priority**. The lowest priority goes first, then sounds out of earshot, then the oldest. An effect starting out of earshot can only take another inaudible voice. A looping source tries again when a voice becomes available.
