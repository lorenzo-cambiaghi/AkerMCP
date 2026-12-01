#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using AkerMcp.Shared.Abstraction;
using AkerMcp.Shared.Reflection;

namespace AkerMcp.Unity
{
    public class UnitySceneNode : ISceneNode
    {
        private readonly GameObject _go;
        private readonly PropertyPathResolver _resolver;

        public UnitySceneNode(GameObject go)
        {
            _go = go;
            _resolver = new PropertyPathResolver();
        }

        public string Name => _go.name;

        /// <summary>
        /// "/Root/Child", with [i] on a name several siblings share (<see cref="ScenePaths"/>): two Walls under one parent
        /// used to have the same path, and only the first could be reached.
        /// </summary>
        public string Path
        {
            get
            {
                var segments = new List<string>();
                var stageRoot = UnitySceneGraph.PrefabStageRoot();
                for (var t = _go.transform; t != null; t = t.parent)
                {
                    // In Prefab Mode the path starts at the prefab's root, where the walk stops: a UI prefab's root sits
                    // under the stage's "Canvas (Environment)", which is no part of any path.
                    if (stageRoot != null && t.gameObject == stageRoot)
                    {
                        segments.Add(ScenePaths.Segment(t.gameObject, new[] { stageRoot }, go => go.name));
                        break;
                    }
                    var siblings = t.parent != null
                        ? UnitySceneGraph.ChildrenOf(t.parent.gameObject)
                        : UnitySceneGraph.RootSiblingsOf(t.gameObject);
                    segments.Add(ScenePaths.Segment(t.gameObject, siblings, go => go.name));
                }
                segments.Reverse();
                return "/" + string.Join("/", segments);
            }
        }

        public string TypeName
        {
            get
            {
                var components = _go.GetComponents<Component>();
                for (int i = components.Length - 1; i >= 0; i--)
                {
                    if (components[i] != null && !(components[i] is Transform))
                        return components[i].GetType().Name;
                }
                return "GameObject";
            }
        }

        public ISceneNode? Parent
        {
            get
            {
                var parentTransform = _go.transform.parent;
                return parentTransform != null ? new UnitySceneNode(parentTransform.gameObject) : null;
            }
        }

        public IEnumerable<ISceneNode> Children
        {
            get
            {
                for (int i = 0; i < _go.transform.childCount; i++)
                    yield return new UnitySceneNode(_go.transform.GetChild(i).gameObject);
            }
        }

        public object UnderlyingObject => _go;

        public object? GetProperty(string propertyPath)
        {
            var segments = propertyPath.Split(new[] { '.' }, 2);
            var firstSegment = segments[0];
            var remainder = segments.Length > 1 ? segments[1] : null;

            // Direct GameObject properties
            if (TryGetGameObjectProperty(firstSegment, remainder, out var goResult))
                return goResult;

            // A component named by its type: the form the guide documents and inspect lists
            if (TrySplitComponentPrefix(propertyPath, out var named, out var member) && TryResolveOnComponent(named, member))
                return Read(named, member);

            // Try Transform first (most common)
            if (TryResolveOnComponent(_go.transform, propertyPath))
                return Read(_go.transform, propertyPath);

            // Try each component. A component that has the first member but not the rest of the path is remembered: when
            // no other component resolves it, its reason says more than "not found".
            PropertyPathException? firstFailure = null;
            foreach (var component in _go.GetComponents<Component>())
            {
                if (component == null || component is Transform) continue;
                if (TryResolveOnComponent(component, propertyPath))
                {
                    try { return Read(component, propertyPath); }
                    catch (PropertyPathException ex) { firstFailure ??= ex; }
                }
            }

            throw firstFailure ?? new PropertyPathException(
                $"Property '{propertyPath}' not found on '{Name}' or any of its components");
        }

