using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Server
{
    /// <summary>
    /// Resolves which <see cref="EngineConnection"/> serves a tool call.
    /// <para>
    /// Multiple agents often share one MCP server process. Relying on one mutable session-wide pin lets two agents
    /// steal each other's Blender or editor instance. Passing <c>engine</c> (label, pid, engine name, or pipe) on a
    /// call routes that call through a dedicated pooled connection without mutating the primary connection's pin.
    /// Omitting <c>engine</c> uses the primary connection, the session's engine: the one pinned, or else the one it
    /// connected to first, which every reconnect goes back to. Only when nothing is pinned or connected yet and several
    /// engines run does the call fail, instead of guessing.
    /// </para>
    /// </summary>
    public sealed class EngineConnectionPool : IDisposable
    {
        private readonly EngineConnection _primary;
        private readonly ConcurrentDictionary<string, EngineConnection> _secondary =
            new ConcurrentDictionary<string, EngineConnection>(StringComparer.OrdinalIgnoreCase);
        private bool _disposed;

        public EngineConnectionPool(EngineConnection primary)
        {
            _primary = primary ?? throw new ArgumentNullException(nameof(primary));
        }

        public async Task<(EngineConnection? engine, string? error)> ResolveAsync(string? targetEngine, CancellationToken ct)
        {
            var requested = string.IsNullOrWhiteSpace(targetEngine) ? null : targetEngine!.Trim();

            if (requested == null)
            {
                // The session's engine: pinned (engine_status, AKER_MCP_ENGINE), or the one it connected to first while
                // that one runs, also when a second editor opens later or it is reloading right now.
                if (_primary.PinnedEngine != null || _primary.LiveSessionEngine != null)
                    return (_primary, null);

                var running = EngineConnection.DiscoverEngines();
                if (running.Count <= 1)
                    return (_primary, null);

                return (null,
                    $"Multiple engines are running ({FormatEngines(running)}), this session is not connected to one yet, " +
                    "and no 'engine' was specified on this call. Pass engine: \"<name|pid>\" on the call, or pin one for " +
                    "this session with engine_status.");
            }

            var available = EngineConnection.DiscoverEngines();
            var matching = available.FindAll(e => e.Is(requested));
            if (matching.Count == 0)
            {
                var found = available.Count == 0
                    ? "No engines are currently running."
                    : $"Running engines: {FormatEngines(available)}.";
                return (null,
                    $"No running engine matches '{requested}' (server v{ServerVersion.Product}). {found} " +
                    SupportedEngines.LauncherHint(requested));
            }

            if (matching.Count > 1)
            {
                return (null,
                    $"Engine target '{requested}' is ambiguous — matches {matching.Count} running instances: {FormatEngines(matching)}. " +
                    "Target one uniquely by its --name label, pid, or pipe.");
            }

            var chosen = matching[0];
            if (_primary.ConnectedEngine is { } current &&
                string.Equals(current.Pipe, chosen.Pipe, StringComparison.OrdinalIgnoreCase))
            {
                return (_primary, null);
            }

            var conn = _secondary.GetOrAdd(chosen.Pipe, pipe => new EngineConnection { PinnedEngine = pipe });
            if (!conn.IsConnected)
            {
                var connected = await conn.TryDiscoverAndConnect(ct).ConfigureAwait(false);
                if (!connected || !conn.IsConnected)
                {
                    if (_secondary.TryRemove(chosen.Pipe, out var dead))
                        dead.Dispose();
                    return (null,
                        $"Could not connect to engine {chosen} (pipe '{chosen.Pipe}'). " +
                        "Check that the instance is still running and responsive.");
                }
            }

            PruneDead(available);
            return (conn, null);
        }

        private void PruneDead(List<EngineConnection.EngineIdentity> live)
        {
            var livePipes = new HashSet<string>(live.Select(e => e.Pipe), StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _secondary)
            {
                if (!livePipes.Contains(kv.Key) && !kv.Value.IsConnected && _secondary.TryRemove(kv.Key, out var dead))
                    dead.Dispose();
            }
        }

        private static string FormatEngines(List<EngineConnection.EngineIdentity> engines) =>
            string.Join(", ", engines.Select(e =>
                e.Project != null ? $"{e.Engine} (name='{e.Project}', pid={e.Pid})" : $"{e.Engine} (pid={e.Pid})"));

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var kv in _secondary)
                kv.Value.Dispose();
            _secondary.Clear();
        }
    }
}
