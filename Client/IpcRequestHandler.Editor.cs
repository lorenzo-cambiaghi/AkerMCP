using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Shared.Abstraction;
using AkerMcp.Shared.Ipc;
using AkerMcp.Shared.Protocol;
using AkerMcp.Shared.Reflection;
using AkerMcp.Shared.Serialization;

namespace AkerMcp.Client
{
    /// <summary>Editor requests: project info, compile, console, selection, execute and evaluate.</summary>
    public partial class IpcRequestHandler
    {
        private string HandleGetProjectInfo()
        {
            var lines = new List<string>
            {
                $"Engine: {_capabilities.EngineName} {_capabilities.EngineVersion}"
            };

            if (_editorContext != null)
            {
                lines.Add($"Project: {_editorContext.GetProjectPath()}");
                lines.Add($"Scene: {_editorContext.GetCurrentScenePath() ?? "(none)"}");
                lines.Add($"Mode: {(_editorContext.IsEditorMode ? "Editor" : "Runtime")}");
                if (_editorContext is IEditingStage stage && stage.CurrentStage is { } current)
                    lines.Add($"Editing: {current} (scene paths start at its root)");
            }

            return string.Join("\n", lines);
        }

        private string HandleGetRecentLogs()
        {
            if (_editorContext == null) return "(Editor context not available)";

            var logs = _editorContext.GetRecentLogs(50);
            return string.Join("\n", logs.Select(l =>
                $"[{l.Timestamp:HH:mm:ss}] [{l.Level}] {l.Message}"));
        }

        private string HandleGetEngineTypes()
        {
            return string.Join("\n", _capabilities.GetRegisteredTypeNames().Select(t => $"- {t}"));
        }

        private async Task<string> HandleRefreshScripts(IpcRequest request, CancellationToken ct)
        {
            if (_compilationSupport == null)
                return "{\"error\": \"Compilation support not available\"}";

            var args = ParseArgs(request);
            var waitForCompletion = !args.TryGetProperty("wait_for_completion", out var w) || w.GetBoolean();

            var before = await _dispatcher.RunOnMainThread(() =>
            {
                var status = _compilationSupport.GetCompilationStatus();
                _compilationSupport.RequestRecompile();
                return status;
            }, ct);

            if (!waitForCompletion)
                return "Recompilation requested (not waiting). Call get_compile_errors once the editor finishes.";

            // Compilation runs on the editor loop; poll from this background thread.
            // If the compile SUCCEEDS the engine does a domain reload and this
            // connection dies before a response can be sent — the MCP server detects
            // the drop, waits for reconnection and reports the outcome itself.
            // Completing this loop therefore means: errors (no reload happened),
            // or nothing to compile.
            var sawCompiling = false;
            var startGraceDeadline = DateTime.UtcNow.AddSeconds(10);
            var deadline = DateTime.UtcNow.AddSeconds(150);

            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                var status = await _dispatcher.RunOnMainThread(
                    () => _compilationSupport.GetCompilationStatus(), ct);

                if (status.IsCompiling)
                {
                    sawCompiling = true;
                    continue;
                }

                if (status.IsImporting)
                {
                    // Asset pipeline workers still importing; compilation may start
                    // only once they finish — keep the no-op grace window open.
                    startGraceDeadline = DateTime.UtcNow.AddSeconds(10);
                    continue;
                }

                if (sawCompiling || status.LastCompileTime != before.LastCompileTime)
                    break; // a compile ran and finished without a domain reload

                if (DateTime.UtcNow > startGraceDeadline)
                    return "No script changes detected — nothing to compile. Compile state unchanged since " +
                           $"{before.LastCompileTime} ({(before.LastCompileSucceeded ? "SUCCESS" : "FAILED")}, " +
                           $"{before.ErrorCount} errors, {before.WarningCount} warnings).";
            }

            return await _dispatcher.RunOnMainThread(
                () => BuildCompileReport(_compilationSupport, errorsOnly: false), ct);
        }

        private static string BuildCompileReport(ICompilationSupport compilationSupport, bool errorsOnly)
        {
            const int maxWarnings = 10;

            var status = compilationSupport.GetCompilationStatus();
            var messages = compilationSupport.GetCompileMessages().ToList();
            var errors = messages.Where(m => m.Type == CompileMessageType.Error).ToList();
            var warnings = messages.Where(m => m.Type == CompileMessageType.Warning).ToList();

            // "never" is what the three adapters report when no compile ran since the plugin started (Unity reconciles a
            // project that already failed before it loaded, and says so). Printed as "SUCCEEDED at never" it read as a
            // verdict on a compile that did not happen.
            var header = string.Equals(status.LastCompileTime, "never", StringComparison.Ordinal)
                ? "No compile since the plugin started"
                : $"Compilation {(status.LastCompileSucceeded ? "SUCCEEDED" : "FAILED")} at {status.LastCompileTime}";

            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"{header}: {errors.Count} error(s), {warnings.Count} warning(s).");

