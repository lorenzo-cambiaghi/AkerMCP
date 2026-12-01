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
    /// <summary>Sprites and sounds the server made, imported into the project.</summary>
    public partial class IpcRequestHandler
    {
        private async Task<IpcResponse> HandleImportSprite(IpcRequest request, CancellationToken ct)
        {
            if (_spriteImporter == null)
                return IpcResponse.FailWithCode(request.Id,
                    IpcConstants.ErrorCodes.NotSupported,
                    "Engine does not implement ISpriteImporter.");

            if (request.Binary == null || request.Binary.Length == 0)
                return IpcResponse.Fail(request.Id, "import_sprite called without image bytes (request.Binary empty).");

            var args = ParseArgs(request);

            var importReq = new SpriteImportRequest
            {
                Name = args.TryGetProperty("name", out var n) ? (n.GetString() ?? "sprite") : "sprite",
                Png = request.Binary,
                PixelsPerUnit = args.TryGetProperty("pixels_per_unit", out var ppu) ? (float)ppu.GetDouble() : 100f,
                Filter = args.TryGetProperty("filter", out var f) ? (f.GetString() ?? "smooth") : "smooth",
                ScenePath = args.TryGetProperty("scene_path", out var sp) ? sp.GetString() : null,
            };

            if (args.TryGetProperty("pivot", out var pivot) && pivot.ValueKind == JsonValueKind.Object)
            {
                if (pivot.TryGetProperty("x", out var px)) importReq.PivotX = (float)px.GetDouble();
                if (pivot.TryGetProperty("y", out var py)) importReq.PivotY = (float)py.GetDouble();
            }

            if (args.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.Object)
            {
                if (pos.TryGetProperty("x", out var x)) importReq.PosX = (float)x.GetDouble();
                if (pos.TryGetProperty("y", out var y)) importReq.PosY = (float)y.GetDouble();
                if (pos.TryGetProperty("z", out var z)) importReq.PosZ = (float)z.GetDouble();
            }

            var result = await _dispatcher.RunOnMainThread(
                () => _spriteImporter.ImportSprite(importReq), ct);

            return IpcResponse.Ok(request.Id,
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result, _compactJsonOptions)));
        }

        private async Task<IpcResponse> HandleImportSound(IpcRequest request, CancellationToken ct)
        {
            if (_soundImporter == null)
                return IpcResponse.FailWithCode(request.Id,
                    IpcConstants.ErrorCodes.NotSupported,
                    "Engine does not implement ISoundImporter.");

            if (request.Binary == null || request.Binary.Length == 0)
                return IpcResponse.Fail(request.Id, "import_sound called without WAV bytes (request.Binary empty).");

            var args = ParseArgs(request);

            var req = new SoundImportRequest
            {
                Name = args.TryGetProperty("name", out var n) ? (n.GetString() ?? "sound") : "sound",
                Wav = request.Binary,
                Volume = args.TryGetProperty("volume", out var vol) ? (float)vol.GetDouble() : 1f,
                Loop = args.TryGetProperty("loop", out var lp) && lp.GetBoolean(),
                AutoPlay = args.TryGetProperty("auto_play", out var ap) && ap.GetBoolean(),
                ScenePath = args.TryGetProperty("scene_path", out var sp) ? sp.GetString() : null,
            };

            if (args.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.Object)
            {
                if (pos.TryGetProperty("x", out var x)) req.PosX = (float)x.GetDouble();
                if (pos.TryGetProperty("y", out var y)) req.PosY = (float)y.GetDouble();
                if (pos.TryGetProperty("z", out var z)) req.PosZ = (float)z.GetDouble();
            }

            var result = await _dispatcher.RunOnMainThread(
                () => _soundImporter.ImportSound(req), ct);

            return IpcResponse.Ok(request.Id,
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result, _compactJsonOptions)));
        }
    }
}
