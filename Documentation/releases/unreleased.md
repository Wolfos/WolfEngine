# Unreleased

This page lists the breaking changes since the last release and how to update a game for each of them.
Changes that do not affect existing game code are not listed.

## Volumes are in decibels

Every volume used to be a linear multiplier from 0 to 4, with 1 leaving a sound unchanged. Volumes are now in
decibels, from `AudioVolume.Silence` (-80, silent) to `AudioVolume.Maximum` (12), with 0 leaving a sound unchanged.

**The names and types did not change, so the compiler does not find these.** An old 0 now plays at full volume, and
an old 1 is slightly louder than before. Check every use of:

- `AudioSource.Volume`, including the values saved in scenes and prefabs
- `AudioPlaybackOptions.Volume` and `AudioMusicOptions.Volume`
- `MusicLayer.Volume`
- `IAudioService.SetVolume`, `SetBusVolume` and `SetMasterVolume`
- `AudioVoiceState.Volume` and `EffectiveVolume`
- game data of your own that is passed to any of these

`AudioVolume.FromGain` converts an old value:

| Before | After |
| --- | --- |
| `Volume = 1.0f` | `Volume = 0.0f`, or leave it out |
| `Volume = 0.5f` | `Volume = -6.0f` |
| `SetVolume(handle, 0.0f, fade)` | `SetVolume(handle, AudioVolume.Silence, fade)` |
| `SetBusVolume(AudioBus.Music, slider)` | `SetBusVolume(AudioBus.Music, AudioVolume.FromGain(slider))` |

`SpatialGain`, `Fade`, `AudioSpatialResult.Gain` and `AudioSpatializer.EvaluateFalloff` are still linear.

## Falloff curve keys

`AudioFalloffKey.Gain`, from 0 to 1, is now `AudioFalloffKey.Volume`, in decibels:
`new AudioFalloffKey(distance, AudioVolume.FromGain(gain))`. A curve saved in a scene or prefab has to be entered
again.

## Sounds are silent beyond the maximum distance

`MaxDistance` is now the distance from which a positional sound is silent, for every falloff:

- `InverseDistance` used to stop getting quieter at `MaxDistance` and stay at that level beyond it. It now fades to
  silence there.
- `Curve` used to hold its last key beyond `MaxDistance`.

Raise `MaxDistance` on a sound that has to be heard from further away.

A looping `AudioSource` also holds no voice while the listener is out of range: its `Handle` is invalid while
`Playing` stays set, and it starts from the beginning when the listener returns.

## Component fields no longer carry units in their names

The inspector now shows a unit after a value, so the unit moved out of these field names. The values and their units
are unchanged.

| Before | After | Unit |
| --- | --- | --- |
| `AudioSource.FadeInSeconds` | `AudioSource.FadeIn` | seconds |
| `AudioSource.FadeOutSeconds` | `AudioSource.FadeOut` | seconds |
| `TerrainComponent.WorldSizeMeters` | `TerrainComponent.WorldSize` | metres |
| `TerrainComponent.HeightScaleMeters` | `TerrainComponent.HeightScale` | metres |
| `TerrainComponent.ChunkSizeMeters` | `TerrainComponent.ChunkSize` | metres |
| `TerrainComponent.LodDistancesMeters` | `TerrainComponent.LodDistances` | metres |
| `WaterOceanSettings.DirectionDegrees` | `WaterOceanSettings.Direction` | degrees |
| `WaterOceanSettings.DirectionSpreadDegrees` | `WaterOceanSettings.DirectionSpread` | degrees |
| `Vehicle.EngineMinRpm` | `Vehicle.EngineMinSpeed` | rpm |
| `Vehicle.EngineMaxRpm` | `Vehicle.EngineMaxSpeed` | rpm |
| `Vehicle.TransmissionShiftUpRpm` | `Vehicle.TransmissionShiftUpEngineSpeed` | rpm |
| `Vehicle.TransmissionShiftDownRpm` | `Vehicle.TransmissionShiftDownEngineSpeed` | rpm |

`TerrainAsset.HeightScaleMeters` keeps its name.

**Saved scenes and prefabs need no work.** The editor renames these values in them when it opens the project, which
changes those files. Only code has to be updated.

## Scene depth is reversed

The scene depth buffer that a compute shader or render feature reads now holds 1 at the camera's near plane and 0 at
its far plane, where it used to be the other way round. Distant surfaces no longer flicker or cut through each other.

`WolfIsBackgroundDepth` and `WolfReconstructWorldPosition` in `wolf.slang` follow the change, so a shader that only
uses those needs no work. **A shader that compares or writes out raw depth values still compiles but gives wrong
results.** Check for:

| Before | After |
| --- | --- |
| `depth >= 1.0f` for the background | `WolfIsBackgroundDepth(depth)` |
| `a < b` when `a` is the nearer surface | `a > b` |
| `min` over depths for the nearest surface | `max` |

`Camera.GetPerspective` and `ViewProjection` are unchanged: they still put depth 0 at the near plane.
