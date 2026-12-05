# `aker-mcp remote`: engines that are not a C# editor

Unity, Godot and Stride load AkerMCP as a C# plugin inside the editor. An engine scripted in JavaScript,
Python or Lua cannot, so `aker-mcp remote` stands in for that plugin: a bridge process that the engine's
**plug** connects to over a local WebSocket. To the MCP server the bridged engine is one more editor on a
pipe, found the same way and driven by the same tools: `inspect`, `query`, `get_property`, `set_property`,
`call_method`, `execute`, `take_screenshot`, `enter_play`, `send_input`, `sample_state`, `assert_state`,
`playtest`, `create_sprite`, `create_sound`.

```
AI client ⇄ aker-mcp (MCP server) ⇄ pipe ⇄ aker-mcp remote ⇄ WebSocket, JSON-RPC 2.0 ⇄ plug inside the engine
```

The plug is the only part written per engine, in the engine's own language. This page is its contract.

> **Status.** The bridge and this protocol are tested end to end by the loopback suite, with a plug written
> in C# that speaks the protocol as a JavaScript one would. The first plug for a real engine is three.js
> ([`plugs/three`](../plugs/three/README.md), with `aker-mcp three` below), run end to end in a headless Chrome; the
> second is C++ ([`plugs/cpp`](../plugs/cpp/README.md)), run end to end with a small engine of its own; the third is
> Blender ([`plugs/blender`](../plugs/blender/README.md)), run end to end in Blender 4.5 with and without its window; the
> fourth is Unreal Editor ([`plugs/unreal`](../plugs/unreal/README.md)), run end to end in Unreal Editor 5.8 with a probe
> project of its own. Blender and Unreal share a Python core, whose checks run in plain CPython
> (`plugs/python/test`). All of it has only run on Windows.

## Running it

```
aker-mcp remote [--port <n>] [--allow-origin <origin>]... [--token <secret>]
```

It prints the address the plug connects to, with this session's token:

```
Connect the plug to:
  ws://127.0.0.1:53817/?token=Qm9i...
```

`--port 0` (the default) takes any free port. The token is a new random one each run, unless `--token`
or `AKER_MCP_REMOTE_TOKEN` gives one (16 characters or more), which is how a dev server can hand the same
token to its page across restarts. The MCP client needs no change: the server finds the bridged engine as
soon as its plug has said hello, and `engine_status` lists it with its `executeLanguage`.

## Who may connect

A port on `127.0.0.1` is reachable by every program on the machine and by every page open in the browser.
The bridge checks, in this order, before the WebSocket is opened:

1. **Loopback only.** It listens on `127.0.0.1`, never on another interface.
2. **Origin.** A browser always sends `Origin`. A page served from `localhost`, `127.0.0.1` or `[::1]`, on any
   port, is let through; any other origin is refused with 403 unless named with `--allow-origin`. A page on
   the web that guessed the port is refused before its token is even looked at, and so is a DNS-rebinding page,
   whose origin is still its own domain. A program that is not a browser sends no `Origin`.
3. **Token.** `?token=<token>` in the URL, or `Authorization: Bearer <token>`. Missing or wrong: 401. It is
   compared in constant time. Give it to the plug by a way a foreign page cannot read: an environment variable
   of the dev server, an addon preference, a command-line argument.
4. **One plug at a time.** A second connection while one is open gets 409.

Anyone holding the token can do whatever `execute` can do in the engine: treat it as a password for the session.
The token keeps the WebSocket, the plug's way in. Once a plug is connected, its engine is on a pipe for the AI's
server like Unity's, Godot's and Stride's, and that pipe takes the requests of any program this user runs, as theirs
do: the token protects from web pages and from other users' programs, not from your own.

## The protocol

JSON-RPC 2.0, one message per WebSocket text message (its frames may be fragmented, and are put back together). The plug calls the bridge once, with `hello`, and may send
`log` notifications; after that it is the bridge that calls and the plug that answers. A request the plug
cannot serve is answered with a JSON-RPC error (`{"code": -32000, "message": "..."}`): the message reaches the
AI as the tool's error, so it should say what went wrong in words.

