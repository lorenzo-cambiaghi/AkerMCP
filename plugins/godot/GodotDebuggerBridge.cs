#if TOOLS
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using AkerMcp.Shared.Abstraction;
using GArray = Godot.Collections.Array;
using LogLevel = AkerMcp.Shared.Abstraction.LogLevel;

namespace AkerMcp.GodotAdapter
{
    /// <summary>
    /// The running game, reached through the editor's debugger. Godot runs the game in a process of its own; the editor
    /// talks to it over the debugger connection, with the messages its Game view uses (<c>scene:suspend_changed</c>,
    /// <c>scene:next_frame</c>, <c>scene:rq_screenshot</c>), and this plugin sends the same ones. The game's answers and
    /// its console come back on the editor's main thread: <see cref="_Capture"/> and the debugger's signals.
    /// <para>
    /// Every method here that waits for the game is called off the main thread (through
    /// <see cref="IAsyncPlayModeController"/> and <see cref="IAsyncScreenCapture"/>) and dispatches its sends to it:
    /// waiting on the main thread for an answer that arrives on the main thread would hold the editor for ever.
    /// </para>
    /// </summary>
    [Tool]
    public partial class GodotDebuggerBridge : EditorDebuggerPlugin
    {
        /// <summary>The bridge the editor plugin registered, or null outside its life.</summary>
        public static GodotDebuggerBridge? Current { get; private set; }

        // Screenshot ids of our own, far above the Game view's (it counts from 0): both plugins receive every answer, and
        // each keeps only its own.
        private const long FirstShotId = 1L << 40;
        private static long _nextShotId = FirstShotId;
        private volatile bool _uninstalled;
        private readonly Dictionary<long, TaskCompletionSource<string?>> _shots = new();
        private readonly HashSet<int> _suspended = new();
        private readonly HashSet<ulong> _consoles = new();

        public static void Install(EditorPlugin owner)
        {
            var bridge = new GodotDebuggerBridge();
            owner.AddDebuggerPlugin(bridge);
            Current = bridge;
        }

        public static void Uninstall(EditorPlugin owner)
        {
            var bridge = Current;
            Current = null;
            if (bridge == null) return;
            // Its sessions outlive it: connected still, they called it at the next run, and it attached the game's console
            // to a bridge no longer installed, next to the new one's.
            bridge._uninstalled = true;
            bridge.DisconnectSessions();
            bridge.DetachConsoles();
            owner.RemoveDebuggerPlugin(bridge);
            lock (bridge._shots)
            {
                foreach (var waiter in bridge._shots.Values) waiter.TrySetResult(null);
                bridge._shots.Clear();
            }
        }

        // ---- sessions ----------------------------------------------------------------------------------------------

        public override void _SetupSession(int sessionId)
        {
            var session = GetSession(sessionId);
            if (session == null) return;
            // Callables bound to this object, not lambdas: Godot drops them with it, and a C# assembly reload (every
            // rebuild) frees it; a lambda would outlive its assembly.
            session.Connect(EditorDebuggerSession.SignalName.Started, new Callable(this, MethodName.OnSessionChanged));
            session.Connect(EditorDebuggerSession.SignalName.Stopped, new Callable(this, MethodName.OnSessionChanged));
            AttachConsoles();
        }

        private void DisconnectSessions()
        {
            var changed = new Callable(this, MethodName.OnSessionChanged);
            var sessions = GetSessions();
            for (int i = 0; i < sessions.Count; i++)
            {
                if (sessions[i].As<EditorDebuggerSession>() is not { } s) continue;
                if (s.IsConnected(EditorDebuggerSession.SignalName.Started, changed)) s.Disconnect(EditorDebuggerSession.SignalName.Started, changed);
                if (s.IsConnected(EditorDebuggerSession.SignalName.Stopped, changed)) s.Disconnect(EditorDebuggerSession.SignalName.Stopped, changed);
            }
        }

        // A run that stopped is no longer anything's to step, and the next one starts unsuspended (its session stopped
        // before it started again).
        private void OnSessionChanged()
        {
            if (_uninstalled) return;
            lock (_suspended) _suspended.RemoveWhere(id => GetSession(id)?.IsActive() != true);
            AttachConsoles();
        }

        /// <summary>The ids of the sessions with a game connected. Main thread.</summary>
        private List<int> ActiveSessions()
        {
            var ids = new List<int>();
            var sessions = GetSessions();
            for (int i = 0; i < sessions.Count; i++)
                if (sessions[i].As<EditorDebuggerSession>() is { } s && s.IsActive()) ids.Add(i);
            return ids;
        }

