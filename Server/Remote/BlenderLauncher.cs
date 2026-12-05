using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

namespace AkerMcp.Server.Remote
{
    /// <summary>
    /// Discovers installed Blender binaries (handling spaces in paths and multiple installed versions such as 4.3 and 4.5),
    /// stages the embedded <c>akermcp_blender</c> package to a temporary folder, and runs Blender attached to a bridge.
    /// </summary>
    public sealed class BlenderLauncher : IDisposable
    {
        private const string ResourcePrefix = "AkerMcp.Server.Remote.Blender.";
        private readonly Process _process;
        private readonly string _stagingDir;
        private bool _disposed;

        private BlenderLauncher(Process process, string stagingDir)
        {
            _process = process;
            _stagingDir = stagingDir;
        }

        public int ProcessId => _process.Id;

        public bool HasExited
        {
            get { try { return _process.HasExited; } catch { return true; } }
        }

        public int ExitCode
        {
            get { try { return _process.ExitCode; } catch { return -1; } }
        }

        public event Action<string>? OnOutput;
        public event Action<string>? OnError;

        /// <summary>Every Blender installation detected on this machine, newest version first.</summary>
        public static IReadOnlyList<(string label, string path)> FindAll()
        {
            var found = new List<(Version version, string label, string path)>();
            var seen = new HashSet<string>(
                RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

            void AddCandidate(string path, string? hint = null)
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                string full;
                try { full = Path.GetFullPath(path); }
                catch { return; }
                if (!File.Exists(full) || !seen.Add(full)) return;
                var ver = ParseVersionFromPath(full) ?? new Version(0, 0);
                var label = hint ?? (ver.Major > 0 ? $"Blender {ver.Major}.{ver.Minor}" : Path.GetFileName(full));
                found.Add((ver, label, full));
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var roots = new[]
                {
                    Environment.GetEnvironmentVariable("ProgramFiles"),
                    Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
                    Environment.GetEnvironmentVariable("LOCALAPPDATA") is { Length: > 0 } local
                        ? Path.Combine(local, "Programs")
                        : null,
                }.Where(r => !string.IsNullOrEmpty(r));

                foreach (var root in roots)
                {
                    var foundation = Path.Combine(root!, "Blender Foundation");
                    if (Directory.Exists(foundation))
                    {
                        try
                        {
                            foreach (var dir in Directory.GetDirectories(foundation, "Blender*"))
                                AddCandidate(Path.Combine(dir, "blender.exe"));
                        }
                        catch { /* unreadable dir */ }
                    }
                    // Steam default location on Windows.
                    AddCandidate(Path.Combine(root!, "Steam", "steamapps", "common", "Blender", "blender.exe"), "Blender (Steam)");
                }
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                AddCandidate("/Applications/Blender.app/Contents/MacOS/Blender");
                if (Directory.Exists("/Applications"))
                {
                    try
                    {
                        foreach (var app in Directory.GetDirectories("/Applications", "Blender*.app"))
                            AddCandidate(Path.Combine(app, "Contents", "MacOS", "Blender"));
                    }
                    catch { /* ignore */ }
                }
            }
            else
            {
                AddCandidate("/snap/bin/blender");
                AddCandidate("/usr/bin/blender");
                AddCandidate("/usr/local/bin/blender");
            }

            // PATH lookup last so versioned Program Files folders rank cleanly above generic names.
            var exeName = RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "blender.exe" : "blender";
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try { AddCandidate(Path.Combine(dir.Trim('"'), exeName)); }
                catch { /* malformed PATH entry */ }
            }

            return found
                .OrderByDescending(x => x.version)
                .ThenBy(x => x.path, StringComparer.OrdinalIgnoreCase)
                .Select(x => (x.label, x.path))
                .ToList();
        }

