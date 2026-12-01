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
    /// <summary>Scene files and script files.</summary>
    public partial class IpcRequestHandler
    {
        private async Task<string> HandleNewScene(IpcRequest request, CancellationToken ct)
        {
            if (_sceneManager == null) return ErrorJson("Scene management not available on this engine.");
            var args = ParseArgs(request);
            bool twoD = !args.TryGetProperty("two_d", out var t) || t.GetBoolean();
            string? savePath = args.TryGetProperty("save_path", out var sp) ? sp.GetString() : null;
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_sceneManager.NewScene(twoD, savePath), _compactJsonOptions), ct);
        }

        private async Task<string> HandleOpenScene(IpcRequest request, CancellationToken ct)
        {
            if (_sceneManager == null) return ErrorJson("Scene management not available on this engine.");
            var args = ParseArgs(request);
            var path = args.GetProperty("path").GetString()!;
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_sceneManager.OpenScene(path), _compactJsonOptions), ct);
        }

        private async Task<string> HandleSaveScene(IpcRequest request, CancellationToken ct)
        {
            if (_sceneManager == null) return ErrorJson("Scene management not available on this engine.");
            var args = ParseArgs(request);
            string? path = args.TryGetProperty("path", out var p) ? p.GetString() : null;
            return await _dispatcher.RunOnMainThread(
                () => JsonSerializer.Serialize(_sceneManager.SaveScene(path), _compactJsonOptions), ct);
        }

        private async Task<string> HandleWriteScript(IpcRequest request, CancellationToken ct)
        {
            if (_editorContext == null)
                return ErrorJson("Editor context not available; cannot resolve the project path.");

            var args = ParseArgs(request);
            var rel = args.GetProperty("path").GetString()!;
            var content = args.TryGetProperty("content", out var c) ? (c.GetString() ?? "") : "";

            return await _dispatcher.RunOnMainThread(() =>
            {
                // GetProjectPath returns a directory on Unity/Godot but the .sln file on
                // Stride — normalize to a directory either way.
                var root = _editorContext.GetProjectPath();
                if (string.IsNullOrWhiteSpace(root))
                    throw new RequestFailure("write_script: the editor reports no project path, so there is nowhere to write.");
                if (System.IO.File.Exists(root))
                    root = System.IO.Path.GetDirectoryName(root) ?? root;
                root = System.IO.Path.GetFullPath(root);

                // Resolved before it is checked: "../../x.cs" and an absolute path wrote anywhere the editor could reach.
                var full = System.IO.Path.GetFullPath(System.IO.Path.IsPathRooted(rel)
                    ? rel
                    : System.IO.Path.Combine(root, rel));
                if (!IsInside(full, root))
                    throw new RequestFailure($"write_script refuses '{rel}': it resolves to {full}, outside the project at {root}.");

                var dir = System.IO.Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir))
                    System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(full, content);

                return JsonSerializer.Serialize(new { written = true, path = full }, _compactJsonOptions);
            }, ct);
        }

        /// <summary>
        /// <paramref name="path"/> lies under <paramref name="root"/> (both full paths). The comparison ignores case where
        /// the file system does — Windows, and macOS by default — or an absolute path into the project typed in another case
        /// (c:\proj against C:\Proj) would be refused.
        /// </summary>
        private static bool IsInside(string path, string root)
        {
            var comparison = RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var prefix = root.EndsWith(System.IO.Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                         || root.EndsWith(System.IO.Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? root
                : root + System.IO.Path.DirectorySeparatorChar;
            return path.StartsWith(prefix, comparison);
        }
    }
}
