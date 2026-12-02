#if TOOLS
#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using AkerMcp.Shared.Abstraction;

namespace AkerMcp.GodotAdapter
{
    /// <summary>
    /// Godot play control. Running a scene launches the game in a process of its own (embedded in the Game view, or a
    /// window of its own); the editor starts and stops it through EditorInterface, and pauses and steps it through the
    /// debugger connection (<see cref="GodotDebuggerBridge"/>): the Game view's suspend and next-frame, which freeze the
    /// game's processing and physics and let one frame through at a time.
    /// <para>
    /// Start, stop and the state are dispatched to the main thread; pause and step are called off it
    /// (<see cref="IAsyncPlayModeController"/>), because the game answers through the main thread.
    /// </para>
    /// </summary>
    public sealed class GodotPlayModeController : IPlayModeController, IAsyncPlayModeController
    {
        private readonly IMainThreadDispatcher _main;

        public GodotPlayModeController(IMainThreadDispatcher main) => _main = main;

        public PlayState GetState()
        {
            bool playing = EditorInterface.Singleton.IsPlayingScene();
            var (_, atBreakpoint, suspended) = GodotDebuggerBridge.Current?.Status() ?? (false, false, false);
            return new PlayState
            {
                IsPlaying = playing,
                IsPaused = playing && (suspended || atBreakpoint),
                WindowTitle = playing ? GameWindowTitle() : null,
                Note = !playing ? null
                    : atBreakpoint ? "The game stands at a breakpoint in the debugger; it runs again when continued there."
                    : suspended ? "Suspended (the Game view's suspend): play_step runs it a frame at a time, set_play_pause false resumes it."
                    : null
            };
        }

        public PlayState EnterPlay()
        {
            EditorInterface.Singleton.PlayCurrentScene();
            // Report the REAL state: PlayCurrentScene runs the currently edited scene, and starts
            // nothing if no runnable scene is open — IsPlayingScene() reflects that synchronously.
            bool playing = EditorInterface.Singleton.IsPlayingScene();
            return new PlayState
            {
                IsPlaying = playing,
                // The game window title (= project name) so the server can auto-route
                // capture_sequence/send_input to it — no manual window_title needed.
                WindowTitle = playing ? GameWindowTitle() : null,
                Error = playing ? null : "Nothing started — is a runnable scene currently open/edited?",
                Note = playing
                    ? "The game runs in a process of its own. take_screenshot view 'game' is its own frame; set_play_pause and play_step freeze and step it."
                    : null
            };
        }

        // The running game's window title: the project name, and " (DEBUG)" after it, which
        // Godot 4 appends to every run from a debug build — the editor's own included. The bare
        // name is not enough: the editor's title ("main.tscn - Name - Godot Engine") contains it
        // too, and a title search that meets the editor first sends the game's input there.
        private static string? GameWindowTitle()
        {
            try
            {
                var name = ProjectSettings.GetSetting("application/config/name").AsString();
                return string.IsNullOrWhiteSpace(name) ? null : $"{name} (DEBUG)";
            }
            catch { return null; }
        }

        public PlayState ExitPlay()
        {
            EditorInterface.Singleton.StopPlayingScene();
            return new PlayState { IsPlaying = false };
        }

        public async Task<PlayState> SetPausedAsync(bool paused, CancellationToken ct)
        {
            var bridge = GodotDebuggerBridge.Current;
            // The fallback reads EditorInterface: on the main thread, not on the request's.
            if (bridge == null) return await _main.RunOnMainThread(() => SetPaused(paused), ct).ConfigureAwait(false);
            var refusal = await RefusalAsync(bridge, ct).ConfigureAwait(false);
            if (refusal != null) return refusal;
            await bridge.SetSuspendedAsync(_main, paused, ct).ConfigureAwait(false);
            return await _main.RunOnMainThread(GetState, ct).ConfigureAwait(false);
        }

        public async Task<PlayState> StepAsync(int frames, CancellationToken ct)
        {
            var bridge = GodotDebuggerBridge.Current;
            if (bridge == null) return await _main.RunOnMainThread(() => Step(frames), ct).ConfigureAwait(false);
            var refusal = await RefusalAsync(bridge, ct).ConfigureAwait(false);
            if (refusal != null) return refusal;
            frames = Math.Max(1, frames);
            // A step is of a frozen game: one running is suspended first, as the Game view's next-frame needs.
            var (_, _, suspended) = await _main.RunOnMainThread(bridge.Status, ct).ConfigureAwait(false);
            if (!suspended) await bridge.SetSuspendedAsync(_main, true, ct).ConfigureAwait(false);
            await bridge.StepAsync(_main, frames, ct).ConfigureAwait(false);
            var state = await _main.RunOnMainThread(GetState, ct).ConfigureAwait(false);
            if (!GodotDebuggerBridge.AnswersWithIds)
                state.Note = $"Godot before 4.5 answers no request a step can wait on: each of the {frames} frame(s) was given 100 ms, not confirmed.";
            return state;
        }

        // Nothing to pause without a game, and a game at a breakpoint answers nothing until it is continued.
        private async Task<PlayState?> RefusalAsync(GodotDebuggerBridge bridge, CancellationToken ct)
        {
            var (running, atBreakpoint, _) = await _main.RunOnMainThread(bridge.Status, ct).ConfigureAwait(false);
            if (!running)
                return new PlayState { IsPlaying = false, Error = "No game is running: enter_play first." };
            if (atBreakpoint)
                return new PlayState
                {
                    IsPlaying = true, IsPaused = true,
                    Error = "The game stands at a breakpoint in the debugger: it answers nothing until it is continued there."
                };
            return null;
        }

        // Without the debugger bridge (it is registered by the editor plugin): nothing to reach the game with.
        public PlayState SetPaused(bool paused) => new PlayState
        {
            Supported = false,
            IsPlaying = EditorInterface.Singleton.IsPlayingScene(),
            Error = "The debugger bridge is not registered: the AkerMcp editor plugin is not enabled."
        };

        public PlayState Step(int frames) => SetPaused(true);
    }
}
#endif
