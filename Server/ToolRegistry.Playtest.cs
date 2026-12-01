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
    /// <summary>Running the game and checking it: frames, input, sampled and asserted state, scripted playtests.</summary>
    public partial class ToolRegistry
    {
        private void RegisterPlaytestTools()
        {
            Register("capture_sequence", ToolDocs.Describe("capture_sequence"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""count"": { ""type"": ""integer"", ""description"": ""Frames to capture (1-8, default 4)"" },
                        ""interval_ms"": { ""type"": ""integer"", ""description"": ""Milliseconds between frames (0-3000, default 500)"" },
                        ""view"": { ""type"": ""string"", ""enum"": [""game"", ""scene""], ""description"": ""Editor view to capture (default 'game')"" },
                        ""window_title"": { ""type"": ""string"", ""description"": ""Capture this OS window (title substring) each frame — for a separate-window game"" }
                    }
                }"),
                HandleCaptureSequence,
                new ToolAnnotations { ReadOnlyHint = true });

            Register("send_input", ToolDocs.Describe("send_input"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""events"": {
                            ""type"": ""array"",
                            ""description"": ""Ordered list of input events"",
                            ""items"": {
                                ""type"": ""object"",
                                ""properties"": {
                                    ""type"": { ""type"": ""string"", ""enum"": [""key"", ""mouse_button"", ""mouse_move"", ""action""] },
                                    ""key"": { ""type"": ""string"" },
                                    ""button"": { ""type"": ""string"", ""enum"": [""left"", ""right"", ""middle""] },
                                    ""action"": { ""type"": ""string"" },
                                    ""pressed"": { ""type"": ""boolean"" },
                                    ""x"": { ""type"": ""number"" },
                                    ""y"": { ""type"": ""number"" },
                                    ""hold_ms"": { ""type"": ""number"" }
                                }
                            }
                        },
                        ""window_title"": { ""type"": ""string"", ""description"": ""Title substring of the OS window to focus and send the input to, OS-level"" },
                        ""coords"": {
                            ""type"": ""string"",
                            ""enum"": [""screen"", ""image""],
                            ""description"": ""What mouse_move x/y mean: 'screen' (default) OS pixels, or 'image' pixels of the last capture_window screenshot""
                        }
                    },
                    ""required"": [""events""]
                }"),
                HandleSendInput);

            Register("sample_state", ToolDocs.Describe("sample_state"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""probes"": { ""type"": ""object"", ""additionalProperties"": { ""type"": ""string"" },
                            ""description"": ""map of name -> expression evaluated in the engine"" }
                    },
                    ""required"": [""probes""]
                }"),
                HandleSampleState,
                new ToolAnnotations { ReadOnlyHint = true });

            Register("assert_state", ToolDocs.Describe("assert_state"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""assertions"": {
                            ""type"": ""array"",
                            ""items"": {
                                ""type"": ""object"",
                                ""properties"": {
                                    ""expression"": { ""type"": ""string"" },
                                    ""op"": { ""type"": ""string"", ""enum"": [""=="", ""!="", ""<"", ""<="", "">"", "">="", ""approx"", ""truthy"", ""falsy""] },
                                    ""value"": {},
                                    ""tolerance"": { ""type"": ""number"" },
                                    ""label"": { ""type"": ""string"" }
                                },
                                ""required"": [""expression"", ""op""]
                            }
                        },
                        ""timeout_ms"": { ""type"": ""integer"", ""description"": ""Poll until all pass or this elapses (default 0 = check once)"" },
                        ""poll_ms"": { ""type"": ""integer"", ""description"": ""Poll interval (default 250)"" }
                    },
                    ""required"": [""assertions""]
                }"),
                HandleAssertState,
                new ToolAnnotations { ReadOnlyHint = true });

            Register("playtest", ToolDocs.Describe("playtest"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""enter"": { ""type"": ""boolean"", ""description"": ""enter_play first (default true)"" },
                        ""exit"": { ""type"": ""boolean"", ""description"": ""exit_play at the end (default true)"" },
                        ""steps"": { ""type"": ""array"", ""items"": { ""type"": ""object"" }, ""description"": ""ordered timeline (input/wait_ms/capture/assert/sample)"" },
                        ""criteria"": { ""type"": ""array"", ""items"": { ""type"": ""object"" }, ""description"": ""final acceptance assertions"" },
                        ""criteria_timeout_ms"": { ""type"": ""integer"" }
                    }
                }"),
                HandlePlaytest);
        }

        private async Task<ToolResult> HandleCaptureSequence(JsonElement? args, CancellationToken ct)
        {
            int count = 4, intervalMs = 500;
            JsonElement viewArgs = default;
            bool hasView = false;
            string? windowTitle = null;
            if (args is JsonElement a && a.ValueKind == JsonValueKind.Object)
            {
                // Read via ReadDim (TryGetDouble+round) so a fractional literal like 4.0 for a
                // schema-declared integer doesn't throw and abort the whole capture.
                count = ReadDim(a, "count", count);
                intervalMs = ReadDim(a, "interval_ms", intervalMs);
                windowTitle = ReadString(a, "window_title");
                if (a.TryGetProperty("view", out var v) && v.ValueKind == JsonValueKind.String)
                {
                    // Whitelist the value (don't interpolate arbitrary text into JSON).
                    var view = v.GetString();
                    if (view == "game" || view == "scene")
                    {
                        viewArgs = JsonSerializer.Deserialize<JsonElement>($"{{\"view\":\"{view}\"}}");
                        hasView = true;
                    }
                }
            }

            count = Math.Max(1, Math.Min(8, count));           // cap frames (payload + time)
            intervalMs = Math.Max(0, Math.Min(3000, intervalMs));
            JsonElement? capArgs = hasView ? viewArgs : args;
            if (string.IsNullOrWhiteSpace(windowTitle)) windowTitle = _gameWindowTitle; // auto-route to the game window
            bool byWindow = !string.IsNullOrWhiteSpace(windowTitle);

            // Asked once for the whole sequence, and asked HERE rather than per frame, because
            // the window_title branch below goes straight to the OS: it does not pass through
            // the engine, so nothing else in this method would ever consult the policy. That
            // half was governed and this half was not, which is the same shape of hole the
            // consent gate exists to close.
            if (await _consent.Refuse("Capturing a sequence", ct) is { } refusal)
                return ToolResult.Error(refusal);

            var content = new List<ContentItem>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            int captured = 0;
            for (int i = 0; i < count; i++)
            {
                if (i > 0 && intervalMs > 0)
                    await Task.Delay(intervalMs, ct).ConfigureAwait(false);

                // With window_title, capture that OS window (the separate-window game on
                // Godot/Stride) instead of the engine's editor viewport.
                var (jpeg, error) = byWindow
                    ? CaptureWindowJpeg(windowTitle!)
                    : await CaptureFrameJpeg(capArgs, ct);
                if (jpeg == null)
                {
                    // Bail on first failure, but keep any frames already captured.
                    content.Add(ContentItem.FromText($"frame {i + 1}/{count} failed: {error}"));
                    break;
                }
                captured++;
                content.Add(ContentItem.FromText($"frame {i + 1}/{count} @ ~{sw.Elapsed.TotalSeconds:0.0}s"));
                content.Add(ContentItem.FromImage(Convert.ToBase64String(jpeg), "image/jpeg"));
            }

            // Counted, not inferred from the content: a first frame that failed leaves its error text there, and
            // "no content" never happened — a sequence with no picture at all came back as a success.
            return new ToolResult { Content = content, IsError = captured == 0 };
        }

        private async Task<ToolResult> HandleSendInput(JsonElement? args, CancellationToken ct)
        {
            var coords = (ReadString(args, "coords") ?? "screen").Trim().ToLowerInvariant();
            if (coords != "screen" && coords != "image")
                return ToolResult.Error("'coords' must be 'screen' (the default) or 'image'.");

            // Image coordinates describe a screenshot of an OS window, so they only mean
            // something on the OS-level path: an engine injecting in-process puts the pointer
            // in its own view, where the same numbers land somewhere else entirely.
            //
            // An explicit window_title names the OS window the input is for, and the in-process
            // path can reach no window but the engine's own game view. It used to be tried
            // anyway: Unity took a click meant for one of the editor's floating windows, put it
            // in the Game View and answered success, and nothing happened where it was aimed.
            bool toNamedWindow = !string.IsNullOrWhiteSpace(ReadString(args, "window_title"));
            if (coords == "screen" && !toNamedWindow)
            {
                // Strategy 1: engine-internal injection (IInputSimulator). The engine returns
                // an InputResult JSON; supported:false means "fall back to OS-level".
                var engineResult = await _engine.ForwardToolCall(IpcConstants.Methods.SendInput, args, ct);
                if (IsDisconnectError(engineResult))
                    return engineResult;
                if (!engineResult.IsError)
                {
                    var text = engineResult.Content.Count > 0 ? engineResult.Content[0].Text : "";
                    if (ReadJsonBool(text, "supported", defaultValue: true))
                        return engineResult; // engine handled it in-process
                }
                else if (engineResult.Content.Count > 0
                         && engineResult.Content[0].Text?.Contains("(engine still connected)") == true)
                {
                    // Timed out, not refused: the in-process input is still queued behind a busy main thread and lands
                    // when it frees up. Typing the same keys at OS level now would deliver them twice.
                    return engineResult;
                }
            }

            // Strategy 2: OS-level fallback (focus the target window, then SendInput). Same
            // reasoning as the screenshot fallback: an engine that refused in-process injection
            // must not be typed at from outside instead.
            if (await _consent.Refuse("Sending input", changes: true, ct) is { } inputRefusal)
                return ToolResult.Error(inputRefusal);

            var injector = PlatformInput.Current;
            if (injector == null)
                return ToolResult.Error(PlatformInput.UnsupportedPlatformMessage);

            var events = ParseInputEvents(args);
            if (events.Count == 0)
                return ToolResult.Error("No input events supplied. Provide an 'events' array, e.g. " +
                    "{ \"events\": [ { \"type\": \"key\", \"key\": \"Space\", \"hold_ms\": 60 } ] }.");
            if (events.Count > MaxInputEvents)
                return ToolResult.Error($"'events' has {events.Count} entries; {MaxInputEvents} is the limit per call. " +
                    "Input already sent cannot be called back, so a long script goes in several calls.");

            var anchor = _lastCapture;
            var namedTitle = ReadString(args, "window_title");
            if (coords == "image")
            {
                if (anchor == null)
                    return ToolResult.Error(
                        "coords:'image' needs a screenshot to refer to. Call capture_window (or " +
                        "ui_action with action 'screenshot') first, then give coordinates read off it.");
                // The anchor describes ONE window. Converting with it while focusing another puts
                // the pointer at the right offset inside the wrong rectangle, and says success.
                if (!string.IsNullOrWhiteSpace(namedTitle)
                    && !string.Equals(anchor.TitleQuery, namedTitle, StringComparison.OrdinalIgnoreCase))
                    return ToolResult.Error(
                        $"coords:'image' refers to the last screenshot, which is of '{anchor.WindowTitle}', not " +
                        $"'{namedTitle}'. Capture '{namedTitle}' first, then read the coordinates off that image.");
            }

            var capture = PlatformScreenCapture.Current;
            string? focusTitle = namedTitle;
            if (string.IsNullOrWhiteSpace(focusTitle) && coords == "image") focusTitle = anchor!.TitleQuery;
            if (string.IsNullOrWhiteSpace(focusTitle)) focusTitle = _gameWindowTitle; // auto-route to the game window
            if (string.IsNullOrWhiteSpace(focusTitle))
                focusTitle = await GetEngineWindowTitle(ct);

            // Synthetic input goes to whatever window is in front. Unless the target is in front,
            // it lands in the terminal, the IDE or the browser — a Delete meant for a dialog is a
            // Delete there. So no target, or a target that would not come forward, is a refusal.
            if (capture == null || string.IsNullOrWhiteSpace(focusTitle))
                return ToolResult.Error(
                    "No window to send the input to: the engine did not report one. Pass 'window_title' " +
                    "(a title substring, as list_windows shows it).");
            if (!capture.FocusWindowByTitle(focusTitle!, out var focusErr))
                return ToolResult.Error($"Input not sent: could not focus '{focusTitle}': {focusErr}");
            // The same pause ui_action makes: activation is asynchronous (on macOS it goes through System Events), and
            // the first events used to reach the window that was in front before.
            await Task.Delay(FocusSettleMs, ct).ConfigureAwait(false);
            var focusNote = $" (focused '{focusTitle}')";

            if (coords == "image")
            {
                // The same check ui_action makes: a moved window is followed, a resized one is
                // refused, since its layout no longer matches the image the numbers came from.
                var moved = FollowWindow(capture, focusTitle!, ref anchor, out var geometryError);
                if (geometryError != null) return ToolResult.Error(geometryError);
                if (moved != null) focusNote += $" {moved}";

                foreach (var ev in events)
                {
                    if (!string.Equals(ev.Type, "mouse_move", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!anchor!.Contains(ev.X, ev.Y))
                        return ToolResult.Error(
                            $"({ev.X:0.#}, {ev.Y:0.#}) is outside the {anchor.ImageWidth}x{anchor.ImageHeight} " +
                            "screenshot those coordinates are measured in.");
                    var (screenX, screenY) = anchor.ToScreen(ev.X, ev.Y);
                    ev.X = screenX;
                    ev.Y = screenY;
                }
            }

            if (!injector.Inject(events, out var dispatched, out var err))
                return ToolResult.Error($"OS-level input injection failed: {err}");

            var suffix = string.IsNullOrEmpty(err) ? "" : $" {err}";
            return ToolResult.Text(
                $"Injected {dispatched}/{events.Count} input event(s) via OS-level SendInput{focusNote}.{suffix}");
        }

        /// <summary>
        /// Events per send_input call. Each can hold for seconds and none can be called back once
        /// sent, so a runaway list keeps typing into whatever is in front long after anyone wanted it.
        /// </summary>
        private const int MaxInputEvents = 64;

        /// <summary>
        /// How long a key or button with neither 'pressed' nor 'hold_ms' is held: a tap. A bare
        /// event used to be a press with no release, and at OS level that key stays down for the
        /// whole desktop until exit_play — a stuck Ctrl turns the user's next keystrokes into shortcuts.
        /// </summary>
        private const double TapHoldMs = 40;

        private static List<Shared.Abstraction.InputEvent> ParseInputEvents(JsonElement? args)
        {
            var list = new List<Shared.Abstraction.InputEvent>();
            if (args is not JsonElement a || a.ValueKind != JsonValueKind.Object) return list;
            if (!a.TryGetProperty("events", out var evs) || evs.ValueKind != JsonValueKind.Array) return list;

            foreach (var e in evs.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                bool hasPressed = e.TryGetProperty("pressed", out var pr)
                                  && (pr.ValueKind == JsonValueKind.True || pr.ValueKind == JsonValueKind.False);
                var holdMs = e.TryGetProperty("hold_ms", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetDouble() : 0;
                var ev = new Shared.Abstraction.InputEvent
                {
                    Type = e.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "key") : "key",
                    Key = e.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null,
                    Button = e.TryGetProperty("button", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null,
                    Action = e.TryGetProperty("action", out var ac) && ac.ValueKind == JsonValueKind.String ? ac.GetString() : null,
                    Pressed = !hasPressed || pr.GetBoolean(),
                    X = e.TryGetProperty("x", out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0,
                    Y = e.TryGetProperty("y", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetDouble() : 0,
                    HoldMs = Math.Clamp(holdMs, 0, 5_000),
                };
                // Neither half asked for explicitly: a tap, never a press left hanging.
                bool pressable = !string.Equals(ev.Type, "mouse_move", StringComparison.OrdinalIgnoreCase)
                                 && !string.Equals(ev.Type, "action", StringComparison.OrdinalIgnoreCase);
                if (pressable && !hasPressed && ev.HoldMs <= 0) ev.HoldMs = TapHoldMs;
                list.Add(ev);
            }
            return list;
        }

        // ---- Runtime verification: read/assert live engine values via the execute host ----

        private async Task<ToolResult> HandleSampleState(JsonElement? args, CancellationToken ct)
        {
            if (args is not JsonElement a || !a.TryGetProperty("probes", out var probes)
                || probes.ValueKind != JsonValueKind.Object)
                return ToolResult.Error("Missing 'probes' object, e.g. { \"probes\": { \"y\": \"Find(\\\"Bird\\\").transform.position.y\" } }.");

            var samples = await SampleProbes(probes, ct);
            return ToolResult.Text(JsonSerializer.Serialize(new { samples }, _jsonOptions));
        }

        /// <summary>The probes of one object — {name: expression} — read together, as {name, value, error} entries.</summary>
        private async Task<List<object>> SampleProbes(JsonElement probes, CancellationToken ct)
        {
            var names = new List<string>();
            var exprs = new List<string?>();
            foreach (var p in probes.EnumerateObject())
            {
                names.Add(p.Name);
                exprs.Add(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : null);
            }

            var results = await SampleMany(exprs, ct);
            var samples = new List<object>();
            for (int i = 0; i < names.Count; i++)
                samples.Add(new { name = names[i], value = results[i].value, error = results[i].error });
            return samples;
        }

        private async Task<ToolResult> HandleAssertState(JsonElement? args, CancellationToken ct)
        {
            if (args is not JsonElement a || !a.TryGetProperty("assertions", out var asserts)
                || asserts.ValueKind != JsonValueKind.Array)
                return ToolResult.Error("Missing 'assertions' array.");

            var (allPass, report) = await RunAssertions(
                asserts, ReadDim(a, "timeout_ms", 0), ReadDim(a, "poll_ms", 250), ct);
            return ToolResult.Text(JsonSerializer.Serialize(new { passed = allPass, assertions = report }, _jsonOptions));
        }

        // Evaluate an array of {expression, op, value, label} against live engine values,
        // polling until all pass or timeoutMs elapses. Shared by assert_state and playtest.
        private async Task<(bool passed, List<object> report)> RunAssertions(
            JsonElement assertsArray, int timeoutMs, int pollMs, CancellationToken ct)
        {
            var items = new List<JsonElement>();
            foreach (var e in assertsArray.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object) items.Add(e);

            pollMs = Math.Max(50, pollMs);
            var deadline = DateTime.UtcNow.AddMilliseconds(Math.Max(0, timeoutMs));
            var report = new List<object>();
            bool allPass;

            // Read once: what each assertion asks does not change between polls.
            var asked = items.ConvertAll(it => new
            {
                expr = it.TryGetProperty("expression", out var ex) && ex.ValueKind == JsonValueKind.String ? (ex.GetString() ?? "") : "",
                op = it.TryGetProperty("op", out var o) && o.ValueKind == JsonValueKind.String ? (o.GetString() ?? "==") : "==",
                expected = it.TryGetProperty("value", out var vv) ? vv : (JsonElement?)null,
                tolerance = it.TryGetProperty("tolerance", out var tol) && tol.ValueKind == JsonValueKind.Number ? tol.GetDouble() : (double?)null,
                label = it.TryGetProperty("label", out var lb) && lb.ValueKind == JsonValueKind.String ? lb.GetString() : null,
            });

            while (true)
            {
                report = new List<object>();
                allPass = true;
                var observedNow = await SampleMany(asked.ConvertAll(a => (string?)a.expr), ct);
                for (int i = 0; i < asked.Count; i++)
                {
                    var it = asked[i];
                    var (val, err) = observedNow[i];
                    // An operator that does not exist is the assertion's error. It used to evaluate to false and
                    // keep polling to the timeout, which reads exactly like a game that never reached the state.
                    if (err == null && !KnownOps.Contains((it.op ?? "==").Trim().ToLowerInvariant()))
                        err = $"unknown op '{it.op}'; use one of {string.Join(", ", KnownOps)}";
                    bool pass = err == null && EvalAssertion(val, it.op ?? "==", it.expected, it.tolerance);
                    if (!pass) allPass = false;

                    report.Add(new
                    {
                        it.label,
                        expression = it.expr,
                        it.op,
                        it.expected,
                        observed = err ?? (val.HasValue ? val.Value.GetRawText() : "(null)"),
                        pass,
                        error = err,
                    });
                }
                // Nothing to wait for: polling cannot make an assertion pass that is wrong as written.
                if (asked.Exists(a => !KnownOps.Contains((a.op ?? "==").Trim().ToLowerInvariant())))
                    break;

                if (allPass || DateTime.UtcNow >= deadline || ct.IsCancellationRequested) break;
                await Task.Delay(pollMs, ct).ConfigureAwait(false);
            }

            return (allPass, report);
        }

        private static readonly string[] KnownOps = { "==", "!=", "<", "<=", ">", ">=", "approx", "truthy", "falsy" };

        // What separates the values of a batch, and marks one that threw. Control characters, so no value a probe
        // returns as text can be mistaken for either.
        private const string ProbeSeparator = "\u001e";

        private const string ProbeErrorMark = "\u0001";

        private const string ProbeNullMark = "\u0002";

        /// <summary>
        /// "Find(\"Bird\").transform.position.y;" reads as the expression it is. Models often end a probe with the `;`
        /// of a statement, and wrapped as `return (object)(expr;);` it was a compile error.
        /// </summary>
        private static string CleanProbe(string expr) => expr.Trim().TrimEnd(';').TrimEnd();

        /// <summary>
        /// Several probes, read in ONE execute: one compile instead of one per probe, and every value from the same
        /// frame — read one call each, x and y of the same object could come from different frames. A null entry is a
        /// probe that was not given as a string. If the batch does not compile, each probe is read on its own, so the
        /// compile error lands on the probe that caused it.
        /// </summary>
        private async Task<List<(JsonElement? value, string? error)>> SampleMany(IReadOnlyList<string?> exprs, CancellationToken ct)
        {
            var results = new List<(JsonElement? value, string? error)>();
            var live = new List<int>();
            for (int i = 0; i < exprs.Count; i++)
            {
                var e = exprs[i] == null ? null : CleanProbe(exprs[i]!);
                if (e == null) results.Add((null, "a probe is an expression in the engine's language, given as a string"));
                else if (e.Length == 0) results.Add((null, "empty expression"));
                else { results.Add((null, null)); live.Add(i); }
            }
            if (live.Count == 0) return results;

            // An engine whose execute is not C# (JavaScript, Python, Lua through `aker-mcp remote`) evaluates the probes
            // itself: wrapped into the C# script below they would not even parse there. Which engine it is, is known
            // only once connected: read while the pipe was down (a page reload, a server just started) it was nobody,
            // and the C# went out to the plug as soon as the connection came back.
            // Still no engine after the wait: say so, rather than fall through to the C# path, which would wait as long
            // again and could hand the wrapper to a JavaScript engine that came back in the meantime.
            if (!_engine.IsConnected && !await _engine.WaitForConnection(20_000, ct).ConfigureAwait(false))
            {
                foreach (var i in live) results[i] = (null, $"{EngineConnection.EngineDisconnectedPrefix} No engine connected to read the probe in.");
                return results;
            }
            if (_engine.ConnectedEngine?.Language != null)
            {
                var evaluated = await EvaluateInEngine(live.ConvertAll(i => CleanProbe(exprs[i]!)), ct);
                for (int k = 0; k < live.Count; k++) results[live[k]] = evaluated[k];
                return results;
            }
            if (live.Count == 1)
            {
                results[live[0]] = await SampleOne(exprs[live[0]]!, ct);
                return results;
            }

            var code = new System.Text.StringBuilder();
            code.Append("var __aker = new string[").Append(live.Count).Append("];\n");
            for (int k = 0; k < live.Count; k++)
            {
                // Each value as text in the invariant culture — what a single probe returns — so 0.5 never reads "0,5".
                code.Append("try { var __v = (object)(").Append(CleanProbe(exprs[live[k]]!)).Append("); __aker[").Append(k)
                    .Append("] = __v == null ? \"\\u0002\" : System.Convert.ToString(__v, System.Globalization.CultureInfo.InvariantCulture); } ")
                    .Append("catch (System.Exception __e) { __aker[").Append(k).Append("] = \"\\u0001\" + __e.GetType().Name + \": \" + __e.Message; }\n");
            }
            code.Append("return string.Join(\"\\u001e\", __aker);");

            var (joined, error) = await ExecuteProbeCode(code.ToString(), ct);
            var parts = error == null && joined is { ValueKind: JsonValueKind.String } s
                ? (s.GetString() ?? "").Split(ProbeSeparator)
                : null;
            if (parts == null || parts.Length != live.Count)
            {
                foreach (var i in live) results[i] = await SampleOne(exprs[i]!, ct);
                return results;
            }

            for (int k = 0; k < live.Count; k++)
                results[live[k]] = parts[k].StartsWith(ProbeErrorMark, StringComparison.Ordinal)
                    ? (null, parts[k].Substring(ProbeErrorMark.Length))
                    : parts[k] == ProbeNullMark
                        ? (JsonSerializer.SerializeToElement<object?>(null), null)
                        : (JsonSerializer.SerializeToElement(parts[k]), null);
            return results;
        }

        /// <summary>
        /// Probes an engine evaluates in its own language, all in one frame (IExpressionEvaluator): one value or one error
        /// each, as SampleMany gives them. A failure of the call itself is every probe's error.
        /// </summary>
        private async Task<List<(JsonElement? value, string? error)>> EvaluateInEngine(List<string> exprs, CancellationToken ct)
        {
            var argsEl = JsonSerializer.SerializeToElement(new { expressions = exprs, timeout_ms = 3000 });
            var res = await _engine.ForwardToolCall(IpcConstants.Methods.Evaluate, argsEl, ct);
            string? failure = res.IsError ? (res.Content.Count > 0 ? res.Content[0].Text : null) ?? "evaluate failed" : null;
            var values = new List<(JsonElement? value, string? error)>();
            if (failure == null)
            {
                try
                {
                    var el = JsonSerializer.Deserialize<JsonElement>(res.Content.Count > 0 ? res.Content[0].Text ?? "" : "");
                    if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("values", out var list)
                        && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() == exprs.Count)
                    {
                        foreach (var v in list.EnumerateArray())
                            values.Add(v.ValueKind == JsonValueKind.Object && v.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String
                                ? (null, err.GetString())
                                : (v.ValueKind == JsonValueKind.Object && v.TryGetProperty("value", out var value)
                                    ? value.Clone()
                                    : JsonSerializer.SerializeToElement<object?>(null), null));
                    }
                    else failure = $"the engine answered evaluate without one value per expression ({exprs.Count} asked)";
                }
                catch (JsonException ex) { failure = "parse error: " + ex.Message; }
            }
            return failure != null ? exprs.ConvertAll(_ => ((JsonElement?)null, (string?)failure)) : values;
        }

        // Evaluate one C# expression in the engine via the execute host and return its JSON value.
        private Task<(JsonElement? value, string? error)> SampleOne(string expr, CancellationToken ct)
        {
            expr = CleanProbe(expr);
            if (expr.Length == 0) return Task.FromResult<(JsonElement?, string?)>((null, "empty expression"));
            return ExecuteProbeCode("return (object)(" + expr + ");", ct);
        }

        private async Task<(JsonElement? value, string? error)> ExecuteProbeCode(string code, CancellationToken ct)
        {
            var argsEl = JsonSerializer.SerializeToElement(new { code, timeout_ms = 3000 });
            var res = await _engine.ForwardToolCall(IpcConstants.Methods.Execute, argsEl, ct);
            if (res.IsError) return (null, res.Content.Count > 0 ? res.Content[0].Text : "execute failed");

            var txt = (res.Content.Count > 0 ? res.Content[0].Text : "") ?? "";
            try
            {
                var el = JsonSerializer.Deserialize<JsonElement>(txt);
                if (el.ValueKind == JsonValueKind.Object)
                {
                    if (el.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.False)
                        return (null, el.TryGetProperty("error", out var e) ? (e.GetString() ?? "eval error") : "eval error");
                    if (el.TryGetProperty("returnValue", out var rv))
                        return (rv.Clone(), null);
                }
                return (null, "no returnValue (does this engine support execute?)");
            }
            catch (Exception ex) { return (null, "parse error: " + ex.Message); }
        }

        /// <param name="tolerance">For approx: how far apart still counts as equal. Default 1e-3, which is tight for physics.</param>
        private static bool EvalAssertion(JsonElement? observed, string op, JsonElement? expected, double? tolerance = null)
        {
            op = (op ?? "==").Trim().ToLowerInvariant();

            if (op == "truthy") return observed.HasValue && IsTruthy(observed.Value);
            if (op == "falsy") return !observed.HasValue || !IsTruthy(observed.Value);
            if (!observed.HasValue) return false;
            var o = observed.Value;

            if (op == "==") return expected.HasValue && JsonEquals(o, expected.Value);
            if (op == "!=") return !expected.HasValue || !JsonEquals(o, expected.Value);

            if (TryNum(o, out var av) && expected.HasValue && TryNum(expected.Value, out var bv))
            {
                switch (op)
                {
                    case "<": return av < bv;
                    case "<=": return av <= bv;
                    case ">": return av > bv;
                    case ">=": return av >= bv;
                    case "approx": return Math.Abs(av - bv) <= Math.Abs(tolerance ?? 1e-3);
                }
            }
            return false;
        }

        private static bool IsTruthy(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.True: return true;
                case JsonValueKind.False: case JsonValueKind.Null: return false;
                case JsonValueKind.Number: return e.TryGetDouble(out var d) && d != 0;
                case JsonValueKind.String:
                    var s = e.GetString();
                    return !string.IsNullOrEmpty(s)
                        && !s.Equals("false", StringComparison.OrdinalIgnoreCase) && s != "0";
                default: return true; // object/array present
            }
        }

        private static bool TryNum(JsonElement e, out double d)
        {
            if (e.ValueKind == JsonValueKind.Number) return e.TryGetDouble(out d);
            // Float, not Any: Any allows thousands separators, so "0,5" — a value formatted in a comma-decimal culture —
            // read as 5 and an assertion on 0.5 failed, or passed, on the wrong number.
            if (e.ValueKind == JsonValueKind.String
                && double.TryParse(e.GetString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out d))
                return true;
            d = 0;
            return false;
        }

        private static bool JsonEquals(JsonElement a, JsonElement b)
        {
            if (TryNum(a, out var an) && TryNum(b, out var bn)) return Math.Abs(an - bn) < 1e-9;
            if ((a.ValueKind == JsonValueKind.True || a.ValueKind == JsonValueKind.False)
                && (b.ValueKind == JsonValueKind.True || b.ValueKind == JsonValueKind.False))
                return a.GetBoolean() == b.GetBoolean();
            return string.Equals(
                a.ValueKind == JsonValueKind.String ? a.GetString() : a.GetRawText(),
                b.ValueKind == JsonValueKind.String ? b.GetString() : b.GetRawText(),
                StringComparison.Ordinal);
        }

        // One-call acceptance harness: enter play, run a timed timeline (input/wait/capture/
        // assert/sample) server-side so input lands at a precise moment relative to observation,
        // check final criteria, exit — returns ONE verdict + a motion strip + structured evidence.
        private async Task<ToolResult> HandlePlaytest(JsonElement? args, CancellationToken ct)
        {
            var a = args ?? default;
            bool hasArgs = a.ValueKind == JsonValueKind.Object;
            bool doEnter = ReadBool(a, "enter", true);
            bool doExit = ReadBool(a, "exit", true);
            if (hasArgs && ValidatePlaytestSteps(a) is { } invalid)
                return ToolResult.Error($"playtest: {invalid}"); // before play starts: nothing to undo

            var content = new List<ContentItem>();
            var log = new System.Text.StringBuilder();
            var assertionReports = new List<object>();
            var samplesLog = new List<object>();
            bool overallPass = true;
            var sw = System.Diagnostics.Stopwatch.StartNew();

            if (doEnter)
            {
                var r = await HandlePlayTransition(IpcConstants.Methods.EnterPlay, "enter play mode", ct);
                if (r.IsError)
                    return ToolResult.Error($"playtest: enter_play failed: {(r.Content.Count > 0 ? r.Content[0].Text : "")}");
                log.AppendLine($"[{sw.Elapsed.TotalSeconds:0.0}s] enter_play ok");
            }

            bool exited = false;
            try
            {
                await RunPlaytestTimeline(a, hasArgs, content, log, assertionReports, samplesLog, sw,
                                          pass => overallPass &= pass, ct);
                if (doExit)
                {
                    var r = await HandlePlayTransition(IpcConstants.Methods.ExitPlay, "exit play mode", ct);
                    exited = true;
                    log.AppendLine($"[{sw.Elapsed.TotalSeconds:0.0}s] exit_play {(r.IsError ? "ERROR" : "ok")}");
                }
            }
            finally
            {
                // A step that threw, or a cancelled call, must not leave the game running with a
                // key held down at OS level: the next tool call would find both, and so would the
                // user's own keyboard. Its own deadline, since the call's token may be the one
                // that fired.
                if (doExit && !exited)
                {
                    try
                    {
                        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        await HandlePlayTransition(IpcConstants.Methods.ExitPlay, "exit play mode", cleanup.Token);
                    }
                    catch { /* best effort: the original failure is the one worth reporting */ }
                }
                try { PlatformInput.Current?.ReleaseAll(); } catch { /* best effort */ }
            }

            var verdict = new
            {
                verdict = overallPass ? "PASS" : "FAIL",
                elapsedS = Math.Round(sw.Elapsed.TotalSeconds, 1),
                assertions = assertionReports,
                samples = samplesLog,
            };
            var summary = $"playtest {(overallPass ? "PASSED" : "FAILED")} ({sw.Elapsed.TotalSeconds:0.#}s)\n\n" +
                          "TIMELINE:\n" + log + "\nRESULT:\n" +
                          JsonSerializer.Serialize(verdict, _jsonOptions);
            content.Insert(0, ContentItem.FromText(summary));
            return new ToolResult { Content = content };
        }

        // The steps and the final criteria of a playtest, between its enter_play and exit_play.
        private async Task RunPlaytestTimeline(
            JsonElement a, bool hasArgs, List<ContentItem> content, System.Text.StringBuilder log,
            List<object> assertionReports, List<object> samplesLog, System.Diagnostics.Stopwatch sw,
            Action<bool> record, CancellationToken ct)
        {
            if (hasArgs && a.TryGetProperty("steps", out var steps) && steps.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (var step in steps.EnumerateArray())
                {
                    if (step.ValueKind != JsonValueKind.Object) continue;
                    idx++;
                    ct.ThrowIfCancellationRequested();

                    if (step.TryGetProperty("wait_ms", out var w) && w.ValueKind == JsonValueKind.Number)
                    {
                        var ms = Math.Max(0, Math.Min(10_000, (int)w.GetDouble()));
                        await Task.Delay(ms, ct).ConfigureAwait(false);
                        log.AppendLine($"[{sw.Elapsed.TotalSeconds:0.0}s] wait {ms}ms");
                    }
                    else if (step.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object)
                    {
                        var r = await HandleSendInput(input, ct);
                        var rt = r.Content.Count > 0 ? r.Content[0].Text : "";
                        log.AppendLine($"[{sw.Elapsed.TotalSeconds:0.0}s] input -> {(r.IsError ? "ERROR: " : "")}{Truncate(rt, 100)}");
                        // An input that did not land means the run did not test what it describes: not a PASS.
                        if (r.IsError) record(false);
                    }
                    else if (step.TryGetProperty("capture", out var cap))
                    {
                        JsonElement? capArgs = cap.ValueKind == JsonValueKind.Object ? cap : (JsonElement?)null;
                        // Routed like capture_sequence: a separate-window game (Godot, Stride) is
                        // photographed in its own window, or the frames show the editor while the
                        // input went to the game.
                        var capTitle = ReadString(capArgs, "window_title");
                        if (string.IsNullOrWhiteSpace(capTitle)) capTitle = _gameWindowTitle;
                        byte[]? jpeg; string? err;
                        if (string.IsNullOrWhiteSpace(capTitle))
                            (jpeg, err) = await CaptureFrameJpeg(capArgs, ct);
                        else if (await _consent.Refuse("Capturing the game window", ct) is { } capRefusal)
                            (jpeg, err) = (null, capRefusal);
                        else
                            (jpeg, err) = CaptureWindowJpeg(capTitle!);
                        if (jpeg != null)
                        {
                            content.Add(ContentItem.FromText($"frame @ {sw.Elapsed.TotalSeconds:0.0}s (step {idx})"));
                            content.Add(ContentItem.FromImage(Convert.ToBase64String(jpeg), "image/jpeg"));
                            log.AppendLine($"[{sw.Elapsed.TotalSeconds:0.0}s] capture ok");
                        }
                        else log.AppendLine($"[{sw.Elapsed.TotalSeconds:0.0}s] capture failed: {err}");
                    }
                    else if (step.TryGetProperty("assert", out var asserts) && asserts.ValueKind == JsonValueKind.Array)
                    {
                        var (pass, rep) = await RunAssertions(asserts, ReadDim(step, "timeout_ms", 0), ReadDim(step, "poll_ms", 200), ct);
                        record(pass);
                        assertionReports.Add(new { step = idx, at = Math.Round(sw.Elapsed.TotalSeconds, 1), passed = pass, assertions = rep });
                        log.AppendLine($"[{sw.Elapsed.TotalSeconds:0.0}s] assert -> {(pass ? "PASS" : "FAIL")}");
                    }
                    else if (step.TryGetProperty("sample", out var sam) && sam.ValueKind == JsonValueKind.Object)
                    {
                        var vals = await SampleProbes(sam, ct);
                        samplesLog.Add(new { step = idx, at = Math.Round(sw.Elapsed.TotalSeconds, 1), values = vals });
                        log.AppendLine($"[{sw.Elapsed.TotalSeconds:0.0}s] sample ({vals.Count})");
                    }
                }
            }

            if (hasArgs && a.TryGetProperty("criteria", out var crit) && crit.ValueKind == JsonValueKind.Array)
            {
                var (pass, rep) = await RunAssertions(crit, ReadDim(a, "criteria_timeout_ms", 0), 200, ct);
                record(pass);
                assertionReports.Add(new { step = "criteria", passed = pass, assertions = rep });
                log.AppendLine($"[{sw.Elapsed.TotalSeconds:0.0}s] criteria -> {(pass ? "PASS" : "FAIL")}");
            }
        }

        private static readonly string[] PlaytestActions = { "wait_ms", "input", "capture", "assert", "sample" };

        private static readonly string[] PlaytestModifiers = { "timeout_ms", "poll_ms", "label" };

        private const int MaxPlaytestCaptures = 8;

        /// <summary>
        /// The timeline read whole before play starts. A step with two actions ran only the first and dropped the other
        /// without a word ({"input":…, "wait_ms":300} lost its input), a misspelt key ({"wait":500}) was skipped, and
        /// any number of captures went back as images — each a few hundred KB of the caller's context.
        /// </summary>
        private static string? ValidatePlaytestSteps(JsonElement a)
        {
            if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("steps", out var steps)) return null;
            if (steps.ValueKind != JsonValueKind.Array) return "'steps' must be an array of step objects.";

            int idx = 0, captures = 0;
            foreach (var step in steps.EnumerateArray())
            {
                idx++;
                if (step.ValueKind != JsonValueKind.Object)
                    return $"Step {idx} is not an object. Each step is one of: {string.Join(", ", PlaytestActions)}.";
                var actions = new List<string>();
                foreach (var p in step.EnumerateObject())
                {
                    if (Array.IndexOf(PlaytestActions, p.Name) >= 0) actions.Add(p.Name);
                    else if (Array.IndexOf(PlaytestModifiers, p.Name) < 0)
                        return $"Step {idx} has an unknown key '{p.Name}'. A step is one of: {string.Join(", ", PlaytestActions)}" +
                               $" (assert also takes {string.Join(", ", PlaytestModifiers)}).";
                }
                if (actions.Count != 1)
                    return actions.Count == 0
                        ? $"Step {idx} has no action. A step is one of: {string.Join(", ", PlaytestActions)}."
                        : $"Step {idx} has {actions.Count} actions ({string.Join(", ", actions)}); give each its own step, in order.";
                if (actions[0] == "capture" && ++captures > MaxPlaytestCaptures)
                    return $"More than {MaxPlaytestCaptures} capture steps: each frame costs the caller's context. " +
                           "Use fewer, or capture_sequence for a burst.";
            }
            return null;
        }

        private static string Truncate(string? s, int n)
            => string.IsNullOrEmpty(s) ? "" : (s!.Length <= n ? s : s.Substring(0, n) + "…");
    }
}