        /// <summary>
        /// Resolves a Blender executable from an explicit path, a short version (e.g. "4.5" or "4.3"),
        /// <c>BLENDER_EXE</c>, or the newest installation found by <see cref="FindAll"/>.
        /// </summary>
        public static string? Find(string? preference)
        {
            var raw = !string.IsNullOrWhiteSpace(preference)
                ? preference!.Trim().Trim('"')
                : Environment.GetEnvironmentVariable("BLENDER_EXE")?.Trim().Trim('"');

            if (!string.IsNullOrEmpty(raw))
            {
                if (File.Exists(raw)) return Path.GetFullPath(raw);
                // If the user passed a Blender install directory, look for blender.exe / blender inside it.
                if (Directory.Exists(raw))
                {
                    var inside = Path.Combine(raw, RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "blender.exe" : "blender");
                    if (File.Exists(inside)) return Path.GetFullPath(inside);
                }
                // Short version match, e.g. "--blender 4.5" or "--blender 4.3".
                var all = FindAll();
                var byVersion = all.FirstOrDefault(x =>
                    x.label.Contains(raw, StringComparison.OrdinalIgnoreCase)
                    || x.path.Contains($"Blender {raw}", StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrEmpty(byVersion.path)) return byVersion.path;
                return null;
            }

            var detected = FindAll();
            return detected.Count > 0 ? detected[0].path : null;
        }

        private static Version? ParseVersionFromPath(string path)
        {
            var match = Regex.Match(path, @"Blender[\s_-]*(\d+)\.(\d+)(?:\.(\d+))?", RegexOptions.IgnoreCase);
            if (!match.Success) return null;
            int major = int.Parse(match.Groups[1].Value);
            int minor = int.Parse(match.Groups[2].Value);
            int build = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
            return new Version(major, minor, build);
        }

        /// <summary>Extracts the embedded <c>akermcp_blender</c> Python package into <paramref name="destinationRoot"/>.</summary>
        public static string StageEmbeddedPlug(string destinationRoot)
        {
            var assembly = Assembly.GetExecutingAssembly();
            var pkgRoot = Path.Combine(destinationRoot, "akermcp_blender");
            Directory.CreateDirectory(pkgRoot);

            var count = 0;
            foreach (var resource in assembly.GetManifestResourceNames())
            {
                if (!resource.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
                var relative = resource.Substring(ResourcePrefix.Length);
                var parts = relative.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                var target = Path.Combine(new[] { pkgRoot }.Concat(parts).ToArray());
                var dir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                using var stream = assembly.GetManifestResourceStream(resource)!;
                using var file = File.Create(target);
                stream.CopyTo(file);
                count++;
            }

            if (count == 0)
                throw new InvalidOperationException("The Blender plug Python files are missing from this AkerMCP build.");

            var bootstrap = Path.Combine(pkgRoot, "bootstrap.py");
            if (!File.Exists(bootstrap))
                throw new InvalidOperationException("The Blender bootstrap script (bootstrap.py) is missing from this AkerMCP build.");
            return bootstrap;
        }

        public static BlenderLauncher Start(
            string blenderExe,
            string bridgeUrl,
            bool background,
            bool factoryStartup,
            string? blendFile,
            bool verbose)
        {
            KillOnExitJob.Join();

            var stagingDir = Path.Combine(Path.GetTempPath(), "aker-mcp-blender-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            Directory.CreateDirectory(stagingDir);
            string bootstrap;
            try
            {
                bootstrap = StageEmbeddedPlug(stagingDir);
            }
            catch
            {
                DeleteDir(stagingDir);
                throw;
            }

            var info = new ProcessStartInfo(blenderExe)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            // Always use ArgumentList so paths with spaces (Program Files\Blender Foundation\..., .blend files) need no quoting.
            if (background) info.ArgumentList.Add("--background");
            if (factoryStartup) info.ArgumentList.Add("--factory-startup");
            if (!string.IsNullOrWhiteSpace(blendFile)) info.ArgumentList.Add(Path.GetFullPath(blendFile!));
            if (background)
            {
                info.ArgumentList.Add("--python-exit-code");
                info.ArgumentList.Add("1");
            }
            info.ArgumentList.Add("--python");
            info.ArgumentList.Add(bootstrap);
            info.ArgumentList.Add("--");
            info.ArgumentList.Add(bridgeUrl);

            if (!string.IsNullOrWhiteSpace(blendFile))
                info.Environment["AKER_MCP_BLEND_BASE"] = Path.GetFullPath(blendFile!);
            info.Environment["AKER_MCP_FACTORY_STARTUP"] = factoryStartup ? "1" : "0";

            Process process;
            try
            {
                process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start Blender at '{blenderExe}'.");
            }
            catch
            {
                DeleteDir(stagingDir);
                throw;
            }

            var launcher = new BlenderLauncher(process, stagingDir);
            process.OutputDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                if (verbose) Console.WriteLine("[blender] " + e.Data);
                launcher.OnOutput?.Invoke(e.Data);
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (e.Data == null) return;
                if (verbose) Console.Error.WriteLine("[blender][err] " + e.Data);
                launcher.OnError?.Invoke(e.Data);
            };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return launcher;
        }

        public System.Threading.Tasks.Task WaitForExitAsync(CancellationToken ct) => _process.WaitForExitAsync(ct);

        private static void DeleteDir(string dir)
        {
            for (int i = 0; i < 6 && Directory.Exists(dir); i++)
            {
                try { Directory.Delete(dir, true); }
                catch { Thread.Sleep(200); }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { if (!_process.HasExited) _process.Kill(true); } catch { }
            try { _process.WaitForExit(5000); } catch { }
            _process.Dispose();
            DeleteDir(_stagingDir);
        }
    }
}
