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
    /// <summary>Placeholder assets made by the server: sprites, sounds, music, primitives.</summary>
    public partial class ToolRegistry
    {
        private void RegisterAuthoringTools()
        {
            Register("create_sprite", ToolDocs.Describe("create_sprite"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""name"": { ""type"": ""string"", ""description"": ""Asset name (no extension)"" },
                        ""spec"": { ""type"": ""object"", ""description"": ""The shape-spec (see description)"" },
                        ""width_px"": { ""type"": ""integer"", ""description"": ""Output width in pixels (default: spec width)"" },
                        ""height_px"": { ""type"": ""integer"", ""description"": ""Output height in pixels (default: spec height)"" },
                        ""pixels_per_unit"": { ""type"": ""number"", ""description"": ""Engine pixels-per-unit (default: 100)"" },
                        ""pivot"": { ""type"": ""object"", ""description"": ""Pivot 0..1, e.g. {\""x\"":0.5,\""y\"":0.5} (default center)"" },
                        ""filter"": { ""type"": ""string"", ""enum"": [""smooth"", ""point""], ""description"": ""Texture filtering (default: smooth)"" },
                        ""scene_path"": { ""type"": ""string"", ""description"": ""Optional: place a sprite node under this path after import"" },
                        ""position"": { ""type"": ""object"", ""description"": ""Optional placement position, e.g. {\""x\"":0,\""y\"":0,\""z\"":0}"" }
                    },
                    ""required"": [""name"", ""spec""]
                }"),
                HandleCreateSprite);

            Register("create_sound", ToolDocs.Describe("create_sound"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""name"": { ""type"": ""string"" },
                        ""spec"": {
                            ""type"": ""object"",
                            ""properties"": {
                                ""wave"": { ""type"": ""string"", ""enum"": [""square"", ""saw"", ""sine"", ""triangle"", ""noise""] },
                                ""freq"": { ""type"": ""number"", ""description"": ""Hz; on noise it sets the grain, low = rumble, high = hiss"" },
                                ""freq_sweep"": { ""type"": ""number"" },
                                ""attack"": { ""type"": ""number"" }, ""sustain"": { ""type"": ""number"" }, ""decay"": { ""type"": ""number"" },
                                ""decay_curve"": { ""type"": ""string"", ""enum"": [""exponential"", ""linear""] },
                                ""duration"": { ""type"": ""number"" }, ""volume"": { ""type"": ""number"" },
                                ""punch"": { ""type"": ""number"", ""description"": ""0-1 extra amplitude at the start"" },
                                ""lowpass"": { ""type"": ""number"", ""description"": ""Hz cutoff, 0 = open; the main cure for harshness"" },
                                ""lowpass_sweep"": { ""type"": ""number"", ""description"": ""octaves per second"" },
                                ""resonance"": { ""type"": ""number"", ""description"": ""0-1, emphasis at the cutoff"" },
                                ""highpass"": { ""type"": ""number"" },
                                ""duty"": { ""type"": ""number"", ""description"": ""square only, 0.01-0.99"" },
                                ""duty_sweep"": { ""type"": ""number"" },
                                ""arpeggio"": { ""type"": ""number"", ""description"": ""pitch multiplier applied once, e.g. 1.5"" },
                                ""arpeggio_delay"": { ""type"": ""number"" },
                                ""repeat"": { ""type"": ""number"", ""description"": ""retriggers per second"" },
                                ""vibrato_depth"": { ""type"": ""number"" }, ""vibrato_rate"": { ""type"": ""number"" },
                                ""phaser_offset"": { ""type"": ""number"" }, ""phaser_sweep"": { ""type"": ""number"" },
                                ""sample_rate"": { ""type"": ""integer"" }
                            }
                        },
                        ""scene_path"": { ""type"": ""string"" },
                        ""position"": { ""type"": ""object"" },
                        ""volume"": { ""type"": ""number"" },
                        ""loop"": { ""type"": ""boolean"" },
                        ""auto_play"": { ""type"": ""boolean"" }
                    },
                    ""required"": [""name"", ""spec""]
                }"),
                HandleCreateSound);

            Register("create_music", ToolDocs.Describe("create_music"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""name"": { ""type"": ""string"" },
                        ""spec"": {
                            ""type"": ""object"",
                            ""properties"": {
                                ""engine"": {
                                    ""type"": ""string"",
                                    ""enum"": [""chiptune"", ""soundfont""],
                                    ""description"": ""chiptune (default, always available) or soundfont for sampled General MIDI instruments""
                                },
                                ""bpm"": { ""type"": ""number"" },
                                ""steps_per_beat"": { ""type"": ""integer"", ""description"": ""default 4, so one step is a sixteenth"" },
                                ""repeat"": { ""type"": ""integer"", ""description"": ""play the whole score N times (1-8)"" },
                                ""volume"": { ""type"": ""number"" },
                                ""channels"": {
                                    ""type"": ""array"",
                                    ""items"": {
                                        ""type"": ""object"",
                                        ""properties"": {
                                            ""instrument"": { ""type"": ""string"", ""description"": ""chiptune: lead, bass, pad, arp, pluck, drums. soundfont: also piano, strings, trumpet, flute, guitar, choir, organ, harp and any GM program number"" },
                                            ""notes"": { ""type"": ""string"" },
                                            ""volume"": { ""type"": ""number"" }
                                        },
                                        ""required"": [""instrument"", ""notes""]
                                    }
                                },
                                ""sample_rate"": { ""type"": ""integer"" }
                            },
                            ""required"": [""channels""]
                        },
                        ""scene_path"": { ""type"": ""string"" },
                        ""position"": { ""type"": ""object"" },
                        ""volume"": { ""type"": ""number"" },
                        ""loop"": { ""type"": ""boolean"" },
                        ""auto_play"": { ""type"": ""boolean"" }
                    },
                    ""required"": [""name"", ""spec""]
                }"),
                HandleCreateMusic);

            Register("add_primitive", ToolDocs.Describe("add_primitive"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""id"": { ""type"": ""string"", ""description"": ""primitive id (omit to list the catalog)"" },
                        ""path"": { ""type"": ""string"", ""description"": ""optional target file path (defaults per primitive)"" }
                    }
                }"),
                HandleAddPrimitive);
        }

        private async Task<ToolResult> HandleCreateSprite(JsonElement? args, CancellationToken ct)
        {
            if (args is not JsonElement a || a.ValueKind != JsonValueKind.Object)
                return ToolResult.Error("Missing arguments.");

            if (!a.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(nameEl.GetString()))
                return ToolResult.Error("Missing required 'name'.");
            var name = nameEl.GetString()!;

            if (!a.TryGetProperty("spec", out var spec) || spec.ValueKind != JsonValueKind.Object)
                return ToolResult.Error("Missing required 'spec' (shape-spec object).");

            // Target px defaults to the spec's logical size (1:1), else 128.
            // Read as double then round, so specs that use floats (e.g. "width": 64.0) don't throw.
            int specW = ReadDim(spec, "width", 128);
            int specH = ReadDim(spec, "height", 128);
            int width = ReadDim(a, "width_px", specW);
            int height = ReadDim(a, "height_px", specH);

            byte[] png;
            try
            {
                png = SpriteRasterizer.RenderToPng(spec, width, height);
            }
            catch (Exception ex)
            {
                return ToolResult.Error($"Rasterization failed: {ex.Message}");
            }

            // Build metadata with the snake_case keys the engine handler reads.
            var metadata = new Dictionary<string, object?> { ["name"] = name };
            if (a.TryGetProperty("pixels_per_unit", out var ppu) && ppu.ValueKind == JsonValueKind.Number)
                metadata["pixels_per_unit"] = ppu.GetDouble();
            if (a.TryGetProperty("filter", out var filt) && filt.ValueKind == JsonValueKind.String)
                metadata["filter"] = filt.GetString();
            if (a.TryGetProperty("pivot", out var pivot) && pivot.ValueKind == JsonValueKind.Object)
                metadata["pivot"] = JsonSerializer.Deserialize<Dictionary<string, double>>(pivot.GetRawText());
            if (a.TryGetProperty("scene_path", out var sp) && sp.ValueKind == JsonValueKind.String)
                metadata["scene_path"] = sp.GetString();
            if (a.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.Object)
                metadata["position"] = JsonSerializer.Deserialize<Dictionary<string, double>>(pos.GetRawText());

            var metadataJson = JsonSerializer.Serialize(metadata);

            var result = await _engine.ForwardSpriteImport(metadataJson, png, ct, timeoutMs: 60_000);
            return result;
        }

        private Task<ToolResult> HandleCreateSound(JsonElement? args, CancellationToken ct)
            => HandleCreateAudio(args, ct, SoundSynthesizer.RenderToWav, "sound-spec");

        private Task<ToolResult> HandleCreateMusic(JsonElement? args, CancellationToken ct)
        {
            // A looped clip is rendered to exactly its length, with the release tail folded onto
            // the start: a tail left at the end delays every downbeat after the first.
            bool loop = args is JsonElement a && a.ValueKind == JsonValueKind.Object
                        && a.TryGetProperty("loop", out var lp) && lp.ValueKind == JsonValueKind.True;
            // Async under the hood: the SoundFont engine may have to fetch its font. The fetch
            // runs in the background and a call waits for it at most 30 s, so the pipe is held
            // no longer than that. Chiptune never touches it.
            return HandleCreateAudio(args, ct, spec => MusicSequencer.RenderToWavAsync(spec, loop, ct)
                                                                     .GetAwaiter().GetResult(), "score");
        }

        /// <summary>
        /// Render a spec to WAV and hand it to the engine's importer. Shared by create_sound
        /// and create_music because everything except the renderer is the same: both produce
        /// mono WAV bytes and both ride the existing import_sound channel, so a whole second
        /// tool costs no protocol at all.
        /// </summary>
        private async Task<ToolResult> HandleCreateAudio(
            JsonElement? args, CancellationToken ct, Func<JsonElement, byte[]> render, string specName)
        {
            if (args is not JsonElement a || a.ValueKind != JsonValueKind.Object)
                return ToolResult.Error("Missing arguments.");

            if (!a.TryGetProperty("name", out var nameEl) || nameEl.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(nameEl.GetString()))
                return ToolResult.Error("Missing required 'name'.");
            var name = nameEl.GetString()!;

            if (!a.TryGetProperty("spec", out var spec) || spec.ValueKind != JsonValueKind.Object)
                return ToolResult.Error($"Missing required 'spec' ({specName} object).");

            byte[] wav;
            try { wav = render(spec); }
            catch (Exception ex) { return ToolResult.Error($"Audio synthesis failed: {ex.Message}"); }

            var metadata = new Dictionary<string, object?> { ["name"] = name };
            if (a.TryGetProperty("volume", out var v) && v.ValueKind == JsonValueKind.Number)
                metadata["volume"] = v.GetDouble();
            if (a.TryGetProperty("loop", out var lp) && (lp.ValueKind == JsonValueKind.True || lp.ValueKind == JsonValueKind.False))
                metadata["loop"] = lp.GetBoolean();
            if (a.TryGetProperty("auto_play", out var ap) && (ap.ValueKind == JsonValueKind.True || ap.ValueKind == JsonValueKind.False))
                metadata["auto_play"] = ap.GetBoolean();
            if (a.TryGetProperty("scene_path", out var sp) && sp.ValueKind == JsonValueKind.String)
                metadata["scene_path"] = sp.GetString();
            if (a.TryGetProperty("position", out var pos) && pos.ValueKind == JsonValueKind.Object)
                metadata["position"] = JsonSerializer.Deserialize<Dictionary<string, double>>(pos.GetRawText());

            var metadataJson = JsonSerializer.Serialize(metadata);
            return await _engine.ForwardSoundImport(metadataJson, wav, ct, timeoutMs: 60_000);
        }

        private async Task<ToolResult> HandleAddPrimitive(JsonElement? args, CancellationToken ct)
        {
            var a = args ?? default;
            string? id = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("id", out var idEl)
                && idEl.ValueKind == JsonValueKind.String ? idEl.GetString() : null;

            // No id -> list the catalog.
            if (string.IsNullOrWhiteSpace(id))
            {
                var list = PrimitiveCatalog.All.Select(p => new
                {
                    id = p.Id,
                    summary = p.Summary,
                    fields = p.Variants.ToDictionary(v => v.Key, v => v.Value.Fields),
                });
                return ToolResult.Text("Available gameplay primitives (call add_primitive with an 'id'):\n" +
                    JsonSerializer.Serialize(list, _jsonOptions));
            }

            var prim = PrimitiveCatalog.Find(id!);
            if (prim == null)
                return ToolResult.Error($"Unknown primitive '{id}'. Available: {string.Join(", ", PrimitiveCatalog.All.Select(p => p.Id))}.");

            // Which engine, from the connection itself, waiting out a reconnect first (add_primitive right after a
            // refresh_scripts lands in a Unity domain reload). It used to read the project info without waiting and,
            // finding nothing, assume Unity: a Godot editor that was reconnecting got Unity C# written into it.
            if (!_engine.IsConnected && !await _engine.WaitForConnection(20_000, ct).ConfigureAwait(false))
                return ToolResult.Error($"{EngineConnection.EngineDisconnectedPrefix} No engine connected, so there is no " +
                                        "engine to pick the primitive's variant for. Retry once the editor is up.");
            var engineKey = PrimitiveCatalog.EngineKey(_engine.ConnectedEngine?.Engine ?? "")
                            ?? PrimitiveCatalog.EngineKey(await _engine.ForwardResourceRead(IpcConstants.Methods.GetProjectInfo, ct));
            if (engineKey == null)
                return ToolResult.Error($"The connected engine ('{_engine.ConnectedEngine?.Engine}') has no primitives " +
                                        $"(available for: {string.Join(", ", prim.Variants.Keys)}).");
            if (!prim.Variants.TryGetValue(engineKey, out var variant))
                return ToolResult.Error($"No '{id}' variant for engine '{engineKey}' yet (available for: {string.Join(", ", prim.Variants.Keys)}).");

            // An empty path is no path: the variant's default, not a write to "".
            var requested = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("path", out var pEl)
                && pEl.ValueKind == JsonValueKind.String ? pEl.GetString() : null;
            var path = PrimitivePath(engineKey, variant, requested, out var pathError);
            if (path == null) return ToolResult.Error(pathError!);

            var writeArgs = JsonSerializer.SerializeToElement(new { path, content = variant.Source });
            var res = await _engine.ForwardToolCall(IpcConstants.Methods.WriteScript, writeArgs, ct);
            if (res.IsError) return res;

            var writeText = res.Content.Count > 0 ? res.Content[0].Text : "";
            return ToolResult.Text(
                $"Added primitive '{prim.Id}' -> {path}\n{writeText}\n" +
                $"Configurable fields: {string.Join(", ", variant.Fields)}\n" +
                $"NEXT: {PrimitiveNext(variant, path)}");
        }
    }
}
