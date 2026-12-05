using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Server.Remote
{
    /// <summary>
    /// <c>aker-mcp blender</c>: starts a local bridge and launches Blender (headless or GUI) with the embedded AkerMCP
    /// Blender plug loaded — no addon installation needed, compatible with <c>--factory-startup</c>, and uniquely
    /// targetable by <c>--name</c> or PID so parallel agents never collide.
    /// </summary>
    public static class BlenderCommand
    {
        public static async Task<int> Run(string[] args)
        {
            bool background = false;
            bool factoryStartup = true;
            bool verbose = false;
            string? blendFile = null;
            string? blenderPreference = null;
            string? name = null;
            string? project = null;
            string? token = null;
            int port = 0;

            for (int i = 0; i < args.Length; i++)
            {
                var option = args[i];
                if (option is "--help" or "-h")
                {
                    PrintHelp();
                    return 0;
                }
                if (option is "--background" or "-b") { background = true; continue; }
                if (option == "--no-factory-startup") { factoryStartup = false; continue; }
                if (option == "--factory-startup") { factoryStartup = true; continue; }
                if (option == "--verbose") { verbose = true; continue; }

                string? value = null;
                if (option.Contains('=', StringComparison.Ordinal))
                {
                    var eq = option.IndexOf('=');
                    value = option.Substring(eq + 1);
                    option = option.Substring(0, eq);
                }
                else if (i + 1 < args.Length)
                {
                    value = args[++i];
                }

                bool ok = option switch
                {
                    "--blend" => !string.IsNullOrWhiteSpace(blendFile = value),
                    "--blender" => !string.IsNullOrWhiteSpace(blenderPreference = value),
                    "--name" => !string.IsNullOrWhiteSpace(name = value),
                    "--project" => !string.IsNullOrWhiteSpace(project = value),
                    "--port" => int.TryParse(value, out port) && port >= 0 && port <= 65535,
                    "--token" => value is { Length: >= 16 } && (token = value) != null,
                    _ => false,
                };
                if (!ok)
                {
                    Console.Error.WriteLine(option == "--token"
                        ? "aker-mcp blender: --token needs 16 characters or more."
                        : value == null && option.StartsWith("--", StringComparison.Ordinal)
                            ? $"aker-mcp blender: {option} needs a value."
                            : $"aker-mcp blender: '{option}' is not a valid option or its value is invalid.");
                    PrintHelp();
                    return 2;
                }
            }

            if (blendFile != null)
            {
                blendFile = Path.GetFullPath(blendFile);
                if (!File.Exists(blendFile))
                {
                    Console.Error.WriteLine($"aker-mcp blender: blend file '{blendFile}' does not exist.");
                    return 2;
                }
            }

            if (project != null)
            {
                project = Path.GetFullPath(project);
                if (!Directory.Exists(project))
                {
                    Console.Error.WriteLine($"aker-mcp blender: project folder '{project}' does not exist.");
                    return 2;
                }
            }
            else if (blendFile != null)
            {
                project = Path.GetDirectoryName(blendFile);
            }

            if (name != null)
            {
                name = name.Trim();
                if (!Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9 ._+-]{0,63}$"))
                {
                    Console.Error.WriteLine("aker-mcp blender: --name must start with a letter or digit and use only letters, digits, spaces, and . _ + - (max 64 chars).");
                    return 2;
                }
            }

            var blenderExe = BlenderLauncher.Find(blenderPreference);
            if (blenderExe == null)
            {
                var detected = BlenderLauncher.FindAll();
                if (blenderPreference != null)
                {
                    Console.Error.WriteLine($"aker-mcp blender: Blender '{blenderPreference}' not found.");
                    if (detected.Count > 0)
                    {
                        Console.Error.WriteLine("Detected Blender installations:");
                        foreach (var (label, path) in detected)
                            Console.Error.WriteLine($"  - {label}: {path}");
                    }
                }
                else
                {
                    Console.Error.WriteLine("aker-mcp blender: no Blender installation found. Install Blender 4.2+ or pass --blender <path>.");
                }
                return 1;
            }

            token ??= Environment.GetEnvironmentVariable("AKER_MCP_REMOTE_TOKEN") is { Length: >= 16 } envToken
                ? envToken
                : RemoteListener.NewToken();

            using var stop = new CancellationTokenSource();
            BlenderLauncher? launcher = null;
            void Cleanup() => Interlocked.Exchange(ref launcher, null)?.Dispose();

            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            using var onTerm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
                System.Runtime.InteropServices.PosixSignal.SIGTERM, _ => { stop.Cancel(); Cleanup(); });
            using var onHup = System.Runtime.InteropServices.PosixSignalRegistration.Create(
                System.Runtime.InteropServices.PosixSignal.SIGHUP, _ => { stop.Cancel(); Cleanup(); });

            RemoteListener listener;
            try { listener = new RemoteListener(port, token); }
            catch (System.Net.Sockets.SocketException ex)
            {
                Console.Error.WriteLine($"aker-mcp blender: cannot listen on 127.0.0.1:{port}: {ex.Message}");
                return 1;
            }

            var serving = new List<Task>();
            var myPid = Environment.ProcessId;
            var targetHint = name ?? myPid.ToString();
            var pipeName = $"aker-mcp-blender-{myPid}";

            using (listener)
            {
                try
                {
                    var overrides = new RemoteOverrides
                    {
                        Project = project,
                        ProjectFixed = project != null,
                        InstanceName = name,
                    };

                    listener.OnRefused += why => Console.Error.WriteLine($"[blender] refused a connection: {why}");
                    listener.OnSession += session =>
                    {
                        lock (serving)
                            serving.Add(Task.Run(() => RemoteCommand.Serve(session, line => Console.WriteLine(line.Replace("[remote]", "[blender]")), overrides)));
                    };

                    var running = listener.RunAsync();
                    var bridgeUrl = $"ws://127.0.0.1:{listener.Port}/?token={token}";

                    Console.WriteLine($"AkerMCP Blender bridge {ServerVersion.Product} ({(background ? "background" : "gui")})");
                    Console.WriteLine($"Blender:    {blenderExe}");
                    Console.WriteLine($"Engine ID:  {pipeName} (pid {myPid}{(name != null ? $", name '{name}'" : "")})");
                    Console.WriteLine($"Target:     pass engine=\"{targetHint}\" on tool calls (or engine_status)");
                    if (blendFile != null) Console.WriteLine($"Blend file: {blendFile}");
                    if (project != null) Console.WriteLine($"Project:    {project}");
                    Console.WriteLine($"Bridge URL: {bridgeUrl}");

                    launcher = BlenderLauncher.Start(blenderExe, bridgeUrl, background, factoryStartup, blendFile, verbose);

                    var blenderExited = launcher.WaitForExitAsync(stop.Token);
                    var cancelled = Task.Delay(Timeout.Infinite, stop.Token);
                    await Task.WhenAny(blenderExited, cancelled, running).ConfigureAwait(false);

                    if (launcher.HasExited && !stop.IsCancellationRequested)
                    {
                        var code = launcher.ExitCode;
                        Console.WriteLine($"[blender] Blender exited (code {code}).");
                        return code == 0 ? 0 : 1;
                    }
                    return 0;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"aker-mcp blender: {ex.Message}");
                    return 1;
                }
                finally
                {
                    Cleanup();
                    listener.Dispose();
                    Task[] engines;
                    lock (serving) engines = serving.ToArray();
                    _ = Task.WhenAny(Task.WhenAll(engines), Task.Delay(5000)).GetAwaiter().GetResult();
                }
            }
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Usage: aker-mcp blender [--background] [--name <label>] [--blend <file>] [--blender <exe|ver>] [--project <dir>] [--port <n>] [--no-factory-startup] [--verbose]");
            Console.WriteLine();
            Console.WriteLine("Starts the AkerMCP bridge and launches Blender with the embedded AkerMCP plug (no addon install needed).");
            Console.WriteLine("  --background, -b       Run Blender headless with the built-in main-thread driver loop.");
            Console.WriteLine("  --name <label>         Unique label for this instance (use engine=\"<label>\" on tool calls).");
            Console.WriteLine("  --blend <file>         Open an existing .blend file on startup.");
            Console.WriteLine("  --blender <exe|ver>    Path to blender.exe or version number (e.g. 4.5, 4.3). Default: newest installed.");
            Console.WriteLine("  --project <dir>        Project root for write_script and relative paths (default: .blend folder).");
            Console.WriteLine("  --port <n>             Bridge WebSocket port on 127.0.0.1 (default: any free port).");
            Console.WriteLine("  --no-factory-startup   Load user Blender preferences instead of --factory-startup.");
            Console.WriteLine("  --verbose              Echo Blender stdout and stderr to the console.");
        }
    }
}
