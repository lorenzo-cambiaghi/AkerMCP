using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Server.Platform;
using AkerMcp.Shared.Ipc;
using AkerMcp.Shared.Protocol;

namespace AkerMcp.Server
{
    public partial class ToolRegistry : IDisposable
    {
        private readonly Dictionary<string, RegisteredTool> _tools = new Dictionary<string, RegisteredTool>();
        private readonly EngineConnection _primaryEngine;
        private readonly EngineConnectionPool _pool;
        private readonly AsyncLocal<EngineConnection?> _scopedEngine = new AsyncLocal<EngineConnection?>();
        private EngineConnection _engine => _scopedEngine.Value ?? _primaryEngine;

        // Tools that operate on the server/OS directly rather than targeting a specific engine instance.
        private static readonly HashSet<string> NonEngineTools = new HashSet<string>(StringComparer.Ordinal)
        {
            "engine_status", "list_windows", "capture_window", "focus_window", "ui_action",
        };

        /// <summary>The tool profile applied by <see cref="ApplyProfile"/>, or "full" before it runs.</summary>
        public string Profile { get; private set; } = "full";

        /// <summary>Tools the profile hid, in registration order; named in the handshake so the model can ask for them.</summary>
        public IReadOnlyList<string> HiddenTools { get; private set; } = new List<string>();

        /// <summary>Registered tool names, in registration order.</summary>
        public IEnumerable<string> ToolNames => _tools.Keys;
        private readonly JsonSerializerOptions _jsonOptions;

        // Set from a separate-window game's PlayState.WindowTitle on enter_play (cleared on exit),
        // so send_input/capture_sequence auto-route to that window without a manual window_title.
        private volatile string? _gameWindowTitle;

        // The last OS window capture, and what its pixels mean on screen. ui_action converts
        // the coordinates a model read off that image; without it the model would have to
        // undo the 1920-px normalization and add the window origin itself, from numbers no
        // tool ever told it. Written and read from tool-handler threads, so it is swapped
        // whole rather than mutated in place.
        private volatile CaptureAnchor? _lastCapture;

        // Asks the engine whether the agent may act, for the calls that go around the engine
        // rather than through it. Costs one IPC round trip per session against an engine with
        // no policy, and nothing after that.
        private readonly ConsentGate _consent;

        public ToolRegistry(EngineConnection engine)
        {
            _primaryEngine = engine;
            _pool = new EngineConnectionPool(engine);
            _consent = new ConsentGate(engine);
            // A new plugin is a new policy, and a new window: neither the previous engine's
            // consent nor its screenshot nor its game window describes this one.
            engine.OnConnected += () => { _consent.Reset(); _lastCapture = null; _gameWindowTitle = null; };
            _jsonOptions = new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                PropertyNameCaseInsensitive = true
            };
            RegisterBuiltinTools();
        }

        public void Dispose() => _pool.Dispose();

        /// <summary>
        /// The gate a tools/call waits on (McpServer): the engine it will reach, by pipe. A label, a pid, a pipe, and no
        /// name while that engine is the session's all give the same key, so calls to one engine stay one at a time
        /// however they name it. A tool that targets no engine waits with the session's engine.
        /// </summary>
        public string GateKey(JsonElement callParams)
        {
            string? target = null;
            if (callParams.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String
                && n.GetString() is { } name && _tools.TryGetValue(name, out var tool) && tool.UsesEngine
                && callParams.TryGetProperty("arguments", out var a))
                target = ReadString(a, "engine");
            return GateKeyFor(target);
        }

        /// <summary>The gate key of a call naming <paramref name="target"/>, or the session's engine when null.</summary>
        public string GateKeyFor(string? target)
        {
            if (!string.IsNullOrWhiteSpace(target))
            {
                var matching = EngineConnection.DiscoverEngines().FindAll(e => e.Is(target));
                // None or several: the call fails when it is resolved, and waits on a gate of its own until then.
                return matching.Count == 1
                    ? "pipe:" + matching[0].Pipe.ToLowerInvariant()
                    : "target:" + target!.Trim().ToLowerInvariant();
            }
            // While the session's engine reloads, its calls still wait with those that name it.
            return (_primaryEngine.ConnectedEngine ?? _primaryEngine.LiveSessionEngine) is { } session
                ? "pipe:" + session.Pipe.ToLowerInvariant()
                : "session";
        }

