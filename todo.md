# todo

What is left after the ui_action work, and why each item is still open. Written so that
picking one up does not require reconstructing the reasoning first.

## macOS: written, never executed

The whole macOS half of `ui_action` compiles and has never run on a Mac. It is not a
stub — `MacInputInjector` (Quartz `CGEvent`), plus window geometry, by-title capture,
window listing and popup composition in `MacScreenCapture` — but nothing there has been
observed working.

**Start here:** `dotnet run --project tools/AkerMcp.UiProbe -- coords "<window>"`. It moves
the pointer to points read off a screenshot and asks the OS where it landed. Zero means the
capture and the coordinate conversion agree, and only the input path is left to check. A
non-zero number means the picture is the problem, not the keycodes — which is the mistake
that cost the most time on Windows.

Then, in order of how likely they are to be wrong:

- [ ] **The ANSI keycode table behind `key`.** Virtual keycodes are keyboard *positions*.
      The table assumes a US layout, which is the convention shortcuts are written in, but
      it is a table of magic numbers nobody has exercised.
- [ ] **The click-state field for double clicks.** A double click on macOS is not two clicks
      close together: it is one click whose `kCGMouseEventClickState` says 2. If double
      clicks behave as two single clicks, this is why.
- [ ] **Focus through System Events.** `FocusWindowByTitle` shells out to `osascript`
      because window ordering belongs to the owning app and CoreGraphics will not do it.
      Needs Accessibility permission; check the failure message is the one that appears.
- [ ] **Popup composition.** `CGWindowListCreateImageFromArray` should put a window and its
      open menus in one image, bounded by the window's own rect. `shot` with a menu open
      answers this at a glance: if the menu is missing, the picture lies exactly the way the
      Windows one did before it was fixed.
- [ ] **The fixes made from reading alone (2026-09-23).** Scrolling moved to the
      non-variadic `CGEventCreateScrollWheelEvent2` (the variadic one reads its second wheel
      off the stack on Apple Silicon); `AXIsProcessTrusted` and the key-down flag are marshalled
      as one byte; a `send_input` button press happens where the pointer really is
      (`CGEventGetLocation`), and a move with a button held posts a drag; `osascript` gets a
      real 4-second timeout and names the Automation permission. A scroll in both directions
      and a `send_input` press/move/release drag check the first two at a glance.
- [ ] **Whether the client/window offset exists at all.** It should not: the capture is at
      nominal resolution and the bounds are in points. That is an assumption, and `coords`
      is what turns it into a measurement.

Both **Accessibility** and **Screen Recording** permission are required. The tools name the
right settings pane when they are missing.

## After the November 2026 review: compiled, not yet seen running

Every item of `IMPROVEMENT_PLAN.md` was checked against the code, and the real ones are fixed.
What the loopback covers is tested; the editor halves below compile (Unity against the 6000.6
assemblies, Godot in Debug and ExportRelease, Stride against a local Game Studio build) and have
not run inside an editor. First smoke test on each, in order of risk:

- [ ] **Unity: the DLLs moved to `Editor/Plugins`.** An existing install must have its old
      `Plugins` folder moved, metas included — copied alongside, Unity sees every assembly twice.
      That includes a copy of the plugin placed in a project by hand; `copy-dlls` migrates the sample.
- [ ] **Unity: execute's reference and snippet caches**, `#line` numbers, bare expressions; the
      scene manager refusing a save without a path and an open over unsaved changes.
- [ ] **Godot: undo** for create, delete and placed sprites/sounds; `save_scene` through the
      editor (no more "newer on disk" prompt); importers writing an ext_resource, not inline data.
- [ ] **Godot: `set_property` undo.** The Godot property a path lands in (`position` for `position.x`,
      the material's `albedo_color` for `material.albedo_color`) is read before and after the write and
      recorded with `AddDoProperty`/`AddUndoProperty`; `set_properties` gathers its edits into one action,
      undone in reverse. The Inspector's group headers named like a property ("Material", "Texture",
      "Transform") are skipped; an Array or Dictionary is copied before an element write; a resource's
      change is committed by running it, so the editor saves it. A C# member a tool script does not export,
      or an element of a list of resources, changes without a step. Compiled against 4.4, never run in its editor.
- [ ] **Godot: execute.** The project assembly is loaded from memory (empty `Location`), so the
      old reference builder probably left out `ScriptGlobals` and execute could not compile at
      all. The new one reads it from `.godot/mono/temp/bin`; whether 4.4 loads the same way is
      unverified.
- [ ] **Stride: a Launcher install.** Its assemblies live one per NuGet package, so the installer
      now gathers them; only a fake layout built from a local Stride 4.4 build's packages was tried.
- [ ] **Builds off the editor thread, and cancelled.** Godot's export and Stride's build go through
      `IAsyncBuildManager` and the shared `ProcessRunner`, which the loopback checks on a real child
      process (arguments, timeout, cancel, the tree killed); cancelling `build_player`, or its deadline
      passing, sends `cancel_request`, and the plugin cancels the build. Neither engine's build has been
      run this way in its editor. Unity's stays on the main thread: `BuildPipeline` must run there.
- [ ] **Stride: placed sprites** are real entities now, referencing the sheet through
      `AttachedReferenceManager.CreateProxyObject`.
