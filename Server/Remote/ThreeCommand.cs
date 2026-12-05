using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Server.Remote.Cdp;

namespace AkerMcp.Server.Remote
{
    /// <summary>
    /// `aker-mcp three &lt;url&gt;`: a three.js app driven without a line of AkerMCP in it. A browser of its own opens the page
    /// with the plug injected before the app's first script; the plug finds the scene and the renderer when three.js
    /// announces them, and connects to a bridge this command runs. Screenshots and input go through the browser itself.
    /// </summary>
    public static class ThreeCommand
    {
        public static async Task<int> Run(string[] args)
        {
            string? target = null, project = null, browser = null;
            bool headless = false;
            int port = 0, width = 1280, height = 800;
            for (int i = 0; i < args.Length; i++)
            {
                var option = args[i];
                string? value = option.StartsWith("--", StringComparison.Ordinal) && option != "--headless" && option != "--help"
                    ? (i + 1 < args.Length ? args[++i] : null)
                    : null;
                bool ok = option switch
                {
                    "--project" => (project = value) is { Length: > 0 },
                    "--browser" => (browser = value) is { Length: > 0 },
                    "--headless" => headless = true,
                    "--port" => int.TryParse(value, out port) && port >= 0 && port <= 65535,
                    "--size" => value != null && TryParseSize(value, out width, out height),
                    "--help" or "-h" => false,
                    _ => target == null && !option.StartsWith("-", StringComparison.Ordinal) && (target = option) != null,
                };
                if (option is "--help" or "-h")
                {
                    PrintHelp();
                    return 0;
                }
                if (!ok)
                {
                    Console.Error.WriteLine(value == null && option.StartsWith("--", StringComparison.Ordinal) && option != "--headless"
                        ? $"aker-mcp three: {option} needs a value."
                        : $"aker-mcp three: '{option}{(value != null ? " " + value : "")}' is not an option this command takes.");
                    PrintHelp();
                    return 2;
                }
            }
            if (target == null || !Uri.TryCreate(target, UriKind.Absolute, out var page)
                || (page.Scheme != Uri.UriSchemeHttp && page.Scheme != Uri.UriSchemeHttps))
            {
                Console.Error.WriteLine("aker-mcp three: give the app's address, e.g. aker-mcp three http://localhost:5173");
                return 2;
            }
            if (project != null)
            {
                project = Path.GetFullPath(project);
                if (!Directory.Exists(project))
                {
                    Console.Error.WriteLine($"aker-mcp three: the project folder '{project}' does not exist.");
                    return 2;
                }
            }
            else if (File.Exists(Path.Combine(Environment.CurrentDirectory, "package.json")))
            {
                project = Environment.CurrentDirectory; // run from the app's folder, as one runs `npm run dev`
            }

            var browserPath = ChromiumLauncher.Find(browser);
            if (browserPath == null)
            {
                Console.Error.WriteLine(browser == null
                    ? "aker-mcp three: no Chrome or Edge found. Point --browser at one."
                    : $"aker-mcp three: no browser '{browser}' found.");
                return 1;
            }

            // Scheme, host and port, as location.origin says them: GetLeftPart kept a user:password@ the page never shows.
            // An IDN host as the browser says it (punycode), an IPv6 one in its brackets.
            var host = page.HostNameType == UriHostNameType.IPv6 ? page.Host : page.IdnHost;
            var origin = $"{page.Scheme}://{host}{(page.IsDefaultPort ? "" : ":" + page.Port)}";
            var token = RemoteListener.NewToken();
            using var stop = new CancellationTokenSource();
            ChromiumLauncher? launcher = null;
            CdpSession? cdp = null;
            // Each once, whoever comes first (a signal, the end of Run): a signal during the browser's start used to mark
            // the cleanup done with nothing yet to clean, and the browser that started next was never closed.
            void Cleanup()
            {
                Interlocked.Exchange(ref cdp, null)?.Dispose();
                Interlocked.Exchange(ref launcher, null)?.Dispose();
            }
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            // A closed terminal (SIGHUP, which is CTRL_CLOSE_EVENT on Windows) or a polite kill: the process ends as soon
            // as the handler returns, so the browser is closed and its profile deleted in the handler itself.
            using var onTerm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
                System.Runtime.InteropServices.PosixSignal.SIGTERM, _ => { stop.Cancel(); Cleanup(); });
            using var onHup = System.Runtime.InteropServices.PosixSignalRegistration.Create(
                System.Runtime.InteropServices.PosixSignal.SIGHUP, _ => { stop.Cancel(); Cleanup(); });