        /// <summary>
        /// Keep only the tools a profile wants (see <see cref="ToolProfiles"/>). Registration
        /// stays complete and capability-driven; the profile is applied afterwards, so the
        /// loopback test keeps seeing the full surface. Returns (kept, dropped).
        /// </summary>
        public (List<string> kept, List<string> dropped) ApplyProfile(
            string profile, IEnumerable<string>? include = null, IEnumerable<string>? exclude = null)
        {
            // A name that matches no tool is a typo, and it used to change nothing without a word.
            var unknown = (include ?? Array.Empty<string>()).Concat(exclude ?? Array.Empty<string>())
                .Where(n => !_tools.ContainsKey(n)).Distinct().ToList();
            if (unknown.Count > 0)
                StdioTransport.LogError(
                    $"AKER_MCP_TOOLS_INCLUDE/EXCLUDE name no tool: {string.Join(", ", unknown)}. " +
                    "Tool names are as in tools/list, e.g. ui_action.");

            var (kept, dropped) = ToolProfiles.Select(_tools.Keys.ToList(), profile, include, exclude);
            foreach (var name in dropped) _tools.Remove(name);
            Profile = profile;
            HiddenTools = dropped;
            return (kept, dropped);
        }

        public ToolListResult ListTools()
        {
            var tools = new List<ToolDefinition>();
            foreach (var entry in _tools.Values)
                tools.Add(entry.Definition);
            return new ToolListResult { Tools = tools };
        }

