using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AkerMcp.Server.Platform;
using AkerMcp.Shared.Ipc;
using AkerMcp.Shared.Protocol;

namespace AkerMcp.Server
{
    /// <summary>take_screenshot.</summary>
    public partial class ToolRegistry
    {
        private void RegisterScreenshotTools()
        {
            Register("take_screenshot",
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""view"": {
                            ""type"": ""string"",
                            ""enum"": [""game"", ""scene""],
                            ""description"": ""View to capture (default: 'game', or 'scene' with focus_object)""
                        },
                        ""focus_object"": { ""type"": ""string"", ""description"": ""Scene path to frame for this capture"" },
                        ""view_transform"": { ""type"": ""string"", ""description"": ""Color view transform (Blender: Standard, AgX, Filmic, Raw, scene)"" },
                        ""render_engine"": { ""type"": ""string"", ""description"": ""Render engine override (Blender: EEVEE, WORKBENCH, CYCLES)"" },
                        ""width"": { ""type"": ""integer"", ""description"": ""Render width in pixels"" },
                        ""height"": { ""type"": ""integer"", ""description"": ""Render height in pixels"" },
                        ""samples"": { ""type"": ""integer"", ""description"": ""Render sample count"" },
                        ""camera"": { ""type"": ""string"", ""description"": ""Camera scene path to render from (Blender)"" },
                        ""transparent"": { ""type"": ""boolean"", ""description"": ""Transparent background (Blender)"" },
                        ""save_path"": { ""type"": ""string"", ""description"": ""Absolute .png path: the capture at full size, lossless"" }
                    }
                }"),
                HandleTakeScreenshot);
        }

        private async Task<ToolResult> HandleTakeScreenshot(JsonElement? args, CancellationToken ct)
        {
            string? savePath = null;
            if (args is JsonElement a && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("save_path", out var sp))
            {
                savePath = sp.ValueKind == JsonValueKind.String ? sp.GetString()?.Trim() : null;
                if (string.IsNullOrWhiteSpace(savePath))
                    return ToolResult.Error("save_path is empty: provide a target file path (e.g. 'C:/tmp/preview.png').");
                // take_screenshot is a read-only tool, and clients treat it as one: what it writes is a PNG of its own,
                // at a path that says where, never some other file a mistyped path names. A relative path would land
                // in the server's working folder, which the AI does not know.
                if (!System.IO.Path.IsPathFullyQualified(savePath!) || !savePath!.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                    return ToolResult.Error($"save_path takes an absolute path to a .png file (e.g. 'C:/tmp/preview.png'), not '{savePath}'.");
                if (System.IO.File.Exists(savePath) && !ImageProcessor.IsPngFile(savePath))
                    return ToolResult.Error($"save_path '{savePath}' is a file that is not a PNG: it was left as it is. Pick another path.");
            }

            var (rawImage, jpeg, error) = await CaptureFrame(args, ct);
            if (jpeg == null || rawImage == null)
                return ToolResult.Error(error ?? "Screenshot failed.");

            var content = new List<ContentItem>();
            if (savePath != null)
            {
                try
                {
                    var fullPath = System.IO.Path.GetFullPath(savePath);
                    var dir = System.IO.Path.GetDirectoryName(fullPath);
                    if (!string.IsNullOrEmpty(dir))
                        System.IO.Directory.CreateDirectory(dir);
                    var (png, w, h) = ImageProcessor.EnsurePng(rawImage);
                    System.IO.File.WriteAllBytes(fullPath, png);
                    content.Add(ContentItem.FromText($"Saved full-resolution PNG ({w}x{h}, {png.Length} bytes) to {fullPath}"));
                }
                catch (Exception ex)
                {
                    return ToolResult.Error($"Failed to save PNG to '{savePath}': {ex.Message}");
                }
            }

            content.Add(ContentItem.FromImage(Convert.ToBase64String(jpeg), "image/jpeg"));
            return new ToolResult { Content = content };
        }
    }
}