            RemoteListener listener;
            try { listener = new RemoteListener(port, token, new[] { origin }); }
            catch (System.Net.Sockets.SocketException ex)
            {
                Console.Error.WriteLine($"aker-mcp three: cannot listen on 127.0.0.1:{port}: {ex.Message}");
                return 1;
            }

            var serving = new List<Task>();
            using (listener)
            {
                try
                {
                    Console.WriteLine($"AkerMCP three.js bridge {ServerVersion.Product}: {page}");
                    Console.WriteLine(project != null
                        ? $"Project: {project} (create_sprite and create_sound write into public/aker, write_script into the project)"
                        : "Project: none (run it from the app's folder, or pass --project, for files to be written)");
                    launcher = await ChromiumLauncher.Start(browserPath, headless, width, height, stop.Token).ConfigureAwait(false);
                    cdp = await CdpSession.Connect(await launcher.PageEndpoint(stop.Token).ConfigureAwait(false), stop.Token).ConfigureAwait(false);

                    var input = new CdpInputSimulator(cdp);
                    var overrides = new RemoteOverrides
                    {
                        Capture = new CdpScreenCapture(cdp),
                        Input = input,
                        ReleaseInput = input.ReleaseAll,
                        // The files are written where --project says, whatever the page claims in its hello.
                        Project = project,
                        ProjectFixed = true,
                        Assets = "public/aker",
                    };
                    var page0 = cdp;
                    // A dialog left open blocks the page (and a headless one has no one to close it): an alert is
                    // accepted, a confirm or a prompt declined, and the console says so.
                    cdp.OnEvent += (method, p) =>
                    {
                        if (method != "Page.javascriptDialogOpening") return;
                        var type = p.TryGetProperty("type", out var t) ? t.GetString() : "alert";
                        var message = p.TryGetProperty("message", out var m) ? m.GetString() : "";
                        bool accept = type is "alert" or "beforeunload";
                        Console.WriteLine($"[three] the page opened a {type} (\"{message}\"): {(accept ? "accepted" : "declined")}.");
                        _ = Task.Run(async () =>
                        {
                            try { await page0.Send("Page.handleJavaScriptDialog", new { accept }, TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                            catch (CdpException) { /* already closed */ }
                        });
                    };
                    listener.OnRefused += why => Console.Error.WriteLine($"[three] refused a connection: {why}");
                    listener.OnSession += session => { lock (serving) serving.Add(Task.Run(() => RemoteCommand.Serve(session, null, overrides))); };
                    var running = listener.RunAsync();

                    var bridgeUrl = $"ws://127.0.0.1:{listener.Port}/?token={token}";
                    // No Page.setBypassCSP: it would stay on for any site the tab went to next. A page whose
                    // Content-Security-Policy has no 'unsafe-eval' gets an execute that says so.
                    await cdp.Send("Page.enable", null, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    await cdp.Send("Page.addScriptToEvaluateOnNewDocument",
                        new { source = ThreeInjection.Build(origin, bridgeUrl, project) }, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                    var navigated = await cdp.Send("Page.navigate", new { url = page.AbsoluteUri }, TimeSpan.FromSeconds(30)).ConfigureAwait(false);
                    if (navigated.TryGetProperty("errorText", out var error) && error.GetString() is { Length: > 0 } why)
                        Console.Error.WriteLine($"[three] {page} did not load ({why}). Is the dev server running? Reload the page once it is.");
                    else
                        Console.WriteLine("Waiting for the app to create its renderer and draw a frame. Ctrl+C stops.");

                    var closed = Task.Delay(Timeout.Infinite, cdp.Closed);
                    var cancelled = Task.Delay(Timeout.Infinite, stop.Token);
                    await Task.WhenAny(closed, cancelled, running).ConfigureAwait(false);
                    if (cdp.Closed.IsCancellationRequested && !stop.IsCancellationRequested)
                        Console.WriteLine("[three] the browser was closed.");
                    return 0;
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return 0;
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is TimeoutException || ex is CdpException
                                           || ex is System.Net.Http.HttpRequestException || ex is System.Net.WebSockets.WebSocketException)
                {
                    Console.Error.WriteLine($"aker-mcp three: {ex.Message}");
                    return 1;
                }
                finally
                {
                    Cleanup();
                    listener.Dispose();
                    // The engines stop and take their lock files with them before the process ends.
                    Task[] engines;
                    lock (serving) engines = serving.ToArray();
                    _ = Task.WhenAny(Task.WhenAll(engines), Task.Delay(5000)).GetAwaiter().GetResult();
                }
            }
        }

        private static bool TryParseSize(string s, out int width, out int height)
        {
            width = 1280;
            height = 800;
            var parts = s.ToLowerInvariant().Split('x');
            return parts.Length == 2 && int.TryParse(parts[0], out width) && int.TryParse(parts[1], out height)
                   && width >= 200 && height >= 200 && width <= 7680 && height <= 4320;
        }

        private static void PrintHelp()
        {
            Console.WriteLine("Usage: aker-mcp three <url> [--project <dir>] [--browser chrome|edge|<path>] [--headless] [--size WxH] [--port <n>]");
            Console.WriteLine();
            Console.WriteLine("Opens a three.js app in a browser of its own, with the AkerMCP plug injected before the app runs:");
            Console.WriteLine("nothing to install in the app. The AI then drives it like any engine: inspect, set_property,");
            Console.WriteLine("execute (JavaScript), take_screenshot, send_input, playtest.");
            Console.WriteLine("  --project <dir>   The app's folder (default: this folder if it has a package.json); sprites and");
            Console.WriteLine("                    sounds are written to its public/aker, and write_script writes inside it.");
            Console.WriteLine("  --browser <b>     chrome, edge, or a path (default: Chrome, else Edge). A fresh temporary profile.");
            Console.WriteLine("  --headless        No window.");
            Console.WriteLine("  --size WxH        The window's size (default 1280x800).");
            Console.WriteLine("  --port <n>        The bridge's port on 127.0.0.1 (default: any free one).");
        }
    }

    /// <summary>The script `aker-mcp three` puts in the page before the app's own: the plug, for this origin only.</summary>
    public static class ThreeInjection
    {
        private static readonly Lazy<string> Plug = new Lazy<string>(() =>
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("AkerMcp.Server.Remote.three-plug.js")
                ?? throw new InvalidOperationException("The three.js plug is missing from this build.");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        });

        public static string PlugSource => Plug.Value;

        /// <summary>
        /// The origin check comes first: the script runs in every document the tab loads, and a link to another site must
        /// find no plug and no token there. The token is a literal inside the guarded function, never a global.
        /// </summary>
        public static string Build(string origin, string bridgeUrl, string? project) =>
            "(function () {\n" +
            $"  if (location.origin !== {Js(origin)}) return;\n" +
            // A frame inside the page (a preview, a panel) is not the game: one plug, in the page itself.
            "  if (window !== window.top) return;\n" +
            PlugSource + "\n" +
            $"  globalThis.AkerMcpThree.autoAttach({{ url: {Js(bridgeUrl)}, project: {Js(project)} }});\n" +
            "})();\n";

        private static string Js(string? s) => s == null ? "null" : JsonSerializer.Serialize(s);
    }
}
