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
    /// <summary>Scene requests: look at objects and assets, change them, create and delete them.</summary>
    public partial class IpcRequestHandler
    {
        private async Task<string> HandleInspect(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var target = args.GetProperty("target").GetString()!;
            var depth = args.TryGetProperty("depth", out var d) ? d.GetInt32() : 1;
            var includeMethods = args.TryGetProperty("include_methods", out var im) && im.GetBoolean();
            var filter = args.TryGetProperty("filter", out var f) ? f.GetString() : null;

            depth = Math.Min(depth, _config.MaxInspectionDepth);

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.GetNode(target);
                if (node == null)
                {
                    // A type name first, then an asset path: on Stride an asset at the root of a package has a bare URL
                    // ("Sphere", "Scene") that would otherwise shadow the type of the same name.
                    var type = _capabilities.ResolveType(target);
                    if (type != null)
                        return CapInspection(_inspector.InspectType(type, includeMethods, filter));
                    if (!target.StartsWith("/", StringComparison.Ordinal) && _assetSearch?.LoadAsset(target) is { } asset)
                        return CapInspection(WithWireValues(DescribeAsset(target, asset, depth, includeMethods, filter)));
                    return ErrorJson($"Object not found: {target}");
                }

                // The node's DECLARED surface first (the default depth): what the engine says this
                // node IS — the same catalog list-verbs show and set_property/call_method accept.
                // Reflection over UnderlyingObject described a different dialect: raw CLR members
                // nobody declared, none of the declared semantics (units, ranges, sentences), and
                // for engines whose node wraps a richer surface (a component'd GameObject, a
                // catalog-backed document node) it missed the real one — an agent could CALL but
                // not DISCOVER. Depth > 1 stays reflective on purpose: nested expansion is a
                // power ask the declared surface does not model.
                // A node in another process has nothing here to reflect on: its declared surface at any depth, asked
                // once, and a plug that fails to answer is an error the caller sees. Through DeclaredSurface a failed
                // node.methods dropped the properties too, without a word, and the plug was asked everything twice.
                if (node is IOpaqueNode)
                    return CapInspection(WithWireValues(Surface(node, includeMethods, filter)));

                if (depth == 1 && DeclaredSurface(node, includeMethods, filter) is { } declared)
                    return CapInspection(WithWireValues(declared));

                var result = _inspector.Inspect(node.UnderlyingObject, depth, includeMethods, filter);
                result.Path = node.Path;
                result.Components = node.GetComponents().ToList();
                result.ChildNames = ScenePaths.Segments(node.Children, c => c.Name);
                return CapInspection(WithWireValues(result));
            }, ct);
        }

        /// <summary>
        /// The property values of an inspection written by the engine's serializer — the form get_property returns.
        /// Engines hand the values out as they are (the Unity node gives a Vector3 as a Vector3), and System.Text.Json on
        /// its own followed Vector3.normalized, itself a Vector3, until it gave up at 64 levels: inspect failed on EVERY
        /// Unity GameObject, because every Transform has a position. A value the serializer cannot write becomes its
        /// text, so one odd property never costs the whole inspection.
        /// </summary>
        private InspectionResult WithWireValues(InspectionResult result)
        {
            ToWireValues(result.Properties);
            return result;
        }

        /// <summary>The inspection as the node's OWN declaration answers it, or null when the node
        /// declares nothing (or cannot answer) — then reflection is the only story there is. The
        /// filter matches like the reflective one (regex on names, case-insensitive); a filter that
        /// matches nothing still returns the (empty) declared result rather than silently switching
        /// dialect to reflection.</summary>
        private static InspectionResult? DeclaredSurface(ISceneNode node, bool includeMethods, string? filter)
        {
            try
            {
                var all = node.GetProperties().ToList();
                return all.Count == 0 ? null : Surface(node, includeMethods, filter, all);
            }
            catch
            {
                return null; // a node that cannot answer must not fail inspect — fall back
            }
        }

        /// <summary>What the node declares: its properties (read here unless given), components, children and, if asked, methods.</summary>
        private static InspectionResult Surface(ISceneNode node, bool includeMethods, string? filter,
            List<PropertyDescriptor>? properties = null)
        {
            bool Matches(string name) => filter == null ||
                System.Text.RegularExpressions.Regex.IsMatch(name, filter,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var result = new InspectionResult
            {
                TypeName = node.TypeName,
                Path = node.Path,
                Properties = (properties ?? node.GetProperties().ToList()).Where(p => Matches(p.Name)).ToList(),
                Components = node.GetComponents().ToList(),
                ChildNames = ScenePaths.Segments(node.Children, c => c.Name),
            };
            if (includeMethods)
                result.Methods = node.GetMethods().Where(m => Matches(m.Name)).ToList();
            return result;
        }

        // Inspection of large objects/types can produce tens of thousands of tokens.
        // A truncated payload plus steering advice beats flooding the model context.
        private const int MaxInspectionChars = 30_000;

        /// <summary>
        /// The inspection as JSON within <see cref="MaxInspectionChars"/>. Past the cap the lists are shortened before
        /// serializing, and the reply says so ("truncated", the totals, how to narrow it): the text used to be cut at
        /// character 30,000 — mid-string, mid-object — and what reached the agent was not JSON any more.
        /// </summary>
        private string CapInspection(InspectionResult result)
        {
            var json = JsonSerializer.Serialize(result, _jsonOptions);
            if (json.Length <= MaxInspectionChars) return json;

            int properties = result.Properties.Count, methods = result.Methods?.Count ?? 0, children = result.ChildNames?.Count ?? 0;
            double share = (double)MaxInspectionChars / json.Length;
            while (true)
            {
                share = share < 0.01 ? 0 : share * 0.8;
                var trimmed = new InspectionResult
                {
                    TypeName = result.TypeName,
                    Path = result.Path,
                    Components = result.Components,
                    Properties = result.Properties.Take((int)(properties * share)).ToList(),
                    Methods = result.Methods?.Take((int)(methods * share)).ToList(),
                    ChildNames = result.ChildNames?.Take((int)(children * share)).ToList(),
                };
                trimmed.Summary =
                    $"Truncated: {trimmed.Properties.Count} of {properties} properties, {trimmed.Methods?.Count ?? 0} of {methods} methods, " +
                    $"{trimmed.ChildNames?.Count ?? 0} of {children} children. Narrow the inspection with 'filter' (regex on member names), " +
                    "lower 'depth', or omit 'include_methods'.";

                var reply = JsonSerializer.SerializeToNode(trimmed, _jsonOptions)!.AsObject();
                reply["truncated"] = true;
                reply["totalProperties"] = properties;
                reply["totalMethods"] = methods;
                reply["totalChildren"] = children;
                var text = reply.ToJsonString(_jsonOptions);
                if (text.Length <= MaxInspectionChars || share == 0) return text;
            }
        }

        private async Task<string> HandleGetProperty(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var objectPath = args.GetProperty("object_path").GetString()!;
            var propertyPath = args.GetProperty("property_path").GetString()!;

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.GetNode(objectPath);
                if (node == null) return ErrorJson($"Object not found: {objectPath}");

                var value = node.GetProperty(propertyPath);
                var jsonValue = _serializer.ObjectToJsonElement(value);
                var result = new { path = objectPath, property = propertyPath, value = jsonValue };
                return JsonSerializer.Serialize(result, _jsonOptions);
            }, ct);
        }

        private async Task<string> HandleSetProperty(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var objectPath = args.GetProperty("object_path").GetString()!;
            var propertyPath = args.GetProperty("property_path").GetString()!;
            var valueElement = args.GetProperty("value");

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.GetNode(objectPath)
                    ?? throw new RequestFailure($"Object not found: {objectPath}");

                node.SetProperty(propertyPath, ValueFor(node, propertyPath, valueElement));
                return $"Property '{propertyPath}' set successfully on {objectPath}";
            }, ct);
        }

        /// <summary>
        /// set_properties: every edit in one main-thread action, inside the engine's undo batch when it has one
        /// (<see cref="IUndoBatch"/>), so one Ctrl+Z takes them all back. An edit that fails is reported with its error and
        /// the others still apply, as create reports a property it could not set.
        /// </summary>
        private async Task<string> HandleSetProperties(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            if (!args.TryGetProperty("edits", out var editsElement) || editsElement.ValueKind != JsonValueKind.Array)
                throw new RequestFailure("set_properties needs 'edits': an array of {object_path, property_path, value}.");
            var edits = editsElement.EnumerateArray().Select(e => e.Clone()).ToList();
            if (edits.Count == 0)
                throw new RequestFailure("set_properties got no edits.");
            if (edits.Count > IpcConstants.Methods.MaxBatchEdits)
                throw new RequestFailure($"set_properties takes at most {IpcConstants.Methods.MaxBatchEdits} edits; got {edits.Count}. Split the batch, or use one execute script.");

            return await _dispatcher.RunOnMainThread(() =>
            {
                var results = new List<object>(edits.Count);
                var errors = new BatchErrors();
                int succeeded = 0;
                var name = edits.Count == 1 ? "MCP: Set 1 property" : $"MCP: Set {edits.Count} properties";
                using (_sceneGraph is IUndoBatch batch ? batch.BeginUndoBatch(name) : null)
                {
                    foreach (var edit in edits)
                    {
                        string? objectPath = null, propertyPath = null;
                        try
                        {
                            objectPath = edit.TryGetProperty("object_path", out var o) ? o.GetString() : null;
                            propertyPath = edit.TryGetProperty("property_path", out var p) ? p.GetString() : null;
                            if (string.IsNullOrEmpty(objectPath) || string.IsNullOrEmpty(propertyPath) || !edit.TryGetProperty("value", out var value))
                                throw new RequestFailure("each edit needs object_path, property_path and value");
                            var node = _sceneGraph.GetNode(objectPath!) ?? throw new RequestFailure($"Object not found: {objectPath}");
                            node.SetProperty(propertyPath!, ValueFor(node, propertyPath!, value));
                            succeeded++;
                            results.Add(new { object_path = objectPath, property_path = propertyPath, ok = true });
                        }
                        catch (Exception ex)
                        {
                            var cause = ex is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : ex;
                            var error = errors.Report(cause is RequestFailure ? cause.Message : $"{cause.GetType().Name}: {cause.Message}", results.Count);
                            results.Add(new { object_path = objectPath, property_path = propertyPath, ok = false, error });
                        }
                    }
                }
                return JsonSerializer.Serialize(new { succeeded, failed = edits.Count - succeeded, results }, _compactJsonOptions);
            }, ct);
        }

        /// <summary>
        /// An asset for inspect: through reflection, or, when the engine hands over a view of it (a name → value map: a
        /// material's shader properties, a prefab's components), that view's entries as its properties.
        /// </summary>
        private InspectionResult DescribeAsset(string path, object asset, int depth, bool includeMethods, string? filter)
        {
            if (asset is IDictionary<string, object?> view)
            {
                var regex = string.IsNullOrEmpty(filter) ? null : new System.Text.RegularExpressions.Regex(filter!, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                return new InspectionResult
                {
                    Path = path,
                    TypeName = "asset",
                    Properties = view.Where(e => regex == null || regex.IsMatch(e.Key))
                        .Select(e => new PropertyDescriptor { Name = e.Key, TypeName = e.Value?.GetType().Name ?? "null", CanRead = true, CanWrite = false, Value = e.Value })
                        .ToList(),
                };
            }
            var described = _inspector.Inspect(asset, depth, includeMethods, filter);
            described.Path = path;
            return described;
        }

        /// <summary>search_assets: the project's assets by name and type, from the engine's own asset database.</summary>
        private async Task<string> HandleSearchAssets(IpcRequest request, CancellationToken ct)
        {
            if (_assetSearch == null)
                throw new RequestFailure("This engine's plugin cannot search its assets.", IpcConstants.ErrorCodes.NotSupported);
            var args = ParseArgs(request);
            var query = args.TryGetProperty("query", out var q) && q.ValueKind == JsonValueKind.String ? q.GetString() ?? "" : "";
            var type = args.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            var max = args.TryGetProperty("max_results", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var n) ? n : 50;
            max = Math.Max(1, Math.Min(max, _config.MaxQueryResults));

            return await _dispatcher.RunOnMainThread(() =>
            {
                // One more than asked: whether there are more is worth saying, or a capped list reads as all of them.
                var found = _assetSearch.Search(query, string.IsNullOrWhiteSpace(type) ? null : type!.Trim(), max + 1);
                return JsonSerializer.Serialize(new
                {
                    assets = found.Take(max).Select(a => new { path = a.Path, name = a.Name, type = a.TypeName }),
                    truncated = found.Count > max,
                }, _compactJsonOptions);
            }, ct);
        }

        /// <summary>
        /// The value set_property and create hand the node: typed when the node's object declares the member, otherwise
        /// its JSON text, which the node converts once it has found the member (a Unity component's, through
        /// PropertyPathResolver). A JSON null is null — it used to go on as its text, "", so a reference could not be
        /// cleared: "" is not a Material.
        /// </summary>
        private object? ValueFor(ISceneNode node, string propertyPath, JsonElement value)
        {
            if (value.ValueKind == JsonValueKind.Null || value.ValueKind == JsonValueKind.Undefined)
                return null;
            if (node is IOpaqueNode) return value.Clone();
            var targetType = _pathResolver.GetTargetType(node.UnderlyingObject.GetType(), propertyPath);
            if (targetType != null)
                return _serializer.JsonElementToObject(value, targetType);
            return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        }

        private async Task<string> HandleCallMethod(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var target = args.GetProperty("target").GetString()!;
            var methodName = args.GetProperty("method").GetString()!;
            object?[]? methodArgs = null;

            // Scalars go on as the CLR values every ISceneNode has always received (string, double, bool, null), and an
            // object or array as its JsonElement; the invoker converts each to the parameter it lands on. Kept that way
            // for adapters outside this repository, which may coerce an argument with Convert.ToSingle and friends: a
            // JsonElement does not satisfy those. What used to fail happened after this point — a vector given as an object
            // reached the method as text, a StringName parameter (Godot's AnimationPlayer.Play("walk")) had no conversion
            // from a string, an enum could not be given by name, "0.5" was parsed in the editor's culture.
            if (args.TryGetProperty("args", out var argsArray) && argsArray.ValueKind == JsonValueKind.Array)
                methodArgs = argsArray.EnumerateArray()
                    .Select(item => item.ValueKind switch
                    {
                        JsonValueKind.Null => null,
                        JsonValueKind.String => item.GetString(),
                        JsonValueKind.Number => item.GetDouble(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        _ => (object?)item.Clone(),
                    })
                    .ToArray();

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.GetNode(target);
                if (node != null)
                {
                    var result = node.CallMethod(methodName, methodArgs);
                    return result != null
                        ? JsonSerializer.Serialize(new { result = _serializer.ObjectToJsonElement(result) }, _jsonOptions)
                        : "{\"result\": null}";
                }

                var type = _capabilities.ResolveType(target);
                if (type != null)
                {
                    var result = _methodInvoker.InvokeStatic(type, methodName, methodArgs);
                    return result != null
                        ? JsonSerializer.Serialize(new { result = _serializer.ObjectToJsonElement(result) }, _jsonOptions)
                        : "{\"result\": null}";
                }

                return ErrorJson($"Target not found: {target}");
            }, ct);
        }

        private async Task<string> HandleQuery(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var filter = new QueryFilter
            {
                TypeFilter = args.TryGetProperty("type_filter", out var tf) ? tf.GetString() : null,
                NamePattern = args.TryGetProperty("name_pattern", out var np) ? np.GetString() : null,
                Tag = args.TryGetProperty("tag", out var t) ? t.GetString() : null,
                MaxResults = args.TryGetProperty("max_results", out var mr) ? mr.GetInt32() : _config.MaxQueryResults,
                IncludeInactive = !args.TryGetProperty("include_inactive", out var ia) || ia.ValueKind != JsonValueKind.False,
            };

            filter.MaxResults = Math.Min(filter.MaxResults, _config.MaxQueryResults);

            // property_filter was in the schema and the description while nothing read it — no engine implements
            // QueryFilter.PropertyFilter — so a query for a value an object lacked answered with that object. It is
            // applied here, for every engine, through get_property: the engine query runs uncapped and the cap is
            // applied to what survives, or the first max_results by name would be all the filter ever saw.
            var propertyFilter = args.TryGetProperty("property_filter", out var pf) && pf.ValueKind == JsonValueKind.Object
                ? pf.EnumerateObject().Select(p => (path: p.Name, expected: p.Value.Clone())).ToList()
                : null;
            int maxResults = filter.MaxResults;
            if (propertyFilter != null && propertyFilter.Count > 0) filter.MaxResults = int.MaxValue;

            return await _dispatcher.RunOnMainThread(() =>
            {
                var results = _sceneGraph.Query(filter)
                    .Where(n => propertyFilter == null || propertyFilter.All(f => PropertyMatches(n, f.path, f.expected)))
                    .Take(maxResults)
                    .Select(n => new { path = n.Path, type = n.TypeName, name = n.Name })
                    .ToList();
                return JsonSerializer.Serialize(results, _jsonOptions);
            }, ct);
        }

        private const double QueryNumberTolerance = 1e-4;

        /// <summary>A node's property equals the filter's value: missing or unreadable is no match.</summary>
        private bool PropertyMatches(ISceneNode node, string path, JsonElement expected)
        {
            try { return JsonMatches(_serializer.ObjectToJsonElement(node.GetProperty(path)), expected); }
            catch { return false; }
        }

        /// <summary>
        /// Numbers within <see cref="QueryNumberTolerance"/> (a float written to JSON is not the decimal that was typed),
        /// strings and enum names without case, and an object on the members the filter gives ({"y":0} matches any
        /// position on the ground).
        /// </summary>
        private static bool JsonMatches(JsonElement actual, JsonElement expected)
        {
            switch (expected.ValueKind)
            {
                case JsonValueKind.Number:
                    return actual.ValueKind == JsonValueKind.Number && Math.Abs(actual.GetDouble() - expected.GetDouble()) <= QueryNumberTolerance;
                case JsonValueKind.String:
                    return actual.ValueKind == JsonValueKind.String
                        && string.Equals(actual.GetString(), expected.GetString(), StringComparison.OrdinalIgnoreCase);
                case JsonValueKind.True:
                case JsonValueKind.False:
                case JsonValueKind.Null:
                    return actual.ValueKind == expected.ValueKind;
                case JsonValueKind.Object:
                    if (actual.ValueKind != JsonValueKind.Object) return false;
                    foreach (var member in expected.EnumerateObject())
                    {
                        bool matched = false;
                        foreach (var candidate in actual.EnumerateObject())
                        {
                            if (!string.Equals(candidate.Name, member.Name, StringComparison.OrdinalIgnoreCase)) continue;
                            matched = JsonMatches(candidate.Value, member.Value);
                            break;
                        }
                        if (!matched) return false;
                    }
                    return true;
                case JsonValueKind.Array:
                    if (actual.ValueKind != JsonValueKind.Array || actual.GetArrayLength() != expected.GetArrayLength()) return false;
                    return actual.EnumerateArray().Zip(expected.EnumerateArray(), JsonMatches).All(match => match);
                default:
                    return false;
            }
        }

        private async Task<string> HandleCreate(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var type = args.GetProperty("type").GetString()!;
            var name = args.TryGetProperty("name", out var n) ? n.GetString() : null;
            var parentPath = args.TryGetProperty("parent_path", out var pp) ? pp.GetString() : null;

            return await _dispatcher.RunOnMainThread(() =>
            {
                var node = _sceneGraph.CreateNode(type, name, parentPath);

                // The object exists by now, so a property that does not take is reported, not fatal. It used to be
                // swallowed: create answered "created" with the position or colour it was given silently missing.
                var propertyErrors = new List<object>();
                if (args.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in props.EnumerateObject())
                    {
                        try
                        {
                            node.SetProperty(prop.Name, ValueFor(node, prop.Name, prop.Value));
                        }
                        catch (Exception ex)
                        {
                            var cause = ex is System.Reflection.TargetInvocationException { InnerException: { } inner } ? inner : ex;
                            propertyErrors.Add(new { property = prop.Name, error = $"{cause.GetType().Name}: {cause.Message}" });
                        }
                    }
                }

                return JsonSerializer.Serialize(new
                {
                    created = true,
                    path = node.Path,
                    type = node.TypeName,
                    name = node.Name,
                    property_errors = propertyErrors.Count > 0 ? propertyErrors : null
                }, _compactJsonOptions);
            }, ct);
        }

        private async Task<string> HandleDelete(IpcRequest request, CancellationToken ct)
        {
            var args = ParseArgs(request);
            var objectPath = args.GetProperty("object_path").GetString()!;
            var recursive = !args.TryGetProperty("recursive", out var r) || r.GetBoolean();

            return await _dispatcher.RunOnMainThread(() =>
            {
                var deleted = _sceneGraph.DeleteNode(objectPath, recursive);
                return JsonSerializer.Serialize(new { deleted, path = objectPath }, _jsonOptions);
            }, ct);
        }

        private async Task<string> HandleGetSceneHierarchy(CancellationToken ct)
        {
            return await _dispatcher.RunOnMainThread(() =>
            {
                var totalNodes = _sceneGraph.GetTotalNodeCount();
                var roots = _sceneGraph.GetRootNodes().ToList();

                if (totalNodes > 500)
                {
                    var typeGroups = new Dictionary<string, int>();
                    CountTypes(roots, typeGroups, 0, 3);
                    var types = string.Join(", ", typeGroups.Select(kv => $"{kv.Key}: {kv.Value}"));
                    return $"Scene: {totalNodes} nodes. Types: {types}.\nUse 'query' with filters to narrow down.";
                }

                return RenderTree(roots, 0);
            }, ct);
        }

        /// <summary>
        /// The tree, each node by its path segment (Name[i] where siblings share a name, as in its path), so a path built
        /// from the tree is the path the tools take.
        /// </summary>
        private static string RenderTree(IEnumerable<ISceneNode> nodes, int indent)
        {
            var sb = new System.Text.StringBuilder();
            var level = nodes.ToList();
            var segments = ScenePaths.Segments(level, n => n.Name);
            for (int i = 0; i < level.Count; i++)
            {
                var node = level[i];
                var pad = new string(' ', indent * 2);
                var components = node.GetComponents().ToList();
                var compList = string.Join(", ", components.Select(c => c.Name));
                sb.AppendLine($"{pad}{segments[i]}  ({compList})");
                sb.Append(RenderTree(node.Children, indent + 1));
            }
            return sb.ToString();
        }

        private static void CountTypes(IEnumerable<ISceneNode> nodes,
            Dictionary<string, int> counts, int currentDepth, int maxDepth)
        {
            foreach (var node in nodes)
            {
                if (!counts.ContainsKey(node.TypeName))
                    counts[node.TypeName] = 0;
                counts[node.TypeName]++;

                if (currentDepth < maxDepth)
                    CountTypes(node.Children, counts, currentDepth + 1, maxDepth);
            }
        }
    }
}
