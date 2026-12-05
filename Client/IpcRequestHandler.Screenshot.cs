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
    /// <summary>Screenshots and the editor's window.</summary>
    public partial class IpcRequestHandler
    {
        private async Task<IpcResponse> HandleTakeScreenshot(IpcRequest request, CancellationToken ct)
        {
            if (_screenCapture == null)
                return IpcResponse.FailWithCode(request.Id,
                    IpcConstants.ErrorCodes.NotSupported,
                    "Engine does not implement IScreenCapture.");

            var args = ParseArgs(request);
            // take_framed_screenshot is take_screenshot with focus_object, under a name of its own: a plugin older than
            // focus_object answers "Unknown method" instead of a picture that was never framed.
            var framed = request.Method == IpcConstants.Methods.TakeFramedScreenshot;
            var focus = ReadOptString(args, "focus_object");
            var viewType = ReadOptString(args, "view") ?? (framed ? "scene" : "game");
            if (framed && string.IsNullOrWhiteSpace(focus))
                return IpcResponse.Fail(request.Id, "focus_object is empty: name the scene path of the object to frame.");

            var options = new ScreenCaptureOptions
            {
                ViewType = viewType,
                FocusObject = string.IsNullOrWhiteSpace(focus) ? null : focus,
                Width = ReadOptInt(args, "width"),
                Height = ReadOptInt(args, "height"),
                Samples = ReadOptInt(args, "samples"),
                RenderEngine = ReadOptString(args, "render_engine"),
                ViewTransform = ReadOptString(args, "view_transform"),
                Camera = ReadOptString(args, "camera"),
                Transparent = ReadOptBool(args, "transparent"),
                FullResolution = ReadOptBool(args, "full_resolution") ?? (!string.IsNullOrWhiteSpace(ReadOptString(args, "save_path")) ? true : (bool?)null),
            };

            // Engines with rich capture options (e.g. Blender over remote) handle framing and render overrides directly.
            if (_screenCapture is IScreenCaptureWithOptions richCapture && (options.HasOverrides || framed))
            {
                var richCaptured = await _dispatcher.RunOnMainThread(() => richCapture.CaptureView(options), ct);
                if (richCaptured == null)
                    return IpcResponse.Fail(request.Id, "Engine capture returned null.");
                var (richBytes, richContentType) = richCaptured.Value;
                if (richBytes == null || richBytes.Length == 0)
                    return IpcResponse.Fail(request.Id, "Engine capture returned empty bytes.");
                return IpcResponse.Binary(request.Id, richBytes, richContentType);
            }

            IViewFraming? framing = null;
            if (framed)
            {
                if (viewType != "scene")
                    return IpcResponse.Fail(request.Id,
                        "focus_object frames the Scene view; the Game view shows what the game's camera sees. Pass view 'scene', " +
                        "or move the game camera with set_property.");
                framing = _screenCapture as IViewFraming;
                if (framing == null)
                    return IpcResponse.FailWithCode(request.Id, IpcConstants.ErrorCodes.NotSupported,
                        "This engine cannot frame an object in its editor view (focus_object). Take the screenshot without it, " +
                        "or move the editor camera with execute.");
            }

            // A capture another process takes (a Godot game's own frame) comes back through the main thread: asked off it.
            (byte[] bytes, string contentType)? captured = null;
            if (framing == null && _screenCapture is IAsyncScreenCapture asyncCapture)
                captured = await asyncCapture.CaptureViewAsync(viewType, ct).ConfigureAwait(false);
            captured ??= await _dispatcher.RunOnMainThread(() =>
            {
                if (framing == null) return _screenCapture.CaptureView(viewType);
                var node = _sceneGraph.GetNode(focus!) ?? throw new RequestFailure($"Object not found: {focus}");
                using (framing.FrameInSceneView(node))
                    return _screenCapture.CaptureView(viewType);
            }, ct);

            if (captured == null)
                return IpcResponse.Fail(request.Id, "Engine capture returned null.");

            var (bytes, contentType) = captured.Value;
            if (bytes == null || bytes.Length == 0)
                return IpcResponse.Fail(request.Id, "Engine capture returned empty bytes.");

            return IpcResponse.Binary(request.Id, bytes, contentType);
        }

        private static string? ReadOptString(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;

        private static int? ReadOptInt(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
                ? n : null;

        private static bool? ReadOptBool(JsonElement args, string name) =>
            args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)
                ? v.GetBoolean() : null;

        private string HandleGetWindowInfo()
        {
            // An engine in another process names its own window, or none: never this process's, which is not the engine.
            if (_capabilities is IEngineWindow other)
                return JsonSerializer.Serialize(new
                {
                    pid = other.ProcessId,
                    windowHandle = 0L,
                    windowTitle = other.WindowTitle ?? "",
                    windowTitlePrefix = other.WindowTitle ?? "",
                }, _jsonOptions);

            var process = System.Diagnostics.Process.GetCurrentProcess();
            process.Refresh();

            var handle = process.MainWindowHandle.ToInt64();
            return JsonSerializer.Serialize(new
            {
                pid = process.Id,
                windowHandle = handle,
                windowTitle = process.MainWindowTitle,
                // Used by the macOS OS-level fallback to disambiguate the engine's
                // main window from its other windows (e.g. inspector palettes).
                windowTitlePrefix = _capabilities.EngineName
            }, _jsonOptions);
        }
    }
}