- [ ] **Stride: `create_sound` and `create_music`.** The sound asset and the emitter were built by
      `StrideSoundImporter` against Game Studio's assemblies in a console check (the asset serializes as
      `!Sound` with its source, `Spatialized` and `StreamFromDisk`; the emitter holds a proxy with the asset's
      id and url); the import, the placement, its undo, the ffmpeg compile and the sound playing have not run
      in Game Studio.

## Unity editor checks

- [ ] **`FindObjectsSortMode` is obsolete in Unity 6000.6**: `UnitySceneGraph.cs`, `UnityOwnCopy.cs` and
      `DynamicEvaluatorV2.cs` call the `FindObjectsByType` overloads that take it (CS0618, seen in the v1.9.0 build). Still
      compiles. Before changing it, check from which Unity version the overloads without it exist: the older editors
      the plugin runs in may need the old call behind a version define.

`samples/unity/Assets/Editor/AkerMcpEditorChecks.cs` runs the adapter's undo mechanics inside a real
Unity editor, where the loopback cannot reach. Requests go through the plugin's own dispatcher, and it
cleans up after itself:

```
Unity.exe -batchmode -projectPath samples/unity -executeMethod AkerMcpEditorChecks.Run -logFile checks.log
```

The exit code is 0 or 1; grep the log for `[checks]`. Measured with it in 6000.6.5 (40 checks, each
mechanism sabotaged once):
- Without a new undo group, a create and the edits after it came back as one Ctrl+Z.
- A group opened when a request starts, rather than at its first change, cut a user's drag in two
  when a read landed in the middle of it.
- Without `Undo.RecordObject`, a script field written by `set_property` did not make the scene dirty.
- `RecordObject` alone does not mark an asset reached through the path, which is what `SetDirty` is for.
  Marking every object on the path instead made the scene dirty for an asset edit.
- `EditorSceneManager.SaveScene` writes changed assets too, as File > Save does.
- `renderer.material` logs an Error in edit mode, once per renderer, and its copy outlives Ctrl+Z.
- A prefab instance edit survives save and reload even without the explicit override record.

Not covered yet:
- [ ] **Ctrl+Z from the keyboard in an open editor**, and the Edit menu's label. `Undo.PerformUndo`
      is the same operation, but it has only been driven from the checks.
- [ ] **Play Mode.** `set_property` records undo there too, and it only marks assets changed.
- [ ] **Pause AI, Read-only and Recent activity in the window, clicked.** The consent object and its
      SessionState are checked in batchmode, the gate and the log in the loopback; the panel itself has only
      compiled.
