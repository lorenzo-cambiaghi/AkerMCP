#nullable enable

using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.SceneManagement;
using AkerMcp.Shared.Abstraction;

namespace AkerMcp.Unity
{
    public class UnitySceneGraph : ISceneGraph
    {
        public ISceneNode? GetNode(string path)
        {
            var go = FindByPath(path);
            if (go == null) return null;

            // Unity fake null check
            if (go is UnityEngine.Object uObj && uObj == null) return null;

            return new UnitySceneNode(go);
        }

        public IEnumerable<ISceneNode> GetRootNodes() => RootObjects().Select(go => (ISceneNode)new UnitySceneNode(go));

        /// <summary>
        /// Objects matching the filter, inactive ones included unless the filter says otherwise: an object switched off is
        /// still one the model may need to find (and switch on). In Prefab Mode, the prefab's objects.
        /// </summary>
        public IEnumerable<ISceneNode> Query(QueryFilter filter)
        {
            // Before enumerating: CompareTag throws on a tag the project does not define, and it used to surface as an
            // exception from the middle of the query.
            if (filter.Tag != null) RequireDefinedTag(filter.Tag);
            return QueryCore(filter);
        }

        private IEnumerable<ISceneNode> QueryCore(QueryFilter filter)
        {
            int count = 0;
            foreach (var go in SceneObjects(filter.IncludeInactive))
            {
                if (count >= filter.MaxResults) yield break;

                if (filter.TypeFilter != null)
                {
                    bool hasType = false;
                    foreach (var comp in go.GetComponents<Component>())
                    {
                        if (comp != null && comp.GetType().Name.Equals(filter.TypeFilter, System.StringComparison.OrdinalIgnoreCase))
                        {
                            hasType = true;
                            break;
                        }
                    }
                    if (!hasType && !go.GetType().Name.Equals(filter.TypeFilter, System.StringComparison.OrdinalIgnoreCase))
                        continue;
                }

                if (filter.NamePattern != null)
                {
                    if (!Regex.IsMatch(go.name, WildcardToRegex(filter.NamePattern), RegexOptions.IgnoreCase))
                        continue;
                }

                if (filter.Tag != null)
                {
                    if (!go.CompareTag(filter.Tag))
                        continue;
                }

                count++;
                yield return new UnitySceneNode(go);
            }
        }

        /// <summary>
        /// Creates a GameObject: empty, a primitive shape, or carrying the component <paramref name="type"/> names.
        /// <para>
        /// Every failure throws before anything is left in the scene. It used to succeed regardless: an unknown type
        /// gave an empty GameObject named after it, a missing parent put the object at the scene root, and both were
        /// reported as "created" — so the caller went on configuring a component that did not exist.
        /// </para>
        /// <para>
        /// In Prefab Mode an object without a parent goes under the prefab's root: a root of its own would sit in the
        /// stage's scene outside the prefab and be lost when the stage closes.
        /// </para>
        /// </summary>
        public ISceneNode CreateNode(string type, string? name, string? parentPath)
        {
            UnityUndoGroup.BeginChange($"MCP: Create {type}");
            Transform? parent = null;
            if (!string.IsNullOrEmpty(parentPath))
            {
                var parentObject = FindByPath(parentPath)
                    ?? throw new System.InvalidOperationException(
                        $"Parent '{parentPath}' not found; nothing was created.");
                parent = parentObject.transform;
            }
            else if (PrefabStageRoot() is { } stageRoot)
            {
                parent = stageRoot.transform;
            }

            GameObject go;
            if (UnityCapabilities.TryGetPrimitive(type, out var primitive))
            {
                go = GameObject.CreatePrimitive(primitive);
                go.name = name ?? type;
            }
            else if (UnityCapabilities.IsEmptyObjectType(type))
            {
                go = new GameObject(name ?? "GameObject");
            }
            else
            {
                var componentType = UnityCapabilities.ResolveComponentType(type, out var problem)
                    ?? throw new System.InvalidOperationException(problem + " Nothing was created.");

                go = new GameObject(name ?? type);
                try
                {
                    // Unity refuses some types by logging and returning null (an editor-only script, a component the
                    // GameObject cannot take) rather than throwing.
                    if (go.AddComponent(componentType) == null)
                        throw new System.InvalidOperationException(
                            $"Unity refused to add {componentType.FullName} (the Console says why); nothing was created.");
                }
                catch
                {
                    Object.DestroyImmediate(go);
                    throw;
                }
            }

            if (parent != null)
                go.transform.SetParent(parent, false);

#if UNITY_EDITOR
            UnityEditor.Undo.RegisterCreatedObjectUndo(go, $"MCP: Create {type}");
#endif

            return new UnitySceneNode(go);
        }

        public bool DeleteNode(string path, bool recursive = true)
        {
            var go = FindByPath(path);
            if (go == null) return false;
            UnityUndoGroup.BeginChange($"MCP: Delete {go.name}");

            if (!recursive)
            {
                // Preserve children: re-parent them (keeping world position) to the
                // deleted object's parent before destroying the node itself. In their
                // own order: each one lands last under the new parent, so walking them
                // backwards reversed them.
                var parent = go.transform.parent;
                var children = new List<Transform>(go.transform.childCount);
                foreach (Transform c in go.transform) children.Add(c);
                foreach (var child in children)
                {
#if UNITY_EDITOR
                    UnityEditor.Undo.SetTransformParent(child, parent, "MCP: Detach child before delete");
#else
                    child.SetParent(parent, true);
#endif
                }
            }

#if UNITY_EDITOR
            UnityEditor.Undo.DestroyObjectImmediate(go);
#else
            Object.DestroyImmediate(go);
#endif
            return true;
        }