        /// <summary>Whether a game is connected, and whether it stands at a breakpoint (it then answers nothing). Main thread.</summary>
        public (bool running, bool atBreakpoint, bool suspended) Status()
        {
            var active = ActiveSessions();
            bool breaked = active.Any(id => GetSession(id)?.IsBreaked() == true);
            bool suspended;
            lock (_suspended) suspended = active.Count > 0 && active.All(_suspended.Contains);
            return (active.Count > 0, breaked, suspended);
        }

        // ---- the game's answers --------------------------------------------------------------------------------------

        public override bool _HasCapture(string capture) => capture == "game_view";

        public override bool _Capture(string message, GArray data, int sessionId)
        {
            if (message != "game_view:get_screenshot" || data.Count != 4) return false;
            long id = data[0].AsInt64();
            string path = data[3].AsString();
            if (id < FirstShotId) return false; // the Game view's own: it counts from 0
            TaskCompletionSource<string?>? waiter;
            lock (_shots) _shots.Remove(id, out waiter);
            // Ours, and nobody waits for it (it came after its 10 s, or its request was cancelled): its file was left in
            // the temp folder, one PNG a late answer.
            if (waiter == null || !waiter.TrySetResult(path)) TryDelete(path);
            return true;
        }

        // ---- what the controller and the capture ask ----------------------------------------------------------------

        /// <summary>Suspends or resumes every running game (the Game view's suspend), and waits until each has taken it.</summary>
        public async Task<bool> SetSuspendedAsync(IMainThreadDispatcher main, bool suspended, CancellationToken ct)
        {
            var sessions = await main.RunOnMainThread(() =>
            {
                var active = ActiveSessions();
                foreach (var id in active)
                {
                    GetSession(id).SendMessage("scene:suspend_changed", new GArray { suspended });
                    lock (_suspended) { if (suspended) _suspended.Add(id); else _suspended.Remove(id); }
                }
                return active;
            }, ct).ConfigureAwait(false);
            if (sessions.Count == 0) return false;
            await BarrierAsync(main, sessions, ct).ConfigureAwait(false);
            return true;
        }

        /// <summary>
        /// Advances every suspended game by <paramref name="frames"/> frames, one at a time: the game lets one frame run
        /// and suspends itself again after drawing it, and a next_frame that arrives before that is dropped.
        /// <para>
        /// The game reads its debugger messages once a frame, after drawing, and a batch at a time: what arrives while it
        /// reads waits for the next frame's read. Each next_frame goes with a request in the same send, so both are read
        /// together and the answer comes before the frame runs; the next next_frame, sent after that answer, is read only
        /// after the frame was drawn. One more request at the end is answered by a read after the last frame was drawn,
        /// and the game sends its console before reading: when the step returns, the frames have run and their output is in.
        /// </para>
        /// </summary>
        public async Task StepAsync(IMainThreadDispatcher main, int frames, CancellationToken ct)
        {
            var sessions = await main.RunOnMainThread(ActiveSessions, ct).ConfigureAwait(false);
            if (sessions.Count == 0) return;
            for (int i = 0; i < frames; i++)
                await BarrierAsync(main, sessions, ct, before: id => GetSession(id).SendMessage("scene:next_frame", new GArray())).ConfigureAwait(false);
            await BarrierAsync(main, sessions, ct).ConfigureAwait(false);
        }

        /// <summary>A frame the game takes of its own window, PNG bytes, or null when no game runs or it cannot (Godot 4.4).</summary>
        public async Task<byte[]?> CaptureGameAsync(IMainThreadDispatcher main, CancellationToken ct)
        {
            if (!CanAskForFrames) return null;
            var sessions = await main.RunOnMainThread(ActiveSessions, ct).ConfigureAwait(false);
            if (sessions.Count == 0) return null;
            var path = await AskForFrameAsync(main, sessions[0], ct).ConfigureAwait(false);
            if (path == null) return null;
            try { return System.IO.File.ReadAllBytes(path); }
            finally { TryDelete(path); }
        }

        /// <summary>Whether the game answers a request with an id (Godot 4.5+), which a step and a capture wait on.</summary>
        public static bool AnswersWithIds => CanAskForFrames;

        // scene:rq_screenshot arrived in Godot 4.5. Before it, the game answers nothing that could tell a step was done.
        private static bool CanAskForFrames
        {
            get
            {
                var v = Engine.GetVersionInfo();
                int major = v["major"].AsInt32(), minor = v["minor"].AsInt32();
                return major > 4 || (major == 4 && minor >= 5);
            }
        }

