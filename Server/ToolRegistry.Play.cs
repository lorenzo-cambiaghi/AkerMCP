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
    /// <summary>Play Mode control.</summary>
    public partial class ToolRegistry
    {
        private void RegisterPlayTools()
        {
            // ---- Runtime loop: run the game, observe it, drive it ----

            Register("enter_play", ToolDocs.Describe("enter_play"),
                ParseSchema(@"{ ""type"": ""object"", ""properties"": {} }"),
                HandleEnterPlay);

            Register("exit_play", ToolDocs.Describe("exit_play"),
                ParseSchema(@"{ ""type"": ""object"", ""properties"": {} }"),
                HandleExitPlay);

            Register("set_play_pause", ToolDocs.Describe("set_play_pause"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""paused"": { ""type"": ""boolean"", ""description"": ""true = pause, false = resume (default: true)"" }
                    }
                }"),
                HandleSetPlayPause);

            Register("play_step", ToolDocs.Describe("play_step"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""frames"": { ""type"": ""integer"", ""description"": ""Frames to advance (default: 1)"" }
                    }
                }"),
                HandlePlayStep);

            Register("get_play_state", ToolDocs.Describe("get_play_state"),
                ParseSchema(@"{ ""type"": ""object"", ""properties"": {} }"),
                HandleGetPlayState,
                new ToolAnnotations { ReadOnlyHint = true });
        }

        // enter_play / exit_play can trigger a domain reload (Unity) that drops the IPC
        // connection mid-call — same as refresh_scripts. Treat a disconnect as the
        // transition succeeding: wait for the plugin to auto-restart, then report the
        // settled play state. On engines without a reload, the first forward already
        // returns the state.
        private Task<ToolResult> HandleEnterPlay(JsonElement? args, CancellationToken ct)
            => HandlePlayTransition(IpcConstants.Methods.EnterPlay, "enter play mode", ct);

        private Task<ToolResult> HandleExitPlay(JsonElement? args, CancellationToken ct)
            => HandlePlayTransition(IpcConstants.Methods.ExitPlay, "exit play mode", ct);

        private Task<ToolResult> HandleGetPlayState(JsonElement? args, CancellationToken ct)
            => _engine.ForwardToolCall(IpcConstants.Methods.GetPlayState, args, ct);

        private Task<ToolResult> HandleSetPlayPause(JsonElement? args, CancellationToken ct)
            => _engine.ForwardToolCall(IpcConstants.Methods.SetPlayPause, args, ct);

        // Frames come in real time: on a slow page 600 of them take longer than the default wait, which grows with them
        // (a tenth of a second a frame, past the engine's own wait).
        private Task<ToolResult> HandlePlayStep(JsonElement? args, CancellationToken ct)
        {
            int frames = args is JsonElement a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("frames", out var f)
                         && f.TryGetInt32(out var n) ? Math.Clamp(n, 1, 600) : 1;
            return _engine.ForwardToolCall(IpcConstants.Methods.PlayStep, args, ct, timeoutMs: _engine.DefaultRequestTimeoutMs + frames * 100);
        }
    }
}
