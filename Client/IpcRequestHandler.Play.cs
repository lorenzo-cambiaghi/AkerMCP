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
    /// <summary>Play Mode control and input.</summary>
    public partial class IpcRequestHandler
    {
        // ---- Runtime loop: play control (IPlayModeController) ----

        private async Task<string> HandleGetPlayState(CancellationToken ct)
        {
            if (_playModeController == null) return PlayNotSupportedJson();
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_playModeController.GetState(), _compactJsonOptions), ct);
        }

        private async Task<string> HandleEnterPlay(CancellationToken ct)
        {
            if (_playModeController == null) return PlayNotSupportedJson();
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_playModeController.EnterPlay(), _compactJsonOptions), ct);
        }

        private async Task<string> HandleExitPlay(CancellationToken ct)
        {
            if (_playModeController == null) return PlayNotSupportedJson();
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_playModeController.ExitPlay(), _compactJsonOptions), ct);
        }

        private async Task<string> HandleSetPlayPause(IpcRequest request, CancellationToken ct)
        {
            if (_playModeController == null) return PlayNotSupportedJson();
            var args = ParseArgs(request);
            bool paused = !args.TryGetProperty("paused", out var p) || p.GetBoolean();
            // Off the main thread: a game in its own process answers through it (IAsyncPlayModeController).
            if (_playModeController is IAsyncPlayModeController asyncPlay)
                return JsonSerializer.Serialize(await asyncPlay.SetPausedAsync(paused, ct).ConfigureAwait(false), _compactJsonOptions);
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_playModeController.SetPaused(paused), _compactJsonOptions), ct);
        }

        private async Task<string> HandlePlayStep(IpcRequest request, CancellationToken ct)
        {
            if (_playModeController == null) return PlayNotSupportedJson();
            var args = ParseArgs(request);
            int frames = args.TryGetProperty("frames", out var f) && f.ValueKind == JsonValueKind.Number
                ? f.GetInt32() : 1;
            if (_playModeController is IAsyncPlayModeController asyncPlay)
                return JsonSerializer.Serialize(await asyncPlay.StepAsync(frames, ct).ConfigureAwait(false), _compactJsonOptions);
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_playModeController.Step(frames), _compactJsonOptions), ct);
        }

        private string PlayNotSupportedJson()
            => JsonSerializer.Serialize(new PlayState
            {
                Supported = false,
                Error = "Play mode control not available. Engine plugin does not provide an IPlayModeController."
            }, _compactJsonOptions);

        // ---- Runtime loop: input injection (IInputSimulator) ----
        // Returns InputResult JSON; Supported=false signals the server to try its
        // OS-level input fallback (mirrors the take_screenshot hybrid).

        private async Task<string> HandleSendInput(IpcRequest request, CancellationToken ct)
        {
            if (_inputSimulator == null)
                return JsonSerializer.Serialize(new InputResult
                {
                    Supported = false,
                    Error = "Engine plugin does not provide an IInputSimulator."
                }, _compactJsonOptions);

            var events = ParseInputEvents(ParseArgs(request));
            if (events.Count == 0)
                return JsonSerializer.Serialize(new InputResult
                {
                    Supported = true,
                    Success = false,
                    Error = "No input events supplied ('events' array is empty)."
                }, _compactJsonOptions);

            var result = await _dispatcher.RunOnMainThread(() => _inputSimulator.SendInput(events), ct);
            return JsonSerializer.Serialize(result, _compactJsonOptions);
        }

        private static List<InputEvent> ParseInputEvents(JsonElement args)
        {
            var list = new List<InputEvent>();
            if (!args.TryGetProperty("events", out var evs) || evs.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var e in evs.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                bool hasPressed = e.TryGetProperty("pressed", out var pr)
                                  && (pr.ValueKind == JsonValueKind.True || pr.ValueKind == JsonValueKind.False);
                var ev = new InputEvent
                {
                    Type = e.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? (t.GetString() ?? "key") : "key",
                    Key = e.TryGetProperty("key", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null,
                    Button = e.TryGetProperty("button", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString() : null,
                    Action = e.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null,
                    Pressed = !hasPressed || pr.GetBoolean(),
                    X = e.TryGetProperty("x", out var x) && x.ValueKind == JsonValueKind.Number ? x.GetDouble() : 0,
                    Y = e.TryGetProperty("y", out var y) && y.ValueKind == JsonValueKind.Number ? y.GetDouble() : 0,
                    HoldMs = e.TryGetProperty("hold_ms", out var h) && h.ValueKind == JsonValueKind.Number ? h.GetDouble() : 0,
                };
                // Neither 'pressed' nor 'hold_ms': a tap, as on the server's OS-level path. A bare
                // event used to be a press with no release, and the key stayed down in the game.
                bool pressable = ev.Type != "mouse_move" && ev.Type != "action";
                if (pressable && !hasPressed && ev.HoldMs <= 0) ev.HoldMs = 40;
                list.Add(ev);
            }
            return list;
        }
    }
}
