using System;

namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// A scene graph that can make several edits one undo step: set_properties writes its edits inside one batch, so a
    /// single Ctrl+Z takes them all back. Optional, found by a type check on the <see cref="ISceneGraph"/>: an engine
    /// without it records each edit as it records a set_property. Unity needs none, since one request is one undo group
    /// there already (UnityUndoGroup); Stride opens one outer transaction, which its nested ones join.
    /// </summary>
    public interface IUndoBatch
    {
        /// <summary>Opens the batch; disposing it closes it, as one undo step named <paramref name="name"/>.</summary>
        IDisposable BeginUndoBatch(string name);
    }
}
