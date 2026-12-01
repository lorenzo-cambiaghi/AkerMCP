using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Client
{
    /// <summary>What a finished (or killed) external process left behind.</summary>
    public sealed class ProcessRunResult
    {
        public int ExitCode { get; set; } = -1;
        public string StdOut { get; set; } = "";
        public string StdErr { get; set; } = "";

        /// <summary>The process outlived its timeout and its whole tree was killed.</summary>
        public bool TimedOut { get; set; }
    }

    /// <summary>
    /// Runs one external process for an adapter: a Stride `dotnet build`, a headless Godot export. Moved here from the
    /// Stride adapter so Godot's export runs the same way instead of through OS.Execute, which blocked the editor's main
    /// thread for the whole export and could not be stopped.
    /// <para>
    /// Both streams are drained concurrently (reading one to the end, then the other, deadlocked a process that filled
    /// the second pipe), the timeout is real, and on expiry or cancellation the whole tree is killed. Arguments go
    /// through <see cref="ProcessStartInfo.ArgumentList"/>: a quoted command line breaks on a path ending in '\', which
    /// escapes the closing quote.
    /// </para>
    /// </summary>
    public static class ProcessRunner
    {
        // After the process exits, how long to wait for the pipes to close. A grandchild that inherited them (a build
        // server) can keep them open long after the build.
        private static readonly TimeSpan DrainGrace = TimeSpan.FromSeconds(3);

        /// <param name="configure">Last changes to the start info (an adapter's own environment variables).</param>
        /// <exception cref="OperationCanceledException">
        /// <paramref name="ct"/> was cancelled; the process tree has been killed by then.
        /// </exception>
        public static async Task<ProcessRunResult> RunAsync(
            string fileName, IEnumerable<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct = default, Action<ProcessStartInfo>? configure = null)
        {
            var psi = new ProcessStartInfo(fileName)
            {
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var a in arguments) psi.ArgumentList.Add(a);
            configure?.Invoke(psi);

            using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            var exited = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            proc.Exited += (_, __) => exited.TrySetResult(true);

            if (!proc.Start())
                throw new InvalidOperationException($"Failed to start '{fileName}'.");

            var stdout = new StringBuilder();
            var stderr = new StringBuilder();
            var pumps = Task.WhenAll(Pump(proc.StandardOutput, stdout), Pump(proc.StandardError, stderr));

            bool timedOut = false;
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                limit.CancelAfter(timeout);
                // Wait on the exit itself, not on the pipes closing (see DrainGrace).
                var cancelled = Task.Delay(Timeout.Infinite, limit.Token);
                if (proc.HasExited) exited.TrySetResult(true);
                if (await Task.WhenAny(exited.Task, cancelled).ConfigureAwait(false) != exited.Task)
                {
                    timedOut = !ct.IsCancellationRequested;
                    KillTree(proc);
                }
            }

            await Task.WhenAny(pumps, Task.Delay(DrainGrace)).ConfigureAwait(false);

            int exit = -1;
            try { if (proc.HasExited) exit = proc.ExitCode; } catch { /* killed before it started */ }

            ct.ThrowIfCancellationRequested();
            return new ProcessRunResult
            {
                ExitCode = exit,
                StdOut = Snapshot(stdout),
                StdErr = Snapshot(stderr),
                TimedOut = timedOut,
            };
        }

        // Read in chunks into a buffer we own, so whatever arrived is still usable when a pipe never closes
        // (ReadToEndAsync would give nothing at all).
        private static async Task Pump(StreamReader reader, StringBuilder sink)
        {
            var buffer = new char[4096];
            try
            {
                int n;
                while ((n = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
                    lock (sink) sink.Append(buffer, 0, n);
            }
            catch
            {
                // Pipe torn down by the kill: keep what was read.
            }
        }

        private static string Snapshot(StringBuilder sb)
        {
            lock (sb) return sb.ToString();
        }

        // Kill(true), the whole tree (MSBuild nodes, an exporter's children), exists from .NET Core 3.0. This library
        // targets netstandard2.1, so it is looked up: the engines that run builds (Godot on .NET 8, Stride on .NET 10)
        // have it; Unity's Mono, which runs none, would get the single-process Kill().
        private static readonly System.Reflection.MethodInfo? KillWithTree =
            typeof(Process).GetMethod("Kill", new[] { typeof(bool) });

        private static void KillTree(Process proc)
        {
            try
            {
                if (KillWithTree != null) KillWithTree.Invoke(proc, new object[] { true });
                else proc.Kill();
            }
            catch { /* already gone */ }
            try { proc.WaitForExit(5000); } catch { }
        }
    }
}