Values are JSON both ways. The bridge does not convert them: `{"x":1,"y":2,"z":3}` arrives at the plug as that
object, and turning it into a `THREE.Vector3` or a `mathutils.Vector` is the plug's work. Paths are the plug's
own, absolute and slash-separated (`/Player/Gun`); the bridge passes them back as it received them.

A message larger than 64 MB ends the session. A plug that says no hello within 10 s is disconnected.

### hello

The plug's first message, a request:

```json
{"jsonrpc":"2.0","id":1,"method":"hello","params":{
  "protocol": 1,
  "engine": "three.js",
  "version": "0.170.0",
  "language": "javascript",
  "capabilities": ["execute", "capture", "play", "input"],
  "project": "C:/games/my-vite-app",
  "window": "My Vite App",
  "pid": 0
}}
```

| Field | |
|---|---|
| `protocol` | `1`. Any other number is refused. |
| `engine`, `version` | What `engine_status` shows; `engine` is also what a server can be pinned to (`AKER_MCP_ENGINE`). It names a file and a pipe, so it is letters, digits, spaces and `. _ + -`, starting with a letter or a digit, 64 at most. |
| `language` | The language `execute` and `evaluate` take: `javascript`, `python`, `lua`, or `path` for an engine with no scripting language (a probe is then `/Player:position.y`). Required when `capabilities` has `execute` or `evaluate`. |
| `capabilities` | What the plug serves beyond the scene, from the list below. A tool whose capability is missing answers that the engine does not support it. With neither `execute` nor `evaluate`, `engine_status` shows `executeLanguage` as `none`. |
| `project` | The project folder, if there is one: the `project://info` resource and `engine_status` show it, and `write_script` writes inside it. |
| `assets` | A folder inside `project` (`public/aker`) where the bridge writes the files of `create_sprite` and `create_sound` before handing them over: a plug that cannot write files (a page) still gets them on disk. It may not climb out of the project. |
| `window` | A substring of the engine window's title. When the plug does not inject input itself, the server focuses this window and types at OS level; without it, input is refused, never sent to some other window. |
| `pid` | The engine's process id, if it knows it (Blender does, a page does not); `0` otherwise. When the plug does not capture, the server captures this process's main window, or with no `pid` the `window` by its title; with neither, `take_screenshot` is refused. |

The answer is `{"protocol":1,"server":"aker-mcp","version":"..."}`. A malformed hello is answered with an
error that names the fields it needs, and the plug may send it again.

| Capability | Methods the plug then serves |
|---|---|
| (always) | `scene.*`, `node.*` |
| `execute` | `execute`, `evaluate` |
| `evaluate` | `evaluate` alone: probes without code. The server's `execute` then answers that the engine runs no code. |
| `capture` | `capture` with `view` |
| `capture_options` | `capture` also takes `focus_object` (frame that object), `view_transform`, `render_engine`, `width`, `height`, `samples`, `camera`, `transparent` and `full_resolution`, and puts the scene's settings back afterwards. Without it the bridge sends `view` alone and refuses `focus_object`, rather than pass on a picture that was never framed. |
| `play` | `play.state`, `play.enter`, `play.exit`, `play.pause`, `play.step` |
| `input` | `input.send` |
| `selection` | `editor.selection.get`, `editor.selection.set` |
| `scene_files` | `scene.current`, `scene.new`, `scene.open`, `scene.save` |
| `sprite` | `import.sprite` |
| `sound` | `import.sound` |

### log (plug → bridge, notification)

```json
{"jsonrpc":"2.0","method":"log","params":{"level":"error","message":"Uncaught TypeError: ..."}}
```

`level` is `error`, `warning`, `info` or `debug`. The last 500 lines are what `get_console_logs` returns: send the
engine's console errors here, or the AI cannot see them.

### Scene

A **node** is `{"path": "/Player", "name": "Player", "type": "Group"}`; `name` defaults to the last segment of
`path` and `type` to `Object`.