        /// <summary>
        /// Returns once every session has answered a request sent now, which it does from its next debugger poll: what was
        /// sent before it has been taken. The request is a screenshot with an id of ours (its file is deleted): the only
        /// message every Godot from 4.5 answers with an id. On 4.4, which has none, a fixed pause stands in.
        /// </summary>
        /// <param name="before">Sent to each session in the same dispatch as the request, so the game reads both at once.</param>
        private async Task BarrierAsync(IMainThreadDispatcher main, List<int> sessions, CancellationToken ct, Action<int>? before = null)
        {
            if (!CanAskForFrames)
            {
                if (before != null) await main.RunOnMainThread(() => { foreach (var id in sessions) if (GetSession(id)?.IsActive() == true) before(id); }, ct).ConfigureAwait(false);
                await Task.Delay(100, ct).ConfigureAwait(false);
                return;
            }
            var asks = sessions.Select(id => AskForFrameAsync(main, id, ct, before)).ToList();
            try { await Task.WhenAll(asks).ConfigureAwait(false); }
            finally
            {
                // The answers that came are deleted even when another session's failed (WhenAll then throws, and the
                // paths it would have returned were left in the temp folder).
                foreach (var ask in asks)
                    if (ask.Status == TaskStatus.RanToCompletion && ask.Result is { } path) TryDelete(path);
            }
        }

        private async Task<string?> AskForFrameAsync(IMainThreadDispatcher main, int sessionId, CancellationToken ct, Action<int>? before = null)
        {
            var waiter = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            long id = Interlocked.Increment(ref _nextShotId);
            lock (_shots) _shots[id] = waiter;
            try
            {
                bool sent = await main.RunOnMainThread(() =>
                {
                    var session = GetSession(sessionId);
                    if (session == null || !session.IsActive()) return false;
                    if (session.IsBreaked())
                        throw new InvalidOperationException("The game stands at a breakpoint: it answers nothing until it is continued.");
                    before?.Invoke(sessionId);
                    session.SendMessage("scene:rq_screenshot", new GArray { id });
                    return true;
                }, ct).ConfigureAwait(false);
                if (!sent) return null;
                Task done;
                using (var timer = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    done = await Task.WhenAny(waiter.Task, Task.Delay(TimeSpan.FromSeconds(10), timer.Token)).ConfigureAwait(false);
                    timer.Cancel(); // a step asks once a frame: each answer's ten seconds went on in a timer of its own
                }
                if (done != waiter.Task)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new TimeoutException("The game did not answer within 10 s (stopped, or stuck in a long frame).");
                }
                return await waiter.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_shots) _shots.Remove(id);
            }
        }

        private static void TryDelete(string path)
        {
            try { System.IO.File.Delete(path); } catch { /* the OS temp folder: left to it */ }
        }

        // ---- the game's console ----------------------------------------------------------------------------------------

        /// <summary>
        /// The game's prints and errors reach the editor as debugger messages, which the editor's ScriptEditorDebugger
        /// nodes (one per session) re-emit as signals: <c>output</c> for each printed line, <c>debug_data</c> for every
        /// message, errors included. get_console_logs then sees the running game, not only the editor. Main thread.
        /// </summary>
        private void AttachConsoles()
        {
            var root = EditorInterface.Singleton.GetBaseControl();
            foreach (var node in root.FindChildren("*", "ScriptEditorDebugger", true, false))
            {
                if (!_consoles.Add(node.GetInstanceId())) continue;
                node.Connect("output", new Callable(this, MethodName.OnGameOutput));
                node.Connect("debug_data", new Callable(this, MethodName.OnGameMessage));
            }
        }

        private void DetachConsoles()
        {
            foreach (var id in _consoles)
            {
                if (GodotObject.InstanceFromId(id) is not Node node || !IsInstanceValid(node)) continue;
                var output = new Callable(this, MethodName.OnGameOutput);
                var message = new Callable(this, MethodName.OnGameMessage);
                if (node.IsConnected("output", output)) node.Disconnect("output", output);
                if (node.IsConnected("debug_data", message)) node.Disconnect("debug_data", message);
            }
            _consoles.Clear();
        }

        // EditorLog's message types: 1 error, 3 warning; the rest (std, rich, editor) are information.
        private void OnGameOutput(string message, long type)
        {
            var level = type == 1 ? LogLevel.Error : type == 3 ? LogLevel.Warning : LogLevel.Info;
            GodotMcpPlugin.AppendToConsole(level, "[game] " + message.TrimEnd('\n', '\r'));
        }

        // An error is [hr, min, sec, msec, file, function, line, error, description, warning, ...callstack].
        private void OnGameMessage(string message, GArray data)
        {
            if (message != "error" || data.Count < 10) return;
            string file = data[4].AsString(), error = data[7].AsString(), description = data[8].AsString();
            long line = data[6].AsInt64();
            bool warning = data[9].AsBool();
            var text = string.IsNullOrEmpty(description) ? error : description;
            if (!string.IsNullOrEmpty(file)) text += $" ({file}:{line})";
            GodotMcpPlugin.AppendToConsole(warning ? LogLevel.Warning : LogLevel.Error, "[game] " + text);
        }
    }
}
#endif
