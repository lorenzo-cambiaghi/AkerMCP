#if TOOLS
#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using AkerMcp.Shared.Abstraction;
using AkerMcp.Shared.Reflection;

namespace AkerMcp.GodotAdapter
{
    /// <summary>
    /// Wraps a Godot <see cref="Node"/>. Godot has no Unity-style component model:
    /// the node itself is the object, so property/method resolution targets it
    /// directly via reflection (case-insensitive, so "position.x" == "Position.X").
    /// </summary>
    public class GodotSceneNode : ISceneNode
    {
        private readonly Node _node;
        private readonly PropertyPathResolver _resolver = new();

        public GodotSceneNode(Node node) => _node = node;

        public string Name => _node.Name.ToString();

        public string Path
        {
            get
            {
                var root = EditorInterface.Singleton.GetEditedSceneRoot();
                var names = new List<string>();
                Node? n = _node;
                while (n != null)
                {
                    names.Insert(0, n.Name.ToString());
                    if (n == root) break;
                    n = n.GetParent();
                }
                return "/" + string.Join("/", names);
            }
        }

        public string TypeName => _node.GetType().Name;

        public ISceneNode? Parent
        {
            get
            {
                var parent = _node.GetParent();
                return parent != null ? new GodotSceneNode(parent) : null;
            }
        }

        public IEnumerable<ISceneNode> Children
        {
            get
            {
                foreach (Node child in _node.GetChildren())
                    yield return new GodotSceneNode(child);
            }
        }

        public object UnderlyingObject => _node;

        public object? GetProperty(string propertyPath)
        {
            if (propertyPath.Equals("name", StringComparison.OrdinalIgnoreCase))
                return _node.Name.ToString();

            return _resolver.Resolve(_node, propertyPath);
        }

        public void SetProperty(string propertyPath, object? value)
        {
            // The Godot property the write lands in, read before and after: that pair is the undo step. Found before
            // writing, since a write can replace the object the path walks through. Finding it must not cost the write.
            (GodotObject owner, StringName property)? undoTarget = null;
            Variant before = default;
            try
            {
                undoTarget = UndoTarget(propertyPath);
                if (undoTarget is { } t) before = Snapshot(t.owner.Get(t.property));
            }
            catch (Exception ex)
            {
                undoTarget = null;
                GD.PushWarning($"[AkerMcp] set_property {propertyPath}: no undo step, the property could not be read first ({ex.Message}).");
            }

            if (propertyPath.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                if (value != null) _node.Name = value.ToString() ?? string.Empty;
            }
            else
            {
                _resolver.Set(_node, propertyPath, value);
            }

            if (undoTarget is { } u) RecordUndo(u.owner, u.property, before, propertyPath);
        }

        /// <summary>
        /// The object and Godot property that hold <paramref name="propertyPath"/>: "position.x" is the node's
        /// position (a Vector2 is a value, so the whole of it is the step), "material.albedo_color" walks into the
        /// material resource and is its albedo_color. Null when the path ends somewhere without a Godot property of
        /// its own — a C# member a tool script does not export, or an element of a list of resources
        /// ("materials[0].albedo_color") — which then changes without an undo step rather than with one that undoes
        /// nothing.
        /// </summary>
        private (GodotObject owner, StringName property)? UndoTarget(string propertyPath)
        {
            GodotObject current = _node;
            var segments = propertyPath.Split('.');
            for (int i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                var bracket = segment.IndexOf('[');
                var member = bracket >= 0 ? segment.Substring(0, bracket) : segment;
                if (member.Length == 0) return null;
                var property = GodotPropertyName(current, member);
                if (property == null) return null;
                bool last = i == segments.Length - 1;
                // An element of an array or dictionary: the whole of it is the step, if nothing follows the element.
                if (bracket >= 0) return last ? (current, property) : null;
                if (last) return (current, property);
                // A resource the path walks into is shared, not copied: its own property is the step.
                if (current.Get(property).Obj is GodotObject next) current = next;
                else return (current, property);
            }
            return null;
        }

        // The resolver takes C# names ("GlobalPosition", "UV1Scale"); Godot's are snake_case ("global_position",
        // "uv1_scale"). The property list also holds the Inspector's group and category headers, some named like a
        // property ("Material", "Texture", "Transform" come before material, texture, transform): those are skipped,
        // and an exact name wins over one matched without case and underscores.
        private static StringName? GodotPropertyName(GodotObject owner, string member)
        {
            const PropertyUsageFlags Headers = PropertyUsageFlags.Category | PropertyUsageFlags.Group | PropertyUsageFlags.Subgroup;
            var wanted = Normalize(member);
            string? loose = null;
            foreach (var entry in owner.GetPropertyList())
            {
                if ((entry["usage"].As<PropertyUsageFlags>() & Headers) != 0) continue;
                var name = entry["name"].AsString();
                if (name == member) return new StringName(name);
                if (loose == null && Normalize(name) == wanted) loose = name;
            }
            return loose != null ? new StringName(loose) : null;
        }

        private static string Normalize(string name) => name.Replace("_", "").ToLowerInvariant();

