using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Server.Remote
{
    /// <summary>What a plug says about itself in its hello.</summary>
    public sealed class RemoteHello
    {
        public int Protocol { get; set; }
        public string Engine { get; set; } = "";
        public string Version { get; set; } = "";
        /// <summary>The language its execute takes: "javascript", "python", "lua".</summary>
        public string Language { get; set; } = "";
        /// <summary>What it implements beyond the scene: "execute", "capture", "play", "input", "selection".</summary>
        public string[] Capabilities { get; set; } = Array.Empty<string>();
        /// <summary>Its project folder, if it has one (a Vite app's root, a .blend file's folder).</summary>
        public string? Project { get; set; }
        /// <summary>
        /// A folder under <see cref="Project"/> ("public/aker") where the bridge writes the PNGs and WAVs of create_sprite and
        /// create_sound before handing them to the plug: a page cannot write files, the bridge can.
        /// </summary>
        public string? Assets { get; set; }
        /// <summary>The engine's process id, if it knows it (Blender does, a web page does not).</summary>
        public int Pid { get; set; }
        /// <summary>
        /// A substring of the engine window's title, if it has one to give: where OS-level input and capture go when the
        /// plug does neither itself. Without it they are refused, not sent to some window with a similar name.
        /// </summary>
        public string? Window { get; set; }

        public bool Has(string capability) => Capabilities != null && Array.IndexOf(Capabilities, capability) >= 0;

        /// <summary>
        /// Whether the plug evaluates probes in <see cref="Language"/>: with execute, or with "evaluate" alone, which an
        /// engine with no scripting language declares (its probes are then "path": "/Player:position.y").
        /// </summary>
        public bool HasProbes => Has("execute") || Has("evaluate");

        /// <summary>
        /// What an engine may be called: it becomes a lock file's name and a pipe's, so no separators, no colons, nothing
        /// a file system or a pipe namespace reads as more than a name.
        /// </summary>
        public static bool IsValidEngineName(string? name) =>
            name != null && System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z0-9][A-Za-z0-9 ._+-]{0,63}$");
    }

    /// <summary>A JSON-RPC error the plug answered with.</summary>
    public sealed class RemoteException : Exception
    {
        public int Code { get; }
        public RemoteException(int code, string message) : base(message) => Code = code;
    }

    /// <summary>
    /// One plug's connection: JSON-RPC 2.0 over a WebSocket, both ways. The bridge calls the plug (scene.*, node.*,
    /// execute, capture...); the plug calls the bridge once, with hello, and may send log notifications.
    /// See docs/remote.md for the methods and their shapes.
    /// </summary>
    public sealed class RemoteSession : IDisposable
    {
        public const int ProtocolVersion = 1;

        /// <summary>A message larger than this ends the session: a screenshot in base64 fits well under it.</summary>
        public const int MaxMessageBytes = 64 * 1024 * 1024;

        private readonly WebSocket _socket;
        private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending =
            new ConcurrentDictionary<long, TaskCompletionSource<JsonElement>>();
        private readonly CancellationTokenSource _closed = new CancellationTokenSource();
        private readonly TaskCompletionSource<RemoteHello> _hello =
            new TaskCompletionSource<RemoteHello>(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _nextId;

        public RemoteSession(WebSocket socket) => _socket = socket;

        /// <summary>The plug's hello, once it has said it.</summary>
        public Task<RemoteHello> Hello => _hello.Task;

        /// <summary>A log line the plug sent: (level, message).</summary>
        public event Action<string, string>? OnLog;

        /// <summary>A message from the plug that could not be handled: for the bridge's console, the session goes on.</summary>
        public event Action<string>? OnProtocolError;

        /// <summary>The connection ended, from either side.</summary>
        public CancellationToken Closed => _closed.Token;

        public bool IsOpen => !_closed.IsCancellationRequested && _socket.State == WebSocketState.Open;

        /// <summary>Reads until the socket closes. Run once, on its own task.</summary>
        public async Task RunAsync()
        {
            try
            {
                while (_socket.State == WebSocketState.Open)
                {
                    var text = await ReceiveText().ConfigureAwait(false);
                    if (text == null) break;
                    // One message the bridge cannot make sense of is that message's problem: it used to end the session,
                    // silently, on something as small as an error code sent as a string.
                    try { await Dispatch(text).ConfigureAwait(false); }
                    catch (Exception ex) when (!_closed.IsCancellationRequested && _socket.State == WebSocketState.Open
                                               && !(ex is WebSocketException))
                    {
                        OnProtocolError?.Invoke($"a message from the plug could not be handled ({ex.GetType().Name}: {ex.Message})");
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                // Past the size a message may have: said on the bridge's console, not only by the session ending.
                OnProtocolError?.Invoke($"the plug's connection ends: {ex.Message}");
            }
            catch (Exception) when (_closed.IsCancellationRequested || _socket.State != WebSocketState.Open)
            {
                // Torn down: what was waiting is failed below.
            }
            finally
            {
                Close();
            }
        }

        /// <summary>Calls the plug and waits for its result, at most <paramref name="timeout"/>.</summary>
        public async Task<JsonElement> Call(string method, object? parameters, TimeSpan timeout, CancellationToken ct = default)
        {
            if (!IsOpen) throw new RemoteException(-32000, "The remote engine is not connected.");
            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            try
            {
                try { await Send(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } }).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException || ex is ObjectDisposedException || ex is WebSocketException
                                           || ex is InvalidOperationException)
                {
                    throw new RemoteException(-32000, $"The remote engine disconnected before {method} could be sent.");
                }
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, _closed.Token);
                limit.CancelAfter(timeout);
                using (limit.Token.Register(() => tcs.TrySetCanceled()))
                {
                    try { return await tcs.Task.ConfigureAwait(false); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        throw new RemoteException(-32001, _closed.IsCancellationRequested
                            ? $"The remote engine disconnected during {method}."
                            : $"The remote engine did not answer {method} within {timeout.TotalSeconds:0.#} s.");
                    }
                }
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        /// <summary>Calls the plug from a synchronous contract (ISceneNode, IPlayModeController...), off the main thread.</summary>
        public JsonElement CallSync(string method, object? parameters, TimeSpan timeout)
        {
            try { return Call(method, parameters, timeout).GetAwaiter().GetResult(); }
            catch (RemoteException ex) { throw new InvalidOperationException(ex.Message, ex); }
        }

        private async Task Dispatch(string text)
        {
            JsonElement message;
            // Disposed: a JsonDocument rents its buffer from a shared pool, and a capture is megabytes of it.
            try { using var document = JsonDocument.Parse(text); message = document.RootElement.Clone(); }
            catch (JsonException)
            {
                await Send(new { jsonrpc = "2.0", id = (object?)null, error = new { code = -32700, message = "Parse error" } }).ConfigureAwait(false);
                return;
            }
            if (message.ValueKind != JsonValueKind.Object) return;

            bool hasMethod = message.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String;
            message.TryGetProperty("id", out var idElement);

            if (!hasMethod)
            {
                // A response to one of ours.
                if (idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out var id) && _pending.TryGetValue(id, out var waiting))
                {
                    // Any error the plug sent is one: a string where an object belongs used to pass for a null result.
                    if (message.TryGetProperty("error", out var error) && error.ValueKind != JsonValueKind.Null)
                    {
                        var code = error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out var c)
                                   && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var ci) ? ci : -32603;
                        var msg = error.ValueKind == JsonValueKind.Object
                            ? error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()! : error.GetRawText()
                            : error.ValueKind == JsonValueKind.String ? error.GetString()! : error.GetRawText();
                        waiting.TrySetException(new RemoteException(code, msg));
                    }
                    else
                    {
                        waiting.TrySetResult(message.TryGetProperty("result", out var result) ? result.Clone() : default);
                    }
                }
                return;
            }

            var method = methodElement.GetString()!;
            message.TryGetProperty("params", out var parameters);
            bool isRequest = idElement.ValueKind == JsonValueKind.Number || idElement.ValueKind == JsonValueKind.String;

            switch (method)
            {
                case "hello":
                    RemoteHello? hello = null;
                    try
                    {
                        if (parameters.ValueKind == JsonValueKind.Object)
                            hello = JsonSerializer.Deserialize<RemoteHello>(parameters.GetRawText(), Json);
                    }
                    catch (Exception) { /* answered below */ }
                    if (hello != null)
                    {
                        hello.Capabilities ??= Array.Empty<string>();
                        hello.Version ??= "";
                        hello.Language ??= "";
                    }
                    // An execute without a language would leave the AI writing C# for it: the language is part of execute.
                    if (hello == null || !RemoteHello.IsValidEngineName(hello.Engine) || hello.Protocol != ProtocolVersion
                        || (hello.HasProbes && string.IsNullOrWhiteSpace(hello.Language)))
                    {
                        if (isRequest)
                            await Send(new { jsonrpc = "2.0", id = idElement, error = new { code = -32602,
                                message = $"hello needs {{protocol: {ProtocolVersion}, engine, version, capabilities}}, and a language " +
                                          "when the capabilities include execute or evaluate. engine is a name of letters, digits, " +
                                          "spaces and . _ + - (64 at most)." } }).ConfigureAwait(false);
                        return;
                    }
                    if (isRequest)
                        await Send(new { jsonrpc = "2.0", id = idElement, result = new { protocol = ProtocolVersion, server = "aker-mcp", version = ServerVersion.Product } }).ConfigureAwait(false);
                    _hello.TrySetResult(hello);
                    return;

                case "log":
                    var level = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString()! : "info";
                    var line = parameters.ValueKind == JsonValueKind.Object && parameters.TryGetProperty("message", out var lm) && lm.ValueKind == JsonValueKind.String ? lm.GetString()! : "";
                    OnLog?.Invoke(level, line);
                    return;

                default:
                    if (isRequest)
                        await Send(new { jsonrpc = "2.0", id = idElement, error = new { code = -32601, message = $"Method not found: {method}" } }).ConfigureAwait(false);
                    return;
            }
        }

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        private async Task Send(object message)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
            await _sendGate.WaitAsync(_closed.Token).ConfigureAwait(false);
            try
            {
                await _socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _closed.Token).ConfigureAwait(false);
            }
            finally
            {
                _sendGate.Release();
            }
        }

        private async Task<string?> ReceiveText()
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (true)
            {
                var result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), _closed.Token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return null;
                message.Write(buffer, 0, result.Count);
                if (message.Length > MaxMessageBytes)
                    throw new InvalidDataException($"A message from the remote engine passed {MaxMessageBytes / (1024 * 1024)} MB.");
                if (result.EndOfMessage)
                    return result.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length) : "";
            }
        }

        public void Close()
        {
            // The Close frame first: cancelling first aborted the socket under the pending receive, and the plug saw
            // its connection drop (1006) instead of closed.
            // Under the send gate: a WebSocket takes one send at a time, and a Close frame is one; sent beside a message
            // still going out, it threw from inside that message's send.
            bool gated = false;
            try
            {
                if (!_closed.IsCancellationRequested
                    && (_socket.State == WebSocketState.Open || _socket.State == WebSocketState.CloseReceived)
                    && (gated = _sendGate.Wait(1000)))
                    _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).Wait(1000);
            }
            catch { /* already gone */ }
            finally
            {
                if (gated) try { _sendGate.Release(); } catch (ObjectDisposedException) { }
            }
            if (!_closed.IsCancellationRequested)
            {
                try { _closed.Cancel(); } catch (ObjectDisposedException) { }
            }
            foreach (var waiting in _pending.Values) waiting.TrySetCanceled();
            _hello.TrySetCanceled();
        }

        public void Dispose()
        {
            Close();
            _socket.Dispose();
        }
    }
}
