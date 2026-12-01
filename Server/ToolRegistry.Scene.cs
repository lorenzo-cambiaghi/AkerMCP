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
    /// <summary>Scene tools: look at objects and assets, change them, create and delete them.</summary>
    public partial class ToolRegistry
    {
        private void RegisterSceneTools()
        {
            Register("inspect", ToolDocs.Describe("inspect"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""target"": { ""type"": ""string"", ""description"": ""Scene path (e.g. '/Player') or type name"" },
                        ""depth"": { ""type"": ""integer"", ""description"": ""Inspection depth (default: 1)"" },
                        ""include_methods"": { ""type"": ""boolean"", ""description"": ""Include method signatures"" },
                        ""filter"": { ""type"": ""string"", ""description"": ""Regex filter on names"" }
                    },
                    ""required"": [""target""]
                }"),
                (args, ct) => _engine.ForwardToolCall("inspect", args, ct),
                new ToolAnnotations { ReadOnlyHint = true });

            Register("get_property", ToolDocs.Describe("get_property"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""object_path"": { ""type"": ""string"", ""description"": ""Scene path to the object"" },
                        ""property_path"": { ""type"": ""string"", ""description"": ""Dot-notation property path (e.g. 'position.x')"" }
                    },
                    ""required"": [""object_path"", ""property_path""]
                }"),
                (args, ct) => _engine.ForwardToolCall("get_property", args, ct),
                new ToolAnnotations { ReadOnlyHint = true });

            Register("set_property", ToolDocs.Describe("set_property"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""object_path"": { ""type"": ""string"", ""description"": ""Scene path to the object"" },
                        ""property_path"": { ""type"": ""string"", ""description"": ""Dot-notation property path"" },
                        ""value"": { ""description"": ""Value to set (can be number, string, bool, or object)"" }
                    },
                    ""required"": [""object_path"", ""property_path"", ""value""]
                }"),
                (args, ct) => _engine.ForwardToolCall("set_property", args, ct));

            Register("set_properties", ToolDocs.Describe("set_properties"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""edits"": {
                            ""type"": ""array"",
                            ""maxItems"": 64,
                            ""items"": {
                                ""type"": ""object"",
                                ""properties"": {
                                    ""object_path"": { ""type"": ""string"" },
                                    ""property_path"": { ""type"": ""string"" },
                                    ""value"": {}
                                },
                                ""required"": [""object_path"", ""property_path"", ""value""]
                            }
                        }
                    },
                    ""required"": [""edits""]
                }"),
                SetProperties);

            Register("search_assets", ToolDocs.Describe("search_assets"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""query"": { ""type"": ""string"" },
                        ""type"": { ""type"": ""string"" },
                        ""max_results"": { ""type"": ""integer"" }
                    }
                }"),
                async (args, ct) =>
                {
                    var result = await _engine.ForwardToolCall(IpcConstants.Methods.SearchAssets, args, ct);
                    return IsUnknownMethod(result, IpcConstants.Methods.SearchAssets)
                        ? ToolResult.Error("The editor's AkerMCP plugin predates search_assets: update the plugin, or find assets with an execute script.")
                        : result;
                },
                new ToolAnnotations { ReadOnlyHint = true });

            Register("call_method", ToolDocs.Describe("call_method"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""target"": { ""type"": ""string"", ""description"": ""Scene path or fully qualified type name"" },
                        ""method"": { ""type"": ""string"", ""description"": ""Method name"" },
                        ""args"": { ""type"": ""array"", ""items"": {}, ""description"": ""Method arguments in order, any JSON"" }
                    },
                    ""required"": [""target"", ""method""]
                }"),
                (args, ct) => _engine.ForwardToolCall("call_method", args, ct));

            Register("query", ToolDocs.Describe("query"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""type_filter"": { ""type"": ""string"", ""description"": ""Type name to filter by"" },
                        ""name_pattern"": { ""type"": ""string"", ""description"": ""Glob or regex on object name"" },
                        ""property_filter"": { ""type"": ""object"", ""description"": ""Property path to value, as get_property reads it; an object matches on the members given"" },
                        ""tag"": { ""type"": ""string"" },
                        ""include_inactive"": { ""type"": ""boolean"", ""description"": ""Match disabled objects too (default true)"" },
                        ""max_results"": { ""type"": ""integer"", ""description"": ""Max results (default 50)"" }
                    }
                }"),
                (args, ct) => _engine.ForwardToolCall("query", args, ct),
                new ToolAnnotations { ReadOnlyHint = true });

            Register("create", ToolDocs.Describe("create"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""type"": { ""type"": ""string"", ""description"": ""Type to create (e.g. 'Camera3D', 'RigidBody2D')"" },
                        ""name"": { ""type"": ""string"", ""description"": ""Object name"" },
                        ""parent_path"": { ""type"": ""string"", ""description"": ""Scene path of parent"" },
                        ""properties"": { ""type"": ""object"", ""description"": ""Initial property values"" }
                    },
                    ""required"": [""type""]
                }"),
                (args, ct) => _engine.ForwardToolCall("create", args, ct));

            Register("delete", ToolDocs.Describe("delete"),
                ParseSchema(@"{
                    ""type"": ""object"",
                    ""properties"": {
                        ""object_path"": { ""type"": ""string"", ""description"": ""Path to the object to delete"" },
                        ""recursive"": { ""type"": ""boolean"", ""description"": ""Also delete children (default: true). If false, children are re-parented to the deleted object's parent."" }
                    },
                    ""required"": [""object_path""]
                }"),
                (args, ct) => _engine.ForwardToolCall("delete", args, ct),
                new ToolAnnotations { DestructiveHint = true });
        }

        /// <summary>
        /// set_properties: checked here (the shape, the cap) before anything reaches the engine, then sent as one request,
        /// which the plugin applies in one main-thread action and one undo step. A plugin older than the method answers
        /// "Unknown method": the edits then go one set_property at a time, with the same report and a note that each is its
        /// own undo step. A batch where nothing applied is an error, so it cannot pass for a success.
        /// </summary>
        private async Task<ToolResult> SetProperties(JsonElement? args, CancellationToken ct)
        {
            if (args is not { } a || !a.TryGetProperty("edits", out var edits) || edits.ValueKind != JsonValueKind.Array)
                return ToolResult.Error("set_properties needs 'edits': an array of {object_path, property_path, value}.");
            var count = edits.GetArrayLength();
            if (count == 0) return ToolResult.Error("set_properties got no edits.");
            if (count > IpcConstants.Methods.MaxBatchEdits)
                return ToolResult.Error($"set_properties takes at most {IpcConstants.Methods.MaxBatchEdits} edits; got {count}. " +
                                        "Split the batch, or use one execute script.");

            var result = await _engine.ForwardToolCall(IpcConstants.Methods.SetProperties, args, ct);
            if (IsUnknownMethod(result, IpcConstants.Methods.SetProperties))
                return await SetPropertiesOneByOne(edits, edit => _engine.ForwardToolCall(IpcConstants.Methods.SetProperty, edit, ct));
            if (result.IsError) return result;
            var text = result.Content.Count > 0 ? result.Content[0].Text ?? "" : "";
            return Succeeded(text) == 0 ? ToolResult.Error(text) : result;
        }

        private static int Succeeded(string reportJson)
        {
            try
            {
                using var doc = JsonDocument.Parse(reportJson);
                return doc.RootElement.TryGetProperty("succeeded", out var s) && s.TryGetInt32(out var n) ? n : -1;
            }
            catch (JsonException) { return -1; }
        }
    }
}