- [ ] **`add_primitive` on Godot and Stride.** Each variant compiles (Godot.NET.Sdk 4.4, Stride's runtime DLLs);
      none has been attached to a node or entity and played. On Stride `add_primitive` needs `path`.
- [ ] **Godot `set_property` on a script's exported fields.** In the editor a C# script without `[Tool]` is a
      placeholder: its node is the engine class, so reflection does not find `MoveSpeed`. A fallback to Godot's
      own `Set`/`Get` would cover it, and GDScript nodes too; until then the hint says `node.Set` in `execute`.
- [ ] **DontDestroyOnLoad paths.** They join the roots in Play Mode, which batchmode does not enter: the
      siblings `Name[i]`, additive scenes, Prefab Mode, disabled objects in `query` and an undefined tag are
      checked; a persistent manager is not. Stride's and Godot's paths use the same rule (`ScenePaths`) and
      compile; neither has run it in its editor.

## The `upm` branch: tried against a local remote, not yet published

`upm-branch.ps1` builds the package a git URL installs (`plugins/unity` at the released commit, plus the
editor DLLs that are not in git), and `publish-release.ps1` publishes it after the assets unless `-SkipUpm`.
Tried with a local bare repository as the remote: a fresh 6000.6.5 project installed
`git+file:///…/upm-remote.git#upm-v1.7.0` and compiled AkerMcp and AkerMcp.Editor with no error and no
missing-meta warning. A second version pushed to the same remote moved `upm` forward, and the
project following `#upm` picked it up. Pushing again a version already there changes nothing.

- [ ] **The first real release with it** (v1.8.0): the URL on GitHub, from a project that has never
      seen the plugin, and updating a `#upm` install from the Package Manager.

Cost, decided for now: `upm` lives in this repository, so every clone and every plain `git fetch`
downloads it too, about 11 MB of DLLs, growing when Roslyn or Shared change. A separate repository
(AkerMCP-upm) would spare contributors that, at the price of a second repository to publish to.

## Setup and updates (v1.7.0): what was seen working, and what was not

`Shared/Setup` (client catalog, config patcher, installed server, entry classification) is shared by
`aker-mcp setup`/`doctor` and the Unity window. Seen working on Windows: the loopback checks of
every mechanism (each sabotaged once); `setup --dry-run` and `doctor` against real client configs,
including Claude Code's per-project entries; the npm launcher downloading v1.6.0 from the release
and, with a newer launcher than any release, starting the server on disk and failing the background
download cleanly; the Unity side in a batchmode Unity 6000.6.5 — UnityWebRequest to the API and to
the release, the zip unpacked by Unity's Mono, a config written and read back. Writing
`~/.claude.json` while Claude Code runs is safe: a probe key survived a save of a running session.

- [ ] **The Unity window, clicked.** Connect with its progress bar, Update after a plugin update,
      Apply, Disconnect, Repair, Replace; the console line about clients on another server version.
      Only compiled and run headless so far.
- [ ] **Update to v… in the window**: `AssetDatabase.ImportPackage` over the installed plugin, whose
      DLLs the editor has loaded. The first real test is the first release after v1.7.0.
- [ ] **`cleanup` on macOS and Linux.** On Windows a real server running from a version folder was reported and
      left whole, and a dry run against this machine's configs kept the version Claude Code's per-project entry
      names. On macOS and Linux a running binary does not lock its folder: it is deleted and the process keeps
      running, so only the configs protect a version there.
- [ ] **Codex and Cline, started by the client.** The Codex table was written to a copy of a real
      `~/.codex/config.toml` and removed byte for byte; Cline's entry was only dry-run against a real
      `~/.cline/data/settings/cline_mcp_settings.json`. Neither client has started the server yet.
- [ ] **macOS and Linux paths** of `ServerInstall` and the npm launcher (folders, `chmod`, the
      Rosetta x64 build on Apple Silicon): written, never run there.
- [ ] **Publish the launchers from a workflow.** With v1.8.0 both went out by hand, after the GitHub
      Release (the npm launcher downloads the server from it) and before the README reached `main`:
      `aker-mcp` 1.8.0 on npm, and `AkerMcp.Server` on NuGet for the first time. nuget.org now steers
      push rights to Trusted Publishing and keeps API keys short-lived; a workflow on
      `release: published` that packs `Server` and pushes through Trusted Publishing needs no key,
      and npm's trusted publishing from GitHub Actions would cover `packages/npm` the same way.

Not built:

## `aker-mcp remote`: tested with a plug written for the test, and with three.js

The bridge (`Server/Remote/`, protocol in `docs/remote.md`) runs end to end in the loopback suite: a plug written
in C# over `ClientWebSocket`, speaking JSON-RPC as a JavaScript one would, is found by the server through its lock
file and driven by `inspect`, `get_property`, `set_property`, `call_method`, `execute`, `query`, `take_screenshot`,
`sample_state`, `playtest` and `create_sprite`. The doors were tried the same way: no token and a wrong one (401), a
web page's origin (403), a second plug (409), an `execute` announced without its language. Every check was seen
failing with its mechanism sabotaged: the JSON passed through as JSON, the probes sent to `evaluate` instead of
wrapped in C#, the language in the lock file, the hello's check, the engine window that is not the bridge's.

- [ ] **`inspect`'s separate calls** for children, properties, methods and components: one `node.describe` would
      make them one. Not measured on three.js, where nothing felt slow on a twelve-object scene.
- [ ] **macOS and Linux.** The handshake is done by hand on a `TcpListener` (`HttpListener` needs a URL
      reservation on Windows); nothing there has run off Windows.
- [ ] **OS-level input and capture into the plug's window.** Without `input` or `capture`, the server works in the
      window the hello names. Tested only up to `get_window_info` naming that window and not the bridge's console:
      a loopback check must not type into the desktop.

Not bridged: scene files, `refresh_scripts` and compile errors, builds, asset search, `focus_object`. They answer
that the engine lacks them, as on an editor that does.

### three.js (`plugs/three`, `aker-mcp three`)

Seen working on Windows, in a headless Chrome (`plugs/three/test/e2e.mjs`, 20 checks, against `samples/threejs`, a
game with no AkerMCP in it): with `aker-mcp three`, the page found as an engine, query, inspect, set_property on a
material and a light, JavaScript execute with THREE, the browser's screenshot, a playtest whose jump is a trusted
key event and whose assertions are JavaScript, exit_play freezing the frame loop and play_step running exactly the
frames asked, create_sprite writing `public/aker` and placing a sprite, the console's errors, no plug on another
origin in the same tab (still none once that page has loaded), a closed browser ending the bridge and its profile
deleted, and a bridge killed outright taking its browser with it. With `attach()` from the app against
`aker-mcp remote`: execute, the canvas captured at the end of a frame and once while frozen, a playtest with DOM key
events. In Node (`npm test`, 20 tests): the plug against three.js, and its frame loop against a window and a clock the
test moves by hand: a cancel within a frame, a step of 400 frames across thirty seconds of a slow page, the game's
clock standing still while frozen, overlapping scripts' console, the mouse's button masks.

Seen failing with their piece sabotaged: sibling paths, asynchronous probes, the frame freeze, the origin guard, the
close on `pagehide`, the job, the assets folder's check, the cancel within a frame, the step's timer (put back to the
five seconds that cut long steps short), the clock, the scripts' console collectors, the button masks. The close on
`pagehide` matters: a page frozen in the back/forward cache kept its socket open and answered nothing, and a
`close(1001)`, which a script may not send, had kept it from working in some runs. Written after the review and only
compiled, never seen failing on purpose: the capture's wait for a frame that drew, the browser's key table and
modifiers, THREE found among the page's modules, the dialogs answered, the page's CSP bypassed for execute, the
project taken from `--project` and not from the page's hello, Windows' device names (`CON.png`) kept from being files.

- [ ] **Edge, a visible window, macOS and Linux.** Only Chrome headless on Windows has run; so the scale factor forced
      to 1 (screenshot pixels = CSS pixels on a scaled display) and the modifiers of trusted keys are unseen.
- [ ] **Ctrl+C and a closed terminal.** They end in the same cleanup as a closed browser, which ran; the terminal's
      (SIGHUP) runs it inside the signal handler, before Windows ends the process. Neither was tried. On macOS and
      Linux a bridge killed outright leaves its browser running; only Windows has the job that takes it along.
- [ ] **The DevTools port** is open on 127.0.0.1 to the programs of the machine while the browser runs, as with any
      Chrome started with remote debugging. `--remote-debugging-pipe` would close it, at the price of handing the
      browser two pipes as file descriptors 3 and 4, which .NET's Process does not do.
- [ ] **WebGPURenderer.** The plug hooks it as it hooks WebGLRenderer; never run.
- [ ] **Apps unlike the sample**: several renderers, post-processing that only draws into render targets (the plug
      attaches to the scene drawn in the most of its first ten frames), a game that kept its own reference to
      `requestAnimationFrame` (not frozen by exit_play), an object literally named like a sibling index (`Wall[1]`),
      thousands of siblings (each child's path is worked out from its siblings again: quadratic).

### C++ (`plugs/cpp`, `akermcp_plug.hpp`)

Seen working on Windows with MSVC 14.51 (C++17, `/W4`, no warning from the header): its own checks (`plug_tests`, 19:
JSON both ways under a comma-decimal C locale too and by JSON's own number grammar, the shortest number that reads
back the same, the handshake's hash against RFC 6455's example, PNG, the capture's halving, the default query's tags,
and the WebSocket client against a small server on the platform's sockets: a fragmented message with a ping inside, a
refusal with its reason, a pending connect cut short by the stop flag), and end to end (`plugs/cpp/test/e2e.mjs`, 14
checks) with `examples/minimal`, the bridge and the MCP server: the engine found with probes in `path`, query by the
default tree walk, inspect, a member of a property read and written through the whole value, a member the engine
refuses staying refused, the framebuffer as a screenshot, path probes each with its own error, execute saying the
engine runs no code, a playtest through the engine's input, exit_play and play_step, create and delete, the engine's
log lines, and the plug finding a restarted bridge by itself.

Seen failing with their piece sabotaged: the read-modify-write of a member, the path probes, the reconnection, the
numbers' locale, a refusal kept as one, the stop flag on a pending connect, the tag; on the bridge, "evaluate" alone.
The numbers' locale was a real failure: an engine that called `setlocale(LC_ALL, "")` on an Italian system wrote 1.5
as "1,5" and dropped every request holding a fraction.

- [ ] **Linux and macOS.** The BSD-socket half of the header (and its SIGPIPE guard, `MSG_NOSIGNAL` and
      `SO_NOSIGPIPE`) has never been compiled; the CI's `plugs` job builds it and runs the checks above, socket ones
      included, on both. It has not run yet.
- [ ] **Not sabotaged**: an answer kept from a connection that has ended (it would land in the next one's
      handshake), a request dropped once the bridge has stopped waiting for it, the send timeout of a stalled bridge.

### Blender (`plugs/blender`)

Seen working on Windows with Blender 4.5.2, by `plugs/blender/test/e2e.mjs` (21 checks, 22 with `--gui`), in the background (`blender -b`,
the test script's loop as the engine's frame) and with its window (`--gui`: the addon registered, its timer running the
plug, the viewport captured): inspect with the modifiers, the material's Principled inputs and the methods; set_property
on a vector, a component through an alias and a colour keeping its alpha; Blender's own refusal of a bad enum;
`execute` in Python with its last expression returned, its print in the output, its error with the line, and a loop that
never ends stopped at `timeout_ms` with Blender answering after it; the camera's render and the 3D viewport; `export_glb`
into a game project's folder (a glTF file, its folders made); Python probes; the timeline stepped, played and put back;
create under a parent and delete; selection; a line on Blender's stderr in `get_console_logs`.

Each seen failing with its fix sabotaged: the kept channels, the execute deadline, the last expression returned, the
stderr tee, the frame put back on exit, the camera in place of a viewport there is no window to draw.

- [ ] **The addon by hand.** Installed from a zip, its preferences and its sidebar panel: registered by the test, never
      clicked. Blender 4.2 (the oldest it declares) and 5.x not run.
- [ ] **The first EEVEE render** compiles its shaders: 6 s here, alone; with another heavy process on the machine it ran
      past the bridge's 20 s once, and the server fell back to an OS capture of a window there was not. The bridge
      waits 60 s for a capture since v1.9.0; not seen again, not measured under load.
- Not served: input, `create_sprite`/`create_sound`. A name with a `/` cannot be reached by path.
- [ ] **A command-line script inside `execute`.** A Blender script that reads `sys.argv` when it runs (one written for
      `blender --python x.py -- args`) needs a wrapper that sets `sys.argv` first: `execute` has no way to pass
      arguments. Seen by an agent building a kit in December 2026.
- [ ] **`execute` returned only what was printed**, the same agent said, where the last line's value comes back too
      (`plugs/blender/test/e2e.mjs` checks it). Not reproduced: a last line that is an assignment, a `print` or an
      `exec(open(...).read())` returns nothing, which may be what was seen. Needs the code that did it.

**v1.9.0: `aker-mcp blender`, `engine` on every call.** Seen working on Windows with Blender 4.5.2 by
`plugs/blender/test/launcher_e2e.mjs` (17 checks): two instances started by `aker-mcp blender --background --name`, driven
side by side through one server by `engine`, and a call without it going to the session's Blender, or refused when the
server has none yet; mesh checks in `inspect`;
`take_screenshot` with the Standard view transform, a render engine, a size, `focus_object` and `save_path` (a 1600x900
PNG on disk); `export_glb` with the vertex colours and without (no `COLOR_0`); `create_lod`, `export_batch` with its
manifest, `bake_textures`; `.blend` files saved, opened and new; `export_script` run again in a fresh headless Blender
and giving the same bounds, `mathutils.noise` included; no `__pycache__` after an import in `execute`.

- [ ] **OS-level input from two engines at once.** The gates are per engine: `send_input` falling back to the OS
      (SendInput) for two engines named in parallel calls can interleave their keys. A session on one engine never does.
- [ ] **What the session remembers follows the session's engine.** The game window found after `enter_play` and the
      consent asked before an OS-level capture belong to the session's engine, not to the one a call names with
      `engine`.
- [ ] **`aker-mcp blender` on macOS and Linux**: the folders it searches for Blender, written, never run there.

### Unreal Editor (`plugs/unreal`)

Seen working with Unreal Engine 5.8 on Windows, by `plugs/unreal/test/e2e.mjs` (25 checks): a probe project made in a
temporary folder (the Python plugin on, the basic template level, the plug in `Content/Python`, connected from
`init_unreal.py`), the editor driven through the server. Create and query by label and by class; inspect with the mesh
component's own properties first; the location whole and by member, a rotator by one member, a component struct's
member with the actor's transform following; an enum value refused; one undo naming a renamed actor back; `execute` in
Python with its error's line and a loop stopped at `timeout_ms`; probes; `set_material` and a method of the actor's own
class; the level viewport's screenshot with and without gizmos and during Play In Editor; Play In Editor paused (no
game frame while paused) and stepped exactly five frames; attach under a parent and delete; selection; stderr.

The first run found that `get_editor_property` can hand back the property's own memory: a member changed on it was in
the component before the undo snapshot, and the write that followed, seeing no change, notified nothing, so the
transform did not follow. The struct is copied, `modify()` comes first, and the write always notifies.

Each seen failing with its fix sabotaged: that copy and notification, the game frames counted only when unpaused, the
step answered on a later frame, the screenshot answered when written, the transaction around a write, the component's
own properties first.

- [ ] **By hand, in a real project**: copied into `Content/Python` and started from the Output Log; only the probe project
      was run, opened by the test. Unreal 5.4 to 5.7 not run.
- Not served: input, `create_sprite`/`create_sound`, level files; the editor's Output Log does not reach
  `get_console_logs` (Python cannot listen to it), only Python's stderr.

### After an outside review (December 2026)

A review by another model (Gemini, through Antigravity) of the five commits above found 31 defects and as many small
things; each was checked against the code before anything changed, and almost all are fixed. Among them: a link
inside the project (a junction) that carried a sprite's write outside it; a Close frame sent beside a message still
going out; a session left behind by a listener disposed mid-upgrade; JsonDocument buffers never returned to their pool
(megabytes a capture); a plug's error given as a string that passed for a success; a negative timeout_ms that threw,
or waited for ever; the probes falling to C# when the engine stayed away; the plug's iframes; the CSP bypass left on
for any site the tab went to next (now never turned on: a page that forbids eval gets an execute that says so); a
step cut by play and run on after it; frames the page asked for before the plug that could not be cancelled;
autoAttach taking PMREMGenerator's environment scene, and never following the game to its next scene or React
StrictMode's second renderer; a page restored from the back/forward cache whose old socket's close broke the new one;
set_property writing NaN for a colour's missing channel and an Euler's order; a drag with no button held; the CDP
keys' aliases and capitals; a step's three waits (plug, bridge, server) not growing with its frames; the npm
launcher starting an old server for `remote` and `three`; in C++, select past FD_SETSIZE, a half-sent frame, a
destructor blocked on the send lock, a 101 cut short taken as a connection, an underflow refused. Checks now: loopback
386, the plug in Node 20, C++ 20, end to end three.js 20 and C++ 14.

Seen failing with their fix sabotaged: in the plug, the step ended by play, the cancel of a frame the page asked for
before the plug, the scene chosen by frames rather than draws, following the game to its next scene, the old socket's
late close, a colour's kept channels, a drag's buttons; on the bridge, the link in the project, the project's own
folder, an error given as a string, a negative timeout. Written and compiled, passing the runs above but never seen
failing on purpose: this round's C++ fixes, the CDP keys and concurrent holds, the Close frame under the send gate, the
listener's dispose race, the pool buffers, the probes' wait, the iframe guard, an IDN host's origin (not run at all).

A second pass of the same review found two more, both fixed. In C++, a request refused because a thousand were already
waiting was refused under a null id, read from the request already moved into the queue: the bridge would have waited
out its timeout (a plug_tests check sends 1001 requests to an engine that never calls update(); null with the old
line). On the bridge, a link whose target does not exist yet passed the assets' check, which asked Exists first:
Windows answers Exists for the link itself, so it held there, but Linux and macOS follow the link, and the write would
have created its target outside the project. LinkTarget is asked now; the check with a dangling link cannot fail on
Windows even sabotaged, and a file link cannot be made here at all (no privilege). They were said to run on Linux CI:
they do not, the Linux job builds the server and starts the launcher, and the loopback suite runs on Windows only
(see "Loopback on Linux and macOS" below).

A 101 whose headers never end cannot be seen on this machine: its web filters (an antivirus's, a VPN's) hold back an
HTTP answer that never ends, even on loopback, and the client gets nothing at all. The check asks only that no
connection results; on CI, without filters, it is the "cut short" path that answers.

Left as they are, and why:

- **write_script through a link.** The same text-only check as the sprites' had: `write_script` is the editors'
  too, and a Unity project's folders are linked on purpose (packages, shared assets). Refusing links there would break
  real projects; the bridge's own writes refuse them.
- **The local programs of the same user** reach an engine's pipe without the token, as they reach Unity's: the token
  keeps the WebSocket. Said in docs/remote.md and on the bridge's console, not changed.
- **Small ones, unfixed**: no cap on concurrent handshakes and no send timeout on the bridge's side (both local only);
  an asset written but left when the plug's import fails; a 64 KB buffer allocated per message; call_method's numbers
  read as doubles on a remote node (integers past 2^53); get_selection on a plug without selection answering "Nothing
  selected"; a camera inside a rig that is not in the scene getting a #uuid path; RSV bits not checked, and Json's
  operator== comparing text, in the C++ plug.

Decided, not pending: the handshake and the tool descriptions name the remote case in fixed words ("an engine bridged
by `aker-mcp remote` runs its own language: `executeLanguage` in `engine_status`") instead of changing with the
engine. They go out in `initialize` and `tools/list`, before any engine has connected, and the server announces no
`list_changed`; the language is in `engine_status`, and the probes route by it on their own.

## Godot: the running game, and the dock (December 2026)

Seen working in a Godot 4.7.2 .NET editor, opened on a probe game by `tests/godot-runtime/e2e.mjs` (16 checks; the
project is built in a temporary folder for the editor's own Godot.NET.Sdk, and the addon linked from plugins/godot):

- **The running game, through the editor's debugger** (`GodotDebuggerBridge`, an `EditorDebuggerPlugin`), with the
  messages the Game view sends: `set_play_pause` suspends the game process (no frame runs while it is), `play_step 5`
  runs exactly five frames and answers once they have run, `take_screenshot` `view: "game"` is the frame the game
  takes of itself (640x360, the probe's viewport, with no OS-level fallback in the server's log), and the game's prints,
  warnings and errors reach `get_console_logs` marked `[game]`. Pause, step and the capture wait for the game, whose
  answers come through the editor's main thread: they are called off it, through two optional interfaces in Shared
  (`IAsyncPlayModeController`, `IAsyncScreenCapture`) that the Client prefers when an engine has them.
- **The editor's own console** (`GodotEditorLogger`, `OS.AddLogger`, Godot 4.5+): a bare `GD.Print`, execute's `Log()`
  and `GD.PushError` each reach it once.
- **The AkerMCP dock** (AKER-13): status, Start/Stop, one button per AI client (Connect, Update, Apply, Disconnect),
  Advanced (execute, profile, pipe, server folder), on `Shared/Setup` as Unity's window. Connect and Disconnect were
  pressed for Codex, with `CODEX_HOME` and `AKER_MCP_HOME` in temporary folders: the config is written pointed at the
  server of the plugin's version, then the entry taken out; between the two another profile makes the row say Apply at
  once (the editor setting left as found). From 4.6 it is an `EditorDock` (the bottom panel by
  default), before it the bottom panel.

Each seen failing with its fix sabotaged: the barrier of each step and the last one (the probe's frames take 40 ms on
purpose: at 60 a second the last frame was always done before anyone looked), the consoles' signals, a line logged twice,
the capture going the OS way, the temporary frame files left, the dock's button and its rows not redrawn.

- [ ] **Godot 4.4 and 4.5/4.6.** The step and the capture wait on `scene:rq_screenshot` (4.5+); on 4.4 a step gives each
      frame 100 ms, unconfirmed, and the capture is the OS's. Only 4.7.2 was run; 4.4.1 and 4.7.2 compile.
- [ ] **The dock by hand.** Drawn and pressed through `execute`, never looked at or clicked; the download path of
      Connect (no server installed) was not run.
- **Unity's window on ConnectPanel.** What a client row says and what its button does is `Shared/Setup/ConnectPanel`
  (loopback: 7 checks, the download included, with a fake one), and `McpEditorWindow` draws it now as the Godot dock and
  Game Studio's window do; its own copy of the rules is gone. The download goes through `UnityHttp`, as before. Seen in
  Unity 6000.6.5: `AkerMcpEditorChecks` (94 checks, run in the open editor) presses the window's Codex row with
  `CODEX_HOME` and `AKER_MCP_HOME` in temporary folders, Connect, another profile (Apply at once, Disconnect when put
  back), Disconnect; seen failing with the press not reaching the panel and the profile not rescanning. Drawn and looked
  at in the editor, never clicked by hand; the download path was not run.
- Not in scope: `sample_state` and `assert_state` evaluate in the editor, so on Godot they read the edited scene, not
  the running game; input still goes the OS-level way into the game's window.

## Stride: play and the Connect window (December 2026)

Seen working in a Game Studio built from source (4.3 dev), on a copy of a game made from Stride's template, by
`tests/stride-play/e2e.mjs` (7 checks): `enter_play` builds the Windows project and runs the game, `get_play_state` reports
its process and its window's title, `list_windows` and `capture_window` find that window, pause says why it cannot,
`exit_play` closes the game. Seen failing with the executable not found in the build's output, with no wait for the
window, and with the game left running.

- [ ] **Game Studio from the Launcher** (`install-stride-wrapper.ps1`) was not run; nor a game that takes long to close
      (ended with its tree after five seconds), nor one whose build fails.
- **AkerMCP > AI clients**, an entry added to Game Studio's menu bar (the window's first `Menu`, found in its visual
  tree: Game Studio has no menu API for a plugin), opens a WPF window drawing `ConnectPanel`. The e2e opens it from the
  entry and presses Codex's Connect and Disconnect with `CODEX_HOME` and `AKER_MCP_HOME` in temporary folders, another
  profile in between, then Stop with a game running (11 checks in all); seen failing with no menu entry, the button unwired and the rows not redrawn.
- [ ] **The window by eye and by hand**, in Game Studio's dark theme: built in code and pressed through `execute`, never
      looked at or clicked. The download path of Connect was not run here either.

## A third outside review (December 2026)

Another pass by the same reviewer (Gemini, through Antigravity), of `4ce1dde..762e0e9`: 34 defects and some small things.
Each was checked against the code first; the fixes went in by area (`06e5196` images, `e215183` the Python core,
`846abef` Blender, `faa3b41` Unreal, `d98f94c` the shared plugin code, `6e10684` Stride, `f6f168f` Godot, then CI
and docs), each with a check seen failing with its fix sabotaged unless said here.

- **The Python core** (`plugs/python/akermcp_core`) has checks of its own now, in plain CPython with no editor
  (`plugs/python/test`, 26), which CI runs on the three platforms: an answer sent only on the connection its request
  came on, a script's timeout that its own `except Exception` cannot swallow, NaN in an answer, a close not held by a
  send, a refusal's reason without Content-Length, a Deferred's cleanup.
- **Not a defect**: an undo of an Unreal actor's move was said to need its root component's `modify()`. With only the
  actor's, one undo puts it back (seen with the root's taken out); the check stays.
- **Not seen failing**, as nothing in the e2e can cause them: Godot's late screenshot answer, a bridge uninstalled
  mid-run, the dock freed during a download; Stride's second enter_play during a build (it needs two AI clients on one
  editor); Unreal's screenshot folder when the editor refuses the screenshot or it never comes (the core's cleanup
  that removes it is checked).
