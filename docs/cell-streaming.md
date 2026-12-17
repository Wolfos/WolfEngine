# Cell streaming

A scene with spatial cells can load only those around the player. Select the scene in Assets and turn on **Stream Cells**
in the Asset Editor; it is off by default, and every cell then loads with the scene. A radius of 2 keeps the 5 × 5 block of
cells around the player loaded. The settings are saved in the `.scene.json` at once, without saving the scene. Play mode and built games stream; the editor always loads the whole scene.

- The **global cell** is always loaded. Keep the camera, the terrain and anything that must never vanish in it.
- Cells load around every entity with a `CellStreamingSource`, or around the active cameras when there is none. They
  unload one cell further out than they load, so walking along a border doesn't reload them.
- A cell's entities appear only once all of them exist, so references within a cell and into the global cell always
  resolve. A reference into another spatial cell doesn't.
- A cell takes exactly the entities it loaded with it when it unloads, and whatever is parented to them. Everything
  spawned at runtime stays.
- The first load of a world finishes before the frame goes on. After that, loading works on entities for about 2 ms per
  frame.

A cell always loads as it was authored. A system that has to remember something, such as an opened chest, implements
`ICellListener`: it stores its state when the cell unloads and applies it when the cell loads. Teleporting, and taking an
entity out of its cell, go through `ICellStreamingService`.

In a built game, the meshes, materials and textures a cell's entities refer to load with it in the background, and unload
some time after the last cell that uses them if nothing else does: the next full garbage collection finds them. Holding
a `Mesh`, `Material` or `Texture` object keeps it loaded, so code that needs one later can keep the object rather than an
`AssetRef`. What data assets and prefabs refer to still loads on first use, and stays. In the editor, the open scene
keeps every asset loaded.

Automation reports streaming with `get_cell_streaming_state` and travels with `teleport_streaming_source`.
