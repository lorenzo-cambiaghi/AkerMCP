using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Client;
using AkerMcp.Server;
using AkerMcp.Shared.Abstraction;
using AkerMcp.Shared.Ipc;
using AkerMcp.Shared.Protocol;

namespace AkerMcp.Loopback
{
    /// <summary>
    /// CI smoke test: runs the real client -> named-pipe -> EngineConnection -> ToolRegistry stack
    /// against a headless fake engine and asserts the runtime-loop + verification tools end to end.
    /// Exit code 0 = all passed. No editor required.
    /// </summary>
    internal static class Program
    {
        private static int _pass, _fail;

        private static void Check(string name, bool ok, string? detail = null)
        {
            Console.WriteLine($"  [{(ok ? "PASS" : "FAIL")}] {name}" + (ok || detail == null ? "" : "  -- " + Trim(detail)));
            if (ok) _pass++; else _fail++;
        }

        // The children the ProcessRunner checks start, answered before the suite's own (large, async) Main is even
        // compiled, so a child is up within a check's time budget: it echoes its arguments, sleeps after writing its
        // process id, or starts such a sleeper and waits for it (so a kill can be seen to reach the grandchild).
        private static int Main(string[] argv)
        {
            if (argv.Length > 0 && argv[0] == "--aker-echo") { Console.Write(string.Join("|", argv.Skip(1))); return 0; }
            if (argv.Length > 2 && argv[0] == "--aker-sleep")
            {
                System.IO.File.WriteAllText(argv[2], Environment.ProcessId.ToString());
                Thread.Sleep(int.Parse(argv[1]));
                return 0;
            }
            if (argv.Length > 2 && argv[0] == "--aker-spawn")
            {
                var psi = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                foreach (var a in SelfPrefix()) psi.ArgumentList.Add(a);
                psi.ArgumentList.Add("--aker-sleep");
                psi.ArgumentList.Add(argv[1]);
                psi.ArgumentList.Add(argv[2]);
                using var grandchild = System.Diagnostics.Process.Start(psi)!;
                grandchild.WaitForExit();
                return 0;
            }
            return MainAsync().GetAwaiter().GetResult();
        }

        // How to start this program again: the apphost directly, or "dotnet <dll>" when run that way.
        private static List<string> SelfPrefix() =>
            string.Equals(System.IO.Path.GetFileNameWithoutExtension(Environment.ProcessPath), "dotnet", StringComparison.OrdinalIgnoreCase)
                ? new List<string> { typeof(Program).Assembly.Location }
                : new List<string>();

        private static async Task<int> MainAsync()
        {
            Console.WriteLine("AkerMcp loopback CI smoke test\n");
            await ProcessRunnerChecks();

            // Isolate the discovery dir (temp/aker-mcp) from any REAL engine running on this
            // machine, so the loopback only ever finds its own fake. Both PluginDiscovery and
            // EngineConnection derive the dir from Path.GetTempPath(), which reads TMP/TEMP.
            var iso = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aker-loopback-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(iso);
            Environment.SetEnvironmentVariable("TMP", iso);
            Environment.SetEnvironmentVariable("TEMP", iso);

            var fake = new FakeEnginePlugin();
            fake.Start();
            await Task.Delay(300);

            using var engine = new EngineConnection();
            var cts = new CancellationTokenSource();
            // Background retry loop (mirrors Server/Program.cs) so WaitForConnection can reconnect.
            _ = Task.Run(async () =>
            {
                while (!cts.IsCancellationRequested)
                {
                    if (!engine.IsConnected)
                        try { await engine.TryDiscoverAndConnect(cts.Token); } catch { }
                    try { await Task.Delay(250, cts.Token); } catch { break; }
                }
            });

            var connected = await engine.WaitForConnection(10_000, cts.Token);
            Check("connect to fake engine", connected);
            if (!connected) { Cleanup(fake, cts); return 1; }

            var reg = new ToolRegistry(engine);

            // Every tool declares all four hints. A client that sees none assumes
            // destructive + open-world and asks before each call; a half-declared
            // set used to drop every "false" from the wire.
            var incomplete = new List<string>();
            var registered = new HashSet<string>();
            foreach (var t in reg.ListTools().Tools)
            {
                registered.Add(t.Name);
                var a = t.Annotations;
                if (a == null || !a.ReadOnlyHint.HasValue || !a.DestructiveHint.HasValue
                    || !a.IdempotentHint.HasValue || !a.OpenWorldHint.HasValue)
                    incomplete.Add(t.Name);
            }
            Check("every tool declares all four annotation hints", incomplete.Count == 0, string.Join(", ", incomplete));
            var stale = new List<string>();
            foreach (var n in ToolAnnotationTable.Names) if (!registered.Contains(n)) stale.Add(n);
            Check("annotation table names only registered tools", stale.Count == 0, string.Join(", ", stale));
            var reads = 0;
            foreach (var t in reg.ListTools().Tools) if (t.Annotations?.ReadOnlyHint == true) reads++;
            Check("read-only tools are a minority the client may auto-approve", reads >= 12 && reads < registered.Count / 2, $"{reads} of {registered.Count}");

            // The handshake carries the workflow; the full playbook is a resource that
            // needs no engine.
            var hs = ServerInstructions.Handshake(registered, System.Array.Empty<string>(), "full");
            Check("handshake instructions are compact", hs.Length > 600 && hs.Length < 2500, hs.Length.ToString());
            Check("handshake names the inspect/modify/verify order and the guide", hs.Contains("inspect") && hs.Contains(ServerInstructions.GuideUri));
            var coreHs = ServerInstructions.Handshake(ToolProfiles.Core, new[] { "playtest", "build_player" }, "core");
            Check("core handshake lists the hidden tools and how to load them",
                coreHs.Contains("not loaded: playtest, build_player") && coreHs.Contains("--profile full") && !coreHs.Contains("modal dialog"));

            // Profiles: nested, complete, and what each one costs on the wire. Every
            // character of tools/list sits in the model's context on every turn; the
            // budgets are what stop the descriptions from growing back.
            Check("profiles nest: core < standard < full == registered",
                ToolProfiles.Core.Length < ToolProfiles.Standard.Length && ToolProfiles.Standard.Length < ToolProfiles.Full.Length
                && new HashSet<string>(ToolProfiles.Full).SetEquals(registered),
                $"core {ToolProfiles.Core.Length}, standard {ToolProfiles.Standard.Length}, full {ToolProfiles.Full.Length}, registered {registered.Count}");
            var wire = new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };
            // Measured 2026-09-10: 9,117 / 16,516 / 29,327 (before the diet the full list was 36,303
            // with no annotations and 40,466 with them). Raise a ceiling only with a reason next to it.
            // The full ceiling moved from 29,500 to 31,000 for ui_action: twelve actions and their
            // parameters are 2,500 characters that only a session driving the interface by hand pays,
            // which is why the tool sits in 'full' and not in 'standard'. Then to 33,000 for
            // create_music, whose channel/note grammar has to be written out — a model cannot guess
            // that "-" holds a note — and which likewise only the authoring profile pays for. Then to 34,000
            // for set_properties (about 700 characters, in 'standard' as well): eight edits are one call and one
            // undo step instead of eight round trips, or an execute script that records no undo at all.
            // 'standard' from 17,500 to 18,000 for the same tool, which left it 150 characters short of its ceiling.
            // Then 18,500 and 34,500 for search_assets (about 450 characters): finding a material or a prefab took an
            // execute script walking the asset database.
            // In 1.9.0: +engine parameter on every engine-targeting tool (per-call multi-agent routing) and
            // take_screenshot render overrides (view_transform, render_engine, width, height, samples, camera, transparent):
            // 12,000 / 21,500 / 39,000.
            var budget = new Dictionary<string, int> { ["core"] = 12_000, ["standard"] = 21_500, ["full"] = 39_000 };
            foreach (var profile in new[] { "core", "standard", "full" })
            {
                var r2 = new ToolRegistry(engine);
                var (kept, dropped) = r2.ApplyProfile(profile);
                var size = JsonSerializer.Serialize(r2.ListTools().Tools, wire).Length;
                Check($"profile {profile}: {kept.Count} tools, tools/list {size} chars within {budget[profile]}",
                    size <= budget[profile] && kept.Count + dropped.Count == registered.Count);
            }
            // add_primitive: every primitive for every engine, each variant consistent with itself. A field the source does
            // not declare is one set_property cannot find; a file not named after its class does not load in Unity or Godot.
            var primitiveProblems = new List<string>();
            foreach (var p in PrimitiveCatalog.All)
            {
                foreach (var engineName in new[] { "unity", "godot", "stride" })
                {
                    if (!p.Variants.TryGetValue(engineName, out var v)) { primitiveProblems.Add($"{p.Id}: no {engineName}"); continue; }
                    var cls = PrimitiveCatalog.ClassName(v.Source);
                    if (cls.Length == 0) primitiveProblems.Add($"{p.Id}/{engineName}: no class");
                    if (v.DefaultFile != null && System.IO.Path.GetFileNameWithoutExtension(v.DefaultFile) != cls)
                        primitiveProblems.Add($"{p.Id}/{engineName}: file {v.DefaultFile} is not named after {cls}");
                    if (engineName != "stride" && v.DefaultFile == null) primitiveProblems.Add($"{p.Id}/{engineName}: no default file");
                    if (string.IsNullOrWhiteSpace(v.Next)) primitiveProblems.Add($"{p.Id}/{engineName}: no next step");
                    foreach (var field in v.Fields)
                    {
                        var declared = System.Text.RegularExpressions.Regex.IsMatch(v.Source,
                            (engineName == "godot" ? @"\[Export\]\s+public\s+" : @"public\s+") + @"[\w<>?]+\s+" + field + @"\b");
                        if (!declared) primitiveProblems.Add($"{p.Id}/{engineName}: field {field} is not declared {(engineName == "godot" ? "[Export] public" : "public")}");
                    }
                }
            }
            Check("every primitive has a Unity, a Godot and a Stride variant, each declaring the fields it lists, in a file named after its class",
                PrimitiveCatalog.All.Count == 5 && primitiveProblems.Count == 0, string.Join("; ", primitiveProblems));

            var platformer = PrimitiveCatalog.Find("platformer_controller_2d")!;
            var godotVariant = platformer.Variants["godot"];
            var fromRes = ToolRegistry.PrimitivePath("godot", godotVariant, "res://scripts/PlatformerController2D.cs", out _);
            var strideMissing = ToolRegistry.PrimitivePath("stride", platformer.Variants["stride"], null, out var strideError);
            var absolute = ToolRegistry.PrimitivePath("godot", godotVariant, "C:/Game/scripts/X.cs", out var absoluteError);
            var unityDefault = ToolRegistry.PrimitivePath("unity", platformer.Variants["unity"], "  ", out _);
            Check("add_primitive's paths: res:// is taken off a Godot path and the hint names it once; Stride needs a path; an absolute one is refused; a blank one is the default",
                fromRes == "scripts/PlatformerController2D.cs"
                && ToolRegistry.PrimitiveNext(godotVariant, fromRes).Contains("GD.Load<Script>(\"res://scripts/PlatformerController2D.cs\")")
                && strideMissing == null && strideError!.Contains(".Game/Scripts/PlatformerController2D.cs")
                && absolute == null && absoluteError!.Contains("relative")
                && unityDefault == "Assets/Scripts/PlatformerController2D.cs"
                && ToolRegistry.PrimitiveNext(platformer.Variants["unity"], unityDefault).Contains("Input Manager"),
                $"{fromRes} | {strideError} | {absoluteError} | {unityDefault}");

            var (inc, _) = new ToolRegistry(engine).ApplyProfile("core", include: new[] { "playtest" }, exclude: new[] { "delete" });
            Check("include/exclude adjust a profile by name", inc.Contains("playtest") && !inc.Contains("delete"));
            var badProfile = false;
            try { ToolProfiles.Resolve("turbo"); } catch (System.ArgumentException) { badProfile = true; }
            Check("an unknown profile name is refused", badProfile);

            // ui_action coordinates. The model points at a JPEG that was shrunk to fit 1920 px
            // and knows nothing about where the window is; the server owns both halves of the
            // conversion, so this arithmetic is the whole feature. An error here does not throw
            // — it clicks somewhere else and reports success.
            var unscaled = new CaptureAnchor
            {
                OriginX = 100, OriginY = 40,
                SourceWidth = 1600, SourceHeight = 900,
                ImageWidth = 1600, ImageHeight = 900,
            };
            Check("an unscaled capture maps a pixel to the window origin plus that pixel",
                unscaled.ToScreen(0, 0) == (100, 40) && unscaled.ToScreen(800, 450) == (900, 490),
                $"{unscaled.ToScreen(0, 0)} and {unscaled.ToScreen(800, 450)}");

