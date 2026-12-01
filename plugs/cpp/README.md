# akermcp_plug.hpp

The [AkerMCP](https://github.com/lorenzo-cambiaghi/AkerMCP) plug for engines written in C++: one header, C++17, no
dependencies beyond the platform's sockets. With it, an AI client inspects the engine's scene, changes it, takes
screenshots and playtests the game through the same tools it uses on Unity, Godot and Stride, over
[`aker-mcp remote`](../../docs/remote.md).

Development only: whoever holds the bridge's token can do whatever your `Engine` implementation allows.

## Use

```cpp
#include "akermcp_plug.hpp"

class MyEngine : public akermcp::Engine {
    std::vector<akermcp::NodeInfo> roots() override;
    std::optional<akermcp::NodeInfo> node(const std::string& path) override;
    std::vector<akermcp::NodeInfo> children(const std::string& path) override;
    std::vector<akermcp::PropertyInfo> properties(const std::string& path) override;
    akermcp::Json get(const std::string& path, const std::string& property) override;
    void set(const std::string& path, const std::string& property, const akermcp::Json& value) override;
    // optional: methods/call, create/remove, query, capture, play, input, a scripting language
};

MyEngine engine;
akermcp::Plug plug(engine, {"ws://127.0.0.1:<port>/?token=...", "MyEngine", "1.0"});
while (running) {
    plug.update();   // once a frame, on the main thread: every Engine method runs from here
    tick();
}
```

The address is the one `aker-mcp remote` prints; start it with `--port` and `--token` (or `AKER_MCP_REMOTE_TOKEN`) to
keep it the same across runs. The plug connects on a thread of its own, says hello, and comes back by itself when the
bridge restarts. Requests wait in a queue until `update()`. The bridge gives a scene call 10 s (a capture, play, input
20 s): a request the engine reaches later is dropped, not done, since the bridge has already told the AI it failed and
the AI may ask again; `get_console_logs` then says so. `examples/minimal` is a whole engine in 360 lines: a side view with a player, a ground and
coins, input, play and pause, and a framebuffer for screenshots.

## What the engine declares

| `Engine` | What the AI gets |
|---|---|
| `roots`, `node`, `children` | Scene paths. Use AkerMCP's form: `/Player/Gun`, siblings that share a name as `Coin[0]`, `Coin[1]`. |
| `properties`, `get`, `set` | `inspect`, `get_property`, `set_property`. Values are `akermcp::Json`. A member of a property (`position.y`) is asked for first; throw `akermcp::UnknownProperty` for a name you do not know, and the plug reads and writes it through the whole `position`. A plain `akermcp::Error` is a refusal, and stays one. |
| `methods`, `call` | `call_method`. |
| `create`, `remove` | `create`, `delete`. |
| `query` | `query`. The default walks the tree and matches name (`*` patterns) and type; it knows no tags (a tag matches nothing) and no inactive nodes. |
| `hasCapture`, `capture` | `take_screenshot`: return RGBA pixels, the plug makes the PNG (halved until it fits in 2048x2048). |
| `hasPlay`, `playState`, `enterPlay`, `exitPlay`, `setPaused`, `step` | `enter_play`, `exit_play`, `set_play_pause`, `play_step`, and `playtest`. `step(n)` runs exactly n frames before it returns. |
| `hasInput`, `input` | `send_input` and the input steps of `playtest`. Key names are canonical: `Space`, `Enter`, `Up`, `W`, `5`, `F1`. |
| `language`, `execute`, `evaluate` | For an engine with a scripting language (`"lua"`, `"python"`): `execute`, and probes in that language. |
| `plug.log(level, message)` | `get_console_logs`. From any thread. |

Throw `akermcp::Error` with a sentence when something cannot be done: the AI reads it.

On Windows the header includes `<winsock2.h>` with `WIN32_LEAN_AND_MEAN`. A file that included `<windows.h>` without it
before this header gets the old `<winsock.h>` and conflicts: include `akermcp_plug.hpp` first, or define
`WIN32_LEAN_AND_MEAN` project-wide. `min`/`max` macros from a `<windows.h>` without `NOMINMAX` do not break it. Numbers cross as JSON in the
"C" locale whatever `setlocale` the engine made.

### Probes without a scripting language

`sample_state`, `assert_state` and `playtest` read the game through probes. An engine with no scripting language
still has them: a probe is a scene path and a property path, `/Player:position.y`, read with `get`. `engine_status`
shows the language as `path`, and `execute` answers that the engine runs no code.

## Build and test

```
cmake -S plugs/cpp -B plugs/cpp/build
cmake --build plugs/cpp/build --config Release
ctest --test-dir plugs/cpp/build -C Release                          # the plug's own pieces
node plugs/cpp/test/e2e.mjs --exe plugs/cpp/build/Release/minimal.exe   # end to end, after dotnet build of AkerMCP
```

Seen working on Windows with MSVC 14.51 (C++17, `/W4` without a warning from the header): its checks, which include a
WebSocket server on the platform's own sockets for the client to talk to, and the end-to-end run with the bridge and
the MCP server. The Linux and macOS code (BSD sockets, no SIGPIPE on a closed connection) has not been compiled yet;
CI builds it and runs the same checks on both.

Limits: `ws://` only (the bridge listens on 127.0.0.1), no TLS, no proxy. PNGs are stored without compression: a 1080p
capture is about 11 MB on the wire (the server re-encodes it as JPEG), and larger frames are halved to fit 2048x2048.
