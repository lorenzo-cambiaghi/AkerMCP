using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Server.Remote.Cdp
{
    /// <summary>
    /// A Chrome or Edge of its own for `aker-mcp three`: a fresh profile in a temporary folder (none of the user's tabs,
    /// cookies or extensions), remote debugging on a port the browser picks, and the flags that keep a game's frame loop
    /// running when the window is behind another one.
    /// </summary>
    public sealed class ChromiumLauncher : IDisposable
    {
        private readonly Process _process;
        private readonly string _profile;

        private ChromiumLauncher(Process process, string profile, int port)
        {
            _process = process;
            _profile = profile;
            DebuggingPort = port;
        }

        public int DebuggingPort { get; }

        public bool HasExited
        {
            get { try { return _process.HasExited; } catch { return true; } }
        }

        /// <summary>
        /// The browser to start: "chrome", "edge", a path, or null for the first one found (Chrome, then Edge, then
        /// Chromium). Null when none is installed where browsers usually are.
        /// </summary>
        public static string? Find(string? preference)
        {
            if (!string.IsNullOrWhiteSpace(preference) && (preference!.Contains('/') || preference.Contains('\\')))
                return File.Exists(preference) ? preference : null;
            var wanted = preference?.ToLowerInvariant();
            var candidates = new List<(string kind, string path)>();
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                foreach (var root in new[]
                {
                    Environment.GetEnvironmentVariable("ProgramFiles"),
                    Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
                    Environment.GetEnvironmentVariable("LOCALAPPDATA"),
                }.Where(r => !string.IsNullOrEmpty(r)))
                {
                    candidates.Add(("chrome", Path.Combine(root!, "Google", "Chrome", "Application", "chrome.exe")));
                    candidates.Add(("edge", Path.Combine(root!, "Microsoft", "Edge", "Application", "msedge.exe")));
                }
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                candidates.Add(("chrome", "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome"));
                candidates.Add(("edge", "/Applications/Microsoft Edge.app/Contents/MacOS/Microsoft Edge"));
                candidates.Add(("chromium", "/Applications/Chromium.app/Contents/MacOS/Chromium"));
            }
            else
            {
                foreach (var (kind, name) in new[]
                {
                    ("chrome", "google-chrome"), ("chrome", "google-chrome-stable"), ("edge", "microsoft-edge"),
                    ("chromium", "chromium"), ("chromium", "chromium-browser"),
                })
                {
                    foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
                        if (dir.Length > 0) candidates.Add((kind, Path.Combine(dir, name)));
                }
            }
            return candidates.Where(c => wanted == null || c.kind == wanted).Select(c => c.path).FirstOrDefault(File.Exists);
        }

        public static async Task<ChromiumLauncher> Start(string browser, bool headless, int width, int height, CancellationToken ct)
        {
            // A bridge that is killed outright (taskkill /F, a closed terminal) runs no cleanup: on Windows the browser
            // and its children go with it through a job, or a headless one would run on unseen, one more per run.
            KillOnExitJob.Join();
            var profile = Path.Combine(Path.GetTempPath(), "aker-mcp-three-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            Directory.CreateDirectory(profile);
            var info = new ProcessStartInfo(browser) { UseShellExecute = false };
            foreach (var arg in new[]
            {
                "--remote-debugging-port=0",
                "--user-data-dir=" + profile,
                "--no-first-run",
                "--no-default-browser-check",
                "--disable-background-timer-throttling",
                "--disable-renderer-backgrounding",
                "--disable-backgrounding-occluded-windows",
                "--autoplay-policy=no-user-gesture-required",
                // A screenshot's pixels are then the page's CSS pixels, the ones mouse coordinates are given in; on a
                // display scaled to 150% they were half again as many, and a click read off the image landed elsewhere.
                "--force-device-scale-factor=1",
                $"--window-size={width},{height}",
            })
                info.ArgumentList.Add(arg);
            if (headless) info.ArgumentList.Add("--headless=new");
            info.ArgumentList.Add("about:blank");

            Process process;
            try { process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {browser}."); }
            catch
            {
                DeleteProfile(profile);
                throw;
            }
            // The browser writes the port it picked, and its browser endpoint, into the profile.
            var portFile = Path.Combine(profile, "DevToolsActivePort");
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
            try
            {
                while (DateTime.UtcNow < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    if (process.HasExited)
                        throw new InvalidOperationException($"{Path.GetFileName(browser)} exited at once (code {process.ExitCode}).");
                    try
                    {
                        var lines = File.Exists(portFile) ? File.ReadAllLines(portFile) : Array.Empty<string>();
                        // Both lines written (the port, then the browser's endpoint): the file is complete.
                        if (lines.Length >= 2 && int.TryParse(lines[0], out var port) && port > 0 && lines[1].StartsWith("/", StringComparison.Ordinal))
                            return new ChromiumLauncher(process, profile, port);
                    }
                    catch (IOException) { /* being written */ }
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                throw new TimeoutException($"{Path.GetFileName(browser)} did not open its debugging port within 20 s.");
            }
            catch
            {
                // Cancelled or failed while starting: the browser and its profile go, as they would on a normal stop.
                new ChromiumLauncher(process, profile, 0).Dispose();
                throw;
            }
        }

        private static void DeleteProfile(string profile)
        {
            // The profile is the browser's until every one of its processes has gone: a few tries.
            for (int i = 0; i < 10 && Directory.Exists(profile); i++)
            {
                try { Directory.Delete(profile, true); }
                catch { Thread.Sleep(300); }
            }
        }

        /// <summary>The DevTools WebSocket of the browser's first page tab.</summary>
        public async Task<Uri> PageEndpoint(CancellationToken ct)
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(5) };
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (true)
            {
                string json;
                // The port is written a moment before its HTTP side answers: a refused first try is tried again.
                try { json = await http.GetStringAsync($"http://127.0.0.1:{DebuggingPort}/json/list", ct).ConfigureAwait(false); }
                catch (HttpRequestException) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }
                using var doc = JsonDocument.Parse(json);
                foreach (var target in doc.RootElement.EnumerateArray())
                {
                    if (target.TryGetProperty("type", out var type) && type.GetString() == "page"
                        && target.TryGetProperty("webSocketDebuggerUrl", out var ws) && ws.GetString() is { Length: > 0 } url)
                        return new Uri(url);
                }
                if (DateTime.UtcNow > deadline) throw new InvalidOperationException("The browser has no page tab to drive.");
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Windows: this process joins a job that kills every process in it when its last handle closes, which is when
        /// this process ends, however it ends. The browser started afterwards is in the job from its first instruction,
        /// and so are its own children. Nested jobs need Windows 8; where joining fails, nothing changes.
        /// </summary>
        private static class KillOnExitJob
        {
            private static bool _joined;

            public static void Join()
            {
                if (_joined || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
                _joined = true;
                var job = CreateJobObject(IntPtr.Zero, null);
                if (job == IntPtr.Zero) return;
                var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
                var size = Marshal.SizeOf(info);
                var ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(info, ptr, false);
                    if (SetInformationJobObject(job, 9 /* JobObjectExtendedLimitInformation */, ptr, (uint)size))
                        AssignProcessToJobObject(job, Process.GetCurrentProcess().Handle);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }
                // The handle stays open on purpose: it closes with this process, and the job's processes with it.
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                public long PerProcessUserTimeLimit;
                public long PerJobUserTimeLimit;
                public uint LimitFlags;
                public UIntPtr MinimumWorkingSetSize;
                public UIntPtr MaximumWorkingSetSize;
                public uint ActiveProcessLimit;
                public UIntPtr Affinity;
                public uint PriorityClass;
                public uint SchedulingClass;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct IO_COUNTERS
            {
                public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
            {
                public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
                public IO_COUNTERS IoInfo;
                public UIntPtr ProcessMemoryLimit;
                public UIntPtr JobMemoryLimit;
                public UIntPtr PeakProcessMemoryUsed;
                public UIntPtr PeakJobMemoryUsed;
            }

            [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr info, uint length);

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        }

        public void Dispose()
        {
            try { if (!_process.HasExited) _process.Kill(true); } catch { }
            try { _process.WaitForExit(5000); } catch { }
            _process.Dispose();
            DeleteProfile(_profile);
        }
    }
}