            // 2560x1440 leaves the server as 1920x1080: two thirds of the way across the image
            // is two thirds of the way across the window, not 1707 px from its left edge.
            var shrunk = new CaptureAnchor
            {
                OriginX = 0, OriginY = 0,
                SourceWidth = 2560, SourceHeight = 1440,
                ImageWidth = 1920, ImageHeight = 1080,
            };
            Check("a shrunk capture undoes its own scale",
                shrunk.ToScreen(960, 540) == (1280, 720) && shrunk.ToScreen(1919, 1079) == (2559, 1439),
                $"{shrunk.ToScreen(960, 540)} and {shrunk.ToScreen(1919, 1079)}");

            // A monitor left of the primary has negative coordinates; a click there must not be
            // folded back onto screen one.
            var secondMonitor = new CaptureAnchor
            {
                OriginX = -1920, OriginY = 200,
                SourceWidth = 800, SourceHeight = 600,
                ImageWidth = 800, ImageHeight = 600,
            };
            Check("a window on a monitor left of the primary keeps its negative coordinates",
                secondMonitor.ToScreen(10, 10) == (-1910, 210), $"{secondMonitor.ToScreen(10, 10)}");

            Check("points outside the image are rejected, inside accepted",
                shrunk.Contains(0, 0) && shrunk.Contains(1919, 1079)
                && !shrunk.Contains(1920, 500) && !shrunk.Contains(-1, 0) && !shrunk.Contains(500, 1080));

            var moved = shrunk.WithOrigin(300, 150);
            Check("a moved window keeps its image, only the origin follows",
                moved.ImageWidth == shrunk.ImageWidth && moved.SourceWidth == shrunk.SourceWidth
                && moved.ToScreen(960, 540) == (1580, 870), $"{moved.ToScreen(960, 540)}");

            Check("the anchor tells the model what the pixels mean",
                shrunk.Describe().Contains("1920x1080") && shrunk.Describe().Contains("2560x1440"),
                shrunk.Describe());

            // Protocol skew. Every optional capability here is "the older peer answers
            // NOT_SUPPORTED", so a minor difference is normal operation and must not be
            // reported as breakage — a warning that cries wolf on every release is one nobody
            // reads on the release that matters.
            Check("a minor protocol difference is compatible, not a mismatch",
                !EngineConnection.DescribeVersionSkew("1.6.0", "1.7.0").breaking
                && !EngineConnection.DescribeVersionSkew("1.7.0", "1.6.0").breaking);
            Check("the same version says nothing at all",
                EngineConnection.DescribeVersionSkew("1.7.0", "1.7.0").message == null);
            Check("a major difference is a real mismatch",
                EngineConnection.DescribeVersionSkew("2.0.0", "1.7.0").breaking
                && EngineConnection.DescribeVersionSkew("nonsense", "1.7.0").breaking);

            // One version, three places: IpcConstants.ProtocolVersion and the <Version> of the two
            // packable csproj. The packages are versioned by the protocol they speak, so a drift
            // here ships a package that announces a contract it does not implement.
            static string PackageVersionOf(System.Type t)
            {
                var attrs = t.Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false);
                var v = attrs.Length > 0
                    ? ((System.Reflection.AssemblyInformationalVersionAttribute)attrs[0]).InformationalVersion
                    : (t.Assembly.GetName().Version?.ToString() ?? "");
                return v.Split('+')[0];   // the SDK appends +<commit> when SourceLink is on
            }
            var product = ServerVersion.Product;
            Check($"the server announces a real product version ({product}), not the SDK default",
                product != "1.0.0" && System.Text.RegularExpressions.Regex.IsMatch(product, @"^\d+\.\d+\.\d+$"),
                product);
            var protocol = AkerMcp.Shared.Ipc.IpcConstants.ProtocolVersion;
            Check($"AkerMcp.Shared package version equals the IPC protocol version {protocol}",
                PackageVersionOf(typeof(AkerMcp.Shared.Ipc.IpcConstants)) == protocol, PackageVersionOf(typeof(AkerMcp.Shared.Ipc.IpcConstants)));
            Check($"AkerMcp.Client package version equals the IPC protocol version {protocol}",
                PackageVersionOf(typeof(AkerMcp.Client.EnginePluginBase)) == protocol, PackageVersionOf(typeof(AkerMcp.Client.EnginePluginBase)));
            var hiddenCall = await Call(new ToolRegistry(engine).Tap(r => r.ApplyProfile("core")), "playtest", new { });
            Check("calling a hidden tool names the profile and the fix", Text(hiddenCall).Contains("not loaded in tool profile 'core'") && Text(hiddenCall).Contains("--profile full"), Text(hiddenCall));
            var tooLong = new List<string>();
            foreach (var t in reg.ListTools().Tools)
            {
                if (string.IsNullOrWhiteSpace(t.Description) || t.Description.Length > 800) tooLong.Add($"{t.Name}({t.Description?.Length ?? 0})");
                if (t.InputSchema.GetRawText().Contains("\"title\":\"")) tooLong.Add($"{t.Name}(schema title)");
            }
            Check("every description is present and under 800 chars, no schema titles", tooLong.Count == 0, string.Join(", ", tooLong));
            var titledParam = reg.ListTools().Tools.First(t => t.Name == "capture_window").InputSchema.GetRawText();
            Check("a parameter named 'title' survives the title strip", titledParam.Contains("\"title\": {") || titledParam.Contains("\"title\":{"));
            var resources = new ResourceRegistry(engine);
            Check("aker://guide is listed", resources.ListResources().Resources.Exists(r => r.Uri == ServerInstructions.GuideUri));
            var guideRead = await resources.ReadResource(
                JsonSerializer.Deserialize<JsonElement>("{\"uri\":\"" + ServerInstructions.GuideUri + "\"}"), cts.Token);
            Check("aker://guide reads without forwarding to the engine",
                guideRead.Contents.Count == 1 && (guideRead.Contents[0].Text ?? "").Length > 2000
                && guideRead.Contents[0].MimeType == "text/markdown");

            // tools/list exposes the new tools
            var names = new HashSet<string>();
            foreach (var t in reg.ListTools().Tools) names.Add(t.Name);
            foreach (var n in new[] { "enter_play", "exit_play", "get_play_state", "set_play_pause", "play_step",
                                      "capture_sequence", "send_input", "sample_state", "assert_state", "playtest",
                                      "create_sound", "add_primitive" })
                Check($"tools/list has {n}", names.Contains(n));

            // enter_play -> HandlePlayTransition settle-poll confirms the state
            var r = await Call(reg, "enter_play", new { });
            Check("enter_play ok", !r.IsError, Text(r));
            Check("enter_play confirms isPlaying:true (settle-poll)", Text(r).Contains("\"isPlaying\":true"), Text(r));

            var gs = await Call(reg, "get_play_state", new { });
            Check("get_play_state isPlaying:true", Text(gs).Contains("\"isPlaying\":true"), Text(gs));

            // FrameCount must advance across reads — the "is the game loop actually live?" check.
            var s1 = await Call(reg, "get_play_state", new { });
            var s2 = await Call(reg, "get_play_state", new { });
            long f1 = ExtractLong(Text(s1), "frameCount"), f2 = ExtractLong(Text(s2), "frameCount");
            Check("frameCount advances (live loop)", f2 > f1 && f1 >= 0, $"{f1} -> {f2}");

            var sp = await Call(reg, "set_play_pause", new { paused = true });
            Check("set_play_pause isPaused:true", Text(sp).Contains("\"isPaused\":true"), Text(sp));

            var stp = await Call(reg, "play_step", new { frames = 3 });
            Check("play_step ok", !stp.IsError, Text(stp));

            var si = await Call(reg, "send_input", new { events = new[] { new { type = "key", key = "Space", hold_ms = 40 } } });
            Check("send_input ok (engine-internal)", !si.IsError, Text(si));
            Check("send_input reached the fake simulator", fake.Input.Received.Count >= 1);

            // A key with neither 'pressed' nor 'hold_ms' is a tap. It used to be a press with no
            // release: the key stayed down in the game, and on the OS path on the whole desktop.
            int tapFrom = fake.Input.Received.Count;
            await Call(reg, "send_input", new
            {
                events = new object[] { new { type = "key", key = "Space" }, new { type = "key", key = "Space", pressed = true } },
            });
            var taps = fake.Input.Received.Skip(tapFrom).ToList();
            Check("a bare key is a tap, an explicit press stays a press",
                taps.Count == 2 && taps[0].HoldMs > 0 && taps[1].HoldMs == 0 && taps[1].Pressed,
                string.Join(", ", taps.Select(t => $"pressed={t.Pressed} hold={t.HoldMs}")));

            // get_console_logs: count is how many MATCHING entries come back. The handler used to cut the buffer to
            // the last `count` entries and filter afterwards, so a warning older than `count` lines was reported as
            // "(No matching log entries)" while it was still in the buffer.
            fake.Editor.Logs.Add(new LogEntry { Timestamp = DateTime.Now, Level = LogLevel.Warning, Message = "loopback warning marker" });
            for (int i = 0; i < 60; i++)
                fake.Editor.Logs.Add(new LogEntry { Timestamp = DateTime.Now, Level = LogLevel.Info, Message = $"loopback info {i}" });
            var warn = await Call(reg, "get_console_logs", new { level_filter = "warning", count = 5 });
            Check("get_console_logs filters the whole buffer before counting (level)", Text(warn).Contains("loopback warning marker"), Text(warn));
            var found = await Call(reg, "get_console_logs", new { search = "warning marker", count = 3 });
            Check("get_console_logs filters the whole buffer before counting (search)", Text(found).Contains("loopback warning marker"), Text(found));
            var tail = await Call(reg, "get_console_logs", new { count = 2 });
            Check("get_console_logs without filters still returns only the last count",
                Text(tail).Contains("loopback info 59") && Text(tail).Contains("loopback info 58") && !Text(tail).Contains("loopback info 57"), Text(tail));
            // An empty answer names the window it searched: the engines keep a few hundred entries, and a bare "no
            // matches" read as "it never happened" for a warning that had already scrolled out of the buffer.
            var none = await Call(reg, "get_console_logs", new { search = "a marker nobody logged", count = 5 });
            Check("get_console_logs says how far back an empty search went",
                Text(none).Contains($"in the last {fake.Editor.Logs.Count} console entries, since {fake.Editor.Logs[0].Timestamp:HH:mm:ss}"), Text(none));

            // Values an engine hands out as they are. UnityEngine.Vector3 has a property of its own type (normalized), and
            // System.Text.Json followed it 64 levels down: inspect failed on EVERY Unity GameObject, because every Transform
            // has a position. An enum came back as {"value__":1}.
            var probe = Text(await Call(reg, "inspect", new { target = FakeProbeNode.ProbePath }));
            Check("inspect writes a vector whose property returns its own type", probe.Contains("\"x\":1") && probe.Contains("\"z\":3"), probe);
            Check("inspect writes an enum by name", probe.Contains("\"SolidColor\""), probe);
            fake.Editor.SelectedPath = FakeProbeNode.ProbePath;
            var selection = Text(await Call(reg, "get_selection", new { }));
            fake.Editor.SelectedPath = null;
            Check("get_selection writes the same values inspect does", selection.Contains("\"x\":1") && selection.Contains("\"SolidColor\""), selection);
            var modeValue = Text(await Call(reg, "get_property", new { object_path = FakeProbeNode.ProbePath, property_path = "mode" }));
            Check("get_property writes an enum by name, not {value__}", modeValue.Contains("\"SolidColor\"") && !modeValue.Contains("value__"), modeValue);
            // Last on purpose: before the guard this one does not fail, it overflows the stack and takes the process down.
            var stampValue = Text(await Call(reg, "get_property", new { object_path = FakeProbeNode.ProbePath, property_path = "stamp" }));
            Check("a property-only struct with a property of its own type is written once, not recursed into",
                stampValue.Contains("\"Ticks\":42"), stampValue);
            var loopValue = Text(await Call(reg, "get_property", new { object_path = FakeProbeNode.ProbePath, property_path = "loop" }));
            Check("two structs that return each other are cut at the depth limit, not followed forever",
                loopValue.Contains("\"id\":7") || loopValue.Contains("\"Id\":7"), loopValue.Length > 300 ? loopValue.Substring(0, 300) : loopValue);

            // query's property_filter was in the schema and in the description, and nothing read it: the handler never
            // copied it into the filter and no engine implemented it. A query for a value the object does not have
            // answered with the object, as if it matched.
            string QueryFor(object propertyFilter) => Text(Call(reg, "query", new { property_filter = propertyFilter }).GetAwaiter().GetResult());
            var matching = QueryFor(new { mode = "SolidColor" });
            var notMatching = QueryFor(new { mode = "Off" });
            Check("query property_filter keeps an object whose value matches", matching.Contains(FakeProbeNode.ProbePath), matching);
            Check("query property_filter drops an object whose value does not match", !notMatching.Contains(FakeProbeNode.ProbePath), notMatching);
            var partialVector = QueryFor(new { position = new { y = 2 } });
            var wrongVector = QueryFor(new { position = new { y = 3 } });
            Check("query property_filter matches a struct on the members given",
                partialVector.Contains(FakeProbeNode.ProbePath) && !wrongVector.Contains(FakeProbeNode.ProbePath), partialVector + " / " + wrongVector);
            var noSuchMember = QueryFor(new { position = new { w = 1 } });
            Check("query property_filter drops an object whose struct lacks a member the filter names",
                !noSuchMember.Contains(FakeProbeNode.ProbePath), noSuchMember);
            var missing = QueryFor(new { noSuchProperty = 1 });
            Check("query property_filter drops an object without the property", !missing.Contains(FakeProbeNode.ProbePath), missing);

