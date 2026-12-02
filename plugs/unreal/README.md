# AkerMCP for Unreal Editor

The [AkerMCP](https://github.com/lorenzo-cambiaghi/AkerMCP) plug for Unreal Engine 5 (the editor's Python): an AI client
inspects the level, changes actors and their components, runs Python with `unreal`, takes screenshots of the level
viewport and plays in the editor, through the same tools it uses on Unity, Godot and Stride, over
[`aker-mcp remote`](../../docs/remote.md). Pure Python and the standard library: nothing to `pip install`, no C++ to build.

Development only: whoever holds the bridge's token can run any Python in your editor.

## Install and connect

1. Enable **Python Editor Script Plugin** (Edit > Plugins), and restart the editor.
2. Copy the `akermcp_unreal` folder, and `init_unreal.py` if you want it to connect by itself, into your project's
   `Content/Python` (create it). Unreal adds that folder to Python's path and runs `init_unreal.py` at every start.
3. Start the bridge: `aker-mcp remote` (add `--token <secret>` to keep the same address across runs). It prints
   `ws://127.0.0.1:<port>/?token=<token>`.
4. Connect: set `AKER_MCP_REMOTE_URL` to that address before starting the editor (with `init_unreal.py` in place), or
   from the Output Log's Python console: `import akermcp_unreal; akermcp_unreal.start("ws://...")`.
   `akermcp_unreal.stop()` disconnects, `akermcp_unreal.status()` says how it stands.

The plug connects on a thread of its own and comes back by itself when the bridge restarts; a token or an origin the
bridge refuses stops it, with the reason in the Output Log. Every request runs on the editor's game thread, from a
Slate post-tick callback.

## What the AI sees

| | |
|---|---|
| Paths | The level's actors by their attach parent chain, by label: `/Rig/Arm`. Two siblings with the same label are `Cube[0]` and `Cube[1]`, as on every AkerMCP engine. |
| Types | The actor's class, `StaticMeshActor`, `PointLight`, `CameraActor`. `query` by type also matches a component's class; by tag, one of the actor's tags. Actors hidden in the editor are skipped unless `include_inactive`. |
| Properties | `location`, `rotation`, `scale` (and `position`), `label`, `hidden`, `tags`; a component's editor properties by its name or class, `StaticMeshComponent0.static_mesh`, `LightComponent0.intensity`; any other of the actor's editor properties by name. A struct's member writes through: `StaticMeshComponent0.relative_scale3d.z`. |
| Values | Vectors `{x, y, z}`, rotators `{roll, pitch, yaw}`, colours `{r, g, b, a}` (a partial object keeps the other members), an object its path (`/Engine/BasicShapes/Cube.Cube`, which is also how one is set), an enum its name, any other struct its text form. |
| Methods | `set_mesh(asset_path)`, `set_material(asset_path, index)`, `look_at({x,y,z})`, `add_tag(tag)`, and any method of the actor's Python class by name (`set_actor_hidden_in_game`, `get_components_by_class`...). |
| `execute` | Python. `unreal`, `actors()`, `find(path)`, `path_of(actor)`, `editor_world()`, `game_world()` (the Play In Editor world, or None), `selected()`, `log(...)`. The last line's value is returned, or `return x` anywhere; `print` goes to the output. Past `timeout_ms` the script is stopped at its next line. |
| Probes | `sample_state`, `assert_state` and `playtest` take Python expressions: `find('/Player').get_actor_location().z`, or the game's own through `game_world()`. |
| Undo | Each `set_property`, `call_method`, `create`, `delete` and `execute` is one transaction of the editor's undo. |
| Screenshots | The first level viewport, as the editor's high-resolution screenshot takes it (1280x720): `view: "scene"` with the editor's gizmos, `"game"` without; during Play In Editor, the game. |
| Play | Play In Editor: `enter_play`, `exit_play`; `set_play_pause` is the game's own pause (the world stops, the editor goes on); `play_step` lets that many game frames through and pauses again. `frameCount` counts the game's frames, not the editor's. |
| Selection, console | `select`/`get_selection` are the editor's actor selection. What Python prints on stderr (a script's traceback) reaches `get_console_logs` as errors; the editor's own Output Log does not, Python has no way to listen to it. |

Not served: input (the plug declares none, so `send_input` answers that Unreal does not support it),
`create_sprite`/`create_sound`, level files. `create` makes `Cube`, `Sphere`, `Cylinder`, `Cone`,
`Plane` (Unreal's basic shapes), `Camera`, `Light`, `Empty` (a Note), or any actor class by name.

## The shared core

`akermcp_unreal/core` is a copy of [`plugs/python/akermcp_core`](../python/akermcp_core): the WebSocket, the protocol
with its main-thread pump, and execute/evaluate, shared with the Blender addon. Change it there and run
`node tools/sync-python-core.mjs`; CI fails when a copy differs.

## Tests

`test/e2e.mjs` makes a probe project in a temporary folder (the Python plugin on, the basic template level, this plug in
`Content/Python`), starts the bridge, the editor and the MCP server, and drives the editor through the tools as an AI
client would (25 checks, seen on Windows with Unreal Editor 5.8).

```
dotnet build AkerMcp.sln -c Release
node plugs/unreal/test/e2e.mjs --editor <UnrealEditor.exe> [--shots <folder>] [--startup-minutes <n>]
```

The first start of an engine compiles its shaders, for many minutes; `--startup-minutes` (60 by default) is how long it
waits for the editor to connect.
