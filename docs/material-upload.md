# Material upload

A `Material` reaches the GPU by itself. Gameplay creates one, assigns it to a renderer or changes one of its
properties, and the next frame draws it; nothing calls the renderer. This document describes how, and what it costs.

## What gameplay sees

- A material created with `new Material(shader)` is uploaded the first time a renderer draws with it. All four textures
  (albedo, ORM, normal, emissive) must be set before it can draw. `IMaterialFactory.GetMaterial` fills in neutral ones.
- Setting a property of a material in use updates every draw that uses it from the next frame on.
- `MeshRenderer.AssignMaterialAsset` and `AssignRuntimeMaterial`, and `SkinnedMeshRenderer.AssignMaterialAsset`, only
  change the component. The renderer re-reads a skinned mesh renderer every frame, but a mesh renderer only on frames its
  transform changed, so swapping the material of a mesh renderer that stands still also needs
  `World.MarkWorldTransformChanged`.

## Tracking

The render graph owns a `MaterialUploadQueue`: the materials it keeps on the GPU, held weakly, and the ones among them
whose resources it has yet to build. A material joins the queue (`MaterialUploadQueue.Track`) in one of two ways:

- **A draw starts using it.** When a mesh draw in a `GpuDrawDatabase` uses a material no other draw in that database
  uses, the database lists it in `NewMaterials`. At the end of each draw sync, before the snapshot is published,
  `RenderPipeline` hands that list to `RenderGraph.TrackMaterial`, which tracks the materials the graph does not track
  yet. Only the first draw to use a material reports it, so a steady frame reports nothing.
- **Something asks for it early.** `RenderGraph.EnsureMaterialResources` (internal) tracks a material straight away.
  `MaterialFactory` calls it for every material it creates, so asset materials start uploading when they load rather
  than on their first draw. Terrain, water and foliage call it for the materials they draw, and the material editor for
  the material it previews.

Once tracked, a material remembers its queue. Every property setter bumps the material's content revision; a tracked
material then queues itself, at most once until the queue takes it, however many properties change in between. Setting
a property to the value it already has does nothing.

Debug primitive and terrain draws do not report their materials: they draw from the material's factors and do not wait
for its GPU resources.

## Upload

At the start of every render frame, before the snapshot is consumed, `MaterialUploadQueue.Upload` works through the
queued materials:

1. It requests resources for each of the material's textures.
2. A material whose textures are not all uploaded yet stays queued. One with a texture unset leaves the queue, since it
   cannot build until the texture is set, which queues it again.
3. A material whose content revision and texture revisions match its last build is left alone.
4. Otherwise it builds the material's resources (`IRenderer.CreateMaterialResources`), records the content revision it
   built and bumps the material's resource revision.

The draw databases then hear about every rebuilt material (`GpuDrawDatabase.NotifyMaterialChanged`) and emit a material
update for each draw using it, which repacks the material's factors into the GPU material table. A draw touched later
also sees the new resource revision and updates itself.

A shader reload drops every tracked material's resources and queues them all; a texture re-upload does the same for the
materials sampling it.

## Changing a material in use

A property change other than a texture keeps the material's built resources, because they hold only its textures'
descriptors and the shared pipeline. Draws keep drawing while the rebuild is pending, and any draw update packed in the
meantime already carries the new factors. Replacing a texture drops the resources, since they point at the old texture,
which can be released; draws using the material wait for the rebuild, which waits for the new texture to upload.

The game thread changes materials while the render thread builds them. The material reads its content revision before
building and records that one, so a change made during the build counts as unbuilt and is built on the next frame.

## Cost

- **Unchanged materials cost nothing per frame.** Nothing scans the tracked materials to find changes; a material
  announces its own.
- **A change** costs a lock and a set insert, once until the next upload.
- **A new material on a draw** costs one check that the graph tracks it, when the draw first uses it.
- **Uploading** allocates nothing per frame: the queue drains into a reused list.
- **Applying a rebuilt material to draws** walks every draw record in each snapshot database once per rebuilt material.
  That is cheap for the occasional change, but a game that changes a material every frame pays it every frame. Index
  draws by material if that shows up in profiles.