- CI also fails on a NuGet package with a known vulnerability, and every Python file of the plugs is compiled.
  `publish-release.ps1` checks Blender's `bl_info` version; `build-package.sh` zips the servers, as the release and
  Connect expect (it made .tar.gz).
- **Its check of the fixes** found two small things, both real. A new tool profile redrew the rows from what was read
  before it, so Apply came a second later (Godot's dock and Game Studio's window; each e2e now changes the profile and
  reads the row at once). And a stop while the hello waited for its answer could not reach the socket's thread: an
  answer after the stop said connected for good, and a start meanwhile brought the old thread back beside the new one.
  The connection is now closable from the moment it opens, each run has a stop of its own, and a stopped run's late
  status, stderr and failed connect are not the plug's (7 core checks, each seen failing).

- [ ] **Loopback on Linux and macOS.** The suite runs on Windows only; the Linux job builds the server and starts the
      launcher. The checks that matter most there were never run: the bridge's assets refusing a dangling link (Linux and
      macOS follow it, Windows does not), and a file link at all (no privilege to make one here). Some checks may be
      Windows-bound (the pipes are Unix sockets there): to be tried, then the suite added to the Linux and macOS jobs.

## After the November 2026 review: not built, and why

- **`focus_object` on Godot and Stride.** Unity frames with `SceneView.Frame` and puts the view back
  (checked in batchmode on a Scene view it creates; the capture itself needs a window on screen). Godot
  exposes no way to move the editor camera: `Node3DEditorViewport` keeps its own and overwrites the
  camera's transform. Stride's scene editor has `FocusOnEntityCommand`, but it moves the camera on the
  game thread, and which captured frame first shows it is unmeasured. Both answer NOT_SUPPORTED.
  (Built from the same plan: `search_assets`, `set_properties`, Pause AI / Read-only with the activity log
  on Unity; see the sections above for what has run where.)
