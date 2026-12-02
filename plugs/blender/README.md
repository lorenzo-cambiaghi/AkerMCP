# AkerMCP for Blender

The [AkerMCP](https://github.com/lorenzo-cambiaghi/AkerMCP) addon for Blender (4.2 or later): an AI client inspects the
scene, changes objects, modifiers and materials, runs Python with `bpy`, takes screenshots and exports models into a
game project, through the same tools it uses on Unity, Godot and Stride, over [`aker-mcp remote`](../../docs/remote.md).
Pure Python and the standard library: nothing to `pip install` into Blender.

Development only: whoever holds the bridge's token can run any Python in your Blender.

## Install and connect

1. Zip the `akermcp_blender` folder and install it from **Edit > Preferences > Add-ons > Install from Disk**, or copy
   the folder into Blender's `scripts/addons`. Enable **AkerMCP**.
2. Start the bridge: `aker-mcp remote` (add `--token <secret>` to keep the same address across runs). It prints
   `ws://127.0.0.1:<port>/?token=<token>`.
3. Paste that address into the addon's preferences, or into the **AkerMCP** tab of the 3D View's sidebar (N), and click
   **Connect**. With `AKER_MCP_REMOTE_URL` set in Blender's environment, the addon connects as soon as it is enabled.

The plug connects on a thread of its own and comes back by itself when the bridge restarts; a token or an origin the
bridge refuses stops it, with the reason in the panel. Every request runs on Blender's main thread, from a timer.

## What the AI sees

| | |
|---|---|
| Paths | The current scene's objects by their parent chain, `/Rig/Arm`. Object names are unique in Blender, so the last segment finds the object; a name with a `/` in it cannot be reached by path. |
| Types | The object's type, `Mesh`, `Camera`, `Light`, `Empty`. `query` by type also matches the data's (`PointLight`) and a modifier's or constraint's (`SUBSURF`, `Bevel`); by tag, a collection the object is in. Hidden objects are skipped unless `include_inactive`. |
| Properties | `inspect` lists the object's own (`location`, `rotation_euler`, `scale`, `dimensions`, `parent`, `hide`, `active_material`...), each modifier's (`modifiers.Bevel.width`), the material's Principled inputs (`material.base_color`, `metallic`, `roughness`, `emission_strength`...) and a camera's or light's data (`data.lens`, `data.energy`). Any other RNA path works too: `data.vertices`, `modifiers.0.levels`. `position` and `rotation` are `location` and `rotation_euler`; `visible` is the opposite of `hide`. |
| Values | Vectors and Eulers `{x, y, z}`, colours `{r, g, b, a}` (a partial object keeps the other components), a datablock its name: `set_property active_material "Red"`. |
| Methods | `export_glb(path)`, `export_fbx(path)` (the object and its children; folders are made, a relative path is relative to the `.blend`), `add_modifier(type, name)`, `apply_modifier(name)`, `assign_material(name, create)`, `shade_smooth`, `shade_flat`, `look_at({x,y,z})`, `duplicate(name)`. |
| `execute` | Python. `bpy`, `C`, `D`, `mathutils` (and `Vector`, `Euler`, `Matrix`, `Quaternion`, `Color`), `scene`, `find(path)`, `path_of(obj)`, `log(...)`. The last line's value is returned, or `return x` anywhere; `print` goes to the output. Past `timeout_ms` the script is stopped at its next line (a call into Blender's C code, a render, runs to its end first). Each script is one step of Blender's undo. |
| Probes | `sample_state`, `assert_state` and `playtest` take Python expressions: `D.objects['Cube'].location.z`. |
| Screenshots | `view: "game"` renders the scene's camera with the scene's engine (at most 1280 pixels wide and 16 samples, settings put back); `"scene"` is the 3D viewport as drawn, overlays included. Without a window (`blender -b`) both are the camera's render. The first EEVEE render compiles its shaders and takes a few seconds. |
| Play | The timeline: `enter_play` plays it at the scene's frame rate, `set_play_pause` holds it, `play_step` moves it by frames (drivers, physics and the animation follow), `exit_play` goes back to the frame it started from. |
| Selection, console | `select`/`get_selection` are the active object. What Blender prints on stderr (a driver's or an addon's traceback) reaches `get_console_logs` as errors, a hundred lines a second at most. |
| Undo | Each `set_property`, `call_method`, `create`, `delete` and `execute` is one step of Blender's undo history (not in the background, which keeps none). |

Not served: input (Blender has no game to send keys to), `create_sprite` and `create_sound` (no import yet), scene
files. `create` makes `Empty`, `Cube`, `Sphere`, `IcoSphere`, `Plane`, `Cylinder`, `Cone`, `Monkey`, `Camera` and the
four lights, without operators.

## The shared core

`akermcp_blender/core` is a copy of [`plugs/python/akermcp_core`](../python/akermcp_core): the WebSocket, the protocol
with its main-thread pump, and execute/evaluate, shared with the Unreal plug. Change it there and run
`node tools/sync-python-core.mjs`; CI fails when a copy differs.

## Tests

`test/e2e.mjs` runs the bridge, Blender with the plug and the MCP server, and drives Blender through the tools as an AI
client would: 21 checks in the background (`blender -b`, the test script's loop as its frame) or 22 with `--gui` (the
addon registered, its timer running the plug, the viewport captured, undo checked). Seen on Windows with Blender 4.5.2.

```
dotnet build AkerMcp.sln -c Release
node plugs/blender/test/e2e.mjs [--blender <blender.exe>] [--gui] [--shots <folder>]
```