        public async Task<ToolResult> CallTool(JsonElement paramsElement, CancellationToken ct)
        {
            var callParams = JsonSerializer.Deserialize<ToolCallParams>(paramsElement.GetRawText(), _jsonOptions);
            if (callParams == null || string.IsNullOrEmpty(callParams.Name))
                return ToolResult.Error("Missing tool name");

            if (!_tools.TryGetValue(callParams.Name, out var tool))
            {
                if (HiddenTools.Contains(callParams.Name))
                    return ToolResult.Error(
                        $"Tool '{callParams.Name}' is not loaded in tool profile '{Profile}'. Start the server " +
                        $"with --profile full, AKER_MCP_PROFILE=full, or AKER_MCP_TOOLS_INCLUDE={callParams.Name}.");
                return ToolResult.Error($"Unknown tool: {callParams.Name}");
            }

            try
            {
                var callArgs = callParams.Arguments;
                var needsEngine = tool.UsesEngine && !(callParams.Name == "add_primitive" && string.IsNullOrWhiteSpace(ReadString(callArgs, "id")));
                if (!needsEngine)
                    return await tool.Handler(callArgs, ct).ConfigureAwait(false);

                var targetEngine = ReadString(callArgs, "engine");
                var (resolved, resolveError) = await _pool.ResolveAsync(targetEngine, ct).ConfigureAwait(false);
                if (resolved == null)
                    return ToolResult.Error(resolveError ?? "No engine available.");

                var cleanedArgs = targetEngine != null ? StripProperty(callArgs, "engine") : callArgs;
                var previous = _scopedEngine.Value;
                _scopedEngine.Value = resolved;
                try
                {
                    return await tool.Handler(cleanedArgs, ct).ConfigureAwait(false);
                }
                finally
                {
                    _scopedEngine.Value = previous;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw; // the client cancelled: there is no one to give an error result to
            }
            catch (Exception ex)
            {
                return ToolResult.Error($"Tool '{callParams.Name}' failed: {ex.Message}");
            }
        }

        private void RegisterBuiltinTools()
        {
            // In registration order, which is the order of tools/list: one file per domain (ToolRegistry.<Domain>.cs).
            RegisterSceneTools();
            RegisterEditorTools();
            RegisterScreenshotTools();
            RegisterAuthoringTools();
            RegisterProjectTools();
            RegisterBuildTools();
            RegisterWindowsTools();
            RegisterPlayTools();
            RegisterPlaytestTools();
        }

        /// <summary>
        /// The answer of a plugin that has never heard of <paramref name="method"/>: anchored at the start, and the name must
        /// end there ("Unknown method: set_property" is not "set_properties").
        /// </summary>
        internal static bool IsUnknownMethod(ToolResult result, string method)
        {
            if (!result.IsError || result.Content.Count == 0) return false;
            var text = result.Content[0].Text ?? "";
            var prefix = $"InvalidOperationException: Unknown method: {method}";
            if (!text.StartsWith(prefix, StringComparison.Ordinal)) return false;
            return text.Length == prefix.Length || !(char.IsLetterOrDigit(text[prefix.Length]) || text[prefix.Length] == '_');
        }

        internal static async Task<ToolResult> SetPropertiesOneByOne(JsonElement edits, Func<JsonElement, Task<ToolResult>> setOne)
        {
            var results = new List<object>();
            int succeeded = 0;
            string? stopped = null;
            var errors = new BatchErrors();
            foreach (var edit in edits.EnumerateArray())
            {
                string? Field(string name) => edit.ValueKind == JsonValueKind.Object && edit.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                if (stopped != null)
                {
                    results.Add(new { object_path = Field("object_path"), property_path = Field("property_path"), ok = false, error = "not sent: " + stopped });
                    continue;
                }
                var one = await setOne(edit);
                var text = one.Content.Count > 0 ? one.Content[0].Text ?? "" : "";
                if (one.IsError)
                {
                    // A timeout or a lost connection would only repeat for every edit left, 30 seconds each: an editor held
                    // by a modal dialog made a 64-edit batch wait half an hour.
                    if (text.StartsWith(EngineConnection.EngineDisconnectedPrefix, StringComparison.Ordinal) || text.Contains(" timed out after "))
                        stopped = "the editor stopped answering at an earlier edit (a timed-out edit may still apply once it does)";
                    results.Add(new { object_path = Field("object_path"), property_path = Field("property_path"), ok = false, error = errors.Report(text, results.Count) });
                }
                else
                {
                    succeeded++;
                    results.Add(new { object_path = Field("object_path"), property_path = Field("property_path"), ok = true });
                }
            }
            var report = JsonSerializer.Serialize(new
            {
                succeeded,
                failed = results.Count - succeeded,
                results,
                note = "The editor's AkerMCP plugin predates set_properties: the edits were applied one by one, each its own undo step. " +
                       "Update the plugin to make them one step on Unity and Stride.",
            });
            return succeeded == 0 ? ToolResult.Error(report) : ToolResult.Text(report);
        }

        /// <summary>
        /// Keeps the anchor pointing at the window after the user has touched it. A move only
        /// shifts the origin and the image still describes what is on screen, so it is followed
        /// silently; a resize re-lays out the contents, and every coordinate read off the old
        /// image now points at something else, so that one is refused rather than guessed at.
        /// </summary>
        private string? FollowWindow(
            IPlatformScreenCapture capture, string title, ref CaptureAnchor? anchor, out string? error)
        {
            error = null;
            if (anchor == null) return null;
            if (!capture.TryGetWindowGeometry(title, out var geometry, out _) || geometry == null) return null;

            if (geometry.Width != anchor.SourceWidth || geometry.Height != anchor.SourceHeight)
            {
                error = $"'{anchor.WindowTitle}' was resized since the last screenshot " +
                        $"({anchor.SourceWidth}x{anchor.SourceHeight} to {geometry.Width}x{geometry.Height}), " +
                        "so its layout no longer matches the image those coordinates came from. " +
                        "Call ui_action with action 'screenshot' and read the new one.";
                return null;
            }

            if (geometry.OriginX == anchor.OriginX && geometry.OriginY == anchor.OriginY) return null;

            anchor = anchor.WithOrigin(geometry.OriginX, geometry.OriginY);
            _lastCapture = anchor;
            return $"Window moved to {geometry.OriginX},{geometry.OriginY}; coordinates followed it.";
        }

        // How long to let the foreground change land before reading geometry and acting, and
        // how long to let the interface react before the follow-up screenshot. A menu that
        // opens on click needs the second one, or the image shows the frame before it opened.
        private const int FocusSettleMs = 120;

        /// <summary>
        /// Where add_primitive writes a variant, relative to the project, or null with the reason. "res://" is taken off a
        /// Godot path (scenes are written that way, and write_script took it for a folder called "res:"); an absolute path is
        /// refused, since the hint has to name it relative to the project; on Stride there is no default, because the game's
        /// code project is named after the game.
        /// </summary>
        internal static string? PrimitivePath(string engineKey, PrimitiveCatalog.Variant variant, string? requested, out string? error)
        {
            error = null;
            var path = string.IsNullOrWhiteSpace(requested) ? variant.DefaultFile : requested!.Trim();
            if (path == null)
            {
                error = $"On {engineKey}, give 'path': a file inside the game's own code project, where it is compiled " +
                        "(on Stride the folder next to the .sln named after the game, e.g. 'MyGame.Game/Scripts/" +
                        $"{PrimitiveCatalog.ClassName(variant.Source)}.cs').";
                return null;
            }
            if (path.StartsWith("res://", StringComparison.OrdinalIgnoreCase)) path = path.Substring("res://".Length);
            if (System.IO.Path.IsPathRooted(path))
            {
                error = $"'{path}' is absolute: give the path relative to the project, e.g. '{variant.DefaultFile ?? "MyGame.Game/Scripts/X.cs"}'.";
                return null;
            }
            return path.Replace('\\', '/');
        }

        internal static string PrimitiveNext(PrimitiveCatalog.Variant variant, string path) => variant.Next.Replace("{path}", path);

        /// <summary>
        /// How long a play transition may take to show in get_play_state before it counts as failed. Settable so the
        /// loopback bench can prove the failure without waiting the real eight seconds.
        /// </summary>
        public TimeSpan PlaySettleTimeout { get; set; } = TimeSpan.FromSeconds(8);

        private async Task<ToolResult> HandlePlayTransition(string method, string label, CancellationToken ct)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            ToolResult result;
            try
            {
                result = await _engine.ForwardToolCall(method, null, ct, timeoutMs: 120_000);
            }
            finally
            {
                // On exit, clear any OS-level keys/buttons left held (an unbalanced pressed:true)
                // so a forgotten key-down can't stay physically stuck at the OS level. Before the
                // engine's answer is looked at, and in a finally: an exit that errors, is
                // cancelled or never reconnects is exactly when nobody else will release them.
                if (method == IpcConstants.Methods.ExitPlay)
                {
                    try { PlatformInput.Current?.ReleaseAll(); } catch { /* best-effort */ }
                }
            }

            bool reloaded = false;
            if (IsDisconnectError(result))
            {
                // Unity domain reload dropped the connection mid-call — the transition happened.
                if (!await _engine.WaitForConnection(120_000, ct).ConfigureAwait(false))
                    return ToolResult.Error(
                        $"Engine disconnected while trying to {label} and did not reconnect within 2 minutes. " +
                        "Check the editor (it may show a blocking dialog), then call get_play_state.");
                reloaded = true;
            }
            else if (result.IsError)
            {
                return result; // a genuine engine error (e.g. protocol mismatch), not a reload
            }

            // Settle: the engine's own enter/exit response can be OPTIMISTIC — Unity's
            // EnterPlaymode/ExitPlaymode are deferred, so the first result may predate the
            // transition. Poll get_play_state until it reflects the intended state (or a short
            // window elapses) and report the CONFIRMED state, not the optimistic snapshot.
            bool wantPlaying = method == IpcConstants.Methods.EnterPlay;
            var first = result.Content.Count > 0 ? result.Content[0].Text : null;
            if (ReadJsonBool(first, "supported", true) == false)
                // Answered as an error, not as "completed": playtest only stops on an error, and on an engine
                // without a play mode (Stride) it went on to run its assertions against the edit-mode scene and
                // could report PASS for a game that never ran.
                return ToolResult.Error(
                    $"This engine cannot {label} from the editor: " +
                    (ReadJsonString(first, "error") ?? ReadJsonString(first, "note") ?? "no play mode."));

            var state = result;
            bool? reached = null;
            // Eight seconds, not four: a play transition that reloads the domain (Unity) spends part of the window
            // reconnecting, and a slow editor reached the deadline while the transition was still under way.
            var deadline = DateTime.UtcNow + PlaySettleTimeout;
            while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                var polled = await _engine.ForwardToolCall(IpcConstants.Methods.GetPlayState, null, ct);
                if (!polled.IsError)
                {
                    state = polled;
                    var txt = polled.Content.Count > 0 ? polled.Content[0].Text : "";
                    var isPlaying = ReadJsonBoolNullable(txt, "isPlaying");
                    reached = isPlaying == wantPlaying;
                    if (reached == true) break;                          // reached the intended state
                    if (ReadJsonBool(txt, "supported", true) == false) break; // engine can't report it
                }
                await Task.Delay(200, ct).ConfigureAwait(false);
            }

