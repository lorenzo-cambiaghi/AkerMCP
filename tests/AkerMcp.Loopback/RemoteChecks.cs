using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Server;
using AkerMcp.Server.Remote;

namespace AkerMcp.Loopback
{
    /// <summary>
    /// `aker-mcp remote` end to end: a plug written here (as a JavaScript or Python one would be, over a WebSocket and
    /// JSON-RPC) connects to the bridge, the bridge presents it on a pipe, and a server's tools drive it. Before that,
    /// the doors: no token, a wrong token, a web page's origin, a second plug.
    /// </summary>
    internal static class RemoteChecks
    {
        public static async Task Run(Action<string, bool, string?> check)
        {
            Assets(check);
            ThreeMode(check);
            const string token = "loopback-remote-token-0123456789";
            using var listener = new RemoteListener(0, token);
            var refused = new List<string>();
            listener.OnRefused += why => { lock (refused) refused.Add(why); };
            // One task per plug's engine, from hello to stopped.
            var serves = new List<Task>();
            listener.OnSession += session => { lock (serves) serves.Add(Task.Run(() => RemoteCommand.Serve(session, _ => { }))); };
            Task ServeOf(int n) { lock (serves) return serves.Count > n ? serves[n] : Task.Delay(Timeout.Infinite); }
            bool LockFileOf(string engineName) => AkerMcp.Shared.Ipc.LockFileStore.ReadLive()
                .Any(l => l.Engine == engineName && l.Pid == Environment.ProcessId);
            _ = listener.RunAsync();
            var url = $"ws://127.0.0.1:{listener.Port}/";

            async Task<string> Refusal(string target, string? origin)
            {
                using var socket = new ClientWebSocket();
                if (origin != null) socket.Options.SetRequestHeader("Origin", origin);
                try
                {
                    await socket.ConnectAsync(new Uri(url + target), CancellationToken.None);
                    return "accepted";
                }
                catch (WebSocketException ex) { return ex.Message; }
            }

            var noToken = await Refusal("", null);
            var wrongToken = await Refusal("?token=not-the-token", null);
            var webPage = await Refusal("?token=" + token, "https://evil.example");
            check("remote: a connection without the token, with a wrong one, or from a web page's origin is refused",
                noToken.Contains("401") && wrongToken.Contains("401") && webPage.Contains("403"),
                $"{noToken} | {wrongToken} | {webPage}");

            // An execute with no language would be announced as C#, and the server would send the plug C# probes.
            using (var bare = new RemoteListener(0, token))
            {
                _ = bare.RunAsync();
                using var socket = new ClientWebSocket();
                await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{bare.Port}/?token={token}"), CancellationToken.None);
                var buffer = new byte[4096];
                async Task<string> Ask(object hello)
                {
                    if (socket.State != WebSocketState.Open) return "(closed)";
                    await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = 1, method = "hello", @params = hello }),
                        WebSocketMessageType.Text, true, CancellationToken.None);
                    using var wait = new CancellationTokenSource(5000);
                    try
                    {
                        var r = await socket.ReceiveAsync(buffer, wait.Token);
                        return r.MessageType == WebSocketMessageType.Close ? "(closed)" : Encoding.UTF8.GetString(buffer, 0, r.Count);
                    }
                    catch (Exception) { return "(no answer)"; }
                }
                var noLanguage = await Ask(new { protocol = 1, engine = "Mute", version = "0", capabilities = new[] { "execute" } });
                check("remote hello: execute without a language is refused, with the shape a hello needs",
                    noLanguage.Contains("\"error\"") && noLanguage.Contains("language"), noLanguage);
                // The engine's name becomes a lock file's and a pipe's: one with separators named a file elsewhere, and
                // one with a colon made the announcement throw, silently, with the plug's place held.
                var badName = await Ask(new { protocol = 1, engine = "..\\..\\evil", version = "0", capabilities = Array.Empty<string>() });
                // capabilities: null used to throw in the reader and end the session; it is no capabilities.
                var nullCaps = await Ask(new { protocol = 1, engine = "Mute", version = "0", capabilities = (string[]?)null });
                check("remote hello: a name that is not a plain name is refused, the plug may say hello again, and no capabilities is none",
                    badName.Contains("\"error\"") && badName.Contains("engine is a name") && nullCaps.Contains("\"result\""),
                    badName + " | " + nullCaps);
            }

            // An engine with no scripting language (C++) declares "evaluate" alone: its probes still need a language
            // ("path"), and the server's execute must answer that it runs no code without asking the plug for one.
            using (var bare = new RemoteListener(0, token))
            {
                _ = bare.RunAsync();
                using var socket = new ClientWebSocket();
                await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{bare.Port}/?token={token}"), CancellationToken.None);
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { jsonrpc = "2.0", id = 1, method = "hello",
                    @params = new { protocol = 1, engine = "Probes", version = "0", capabilities = new[] { "evaluate" } } }),
                    WebSocketMessageType.Text, true, CancellationToken.None);
                var buffer = new byte[4096];
                string answer;
                using (var wait = new CancellationTokenSource(5000))
                {
                    try { var r = await socket.ReceiveAsync(buffer, wait.Token); answer = Encoding.UTF8.GetString(buffer, 0, r.Count); }
                    catch (Exception) { answer = "(no answer)"; }
                }
                var probesOnly = new RemoteHello { Engine = "Probes", Language = "path", Capabilities = new[] { "evaluate" } };
                var run = await new RemoteCodeExecutor(null!, probesOnly).Execute("1 + 1");
                check("remote: \"evaluate\" alone needs its language too, and execute then says the engine runs no code",
                    answer.Contains("\"error\"") && answer.Contains("evaluate") && probesOnly.HasProbes
                    && !run.Success && run.Error!.Contains("runs no code") && run.Error.Contains("/Player:position.y"),
                    answer + " | " + run.Error);
            }

            // A local page (a Vite dev server) is let in with the token, and becomes the session's plug.
            var plug = new FakePlug();
            await plug.Connect(new Uri(url + "?token=" + token), origin: "http://localhost:5173");
            await plug.Hello();
            var second = await Refusal("?token=" + token, null);
            check("remote: a local page with the token is the plug; a second one is refused while it is connected",
                plug.Connected && second.Contains("409"), second);

            // The plug is now an engine on a pipe, as Unity would be: a server pinned to it drives it with its tools.
            using var engine = new EngineConnection { PinnedEngine = "FakePlug" };
            using var stop = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    if (!engine.IsConnected)
                        try { await engine.TryDiscoverAndConnect(stop.Token); } catch { }
                    try { await Task.Delay(200, stop.Token); } catch { break; }
                }
            });
            var connected = await engine.WaitForConnection(10_000, stop.Token);
            check("remote: the server finds the plug as an engine, by the name it said in hello", connected, null);
            if (!connected) { stop.Cancel(); return; }
            var reg = new ToolRegistry(engine);

            async Task<string> Tool(string name, object args)
            {
                var r = await reg.CallTool(JsonSerializer.SerializeToElement(new { name, arguments = args }), CancellationToken.None);
                return (r.IsError ? "ERROR " : "") + (r.Content.Count > 0 ? r.Content[0].Text ?? "" : "");
            }

            var inspect = await Tool("inspect", new { target = "/Player", depth = 2, include_methods = true });
            check("remote inspect: the plug's declared surface, at any depth, with its children and methods",
                inspect.Contains("\"health\"") && inspect.Contains("Gun") && inspect.Contains("jump") && !inspect.StartsWith("ERROR"), inspect);

            // A plug that fails part of the description: an error the AI sees, not a node shown without its properties.
            var halfInspect = await Tool("inspect", new { target = "/Player/Gun", include_methods = true });
            check("remote inspect: a plug that cannot describe a node's methods is an error that says so, not an empty node",
                halfInspect.StartsWith("ERROR") && halfInspect.Contains("methods are unavailable"), halfInspect);

            var get = await Tool("get_property", new { object_path = "/Player", property_path = "position" });
            check("remote get_property: the value as the plug sent it", get.Contains("\"x\":1") && get.Contains("\"y\":2"), get);

            var set = await Tool("set_property", new { object_path = "/Player", property_path = "position", value = new { x = 5, y = 6, z = 7 } });
            var setText = await Tool("set_property", new { object_path = "/Player", property_path = "label", value = "5" });
            check("remote set_property: the plug receives the JSON as written, an object as an object and the string \"5\" as a string",
                !set.StartsWith("ERROR") && plug.LastSet("position") == "{\"x\":5,\"y\":6,\"z\":7}" && plug.LastSet("label") == "\"5\"",
                $"{set} | position={plug.LastSet("position")} label={plug.LastSet("label")}");

            var call = await Tool("call_method", new { target = "/Player", method = "jump", args = new object[] { 3, new { boost = true } } });
            check("remote call_method: arguments and the result cross as JSON", call.Contains("\"height\":3") && call.Contains("boost"), call);

            // An error that is a string is an error: it used to pass for a null result, and the call for a success.
            var fizzle = await Tool("call_method", new { target = "/Player", method = "fizzle", args = Array.Empty<object>() });
            check("remote: a plug's error given as a bare string is the call's error, not a null result",
                fizzle.StartsWith("ERROR") && fizzle.Contains("fizzled"), fizzle);
            // A negative timeout is none: it used to throw in the bridge after the script had been sent, or wait for ever.
            var negative = await Tool("execute", new { code = "1 + 1", timeout_ms = -6000 });
            check("remote execute with a negative timeout: run, not an exception or an endless wait",
                negative.Contains("\"success\":true"), negative);

            var exec = await Tool("execute", new { code = "1 + 1" });
            var execFail = await Tool("execute", new { code = "throw" });
            check("remote execute: the plug's language runs it; a failure comes back as one, as on the C# engines",
                exec.Contains("\"returnValue\":\"2\"") && exec.Contains("ran in javascript") && execFail.Contains("\"success\":false") && execFail.Contains("boom"),
                exec + " | " + execFail);

            var query = await Tool("query", new { name_pattern = "Gun" });
            check("remote query: the plug's matches", query.Contains("/Player/Gun"), query);

            var shot = await reg.CallTool(JsonSerializer.SerializeToElement(new { name = "take_screenshot", arguments = new { } }), CancellationToken.None);
            check("remote take_screenshot: the plug's capture comes back as an image",
                !shot.IsError && shot.Content.Any(c => c.Type == "image"), shot.IsError ? shot.Content[0].Text : "");

            // A plug without capture_options (three.js, Unreal, C++) ignores fields it does not know: asked to frame an
            // object, it would send back the view as it is. The bridge refuses focus_object there and never passes it on.
            var framedRemote = await reg.CallTool(JsonSerializer.SerializeToElement(new { name = "take_screenshot", arguments = new { focus_object = "/Player" } }), CancellationToken.None);
            check("remote take_screenshot: focus_object on a plug without capture_options is refused, never sent as a plain capture",
                framedRemote.IsError && !plug.Captures().Contains("focus_object"),
                $"{(framedRemote.Content.Count > 0 ? framedRemote.Content[0].Text : "")} | captures: {plug.Captures()}");

            var info = await Tool("engine_status", new { });
            check("remote engine_status: the engine and the language its execute takes",
                info.Contains("FakePlug") && info.Contains("\"executeLanguage\":\"javascript\""), info);

            // The OS-level fallbacks find the engine's window here. This process is the bridge's (the test's), and what
            // they found in it was the console `aker-mcp remote` runs in: input for the game typed into a terminal.
            var window = await engine.ForwardResourceRead(AkerMcp.Shared.Ipc.IpcConstants.Methods.GetWindowInfo, CancellationToken.None);
            check("remote get_window_info: the plug's window as its hello named it, never the bridge's own process",
                window.Contains("\"windowTitle\":\"Fake Vite App\"") && !window.Contains($"\"pid\":{Environment.ProcessId}"), window);

            // The probes are the plug's language: wrapped in C# (`return (object)(expr);`) they would not even parse in a
            // JavaScript engine. The fake plug fails any execute that carries that wrapper, as a real one would.
            var sample = await Tool("sample_state", new { probes = new { y = "player.position.y", bad = "nope()" } });
            check("remote sample_state: the plug evaluates the probes in its own language, one error where one fails",
                sample.Contains("\"y\"") && sample.Contains("2") && sample.Contains("nope is not defined") && !plug.SawCSharp, sample);

            var ptResult = await reg.CallTool(JsonSerializer.SerializeToElement(new
            {
                name = "playtest",
                arguments = new
                {
                    steps = new object[]
                    {
                        new { input = new { events = new[] { new { type = "key", key = "Space" } } } },
                        new { wait_ms = 10 },
                        new { capture = true },
                        new { assert = new[] { new { expression = "player.position.y", op = "==", value = 5 } } },
                    },
                    criteria = new[] { new { expression = "game.running", op = "truthy" } },
                },
            }), CancellationToken.None);
            var pt = ptResult.Content.Count > 0 ? ptResult.Content[0].Text ?? "" : "";
            check("remote playtest: play, input, a captured frame and assertions in the plug's language; play is left at the end",
                pt.Contains("PASSED") && ptResult.Content.Any(c => c.Type == "image")
                && plug.Pressed("Space") && !plug.Playing && !plug.SawCSharp, pt);

            // The probes again, asked while the pipe is down (a page reload, a server just started): which language
            // they are in is known only once the engine is back, and until then they used to go out as C#.
            engine.Disconnect();
            var sampleAfterDrop = await Tool("sample_state", new { probes = new { y = "player.position.y", bad = "nope()" } });
            check("remote sample_state with the pipe down: it waits for the engine and asks it to evaluate, never sends it C#",
                sampleAfterDrop.Contains("nope is not defined") && !plug.SawCSharp, sampleAfterDrop);

            // A plug's error with a code that is not a number (as a hand-written plug may send) is that call's error;
            // it used to throw in the bridge's reader and end the session, without a word.
            var oddError = await Tool("call_method", new { target = "/Player", method = "explode", args = Array.Empty<object>() });
            var afterOdd = await Tool("query", new { name_pattern = "Gun" });
            check("remote: a plug error whose code is a string is that call's error, and the session goes on",
                oddError.StartsWith("ERROR") && oddError.Contains("exploded") && afterOdd.Contains("/Player/Gun"), oddError + " | " + afterOdd);

            var sprite = await Tool("create_sprite", new
            {
                name = "coin",
                spec = JsonDocument.Parse("{\"width\":8,\"height\":8,\"shapes\":[{\"type\":\"ellipse\",\"cx\":4,\"cy\":4,\"rx\":3,\"ry\":3,\"fill\":\"gold\"}]}").RootElement,
                scene_path = "/Player",
            });
            check("remote create_sprite: the server's PNG reaches the plug, which writes it into its project and places it",
                !sprite.StartsWith("ERROR") && sprite.Contains("public/coin.png") && plug.SpriteIsPng("coin"), sprite);

            // A page reload: the plug leaves and the same engine comes back at once. Its lock file and pipe have the same
            // names as the previous one's, whose stop used to delete the lock file the new one had just written.
            await plug.Close();
            var again = new FakePlug();
            for (int attempt = 0; attempt < 40; attempt++)
            {
                try { await again.Connect(new Uri(url + "?token=" + token), origin: "http://localhost:5173"); break; }
                catch (WebSocketException) { again = new FakePlug(); await Task.Delay(50); } // 409 while the first is closing
            }
            await again.Hello();
            var firstStopped = await Task.WhenAny(ServeOf(0), Task.Delay(10_000)) == ServeOf(0);
            var reloaded = "";
            for (int i = 0; i < 50 && !reloaded.Contains("/Player/Gun"); i++)
            {
                await Task.Delay(200);
                try { reloaded = await Tool("query", new { name_pattern = "Gun" }); } catch (Exception ex) { reloaded = ex.Message; }
            }
            check("remote: a plug that comes back at once (a page reload) is announced again once the previous engine has stopped",
                firstStopped && LockFileOf("FakePlug") && reloaded.Contains("/Player/Gun"),
                $"first stopped {firstStopped}, lock file {LockFileOf("FakePlug")}, query: {reloaded}");

            await again.Close();
            var gone = await Task.WhenAny(ServeOf(1), Task.Delay(10_000)) == ServeOf(1);
            check("remote: when the plug leaves, its engine stops and its lock file goes", gone && !LockFileOf("FakePlug"), null);
            stop.Cancel();
            await Task.Delay(100);
        }

        /// <summary>
        /// The files the bridge writes for a plug (a page cannot): inside the project's assets folder, under a plain name,
        /// and nowhere when the plug named a folder outside its project or no project at all.
        /// </summary>
        private static void Assets(Action<string, bool, string?> check)
        {
            var project = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aker-remote-assets-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            System.IO.Directory.CreateDirectory(project);
            try
            {
                var bytes = new byte[] { 1, 2, 3 };
                var written = RemoteAssets.Write(new RemoteHello { Project = project, Assets = "public/aker" }, "../../evil coin", "png", bytes);
                var onDisk = System.IO.Path.Combine(project, "public", "aker", "evil_coin.png");
                string? outside;
                try { outside = RemoteAssets.Write(new RemoteHello { Project = project, Assets = "../elsewhere" }, "coin", "png", bytes); }
                catch (InvalidOperationException ex) { outside = "refused: " + ex.Message; }
                var none = RemoteAssets.Write(new RemoteHello { Project = null, Assets = "public/aker" }, "coin", "png", bytes);
                check("remote assets: written in the project's assets folder under a plain name; a folder outside the project is refused",
                    written == "public/aker/evil_coin.png" && System.IO.File.Exists(onDisk)
                    && outside != null && outside.StartsWith("refused") && none == null
                    && !System.IO.Directory.Exists(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(project)!, "elsewhere")),
                    $"{written} | {outside} | {none}");

                // The project itself as the assets folder; and a folder inside the project that is a link to one outside
                // it, which the check on the path's text alone let through.
                string? atRoot;
                try { atRoot = RemoteAssets.Write(new RemoteHello { Project = project, Assets = "." }, "root", "png", bytes); }
                catch (InvalidOperationException ex) { atRoot = "refused: " + ex.Message; }
                check("remote assets: the project itself (\".\") is inside it", atRoot == "root.png", atRoot);

                // Links inside the project: to a folder outside, to a folder outside that does not exist yet, and (where
                // the system allows a file link) a file link to a file outside not yet there. A link whose target is
                // missing is not "existing": an Exists check let the write follow it out and create the target.
                var elsewhere = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aker-remote-elsewhere-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                System.IO.Directory.CreateDirectory(elsewhere);
                var notYet = System.IO.Path.Combine(elsewhere, "not-yet");
                var outsideFile = System.IO.Path.Combine(elsewhere, "coin.png");
                var link = System.IO.Path.Combine(project, "linked");
                var dangling = System.IO.Path.Combine(project, "dangling");
                var fileLink = System.IO.Path.Combine(project, "files", "coin.png");
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fileLink)!);
                bool linked = MakeDirectoryLink(link, elsewhere);
                bool danglingMade = MakeDirectoryLink(dangling, notYet);
                bool fileLinked;
                try { System.IO.File.CreateSymbolicLink(fileLink, outsideFile); fileLinked = true; } catch (Exception) { fileLinked = false; }
                string Through(string assets, string name)
                {
                    try { return RemoteAssets.Write(new RemoteHello { Project = project, Assets = assets }, name, "png", bytes) ?? "null"; }
                    catch (InvalidOperationException ex) { return "refused: " + ex.Message; }
                }
                if (!linked || !danglingMade)
                {
                    Console.WriteLine("  [SKIP] remote assets through a link: this system lets no link be made here");
                }
                else
                {
                    var throughLink = Through("linked/aker", "coin");
                    var throughDangling = Through("dangling/aker", "coin");
                    var throughFile = fileLinked ? Through("files", "coin") : "refused (no file link made)";
                    bool leaked = System.IO.Directory.EnumerateFileSystemEntries(elsewhere, "*", System.IO.SearchOption.AllDirectories).Any();
                    check("remote assets: a link inside the project, to a folder outside or to one not there yet, is refused" + (fileLinked ? ", and so is a file link" : ""),
                        throughLink.StartsWith("refused") && throughDangling.StartsWith("refused") && throughFile.StartsWith("refused") && !leaked,
                        $"{throughLink} | {throughDangling} | {throughFile} | leaked {leaked}");
                }
                try { System.IO.File.Delete(fileLink); } catch { }
                try { System.IO.Directory.Delete(link); } catch { }
                try { System.IO.Directory.Delete(dangling); } catch { }
                try { System.IO.Directory.Delete(elsewhere, true); } catch { }

                // A count a Python plug writes as 12.0 is 12, not the loss of the whole answer.
                using var play = System.Text.Json.JsonDocument.Parse("{\"isPlaying\":true,\"frameCount\":12.0,\"fps\":59.5}");
                var state = RemoteValues.Play(play.RootElement);
                check("remote: a play state with its counts written as floats is read whole",
                    state.IsPlaying && state.FrameCount == 12 && Math.Abs(state.Fps - 59.5) < 1e-9, $"{state.IsPlaying} {state.FrameCount} {state.Fps}");
            }
            finally
            {
                try { System.IO.Directory.Delete(project, true); } catch { }
            }
        }

        /// <summary>A directory link: a symbolic link where the system allows one, else (Windows without the right) a junction.</summary>
        private static bool MakeDirectoryLink(string link, string target)
        {
            try { System.IO.Directory.CreateSymbolicLink(link, target); return true; }
            catch (Exception) when (OperatingSystem.IsWindows())
            {
                var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
                p!.WaitForExit(10_000);
                return new System.IO.DirectoryInfo(link).LinkTarget != null;
            }
            catch (Exception) { return false; }
        }

        /// <summary>`aker-mcp three`: the script put in every document of the tab, and the browser's key names.</summary>
        private static void ThreeMode(Action<string, bool, string?> check)
        {
            const string bridge = "ws://127.0.0.1:1234/?token=secret-token-0123456789";
            var script = ThreeInjection.Build("http://localhost:5173", bridge, "C:/games/app");
            var guard = script.IndexOf("if (location.origin !== \"http://localhost:5173\") return;", StringComparison.Ordinal);
            var plugAt = script.IndexOf("AkerMcpThree", StringComparison.Ordinal);
            var tokenAt = script.IndexOf("secret-token", StringComparison.Ordinal);
            check("three: the injected script checks the page's origin before the plug or the token appear",
                guard > 0 && plugAt > guard && tokenAt > guard && script.Contains("autoAttach("), $"guard {guard}, plug {plugAt}, token {tokenAt}");

            string Key(string name) => AkerMcp.Server.Remote.Cdp.CdpKeys.Resolve(name) is { } k ? $"{k.Name}|{k.Code}|{k.KeyCode}|{k.Text}" : "none";
            var keys = string.Join(", ", new[] { "Space", "Up", "w", "7", "F5", "Enter", "Nope" }.Select(Key));
            check("three: send_input's key names as the browser's key events want them",
                keys == " |Space|32| , ArrowUp|ArrowUp|38|, w|KeyW|87|w, 7|Digit7|55|7, F5|F5|116|, Enter|Enter|13|\r, none", keys);
        }

        /// <summary>A failure the fake plug reports as a bare string in place of the error object.</summary>
        private sealed class StringError : Exception
        {
            public StringError(string message) : base(message) { }
        }

        /// <summary>A failure the fake plug reports with a string code, as a hand-written plug might.</summary>
        private sealed class OddCodeError : Exception
        {
            public OddCodeError(string message) : base(message) { }
        }

        /// <summary>A plug as small as one can be: a two-node scene, an execute that knows "1 + 1", a 4×4 capture.</summary>
        private sealed class FakePlug
        {
            private readonly ClientWebSocket _socket = new ClientWebSocket();
            private readonly Dictionary<string, string> _sets = new Dictionary<string, string>();
            private readonly TaskCompletionSource<bool> _helloAnswered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly SemaphoreSlim _send = new SemaphoreSlim(1, 1);
            private readonly List<string> _pressed = new List<string>();
            private readonly Dictionary<string, byte[]> _sprites = new Dictionary<string, byte[]>();
            private readonly List<string> _captures = new List<string>();
            private double _y = 2;

            /// <summary>The params of every capture the plug was asked for, as JSON.</summary>
            public string Captures() { lock (_captures) return string.Join(" | ", _captures); }

            public bool Connected => _socket.State == WebSocketState.Open;
            public string? LastSet(string property) { lock (_sets) return _sets.TryGetValue(property, out var v) ? v : null; }
            public bool Playing { get; private set; }
            /// <summary>An execute arrived carrying the server's C# probe wrapper: a JavaScript engine would choke on it.</summary>
            public bool SawCSharp { get; private set; }
            public bool Pressed(string key) { lock (_pressed) return _pressed.Contains(key); }
            public bool SpriteIsPng(string name)
            {
                lock (_sprites)
                    return _sprites.TryGetValue(name, out var b) && b.Length > 8 && b[0] == 0x89 && b[1] == (byte)'P' && b[2] == (byte)'N' && b[3] == (byte)'G';
            }

            public async Task Connect(Uri uri, string? origin)
            {
                if (origin != null) _socket.Options.SetRequestHeader("Origin", origin);
                await _socket.ConnectAsync(uri, CancellationToken.None);
                _ = Task.Run(Loop);
            }

            public async Task Hello()
            {
                await Send(new
                {
                    jsonrpc = "2.0", id = "hello-1", method = "hello",
                    @params = new { protocol = 1, engine = "FakePlug", version = "0.1", language = "javascript",
                        capabilities = new[] { "execute", "capture", "play", "input", "sprite" }, project = "C:/games/fake-vite-app",
                        window = "Fake Vite App" },
                });
                await Task.WhenAny(_helloAnswered.Task, Task.Delay(5000));
                await Send(new { jsonrpc = "2.0", method = "log", @params = new { level = "warning", message = "plug ready" } });
            }

            public async Task Close()
            {
                try { await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None); } catch { }
            }

            private async Task Send(object message)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
                await _send.WaitAsync();
                try { await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
                finally { _send.Release(); }
            }

            private async Task Loop()
            {
                var buffer = new byte[1 << 16];
                try
                {
                    while (_socket.State == WebSocketState.Open)
                    {
                        var text = new StringBuilder();
                        WebSocketReceiveResult r;
                        do
                        {
                            r = await _socket.ReceiveAsync(buffer, CancellationToken.None);
                            if (r.MessageType == WebSocketMessageType.Close) return;
                            text.Append(Encoding.UTF8.GetString(buffer, 0, r.Count));
                        } while (!r.EndOfMessage);
                        var message = JsonDocument.Parse(text.ToString()).RootElement.Clone();
                        if (!message.TryGetProperty("method", out var method))
                        {
                            if (message.TryGetProperty("id", out var hid) && hid.ValueKind == JsonValueKind.String && hid.GetString() == "hello-1")
                                _helloAnswered.TrySetResult(true);
                            continue;
                        }
                        var id = message.GetProperty("id");
                        var p = message.TryGetProperty("params", out var pp) ? pp : default;
                        object? result;
                        try { result = Handle(method.GetString()!, p); }
                        catch (Exception ex)
                        {
                            await Send(ex is OddCodeError
                                ? new { jsonrpc = "2.0", id, error = (object)new { code = "E_FAIL", message = ex.Message } }
                                : ex is StringError
                                    ? new { jsonrpc = "2.0", id, error = (object)ex.Message }
                                    : new { jsonrpc = "2.0", id, error = (object)new { code = -32000, message = ex.Message } });
                            continue;
                        }
                        await Send(new { jsonrpc = "2.0", id, result });
                    }
                }
                catch { /* closed */ }
            }

            private static object Node(string path) => new
            {
                path,
                name = path.Substring(path.LastIndexOf('/') + 1),
                type = path.EndsWith("Gun") ? "Mesh" : "Group",
            };

            private object? Handle(string method, JsonElement p)
            {
                string Path() => p.GetProperty("path").GetString()!;
                switch (method)
                {
                    case "scene.roots": return new[] { Node("/Player") };
                    case "scene.node": return Path() is "/Player" or "/Player/Gun" ? Node(Path()) : null;
                    case "scene.children": return Path() == "/Player" ? new[] { Node("/Player/Gun") } : Array.Empty<object>();
                    case "scene.query":
                        var name = p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                        return new[] { "/Player", "/Player/Gun" }.Where(x => name == null || x.EndsWith(name)).Select(Node).ToArray();
                    case "scene.count": return 2;
                    case "node.get":
                        return p.GetProperty("property").GetString() == "position" ? new { x = 1, y = 2, z = 0 } : (object)10;
                    case "node.set":
                        lock (_sets) _sets[p.GetProperty("property").GetString()!] = p.GetProperty("value").GetRawText();
                        return null;
                    case "node.call":
                        if (p.GetProperty("method").GetString() == "explode") throw new OddCodeError("exploded");
                        if (p.GetProperty("method").GetString() == "fizzle") throw new StringError("fizzled");
                        if (p.GetProperty("method").GetString() != "jump") throw new InvalidOperationException("no such method");
                        var args = p.GetProperty("args");
                        return new { height = args[0].GetDouble(), options = args[1] };
                    case "node.properties":
                        return new object[]
                        {
                            new { name = "position", type = "Vector3", canWrite = true, value = new { x = 1, y = 2, z = 0 } },
                            new { name = "health", type = "number", canWrite = true, value = 10 },
                        };
                    case "node.methods":
                        if (Path() == "/Player/Gun") throw new InvalidOperationException("the gun's methods are unavailable");
                        return new object[] { new { name = "jump", returnType = "object", parameters = new object[] { new { name = "height", type = "number" } } } };
                    case "node.components": return Array.Empty<object>();
                    case "execute":
                        var code = p.GetProperty("code").GetString()!;
                        if (code.Contains("(object)"))
                        {
                            SawCSharp = true;
                            return new { success = false, error = "ReferenceError: object is not defined" };
                        }
                        return code == "throw"
                            ? new { success = false, error = "boom" }
                            : new { success = true, returnValue = (object)2, output = "ran in javascript" };
                    case "evaluate":
                        // A two-line "JavaScript": the player's y, whether the game runs, and nothing else is defined.
                        return p.GetProperty("expressions").EnumerateArray().Select(e => e.GetString() switch
                        {
                            "player.position.y" => (object)new { value = _y },
                            "game.running" => new { value = Playing },
                            var other => new { error = $"ReferenceError: {other!.Split('(')[0]} is not defined" },
                        }).ToArray();
                    case "capture":
                        lock (_captures) _captures.Add(p.ValueKind == JsonValueKind.Undefined ? "" : p.GetRawText());
                        return new { mime = "image/png", data = Convert.ToBase64String(TinyPng()) };
                    case "play.state": return new { isPlaying = Playing };
                    case "play.enter": Playing = true; return new { isPlaying = true };
                    case "play.exit": Playing = false; _y = 2; return new { isPlaying = false };
                    case "input.send":
                        var events = p.GetProperty("events");
                        foreach (var ev in events.EnumerateArray())
                            if (ev.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String)
                            {
                                lock (_pressed) _pressed.Add(key.GetString()!);
                                if (key.GetString() == "Space" && Playing) _y = 5; // a jump
                            }
                        return new { success = true, dispatched = events.GetArrayLength() };
                    case "import.sprite":
                        var spriteName = p.GetProperty("name").GetString()!;
                        lock (_sprites) _sprites[spriteName] = Convert.FromBase64String(p.GetProperty("png").GetString()!);
                        var under = p.TryGetProperty("scenePath", out var sp) && sp.ValueKind == JsonValueKind.String ? sp.GetString() : null;
                        return new { assetPath = $"public/{spriteName}.png", nodePath = under == null ? null : $"{under}/{spriteName}" };
                    default: throw new InvalidOperationException("not implemented: " + method);
                }
            }

            private static byte[] TinyPng()
            {
                var rgba = new byte[4 * 4 * 4];
                for (int i = 0; i < rgba.Length; i += 4) { rgba[i] = 10; rgba[i + 1] = 200; rgba[i + 2] = 10; rgba[i + 3] = 255; }
                return AkerMcp.Server.Codecs.EncodePng(rgba, 4, 4);
            }
        }
    }
}
