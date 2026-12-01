#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Client;

namespace AkerMcp.StrideAdapter
{
    /// <summary>
    /// Runs one external process (here always <c>dotnet build</c>) for <see cref="StrideCompilationSupport"/> and
    /// <see cref="StrideBuildManager"/>, through the runner the adapters share (<see cref="ProcessRunner"/>: both
    /// streams drained, a real timeout, the tree killed), with the one change Game Studio needs: our startup hook
    /// taken out of the child's environment.
    /// </summary>
    internal static class StrideProcessRunner
    {
        private const string HookFileName = "AkerMcp.Stride.StartupHook.dll";

        public static Task<ProcessRunResult> RunAsync(
            string fileName, IEnumerable<string> arguments, string workingDirectory,
            TimeSpan timeout, CancellationToken ct = default)
            => ProcessRunner.RunAsync(fileName, arguments, workingDirectory, timeout, ct, DropOurStartupHook);

        // Game Studio runs with our startup hook in DOTNET_STARTUP_HOOKS and every child
        // inherits it. The hook leaves non-Game Studio processes at once, but a build we
        // start ourselves need not even load it (and map the DLL for the life of the
        // MSBuild nodes). Only our entry goes: someone else's hooks are not ours to drop.
        internal static void DropOurStartupHook(ProcessStartInfo psi)
        {
            if (!psi.Environment.TryGetValue("DOTNET_STARTUP_HOOKS", out var hooks) || string.IsNullOrEmpty(hooks))
                return;
            var kept = hooks.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Where(h => !string.Equals(Path.GetFileName(h.Trim()), HookFileName, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (kept.Count == 0) psi.Environment.Remove("DOTNET_STARTUP_HOOKS");
            else psi.Environment["DOTNET_STARTUP_HOOKS"] = string.Join(Path.PathSeparator, kept);
            psi.Environment.Remove("AKERMCP_STRIDE_PLUGIN_DIR");
        }
    }

    /// <summary>One error or warning from MSBuild/dotnet output.</summary>
    internal sealed class MsBuildDiagnostic
    {
        public bool IsError { get; init; }
        /// <summary>Source file, or the project / tool that raised it ("MSBUILD", "X.csproj").</summary>
        public string Origin { get; init; } = "";
        public int Line { get; init; }
        public int Column { get; init; }
        public string Code { get; init; } = "";
        public string Message { get; init; } = "";

        /// <summary>The message with its code in front ("CS1002: ; expected"), as the AI wants to read it.</summary>
        public string Text => Code.Length > 0 ? $"{Code}: {Message}" : Message;
    }

    /// <summary>
    /// Parses MSBuild's canonical error format. The old regex required a
    /// <c>file(line,col)</c> origin, so project-level failures (<c>X.csproj : error
    /// NU1301</c> when a feed is unreachable, <c>MSBUILD : error MSB1009</c>) matched
    /// nothing and a failed build reported "0 errors". Those now parse, and when a
    /// build fails with nothing recognisable the raw output is kept instead.
    /// </summary>
    internal static class MsBuildDiagnostics
    {
        //   C:\p\Foo.cs(12,5): error CS1002: ; expected [C:\p\Game.csproj]
        //   C:\p\Game.csproj : error NU1301: Unable to load the service index ...
        //   MSBUILD : error MSB1009: Project file does not exist.
        // The origin is lazy, so it stops at the first "(pos): error|warning" that fits;
        // a drive letter's ':' never matches, it is not followed by whitespace.
        private static readonly Regex CanonicalLine = new(
            @"^(?<origin>.+?)(?:\((?<line>\d+)(?:,(?<col>\d+))?(?:,\d+,\d+)?\))?\s*:\s+(?<sev>(?:fatal\s+)?error|warning)(?:\s+(?<code>[A-Za-z]+\d+))?\s*:\s*(?<msg>.*?)(?:\s+\[[^\]]*\])?\s*$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        /// <summary>All diagnostics in <paramref name="outputs"/>, each once (MSBuild repeats them in its summary).</summary>
        public static List<MsBuildDiagnostic> Parse(params string[] outputs)
        {
            var found = new List<MsBuildDiagnostic>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var output in outputs)
            {
                if (string.IsNullOrEmpty(output)) continue;
                foreach (var raw in output.Split('\n'))
                {
                    var m = CanonicalLine.Match(raw.Trim());
                    if (!m.Success) continue;

                    var d = new MsBuildDiagnostic
                    {
                        IsError = m.Groups["sev"].Value.EndsWith("error", StringComparison.OrdinalIgnoreCase),
                        Origin = m.Groups["origin"].Value.Trim(),
                        Line = m.Groups["line"].Success ? int.Parse(m.Groups["line"].Value) : 0,
                        Column = m.Groups["col"].Success ? int.Parse(m.Groups["col"].Value) : 0,
                        Code = m.Groups["code"].Value,
                        Message = m.Groups["msg"].Value.Trim(),
                    };
                    if (seen.Add($"{d.IsError}|{d.Origin}|{d.Line}|{d.Column}|{d.Code}|{d.Message}"))
                        found.Add(d);
                }
            }
            return found;
        }

        /// <summary>
        /// What to show when a run failed but <see cref="Parse"/> found no error: the
        /// non-empty stderr lines, else the tail of stdout (dotnet's own CLI errors, an
        /// SDK resolution failure, a crash). Capped at <paramref name="max"/> lines.
        /// </summary>
        public static List<string> FallbackLines(ProcessRunResult run, int max = 15)
        {
            static List<string> Lines(string s) => s.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Trim().Length > 0).ToList();
            var err = Lines(run.StdErr);
            if (err.Count > 0) return err.Take(max).ToList();
            var outLines = Lines(run.StdOut);
            return outLines.Skip(Math.Max(0, outLines.Count - max)).ToList();
        }
    }
}