            // set_property looks the member's type up on the node's object; on Unity that is the GameObject, which has
            // neither "position" nor "BoxCollider.size", so the value went on as its JSON text and only Convert.ChangeType
            // read it: a vector, a colour or an enum by name could not be set at all, and a number was parsed with the
            // process culture.
            await Call(reg, "set_property", new { object_path = FakeProbeNode.ProbePath, property_path = "Position", value = new { x = 4, y = 5, z = 6 } });
            var state = FakeProbeNode.State;
            Check("set_property writes a struct from a JSON object the node's object cannot type",
                state.Position.x == 4 && state.Position.y == 5 && state.Position.z == 6, $"{state.Position.x} {state.Position.y} {state.Position.z}");
            await Call(reg, "set_property", new { object_path = FakeProbeNode.ProbePath, property_path = "Mode", value = "SolidColor" });
            Check("set_property writes an enum by name", state.Mode == FakeMode.SolidColor, state.Mode.ToString());
            var culture = System.Globalization.CultureInfo.DefaultThreadCurrentCulture;
            System.Globalization.CultureInfo.DefaultThreadCurrentCulture = new System.Globalization.CultureInfo("it-IT");
            try { await Call(reg, "set_property", new { object_path = FakeProbeNode.ProbePath, property_path = "Scale", value = 0.5 }); }
            finally { System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture; }
            Check("set_property reads a decimal point whatever the process culture (it-IT)",
                Math.Abs(state.Scale - 0.5f) < 1e-6f, state.Scale.ToString(System.Globalization.CultureInfo.InvariantCulture));
            // The reading of JSON text stops at value types: for a reference the serializer would construct a new object,
            // and a Unity asset built with Activator is a broken one. A string for a reference member is refused.
            var asset = await Call(reg, "set_property", new { object_path = FakeProbeNode.ProbePath, property_path = "Asset", value = "someAsset" });
            Check("set_property refuses text for a reference member instead of constructing one",
                state.Asset == null && Text(asset).Contains("Cannot convert"), Text(asset));

            // A value that does not fit is an error, never a zero; reads go through the shared twin; deadlines; log levels.
            await Mechanisms.Run((name, a) => Call(reg, name, a), Check);

            // The stdio loop, the discovery directory, the main-thread queue and the pipe's frame limit.
            await ServerMechanisms.Run(Check);

            // `arguments` is optional in tools/call. Without it, every forwarded tool used to fail on an element that
            // claimed a value it did not have.
            var bare = await reg.CallTool(JsonSerializer.SerializeToElement(new { name = "get_selection" }), CancellationToken.None);
            Check("a forwarded tool called without `arguments` still reaches the engine", !bare.IsError, Text(bare));

            // execute waits as long as the caller asked. The server used to give up at its fixed request deadline (30 s)
            // whatever timeout_ms said: a longer script answered "timed out after 30s" while the engine was still working.
            // The deadline is shortened here so the bench does not wait thirty real seconds; the ratio is the same.
            engine.DefaultRequestTimeoutMs = 1_000;
            fake.Executor.DelayMs = 1_500;
            var patient = await Call(reg, "execute", new { code = "return 1;", timeout_ms = 3_000 });
            Check("execute honours a timeout_ms longer than the default request deadline",
                !patient.IsError && Text(patient).Contains("\"success\":true"), Text(patient));
            var impatient = await Call(reg, "execute", new { code = "return 1;" });
            Check("without timeout_ms the default request deadline still applies",
                impatient.IsError && Text(impatient).Contains("timed out"), Text(impatient));
            fake.Executor.DelayMs = 0;
            await Task.Delay(700);   // let the abandoned script finish before the next call
            engine.DefaultRequestTimeoutMs = 30_000;

            var cap = await Call(reg, "capture_sequence", new { count = 2, interval_ms = 10 });
            Check("capture_sequence returns 2 images", CountImages(cap) == 2, $"images={CountImages(cap)}; " + Text(cap));

            // Consent. The tools that reach around the engine to the OS are the ones an
            // in-process gate cannot see, so this is where a revoked session used to keep
            // working: the adapter returned nothing, the server read that as "cannot" rather
            // than "will not", and photographed the window itself.
            var callsBefore = fake.Consent.Calls;
            var lw = await Call(reg, "list_windows", new { });
            Check("list_windows works while consent is granted", !Text(lw).Contains("refused"), Text(lw));
            for (int i = 0; i < 4; i++) await Call(reg, "list_windows", new { });
            Check("a granted answer is cached, not asked once per call",
                fake.Consent.Calls - callsBefore <= 2, $"{fake.Consent.Calls - callsBefore} asks for 5 calls");

            fake.Consent.Granted = false;
            await Task.Delay(5200);   // let the cached answer go stale

            var lwDenied = await Call(reg, "list_windows", new { });
            Check("list_windows is refused once the session is revoked",
                lwDenied.IsError && Text(lwDenied).Contains("revoked the session"), Text(lwDenied));

            var cwDenied = await Call(reg, "capture_window", new { title = "anything" });
            Check("capture_window is refused too", cwDenied.IsError && Text(cwDenied).Contains("revoked"), Text(cwDenied));

            var fwDenied = await Call(reg, "focus_window", new { title = "anything" });
            Check("focus_window is refused too", fwDenied.IsError && Text(fwDenied).Contains("revoked"), Text(fwDenied));

            var uiDenied = await Call(reg, "ui_action", new { action = "screenshot", window_title = "anything" });
            Check("ui_action is refused too", uiDenied.IsError && Text(uiDenied).Contains("revoked"), Text(uiDenied));

            var siDenied = await Call(reg, "send_input", new
            {
                events = new[] { new { type = "key", key = "Space" } },
                coords = "image",   // forces the OS-level path, where the refusal has to hold
            });
            Check("send_input's OS-level path is refused too",
                siDenied.IsError && Text(siDenied).Contains("revoked"), Text(siDenied));

            // A named window takes the OS-level path, never the engine's: the in-process path can
            // reach no window but the game view, and Unity used to take a click meant for one of the
            // editor's floating windows, put it in the Game View and answer success. Checked with
            // the session revoked, so that the routing shows (refused, and the fake simulator got
            // nothing) without any real input reaching this machine.
            int inputsBefore = fake.Input.Received.Count;
            var siNamed = await Call(reg, "send_input", new
            {
                events = new[] { new { type = "key", key = "Space" } },
                window_title = "anything",
            });
            Check("send_input with window_title goes OS-level, not in-process",
                siNamed.IsError && Text(siNamed).Contains("revoked") && fake.Input.Received.Count == inputsBefore,
                $"{Text(siNamed)} (engine got {fake.Input.Received.Count - inputsBefore})");

            fake.Consent.Granted = true;
            await Task.Delay(5200);
            var lwAgain = await Call(reg, "list_windows", new { });
            Check("granting it again lets the tools through",
                !Text(lwAgain).Contains("refused"), Text(lwAgain));