| Method | Params | Result |
|---|---|---|
| `scene.roots` | | `[node, ...]` |
| `scene.node` | `{path}` | `node`, or `null` when there is none |
| `scene.children` | `{path}` | `[node, ...]` |
| `scene.query` | `{type, name, tag, max, includeInactive}`, each may be null; `name` may hold `*` | `[node, ...]` |
| `scene.create` | `{type, name, parent}` | the new `node` |
| `scene.delete` | `{path, recursive}` | `true` if deleted |
| `scene.count` | | number of nodes |

### Nodes

| Method | Params | Result |
|---|---|---|
| `node.properties` | `{path}` | `[{name, type, canRead, canWrite, value}, ...]`: what `inspect` shows, at any depth |
| `node.methods` | `{path}` | `[{name, returnType, parameters: [{name, type, optional}]}, ...]` |
| `node.components` | `{path}` | `[{name, type, enabled}, ...]`, or `[]` for an engine without components |
| `node.get` | `{path, property}` | the value, as JSON |
| `node.set` | `{path, property, value}` | anything; an error if it could not be set |
| `node.call` | `{path, method, args: [...]}` | the method's result, as JSON |

`property` is the dot path the AI wrote (`position.x`, `material.color`). The plug decides what it means; the
names it lists in `node.properties` are the ones the AI will use.

### execute and evaluate

| Method | Params | Result |
|---|---|---|
| `execute` | `{code, timeoutMs}` | `{success, returnValue, output, error}` |
| `evaluate` | `{expressions: ["...", ...], timeoutMs}` | `[{value} or {error}, ...]`, one per expression, in order |

`execute` runs a script in the plug's language; `returnValue` may be any JSON. `evaluate` is how `sample_state`,
`assert_state` and `playtest` read the game: every expression is evaluated in the **same frame**, and one that
throws is that entry's `error`, not the call's. On Unity, Godot and Stride the server wraps these expressions in
C# itself; for a plug it never does, since a JavaScript engine could not parse the wrapper. The bridge waits
`timeoutMs` plus 5 s.

### Capture, play, input

| Method | Params | Result |
|---|---|---|
| `capture` | `{view: "game" or "scene", focus_object?, view_transform?, render_engine?, width?, height?, samples?, camera?, transparent?}` | `{mime: "image/png", data: "<base64>"}` |
| `play.state` | | `{isPlaying, isPaused, time, frameCount, fps}` |
| `play.enter`, `play.exit` | | the state after |
| `play.pause` | `{paused}` | the state after |
| `play.step` | `{frames}` | the state after |
| `input.send` | `{events: [{type, key, button, action, pressed, x, y, holdMs}, ...]}` | `{success, dispatched, error}` |
| `editor.selection.get` | | the selected node's path, a string, or `null` |
| `editor.selection.set` | `{path}` | anything; an error if it cannot be selected |

After `play.enter` the server polls `play.state` until it says `isPlaying: true`, for up to 8 s; a game that
never says so did not start, and a `playtest` on it fails. Key names are canonical (`Space`, `Enter`, `Up`, `W`). A plug
that answers `input.send` with `{"supported": false}` hands the events to the server's OS-level path, into the
hello's `window`.

### Sprites and sounds

`create_sprite`, `create_sound` and `create_music` are drawn and synthesized by the server; the plug only puts
the file in its project and, if asked, in the scene.

| Method | Params | Result |
|---|---|---|
| `import.sprite` | `{name, file, png: "<base64>", pixelsPerUnit, pivot: {x, y}, filter: "smooth" or "point", scenePath, position}` | `{assetPath, nodePath, message}` |
| `import.sound` | `{name, file, wav: "<base64>", volume, loop, autoPlay, scenePath, position}` | `{assetPath, nodePath, message}` |

`position` is `{x, y, z}` or null. `nodePath` is null when nothing was placed. `file` is the project-relative path
the bridge already wrote the bytes to (`public/aker/coin.png`, the name reduced to letters, digits and `. _ -`), or
null when the hello gave no `project` and `assets`.

### Timeouts