- **An `osx-arm64` server build.** A cross-published arm64 apphost is unsigned and macOS kills it;
  it needs a check on the Mac (`codesign -v`) before it is worth shipping.

## Known limits, decided rather than pending

- **Images without ImageSharp (December 2026).** ImageSharp 3.1.12 carried six published advisories, and 3.2 asks
  for a licence key at every build; SkiaSharp would have put native libraries in the single-file server. The codecs
  are now StbImageSharp (Unlicense or MIT) and StbImageWriteSharp (public domain, as its README says: the package
  carries no licence file), pure managed; the sprites' drawing and the captures' resize are the server's own
  (`Raster.cs`: anti-aliased scanline fill, even-odd for shapes and non-zero for a stroke's pieces, miter joins with
  a bevel past 4, linear gradients, area averaging). Only PNG and JPEG are decoded, checked by their signature, and
  a capture over 16384 on a side or 40 million pixels is refused from its header. A 4K capture normalises in about 350 ms.
  The rewrite found that ImageSharp's `EllipsePolygon(x, y, width, height)` takes diameters, and the old code gave
  it radii: every `ellipse` and `circle` of `create_sprite` was drawn at half the size its spec asked for.
- **A tool's description, hints and profile stay in three tables** (`ToolDocs`, `ToolAnnotationTable`,
  `ToolProfiles`), not next to each registration. Each is read whole on purpose: every description for what it
  costs in context, every hint for what it lets a client approve, every profile for what a session loads. A
  registration names its tool once (`Register("inspect", schema, handler)`) and takes the rest from the tables;
  a tool missing from the descriptions or the hints stops the server at start, and a loopback check keeps the
  tables equal to the registered set. `ToolRegistry` and `IpcRequestHandler` are each split by domain
  (`<Class>.<Domain>.cs`), by a Roslyn pass that moved every line verbatim.
