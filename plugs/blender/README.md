# AkerMCP for Blender

The [AkerMCP](https://github.com/lorenzo-cambiaghi/AkerMCP) plug for Blender (4.2 or later): an AI client inspects the
scene, builds procedural geometry with `bpy`, tunes modifiers and materials, renders calibrated comparison shots,
bakes textures, creates LODs, batch-exports game-ready GLB/FBX kits, and exports the whole session as a standalone
reproducible Python script — through the same MCP tools it uses on Unity, Godot and Stride.
Pure Python and the standard library: nothing to `pip install` into Blender.

Development only: whoever holds the bridge's token can run any Python in your Blender.

## Agent quickstart (zero install)

No addon installation is needed. Launch Blender directly through `aker-mcp blender` — it embeds the plug, starts the
bridge, runs Blender with `--factory-startup` (reproducible builds), and prints the instance label/ID:

```bash
# 1. Start an isolated headless Blender instance with a unique label (parallel agents each pick their own --name)
aker-mcp blender --background --name island-props --project C:/my-game

# Optional: choose a specific Blender version (4.5, 4.3, or full path) or open a GUI window (omit --background)
aker-mcp blender --background --name tile-kit --blender 4.5
aker-mcp blender --name lookdev --blend C:/my-game/work/kit.blend
```

2. **Target your instance on every MCP tool call** via `engine: "island-props"` (or the printed `pid`) so parallel
   agents sharing one MCP server never collide:
   - Check `engine_status` to confirm `serverVersion` (`>= 1.9.0`) and see all running instances.
   - Build geometry with `execute` (`engine: "island-props"`).
   - Inspect mesh QA with `inspect` (`data.triangles`, `data.uv_layers`, `data.color_attributes`, `bounds_min`/`bounds_max`, `has_unapplied_scale`).
   - Render a colour-accurate comparison shot with `take_screenshot` (pass `save_path` to also write the full-resolution lossless PNG to disk for pixel-accurate comparison against the reference):
     ```json
     {
       "engine": "island-props",
       "focus_object": "/OakTree",
       "view_transform": "Standard",
       "render_engine": "EEVEE",
       "width": 1024,
       "height": 1024,
       "save_path": "C:/my-game/out/oak-preview.png"
     }
     ```
     (`view_transform` defaults to `"Standard"` on Blender so albedo colours match game output instead of AgX tone-mapping;
     pass `"scene"` to keep Blender's active transform or `"AgX"`/`"Filmic"` explicitly.)
   - Tweak modifiers/materials with `set_property` / `execute`, render again against your reference.

3. **Export the kit and save the reproducible script**:
   - Batch-export every mesh (one GLB per object, modifiers applied, centered at origin, explicit vertex-colour mode):
     ```json
     {
       "engine": "island-props",
       "target": "/Scene",
       "method": "export_batch",
       "args": [
         "C:/my-game/Assets/Models/Props",
         {
           "format": "glb",
           "pattern": "tree-*",
           "apply_modifiers": true,
           "yup": true,
           "normals": true,
           "vertex_color": "ACTIVE",
           "materials": "NONE",
           "texcoords": false,
           "center_origin": true,
           "manifest": true
         }
       ]
     }
     ```
   - Save the session as a standalone headless `bpy` script (rebuilds from `--factory-startup` with fixed RNG seeds):
     ```json
     {
       "engine": "island-props",
       "target": "/Scene",
       "method": "export_script",
       "args": ["C:/my-game/Tools/build_island_props.py", { "seed": 42, "include_exports": true }]
     }
     ```
   - Rebuild anytime without AkerMCP:
     ```bash
     blender --background --factory-startup --python C:/my-game/Tools/build_island_props.py -- C:/my-game/Assets/Models/Props
     ```

### Colour space note (glTF vertex colours & textures)

- **glTF `COLOR_0` is always linear RGBA.** `export_glb` and `export_batch` report `vertex_color_space: "linear"` (or
  `"none"` when `vertex_color: "NONE"`) along with every mesh's Blender colour attribute (`FLOAT_COLOR` = linear,
  `BYTE_COLOR` = sRGB converted to linear on export). Setting `vertex_color: "NONE"` disables both `export_vertex_color`
  and `export_all_vertex_colors` so no unwanted `COLOR_0` leaks into texture-driven meshes.
- **`bake_textures`** bakes `DIFFUSE` (albedo color-only) in **sRGB** under `Standard` view transform and `NORMAL`
  (tangent-space) in **Non-Color**, restoring all Cycles/render/colour-management settings afterwards.

## Manual GUI addon install (optional)

If you prefer connecting from an already-open Blender window instead of `aker-mcp blender`:

1. Zip the `akermcp_blender` folder and install it from **Edit > Preferences > Add-ons > Install from Disk**, or copy
   the folder into Blender's `scripts/addons`. Enable **AkerMCP**.
2. Start the bridge: `aker-mcp remote` (add `--token <secret>` to keep the same address across runs). It prints
   `ws://127.0.0.1:<port>/?token=<token>`.
3. Paste that address into the addon's preferences, or into the **AkerMCP** tab of the 3D View's sidebar (N), and click
   **Connect**. With `AKER_MCP_REMOTE_URL` set in Blender's environment, the addon connects as soon as it is enabled.

The plug connects on a thread of its own and comes back by itself when the bridge restarts; a token or an origin the
bridge refuses stops it, with the reason in the panel. Every request runs on Blender's main thread, from a timer (GUI)
or `bootstrap.py`'s loop (`--background`).

## What the AI sees

| | |
|---|---|
| Paths | The current scene's objects by their parent chain, `/Rig/Arm`, plus the virtual `/Scene` node for scene settings and scene-level methods (`export_batch`, `export_script`, `get_history`, `clear_history`). |
| Types | The object's type, `Mesh`, `Camera`, `Light`, `Empty`. `query` by type also matches the data's (`PointLight`) and a modifier's or constraint's (`SUBSURF`, `Bevel`); by tag, a collection the object is in. Hidden objects are skipped unless `include_inactive`. |
| Properties | `inspect` lists the object's own (`location`, `rotation_euler`, `scale`, `dimensions`, `parent`, `hide`, `active_material`...), each modifier's (`modifiers.Bevel.width`), the material's Principled inputs (`material.base_color`, `metallic`, `roughness`, `emission_strength`...) and a camera's or light's data (`data.lens`, `data.energy`). Meshes also report `data.vertices`, `data.polygons`, `data.triangles`, `data.uv_layers`, `data.color_attributes`, `bounds_min`, `bounds_max`, and `has_unapplied_scale`. `position` and `rotation` are `location` and `rotation_euler`; `visible` is the opposite of `hide`. |
| Values | Vectors and Eulers `{x, y, z}`, colours `{r, g, b, a}` (a partial object keeps the other components), a datablock its name: `set_property active_material "Red"`. |
| Export & asset methods | `export_glb(path, options)`, `export_fbx(path, options)`, `export_batch(output_dir, options)`, `export_script(path, options)`, `get_history()`, `clear_history()`, `apply_transforms(loc, rot, scale)`, `create_lod(ratio, name, apply_existing)`, `bake_textures(output_dir, options)`. |
| Object methods | `add_modifier(type, name)`, `apply_modifier(name)`, `assign_material(name, create)`, `shade_smooth`, `shade_flat`, `look_at({x,y,z})`, `duplicate(name)`. |
| `execute` | Python (`sys.dont_write_bytecode = True`, so importing local project modules never leaves `__pycache__` behind). `bpy`, `C`, `D`, `mathutils` (`mathutils.noise` seeded deterministically), `Vector`, `Euler`, `Matrix`, `Quaternion`, `Color`, `scene`, `find(path)`, `path_of(obj)`, `log(...)`. The last line's value is returned, or `return x` anywhere; `print` goes to the output. Past `timeout_ms` the script is stopped at its next line. Each successful script is recorded for `export_script` and pushed to undo (GUI). |
| Probes | `sample_state`, `assert_state` and `playtest` take Python expressions: `D.objects['Cube'].location.z`. |
| Screenshots | `take_screenshot` renders with `view_transform: "Standard"` by default (pass `"AgX"`, `"Filmic"`, `"Raw"` or `"scene"` to override), plus optional `save_path` (saves the full-resolution lossless PNG on disk without the 1280px preview cap), `render_engine` (`EEVEE`, `WORKBENCH`, `CYCLES`), `width`, `height`, `samples`, `camera`, `transparent`, and `focus_object` (frames an object with a temporary 3/4 isometric camera). All scene settings are restored afterwards. |
| Scene files | `new_scene` (resets to clean `--factory-startup` + resets session recorder), `open_scene` (`.blend`), `save_scene` (`.blend`). |
| Play | The timeline: `enter_play` plays it at the scene's frame rate, `set_play_pause` holds it, `play_step` moves it by frames, `exit_play` goes back to the frame it started from. |
| Selection, console | `select`/`get_selection` are the active object. What Blender prints on stderr reaches `get_console_logs` as errors. |

Not served: input (Blender has no game to send keys to), `create_sprite` and `create_sound`. `create` makes `Empty`,
`Cube`, `Sphere`, `IcoSphere`, `Plane`, `Cylinder`, `Cone`, `Monkey`, `Camera` and the four lights without operators.

## The shared core

`akermcp_blender/core` is a copy of [`plugs/python/akermcp_core`](../python/akermcp_core): the WebSocket, the protocol
with its main-thread pump, and execute/evaluate, shared with the Unreal plug. Change it there and run
`node tools/sync-python-core.mjs`; CI fails when a copy differs.

## Tests

`test/e2e.mjs` runs `aker-mcp blender` (and the MCP server over stdio) end to end against real Blender:

```bash
dotnet build AkerMcp.sln -c Release
node plugs/blender/test/e2e.mjs [--blender <blender.exe|4.5>] [--gui] [--shots <folder>]
```
