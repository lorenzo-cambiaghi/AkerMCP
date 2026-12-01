using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Shared.Abstraction;
using AkerMcp.Shared.Ipc;
using AkerMcp.Shared.Protocol;
using AkerMcp.Shared.Reflection;
using AkerMcp.Shared.Serialization;

namespace AkerMcp.Client
{
    /// <summary>Platforms and builds.</summary>
    public partial class IpcRequestHandler
    {
        private async Task<string> HandleListPlatforms(CancellationToken ct)
        {
            if (_buildManager == null) return BuildNotSupportedJson();
            return await _dispatcher.RunOnMainThread(() =>
                JsonSerializer.Serialize(new { platforms = _buildManager.GetPlatforms() }, _jsonOptions), ct);
        }

        private async Task<string> HandleGetPlatformSettings(IpcRequest request, CancellationToken ct)
        {
            if (_buildManager == null) return BuildNotSupportedJson();
            var args = ParseArgs(request);
            var platform = args.GetProperty("platform").GetString()!;
            return await _dispatcher.RunOnMainThread(() =>
                JsonSerializer.Serialize(_buildManager.GetPlatformSettings(platform), _compactJsonOptions), ct);
        }

        private async Task<string> HandleSetPlatformSettings(IpcRequest request, CancellationToken ct)
        {
            if (_buildManager == null) return BuildNotSupportedJson();
            var args = ParseArgs(request);
            var platform = args.GetProperty("platform").GetString()!;
            var values = new Dictionary<string, string>();
            if (args.TryGetProperty("settings", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in s.EnumerateObject())
                    values[p.Name] = p.Value.ValueKind == JsonValueKind.String
                        ? (p.Value.GetString() ?? "")
                        : p.Value.GetRawText();
            }
            return await _dispatcher.RunOnMainThread(() =>
                JsonSerializer.Serialize(_buildManager.SetPlatformSettings(platform, values), _compactJsonOptions), ct);
        }

        private async Task<string> HandleSwitchBuildTarget(IpcRequest request, CancellationToken ct)
        {
            if (_buildManager == null) return BuildNotSupportedJson();
            var args = ParseArgs(request);
            var platform = args.GetProperty("platform").GetString()!;
            return await _dispatcher.RunOnMainThread(() =>
                JsonSerializer.Serialize(_buildManager.SwitchPlatform(platform), _compactJsonOptions), ct);
        }

        private async Task<string> HandleBuildPlayer(IpcRequest request, (object connection, int id) key, CancellationToken ct)
        {
            if (_buildManager == null) return BuildNotSupportedJson();
            var args = ParseArgs(request);
            var req = new BuildRequest
            {
                Platform = args.GetProperty("platform").GetString()!,
                OutputPath = args.GetProperty("output_path").GetString()!,
                Development = args.TryGetProperty("development", out var dev) && dev.GetBoolean(),
                Scenes = args.TryGetProperty("scenes", out var sc) && sc.ValueKind == JsonValueKind.Array
                    ? sc.EnumerateArray().Select(e => e.GetString() ?? "").Where(x => x.Length > 0).ToArray()
                    : null
            };
            if (_buildManager is IAsyncBuildManager asyncBuild)
            {
                // Off the main thread: the editor stays usable while the build runs, and cancel_request can stop it.
                using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _cancellable[key] = cancel;
                if (_earlyCancels.TryRemove(key, out _)) cancel.Cancel();
                try
                {
                    return JsonSerializer.Serialize(await asyncBuild.BuildAsync(req, cancel.Token).ConfigureAwait(false), _compactJsonOptions);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    return JsonSerializer.Serialize(new BuildResult
                    {
                        Success = false,
                        Error = "The build was cancelled; a build process that had started was stopped.",
                    }, _compactJsonOptions);
                }
                finally
                {
                    // Only this entry: a request with the same key registered since is not this one's to remove.
                    ((ICollection<KeyValuePair<(object, int), CancellationTokenSource>>)_cancellable)
                        .Remove(new KeyValuePair<(object, int), CancellationTokenSource>(key, cancel));
                }
            }
            return await _dispatcher.RunOnMainThread(() =>
                JsonSerializer.Serialize(_buildManager.Build(req), _compactJsonOptions), ct);
        }

        private string BuildNotSupportedJson()
            => JsonSerializer.Serialize(new
            {
                error = "Platform/build operations not available. Engine plugin does not provide an IBuildManager."
            }, _jsonOptions);
    }
}
