# aker-mcp-three

The [AkerMCP](https://github.com/lorenzo-cambiaghi/AkerMCP) plug for three.js. With it, an AI client inspects the scene of a
running three.js app, changes its objects, materials and lights, runs JavaScript in the page, takes screenshots and
playtests it, through the same tools it uses on Unity, Godot and Stride.

Development only: whoever holds the bridge's token can run any JavaScript in the page.

## Without touching the app: `aker-mcp three`

Start the app's dev server as usual, then, from the app's folder:

```
npm run dev
aker-mcp three http://localhost:5173
```

A Chrome or Edge of its own opens the page (fresh temporary profile, none of your tabs or extensions) with the plug
injected before the app's first script. The plug finds the scene, the renderer and the camera when three.js announces
them (`__THREE_DEVTOOLS__`) and the app draws its first frame. Screenshots and input go through the browser itself:
the screenshot includes the page's HTML, and key and mouse events are the browser's own, trusted ones.

| Option | |
|---|---|
| `--project <dir>` | The app's folder. Default: the current folder if it has a `package.json`. `create_sprite` and `create_sound` write into its `public/aker`, `write_script` inside it. It is this folder, never one the page names. |
| `--browser chrome\|edge\|chromium\|<path>` | Default: Chrome, else Edge, else Chromium. |
| `--port <n>` | The bridge's port on 127.0.0.1 (default: any free one). |
| `--headless` | No window. |
| `--size WxH` | Window size, default 1280x800. |

The plug only starts on the page's own origin: a link to another site gets neither the plug nor the token. While the
browser runs, its DevTools port is open on 127.0.0.1 to the programs of this machine, as for any Chrome started with
remote debugging: a program that finds it can drive the page. Web pages cannot reach it.

## From the app's code: `attach()`

```js
import * as THREE from 'three';
import { attach } from 'aker-mcp-three';

if (import.meta.env.DEV && import.meta.env.VITE_AKER_MCP_URL)
  attach({ scene, renderer, camera, THREE, url: import.meta.env.VITE_AKER_MCP_URL });
```

`VITE_AKER_MCP_URL` (in `.env.local`) is the address `aker-mcp remote` prints, with its token; start it with
`--token` (or `AKER_MCP_REMOTE_TOKEN`) and `--port` to keep the same one across runs. Here the plug captures the
canvas itself, at the end of a frame (the page's HTML is not in it), and sends DOM key and mouse events. Pass
`project` (the app's folder on disk) for `create_sprite` and `create_sound` to write files. `samples/threejs/attach.html`
in the AkerMCP repository does exactly this.

## What the AI sees

- **Paths** are AkerMCP's: `/Player/Gun`, siblings that share a name as `Coin[0]`, `Coin[1]`, an unnamed object by its
  type (`/PointLight`). The scene is `/`; a camera that is not in the scene is a root of its own (`/Camera`).
- **Properties** are an object's own numbers, booleans, strings, vectors, eulers and colours, and its material's under
  `material.` (`material.color`, `material.roughness`). Colours read as `"#rrggbb"` (sRGB) and take a hex string, a CSS
  name, a number or `{r,g,b}`; vectors take `{x,y,z}` or a partial object. Anything else (`userData.speed`) is
  stored as the JSON given.
- **Methods**: the game's own (on the object and its classes), plus `lookAt`, `rotateX/Y/Z`, `translateX/Y/Z`,
  `removeFromParent`, and `updateProjectionMatrix` on cameras. `{x,y,z}` arguments become a `THREE.Vector3`.
- **execute** runs JavaScript with `scene`, `renderer`, `camera`, `THREE`, `canvas`, `find(pathOrName)`,
  `findAll(type or predicate)` and `log(...)` at hand; a bare expression returns its value, `await` works.
- **Probes** of `sample_state`, `assert_state` and `playtest` are JavaScript expressions, all read in the same frame:
  `find('Player').position.y`.
- **Play**: the page runs from the start, so `enter_play` lets the frame loop go and `exit_play` freezes it: every
  `requestAnimationFrame` callback is held back, and `play_step` lets exactly that many frames through. The game's
  clock stops with it: `performance.now()` (which three.js's `Clock` reads) and the time handed to frame callbacks
  stand still while frozen and move 1/60 s per stepped frame, so a resumed game does not see the pause as one long
  frame. `Date.now()` keeps real time, and so does an event's `timeStamp`: a page that compares the two, or a
  scheduler that reads `performance.now()` (React's), sees time stand still while the game is frozen. Reloading the
  page (`location.reload()` in execute) is how a game starts over.
  A game that kept its own reference to `requestAnimationFrame` from before the plug was attached is not frozen.
- **Input** with `aker-mcp three` is the browser's own: trusted events, modifiers included (Shift held makes `W` a
  capital), mouse coordinates in the page's CSS pixels, the same pixels as the screenshot's. With `attach()` they are
  DOM events the page dispatches to itself: keys work as the page's listeners expect, but a control that captures the
  pointer (OrbitControls' `setPointerCapture`) refuses a synthetic one.
- **Dialogs**: with `aker-mcp three`, an `alert` is accepted and a `confirm` or `prompt` declined at once, and the
  bridge's console says so; left open, they would block the page.
- **Console**: the page's errors, warnings and logs, uncaught errors and Vite's error overlay reach `get_console_logs`.
- **Sprites and sounds**: the bridge writes the PNG or WAV into the project's `public/aker` (served at `/aker/...`);
  a sprite is also placed as a `THREE.Sprite` when given `scene_path`. A sound is not placed: three.js audio needs an
  `AudioListener`, which execute can add.

## Tests

```
npm test                      # the plug's mechanisms against three.js in Node, and its frame loop against a fake window
node test/e2e.mjs             # end to end: the Vite sample, aker-mcp three in a headless browser, the MCP server
```

The end-to-end test needs the AkerMCP solution built (`dotnet build AkerMcp.sln -c Release`), `npm install` in
`samples/threejs`, and Chrome or Edge.