        // A Godot Array or Dictionary is changed in place by an element write: what was read before would be the
        // same storage as after. A copy keeps the old contents. Packed arrays and values are copies already.
        private static Variant Snapshot(Variant value) => value.VariantType switch
        {
            Variant.Type.Array => Variant.From(value.AsGodotArray().Duplicate()),
            Variant.Type.Dictionary => Variant.From(value.AsGodotDictionary().Duplicate()),
            _ => value,
        };

        /// <summary>
        /// Records the step, or hands it to an open set_properties batch. Already applied for a node's own property:
        /// CommitAction(false). A resource's property is committed by running it (the same value again): only a
        /// resource changed through UndoRedo is marked edited, and the editor saves only edited resources, so a
        /// material changed without it was lost on save. A write that changed nothing records no step.
        /// </summary>
        private void RecordUndo(GodotObject owner, StringName property, Variant before, string propertyPath)
        {
            Variant after;
            try { after = Snapshot(owner.Get(property)); }
            catch (Exception ex)
            {
                GD.PushWarning($"[AkerMcp] set_property {propertyPath}: the value is set, but no undo step was recorded ({ex.Message}).");
                return;
            }
            if (SameValue(before, after)) return;
            if (GodotUndoBatch.Open is { } batch)
            {
                batch.Add(owner, property, before, after, _node);
                return;
            }
            GodotUndoBatch.Commit($"MCP: Set {propertyPath}", new[] { (owner, property, before, after, _node) });
        }

        internal static bool SameValue(Variant a, Variant b)
        {
            if (a.VariantType != b.VariantType) return false;
            if (a.VariantType == Variant.Type.Object) return ReferenceEquals(a.Obj, b.Obj);
            return GD.VarToStr(a) == GD.VarToStr(b);
        }

        private static readonly AkerMcp.Shared.Reflection.MethodInvoker Invoker = new();

        /// <summary>
        /// The overload is chosen once, by the invoker. The pre-check here used GetMethod(name, IgnoreCase), which throws
        /// AmbiguousMatchException on any overloaded name: Node.GetNode (it has GetNode&lt;T&gt; beside it), Call, LookAt.
        /// </summary>
        public object? CallMethod(string methodName, object?[]? args)
            => Invoker.Invoke(_node, methodName, args);

        public IEnumerable<ComponentInfo> GetComponents()
        {
            // Godot nodes aren't composed of components; surface the node's own
            // concrete type so the hierarchy renders as "Player  [Node3D]".
            var type = _node.GetType();
            yield return new ComponentInfo
            {
                Name = type.Name,
                FullTypeName = type.FullName ?? type.Name,
                Enabled = true
            };
        }

        public IEnumerable<PropertyDescriptor> GetProperties()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            yield return new PropertyDescriptor
            {
                Name = "name", TypeName = "string", CanRead = true, CanWrite = true,
                Value = _node.Name.ToString()
            };
            seen.Add("name");

            foreach (var prop in _node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (prop.GetIndexParameters().Length > 0) continue;
                if (!seen.Add(prop.Name)) continue;

                object? value = null;
                try { if (prop.CanRead) value = prop.GetValue(_node); } catch { }

                yield return new PropertyDescriptor
                {
                    Name = prop.Name,
                    TypeName = prop.PropertyType.Name,
                    CanRead = prop.CanRead,
                    CanWrite = prop.CanWrite,
                    Value = IsSimple(prop.PropertyType) ? value : value?.ToString()
                };
            }
        }

        public IEnumerable<MethodDescriptor> GetMethods()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skip = new HashSet<string>
            {
                "Equals", "GetHashCode", "GetType", "ToString",
                "Get", "Set", "Call", "CallDeferred", "Connect", "Disconnect",
                "GetClass", "IsClass", "GetInstanceId", "EmitSignal",
                "GetIndexed", "SetIndexed", "ToSignal", "HasMethod", "HasSignal"
            };

            foreach (var method in _node.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (method.IsSpecialName) continue;
                if (skip.Contains(method.Name)) continue;
                if (!seen.Add(method.Name)) continue;

                yield return new MethodDescriptor
                {
                    Name = method.Name,
                    ReturnType = method.ReturnType.Name,
                    Parameters = method.GetParameters().Select(p => new ParameterDescriptor
                    {
                        Name = p.Name ?? "arg",
                        TypeName = p.ParameterType.Name,
                        IsOptional = p.IsOptional
                    }).ToList()
                };
            }
        }

        private static bool IsSimple(Type type)
        {
            return type.IsPrimitive || type == typeof(string) || type == typeof(decimal) || type.IsEnum
                || type == typeof(Vector2) || type == typeof(Vector2I)
                || type == typeof(Vector3) || type == typeof(Vector3I)
                || type == typeof(Vector4) || type == typeof(Vector4I)
                || type == typeof(Quaternion) || type == typeof(Color)
                || type == typeof(Rect2) || type == typeof(Rect2I) || type == typeof(Aabb)
                || type == typeof(Plane);
        }
    }
}
#endif
