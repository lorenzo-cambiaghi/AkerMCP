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
    /// <summary>The engine pin and the OS-level window tools.</summary>
    public partial class ToolRegistry
    {
        private void RegisterWindowsTools()
        {
            Register("engine_status",
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""engine"": { ""type"": ""string"", ""description"": ""Pin by engine ('unity'), pid or project name. Empty string unpins; omit to only report."" }
                    }
                }"),
                HandleEngineStatus);

            Register("list_windows",
                ParseSchema(@"{ ""type"": ""object"", ""properties"": {} }"),
                HandleListWindows);

            Register("capture_window",
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""title"": { ""type"": ""string"", ""description"": ""Substring of the target window's title (case-insensitive)"" }
                    },
                    ""required"": [""title""]
                }"),
                HandleCaptureWindow);

            Register("focus_window",
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""title"": { ""type"": ""string"", ""description"": ""Substring of the target window's title (case-insensitive)"" }
                    },
                    ""required"": [""title""]
                }"),
                HandleFocusWindow);

            Register("ui_action",
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""action"": {
                            ""type"": ""string"",
                            ""enum"": [""screenshot"", ""mouse_move"", ""left_click"", ""right_click"", ""middle_click"",
                                       ""double_click"", ""triple_click"", ""left_click_drag"", ""scroll"", ""type"", ""key"", ""wait""],
                            ""description"": ""What to do (omit when using 'steps')""
                        },
                        ""steps"": {
                            ""type"": ""array"",
                            ""description"": ""Up to 12 actions run in order, each shaped like this object; one screenshot at the end"",
                            ""items"": { ""type"": ""object"" }
                        },
                        ""x"": { ""type"": ""number"", ""description"": ""Target, in pixels of the last screenshot from its top-left"" },
                        ""y"": { ""type"": ""number"" },
                        ""to_x"": { ""type"": ""number"", ""description"": ""Drag destination, same units"" },
                        ""to_y"": { ""type"": ""number"" },
                        ""text"": { ""type"": ""string"", ""description"": ""For 'type': the text to enter"" },
                        ""keys"": { ""type"": ""string"", ""description"": ""For 'key': 'ctrl+s', 'alt+F4', 'Escape'; plus key: ctrl++"" },
                        ""scroll_direction"": { ""type"": ""string"", ""enum"": [""up"", ""down"", ""left"", ""right""] },
                        ""scroll_amount"": { ""type"": ""integer"", ""description"": ""Wheel notches (1-30, default 3)"" },
                        ""duration_ms"": { ""type"": ""integer"", ""description"": ""For 'wait' (default 500)"" },
                        ""window_title"": { ""type"": ""string"", ""description"": ""Title substring of the window to act on; sticks until changed"" },
                        ""settle_ms"": { ""type"": ""integer"", ""description"": ""Pause before the follow-up screenshot (default 250)"" },
                        ""screenshot"": { ""type"": ""boolean"", ""description"": ""Return the screenshot after the action (default true)"" }
                    }
                }"),
                HandleUiAction);
        }

        private async Task<ToolResult> HandleFocusWindow(JsonElement? args, CancellationToken ct)
        {
            if (await _consent.Refuse("Focusing a window", ct) is { } sessionRefusal)
                return ToolResult.Error(sessionRefusal);

            var capture = PlatformScreenCapture.Current;
            if (capture == null)
                return ToolResult.Error(PlatformScreenCapture.UnsupportedPlatformMessage);

            string? title = null;
            if (args is JsonElement a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("title", out var t))
                title = t.GetString();
            if (string.IsNullOrWhiteSpace(title))
                return ToolResult.Error("Missing required 'title' (window title substring).");

            var ok = capture.FocusWindowByTitle(title, out var err);
            return ok
                ? ToolResult.Text($"Brought window matching '{title}' to the foreground.")
                : ToolResult.Error(err ?? "Failed to focus the window.");
        }

        /// <summary>
        /// Who is answering, who else is running, and — optionally — who to stick to.
        /// <para>
        /// Pinning has to DROP the current connection, not just record a preference: the reconnect
        /// loop only picks a target when there is no channel, so a pin alone would be honoured "next
        /// time something breaks" — which is the kind of half-fix that looks like it works.
        /// </para>
        /// </summary>
        private async Task<ToolResult> HandleEngineStatus(JsonElement? args, CancellationToken ct)
        {
            string? requested = null;
            if (args is JsonElement a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("engine", out var e))
                requested = e.GetString();

            string? switchedFrom = null;
            if (requested != null)
            {
                string? pin = string.IsNullOrWhiteSpace(requested) ? null : requested.Trim();
                _primaryEngine.PinnedEngine = pin;

                var connected = _primaryEngine.ConnectedEngine;
                if (pin != null && connected != null && !connected.Is(pin))
                {
                    switchedFrom = connected.ToString();
                    _primaryEngine.Disconnect();
                }
                // Connect now rather than at the retry loop's next tick, which can be ten seconds away:
                // also when nothing was connected, which used to leave the caller with "call again in a
                // moment". TryDiscoverAndConnect keeps a connection that already matches.
                if (!_primaryEngine.IsConnected || switchedFrom != null)
                    await _primaryEngine.TryDiscoverAndConnect(ct).ConfigureAwait(false);
            }

            var available = EngineConnection.DiscoverEngines();
            var now = _primaryEngine.ConnectedEngine;
            var pinned = _primaryEngine.PinnedEngine;
            var matching = pinned != null ? available.FindAll(e => e.Is(pinned)) : available;

            var payload = new
            {
                serverVersion = ServerVersion.Product,
                protocolVersion = IpcConstants.ProtocolVersion,
                supportedEngines = SupportedEngines.Names,
                connected = now == null ? null : new
                {
                    engine = now.Engine,
                    version = now.Version,
                    pid = now.Pid,
                    project = now.Project,
                    projectPath = now.ProjectPath,
                    protocolVersion = now.ProtocolVersion,
                    pipe = now.Pipe,
                    id = now.Pipe,
                    // What execute, sample_state and assert_state take there: C# unless the engine says otherwise.
                    executeLanguage = now.Language ?? "csharp",
                },
                pinned,
                switchedFrom,
                available = available.ConvertAll(x => new
                {
                    engine = x.Engine,
                    version = x.Version,
                    pid = x.Pid,
                    project = x.Project,
                    protocolVersion = x.ProtocolVersion,
                    id = x.Pipe,
                    executeLanguage = x.Language,
                }),
                note = now == null
                    ? (pinned != null
                        // "Not connected" and "not running" are different things, and pinning
                        // makes the difference visible: a target can be listed and still
                        // unconnected while its plugin restarts. Saying it is not running then
                        // sends someone off to start an editor that is already open.
                        ? (matching.Count > 0
                            ? $"Pinned to '{pinned}', which is running, but it did not answer yet (a domain reload, " +
                              "or the plugin is restarting). It is retried in the background; call engine_status again."
                            : $"Not connected: nothing matching '{pinned}' (engine, pid, label or pipe) is running. " +
                              SupportedEngines.LauncherHint(pinned) + " Or unpin with an empty string.")
                        : _primaryEngine.LiveSessionEngine is { } staying
                            ? $"Staying on {staying}, this session's engine, which runs but did not answer yet (a domain " +
                              "reload, or its plugin restarting). It is retried in the background; pass engine on a call " +
                              "to reach another, or pin one."
                            : available.Count > 1
                                ? "More than one engine is running and this session is not connected to one: pass engine: " +
                                  "\"<name|pid>\" on each tool call, or pin one here by pid or project."
                                : available.Count == 1
                                    ? $"Not connected yet: {available[0]} is running and is connected in the background; call engine_status again in a moment."
                                    : "Not connected: no engine plugin is running. " + SupportedEngines.LauncherHint(null))
                    : matching.Count > 1
                        // Two editors of one engine: a name pin cannot choose between them, and a reconnect
                        // may land on the other one.
                        ? (pinned == null
                            ? $"More than one engine is running: a call without 'engine' goes to {now}, the one this " +
                              "session connected to first, also after a reconnect. Pass engine: \"<name|pid>\" on a call " +
                              "to reach another (recommended for multi-agent sessions), or pin one by pid or project."
                            : $"'{pinned}' matches {matching.Count} running editors: pass a unique label or pid in 'engine' per call, or pin by pid/project.")
                        : null,
            };

            return ToolResult.Text(JsonSerializer.Serialize(payload, _jsonOptions));
        }

        private async Task<ToolResult> HandleListWindows(JsonElement? args, CancellationToken ct)
        {
            // Consent is asked before capability: a refusal is the answer even where the
            // platform could have obliged. The titles of every window on the machine
            // describe the user, not the project.
            if (await _consent.Refuse("Listing windows", ct) is { } refusal)
                return ToolResult.Error(refusal);

            var capture = PlatformScreenCapture.Current;
            if (capture == null)
                return ToolResult.Error(PlatformScreenCapture.UnsupportedPlatformMessage);
            var json = JsonSerializer.Serialize(new { windows = capture.ListWindows() }, _jsonOptions);
            return ToolResult.Text(json);
        }

        private async Task<ToolResult> HandleCaptureWindow(JsonElement? args, CancellationToken ct)
        {
            if (await _consent.Refuse("Capturing a window", ct) is { } refusal)
                return ToolResult.Error(refusal);

            string? title = null;
            if (args is JsonElement a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("title", out var t))
                title = t.GetString();
            if (string.IsNullOrWhiteSpace(title))
                return ToolResult.Error("Missing required 'title' (window title substring).");

            var (jpeg, anchor, note, error) = CaptureWindowAnchored(title!);
            if (jpeg == null)
                return ToolResult.Error(error ?? "Window capture failed.");

            var content = new List<ContentItem>();
            if (anchor != null) content.Add(ContentItem.FromText(anchor.Describe()));
            else if (note != null) content.Add(ContentItem.FromText(note));
            content.Add(ContentItem.FromImage(Convert.ToBase64String(jpeg), "image/jpeg"));
            return new ToolResult { Content = content };
        }

        /// <summary>
        /// Capture one OS window and remember what the delivered image's pixels mean on
        /// screen, so a later ui_action can be given coordinates read straight off it.
        ///
        /// The geometry is read before the capture, not after: taken afterwards it could
        /// describe a window the user has since dragged, and every coordinate derived from
        /// it would be wrong by the width of that drag with nothing to show for it. When
        /// the platform cannot report geometry the capture still succeeds — the image is
        /// worth having on its own — and only the anchor is missing.
        ///
        /// Consent is the caller's to check, not this method's: every path into it is already
        /// a tool that asked.
        /// </summary>
        private (byte[]? jpeg, CaptureAnchor? anchor, string? note, string? error) CaptureWindowAnchored(string title)
        {
            var capture = PlatformScreenCapture.Current;
            if (capture == null)
                return (null, null, null, PlatformScreenCapture.UnsupportedPlatformMessage);

            capture.TryGetWindowGeometry(title, out var geometry, out var geometryError);

            var raw = capture.CaptureWindowByTitle(title, out var err);
            if (raw == null)
                return (null, null, null, err ?? "Window capture failed.");

            NormalizedImage image;
            try { image = ImageProcessor.Normalize(raw); }
            catch (Exception ex) { return (null, null, null, $"Image processing failed: {ex.Message}"); }

            if (geometry == null)
            {
                return (image.Bytes, null, $"Window geometry unavailable ({geometryError}); " +
                                           "ui_action cannot map coordinates on this capture.", null);
            }

            var anchor = new CaptureAnchor
            {
                TitleQuery = title,
                WindowTitle = string.IsNullOrEmpty(geometry.Title) ? title : geometry.Title,
                OriginX = geometry.OriginX,
                OriginY = geometry.OriginY,
                // The window's own size, not the captured bitmap's. On Windows the two agree,
                // since the client rect is captured pixel for pixel. They need not agree
                // elsewhere — a Retina capture can come back at twice the size of the window
                // it shows — and it is the window's units the pointer moves in, so those are
                // the ones an image pixel has to be converted into.
                SourceWidth = geometry.Width,
                SourceHeight = geometry.Height,
                ImageWidth = image.Width,
                ImageHeight = image.Height,
            };
            _lastCapture = anchor;
            return (image.Bytes, anchor, null, null);
        }

        private static readonly string[] UiActions =
        {
            "screenshot", "mouse_move", "left_click", "right_click", "middle_click",
            "double_click", "triple_click", "left_click_drag", "scroll", "type", "key", "wait",
        };

        /// <summary>
        /// One turn of the observe-act-observe loop against a real user interface: the model
        /// reads a point off the last screenshot, names an action there, and gets the next
        /// screenshot back from the same call.
        ///
        /// Coordinates are pixels of the image the model was shown, never screen pixels. The
        /// conversion belongs here because only the server knows both halves of it — the
        /// scale the image was normalized by and where the window sits on the virtual
        /// screen — and a model asked to do that arithmetic itself has no way to tell a
        /// click that missed from a click that did nothing.
        ///
        /// Everything runs OS-level: the target is the editor's own interface, which no
        /// in-process engine simulator can reach.
        /// </summary>
        private async Task<ToolResult> HandleUiAction(JsonElement? args, CancellationToken ct)
        {
            // One step or a list of them. A list is not a convenience: a click, the text it
            // focuses and the Enter that commits it are one intention, and splitting them over
            // three round trips inserts a model turn — and a screenshot — into the middle of a
            // gesture that was never in doubt. The list ends with one image, of the result.
            var steps = ReadUiSteps(args, out var stepsError);
            if (stepsError != null) return ToolResult.Error(stepsError);

            var capture = PlatformScreenCapture.Current;
            if (capture == null)
                return ToolResult.Error(PlatformScreenCapture.UnsupportedPlatformMessage);

            bool anyActsOnScreen = false;
            foreach (var s in steps)
            {
                var a = ActionOf(s);
                if (a.Length == 0 || Array.IndexOf(UiActions, a) < 0)
                    return ToolResult.Error(
                        $"'action' must be one of: {string.Join(", ", UiActions)}." +
                        (a.Length == 0 ? "" : $" Got '{a}'."));
                if (ActsOnScreen(a)) anyActsOnScreen = true;
            }

            var injector = PlatformInput.Current;
            if (anyActsOnScreen && injector == null)
                return ToolResult.Error(PlatformInput.UnsupportedPlatformMessage);

            // A screenshot-only call looks; one that clicks or types acts, and read-only declines it.
            if (await _consent.Refuse("Driving the interface", changes: anyActsOnScreen, ct) is { } refusal)
                return ToolResult.Error(refusal);

            // Which window this call is about: the one asked for, else the one already
            // anchored, else the running game's, else the editor's.
            var title = ReadString(args, "window_title");
            if (string.IsNullOrWhiteSpace(title)) title = _lastCapture?.TitleQuery;
            if (string.IsNullOrWhiteSpace(title)) title = _gameWindowTitle;
            if (string.IsNullOrWhiteSpace(title)) title = await GetEngineWindowTitle(ct);
            if (string.IsNullOrWhiteSpace(title))
                return ToolResult.Error(
                    "No window to act on. Pass 'window_title' (a title substring, as in list_windows).");

            var anchor = _lastCapture;
            if (anchor == null || !string.Equals(anchor.TitleQuery, title, StringComparison.OrdinalIgnoreCase))
            {
                // Nothing has been seen of this window yet, so there is no image whose pixels
                // the coordinates could refer to. Take one now: it costs a capture, and the
                // alternative is acting on coordinates that mean nothing.
                var (freshJpeg, fresh, note, err) = CaptureWindowAnchored(title!);
                if (fresh == null)
                    return ToolResult.Error(err ?? note ?? $"Cannot anchor to window '{title}'.");
                anchor = fresh;
                if (anyActsOnScreen)
                    // The picture goes back with the refusal: it is the one the coordinates must be read from, and
                    // without it the next turn was spent asking for exactly this screenshot.
                    return ImageResult(freshJpeg,
                        $"No screenshot of '{anchor.WindowTitle}' had been taken yet, so image coordinates had no " +
                        "meaning. It is anchored now: this is the screenshot — read the coordinates from it and " +
                        "repeat the action.\n" + anchor.Describe(), isError: true);
                // A call that only looks has just looked: the image taken to anchor is its answer, without the
                // settle and the second capture that followed.
                if (freshJpeg != null && steps.TrueForAll(s => ActionOf(s) == "screenshot")
                    && ReadBool(args ?? default, "screenshot", true))
                    return ImageResult(freshJpeg, anchor.Describe(), isError: false);
            }
            else if (!anyActsOnScreen && steps.TrueForAll(s => ActionOf(s) == "screenshot" && ReadNumber(s, "settle_ms") == null)
                     && ReadNumber(args, "settle_ms") == null && ReadBool(args ?? default, "screenshot", true))
            {
                // Only a look, at a window already anchored: nothing to settle before it, unless a settle was asked for.
                var (onlyJpeg, onlyAnchor, onlyNote, onlyErr) = CaptureWindowAnchored(title!);
                return onlyJpeg == null
                    ? ToolResult.Error($"Screenshot of '{title}' failed: {onlyErr}")
                    : ImageResult(onlyJpeg, onlyAnchor?.Describe() ?? onlyNote ?? "", isError: false);
            }

            var log = new List<string>();
            bool focused = false;
            ToolResult? failure = null;

            for (int i = 0; i < steps.Count && failure == null; i++)
            {
                var step = steps[i];
                var action = ActionOf(step);
                string label = steps.Count > 1 ? $"[{i + 1}] " : "";

                if (action == "wait")
                {
                    var waitMs = (int)Math.Clamp(ReadNumber(step, "duration_ms") ?? 500, 0, 10_000);
                    await Task.Delay(waitMs, ct);
                    log.Add($"{label}waited {waitMs} ms.");
                }
                else if (ActsOnScreen(action))
                {
                    // Synthetic input goes to the foreground window, so the target has to be
                    // it. Once per call: refocusing between steps would fight any menu or
                    // popup a previous step opened.
                    if (!focused)
                    {
                        if (!capture.FocusWindowByTitle(title!, out var focusErr))
                        {
                            failure = ToolResult.Error($"Cannot act on '{title}': {focusErr}");
                            break;
                        }
                        await Task.Delay(FocusSettleMs, ct);
                        focused = true;
                    }

                    var moved = FollowWindow(capture, title!, ref anchor, out var geometryError);
                    if (geometryError != null) { failure = ToolResult.Error(geometryError); break; }
                    if (moved != null) log.Add(moved);

                    var stepLog = new List<string>();
                    failure = PerformUiAction(action, step, anchor!, injector!, stepLog);
                    foreach (var line in stepLog) log.Add(label + char.ToLowerInvariant(line[0]) + line.Substring(1));
                }

                // A per-step pause, for the one step that opens something slow. The pause after
                // the last step is the settle before the screenshot, so it is not applied twice.
                var stepSettle = ReadNumber(step, "settle_ms");
                if (stepSettle.HasValue && i < steps.Count - 1)
                    await Task.Delay((int)Math.Clamp(stepSettle.Value, 0, 5_000), ct);
            }

            var lastStep = steps.Count > 0 ? steps[steps.Count - 1] : args;
            var settleMs = (int)Math.Clamp(
                ReadNumber(lastStep, "settle_ms") ?? ReadNumber(args, "settle_ms") ?? DefaultSettleMs, 0, 5_000);
            if (settleMs > 0) await Task.Delay(settleMs, ct);

            var report = string.Join(" ", log);
            if (failure != null)
            {
                // Still show where it got to: a sequence that stopped halfway is a picture
                // worth having, and the alternative is a blind retry.
                var reached = CaptureWindowAnchored(title!);
                var why = failure.Content.Count > 0 ? failure.Content[0].Text : "the step failed";
                var errorContent = new List<ContentItem>
                {
                    ContentItem.FromText((report.Length > 0 ? report + "\n" : "") + why)
                };
                if (reached.jpeg != null)
                    errorContent.Add(ContentItem.FromImage(Convert.ToBase64String(reached.jpeg), "image/jpeg"));
                return new ToolResult { Content = errorContent, IsError = true };
            }

            if (!ReadBool(args ?? default, "screenshot", true))
                return ToolResult.Text(report.Length > 0 ? report : "Done.");

            var (jpeg, after, afterNote, captureErr) = CaptureWindowAnchored(title!);
            if (jpeg == null)
            {
                // When nothing was done on screen the picture was the whole request, and
                // "done" without it is a success that delivered nothing.
                if (!anyActsOnScreen)
                    return ToolResult.Error($"Screenshot of '{title}' failed: {captureErr}");
                log.Add($"(the follow-up screenshot failed: {captureErr})");
                return ToolResult.Text(string.Join(" ", log));
            }

            var content = new List<ContentItem>
            {
                ContentItem.FromText(report + (report.Length > 0 ? "\n" : "")
                                     + (after?.Describe() ?? afterNote ?? ""))
            };
            content.Add(ContentItem.FromImage(Convert.ToBase64String(jpeg), "image/jpeg"));
            return new ToolResult { Content = content };
        }

        private static ToolResult ImageResult(byte[]? jpeg, string text, bool isError)
        {
            var content = new List<ContentItem> { ContentItem.FromText(text) };
            if (jpeg != null) content.Add(ContentItem.FromImage(Convert.ToBase64String(jpeg), "image/jpeg"));
            return new ToolResult { Content = content, IsError = isError };
        }

        private static string ActionOf(JsonElement? step)
            => (ReadString(step, "action") ?? "").Trim().ToLowerInvariant();

        private static bool ActsOnScreen(string action)
            => action != "screenshot" && action != "wait";

        /// <summary>
        /// The steps to run: an explicit 'steps' array, or the call itself read as one step.
        /// </summary>
        private static List<JsonElement?> ReadUiSteps(JsonElement? args, out string? error)
        {
            error = null;
            var steps = new List<JsonElement?>();

            if (args is JsonElement a && a.ValueKind == JsonValueKind.Object
                && a.TryGetProperty("steps", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                // Both at once is ambiguous, and the top-level action used to be dropped without a word.
                if (a.TryGetProperty("action", out var single) && single.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(single.GetString()))
                {
                    error = "Give either 'action' (one step) or 'steps' (a sequence), not both: put the action " +
                            "into 'steps' where it belongs in the order.";
                    return steps;
                }
                foreach (var item in list.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        error = "Each entry of 'steps' must be an object, e.g. " +
                                "{\"action\":\"left_click\",\"x\":100,\"y\":200}.";
                        return steps;
                    }
                    steps.Add(item);
                }
                if (steps.Count == 0)
                    error = "'steps' is empty. Give at least one step, or use 'action' for a single one.";
                if (steps.Count > MaxUiSteps)
                    error = $"'steps' has {steps.Count} entries; {MaxUiSteps} is the limit. A sequence " +
                            "longer than that is not a gesture any more — look at a screenshot in between.";
                return steps;
            }

            steps.Add(args);
            return steps;
        }

        /// <summary>
        /// How many steps one call may carry. Past this the sequence is being used to navigate
        /// blind rather than to complete a gesture, and the screenshot at the end is too late
        /// to tell anyone where it went wrong.
        /// </summary>
        private const int MaxUiSteps = 12;

        /// <summary>Characters one 'type' action may send: a field's worth, about 15 s of typing.</summary>
        private const int MaxTypedChars = 500;

        /// <summary>
        /// Runs the pointer/keyboard half of ui_action. Returns null when it worked (the
        /// caller then takes the follow-up screenshot), or the error to hand back.
        /// </summary>
        private ToolResult? PerformUiAction(
            string action, JsonElement? args, CaptureAnchor anchor, IPlatformInput injector, List<string> log)
        {
            // A point is required by everything that aims at something; type and key take one
            // only to click into a field first.
            bool needsPoint = action != "type" && action != "key";
            var px = ReadNumber(args, "x");
            var py = ReadNumber(args, "y");

            int sx = 0, sy = 0;
            if (px.HasValue && py.HasValue)
            {
                if (!anchor.Contains(px.Value, py.Value))
                    return ToolResult.Error(
                        $"({px.Value:0.#}, {py.Value:0.#}) is outside the {anchor.ImageWidth}x{anchor.ImageHeight} " +
                        "image. Coordinates are pixels of the screenshot, measured from its top-left corner — " +
                        "not screen coordinates.");
                (sx, sy) = anchor.ToScreen(px.Value, py.Value);
            }
            else if (needsPoint)
            {
                return ToolResult.Error($"Action '{action}' needs 'x' and 'y' in image pixels.");
            }

            string where = px.HasValue ? $"({px!.Value:0.#}, {py!.Value:0.#}) -> screen {sx},{sy}" : "";
            string? error;

            switch (action)
            {
                case "mouse_move":
                    if (!injector.MoveTo(sx, sy, out error)) return ToolResult.Error(error!);
                    log.Add($"Moved to {where}.");
                    return null;

                case "left_click":
                case "right_click":
                case "middle_click":
                case "double_click":
                case "triple_click":
                {
                    var button = action == "right_click" ? "right" : action == "middle_click" ? "middle" : "left";
                    var count = action == "double_click" ? 2 : action == "triple_click" ? 3 : 1;
                    if (!injector.Click(sx, sy, button, count, out error)) return ToolResult.Error(error!);
                    log.Add($"{action} at {where}.");
                    return null;
                }

                case "left_click_drag":
                {
                    var tx = ReadNumber(args, "to_x");
                    var ty = ReadNumber(args, "to_y");
                    if (!tx.HasValue || !ty.HasValue)
                        return ToolResult.Error("left_click_drag needs 'to_x' and 'to_y' in image pixels.");
                    if (!anchor.Contains(tx.Value, ty.Value))
                        return ToolResult.Error(
                            $"The drag target ({tx.Value:0.#}, {ty.Value:0.#}) is outside the " +
                            $"{anchor.ImageWidth}x{anchor.ImageHeight} image.");
                    var (dx, dy) = anchor.ToScreen(tx.Value, ty.Value);
                    if (!injector.Drag(sx, sy, dx, dy, "left", out error)) return ToolResult.Error(error!);
                    log.Add($"Dragged {where} to ({tx.Value:0.#}, {ty.Value:0.#}) -> screen {dx},{dy}.");
                    return null;
                }

                case "scroll":
                {
                    var direction = (ReadString(args, "scroll_direction") ?? "down").ToLowerInvariant();
                    var amount = (int)Math.Clamp(ReadNumber(args, "scroll_amount") ?? 3, 1, 30);
                    bool horizontal = direction == "left" || direction == "right";
                    int clicks = direction switch
                    {
                        "up" => amount,
                        "down" => -amount,
                        "right" => amount,
                        "left" => -amount,
                        _ => 0,
                    };
                    if (clicks == 0)
                        return ToolResult.Error("'scroll_direction' must be up, down, left or right.");
                    if (!injector.Scroll(sx, sy, clicks, horizontal, out error)) return ToolResult.Error(error!);
                    log.Add($"Scrolled {direction} {amount} at {where}.");
                    return null;
                }

                case "type":
                {
                    var text = ReadString(args, "text");
                    if (string.IsNullOrEmpty(text))
                        return ToolResult.Error("Action 'type' needs 'text'.");
                    // Typed a character at a time and not stoppable once started: a long text
                    // keeps going into whatever window is in front after the call is abandoned.
                    if (text!.Length > MaxTypedChars)
                        return ToolResult.Error(
                            $"'text' is {text.Length} characters; {MaxTypedChars} is the limit for one 'type'. " +
                            "Longer content belongs in a file or a set_property, not in keystrokes.");
                    if (px.HasValue)
                    {
                        if (!injector.Click(sx, sy, "left", 1, out error)) return ToolResult.Error(error!);
                        log.Add($"Clicked {where} first.");
                    }
                    if (!injector.TypeText(text!, out error)) return ToolResult.Error(error!);
                    log.Add($"Typed {text!.Length} character(s).");
                    return null;
                }

                case "key":
                {
                    var keys = ReadString(args, "keys");
                    if (string.IsNullOrWhiteSpace(keys))
                        return ToolResult.Error("Action 'key' needs 'keys', e.g. 'ctrl+s' or 'Escape'.");
                    if (px.HasValue)
                    {
                        if (!injector.Click(sx, sy, "left", 1, out error)) return ToolResult.Error(error!);
                        log.Add($"Clicked {where} first.");
                    }
                    if (!injector.KeyChord(keys!, out error)) return ToolResult.Error(error!);
                    log.Add($"Sent '{keys}'.");
                    return null;
                }

                default:
                    return ToolResult.Error($"Action '{action}' is not implemented.");
            }
        }

        private const int DefaultSettleMs = 250;

        private static double? ReadNumber(JsonElement? args, string name)
        {
            if (args is JsonElement a && a.ValueKind == JsonValueKind.Object
                && a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number
                && v.TryGetDouble(out var d))
                return d;
            return null;
        }
    }
}