        /// <summary>
        /// A read through the resolver. In the editor a member whose getter makes a copy (material, materials, mesh,
        /// fontMaterial) is read through its shared twin: <c>renderer.material</c> instantiates a material and assigns it
        /// to the renderer, so reading "MeshRenderer.material.color" — the path the guide shows — or filtering a query on
        /// it left a leaked "(Instance)" on every renderer it touched. In Play Mode the copy is the runtime behaviour a
        /// game script would get, and the scene reverts on exit, so the path is read as written.
        /// </summary>
        private object? Read(Component component, string memberPath) =>
            _resolver.Resolve(component, Application.isPlaying ? memberPath : SharedMembers.ToSharedPath(component.GetType(), memberPath));

        /// <summary>
        /// Sets the property and records it as the editor's own edits are: in Undo, marked changed, and as an override on a
        /// prefab instance (<see cref="UnityChangeRecorder"/>). <c>material</c> means what it means in a script, this
        /// renderer's own copy (<see cref="UnityOwnCopy"/>). Writing through sharedMaterial instead would recolour every
        /// object that uses the material — every primitive, for Unity's built-in Default-Material, and that change is never
        /// saved.
        /// </summary>
        public void SetProperty(string propertyPath, object? value)
        {
            // Direct GameObject properties
            if (TrySetGameObjectProperty(propertyPath, value))
                return;

            // A component named by its type: the form the guide documents and inspect lists
            if (TrySplitComponentPrefix(propertyPath, out var named, out var member) && TryResolveOnComponent(named, member))
            {
                SetRecorded(named, member, value, propertyPath);
                return;
            }

            // The parent through Undo.SetTransformParent: a plain write of Transform.parent is not reliably undone, and
            // Unity refuses it on a prefab instance's child with an error of its own.
            if (string.Equals(propertyPath, "parent", StringComparison.OrdinalIgnoreCase)
                || string.Equals(propertyPath, "Transform.parent", StringComparison.OrdinalIgnoreCase))
            {
                SetParent(value);
                return;
            }

            // Try Transform first
            if (TryResolveOnComponent(_go.transform, propertyPath))
            {
                SetRecorded(_go.transform, propertyPath, value, propertyPath);
                return;
            }

            // Try each component. A value that does not fit the member (PropertyValueException: "missing z", "not a
            // CameraClearFlags") is the answer and goes out as it is; it used to be caught here like a missing member and
            // reported as "not found on any component". A component whose path fails further down is remembered.
            PropertyPathException? firstFailure = null;
            foreach (var component in _go.GetComponents<Component>())
            {
                if (component == null || component is Transform) continue;
                if (TryResolveOnComponent(component, propertyPath))
                {
                    try
                    {
                        SetRecorded(component, propertyPath, value, propertyPath);
                        return;
                    }
                    catch (PropertyValueException) { throw; }
                    catch (PropertyPathException ex) { firstFailure ??= ex; }
                }
            }

            throw firstFailure ?? new PropertyPathException(
                $"Cannot set property '{propertyPath}' on '{Name}' — not found on any component");
        }

        private void SetRecorded(Component component, string memberPath, object? value, string propertyPath)
        {
            // The value is converted before anything is copied or recorded: a value refused only at the last step used to
            // leave the material copy on the renderer, and a step in Undo, behind the error.
            var targetType = _resolver.GetTargetType(component.GetType(), memberPath);
            if (targetType != null)
                value = TryObjectReference(targetType, value, out var reference) ? reference : PropertyPathResolver.ConvertValue(value, targetType);

            var label = UndoLabel(propertyPath);
            var recorder = new UnityChangeRecorder(label);
            var path = UnityOwnCopy.Prepare(component, memberPath, recorder, label);
            _resolver.Set(component, path, value, recorder.Record);
            recorder.Commit();
        }

        private string UndoLabel(string propertyPath) => $"MCP: Set {propertyPath} on {_go.name}";

        private void SetParent(object? value)
        {
            Transform? parent = null;
            if (value != null && !(value is string text && text.Length == 0))
            {
                if (!TryObjectReference(typeof(Transform), value, out var reference))
                    throw new PropertyValueException("parent takes a scene path (\"/Props\") or null.");
                parent = (Transform)reference!;
            }
            var label = UndoLabel("parent");
            UnityUndoGroup.BeginChange(label);
#if UNITY_EDITOR
            UnityEditor.Undo.SetTransformParent(_go.transform, parent, label);
#else
            _go.transform.SetParent(parent, true);
#endif
        }

