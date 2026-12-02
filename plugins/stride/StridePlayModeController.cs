#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AkerMcp.Client;
using AkerMcp.Shared.Abstraction;
using Stride.Core;
using Stride.Core.Assets;
using Stride.Core.Assets.Editor.ViewModel;

namespace AkerMcp.StrideAdapter
{
    /// <summary>
    /// Stride play control: the game, built and run as Game Studio's Play button runs it, as a process of its own.
    /// enter_play builds the solution's Windows executable project (Debug, as Game Studio does) and starts what it built;
    /// get_play_state reports the process and its window's title, which the server then sends capture_sequence and
    /// send_input to; exit_play closes the window, and ends the process tree if the game does not close within five
    /// seconds. Pause and step are not here: Game Studio has no channel into the running game.
    /// <para>
    /// Called on Game Studio's WPF thread. The build waits pumping the dispatcher (<see cref="StrideUiWait"/>), so the
    /// editor keeps painting for the seconds it takes.
    /// </para>
    /// </summary>
    public sealed class StridePlayModeController : IPlayModeController
    {
        private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan WindowTimeout = TimeSpan.FromSeconds(20);

        private readonly SessionViewModel _session;
        private Process? _game;
        private DateTime _startedUtc;

        public StridePlayModeController(SessionViewModel session) => _session = session;

        private bool Running
        {
            get
            {
                if (_game == null) return false;
                try { return !_game.HasExited; }
                catch (InvalidOperationException) { return false; }
            }
        }

        public PlayState GetState()
        {
            if (!Running)
            {
                ForgetGame();
                return new PlayState { IsPlaying = false };
            }
            _game!.Refresh();
            return new PlayState
            {
                IsPlaying = true,
                Time = (DateTime.UtcNow - _startedUtc).TotalSeconds,
                ProcessId = _game.Id,
                WindowTitle = string.IsNullOrEmpty(_game.MainWindowTitle) ? null : _game.MainWindowTitle,
                Note = "The game runs as its own process: send_input and capture_sequence go to its window."
            };
        }

        // The waits below pump Game Studio's dispatcher (StrideUiWait), and a request queued there runs inside them: a
        // second enter_play started a second build and a second game, an exit_play disposed the game EnterPlay was still
        // waiting on. One enter or exit at a time; the other is told so.
        private bool _busy;

        private PlayState Busy() => new PlayState
        {
            IsPlaying = Running,
            Error = "enter_play is still building or starting the game (or exit_play closing it): ask again when it is done."
        };

        public PlayState EnterPlay()
        {
            if (_busy) return Busy();
            _busy = true;
            try { return Enter(); }
            finally { _busy = false; }
        }

        private PlayState Enter()
        {
            if (Running) return GetState();

            var project = _session.LocalPackages.OfType<ProjectViewModel>()
                .FirstOrDefault(p => p.Type == ProjectType.Executable && p.Platform == PlatformType.Windows);
            var csproj = project?.ProjectPath?.ToOSPath();
            if (string.IsNullOrEmpty(csproj))
                return new PlayState { Error = "This solution has no Windows executable project to run (the '<Game>.Windows' project Game Studio creates)." };

            var build = StrideProcessRunner.RunAsync("dotnet", new[] { "build", csproj!, "-c", "Debug", "--nologo" },
                Path.GetDirectoryName(csproj)!, BuildTimeout);
            if (!StrideUiWait.Wait(build, BuildTimeout + TimeSpan.FromSeconds(30)))
                return new PlayState { Error = "The game's build did not finish in time." };
            var run = build.GetAwaiter().GetResult();
            if (run.TimedOut || run.ExitCode != 0)
            {
                var errors = MsBuildDiagnostics.Parse(run.StdOut, run.StdErr).Where(d => d.IsError).Take(5)
                    .Select(d => d.Line > 0 ? $"{d.Origin}({d.Line}): {d.Text}" : $"{d.Origin}: {d.Text}").ToList();
                if (errors.Count == 0) errors.AddRange(MsBuildDiagnostics.FallbackLines(run));
                return new PlayState { Error = "The game did not build:\n" + string.Join("\n", errors) };
            }

            var exe = BuiltExecutable(run.StdOut, Path.GetFileNameWithoutExtension(csproj!));
            if (exe == null)
                return new PlayState { Error = $"Built, but no executable of {Path.GetFileNameWithoutExtension(csproj)} was found in the build's output." };

            var start = new ProcessStartInfo(exe) { WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false };
            StrideProcessRunner.DropOurStartupHook(start);
            _game = Process.Start(start);
            _startedUtc = DateTime.UtcNow;
            if (_game == null) return new PlayState { Error = $"{exe} did not start." };

            // Its window, for the server to send input and captures to: up to twenty seconds while the game loads.
            var until = DateTime.UtcNow + WindowTimeout;
            while (DateTime.UtcNow < until && Running)
            {
                _game.Refresh();
                if (_game.MainWindowHandle != IntPtr.Zero && !string.IsNullOrEmpty(_game.MainWindowTitle)) break;
                StrideUiWait.Wait(System.Threading.Tasks.Task.Delay(100), TimeSpan.FromSeconds(1));
            }
            if (!Running)
                return new PlayState { Error = $"{Path.GetFileName(exe)} started and exited at once (exit code {SafeExitCode()})." };
            return GetState();
        }

        /// <summary>
        /// The executable the build wrote, from MSBuild's "Project -> path.dll" line for this project: Stride puts it
        /// under Bin\Windows\Debug, with or without a runtime folder, next to an .exe of the same name.
        /// </summary>
        internal static string? BuiltExecutable(string buildOutput, string projectName)
        {
            foreach (var dll in BuildOutput.AssembliesOf(buildOutput, projectName))
            {
                var exe = Path.ChangeExtension(dll, ".exe");
                if (File.Exists(exe)) return exe;
            }
            return null;
        }

        public PlayState ExitPlay()
        {
            if (_busy) return Busy();
            _busy = true;
            try { return Exit(); }
            finally { _busy = false; }
        }

        private PlayState Exit()
        {
            if (Running)
            {
                var game = _game!;
                try { game.CloseMainWindow(); } catch (InvalidOperationException) { /* exited meanwhile */ }
                var closed = StrideUiWait.Wait(game.WaitForExitAsync(), TimeSpan.FromSeconds(5));
                if (!closed)
                {
                    try { game.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* exited meanwhile */ }
                    StrideUiWait.Wait(game.WaitForExitAsync(), TimeSpan.FromSeconds(5));
                }
            }
            ForgetGame();
            return new PlayState { IsPlaying = false };
        }

        private const string NoChannel =
            "Stride runs the game as its own process, and Game Studio has no channel into it to pause or step it. " +
            "Drive it with send_input and look at it with capture_sequence, or exit_play and enter_play again.";

        public PlayState SetPaused(bool paused) => Unsupported();
        public PlayState Step(int frames) => Unsupported();

        private PlayState Unsupported()
        {
            var state = GetState();
            state.Supported = false;
            state.Error = NoChannel;
            return state;
        }

        private void ForgetGame()
        {
            _game?.Dispose();
            _game = null;
        }

        private int SafeExitCode()
        {
            try { return _game?.ExitCode ?? -1; } catch (InvalidOperationException) { return -1; }
        }
    }
}
