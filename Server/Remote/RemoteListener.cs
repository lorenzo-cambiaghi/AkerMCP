using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Server.Remote
{
    /// <summary>
    /// Where a plug connects: a WebSocket on 127.0.0.1, one plug at a time.
    /// <para>
    /// Three checks before anything else, because a local port is reachable by every program on the machine and by
    /// every web page the browser has open: the listener binds the loopback address only; a connection must carry the
    /// session's token (query <c>?token=</c>, or <c>Authorization: Bearer</c>); and a browser's Origin, when there is
    /// one, must be a local page (localhost, 127.0.0.1, [::1], any port) or one allowed by name — a page on the web
    /// that guessed the port is refused even before the token is looked at. A program that is not a browser sends no
    /// Origin. The token is compared in constant time.
    /// </para>
    /// <para>
    /// The handshake is done here on a TcpListener, not with HttpListener, which on Windows needs a URL reservation
    /// (administrator) for anything but localhost.
    /// </para>
    /// </summary>
    public sealed class RemoteListener : IDisposable
    {
        private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private const int MaxRequestBytes = 16 * 1024;

        private readonly TcpListener _listener;
        private readonly byte[] _token;
        private readonly HashSet<string> _allowedOrigins;
        private readonly CancellationTokenSource _stop = new CancellationTokenSource();
        private RemoteSession? _current;
        // The one plug's place, taken when a connection passes the checks and before it is upgraded: two that arrived
        // together could both pass a check of _current, and the second got 101 and then a close instead of a 409.
        private bool _occupied;

        /// <param name="port">0 for any free port; see <see cref="Port"/>.</param>
        /// <param name="token">The secret a plug must present.</param>
        /// <param name="allowedOrigins">Origins allowed besides the local ones, written as a browser sends them.</param>
        public RemoteListener(int port, string token, IEnumerable<string>? allowedOrigins = null)
        {
            if (string.IsNullOrEmpty(token)) throw new ArgumentException("A remote session needs a token.", nameof(token));
            _token = Encoding.UTF8.GetBytes(token);
            // As a browser sends them: no trailing slash ("https://host:5173/" given on the command line is that origin).
            _allowedOrigins = new HashSet<string>((allowedOrigins ?? Array.Empty<string>()).Select(o => o.TrimEnd('/')), StringComparer.OrdinalIgnoreCase);
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        /// <summary>A plug connected and passed the checks: its session, not yet past hello.</summary>
        public event Action<RemoteSession>? OnSession;

        /// <summary>A connection that was refused, and why: for the console of `aker-mcp remote`.</summary>
        public event Action<string>? OnRefused;

        /// <summary>A new random token: 32 bytes, URL-safe.</summary>
        public static string NewToken()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        /// <summary>Accepts connections until disposed.</summary>
        public async Task RunAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false); }
                catch (Exception) when (_stop.IsCancellationRequested) { break; }
                catch (SocketException) { continue; }
                _ = Task.Run(() => Accept(client));
            }
        }

        private async Task Accept(TcpClient client)
        {
            NetworkStream stream;
            try { stream = client.GetStream(); }
            catch { client.Dispose(); return; }

            HttpRequest? request;
            using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
            {
                try { request = await ReadRequest(stream, timeout.Token).ConfigureAwait(false); }
                catch (Exception) { request = null; }
            }

            // Closed before saying anything: a client's spare connection (Node's WebSocket opens one), not a refusal.
            if (request == EmptyConnection)
            {
                client.Dispose();
                return;
            }

            var refusal = request == null ? (400, "Bad Request", "not a WebSocket upgrade request") : Check(request);
            if (refusal is { } r)
            {
                // The why quotes what the caller sent (its Origin): no control character of it reaches the console.
                OnRefused?.Invoke(new string(r.why.Select(ch => char.IsControl(ch) ? '?' : ch).ToArray()));
                // Its length said (Respond writes ASCII: one byte a character): a client that reads a body by its
                // Content-Length, as the Python plugs did, read none and lost the why.
                var body = r.why + "\r\n";
                await Respond(stream, $"HTTP/1.1 {r.status} {r.reason}\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}").ConfigureAwait(false);
                client.Dispose();
                return;
            }

            // From here this connection holds the plug's place, until it ends.
            RemoteSession? session = null;
            try
            {
                var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(request!.Headers["sec-websocket-key"] + WebSocketGuid)));
                await Respond(stream,
                    "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {accept}\r\n\r\n").ConfigureAwait(false);

                var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
                {
                    IsServer = true,
                    KeepAliveInterval = TimeSpan.FromSeconds(20),
                });
                session = new RemoteSession(socket);
                lock (_stop)
                {
                    // Disposed while this one was upgrading: nobody would ever close it, and its engine would stay.
                    if (_stop.IsCancellationRequested) return;
                    _current = session;
                }
                OnSession?.Invoke(session);
                await session.RunAsync().ConfigureAwait(false);
            }
            catch (Exception) { /* the connection is over either way */ }
            finally
            {
                session?.Dispose();
                client.Dispose();
                lock (_stop)
                {
                    if (_current == session) _current = null;
                    _occupied = false;
                }
            }
        }

        private (int status, string reason, string why)? Check(HttpRequest request)
        {
            if (request.Method != "GET"
                || !request.Headers.TryGetValue("upgrade", out var upgrade) || !upgrade.Equals("websocket", StringComparison.OrdinalIgnoreCase)
                || !request.Headers.TryGetValue("sec-websocket-key", out var key) || key.Length == 0
                || !request.Headers.TryGetValue("sec-websocket-version", out var version) || version != "13")
                return (400, "Bad Request", "not a WebSocket upgrade request (GET, Upgrade: websocket, Sec-WebSocket-Version: 13)");

            if (request.Headers.TryGetValue("origin", out var origin) && !OriginAllowed(origin))
                return (403, "Forbidden", $"origin '{origin}' is not a local page; allow it with --allow-origin {origin}");

            var presented = Query(request.Target, "token")
                ?? (request.Headers.TryGetValue("authorization", out var auth) && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? auth.Substring(7).Trim() : null);
            if (presented == null || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(presented), _token))
                return (401, "Unauthorized", presented == null ? "no token: connect with ?token=<the token aker-mcp remote printed>" : "wrong token");

            lock (_stop)
            {
                if (_occupied)
                    return (409, "Conflict", "a plug is already connected to this session");
                _occupied = true;
            }
            return null;
        }

        private bool OriginAllowed(string origin)
        {
            if (_allowedOrigins.Contains(origin)) return true;
            if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
            return uri.Host == "localhost" || uri.Host == "127.0.0.1" || uri.Host == "[::1]" || uri.Host == "::1";
        }

        private static string? Query(string target, string name)
        {
            var q = target.IndexOf('?');
            if (q < 0) return null;
            foreach (var pair in target.Substring(q + 1).Split('&'))
            {
                var eq = pair.IndexOf('=');
                if (eq > 0 && Uri.UnescapeDataString(pair.Substring(0, eq)) == name)
                    return Uri.UnescapeDataString(pair.Substring(eq + 1));
            }
            return null;
        }

        private sealed class HttpRequest
        {
            public string Method = "";
            public string Target = "";
            public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly HttpRequest EmptyConnection = new HttpRequest();

        // Up to the blank line, byte by byte: what follows it is the WebSocket's and must stay in the stream.
        private static async Task<HttpRequest?> ReadRequest(NetworkStream stream, CancellationToken ct)
        {
            var bytes = new List<byte>();
            var one = new byte[1];
            bool complete = false;
            while (bytes.Count < MaxRequestBytes)
            {
                if (await stream.ReadAsync(one, 0, 1, ct).ConfigureAwait(false) == 0)
                    return bytes.Count == 0 ? EmptyConnection : null;
                bytes.Add(one[0]);
                int n = bytes.Count;
                if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
                {
                    complete = true;
                    break;
                }
            }
            if (!complete) return null; // past the cap with no end in sight: not read as the request it began as

            var lines = Encoding.ASCII.GetString(bytes.ToArray()).Split("\r\n");
            var first = lines[0].Split(' ');
            if (first.Length < 3) return null;
            var request = new HttpRequest { Method = first[0], Target = first[1] };
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0) request.Headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
            }
            return request;
        }

        private static async Task Respond(NetworkStream stream, string text)
        {
            try
            {
                var bytes = Encoding.ASCII.GetBytes(text);
                await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            catch { /* the other side left */ }
        }

        public void Dispose()
        {
            _stop.Cancel();
            try { _listener.Stop(); } catch { }
            RemoteSession? current;
            lock (_stop) current = _current;
            current?.Close(); // outside the lock: a Close may wait a second for the plug
        }
    }
}
