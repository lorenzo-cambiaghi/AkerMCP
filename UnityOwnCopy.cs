#nullable enable

using System;
using System.Reflection;
using AkerMcp.Shared.Reflection;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AkerMcp.Unity
{
    /// <summary>
    /// What renderer.material means in a script — this object's own copy of the material — for set_property in the editor,
    /// without calling renderer.material. In edit mode that getter logs an Error ("Instantiating material due to calling
    /// renderer.material during edit mode. This will leak materials into the scene.", measured in 6000.6), so a write that
    /// succeeded left an error for get_console_logs to report; and the copy it makes is not in Undo, so Ctrl+Z left it
    /// behind. The same holds for every member with a shared twin (MeshFilter.mesh, materials, Collider.material).
    /// <para>
    /// The component gets its copy here, recorded as a created object, and the path is then written through the shared
    /// twin. A copy is made only when the component does not own one already: the value is an asset, or another component
    /// in the open scenes uses it too. Writing again reuses the copy. In Play Mode the path is left as written: there the
    /// getter is the runtime behaviour a game script gets, without an error, and the scene reverts on exit.
    /// </para>
    /// </summary>
    internal static class UnityOwnCopy
    {
        private const BindingFlags Flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase;

        /// <summary>
        /// <paramref name="memberPath"/> written through the shared twin of its first member, once the component has its
        /// own copy; unchanged when the first member makes no copy, or in Play Mode.
        /// </summary>
        public static string Prepare(Component component, string memberPath, UnityChangeRecorder recorder, string label)
        {
            if (Application.isPlaying) return memberPath;

            int dot = memberPath.IndexOf('.');
            var first = dot < 0 ? memberPath : memberPath.Substring(0, dot);
            var rest = dot < 0 ? "" : memberPath.Substring(dot);
            int bracket = first.IndexOf('[');
            var name = bracket < 0 ? first : first.Substring(0, bracket);
            var index = bracket < 0 ? "" : first.Substring(bracket);

            var twinName = SharedMembers.SharedTwin(component.GetType(), name);
            if (twinName == null) return memberPath;
            var twin = component.GetType().GetProperty(twinName, Flags);
            if (twin == null || !twin.CanRead || !twin.CanWrite) return memberPath;
            var rewritten = twin.Name + index + rest;

            // Assigning the member itself, or one element of it (materials[1] = a material), replaces it: nothing to copy
            // first. Copying every slot to then overwrite one left the others as copies the renderer did not need.
            if (rest.Length == 0) return rewritten;

            switch (twin.GetValue(component))
            {
                case Object single when single != null:
                    if (!IsOwnedBy(single, component, twin))
                    {
                        var copy = MakeCopy(single, label);
                        recorder.Record(component);
                        twin.SetValue(component, copy);
                    }
                    return rewritten;

                case Array array when typeof(Object).IsAssignableFrom(array.GetType().GetElementType()):
                    var copies = (Array)array.Clone();
                    bool copied = false;
                    for (int i = 0; i < copies.Length; i++)
                    {
                        if (!(copies.GetValue(i) is Object element) || element == null || IsOwnedBy(element, component, twin)) continue;
                        copies.SetValue(MakeCopy(element, label), i);
                        copied = true;
                    }
                    if (copied)
                    {
                        recorder.Record(component);
                        twin.SetValue(component, copies);
                    }
                    return rewritten;

                default:
                    return memberPath; // nothing there to copy: the getter's own answer stands
            }
        }

        /// <summary>
        /// The component's own: not an asset, and no other component in the open scenes holds it in the same member.
        /// </summary>
        private static bool IsOwnedBy(Object value, Component component, PropertyInfo twin)
        {
#if UNITY_EDITOR
            if (UnityEditor.EditorUtility.IsPersistent(value)) return false;
#endif
            var holderType = twin.DeclaringType ?? component.GetType();
            foreach (var other in Object.FindObjectsByType(holderType, FindObjectsInactive.Include, FindObjectsSortMode.None))
            {
                if (other == component) continue;
                var held = twin.GetValue(other);
                if (held is Object one && one == value) return false;
                if (held is Array many && Array.IndexOf(many, value) >= 0) return false;
            }
            return true;
        }

        private static Object MakeCopy(Object original, string label)
        {
            var copy = Object.Instantiate(original);
            copy.name = original.name + " (Instance)"; // the name renderer.material gives its copy
#if UNITY_EDITOR
            UnityUndoGroup.BeginChange(label);
            UnityEditor.Undo.RegisterCreatedObjectUndo(copy, label);
#endif
            return copy;
        }
    }
}
