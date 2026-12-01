#nullable enable

using System.Collections.Generic;
using UnityEngine;

namespace AkerMcp.Unity
{
    /// <summary>
    /// What an edit from the AI owes the editor besides the edit itself: a step in Undo, the object marked changed, and on
    /// a prefab instance the override recorded. Without them a set_property was not in Ctrl+Z, and a script's field —
    /// written through reflection, with no native setter to mark anything — did not even make the scene dirty, so closing
    /// the scene lost it without a prompt.
    /// <para>
    /// <see cref="Record"/> takes every object the property path goes through, before it is read; <see cref="Commit"/>
    /// runs once the write has succeeded. A path that fails on one component and is tried on the next gets a recorder per
    /// attempt, so only the component actually written is marked.
    /// </para>
    /// <para>
    /// Measured in 6000.6 (samples/unity, AkerMcpEditorChecks): Undo.RecordObject does not mark an asset changed — a
    /// ScriptableObject reached through a scene object stayed clean and Save skipped it — so SetDirty is needed; the prefab
    /// override is recorded even without RecordPrefabInstancePropertyModifications, which stays as Unity's documented
    /// pattern for the versions not checked.
    /// </para>
    /// </summary>
    internal sealed class UnityChangeRecorder
    {
        private readonly string _label;
        private readonly List<Object> _recorded = new List<Object>();

        public UnityChangeRecorder(string label)
        {
            _label = label;
        }

        /// <summary>
        /// Records a Unity object for undo; anything else on the path (a struct, a plain serializable class) is part of the
        /// Unity object that holds it and is recorded with it.
        /// </summary>
        public void Record(object? target)
        {
            if (!(target is Object obj) || obj == null || _recorded.Contains(obj)) return;
#if UNITY_EDITOR
            UnityUndoGroup.BeginChange(_label);
            UnityEditor.Undo.RecordObject(obj, _label);
#endif
            _recorded.Add(obj);
        }

        /// <summary>
        /// Marks the object the value landed in: the last Unity object on the path, the nearest one holding the leaf. The
        /// objects before it were only gone through (the renderer, for MeshRenderer.sharedMaterial.color) and are not
        /// marked, or an asset edit would make the scene dirty, and an asset merely passed through would be saved again.
        /// The ones a getter did change (renderer.material assigns its copy) are in Undo already, which marks them.
        /// </summary>
        public void Commit()
        {
#if UNITY_EDITOR
            if (_recorded.Count == 0) return;
            var owner = _recorded[_recorded.Count - 1];
            if (owner == null) return;
            bool playing = Application.isPlaying;
            // In Play Mode the scene reverts on exit, so only an asset (a shared material) is worth saving.
            if (!playing || UnityEditor.EditorUtility.IsPersistent(owner))
                UnityEditor.EditorUtility.SetDirty(owner);
            if (!playing && UnityEditor.PrefabUtility.IsPartOfPrefabInstance(owner))
                UnityEditor.PrefabUtility.RecordPrefabInstancePropertyModifications(owner);
#endif
        }
    }
}
