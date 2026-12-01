using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Server.Remote.Cdp
{
    /// <summary>An error the browser answered a DevTools command with.</summary>
    public sealed class CdpException : Exception
    {
        public CdpException(string message) : base(message) { }
    }

    /// <summary>
    /// One page's Chrome DevTools Protocol connection: commands with an id and their results, and the browser's events.
    /// Only what `aker-mcp three` needs, over the WebSocket the browser gives each page target.
    /// </summary>
    public sealed class CdpSession : IDisposable
    {
        private const int MaxMessageBytes = 128 * 1024 * 1024;

        // An optional parameter is left out, not sent as null: the browser refuses `"text": null` on a key event.
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly ClientWebSocket _socket;
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending =
            new ConcurrentDictionary<long, TaskCompletionSource<JsonElement>>();
        private readonly SemaphoreSlim _sendGate = new SemaphoreSlim(1, 1);
        private readonly CancellationTokenSource _closed = new CancellationTokenSource();
        private long _nextId;

        private CdpSession(ClientWebSocket socket) => _socket = socket;

        /// <summary>An event from the page: method and params ("Page.loadEventFired", ...).</summary>
        public event Action<string, JsonElement>? OnEvent;

        /// <summary>The page's connection ended: the tab or the browser was closed.</summary>
        public CancellationToken Closed => _closed.Token;

        public static async Task<CdpSession> Connect(Uri webSocketDebuggerUrl, CancellationToken ct)
        {
            var socket = new ClientWebSocket();
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
            socket.Options.Proxy = null; // the browser is on 127.0.0.1: an HTTP_PROXY without NO_PROXY would send it away
            try { await socket.ConnectAsync(webSocketDebuggerUrl, ct).ConfigureAwait(false); }
            catch
            {
                socket.Dispose();
                throw;
            }
            var session = new CdpSession(socket);
            _ = Task.Run(session.Receive);
            return session;
        }

        public async Task<JsonElement> Send(string method, object? parameters, TimeSpan timeout)
        {
            if (_closed.IsCancellationRequested) throw new CdpException("The browser page is closed.");
            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;
            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters ?? new { } }, Json);
                await _sendGate.WaitAsync(_closed.Token).ConfigureAwait(false);
                try { await _socket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, _closed.Token).ConfigureAwait(false); }
                finally { _sendGate.Release(); }

                using var limit = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                limit.CancelAfter(timeout);
                using (limit.Token.Register(() => tcs.TrySetCanceled()))
                {
                    try { return await tcs.Task.ConfigureAwait(false); }
                    catch (OperationCanceledException)
                    {
                        throw new CdpException(_closed.IsCancellationRequested
                            ? $"The browser page closed during {method}."
                            : $"The browser did not answer {method} within {timeout.TotalSeconds:0.#} s.");
                    }
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException || ex is WebSocketException || ex is ObjectDisposedException)
            {
                throw new CdpException($"The browser page closed during {method}.");
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        /// <summary>For the synchronous engine contracts (IScreenCapture, IInputSimulator), off the main thread.</summary>
        public JsonElement SendSync(string method, object? parameters, TimeSpan timeout) =>
            Send(method, parameters, timeout).GetAwaiter().GetResult();

        private async Task Receive()
        {
            var buffer = new byte[256 * 1024];
            try
            {
                while (_socket.State == WebSocketState.Open)
                {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), _closed.Token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close) return;
                        message.Write(buffer, 0, result.Count);
                        if (message.Length > MaxMessageBytes) throw new InvalidDataException("A DevTools message passed 128 MB.");
                    } while (!result.EndOfMessage);
                    Dispatch(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
                }
            }
            catch (Exception) { /* closed */ }
            finally
            {
                Close();
            }
        }

        private void Dispatch(string text)
        {
            JsonElement m;
            // Disposed: a JsonDocument rents its buffer from a shared pool, and a screenshot is megabytes of it.
            try { using var document = JsonDocument.Parse(text); m = document.RootElement.Clone(); }
            catch (JsonException) { return; }
            if (m.TryGetProperty("id", out var idElement) && idElement.TryGetInt64(out var id))
            {
                if (!_pending.TryGetValue(id, out var waiting)) return;
                if (m.TryGetProperty("error", out var error))
                    waiting.TrySetException(new CdpException(error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var msg)
                        ? msg.GetString() ?? "error" : error.GetRawText()));
                else
                    waiting.TrySetResult(m.TryGetProperty("result", out var result) ? result : default);
                return;
            }
            if (m.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String)
            {
                try { OnEvent?.Invoke(method.GetString()!, m.TryGetProperty("params", out var p) ? p : default); }
                catch { /* a listener's problem, not the connection's */ }
            }
        }

        public void Close()
        {
            if (_closed.IsCancellationRequested) return;
            try { _closed.Cancel(); } catch (ObjectDisposedException) { }
            foreach (var waiting in _pending.Values) waiting.TrySetCanceled();
        }

        public void Dispose()
        {
            Close();
            try { _socket.Abort(); } catch { }
            _socket.Dispose();
        }
    }
}
