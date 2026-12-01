#if TOOLS
#nullable enable
using System;
using System.Collections.Generic;
using Godot;

namespace AkerMcp.GodotAdapter
{
    /// <summary>
    /// set_properties as one step in the editor's history, as on Unity and Stride: while a batch is open, each
    /// set_property hands its (object, property, before, after) here instead of committing an action of its own, and
    /// closing the batch commits one action holding them all.
    /// <para>
    /// The do operations run in the order the edits were made, the undo operations in the reverse order, so two edits
    /// of one property within the batch go back to the value before the first. Main thread only, as the edits are.
    /// </para>
    /// </summary>
    internal sealed class GodotUndoBatch : IDisposable
    {
        [ThreadStatic] private static GodotUndoBatch? _open;

        private readonly string _name;
        private readonly GodotUndoBatch? _outer;
        private readonly List<(GodotObject owner, StringName property, Variant before, Variant after, Node context)> _steps =
            new List<(GodotObject, StringName, Variant, Variant, Node)>();

        private GodotUndoBatch(string name, GodotUndoBatch? outer)
        {
            _name = name;
            _outer = outer;
        }

        /// <summary>The batch edits go into, if one is open on this thread.</summary>
        public static GodotUndoBatch? Open => _open;

        public static GodotUndoBatch Begin(string name) => _open = new GodotUndoBatch(name, _open);

        public void Add(GodotObject owner, StringName property, Variant before, Variant after, Node context)
            => _steps.Add((owner, property, before, after, context));

        public void Dispose()
        {
            _open = _outer;
            if (_steps.Count == 0) return;
            // A batch inside another hands its steps to the outer one: the outermost is the single step.
            if (_outer != null)
            {
                _outer._steps.AddRange(_steps);
                return;
            }
            Commit(_name, _steps);
        }

        /// <summary>
        /// One action holding <paramref name="steps"/>: done in order, undone in reverse. Committed by running it when a
        /// resource is among the owners (so the editor marks it edited and saves it), without running it otherwise
        /// (the values are set already). Once the action is open it is always committed: an action left open makes
        /// every later editor action nest inside it, and the editor's undo stops working.
        /// </summary>
        public static void Commit(string name, IReadOnlyList<(GodotObject owner, StringName property, Variant before, Variant after, Node context)> steps)
        {
            EditorUndoRedoManager undo;
            try
            {
                undo = EditorInterface.Singleton.GetEditorUndoRedo();
                undo.CreateAction(name, UndoRedo.MergeMode.Disable, steps[0].context);
            }
            catch (Exception ex)
            {
                GD.PushWarning($"[AkerMcp] {name}: the values are set, but no undo step was recorded ({ex.Message}).");
                return;
            }
            bool resource = false;
            try
            {
                foreach (var s in steps)
                {
                    undo.AddDoProperty(s.owner, s.property, s.after);
                    resource |= s.owner is Resource;
                }
                for (int i = steps.Count - 1; i >= 0; i--) undo.AddUndoProperty(steps[i].owner, steps[i].property, steps[i].before);
            }
            catch (Exception ex)
            {
                GD.PushWarning($"[AkerMcp] {name}: the undo step may be incomplete ({ex.Message}).");
            }
            finally
            {
                undo.CommitAction(resource);
            }
        }
    }
}
#endif
