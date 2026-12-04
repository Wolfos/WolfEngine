# Splines

A **spline** is the shape of a path or an outline: points in the entity's local space and named per-point float **channels**. `Spline` (`WolfEngine/Splines/Spline.cs`) is shape only. Other components on the same entity give it a meaning and read it, such as a [water body](water.md). Regions, audio paths and roads are meant to build on it the same way.

## The component

- **Points** are in the entity's local space.
- **Closed** makes an outline, whose last point joins its first; otherwise it is a path.
- **Interpolation:**
  - `CatmullRom` is a centripetal Catmull-Rom curve through every point. It bends smoothly through sparse points, follows dense ones exactly, and does not loop or overshoot where neighbours are unevenly spaced.
  - `Linear` joins the points with straight lines, as a polygon outline does.
- **Channels** each have a name, a default and one value per point. A component that reads a spline declares the channels it needs as `SplineChannelDeclaration`s and calls `Spline.Require` when it is added, which adds the spline and any missing channel with its default at every point. A water body declares `Width`, `FlowSpeed` and `Foam`.

**Edits.** `SetPoint`, `InsertPoint`, `InsertPointOnSegment`, `RemovePoint` and `SetChannelValue` keep every channel at one value per point: an inserted point gets every channel interpolated where it falls between its neighbours, and a removed point's values go with it. Each edit replaces the arrays it changes instead of writing into them, so a copy taken before the edit, such as the one undo keeps, still holds the spline as it was.

## Sampling and queries

`SplineMath.Sample` turns points into `SplineSamples`, evenly spaced along the curve, 1 m apart by default:
- **Frames.** Each sample has a unit tangent, a right that is always horizontal, and an up. A vertical stretch, such as a waterfall, keeps the right of the stretch before it, so a surface built across it hangs straight down.
- **Channels** are interpolated linearly between points.
- **Parameters** say which stretch between points each sample is on, and how far along it.
- **Merging.** Points closer together than a millimetre are merged, as is a closed spline's last point when it repeats its first.
- **Closing.** A closed spline's last sample repeats its first.

Each stretch between points is measured with 16 chords before resampling. On sparse points tens of metres apart the samples cut corners by a few centimetres; on dense imported points they follow the curve exactly.

Queries on the samples:
- `FindClosest` returns the nearest point on the curve, its distance along the curve and the frame there. It checks every stretch, so its cost grows with length.
- `ContainsXZ` tests a point against a closed curve seen from above, by the even-odd rule.
- `GetPosition` and `SampleChannel` read the curve and its channels at a distance along it.

`SplineMath` also has the outline helpers in the XZ plane: `SignedAreaXZ2`, `ContainsXZ`, and `TriangulateXZ`, which ear-clips a simple outline into up-facing triangles.

**Caching.** `Spline.GetWorldSamples(localToWorld)` samples the curve in world space and keeps the result on the component. It is rebuilt only when the points, channels, interpolation or transform change, so runtime queries can repeat cheaply. The points are transformed before sampling, so spacing and distances are in world metres. Call it on the component in the world, by reference, or the cache is kept on a copy. Water keeps its own meshes and map, rebuilt the same way; see [water](water.md#the-water-map).

## Editing

Select an entity with a spline in the scene view's transform tool to edit it (`SplinePointEditor`):
- **Draw.** The tool draws the sampled curve and the points. Each component that reads the spline can add its own drawing, such as a river's banks.
- **Move.** Click a point to select it, then move it with the gizmo. Escape lets go, so the gizmo moves the entity again.
- **Insert.** Shift-click the curve to insert a point there, with every channel interpolated.
- **Delete.** Delete or Backspace removes the selected point. A spline keeps at least two points, or three when closed.
- **Panel.** The panel edits the selected point's channels, inserts a point after it, and snaps the point, or every point, onto the highest terrain above or below it.

Every change is one undo step, through `SplineEditing`. A component's editor extension (`ISplineEditorExtension`) can also limit where points go: a lake keeps its outline flat at its surface.

## Automation

- **`get_splines`** lists the active scene's splines: each point's world position, channel values, and position in the Scene viewport, so `set_scene_pointer` can click it.
- **`edit_spline`** makes the tool's edits by entity id: `move`, `insert`, `delete`, `set_channel` and `snap`, each one undo step.
