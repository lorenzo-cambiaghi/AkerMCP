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
                        ""transparent"": { ""type"": ""boolean"", ""description"": ""Transparent background (Blender)"" }
                    }
                }"),
                HandleTakeScreenshot);
        }

        private async Task<ToolResult> HandleTakeScreenshot(JsonElement? args, CancellationToken ct)
        {
            var (jpeg, error) = await CaptureFrameJpeg(args, ct);
            if (jpeg == null)
                return ToolResult.Error(error ?? "Screenshot failed.");

            var base64 = Convert.ToBase64String(jpeg);
            return new ToolResult
            {
                Content = new List<ContentItem> { ContentItem.FromImage(base64, "image/jpeg") }
            };
        }
    }
}