        public int GetTotalNodeCount() => SceneObjects(includeInactive: true).Count();

        // ---- what paths start from ----

        /// <summary>
        /// The objects every path starts from, in the Hierarchy's order: the prefab's root while Prefab Mode is open (the
        /// scene behind it is not what is being edited); otherwise the roots of every loaded scene, then, in Play Mode,
        /// those moved to DontDestroyOnLoad. Only the active scene used to count: an object in an additive scene or a
        /// persistent manager could be found by query and then not inspected.
        /// </summary>
        internal static List<GameObject> RootObjects()
        {
            var stageRoot = PrefabStageRoot();
            if (stageRoot != null) return new List<GameObject> { stageRoot };

            var roots = LoadedSceneRoots();
            if (Application.isPlaying) roots.AddRange(DontDestroyOnLoadRoots());
            return roots;
        }

        /// <summary>
        /// The roots a root object is counted among, for its [i]: the loaded scenes' roots come first in
        /// <see cref="RootObjects"/>, so their indices do not depend on DontDestroyOnLoad, and only a root that lives there
        /// pays for finding the others.
        /// </summary>
        internal static IEnumerable<GameObject> RootSiblingsOf(GameObject root)
        {
            var stageRoot = PrefabStageRoot();
            if (stageRoot != null && stageRoot == root) return new[] { root };
            return IsDontDestroyOnLoad(root.scene) ? RootObjects() : LoadedSceneRoots();
        }

        internal static IEnumerable<GameObject> ChildrenOf(GameObject go)
        {
            var t = go.transform;
            for (int i = 0; i < t.childCount; i++)
                yield return t.GetChild(i).gameObject;
        }

        public static GameObject? PrefabStageRoot()
        {
#if UNITY_EDITOR
            var stage = UnityEditor.SceneManagement.PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.prefabContentsRoot != null) return stage.prefabContentsRoot;
#endif
            return null;
        }

        private static List<GameObject> LoadedSceneRoots()
        {
            var roots = new List<GameObject>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded) roots.AddRange(scene.GetRootGameObjects());
            }
            return roots;
        }

        private static Scene _dontDestroyOnLoad;
        private static int _dontDestroyOnLoadSearchedFrame = -1;

        /// <summary>
        /// DontDestroyOnLoad's roots, in sibling order. The scene has no handle a script can ask for: it is found once
        /// through an object living in it, and its handle kept for the play session. Until something moves there the search
        /// runs at most once a frame: a query's fifty paths or a batch's sixty-four lookups share one scan of the world.
        /// </summary>
        private static IEnumerable<GameObject> DontDestroyOnLoadRoots()
        {
            if (_dontDestroyOnLoad.IsValid() && _dontDestroyOnLoad.isLoaded) return _dontDestroyOnLoad.GetRootGameObjects();
            if (_dontDestroyOnLoadSearchedFrame == Time.frameCount) return System.Array.Empty<GameObject>();
            _dontDestroyOnLoadSearchedFrame = Time.frameCount;
            var resident = Object.FindObjectsByType<GameObject>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                .FirstOrDefault(go => IsDontDestroyOnLoad(go.scene));
            if (resident == null) return System.Array.Empty<GameObject>();
            _dontDestroyOnLoad = resident.scene;
            return _dontDestroyOnLoad.GetRootGameObjects();
        }

        // Its own name, no build index, and not one of the scenes SceneManager lists (a user scene could share the name).
        private static bool IsDontDestroyOnLoad(Scene scene)
        {
            if (!scene.IsValid() || scene.buildIndex != -1 || scene.name != "DontDestroyOnLoad") return false;
            for (int i = 0; i < SceneManager.sceneCount; i++)
                if (SceneManager.GetSceneAt(i) == scene) return false;
            return true;
        }

        /// <summary>Every object a query looks at: the prefab's in Prefab Mode, otherwise those of the loaded scenes and DontDestroyOnLoad.</summary>
        private static IEnumerable<GameObject> SceneObjects(bool includeInactive)
        {
            var stageRoot = PrefabStageRoot();
            if (stageRoot != null)
                return stageRoot.GetComponentsInChildren<Transform>(includeInactive).Select(t => t.gameObject);
            return Object.FindObjectsByType<GameObject>(includeInactive ? FindObjectsInactive.Include : FindObjectsInactive.Exclude, FindObjectsSortMode.None)
                .Where(go => go.scene.IsValid() && (go.hideFlags & HideFlags.HideInHierarchy) == 0);
        }

        private static GameObject? FindByPath(string? path) =>
            ScenePaths.Resolve(path, RootObjects(), go => go.name, ChildrenOf);

        private static void RequireDefinedTag(string tag)
        {
#if UNITY_EDITOR
            var tags = UnityEditorInternal.InternalEditorUtility.tags;
            if (!tags.Contains(tag))
                throw new System.ArgumentException($"Tag '{tag}' is not defined in this project. Its tags: {string.Join(", ", tags)}.");
#endif
        }

        private static string WildcardToRegex(string pattern)
        {
            return "^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$";
        }
    }
}