        /// <summary>
        /// A Unity object reference given by path, for a member typed as one: an asset ("Assets/Materials/Red.mat", the
        /// first object of the member's type in that file, so a sprite inside a texture too) or a scene object ("/Player",
        /// itself or its component of the member's type). Text was all a reference could be given as, and no text is a
        /// Material: assigning a material, a prefab or a target took an execute script.
        /// </summary>
        private bool TryObjectReference(Type targetType, object? value, out object? reference)
        {
            reference = null;
            if (!typeof(UnityEngine.Object).IsAssignableFrom(targetType) || !(value is string path)) return false;

            if (path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal))
            {
                reference = LoadAssetReference(path, targetType);
                return true;
            }

            if (path.StartsWith("/", StringComparison.Ordinal))
            {
                var go = new UnitySceneGraph().GetNode(path)?.UnderlyingObject as GameObject
                    ?? throw new PropertyValueException($"No object at '{path}'.");
                UnityEngine.Object? found = targetType.IsInstanceOfType(go) ? go
                    : typeof(Component).IsAssignableFrom(targetType) ? go.GetComponent(targetType)
                    : null;
                // Unity's own test: in the editor GetComponent answers a missing component with a "fake null" object.
                if (found == null)
                    throw new PropertyValueException($"'{path}' has no {targetType.Name}.");
                // A reference from one scene into another is dropped when the scene is saved.
                if (!Application.isPlaying && go.scene != _go.scene)
                    throw new PropertyValueException(
                        $"'{path}' is in the scene '{go.scene.name}' and this object in '{_go.scene.name}': Unity does not save a reference between scenes.");
                reference = found;
                return true;
            }
            return false;
        }

        /// <summary>
        /// The object of <paramref name="type"/> in an asset file. A file can hold several (the sprites of a sheet, the meshes
        /// of a model): "Assets/Hero.png#Hero_Idle_0" names one, and without a name several are an error that lists them,
        /// rather than the first one silently.
        /// </summary>
        private static UnityEngine.Object LoadAssetReference(string path, Type type)
        {
#if UNITY_EDITOR
            var hash = path.IndexOf('#');
            var file = hash < 0 ? path : path.Substring(0, hash);
            var wanted = hash < 0 ? null : path.Substring(hash + 1);
            var candidates = UnityEditor.AssetDatabase.LoadAllAssetsAtPath(file).Where(o => o != null && type.IsInstanceOfType(o)).ToList();
            if (wanted != null)
                return candidates.FirstOrDefault(o => o.name == wanted)
                       ?? throw new PropertyValueException($"No {type.Name} named '{wanted}' in '{file}'" +
                                                           (candidates.Count > 0 ? $"; it has {string.Join(", ", candidates.Take(12).Select(o => o.name))}." : "."));
            if (candidates.Count > 1)
            {
                var main = UnityEditor.AssetDatabase.LoadMainAssetAtPath(file);
                if (main != null && type.IsInstanceOfType(main)) return main;
                throw new PropertyValueException($"'{file}' holds {candidates.Count} objects of type {type.Name}: name one with '#', " +
                                                 $"e.g. '{file}#{candidates[0].name}' ({string.Join(", ", candidates.Take(12).Select(o => o.name))}).");
            }
            if (candidates.Count == 1) return candidates[0];
#endif
            throw new PropertyValueException($"No {type.Name} at '{path}' (search_assets finds assets by name and type).");
        }

        private static readonly MethodInvoker Invoker = new MethodInvoker();

        /// <summary>
        /// The method on the first component with an overload the arguments fit, then on the GameObject; or, written
        /// "Rigidbody.AddForce", on that component only — the prefix set_property takes. The overload is chosen once, by the
        /// invoker: the pre-check here used GetMethod(name, IgnoreCase), which throws AmbiguousMatchException on any
        /// overloaded name (AddForce, Translate, Rotate, Animator.Play, AudioSource.Play), so none of them could be called.
        /// </summary>
        public object? CallMethod(string methodName, object?[]? args)
        {
            if (TrySplitComponentPrefix(methodName, out var named, out var member) && member.IndexOf('.') < 0)
                return Invoker.Invoke(new object[] { named }, member, args);