The bridge waits 10 s for a scene or node call, 20 s for a capture, a play call, input or an import (`play.step` adds 100 ms per frame, up to 600 frames / 80 s), and `timeoutMs` plus 5 s for `execute` and `evaluate`. A plug that needs to run on its engine's own thread (a render loop, Blender's main thread) queues the call there and answers when it has run.

## three.js: `aker-mcp three <url>`

For a three.js app nothing needs installing in it:

```
aker-mcp three http://localhost:5173 [--project <dir>] [--browser chrome|edge|chromium|<path>] [--headless] [--size WxH] [--port <n>]
```

It runs the bridge, opens the page in a Chrome or Edge of its own (a fresh temporary profile) and, through the
DevTools protocol, puts the plug in the page before the app's first script, for the page's origin only. The plug
attaches when three.js announces its renderer and the app draws a scene with a camera. The bridge itself takes the
screenshots (`Page.captureScreenshot`, HTML included) and sends the input (the browser's own trusted key and mouse
events, mouse coordinates in the page's CSS pixels). Ctrl+C or closing the browser stops it and deletes the profile;
on Windows a bridge killed outright takes its browser with it. Files go to the `--project` folder whatever the page
says. While the browser runs, its DevTools port is open on 127.0.0.1 to the programs of this machine (not to web
pages), as for any Chrome started with remote debugging. The page's Content-Security-Policy is left as it is: a page
that forbids `'unsafe-eval'` gets an `execute` that says so.

The same plug works from the app's own code with `attach()`, against `aker-mcp remote`. What the AI sees, and how
play and pause map onto a page's frame loop, is in [plugs/three](../plugs/three/README.md).

## C++: `akermcp_plug.hpp`

An engine written in C++ includes one header ([`plugs/cpp`](../plugs/cpp/README.md)), implements `akermcp::Engine`
(its scene, and whichever of capture, play, input and a scripting language it has) and calls `plug.update()` once a
frame on its main thread: the requests wait for it there, so the engine is never called from another thread. Without
a scripting language its probes are `path` expressions, `/Player:position.y`, which `assert_state` and `playtest`
compare like any other.

## Blender: `aker-mcp blender` and `plugs/blender`

Launch Blender directly without installing an addon:

```
aker-mcp blender [--background] [--name <label>] [--blend <file>] [--blender <exe|ver>] [--project <dir>] [--port <n>]
```

It starts the bridge, stages the embedded Python plug ([`plugs/blender`](../plugs/blender/README.md)), runs Blender with
`--factory-startup` (built-in driver loop in `--background`, addon timer in GUI mode), and prints the instance label/PID
so parallel agents can pass `engine: "<label>"` on every MCP tool call without colliding. Supports game-ready GLB/FBX
export with linear colour-space reporting, batch kit export (`export_batch`), session-to-script recording
(`export_script`), calibrated comparison renders (`view_transform: "Standard"` default, `focus_object`), `.blend` scene
files (`scene_files`), LOD creation (`create_lod`), and Cycles texture baking (`bake_textures`).

## Unreal Editor: `plugs/unreal`

Python in the editor ([`plugs/unreal`](../plugs/unreal/README.md)), in the project's `Content/Python`: the level's actors
by label along their attach chain, their transform, components and editor properties, `execute` and the probes in Python
with `unreal`, the level viewport's screenshot, and Play In Editor with the game's own pause and frame steps. Each change
is one transaction of the editor's undo. Requests run on the game thread from a Slate post-tick callback; a screenshot,
which the editor writes a frame later, is answered when it is there.

The Blender addon and the Unreal plug share their Python core (`plugs/python/akermcp_core`: the WebSocket, the protocol
and its main-thread pump, execute and evaluate), each carrying a copy so that it installs as one folder;
`tools/sync-python-core.mjs --check` keeps the copies in step, and its checks run without an editor:
`python -m unittest discover -s plugs/python/test`.

## Not bridged yet

`refresh_scripts` and compile errors, builds, and asset search answer that the engine does not support them. `scene_files`
(`open_scene`, `save_scene`, `new_scene`) and `focus_object` are supported by plugs that declare them (such as Blender).
`inspect` asks for children, properties, methods and components in separate calls; on a local socket each costs well under
a millisecond.