            foreach (var err in errors)
                sb.AppendLine(FormatCompileMessage(err, "error"));

            if (!errorsOnly && warnings.Count > 0)
            {
                foreach (var warn in warnings.Take(maxWarnings))
                    sb.AppendLine(FormatCompileMessage(warn, "warning"));
                if (warnings.Count > maxWarnings)
                    sb.AppendLine($"(+{warnings.Count - maxWarnings} more warnings)");
            }

            return sb.ToString().TrimEnd();
        }

        private static string FormatCompileMessage(CompileMessage m, string severity)
        {
            // Unity's CompilerMessage.message usually already embeds
            // "file(line,col): severity CSxxxx:" — don't print the location twice.
            if (!string.IsNullOrEmpty(m.File) &&
                m.Message.StartsWith(m.File, StringComparison.OrdinalIgnoreCase))
                return m.Message;
            return $"{m.File}({m.Line},{m.Column}): {severity}: {m.Message}";
        }

        private async Task<string> HandleGetCompileStatus(CancellationToken ct)
        {
            if (_compilationSupport == null)
                return "(Compilation support not available)";

            return await _dispatcher.RunOnMainThread(() =>
            {
                var status = _compilationSupport.GetCompilationStatus();
                return JsonSerializer.Serialize(status, _jsonOptions);
            }, ct);
        }

        private async Task<string> HandleGetCompileErrors(IpcRequest request, CancellationToken ct)
        {
            if (_compilationSupport == null)
                return "{\"error\": \"Compilation support not available\"}";

            var args = ParseArgs(request);
            var errorsOnly = args.TryGetProperty("errors_only", out var eo) && eo.GetBoolean();

            return await _dispatcher.RunOnMainThread(
                () => BuildCompileReport(_compilationSupport, errorsOnly), ct);
        }

        private string HandleGetConsoleLogs(IpcRequest request)
        {
            if (_editorContext == null) return "(Editor context not available)";

            var args = ParseArgs(request);
            var count = args.TryGetProperty("count", out var c) ? c.GetInt32() : 50;
            var levelFilter = args.TryGetProperty("level_filter", out var lf) ? lf.GetString() : "all";
            var search = args.TryGetProperty("search", out var s) ? s.GetString() : null;

            // An unknown level used to switch the level filter off without a word: "errors" answered every entry as a
            // match. A plural reads as its level; anything else is refused, naming the levels there are.
            var level = (levelFilter ?? "").Trim().ToLowerInvariant();
            if (level.EndsWith("s")) level = level.Substring(0, level.Length - 1);
            LogLevel? filterLevel = level switch
            {
                "" => null,
                "all" => null,
                "error" => LogLevel.Error,
                "warning" => LogLevel.Warning,
                "info" => LogLevel.Info,
                "debug" => LogLevel.Debug,
                _ => throw new ArgumentException($"Unknown level_filter '{levelFilter}': use error, warning, info, debug or all")
            };

            // Filter the WHOLE buffer, then keep the last `count` matches. Taking the last `count` entries first and
            // filtering afterwards answered "(No matching log entries)" for any warning older than `count` lines, which
            // made a filtered query look like proof that nothing had happened.
            var buffer = _editorContext.GetRecentLogs(int.MaxValue).ToList();
            IEnumerable<LogEntry> logs = buffer;

            if (filterLevel.HasValue)
                logs = logs.Where(l => l.Level == filterLevel.Value);

            if (!string.IsNullOrEmpty(search))
                logs = logs.Where(l => l.Message.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0);

            var entries = logs.TakeLast(Math.Max(0, count)).ToList();
            // An empty answer says how far back the search went: the engine keeps only its last few hundred entries,
            // and a bare "no matches" reads as "it never happened" even for a warning that has already scrolled out.
            if (entries.Count == 0)
                return buffer.Count == 0
                    ? "(No matching log entries: the console buffer is empty)"
                    : $"(No matching log entries in the last {buffer.Count} console entries, since {buffer[0].Timestamp:HH:mm:ss})";

            var sb = new System.Text.StringBuilder();
            foreach (var entry in entries)
            {
                sb.Append($"[{entry.Timestamp:HH:mm:ss}] [{entry.Level}] {entry.Message}");
                if (entry.Level == LogLevel.Error && !string.IsNullOrEmpty(entry.StackTrace))
                    sb.Append($"\n  Stack: {entry.StackTrace.Split('\n')[0]}");
                sb.AppendLine();
            }
            return sb.ToString();
        }

        private string HandleClearConsole()
        {
            return "Console state noted. (Logs are retained in buffer for AI access)";
        }

        private async Task<string> HandleSelectObject(IpcRequest request, CancellationToken ct)
        {
            if (_editorContext == null)
                return "{\"error\": \"Editor context not available\"}";

            var args = ParseArgs(request);
            var objectPath = args.GetProperty("object_path").GetString()!;

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.GetNode(objectPath);
                if (node == null)
                    return ErrorJson($"Object not found: {objectPath}");

                _editorContext.SetSelection(objectPath);

                var components = node.GetComponents().ToList();
                var compList = string.Join(", ", components.Select(c => c.Name));

                return JsonSerializer.Serialize(new
                {
                    selected = true,
                    path = node.Path,
                    name = node.Name,
                    components = components
                }, _jsonOptions);
            }, ct);
        }

        private async Task<string> HandleGetSelection(CancellationToken ct)
        {
            if (_editorContext == null)
                return "{\"error\": \"Editor context not available\"}";

            return await _dispatcher.RunOnMainThread(() =>
            {
                var selectedPath = _editorContext.GetSelectedObjectPath();
                if (selectedPath == null)
                    return "{\"selected\": false, \"message\": \"Nothing selected\"}";

                var node = _sceneGraph.GetNode(selectedPath);
                if (node == null)
                    return "{\"selected\": false, \"message\": \"Selection is not a scene object\"}";

                const int MaxSelectionProperties = 20; // context economy: a fat node would flood the reply
                var components = node.GetComponents().ToList();
                var all = node.GetProperties().ToList();
                var properties = ToWireValues(all.Take(MaxSelectionProperties).ToList());

                return JsonSerializer.Serialize(new
                {
                    selected = true,
                    path = node.Path,
                    name = node.Name,
                    type = node.TypeName,
                    components = components,
                    properties = properties,
                    // Silent truncation reads as "that is all there is" — say what was cut and how
                    // to reach it (the same courtesy the compile output pays its warnings).
                    truncatedProperties = all.Count > properties.Count
                        ? $"showing {properties.Count} of {all.Count} properties — read the rest by name with get_property, or use inspect"
                        : null,
                    childCount = node.Children.Count(),
                    childNames = ScenePaths.Segments(node.Children, c => c.Name)
                }, _jsonOptions);
            }, ct);
        }

        private async Task<string> HandleExecute(IpcRequest request, CancellationToken ct)
        {
            // The switch existed and nothing read it: a plugin that turned execute off still ran every script.
            if (!_config.EnableExecuteTool)
                throw new RequestFailure("Code execution is disabled by the editor plugin configuration.", "FORBIDDEN");

            if (_codeExecutor == null)
                return JsonSerializer.Serialize(new { success = false, error = "Code execution not available. Engine plugin does not provide an ICodeExecutor." }, _jsonOptions);

            var args = ParseArgs(request);
            var code = args.GetProperty("code").GetString()!;
            var timeoutMs = args.TryGetProperty("timeout_ms", out var t) ? t.GetInt32() : 5000;

            var result = await _codeExecutor.Execute(code, timeoutMs, ct);

            return JsonSerializer.Serialize(new
            {
                success = result.Success,
                returnValue = result.ReturnValue,
                output = string.IsNullOrEmpty(result.Output) ? null : result.Output,
                error = string.IsNullOrEmpty(result.Error) ? null : result.Error,
                elapsedMs = Math.Round(result.ElapsedMs, 1)
            }, _compactJsonOptions);
        }

        /// <summary>
        /// The probes of sample_state, assert_state and playtest on an engine whose execute is not C#: {"values":[{"value":
        /// ...} or {"error":"..."}, one per expression]}. Held back by the same switch as execute, since an expression
        /// can do what a script does.
        /// </summary>
        private async Task<string> HandleEvaluate(IpcRequest request, CancellationToken ct)
        {
            if (!_config.EnableExecuteTool)
                throw new RequestFailure("Code execution is disabled by the editor plugin configuration.", "FORBIDDEN");
            if (!(_codeExecutor is IExpressionEvaluator evaluator))
                throw new RequestFailure("This engine evaluates no expressions: it runs no code and declared no probes. Read it with get_property.",
                    IpcConstants.ErrorCodes.NotSupported);

            var args = ParseArgs(request);
            var expressions = args.TryGetProperty("expressions", out var e) && e.ValueKind == JsonValueKind.Array
                ? e.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : "").ToList()
                : new List<string>();
            var timeoutMs = args.TryGetProperty("timeout_ms", out var t) && t.TryGetInt32(out var ti) ? ti : 3000;

            var values = await evaluator.Evaluate(expressions, timeoutMs, ct);
            return JsonSerializer.Serialize(new
            {
                values = values.Select(v => v.Error != null
                    ? (object)new { error = v.Error }
                    : new { value = v.Value ?? JsonSerializer.SerializeToElement<object?>(null) }),
            }, _compactJsonOptions);
        }
    }
}