Listed so nobody spends an afternoon rediscovering them as bugs.

- **`execute`'s Roslyn stays in each adapter.** What the three executors share without Roslyn is in
  `Shared/Scripting`: the output cap and the result formatting. Sharing the compile would cost more than the
  copies do: `Client` would take a compile-only Roslyn reference (kept out of its output, or Stride would ship a
  second Roslyn beside Game Studio's), and a multi-target build for the collectible `AssemblyLoadContext`
  Godot and Stride unload each snippet with, which netstandard2.1 lacks; and the engines keep snippets
  differently (Unity caches compiled methods across calls, Godot and Stride unload them). The version is
  not the obstacle: .NET binds a reference to Roslyn 3.7 to the 4.8 that is loaded.
- **Next to share: the `#line` mapping.** It needs no Roslyn and is written twice, in Unity's
  `MappedSnippet` and Godot's `SnippetSource`; Stride approximates it, so its compile errors can point a
  line off. One mapped split in `ScriptSourceSplitter` would serve all three.
- **Batched probes format values their own way.** `sample_state` and `assert_state` read several probes
  in one snippet through `Convert.ToString`, so a probe alone returns `GameObject("P")` and the same probe
  in a batch `P (UnityEngine.GameObject)`. Exposing the shared formatter on each `ScriptGlobals` would fix
  it, but the server's snippet would then need a plugin that has it: a change for server and plugins together.
- **On Unity, `set_property` writes `material` as a script would.** `MeshRenderer.material.color`
  gives that renderer its own copy, saved in the scene; `sharedMaterial` changes the material asset
  for every object that uses it. Routing `material` writes to `sharedMaterial` was proposed, to avoid
  the copy. But "make this cube red" would then turn every primitive red, because they all share the
  built-in Default-Material, and that change is never saved. The copy is made by `UnityOwnCopy`, not
  by `renderer.material`: in edit mode that getter logs an Error for every renderer it copies, and
  its copy is not in Undo.

- **Consent belongs to the connected engine.** It governs every OS-level call whatever
  window that call names. So a second editor's window is refused while this one has revoked
  — the safe direction — but is not protected by *its* policy, which this server never asked
  for. Pin the engine whose rules should apply.
- **Popups are only composited while their process is frontmost.** They are identified by
  owner, but their pixels come off the screen, so a background window could paste another
  application's content into the picture. A background window has no menu worth capturing,
  so the safe case and the useful case coincide.
- **No automated test covers the client-area invariant.** The bug that produced it was not
  arithmetic — that part was right — but the size of the bitmap handed to `PrintWindow`.
  A test over the arithmetic would have passed then and would pass now. `UiProbe coords` is
  the real check, and it has to be run by hand.
- **The consent tests cost ~10 s** of the loopback run, waiting for the 5-second freshness
  window to lapse twice. Worth it for testing an expiry that actually expires; worth
  revisiting if the suite gets slow.
- **`ui_action` asks for consent once per call, not per step.** A revocation during a
  twelve-step sequence takes effect at the next call rather than the next step. A sequence
  is seconds long, so this is a bound worth knowing rather than a hole worth plumbing.
- **`coords` re-reads a point that disagrees.** Touching the physical mouse mid-run moves
  the pointer after the tool has placed it, which reads as an error of hundreds of pixels;
  a real conversion error is deterministic and survives the retry. If a point reports a
  non-zero error twice, believe it.

## The SoundFont, once

- [x] Upload `FluidR3_GM_GS.sf2` as the `soundfont-v1` release asset, so the default URL
      resolves. Until then, `engine: "soundfont"` works only with `AKER_MCP_SOUNDFONT` set to
      a local copy — which is what the error message says.
      `.github/workflows/soundfont-asset.yml` does it on the next published release (or by
      hand from the Actions tab), and skips it once the asset is there. Tick this when the
      first run is green.

The file is 151,001,312 bytes with SHA-256
`545B2833936F15F04DF5F0C5C4096B3BA6CED46EC7031F61991CAE46F8681986`, already pinned in
`SoundFontLibrary`, so the upload has to be *that* file: any other download is rejected.
Source: https://archive.org/download/fluidr3-gm-gs/FluidR3_GM_GS.sf2 — the FluidR3 GM+GS
bank published on archive.org by Frank Wen, MIT, with the notice in
`docs/FluidR3-LICENSE.txt`. It downloads in seconds, so there is no need to keep a copy
around waiting for the upload.

It goes in a release rather than the repository for the same reason the binaries do — and
GitHub refuses a file over 100 MB in a checkout regardless.