            var settled = state.Content.Count > 0 ? state.Content[0].Text : null;
            if (reached == false && ReadJsonBool(settled, "supported", true) != false)
                // Compile errors keep Unity out of play; an engine refusing for its own reason does the same. Saying
                // "completed" here is what let a playtest run in edit mode.
                return ToolResult.Error(
                    $"Could not {label}: the engine still reports isPlaying={(!wantPlaying).ToString().ToLowerInvariant()} " +
                    $"after {(int)sw.Elapsed.TotalSeconds}s. " +
                    (wantPlaying ? "Check get_compile_errors and the console (get_console_logs) for why it did not start. " : "") +
                    $"State: {settled}");

            // Cache a separate-window game's title (Godot) so send_input/capture_sequence
            // auto-route to it without a manual window_title; clear it on exit.
            if (method == IpcConstants.Methods.EnterPlay)
                _gameWindowTitle = ReadJsonString(settled, "windowTitle");
            else if (method == IpcConstants.Methods.ExitPlay)
                _gameWindowTitle = null;

            var prefix = reloaded ? $"Engine reloaded ({sw.Elapsed.TotalSeconds:0.#}s). " : "";
            return ToolResult.Text($"{prefix}{label} completed.\n{settled}");
        }

        private static bool IsDisconnectError(ToolResult result)
        {
            return result.IsError
                && result.Content.Count > 0
                && result.Content[0].Text?.StartsWith(EngineConnection.EngineDisconnectedPrefix) == true;
        }

        // Captures one frame (engine-internal preferred, OS-level fallback) and returns
        // it normalized to JPEG. Used by capture_sequence.
        private async Task<(byte[]? jpeg, string? error)> CaptureFrameJpeg(JsonElement? args, CancellationToken ct)
        {
            var (_, jpeg, error) = await CaptureFrame(args, ct);
            return (jpeg, error);
        }

        // Captures one frame returning BOTH the original full-resolution bytes (for lossless PNG save_path)
        // and the normalized JPEG preview for the model.
        private async Task<(byte[]? raw, byte[]? jpeg, string? error)> CaptureFrame(JsonElement? args, CancellationToken ct)
        {
            // Strategy 1: engine-internal capture (highest quality). With focus_object, under a method of its own: a
            // plugin older than it says "Unknown method" rather than ignoring the argument and returning a view that
            // was never framed.
            var focus = ReadString(args, "focus_object");
            var framed = !string.IsNullOrWhiteSpace(focus);
            if (!framed && args is JsonElement a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("focus_object", out _))
                return (null, null, "focus_object is empty: name the scene path of the object to frame (e.g. '/Player').");
            var method = framed ? IpcConstants.Methods.TakeFramedScreenshot : IpcConstants.Methods.TakeScreenshot;
            var engineResult = await _engine.ForwardBinaryToolCall(method, args, ct, timeoutMs: 65_000);

            byte[]? rawImage = engineResult.Bytes;

            // Only the engine can move its editor camera: an OS-level picture of the window would be the view as it is,
            // not the one asked for, so a framed capture the engine did not make is an error and not a fallback.
            if (rawImage == null && framed)
            {
                var why = engineResult.Error ?? "the engine returned no image";
                if (why.StartsWith($"InvalidOperationException: Unknown method: {method}", StringComparison.Ordinal))
                    why = "the engine's AkerMCP plugin is older than focus_object; update the plugin";
                why = why.Replace(method, "take_screenshot").TrimEnd('.', ' ');
                return (null, null, $"Screenshot with focus_object failed: {why}.");
            }

            if (rawImage == null)
            {
                // Fall back to OS-level capture whenever the engine returned no image —
                // not only when it's NOT_SUPPORTED, but also when the internal capture
                // FAILED or TIMED OUT. (Stride's embedded editor game pauses its loop
                // when Game Studio isn't the foreground window, so the back-buffer
                // readback never runs — exactly the situation during MCP use. OS-level
                // PrintWindow captures background/occluded windows, so it still works.)
                //
                // Unless the engine was not failing but refusing. An adapter that gates the
                // agent's access returns no image on purpose, and it returns it the same way
                // an adapter with no capture at all does; falling back then hands over the
                // very picture the editor declined to take. So the policy is asked first, and
                // only here — the engine's own capture above already answered to it. A plugin that said so
                // outright (CONSENT_DECLINED) is final, with its own reason.
                if (engineResult.ErrorCode == IpcConstants.ErrorCodes.ConsentDeclined)
                    return (null, null, engineResult.Error ?? "Screenshot refused by the editor's consent policy.");
                if (await _consent.Refuse("Screenshot", ct) is { } refusal)
                    return (null, null, refusal);

                var capture = PlatformScreenCapture.Current;
                if (capture == null)
                    return (null, null,
                        engineResult.ErrorCode == IpcConstants.ErrorCodes.NotSupported
                            ? PlatformScreenCapture.UnsupportedPlatformMessage
                            : $"Screenshot failed: {engineResult.Error ?? "unknown error"}");

                StdioTransport.LogInfo(
                    $"Engine capture returned no image ({engineResult.ErrorCode ?? engineResult.Error ?? "null"}); using OS-level fallback.");

                // The game view of a game running in its own window (Godot) is that window, not the editor's: the
                // same routing capture_sequence and send_input already make after enter_play.
                if (!string.IsNullOrWhiteSpace(_gameWindowTitle)
                    && string.Equals(ReadString(args, "view"), "game", StringComparison.OrdinalIgnoreCase))
                {
                    var winRaw = capture.CaptureWindowByTitle(_gameWindowTitle!, out var winErr);
                    if (winRaw == null) return (null, null, winErr ?? "Window capture failed.");
                    try { return (winRaw, ImageProcessor.NormalizeToJpeg(winRaw), null); }
                    catch (Exception ex) { return (null, null, $"Image processing failed: {ex.Message}"); }
                }

                var windowText = await _engine.ForwardResourceRead(
                    IpcConstants.Methods.GetWindowInfo, ct);
                if (string.IsNullOrEmpty(windowText) || windowText.StartsWith("Error:"))
                    return (null, null, "Cannot capture: engine window info unavailable.");

                JsonElement windowInfo;
                try
                {
                    windowInfo = JsonSerializer.Deserialize<JsonElement>(windowText);
                }
                catch (Exception ex)
                {
                    return (null, null, $"Failed to parse window info: {ex.Message}");
                }

                if (!windowInfo.TryGetProperty("pid", out var pidElement))
                    return (null, null, "Window info missing 'pid'.");
                var pid = pidElement.GetInt32();
                if (pid <= 0)
                {
                    // An engine in another process that knows its window by title only (a page does not know its
                    // browser's pid): that window, by the title the engine gave. Without one, nothing is guessed.
                    var named = windowInfo.TryGetProperty("windowTitle", out var wt) ? wt.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(named))
                    {
                        var winRaw = capture.CaptureWindowByTitle(named!, out var winErr);
                        if (winRaw == null) return (null, null, winErr ?? "Window capture failed.");
                        try { return (winRaw, ImageProcessor.NormalizeToJpeg(winRaw), null); }
                        catch (Exception ex) { return (null, null, $"Image processing failed: {ex.Message}"); }
                    }
                    return (null, null, "Cannot capture: the engine reports no window of its own (a remote engine whose plug " +
                                  "does not capture). capture_window takes a window by its title.");
                }

                var titlePrefix = windowInfo.TryGetProperty("windowTitlePrefix", out var p)
                    ? (p.GetString() ?? "")
                    : "";

                rawImage = capture.CaptureMainWindow(pid, titlePrefix, out var captureError);
                if (rawImage == null || rawImage.Length == 0)
                    return (null, null, captureError ?? "OS-level capture failed.");
            }

            // Normalize: resize + JPEG, pure managed on every OS (ImageProcessor).
            try
            {
                return (rawImage, ImageProcessor.NormalizeToJpeg(rawImage), null);
            }
            catch (Exception ex)
            {
                return (null, null, $"Image processing failed: {ex.Message}");
            }
        }

        // Capture an OS window (by title substring) as a normalized JPEG — for capture_sequence's
        // window_title mode (a separate-window game). Mirrors the capture_window tool.
        private static (byte[]? jpeg, string? error) CaptureWindowJpeg(string title)
        {
            var capture = PlatformScreenCapture.Current;
            if (capture == null) return (null, PlatformScreenCapture.UnsupportedPlatformMessage);
            var raw = capture.CaptureWindowByTitle(title, out var err);
            if (raw == null) return (null, err ?? "Window capture failed.");
            try { return (ImageProcessor.NormalizeToJpeg(raw), null); }
            catch (Exception ex) { return (null, $"Image processing failed: {ex.Message}"); }
        }

        // Reads the engine's main-window title (from get_window_info) to focus before OS-level input.
        private async Task<string?> GetEngineWindowTitle(CancellationToken ct)
        {
            var windowText = await _engine.ForwardResourceRead(IpcConstants.Methods.GetWindowInfo, ct);
            if (string.IsNullOrEmpty(windowText) || windowText.StartsWith("Error:"))
                return null;
            try
            {
                var info = JsonSerializer.Deserialize<JsonElement>(windowText);
                if (info.TryGetProperty("windowTitle", out var wt) && !string.IsNullOrWhiteSpace(wt.GetString()))
                    return wt.GetString();
                if (info.TryGetProperty("windowTitlePrefix", out var wp))
                    return wp.GetString();
            }
            catch { /* fall through */ }
            return null;
        }

        private static string? ReadString(JsonElement? args, string name)
        {
            if (args is JsonElement a && a.ValueKind == JsonValueKind.Object
                && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String)
                return v.GetString();
            return null;
        }

        private static bool ReadJsonBool(string? json, string prop, bool defaultValue)
            => ReadJsonBoolNullable(json, prop) ?? defaultValue;

        // Returns a top-level JSON string property, or null if absent / not JSON / not a string.
        private static string? ReadJsonString(string? json, string prop)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                var el = JsonSerializer.Deserialize<JsonElement>(json);
                if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v)
                    && v.ValueKind == JsonValueKind.String)
                {
                    var s = v.GetString();
                    return string.IsNullOrWhiteSpace(s) ? null : s;
                }
            }
            catch { /* not JSON */ }
            return null;
        }

        // Returns the bool value of a top-level JSON property, or null if absent / not JSON / not a bool.
        private static bool? ReadJsonBoolNullable(string? json, string prop)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                var el = JsonSerializer.Deserialize<JsonElement>(json);
                if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v)
                    && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False))
                    return v.GetBoolean();
            }
            catch { /* not JSON */ }
            return null;
        }

        private static bool ReadBool(JsonElement obj, string name, bool dflt)
        {
            if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v))
            {
                if (v.ValueKind == JsonValueKind.True) return true;
                if (v.ValueKind == JsonValueKind.False) return false;
            }
            return dflt;
        }

        /// <summary>
        /// A tool, by its name: its description comes from <see cref="ToolDocs"/> and its hints from
        /// <see cref="ToolAnnotationTable"/>, the two places they are decided (and read side by side, for what they cost
        /// in context and what they risk). Each registration used to repeat its name for the description, and 23 of them
        /// passed hints the table then overrode.
        /// </summary>
        private void Register(string name, JsonElement inputSchema,
            Func<JsonElement?, CancellationToken, Task<ToolResult>> handler)
        {
            var usesEngine = !NonEngineTools.Contains(name);
            var schema = StripSchemaTitles(inputSchema);
            if (usesEngine)
                schema = WithEngineProperty(schema);
            _tools[name] = new RegisteredTool
            {
                UsesEngine = usesEngine,
                Definition = new ToolDefinition
                {
                    Name = name,
                    Description = ToolDocs.Describe(name),
                    InputSchema = schema,
                    Annotations = ToolAnnotationTable.For(name)
                },
                Handler = handler
            };
        }

        private static JsonElement WithEngineProperty(JsonElement schema)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(schema.GetRawText()) as System.Text.Json.Nodes.JsonObject;
            if (node == null) return schema;
            var props = node["properties"] as System.Text.Json.Nodes.JsonObject;
            if (props == null)
            {
                props = new System.Text.Json.Nodes.JsonObject();
                node["properties"] = props;
            }
            if (!props.ContainsKey("engine"))
            {
                props["engine"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Target engine (name, pid or label)",
                };
            }
            return JsonSerializer.Deserialize<JsonElement>(node.ToJsonString());
        }

        private static JsonElement? StripProperty(JsonElement? args, string name)
        {
            if (args is not JsonElement a || a.ValueKind != JsonValueKind.Object) return args;
            if (!a.TryGetProperty(name, out _)) return args;
            var obj = System.Text.Json.Nodes.JsonNode.Parse(a.GetRawText()) as System.Text.Json.Nodes.JsonObject;
            if (obj == null) return args;
            obj.Remove(name);
            return JsonSerializer.Deserialize<JsonElement>(obj.ToJsonString());
        }

        // Reads a numeric dimension as a rounded int, tolerating float JSON values.
        private static int ReadDim(JsonElement obj, string name, int fallback)
        {
            if (obj.ValueKind == JsonValueKind.Object
                && obj.TryGetProperty(name, out var v)
                && v.ValueKind == JsonValueKind.Number
                && v.TryGetDouble(out var d))
                return (int)System.Math.Round(d);
            return fallback;
        }

        private static JsonElement ParseSchema(string json)
        {
            return JsonSerializer.Deserialize<JsonElement>(json);
        }

        /// <summary>
        /// Drop the "title" strings a JSON schema may carry on the object and on each
        /// property: no client shows them and they ride in the context on every turn.
        /// A property that is itself named "title" (capture_window, focus_window) holds
        /// an object, not a string, and is left alone.
        /// </summary>
        private static JsonElement StripSchemaTitles(JsonElement schema)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(schema.GetRawText());
            StripTitles(node);
            return JsonSerializer.Deserialize<JsonElement>(node!.ToJsonString());
        }

        private static void StripTitles(System.Text.Json.Nodes.JsonNode? node)
        {
            if (node is System.Text.Json.Nodes.JsonObject obj)
            {
                if (obj["title"] is System.Text.Json.Nodes.JsonValue) obj.Remove("title");
                foreach (var kv in obj.ToList()) StripTitles(kv.Value);
            }
            else if (node is System.Text.Json.Nodes.JsonArray arr)
            {
                foreach (var item in arr) StripTitles(item);
            }
        }

        private class RegisteredTool
        {
            public bool UsesEngine { get; set; }
            public ToolDefinition Definition { get; set; } = null!;
            public Func<JsonElement?, CancellationToken, Task<ToolResult>> Handler { get; set; } = null!;
        }
    }
}
