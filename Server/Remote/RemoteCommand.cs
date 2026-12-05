using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Server.Remote
{
    /// <summary>
    /// `aker-mcp remote`: the bridge for an engine that is not a C# editor. It listens for one plug on a local
    /// WebSocket and, once the plug has said hello, presents it on a pipe as an engine like any other, so the MCP server
    /// the AI client starts finds it the same way it finds Unity. See docs/remote.md.
    /// </summary>
    public static class RemoteCommand
    {
        public static async Task<int> Run(string[] args)
        {
            int port = 0;
            string? token = null;
            var origins = new List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                var option = args[i];
                if (option is "--help" or "-h")
                {
                    PrintHelp();
                    return 0;
                }
                string? value = i + 1 < args.Length ? args[++i] : null;
                switch (option)
                {
                    case "--port" when int.TryParse(value, out var p) && p >= 0 && p <= 65535: port = p; break;
                    case "--allow-origin" when value is { Length: > 0 }: origins.Add(value); break;
                    case "--token" when value is { Length: >= 16 }: token = value; break;
                    default:
                        // The option, never its value: a value that was a token would be printed on the console.
                        Console.Error.WriteLine(option == "--token"
                            ? "aker-mcp remote: a --token needs 16 characters or more."
                            : value == null && option.StartsWith("--", StringComparison.Ordinal)
                                ? $"aker-mcp remote: {option} needs a value."
                                : $"aker-mcp remote: '{option}' is not an option this command takes, or its value is not one it can use.");
                        PrintHelp();
                        return 2;
                }
            }
            if (token == null && Environment.GetEnvironmentVariable("AKER_MCP_REMOTE_TOKEN") is { Length: > 0 } fromEnv)
            {
                if (fromEnv.Length < 16)
                {
                    // The same floor as --token: a short secret is one a local page could guess.
                    Console.Error.WriteLine("aker-mcp remote: AKER_MCP_REMOTE_TOKEN needs 16 characters or more.");
                    return 2;
                }
                token = fromEnv;
            }
            token ??= RemoteListener.NewToken();

            RemoteListener listener;
            try { listener = new RemoteListener(port, token, origins); }
            catch (System.Net.Sockets.SocketException ex)
            {
                Console.Error.WriteLine($"aker-mcp remote: cannot listen on 127.0.0.1:{port}: {ex.Message}");
                return 1;
            }

            using (listener)
            {
                Console.WriteLine($"AkerMCP remote bridge {ServerVersion.Product}, waiting for a plug on 127.0.0.1:{listener.Port}.");
                Console.WriteLine("Connect the plug to:");
                Console.WriteLine($"  ws://127.0.0.1:{listener.Port}/?token={token}");
                Console.WriteLine("The token keeps the WebSocket: a page or a program without it cannot connect a plug. Once a plug is");
                Console.WriteLine("connected, its engine is on a pipe for the AI's server like any editor's, open to the programs this user runs.");
                Console.WriteLine("Ctrl+C stops.");

                var serving = new List<Task>();
                listener.OnRefused += why => Console.Error.WriteLine($"[remote] refused a connection: {why}");
                listener.OnSession += session => { lock (serving) serving.Add(Task.Run(() => Serve(session))); };

                var stop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(true); };
                var run = listener.RunAsync();
                await Task.WhenAny(stop.Task, run).ConfigureAwait(false);
                listener.Dispose();
                // The engines stop and take their lock files with them before the process ends.
                Task[] engines;
                lock (serving) engines = serving.ToArray();
                await Task.WhenAny(Task.WhenAll(engines), Task.Delay(5000)).ConfigureAwait(false);
            }
            return 0;
        }

        /// <summary>
        /// One plug, from hello to goodbye: the pipe exists while the plug is connected, so the server sees the engine
        /// come and go as it would see an editor open and close.
        /// </summary>
        public static async Task Serve(RemoteSession session, Action<string>? log = null, RemoteOverrides? overrides = null)
        {
            log ??= Console.WriteLine;
            session.OnProtocolError += why => log("[remote] " + why);
            RemoteHello hello;
            try { hello = await session.Hello.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch (Exception)
            {
                log(session.IsOpen
                    ? "[remote] the plug sent no valid hello within 10 s; closed."
                    : "[remote] the plug left before its hello.");
                session.Close();
                return;
            }

            if (overrides is { ProjectFixed: true })
            {
                hello.Project = overrides.Project;
                if (overrides.Assets != null)
                    hello.Assets = overrides.Project != null ? overrides.Assets : null;
            }

            // One engine at a time in this process: its lock file and pipe are named {engine}-{this pid}, so a plug that
            // comes back at once (a page reload) must wait for the previous one's engine to have stopped, or that stop
            // deleted the lock file the new one had just written, and the server never found it.
            await EngineGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!session.IsOpen) return;
                using var plugin = new RemoteEnginePlugin(session, hello, overrides);
                try { plugin.Start(); }
                catch (Exception ex)
                {
                    log($"[remote] {hello.Engine} could not be announced to the server: {ex.Message}");
                    session.Close();
                    return;
                }
                log($"[remote] {hello.Engine} {hello.Version} connected (execute: {(hello.Has("execute") ? hello.Language : "none")}{(!hello.Has("execute") && hello.Has("evaluate") ? $", probes: {hello.Language}" : "")}; " +
                    $"{string.Join(", ", hello.Capabilities)}).");
                try { await Task.Delay(Timeout.Infinite, session.Closed).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
                plugin.Stop();
                log($"[remote] {hello.Engine} disconnected.");
            }
            catch (Exception ex)
            {
                log($"[remote] {hello.Engine}: {ex.Message}");
                session.Close();
            }
            finally
            {
                EngineGate.Release();
            }
        }

        private static readonly SemaphoreSlim EngineGate = new SemaphoreSlim(1, 1);

        private static void PrintHelp()
        {
            Console.WriteLine("Usage: aker-mcp remote [--port <n>] [--allow-origin <origin>]... [--token <secret>]");
            Console.WriteLine();
            Console.WriteLine("Bridges an engine that is not a C# editor (a JavaScript, Python, Lua or C++ plug) to AkerMCP.");
            Console.WriteLine("  --port <n>              Port on 127.0.0.1 (default: any free one, printed at start).");
            Console.WriteLine("  --allow-origin <o>      A web origin allowed besides local pages, e.g. https://my.dev.box:5173.");
            Console.WriteLine("  --token <secret>        The session's token (default: a new random one; or AKER_MCP_REMOTE_TOKEN).");
            Console.WriteLine();
            Console.WriteLine("The plug connects to ws://127.0.0.1:<port>/?token=<token> and speaks JSON-RPC 2.0: docs/remote.md.");
        }
    }
}