            var targets = new List<object>();
            foreach (var component in _go.GetComponents<Component>())
                if (component != null) targets.Add(component);
            targets.Add(_go);
            return Invoker.Invoke(targets, methodName, args);
        }

        public IEnumerable<ComponentInfo> GetComponents()
        {
            foreach (var component in _go.GetComponents<Component>())
            {
                if (component == null) continue;
                var type = component.GetType();
                bool enabled = true;
                if (component is Behaviour b) enabled = b.enabled;
                else if (component is Renderer r) enabled = r.enabled;
                else if (component is Collider c) enabled = c.enabled;

                yield return new ComponentInfo
                {
                    Name = type.Name,
                    FullTypeName = type.FullName ?? type.Name,
                    Enabled = enabled
                };
            }
        }

        public IEnumerable<PropertyDescriptor> GetProperties()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // GameObject basics
            yield return new PropertyDescriptor { Name = "name", TypeName = "string", CanRead = true, CanWrite = true, Value = _go.name };
            yield return new PropertyDescriptor { Name = "tag", TypeName = "string", CanRead = true, CanWrite = true, Value = _go.tag };
            yield return new PropertyDescriptor { Name = "layer", TypeName = "int", CanRead = true, CanWrite = true, Value = _go.layer };
            yield return new PropertyDescriptor { Name = "activeSelf", TypeName = "bool", CanRead = true, CanWrite = false, Value = _go.activeSelf };
            seen.Add("name"); seen.Add("tag"); seen.Add("layer"); seen.Add("activeSelf");