            // Pause AI and read-only, as the editor sets them, with the server's cached answer just refreshed as granted
            // (list_windows above): the plugin declines in-process requests itself, a call that acts asks afresh, and a
            // refusal from the plugin drops the cache. Nothing here waits the cache out or resets it.
            var consentGate = (ConsentGate)typeof(ToolRegistry).GetField("_consent", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(reg)!;
            fake.Consent.ReadOnly = true;
            // The click first, before any refusal from the plugin could drop the cache: an acting call asks afresh.
            var roClick = await Call(reg, "ui_action", new { action = "left_click", x = 1, y = 1, window_title = "aker-loopback-no-such-window" });
            var roInspect = await Call(reg, "inspect", new { target = "/Probe" });
            var roSet = await Call(reg, "set_property", new { object_path = "/Probe", property_path = "Position", value = new { x = 1, y = 2, z = 3 } });
            var roExecute = await Call(reg, "execute", new { code = "using System;\n// a comment\nreturn 1;" });
            var roList = await Call(reg, "list_windows", new { });
            Check("read-only: inspect and list_windows go through; set_property, execute and a click are declined at once with the editor's reason",
                !roInspect.IsError && !Text(roList).Contains("refused")
                && roSet.IsError && Text(roSet).Contains("look but not change") && roExecute.IsError && Text(roExecute).Contains("look but not change")
                && roClick.IsError && Text(roClick).Contains("look but not change"),
                $"{Text(roSet)} | {Text(roExecute)} | {Text(roClick)}");

            fake.Consent.ReadOnly = false;
            fake.Consent.Granted = false;
            var pausedInspect = await Call(reg, "inspect", new { target = "/Probe" });
            Check("paused: the plugin declines even a read, with the editor's reason",
                pausedInspect.IsError && Text(pausedInspect).Contains("refused") && Text(pausedInspect).Contains(fake.Consent.Reason), Text(pausedInspect));
            var pausedShot = await Call(reg, "take_screenshot", new { });
            Check("paused: a screenshot the plugin declined is not taken from the screen instead, and the plugin's own refusal is the answer",
                pausedShot.IsError && Text(pausedShot).Contains("take_screenshot refused") && Text(pausedShot).Contains(fake.Consent.Reason), Text(pausedShot));
            var pausedList = await Call(reg, "list_windows", new { });
            Check("paused: the plugin's refusal dropped the server's cached yes, so the OS-level tools are refused at once",
                pausedList.IsError && Text(pausedList).Contains("refused"), Text(pausedList));
            int inputsBeforePause = fake.Input.Received.Count;
            var pausedKey = await Call(reg, "send_input", new { events = new[] { new { type = "key", key = "Space" } } });
            Check("paused: input the plugin declined is not typed at the OS level instead",
                pausedKey.IsError && Text(pausedKey).Contains(fake.Consent.Reason) && fake.Input.Received.Count == inputsBeforePause, Text(pausedKey));
            fake.Consent.Granted = true;
            consentGate.Reset();

            // What the editor shows: the requests the plugin answered, newest last, with their target.
            await Call(reg, "inspect", new { target = "/Probe" });
            await Call(reg, "inspect", new { target = "/Probe" });
            var log = fake.ActivityLog.Snapshot();
            var declinedInspect = log.LastOrDefault(e => e.Method == "inspect" && !e.Succeeded);
            var executeEntry = log.LastOrDefault(e => e.Method == "execute");
            Check("the activity log records each request with its target and outcome, a refusal as declined",
                declinedInspect != null && declinedInspect.Target == "/Probe" && declinedInspect.Declined && declinedInspect.Error!.Contains("refused")
                && log.Any(e => e.Method == "set_property" && e.Declined) && log.All(e => e.Method != "ping" && e.Method != "get_consent"),
                string.Join(" | ", log.Select(e => $"{e.Method} {e.Target} {e.Succeeded}")));
            Check("an execute is logged by its first line that is not a using or a comment",
                executeEntry?.Target == "return 1;", executeEntry?.Target ?? "no execute entry");
            Check("identical requests in a row are one line with a count",
                log[log.Count - 1].Method == "inspect" && log[log.Count - 1].Count == 2 && log[log.Count - 1].Succeeded,
                string.Join(" | ", log.Skip(log.Count - 3).Select(e => $"{e.Method} x{e.Count} {e.Succeeded}")));

            var ring = new AkerMcp.Client.ToolActivityLog();
            var versionBefore = ring.Version;
            for (int i = 0; i < 35; i++) ring.Add(new AkerMcp.Client.ToolActivity { Method = "m" + i });
            var ringKept = ring.Snapshot();
            Check("the activity log keeps the last 30, oldest first, and its version moves with each entry",
                ringKept.Count == 30 && ringKept[0].Method == "m5" && ringKept[29].Method == "m34" && ring.Version == versionBefore + 35,
                string.Join(",", ringKept.Select(e => e.Method).Take(3)));
            ring.Add(new AkerMcp.Client.ToolActivity { Method = "poll", Succeeded = true, RequestId = 1 });
            ring.Add(new AkerMcp.Client.ToolActivity { Method = "poll", Succeeded = true, RequestId = 2 });
            ring.MarkFailed(2, "result too large to send");
            var afterFail = ring.Snapshot(out var ringVersion);
            Check("a reply that could not be sent turns its request into a failure, out of the run it was folded into",
                afterFail.Count == 30 && afterFail[28].Method == "poll" && afterFail[28].Count == 1 && afterFail[28].Succeeded
                && afterFail[29].Method == "poll" && !afterFail[29].Succeeded && afterFail[29].Error == "result too large to send"
                && ringVersion == ring.Version,
                string.Join(" | ", afterFail.Skip(27).Select(e => $"{e.Method} x{e.Count} {e.Succeeded}")));

            // Synthetic input goes to whatever is in front. A target that could not be focused was
            // noted in the answer and typed at anyway — into the terminal, the IDE, the browser.
            // (A Shift tap, so a regression costs this machine no more than a modifier blip.)
            var siLost = await Call(reg, "send_input", new
            {
                events = new[] { new { type = "key", key = "Shift", hold_ms = 10 } },
                window_title = "aker-loopback-no-such-window-" + Guid.NewGuid().ToString("N"),
            });
            Check("send_input refuses when its window cannot be focused, and sends nothing",
                siLost.IsError && Text(siLost).Contains("Input not sent"), Text(siLost));

            // "No policy here" arrives in three different sentences and only one of them was
            // being read. A plugin older than the method answers "Unknown method: get_consent",
            // never the word NOT_SUPPORTED — so every OS-level call kept paying an IPC round
            // trip for the whole session, invisibly, because the fallback is permissive.
            // ---- sfxr ---------------------------------------------------------------
            // "Sounds better" is not testable, but the things that make it better are. Two
            // cheap measures do the work: the zero-crossing rate stands in for brightness
            // (a hiss crosses zero constantly, a rumble rarely), and RMS over a slice stands
            // in for the envelope's shape.
            static short[] Render(string json)
            {
                var wav = SoundSynthesizer.RenderToWav(JsonSerializer.Deserialize<JsonElement>(json));
                var pcm = new short[(wav.Length - 44) / 2];
                for (int i = 0; i < pcm.Length; i++) pcm[i] = BitConverter.ToInt16(wav, 44 + i * 2);
                return pcm;
            }
            static double Zcr(short[] pcm)
            {
                int crossings = 0;
                for (int i = 1; i < pcm.Length; i++)
                    if ((pcm[i - 1] < 0) != (pcm[i] < 0)) crossings++;
                return pcm.Length > 1 ? (double)crossings / pcm.Length : 0;
            }
            static double Rms(short[] pcm, double from, double to)
            {
                int a = (int)(pcm.Length * from), b = (int)(pcm.Length * to);
                if (b <= a) return 0;
                double sum = 0;
                for (int i = a; i < b; i++) sum += (double)pcm[i] * pcm[i];
                return Math.Sqrt(sum / (b - a));
            }

            // The bug that made every impact sound the same: the noise oscillator ignored
            // frequency, so this ratio used to be 1.0 whatever was asked for.
            var noiseLow = Zcr(Render("{\"wave\":\"noise\",\"freq\":200,\"duration\":0.4}"));
            var noiseHigh = Zcr(Render("{\"wave\":\"noise\",\"freq\":4000,\"duration\":0.4}"));
            Check("noise takes a pitch: 4000 Hz is far brighter than 200 Hz",
                noiseHigh > noiseLow * 3, $"zcr {noiseLow:0.0000} vs {noiseHigh:0.0000}");

            // The single biggest reason a raw square is unpleasant: every harmonic up to Nyquist.
            var openSquare = Zcr(Render("{\"wave\":\"square\",\"freq\":800,\"duration\":0.3}"));
            var filtered = Zcr(Render("{\"wave\":\"square\",\"freq\":800,\"duration\":0.3,\"lowpass\":900}"));
            Check("a low-pass takes the edge off", filtered < openSquare,
                $"zcr {openSquare:0.0000} open vs {filtered:0.0000} filtered");

            var noPunch = Rms(Render("{\"wave\":\"square\",\"freq\":440,\"duration\":0.4}"), 0, 0.15);
            var withPunch = Rms(Render("{\"wave\":\"square\",\"freq\":440,\"duration\":0.4,\"punch\":0.8}"), 0, 0.15);
            Check("punch puts the energy at the start", withPunch > noPunch * 1.1,
                $"rms {noPunch:0} vs {withPunch:0}");

            var linearTail = Rms(Render("{\"wave\":\"square\",\"freq\":440,\"duration\":0.4,\"decay\":0.3,\"decay_curve\":\"linear\"}"), 0.6, 0.9);
            var expTail = Rms(Render("{\"wave\":\"square\",\"freq\":440,\"duration\":0.4,\"decay\":0.3}"), 0.6, 0.9);
            Check("the default decay is exponential, so the tail dies sooner than linear",
                expTail < linearTail, $"rms tail {expTail:0} exp vs {linearTail:0} linear");

            var flat = Zcr(Render("{\"wave\":\"square\",\"freq\":600,\"duration\":0.3}"));
            var thin = Zcr(Render("{\"wave\":\"square\",\"freq\":600,\"duration\":0.3,\"duty\":0.1}"));
            Check("duty cycle changes the tone without changing the pitch",
                Math.Abs(thin - flat) < flat * 0.25 && thin > 0, $"zcr {flat:0.0000} vs {thin:0.0000}");

            var plain = Render("{\"wave\":\"square\",\"freq\":300,\"duration\":0.5}");
            var arped = Render("{\"wave\":\"square\",\"freq\":300,\"duration\":0.5,\"arpeggio\":2.0,\"arpeggio_delay\":0.1}");
            Check("arpeggio lifts the pitch partway through",
                Zcr(arped) > Zcr(plain) * 1.4, $"zcr {Zcr(plain):0.0000} vs {Zcr(arped):0.0000}");

            var once = Rms(Render("{\"wave\":\"square\",\"freq\":500,\"duration\":0.6,\"decay\":0.1}"), 0.7, 1.0);
            var repeated = Rms(Render("{\"wave\":\"square\",\"freq\":500,\"duration\":0.6,\"decay\":0.1,\"repeat\":8}"), 0.7, 1.0);
            Check("repeat retriggers the envelope instead of leaving silence",
                repeated > once * 2, $"rms late {once:0} vs {repeated:0}");

            // ---- chiptune -----------------------------------------------------------
            static short[] Music(string json)
            {
                var wav = MusicSequencer.RenderToWav(JsonSerializer.Deserialize<JsonElement>(json));
                var pcm = new short[(wav.Length - 44) / 2];
                for (int i = 0; i < pcm.Length; i++) pcm[i] = BitConverter.ToInt16(wav, 44 + i * 2);
                return pcm;
            }

            Check("A4 is 440 Hz and the octaves and accidentals follow from it",
                MusicSequencer.TryNoteToFrequency("A4", out var a4) && Math.Abs(a4 - 440) < 0.01
                && MusicSequencer.TryNoteToFrequency("A5", out var a5) && Math.Abs(a5 - 880) < 0.01
                && MusicSequencer.TryNoteToFrequency("C4", out var c4) && Math.Abs(c4 - 261.63) < 0.05
                && MusicSequencer.TryNoteToFrequency("Bb4", out var bb) && Math.Abs(bb - 466.16) < 0.05
                && !MusicSequencer.TryNoteToFrequency("H4", out _));

            // Tempo has to reach the length of the audio, or the score is decorative.
            var atCrotchet = Music("{\"bpm\":120,\"steps_per_beat\":4,\"channels\":[{\"instrument\":\"lead\",\"notes\":\"C4 D4 E4 F4\"}]}");
            var atDouble = Music("{\"bpm\":240,\"steps_per_beat\":4,\"channels\":[{\"instrument\":\"lead\",\"notes\":\"C4 D4 E4 F4\"}]}");
            Check("twice the tempo is about half the audio", atDouble.Length < atCrotchet.Length,
                $"{atCrotchet.Length} vs {atDouble.Length} samples");

            var oneBar = Music("{\"bpm\":120,\"channels\":[{\"instrument\":\"lead\",\"notes\":\"C4 D4 E4 F4\"}]}");
            var twice = Music("{\"bpm\":120,\"repeat\":2,\"channels\":[{\"instrument\":\"lead\",\"notes\":\"C4 D4 E4 F4\"}]}");
            // Measured against the musical part only: both carry the same half-second tail for
            // the last note's decay, and at this tempo that tail is longer than the bar itself,
            // so a ratio over the whole file says almost nothing.
            const int tailSamples = 44100 / 2;
            Check("repeat plays the score exactly twice",
                twice.Length - tailSamples == 2 * (oneBar.Length - tailSamples),
                $"{oneBar.Length - tailSamples} vs {twice.Length - tailSamples} samples of music");

            // A hold must sound as one long note, not silence: the naive reading of "-" is to
            // play nothing, which turns a melody into a stutter.
            var held = Music("{\"bpm\":60,\"channels\":[{\"instrument\":\"pad\",\"notes\":\"C4 - - -\"}]}");
            double lateEnergy = Rms(held, 0.5, 0.8);
            Check("a held note keeps sounding through the steps it spans", lateEnergy > 500,
                $"rms {lateEnergy:0}");

            var quiet = Music("{\"bpm\":120,\"volume\":0.2,\"channels\":[{\"instrument\":\"lead\",\"notes\":\"C4 E4 G4 C5\"}]}");
            var loud = Music("{\"bpm\":120,\"volume\":0.9,\"channels\":[{\"instrument\":\"lead\",\"notes\":\"C4 E4 G4 C5\"}]}");
            Check("master volume scales the mix", Rms(loud, 0, 1) > Rms(quiet, 0, 1) * 2,
                $"rms {Rms(quiet, 0, 1):0} vs {Rms(loud, 0, 1):0}");

            // Four channels summed overshoot almost always; a clipped chiptune is exactly the
            // harshness this work set out to remove.
            var full = Music("{\"bpm\":120,\"channels\":[" +
                "{\"instrument\":\"lead\",\"notes\":\"C5 E5 G5 C6\"}," +
                "{\"instrument\":\"bass\",\"notes\":\"C3*4\"}," +
                "{\"instrument\":\"pad\",\"notes\":\"E4*4\"}," +
                "{\"instrument\":\"drums\",\"notes\":\"k s k s\"}]}");
            int clipped = 0;
            foreach (var s in full) if (s >= short.MaxValue - 1 || s <= short.MinValue + 1) clipped++;
            Check("a four-channel mix is normalised, not clipped", clipped < full.Length / 200,
                $"{clipped} clipped of {full.Length}");

            var drums = Music("{\"bpm\":120,\"channels\":[{\"instrument\":\"drums\",\"notes\":\"k . s . h . o .\"}]}");
            Check("the drum alphabet makes sound", Rms(drums, 0, 1) > 200, $"rms {Rms(drums, 0, 1):0}");

            var kick = Music("{\"bpm\":120,\"channels\":[{\"instrument\":\"drums\",\"notes\":\"k k k k\"}]}");
            var hats = Music("{\"bpm\":120,\"channels\":[{\"instrument\":\"drums\",\"notes\":\"h h h h\"}]}");
            Check("a kick is low and a hat is bright", Zcr(hats) > Zcr(kick) * 3,
                $"zcr {Zcr(kick):0.0000} kick vs {Zcr(hats):0.0000} hat");

            // ---- the SoundFont engine ------------------------------------------------
            // The font is 151 MB and not in the repository, so CI renders chiptune only. What
            // is worth pinning here is the behaviour when it is absent: a score must fail with
            // an instruction, not a stack trace, and must never silently come out as chiptune
            // when real instruments were asked for — that would be a placeholder that changes
            // timbre depending on which machine rendered it.
            var previousFont = Environment.GetEnvironmentVariable(SoundFontLibrary.PathVariable);
            var previousUrl = Environment.GetEnvironmentVariable(SoundFontLibrary.UrlVariable);
            try
            {
                Environment.SetEnvironmentVariable(SoundFontLibrary.PathVariable, "/definitely/not/here.sf2");
                string message = "";
                try { Music("{\"engine\":\"soundfont\",\"channels\":[{\"instrument\":\"piano\",\"notes\":\"C4\"}]}"); }
                catch (Exception ex) { message = ex.Message; }

                Check("a missing SoundFont says which switch to flip, and names the alternative",
                    message.Contains(SoundFontLibrary.PathVariable) && message.Contains("chiptune"), message);

                // The other half of the same promise: an unreachable download is refused rather
                // than quietly substituted.
                Environment.SetEnvironmentVariable(SoundFontLibrary.PathVariable, null);
                Environment.SetEnvironmentVariable(SoundFontLibrary.UrlVariable,
                    "https://127.0.0.1:9/aker-no-such-host.sf2");
                if (!SoundFontLibrary.IsAvailableLocally())
                {
                    message = "";
                    try { Music("{\"engine\":\"soundfont\",\"channels\":[{\"instrument\":\"piano\",\"notes\":\"C4\"}]}"); }
                    catch (Exception ex) { message = ex.Message; }
                    Check("an unreachable font is an error, never a silent fallback to chiptune",
                        message.Contains("No SoundFont available"), message);
                }
                else
                {
                    Check("an unreachable font is an error, never a silent fallback to chiptune",
                        true, "(skipped: a font is cached on this machine)");
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(SoundFontLibrary.PathVariable, previousFont);
                Environment.SetEnvironmentVariable(SoundFontLibrary.UrlVariable, previousUrl);
            }

            Check("the published SoundFont is pinned by hash, so a mirror cannot swap it",
                SoundFontLibrary.ExpectedSha256.Length == 64
                && SoundFontLibrary.DefaultUrl.EndsWith(SoundFontLibrary.FileName, StringComparison.Ordinal));

            // The notice written beside a downloaded font comes from a resource embedded out of
            // docs/: a renamed file or a dropped csproj line would leave the copy without it, and
            // nothing else would say so.
            using (var notice = typeof(SoundFontLibrary).Assembly.GetManifestResourceStream(SoundFontLibrary.LicenceFileName))
            {
                var text = notice == null ? "" : new System.IO.StreamReader(notice).ReadToEnd();
                Check("the server carries the FluidR3 licence notice it writes beside the font",
                    text.Contains("MIT License") && text.Contains(SoundFontLibrary.ExpectedSha256),
                    notice == null ? "resource missing" : $"{text.Length} chars");
            }

            Check("an old spec still renders the length it asks for",
                Render("{\"wave\":\"saw\",\"freq\":1200,\"freq_sweep\":-3000,\"duration\":0.25}").Length == 11025);

            // ---- the mechanisms under the audio --------------------------------------
            // Contracts, not taste: where notes land, what a filter passes relative to what it
            // stops, what a score is refused for. Nothing here pins how anything sounds.
            static JsonElement J(string json) => JsonSerializer.Deserialize<JsonElement>(json);
            static string Fails(Action act) { try { act(); return ""; } catch (Exception ex) { return ex.Message; } }
            static double Energy(short[] p, long from, long to)
            {
                double sum = 0; long n = 0;
                for (long i = from; i < to && i < p.Length; i++, n++) sum += (double)p[i] * p[i];
                return n > 0 ? Math.Sqrt(sum / n) : 0;
            }

            // A high-pass passes what is far above its cutoff and stops what is far below. It used
            // to integrate instead — boosting the lows until they clipped — and behind a low-pass
            // it was a plain volume cut. Each ratio is against the same spec without the high-pass.
            double HighpassPasses(int hz, string lowpass)
            {
                string spec = $"{{\"wave\":\"sine\",\"freq\":{hz},\"duration\":0.5,\"attack\":0,\"sustain\":1,\"decay\":0{lowpass}";
                return Rms(Render(spec + ",\"highpass\":3000}"), 0.2, 0.9) / Math.Max(1, Rms(Render(spec + "}"), 0.2, 0.9));
            }
            double openLow = HighpassPasses(100, ""), openHigh = HighpassPasses(9000, "");
            double lpLow = HighpassPasses(100, ",\"lowpass\":12000"), lpHigh = HighpassPasses(9000, ",\"lowpass\":12000");
            Check("highpass stops a tone far below its cutoff and passes one far above, with or without a low-pass",
                openLow < openHigh * 0.25 && lpLow < lpHigh * 0.25,
                $"passed below/above: open {openLow:0.00}/{openHigh:0.00}, behind a low-pass {lpLow:0.00}/{lpHigh:0.00}");

            // A loop is exactly its music, steps x repeat x the step grid: a tail inside it put a
            // gap at every loop point.
            int grid = (int)(60.0 / 120 / 4 * 44100);
            var loopWav = MusicSequencer.RenderToWav(J("{\"bpm\":120,\"repeat\":2,\"channels\":[" +
                "{\"instrument\":\"lead\",\"notes\":\"C4 E4 G4 C5 - - . .\"},{\"instrument\":\"drums\",\"notes\":\"k h s h\"}]}"), loop: true);
            int dataBytes = BitConverter.ToInt32(loopWav, 40);
            Check("a looped score is exactly steps x repeat x step long", dataBytes == 8 * 2 * grid * 2,
                $"{dataBytes / 2} samples, expected {8 * 2 * grid}");

            // The tool has to hand 'loop' to the renderer as well as to the importer: given only to
            // the importer, a looping source played the tail too, a gap at every loop point.
            var musicCall = await Call(reg, "create_music", new
            {
                name = "loop-wiring",
                loop = true,
                spec = new
                {
                    bpm = 120, repeat = 2,
                    channels = new object[]
                    {
                        new { instrument = "lead", notes = "C4 E4 G4 C5 - - . ." },
                        new { instrument = "drums", notes = "k h s h" },
                    },
                },
            });
            var imported = fake.Sound.Last;
            int importedBytes = imported == null ? -1 : BitConverter.ToInt32(imported.Wav, 40);
            Check("create_music with loop:true imports a clip exactly as long as its loop",
                !musicCall.IsError && imported != null && imported.Loop && importedBytes == 8 * 2 * grid * 2,
                $"{Text(musicCall)} ({importedBytes / 2} samples, expected {8 * 2 * grid})");
            Check("the WAV header agrees with the data it carries",
                BitConverter.ToInt32(loopWav, 4) == loopWav.Length - 8 && dataBytes == loopWav.Length - 44
                && BitConverter.ToInt32(loopWav, 24) == 44100 && BitConverter.ToInt32(loopWav, 28) == 44100 * 2
                && BitConverter.ToInt16(loopWav, 32) == 2 && BitConverter.ToInt16(loopWav, 34) == 16, $"{loopWav.Length} bytes");

            // repeat plays the whole score again: a short part comes back with the long one, not
            // straight after its own end.
            var offsets = Music("{\"bpm\":120,\"repeat\":2,\"channels\":[" +
                "{\"instrument\":\"lead\",\"notes\":\". . . . . . . . . . . . . . . .\"},{\"instrument\":\"bass\",\"notes\":\"C3*4\"}]}");
            double secondPass = Energy(offsets, 17L * grid, 19L * grid), afterFirst = Energy(offsets, 5L * grid, 7L * grid);
            Check("repeat brings a short part back with the whole score, not after its own end",
                secondPass > 0 && afterFirst < secondPass * 0.1, $"rms steps 5-7 {afterFirst:0} vs 17-19 {secondPass:0}");

            // The SoundFont timeline, without the font. Two parts ending on a shared note put two
            // note-offs on one instant, and the old ordering made List.Sort throw on exactly that.
            var duet = MusicSequencer.Score.Parse(J("{\"engine\":\"soundfont\",\"repeat\":2,\"channels\":[" +
                "{\"instrument\":\"flute\",\"notes\":\"C5 E5 G5 E5 D5 B4 C5*4\"}," +
                "{\"instrument\":\"bass\",\"notes\":\"C3 C3 G2 G2 G2 G2 C3*4\"}]}"), loop: false);
            string timelineError = "";
            List<SoundFontRenderer.NoteEvent>? timeline = null;
            try { timeline = SoundFontRenderer.Timeline(duet); } catch (Exception ex) { timelineError = ex.Message; }
            Check("the SoundFont timeline orders a duet that ends together, note-offs first at one instant",
                timeline != null && timeline.Zip(timeline.Skip(1)).All(p => p.First.Sample < p.Second.Sample
                    || (p.First.Sample == p.Second.Sample && (!p.First.On || p.Second.On))), timelineError);

            var band = MusicSequencer.Score.Parse(J("{\"engine\":\"soundfont\",\"repeat\":2,\"channels\":[" +
                "{\"instrument\":\"flute\",\"notes\":\"C5 E5 G5 E5 D5 B4 C5*4\"},{\"instrument\":\"drums\",\"notes\":\"k s\"}]}"), loop: false);
            var bandHits = SoundFontRenderer.Timeline(band).Where(e => e.On && e.Channel == 9).Select(e => e.Sample).ToList();
            Check("the SoundFont timeline repeats a short part with the whole score",
                bandHits.Contains(band.Steps * band.StepSamples) && !bandHits.Contains(2 * band.StepSamples),
                $"drum hits at {string.Join(", ", bandHits)} (grid {band.StepSamples})");

            // Refused before its buffer exists: a clip over the engine link's 64 MB frame used to
            // drop the connection, and a long enough score asked for gigabytes first.
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            var oversized = Fails(() => MusicSequencer.RenderToWav(J("{\"bpm\":20,\"steps_per_beat\":1,\"sample_rate\":48000," +
                "\"channels\":[{\"instrument\":\"pad\",\"notes\":\"C4*64 C4*64 C4*64 C4*64\"}]}")));
            long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
            Check("a score over the size limit is refused before it is rendered",
                oversized.Contains("too long") && allocated < 8L * 1024 * 1024, $"{allocated / 1024} KB allocated: {oversized}");

            var badTokens = Fails(() => Music("{\"channels\":[{\"instrument\":\"lead\",\"notes\":\"C4 H4 C5x E4\"}]}"));
            Check("a token that is not a note is an error that names it",
                badTokens.Contains("'H4'") && badTokens.Contains("'C5x'") && !badTokens.Contains("'E4'")
                && !MusicSequencer.TryNoteToFrequency("C5,", out _), badTokens);

            var badInstrument = Fails(() => Music("{\"channels\":[{\"instrument\":\"kazoo\",\"notes\":\"C4\"}]}"));
            var badEngine = Fails(() => Music("{\"engine\":\"fm\",\"channels\":[{\"instrument\":\"lead\",\"notes\":\"C4\"}]}"));
            Check("an unknown instrument or engine is an error that lists the valid ones",
                badInstrument.Contains("'kazoo'") && badInstrument.Contains("pluck")
                && badEngine.Contains("'fm'") && badEngine.Contains("soundfont"), $"{badInstrument} | {badEngine}");

            // '-' continues the slot before it: after a rest that is more rest, never the note
            // before the rest reaching over it.
            var restThenHold = Music("{\"bpm\":60,\"steps_per_beat\":1,\"channels\":[{\"instrument\":\"pad\",\"notes\":\"C4 . -\"}]}");
            double noteSlot = Energy(restThenHold, 0, 44100), restSlot = Energy(restThenHold, 52920, 88200);
            Check("a rest followed by a hold stays silent", restSlot < noteSlot * 0.05,
                $"rms note {noteSlot:0} vs rest {restSlot:0}");

            // A drum hit is its own envelope whatever the grid: it used to be stretched to the
            // step's length, the same hat four times longer at one step per beat than at four.
            static int LastAudible(short[] p) { int last = 0; for (int i = 0; i < p.Length; i++) if (Math.Abs((int)p[i]) > 300) last = i; return last; }
            int hatFine = LastAudible(Music("{\"bpm\":120,\"steps_per_beat\":4,\"channels\":[{\"instrument\":\"drums\",\"notes\":\"h\"}]}"));
            int hatCoarse = LastAudible(Music("{\"bpm\":120,\"steps_per_beat\":1,\"channels\":[{\"instrument\":\"drums\",\"notes\":\"h\"}]}"));
            Check("a drum hit lasts as long whatever the step grid", Math.Abs(hatFine - hatCoarse) < 441,
                $"{hatFine} vs {hatCoarse} samples");

            // The fetch, without the network: a file that is not the pinned one is refused and
            // leaves nothing behind, and a server that goes quiet after its headers is given up
            // on rather than waited for — HttpClient's own timeout stops counting at the headers.
            if (!SoundFontLibrary.IsAvailableLocally())
            {
                const string piano = "{\"engine\":\"soundfont\",\"channels\":[{\"instrument\":\"piano\",\"notes\":\"C4\"}]}";
                var urlBefore = Environment.GetEnvironmentVariable(SoundFontLibrary.UrlVariable);
                var idleBefore = SoundFontLibrary.IdleTimeout;
                var bogusFont = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "not-the-pinned-font.sf2");
                var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
                using var hangUp = new CancellationTokenSource();
                try
                {
                    System.IO.File.WriteAllBytes(bogusFont, new byte[5 * 1024 * 1024]);
                    Environment.SetEnvironmentVariable(SoundFontLibrary.UrlVariable, new Uri(bogusFont).AbsoluteUri);
                    var refused = Fails(() => Music(piano));
                    Check("a font that is not the pinned file is refused and leaves no .part",
                        refused.Contains("SHA-256") && !System.IO.File.Exists(SoundFontLibrary.PartPath)
                        && !SoundFontLibrary.IsAvailableLocally(), refused);

                    listener.Start();
                    _ = Task.Run(async () =>
                    {
                        using var client = await listener.AcceptTcpClientAsync();
                        var stream = client.GetStream();
                        await stream.ReadAsync(new byte[4096]);
                        await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                            "HTTP/1.1 200 OK\r\nContent-Length: 10000000\r\n\r\n"));
                        await stream.WriteAsync(new byte[1000]);
                        try { await Task.Delay(TimeSpan.FromSeconds(20), hangUp.Token); } catch (OperationCanceledException) { }
                    });
                    SoundFontLibrary.IdleTimeout = TimeSpan.FromSeconds(1);
                    Environment.SetEnvironmentVariable(SoundFontLibrary.UrlVariable,
                        $"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}/quiet.sf2");
                    var stalled = Fails(() => Music(piano));
                    Check("a download that stalls is abandoned and leaves no .part",
                        stalled.Contains("stalled") && !System.IO.File.Exists(SoundFontLibrary.PartPath), stalled);
                }
                finally
                {
                    hangUp.Cancel();
                    listener.Stop();
                    SoundFontLibrary.IdleTimeout = idleBefore;
                    Environment.SetEnvironmentVariable(SoundFontLibrary.UrlVariable, urlBefore);
                    try { System.IO.File.Delete(bogusFont); } catch { /* temp */ }
                }
            }
            else
            {
                Check("the fetch checks (skipped: a font is cached on this machine)", true);
            }

            // search_assets and inspect on an asset path, through the plugin base's wiring to the handler.
            var materials = await Call(reg, "search_assets", new { query = "", type = "Material" });
            var oneMaterial = await Call(reg, "search_assets", new { query = "re", max_results = 1 });
            Check("search_assets reaches the engine's asset search: by type, by name, capped",
                !materials.IsError && Text(materials).Contains("Assets/Materials/Red.mat") && Text(materials).Contains("Blue.mat") && !Text(materials).Contains("Main.unity")
                && !oneMaterial.IsError && Text(oneMaterial).Contains("Red.mat") && !Text(oneMaterial).Contains("Blue"),
                Text(materials) + " | " + Text(oneMaterial));
            // take_screenshot's focus_object: framed in the Scene view for the capture, then put back; no OS fallback.
            lock (fake.Capture.Events) fake.Capture.Events.Clear();
            var framedShot = await Call(reg, "take_screenshot", new { focus_object = "/Probe" });
            string FramingEvents() { lock (fake.Capture.Events) return string.Join(" | ", fake.Capture.Events); }
            Check("focus_object frames the object, captures the Scene view framed, then puts the view back",
                !framedShot.IsError && FramingEvents() == "frame /Probe | capture scene (framed) | put back",
                FramingEvents() + " " + (framedShot.IsError ? Text(framedShot) : ""));
            var framedGame = await Call(reg, "take_screenshot", new { focus_object = "/Probe", view = "game" });
            var framedMissing = await Call(reg, "take_screenshot", new { focus_object = "/NoSuchObject" });
            var framedEmpty = await Call(reg, "take_screenshot", new { focus_object = "" });
            Check("focus_object refuses the Game view, names a missing object, and is not silently dropped when empty",
                framedGame.IsError && Text(framedGame).Contains("Scene view") && !Text(framedGame).Contains("..")
                && framedMissing.IsError && Text(framedMissing).Contains("Object not found: /NoSuchObject")
                && framedEmpty.IsError && Text(framedEmpty).Contains("focus_object is empty")
                && !Text(framedGame).Contains("take_framed_screenshot"),
                Text(framedGame) + " | " + Text(framedMissing) + " | " + Text(framedEmpty));
            fake.Capture.NoSceneView = true;
            var framedNoView = await Call(reg, "take_screenshot", new { focus_object = "/Probe" });
            fake.Capture.NoSceneView = false;
            Check("a framing the engine could not do is an error, not a picture of the window as it is",
                framedNoView.IsError && Text(framedNoView).Contains("No Scene view is open"), Text(framedNoView));

            // build_player on an engine whose build is a process: run off the main thread, and stopped when the AI
            // client cancels the call (the server sends cancel_request; the plugin cancels the build's token).
            using (var cancelBuild = new CancellationTokenSource())
            {
                var buildCall = reg.CallTool(JsonSerializer.SerializeToElement(new
                {
                    name = "build_player",
                    arguments = new { platform = "Windows", output_path = "Builds/Loopback.exe" }
                }), cancelBuild.Token);
                var started = await Task.WhenAny(fake.Build.Started.Task, Task.Delay(10_000)) == fake.Build.Started.Task;
                cancelBuild.Cancel();
                try { await buildCall; } catch (OperationCanceledException) { }
                for (int i = 0; i < 100 && !fake.Build.Cancelled; i++) await Task.Delay(50);
                Check("build_player runs off the editor's main thread, and cancelling the call stops the build in the plugin",
                    started && !fake.Build.StartedOnMainThread && fake.Build.Cancelled,
                    $"started={started} onMainThread={fake.Build.StartedOnMainThread} cancelled={fake.Build.Cancelled}");
            }

            var capped = await Call(reg, "search_assets", new { type = "Material", max_results = 1 });
            Check("a capped search says there are more", Text(capped).Contains("\"truncated\":true") && !Text(oneMaterial).Contains("\"truncated\":true"),
                Text(capped));
            var viewInspect = await Call(reg, "inspect", new { target = "Assets/Materials/Blue.mat" });
            Check("an asset the engine hands over as a view is inspected by its entries (a material's shader properties)",
                !viewInspect.IsError && Text(viewInspect).Contains("_Glossiness") && Text(viewInspect).Contains("Standard"), Text(viewInspect));
            var assetInspect = await Call(reg, "inspect", new { target = "Assets/Materials/Red.mat" });
            Check("inspect takes an asset path and describes the asset", !assetInspect.IsError && Text(assetInspect).Contains("Roughness")
                && Text(assetInspect).Contains("Assets/Materials/Red.mat"), Text(assetInspect));

            // set_properties end to end: the loopback scene has no such objects, so nothing applies, which is an error.
            var batchMiss = await Call(reg, "set_properties", new { edits = new[] { new { object_path = "/Ghost", property_path = "x", value = 1 } } });
            Check("set_properties reaches the plugin as one request; a batch where nothing applied is an error with each edit's reason",
                batchMiss.IsError && Text(batchMiss).Contains("\"succeeded\":0") && Text(batchMiss).Contains("Object not found: /Ghost"), Text(batchMiss));
            var batchBig = await Call(reg, "set_properties", new { edits = Enumerable.Range(0, 65).Select(i => new { object_path = "/Ghost", property_path = "x", value = i }).ToArray() });
            Check("set_properties refuses more than 64 edits before sending anything", batchBig.IsError && Text(batchBig).Contains("at most 64"), Text(batchBig));
            // An older plugin: the exact answer it gives for a method it has never heard of, read off the wire.
            var unknown = await engine.ForwardToolCall("aker_no_such_method", null, cts.Token);
            Check("a plugin's answer to a method it does not know is recognised, anchored",
                ToolRegistry.IsUnknownMethod(unknown, "aker_no_such_method") && !ToolRegistry.IsUnknownMethod(unknown, "aker_no_such")
                && !ToolRegistry.IsUnknownMethod(ToolResult.Error("NullReferenceException: at Unknown method: aker_no_such_method"), "aker_no_such_method"),
                Text(unknown));
            var oneByOneEdits = JsonSerializer.Deserialize<JsonElement>("[{\"object_path\":\"/A\",\"property_path\":\"x\",\"value\":1},{\"object_path\":\"/B\",\"property_path\":\"x\",\"value\":2}]");
            var sentOneByOne = new List<string>();
            var fallback = await ToolRegistry.SetPropertiesOneByOne(oneByOneEdits, edit =>
            {
                var path = edit.GetProperty("object_path").GetString()!;
                sentOneByOne.Add(path);
                return Task.FromResult(path == "/B" ? ToolResult.Error("Object not found: /B") : ToolResult.Text("ok"));
            });
            Check("with an older plugin set_properties sends each edit as a set_property and reports each, saying they are separate undo steps",
                !fallback.IsError && sentOneByOne.SequenceEqual(new[] { "/A", "/B" }) && Text(fallback).Contains("\"succeeded\":1")
                && Text(fallback).Contains("Object not found: /B") && Text(fallback).Contains("each its own undo step"), Text(fallback));

            // An editor held by a modal dialog: the first edit times out, and the rest are not sent at 30 s each.
            var fourEdits = JsonSerializer.Deserialize<JsonElement>("[" + string.Join(",", new[] { "A", "B", "C", "D" }
                .Select(n => "{\"object_path\":\"/" + n + "\",\"property_path\":\"x\",\"value\":1}")) + "]");
            var tried = new List<string>();
            var heldBatch = await ToolRegistry.SetPropertiesOneByOne(fourEdits, edit =>
            {
                var path = edit.GetProperty("object_path").GetString()!;
                tried.Add(path);
                return Task.FromResult(path == "/B"
                    ? ToolResult.Error("Tool 'set_property' timed out after 30 s (engine still connected).")
                    : ToolResult.Text("ok"));
            });
            Check("the one-by-one path stops at an edit that timed out and reports the rest as not sent",
                tried.SequenceEqual(new[] { "/A", "/B" }) && Text(heldBatch).Contains("\"succeeded\":1") && Text(heldBatch).Contains("not sent"),
                string.Join(",", tried) + " | " + Text(heldBatch));

            var shortened = new AkerMcp.Shared.Protocol.BatchErrors();
            var longError = "Cannot resolve 'masss' on Rigidbody. Available members: " + new string('m', 2000);
            var firstReport = shortened.Report(longError, 0);
            var repeat = shortened.Report(longError, 3);
            Check("a batch's errors stay short: a long one is cut, a repeat points at the first",
                firstReport.Length < 600 && firstReport.EndsWith("(cut)") && repeat == "same error as results[0]", repeat);

            Check("an engine with no IAgentConsent is recognised, however it says so",
                ConsentGate.IsNoPolicyAnswer("NOT_SUPPORTED: whatever")
                && ConsentGate.IsNoPolicyAnswer("Engine does not implement IAgentConsent; ...")
                && ConsentGate.IsNoPolicyAnswer("InvalidOperationException: Unknown method: get_consent"));
            Check("a transient failure is not mistaken for an absent policy",
                !ConsentGate.IsNoPolicyAnswer("[ENGINE_DISCONNECTED] the pipe dropped")
                && !ConsentGate.IsNoPolicyAnswer("TimeoutException: the engine did not answer")
                && !ConsentGate.IsNoPolicyAnswer("NullReferenceException in the adapter"));
            // An adapter's GetConsent that throws names itself in the stack frame the plugin
            // appends; that frame must not read as "no policy", or one exception switches the
            // engine's revocations off for the whole connection.
            Check("an adapter whose GetConsent threw still has a policy",
                !ConsentGate.IsNoPolicyAnswer(
                    "NullReferenceException: Object reference not set to an instance of an object. " +
                    "(at MyEditor.Bridge.AkerMcp.Shared.Abstraction.IAgentConsent.GetConsent () [0x00012])")
                && !ConsentGate.IsNoPolicyAnswer(
                    "InvalidOperationException: not ready (at MyEditor.UiAgentConsent.GetConsent ())"));

            var sam = await Call(reg, "sample_state", new { probes = new { x = "1+1" } });
            Check("sample_state ok", !sam.IsError, Text(sam));

            var asr = await Call(reg, "assert_state", new { assertions = new[] { new { expression = "x", op = ">", value = 0 } } });
            Check("assert_state passed:true", Text(asr).Contains("\"passed\":true"), Text(asr));

            // The probes of one call are read in one execute: one compile, and every value from the same frame. A probe
            // ending in `;` is the expression it obviously is.
            int before = fake.Executor.Scripts.Count;
            var two = await Call(reg, "sample_state", new { probes = new { x = "Find(\"Bird\").x", y = "Find(\"Bird\").y;" } });
            var sent = fake.Executor.Scripts.Skip(before).ToList();
            Check("two probes are read in one execute", sent.Count == 1 && sent[0].Contains(".x") && sent[0].Contains(".y"),
                $"{sent.Count} scripts: {string.Join(" | ", sent)}");
            Check("a probe's trailing ';' is dropped", sent.Count == 1 && !sent[0].Contains(".y;"), sent.FirstOrDefault());
            Check("each probe of a batch gets its own value", Text(two).Contains("\"name\":\"x\",\"value\":\"1\"") && Text(two).Contains("\"name\":\"y\",\"value\":\"1\""), Text(two));

            // An operator that does not exist is an error now, not a false that polls until the timeout.
            var swOp = System.Diagnostics.Stopwatch.StartNew();
            var badOp = await Call(reg, "assert_state", new { assertions = new[] { new { expression = "x", op = "eq", value = 1 } }, timeout_ms = 3000 });
            Check("an unknown assertion op is reported and not polled", Text(badOp).Contains("unknown op") && Text(badOp).Contains("eq") && swOp.ElapsedMilliseconds < 2000,
                $"{swOp.ElapsedMilliseconds} ms: {Text(badOp)}");
            var loose = await Call(reg, "assert_state", new { assertions = new object[] { new { expression = "x", op = "approx", value = 1.05, tolerance = 0.1 } } });
            Check("approx honours a tolerance", Text(loose).Contains("\"passed\":true"), Text(loose));
            var tight = await Call(reg, "assert_state", new { assertions = new object[] { new { expression = "x", op = "approx", value = 1.05 } } });
            Check("approx without a tolerance keeps 1e-3", Text(tight).Contains("\"passed\":false"), Text(tight));
            // A value formatted with a decimal comma is not read as a thousands separator: "0,5" is not 5.
            fake.Executor.Value = "0,5";
            var comma = await Call(reg, "assert_state", new { assertions = new object[] { new { expression = "x", op = ">", value = 4 } } });
            Check("\"0,5\" is not read as 5", Text(comma).Contains("\"passed\":false"), Text(comma));
            fake.Executor.Value = "1";

            // A playtest step with two actions, or a key that is no action, is refused before play starts; each used
            // to drop the part it did not recognise.
            var twoInOne = await Call(reg, "playtest", new { steps = new object[] { new { wait_ms = 10, sample = new { y = "y" } } } });
            Check("a playtest step with two actions is refused", twoInOne.IsError && Text(twoInOne).Contains("2 actions"), Text(twoInOne));
            var typoStep = await Call(reg, "playtest", new { steps = new object[] { new { wait = 500 } } });
            Check("a playtest step with an unknown key is refused", typoStep.IsError && Text(typoStep).Contains("unknown key") && Text(typoStep).Contains("wait"), Text(typoStep));
            var manyCaptures = await Call(reg, "playtest", new { steps = Enumerable.Repeat<object>(new { capture = true }, 9).ToArray() });
            Check("a playtest with more captures than the cap is refused", manyCaptures.IsError && Text(manyCaptures).Contains("capture steps"), Text(manyCaptures));

            // ui_action with both a single action and a sequence used to run the sequence and drop the action.
            var both = await Call(reg, "ui_action", new { action = "left_click", x = 1, y = 1, steps = new object[] { new { action = "wait" } } });
            Check("ui_action refuses 'action' and 'steps' together", both.IsError && Text(both).Contains("not both"), Text(both));

            // A sequence that captured nothing is an error: a first frame that failed left its message in the content,
            // which then counted as a result.
            var noFrames = await Call(reg, "capture_sequence", new { count = 2, interval_ms = 10, window_title = "no-such-window-" + Guid.NewGuid().ToString("N") });
            Check("capture_sequence with no frame captured is an error", noFrames.IsError && CountImages(noFrames) == 0, Text(noFrames));

            // A primitive for an engine that has none is an error, not Unity C# written into whatever answered.
            var prim = await Call(reg, "add_primitive", new { id = "platformer_controller_2d", path = "" });
            Check("add_primitive on an engine without primitives refuses instead of assuming Unity",
                prim.IsError && Text(prim).Contains("has no primitives"), Text(prim));

            var pt = await Call(reg, "playtest", new
            {
                steps = new object[]
                {
                    new { input = new { events = new[] { new { type = "key", key = "Space" } } } },
                    new { wait_ms = 10 },
                    new { capture = true },
                    new { assert = new[] { new { expression = "y", op = ">=", value = 0 } } },
                },
                criteria = new[] { new { expression = "z", op = "truthy" } },
            });
            Check("playtest PASSED", Text(pt).Contains("PASSED"), Text(pt));
            Check("playtest returned a frame", CountImages(pt) >= 1);

            var ep = await Call(reg, "exit_play", new { });
            Check("exit_play ok", !ep.IsError, Text(ep));

            // A probe that is not a string is that probe's error, not an exception that ends the
            // playtest with the game still running.
            var ptBad = await Call(reg, "playtest", new { steps = new object[] { new { sample = new { y = 5 } } } });
            Check("a playtest sample that is not an expression fails that probe, not the run",
                Text(ptBad).Contains("playtest") && Text(ptBad).Contains("given as a string"), Text(ptBad));

            // Abandoned halfway, a playtest still leaves play: the next call must not find the game
            // running (and, at OS level, a key held) because the caller stopped waiting.
            using (var abandon = new CancellationTokenSource(TimeSpan.FromMilliseconds(400)))
            {
                try
                {
                    await reg.CallTool(JsonSerializer.SerializeToElement(new
                    {
                        name = "playtest",
                        arguments = new { steps = new object[] { new { wait_ms = 5000 } } },
                    }), abandon.Token);
                }
                catch (OperationCanceledException) { }
            }
            var afterAbandon = await Call(reg, "get_play_state", new { });
            Check("a cancelled playtest still exits play",
                Text(afterAbandon).Contains("\"isPlaying\":false"), Text(afterAbandon));

            // A play mode that never starts is an error, and a playtest stops on it. Both used to say "completed": the
            // playtest then ran its assertions against the edit-mode scene and could answer PASS.
            fake.Play.WontStart = true;
            reg.PlaySettleTimeout = TimeSpan.FromSeconds(1);
            var noStart = await Call(reg, "enter_play", new { });
            Check("enter_play that never reaches play mode is an error", noStart.IsError && Text(noStart).Contains("isPlaying=false"), Text(noStart));
            var ptNoStart = await Call(reg, "playtest", new { criteria = new[] { new { expression = "z", op = "truthy" } } });
            Check("a playtest whose game never starts fails instead of passing", ptNoStart.IsError && !Text(ptNoStart).Contains("PASS"), Text(ptNoStart));
            fake.Play.WontStart = false;
            fake.Play.Unsupported = true;
            var noPlayMode = await Call(reg, "enter_play", new { });
            Check("enter_play on an engine without a play mode is an error that says so",
                noPlayMode.IsError && Text(noPlayMode).Contains("cannot enter play mode"), Text(noPlayMode));
            fake.Play.Unsupported = false;
            reg.PlaySettleTimeout = TimeSpan.FromSeconds(8);

            // Reconnect: simulate a plugin restart (Unity domain reload) — the retry loop reconnects.
            var pipeWhileRunning = fake.CurrentPipeName;
            fake.Stop();
            await Task.Delay(500);
            Check("disconnected after plugin stop", !engine.IsConnected);
            // A window that keeps its plugin across a Stop (Game Studio's) reads the pipe name for its status: null once
            // stopped. It stayed set, and the window said "Running" with nothing listening.
            Check("the plugin's pipe name while it runs, none once stopped",
                pipeWhileRunning != null && fake.CurrentPipeName == null, $"{pipeWhileRunning} -> {fake.CurrentPipeName}");
            fake.Start();
            var reconnected = await engine.WaitForConnection(10_000, cts.Token);
            Check("reconnected after plugin restart", reconnected);
            var after = await Call(reg, "get_play_state", new { });
            Check("tool works after reconnect", !after.IsError, Text(after));

            // ---- Two engines running: WHO answers must be a choice, and it must hold ----
            // The bug this covers: with two editors up, discovery took whichever lock file sorted
            // first, and every reconnect (a Unity domain reload is one) ran discovery AGAIN. The
            // target changed mid-session with no error anywhere — the tools kept working, against
            // the wrong application.
            var other = new FakeEnginePlugin("Zebra");
            other.Start();
            await Task.Delay(400);

            var listed = Text(await Call(reg, "engine_status", new { }));
            Check("engine_status lists both engines",
                listed.Contains("Loopback") && listed.Contains("Zebra"), listed);
            Check("engine_status reports serverVersion, protocolVersion and supportedEngines (including Blender)",
                listed.Contains($"\"serverVersion\":\"{ServerVersion.Product}\"")
                && listed.Contains($"\"protocolVersion\":\"{IpcConstants.ProtocolVersion}\"")
                && listed.Contains("\"Blender\""), listed);

            // A second editor opening does not take the session over: a call without `engine` stays on the one the session
            // connected to first. Passing `engine` reaches either one without touching the session pin.
            var staysOnFirst = await Call(reg, "get_console_logs", new { count = 1 });
            var whoAnswers = Text(await Call(reg, "engine_status", new { }));
            Check("a second engine opening does not take the session over: a call without 'engine' stays on the first",
                !staysOnFirst.IsError && ConnectedName(whoAnswers) == "Loopback", Text(staysOnFirst) + " | " + whoAnswers);

            // A session connected to nothing yet, with two engines running, has nothing to stay on (a server started with
            // two editors already open): it does not pick one, and a call without `engine` fails and lists them.
            using (var fresh = new EngineConnection())
            {
                var freshConnected = await fresh.TryDiscoverAndConnect(cts.Token);
                var ambiguous = await Call(new ToolRegistry(fresh), "query", new { name_pattern = "*" });
                Check("with two engines running and nothing connected yet, none is picked and omitting 'engine' fails",
                    !freshConnected && ambiguous.IsError && Text(ambiguous).Contains("Multiple engines are running"),
                    $"connected={freshConnected} | {Text(ambiguous)}");
            }
            var toZebra = await Call(reg, "get_console_logs", new { engine = "ZebraGame", count = 5 });
            var toLoopback = await Call(reg, "get_console_logs", new { engine = "LoopbackGame", count = 5 });
            var afterPerCall = Text(await Call(reg, "engine_status", new { }));
            Check("per-call 'engine' routes to each instance independently without mutating the session pin",
                !toZebra.IsError && !toLoopback.IsError && afterPerCall.Contains("\"pinned\":null"),
                $"{Text(toZebra)} | {Text(toLoopback)} | {afterPerCall}");
            var unknownTarget = await Call(reg, "query", new { engine = "blender" });
            Check("unknown per-call 'engine' reports server version and launch hint",
                unknownTarget.IsError && Text(unknownTarget).Contains("aker-mcp blender"), Text(unknownTarget));

            // The gate a call waits on follows the engine, not how the call names it: the engine's name, its pipe, and no
            // name while it is the session's engine share one, so two agents never drive one engine at once; another
            // engine has its own. engine_status's `engine` is a pin, not a target: it waits with the session.
            JsonElement GateCall(string tool, object args) => JsonSerializer.SerializeToElement(new { name = tool, arguments = args });
            var loopPipe = EngineConnection.DiscoverEngines().Find(e => e.Is("LoopbackGame"))?.Pipe;
            var gByName = reg.GateKey(GateCall("query", new { engine = "LoopbackGame" }));
            var gByPipe = reg.GateKey(GateCall("query", new { engine = loopPipe }));
            var gSession = reg.GateKey(GateCall("query", new { }));
            var gPin = reg.GateKey(GateCall("engine_status", new { engine = "ZebraGame" }));
            var gZebra = reg.GateKey(GateCall("query", new { engine = "ZebraGame" }));
            Check("one engine, one gate however a call names it (name, pipe, the session's); another engine has its own",
                loopPipe != null && gByName.StartsWith("pipe:") && gByName == gByPipe && gByName == gSession
                && gPin == gSession && gZebra.StartsWith("pipe:") && gZebra != gByName,
                $"name={gByName} pipe={gByPipe} session={gSession} pin={gPin} zebra={gZebra}");

            // Embedded Blender plug extraction: `aker-mcp blender` works from any binary without a git checkout.
            var stageTmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "aker-blender-stage-" + Guid.NewGuid().ToString("N"));
            try
            {
                var boot = AkerMcp.Server.Remote.BlenderLauncher.StageEmbeddedPlug(stageTmp);
                var pkg = System.IO.Path.GetDirectoryName(boot)!;
                Check("embedded Blender plug stages bootstrap, plug, exporters, recorder and core",
                    System.IO.File.Exists(boot)
                    && System.IO.File.Exists(System.IO.Path.Combine(pkg, "plug.py"))
                    && System.IO.File.Exists(System.IO.Path.Combine(pkg, "exporters.py"))
                    && System.IO.File.Exists(System.IO.Path.Combine(pkg, "recorder.py"))
                    && System.IO.File.Exists(System.IO.Path.Combine(pkg, "core", "rpc.py")),
                    pkg);
            }
            finally
            {
                try { System.IO.Directory.Delete(stageTmp, true); } catch { }
            }

            // take_screenshot save_path: writes lossless PNG (full resolution) on disk alongside the inline JPEG preview.
            var pngTmp = System.IO.Path.Combine(iso, "shots", "full-capture.png");
            var savedShot = await Call(reg, "take_screenshot", new { engine = "LoopbackGame", save_path = pngTmp });
            var pngBytes = System.IO.File.Exists(pngTmp) ? System.IO.File.ReadAllBytes(pngTmp) : Array.Empty<byte>();
            Check("take_screenshot save_path saves a lossless PNG file alongside the inline JPEG preview",
                !savedShot.IsError
                && Text(savedShot).Contains("Saved full-resolution PNG")
                && savedShot.Content.Any(c => c.Type == "image" && c.MimeType == "image/jpeg")
                && pngBytes.Length >= 24 && pngBytes[0] == 0x89 && pngBytes[1] == 0x50 && pngBytes[2] == 0x4E && pngBytes[3] == 0x47,
                $"{Text(savedShot)} | len={pngBytes.Length}");

            // A read-only tool writes only a PNG of its own: a relative path, another extension and a file that is not a
            // PNG are refused before anything is captured, and that file is left byte for byte.
            var notPng = System.IO.Path.Combine(iso, "shots", "notes.png");
            System.IO.File.WriteAllText(notPng, "my notes, not an image");
            var relShot = await Call(reg, "take_screenshot", new { engine = "LoopbackGame", save_path = "shots/rel.png" });
            var txtShot = await Call(reg, "take_screenshot", new { engine = "LoopbackGame", save_path = System.IO.Path.Combine(iso, "shots", "x.txt") });
            var clobber = await Call(reg, "take_screenshot", new { engine = "LoopbackGame", save_path = notPng });
            Check("take_screenshot save_path refuses a relative path, a file that is not .png, and overwriting a file that is not a PNG",
                relShot.IsError && Text(relShot).Contains("absolute path")
                && txtShot.IsError && !System.IO.File.Exists(System.IO.Path.Combine(iso, "shots", "x.txt"))
                && clobber.IsError && System.IO.File.ReadAllText(notPng) == "my notes, not an image",
                $"{Text(relShot)} | {Text(txtShot)} | {Text(clobber)}");

            // The pin drops the live connection and reconnects once; when that attempt races the background retry loop the
            // answer is "the connection is still being made. Call engine_status again in a moment" — documented, and the
            // check used to fail on it about one run in four. It now does what the answer asks: waits, then reads again.
            var pinned = Text(await Call(reg, "engine_status", new { engine = "zebra" }));
            await engine.WaitForConnection(10_000, cts.Token);
            var switched = Text(await Call(reg, "engine_status", new { }));
            Check("pinning switches the live target", ConnectedName(switched) == "Zebra", pinned + " -> " + switched);

            other.Stop();
            await Task.Delay(400);
            other.Start();
            await engine.WaitForConnection(10_000, cts.Token);
            var reloaded = Text(await Call(reg, "engine_status", new { }));
            Check("pinned engine survives a reload", ConnectedName(reloaded) == "Zebra", reloaded);

            // Pinned to something that is not running: staying disconnected is the POINT. Falling
            // back to the other engine is exactly what made the failure invisible.
            await Call(reg, "engine_status", new { engine = "nosuchengine" });
            await Task.Delay(1500);   // the retry loop gets its chance to (not) connect
            Check("pinned-but-absent stays disconnected instead of falling back", !engine.IsConnected);

            // Pinning while disconnected connects in the same call: the answer used to be "call again in a moment"
            // while the retry loop waited out its back-off, up to ten seconds.
            var direct = Text(await Call(reg, "engine_status", new { engine = "loopback" }));
            Check("a pin made while disconnected connects in the same call", ConnectedName(direct) == "Loopback", direct);

            // Two editors of the same engine differ only by pid and project: a name pin cannot choose between them.
            var byProject = Text(await Call(reg, "engine_status", new { engine = "zebragame" }));
            Check("a pin by project name picks that editor", ConnectedName(byProject) == "Zebra", byProject);
            Check("engine_status reports the project of each editor",
                byProject.Contains("\"project\":\"ZebraGame\"") && byProject.Contains("\"project\":\"LoopbackGame\""), byProject);
            var pid = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var byPid = Text(await Call(reg, "engine_status", new { engine = pid }));
            Check("a pin by pid matches the editor running under it", engine.IsConnected && byPid.Contains($"\"pinned\":\"{pid}\""), byPid);

            await Call(reg, "engine_status", new { engine = "" });
            Check("unpinning connects again", await engine.WaitForConnection(10_000, cts.Token));

            // Unpinned, the session stays on its engine through a reload, even with another one listed first and
            // answering while it is down: the reconnect that used to move a session to another editor without a word.
            await Call(reg, "engine_status", new { engine = "zebragame" });
            await engine.WaitForConnection(10_000, cts.Token);
            await Call(reg, "engine_status", new { engine = "" });
            other.Stop();
            await Task.Delay(1000);   // the retry loop runs every 250 ms here: four chances to move to Loopback
            var stayedDown = !engine.IsConnected;
            var duringReload = Text(await Call(reg, "engine_status", new { }));
            other.Start();
            await engine.WaitForConnection(10_000, cts.Token);
            var afterReload = Text(await Call(reg, "engine_status", new { }));
            Check("unpinned, a reload brings the session back to its own engine, not to the one listed first",
                stayedDown && duringReload.Contains("Staying on") && ConnectedName(afterReload) == "Zebra",
                $"down={stayedDown} | {duringReload} -> {afterReload}");

            try { other.Stop(); } catch { }
            Cleanup(fake, cts);
            await RemoteChecks.Run(Check);
            Console.WriteLine($"\n{_pass} passed, {_fail} failed");
            return _fail == 0 ? 0 : 1;
        }

        private static void Cleanup(FakeEnginePlugin fake, CancellationTokenSource cts)
        {
            cts.Cancel();
            try { fake.Stop(); } catch { }
        }

        private static string Text(ToolResult r) => r.Content.Count > 0 ? (r.Content[0].Text ?? "") : "";

        private static ToolRegistry Tap(this ToolRegistry r, System.Action<ToolRegistry> f) { f(r); return r; }

        /// <summary>
        /// The engine named under "connected" — NOT anywhere in the blob. engine_status also lists
        /// every available engine, so a plain Contains("Zebra") would pass even while connected to
        /// the other one: the test would report exactly the bug it exists to catch as fixed.
        /// </summary>
        private static string ConnectedName(string json)
        {
            try
            {
                var el = JsonSerializer.Deserialize<JsonElement>(json);
                if (el.ValueKind == JsonValueKind.Object &&
                    el.TryGetProperty("connected", out var c) && c.ValueKind == JsonValueKind.Object &&
                    c.TryGetProperty("engine", out var name))
                    return name.GetString() ?? "";
            }
            catch { }
            return "";
        }

        private static long ExtractLong(string json, string prop)
        {
            try
            {
                var el = JsonSerializer.Deserialize<JsonElement>(json);
                if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.TryGetInt64(out var n))
                    return n;
            }
            catch { }
            return -1;
        }

        private static int CountImages(ToolResult r)
        {
            int n = 0;
            foreach (var c in r.Content) if (c.Type == "image") n++;
            return n;
        }

        private static string Trim(string s) => s.Length <= 100 ? s.Replace("\n", " ") : s.Substring(0, 100).Replace("\n", " ") + "…";

        // ---- ProcessRunner: the runner Godot's export and Stride's build go through, on a real child process ----
        private static async Task ProcessRunnerChecks()
        {
            var self = Environment.ProcessPath!;
            var prefix = SelfPrefix();
            var dir = System.IO.Path.GetTempPath();

            var echoed = await ProcessRunner.RunAsync(self, prefix.Concat(new[] { "--aker-echo", "a b", @"C:\dir\", "q\"uote" }), dir, TimeSpan.FromSeconds(30));
            Check("ProcessRunner passes arguments as they are: a space, a trailing backslash, a quote",
                echoed.ExitCode == 0 && echoed.StdOut == "a b|C:\\dir\\|q\"uote", $"exit {echoed.ExitCode}: '{echoed.StdOut}' {echoed.StdErr}");

            // The runner starts an intermediate process, which starts the sleeper: a kill that reaches only its own
            // child leaves the sleeper running, and the check sees it.
            async Task<(ProcessRunResult? result, bool cancelled, bool grandchildGone, string why)> Run(TimeSpan timeout, bool cancelOnceUp)
            {
                var pidFile = System.IO.Path.Combine(dir, "aker-sleeper-" + Guid.NewGuid().ToString("N") + ".pid");
                using var cancel = new CancellationTokenSource();
                var run = ProcessRunner.RunAsync(self, prefix.Concat(new[] { "--aker-spawn", "60000", pidFile }), dir, timeout, cancel.Token);
                int pid = 0;
                for (int i = 0; i < 200 && pid == 0; i++)
                {
                    try { pid = int.Parse(System.IO.File.ReadAllText(pidFile)); }
                    catch (Exception) { await Task.Delay(50); }
                }
                if (pid == 0) return (null, false, false, "the sleeper never wrote its pid");
                if (cancelOnceUp) cancel.Cancel();
                ProcessRunResult? result = null;
                bool cancelled = false;
                try { result = await run; }
                catch (OperationCanceledException) { cancelled = true; }
                bool gone = false;
                for (int i = 0; i < 50 && !gone; i++)
                {
                    try { using var p = System.Diagnostics.Process.GetProcessById(pid); gone = p.HasExited; }
                    catch (ArgumentException) { gone = true; }
                    if (!gone) await Task.Delay(100);
                }
                if (!gone) try { using var p = System.Diagnostics.Process.GetProcessById(pid); p.Kill(); } catch { }
                try { System.IO.File.Delete(pidFile); } catch { }
                return (result, cancelled, gone, "");
            }

            var timedOut = await Run(TimeSpan.FromSeconds(8), cancelOnceUp: false);
            Check("ProcessRunner: past its timeout the whole tree is killed (the grandchild too) and reported as timed out",
                timedOut.result is { TimedOut: true } && timedOut.grandchildGone,
                $"timedOut={timedOut.result?.TimedOut} grandchild gone={timedOut.grandchildGone} {timedOut.why}");
            var cancelled = await Run(TimeSpan.FromMinutes(5), cancelOnceUp: true);
            Check("ProcessRunner: cancelling kills the whole tree and throws, as build_player's cancel needs",
                cancelled.cancelled && cancelled.grandchildGone,
                $"cancelled={cancelled.cancelled} grandchild gone={cancelled.grandchildGone} {cancelled.why}");

            // cancel_request reaches only its own connection's request, and one that arrives first is not lost.
            var build = new FakeAsyncBuild();
            var handler = new IpcRequestHandler(new FakeSceneGraph(), new FakeCapabilities(), new FakeDispatcher(), new ClientConfiguration(), buildManager: build);
            IpcRequest Req(int id, string method, object payload) =>
                new IpcRequest { Id = id, Method = method, Payload = System.Text.Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)) };
            var connectionB = new object();
            var connectionC = new object();
            var buildB = handler.HandleRequest(Req(7, "build_player", new { platform = "Windows", output_path = "out" }), CancellationToken.None, connectionB);
            await Task.WhenAny(build.Started.Task, Task.Delay(5000));
            await handler.HandleRequest(Req(1, "cancel_request", new { id = 7 }), CancellationToken.None, connectionC);
            await Task.Delay(200);
            var stillRunning = !buildB.IsCompleted && !build.Cancelled;
            await handler.HandleRequest(Req(2, "cancel_request", new { id = 7 }), CancellationToken.None, connectionB);
            var finishedB = await Task.WhenAny(buildB, Task.Delay(5000)) == buildB;
            Check("cancel_request stops a build of its own connection only: another server's id 7 is not this one's",
                stillRunning && finishedB && build.Cancelled, $"still running after C's cancel={stillRunning}, stopped by B's={finishedB && build.Cancelled}");

            var early = new FakeAsyncBuild();
            var handlerEarly = new IpcRequestHandler(new FakeSceneGraph(), new FakeCapabilities(), new FakeDispatcher(), new ClientConfiguration(), buildManager: early);
            await handlerEarly.HandleRequest(Req(9, "cancel_request", new { id = 3 }), CancellationToken.None, connectionB);
            var lateBuild = handlerEarly.HandleRequest(Req(3, "build_player", new { platform = "Windows", output_path = "out" }), CancellationToken.None, connectionB);
            var stopped = await Task.WhenAny(lateBuild, Task.Delay(5000)) == lateBuild;
            Check("a cancel that arrives before its build registers still stops it",
                stopped && System.Text.Encoding.UTF8.GetString(lateBuild.Result.Payload ?? Array.Empty<byte>()).Contains("cancelled"),
                stopped ? System.Text.Encoding.UTF8.GetString(lateBuild.Result.Payload ?? Array.Empty<byte>()) : "still running");

            // A game in its own process (Godot's) answers a pause, a step and a capture of itself through the editor's main
            // thread: asked from there, they would wait for ever. The async interfaces are called off it; a capture they
            // decline (null) is the editor's, on the main thread as before.
            var asyncPlay = new FakeAsyncPlay();
            var asyncCapture = new FakeAsyncCapture();
            var gameHandler = new IpcRequestHandler(new FakeSceneGraph(), new FakeCapabilities(), new FakeDispatcher(), new ClientConfiguration(),
                screenCapture: asyncCapture, playModeController: asyncPlay);
            var paused = await gameHandler.HandleRequest(Req(20, "set_play_pause", new { paused = true }), CancellationToken.None);
            var stepped = await gameHandler.HandleRequest(Req(21, "play_step", new { frames = 3 }), CancellationToken.None);
            var steppedJson = System.Text.Encoding.UTF8.GetString(stepped.Payload ?? Array.Empty<byte>());
            Check("pause and step of a game in its own process: the async interface, off the main thread, its state returned",
                string.Join(" | ", asyncPlay.Calls) == "pause True async | step 3 async" && paused.Success && steppedJson.Contains("\"frameCount\":3"),
                string.Join(" | ", asyncPlay.Calls) + " -> " + steppedJson);
            var gameShot = await gameHandler.HandleRequest(Req(22, "take_screenshot", new { view = "game" }), CancellationToken.None);
            var sceneShot = await gameHandler.HandleRequest(Req(23, "take_screenshot", new { view = "scene" }), CancellationToken.None);
            Check("a capture the game takes of itself comes off the main thread; one the async path declines is the editor's, on it",
                gameShot.Payload != null && gameShot.Payload.SequenceEqual(FakeAsyncCapture.GamePng)
                && sceneShot.Payload != null && sceneShot.Payload.SequenceEqual(FakeAsyncCapture.ScenePng)
                && string.Join(" | ", asyncCapture.Calls) == "game async | scene async | scene sync",
                string.Join(" | ", asyncCapture.Calls));
        }

        private static async Task<ToolResult> Call(ToolRegistry reg, string name, object argsObj)
        {
            var el = JsonSerializer.SerializeToElement(new { name, arguments = argsObj });
            return await reg.CallTool(el, CancellationToken.None);
        }
    }
}