            foreach (var component in _go.GetComponents<Component>())
            {
                if (component == null) continue;
                var type = component.GetType();
                var prefix = component is Transform ? "" : type.Name + ".";

                foreach (var prop in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (prop.GetIndexParameters().Length > 0) continue;
                    if (!(component is Transform) && IsInheritedByEveryComponent(prop.DeclaringType)) continue;
                    var displayName = prefix + prop.Name;
                    if (!seen.Add(displayName)) continue;

                    object? value = null;
                    var sharedTwin = SharedMembers.SharedTwin(type, prop.Name);
                    try { if (prop.CanRead && sharedTwin == null) value = prop.GetValue(component); } catch { }

                    yield return new PropertyDescriptor
                    {
                        Name = displayName,
                        TypeName = prop.PropertyType.Name,
                        CanRead = prop.CanRead,
                        CanWrite = prop.CanWrite,
                        Value = sharedTwin != null
                            ? $"(not read: the getter makes a copy in the scene; read {prefix}{sharedTwin})"
                            : WireValue(prop.PropertyType, value)
                    };
                }

                // Public fields are what a MonoBehaviour shows in its inspector, and get_property/set_property already
                // resolve them; inspect used to list only properties, so the values that matter most could be read
                // but not discovered.
                foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    var displayName = prefix + field.Name;
                    if (!seen.Add(displayName)) continue;

                    object? value = null;
                    try { value = field.GetValue(component); } catch { }

                    yield return new PropertyDescriptor
                    {
                        Name = displayName,
                        TypeName = field.FieldType.Name,
                        CanRead = true,
                        CanWrite = !field.IsInitOnly,
                        Value = WireValue(field.FieldType, value)
                    };
                }
            }
        }

        /// <summary>
        /// Members every component inherits from UnityEngine.Object, Component and MonoBehaviour — name, tag,
        /// gameObject, transform, hideFlags, runInEditMode, destroyCancellationToken: the same value on every component,
        /// repeated once per component, and enough of them to push a GameObject past the inspect output cap.
        /// Behaviour's own members (enabled) stay: they differ per component.
        /// </summary>
        private static bool IsInheritedByEveryComponent(Type? declaringType) =>
            declaringType == typeof(UnityEngine.Object) || declaringType == typeof(Component) || declaringType == typeof(MonoBehaviour);

        /// <summary>
        /// Strings and value types as they are — the client writes structs as JSON through its serializer, which guards
        /// against the properties that return their own type — and anything else (references to objects) as text.
        /// </summary>
        private static object? WireValue(Type declaredType, object? value) =>
            declaredType.IsValueType || declaredType == typeof(string) ? value : value?.ToString();

        public IEnumerable<MethodDescriptor> GetMethods()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var skip = new HashSet<string> { "Equals", "GetHashCode", "GetType", "ToString", "GetInstanceID",
                "GetComponent", "GetComponents", "GetComponentInChildren", "GetComponentsInChildren",
                "SendMessage", "BroadcastMessage", "SendMessageUpwards", "CompareTag" };

            foreach (var component in _go.GetComponents<Component>())
            {
                if (component == null) continue;
                var type = component.GetType();

                foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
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
        }

        private bool TryGetGameObjectProperty(string name, string? remainder, out object? result)
        {
            result = null;
            switch (name.ToLowerInvariant())
            {
                case "name": result = _go.name; return remainder == null;
                case "tag": result = _go.tag; return remainder == null;
                case "layer": result = _go.layer; return remainder == null;
                case "activeself": result = _go.activeSelf; return remainder == null;
                case "activeinhierarchy": result = _go.activeInHierarchy; return remainder == null;
                default: return false;
            }
        }

        private bool TrySetGameObjectProperty(string propertyPath, object? value)
        {
            Action apply;
            switch (propertyPath.ToLowerInvariant())
            {
                case "name": apply = () => _go.name = value?.ToString() ?? ""; break;
                case "tag": apply = () => _go.tag = value?.ToString() ?? "Untagged"; break;
                case "layer": apply = () => _go.layer = Convert.ToInt32(value); break;
                case "activeself": apply = () => _go.SetActive(Convert.ToBoolean(value)); break;
                default: return false;
            }

            var recorder = new UnityChangeRecorder(UndoLabel(propertyPath));
            recorder.Record(_go);
            apply();
            recorder.Commit();
            return true;
        }

        /// <summary>
        /// The component a path names by its type ("Camera.fieldOfView", "MeshRenderer.material.color") and the rest of
        /// the path. The server's guide documents this form and <see cref="GetProperties"/> lists names in it, but the
        /// node used to look for a member CALLED "Camera" on every component: nothing inspect listed could be read back,
        /// only the bare "fieldOfView". The first component of that type wins, as on Stride.
        /// </summary>
        private bool TrySplitComponentPrefix(string propertyPath, out Component component, out string memberPath)
        {
            component = null!;
            memberPath = "";
            int dot = propertyPath.IndexOf('.');
            if (dot <= 0 || dot == propertyPath.Length - 1) return false;

            var prefix = propertyPath.Substring(0, dot);
            foreach (var candidate in _go.GetComponents<Component>())
            {
                if (candidate == null || !string.Equals(candidate.GetType().Name, prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                component = candidate;
                memberPath = propertyPath.Substring(dot + 1);
                return true;
            }
            return false;
        }

        private bool TryResolveOnComponent(Component component, string propertyPath)
        {
            // The member name without an index: "sharedMaterials[0]" is the member sharedMaterials, which the resolver
            // then indexes. Looked up with the brackets, no member matched and the path was "not found".
            var firstSegment = propertyPath.Split('.')[0];
            int bracket = firstSegment.IndexOf('[');
            if (bracket >= 0) firstSegment = firstSegment.Substring(0, bracket);
            if (firstSegment.Length == 0) return false;
            // Through the cache's lookup: GetProperty(name, IgnoreCase) threw AmbiguousMatchException on a component with
            // two members differing only in case (Projector's orthographicSize and the obsolete orthoGraphicSize).
            var type = component.GetType();
            return ReflectionCache.Instance.GetProperty(type, firstSegment) != null
                || ReflectionCache.Instance.GetField(type, firstSegment) != null;
        }
    }
}
