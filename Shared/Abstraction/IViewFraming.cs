using System;

namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// Optional, implemented by the same object as <see cref="IScreenCapture"/>: frames a scene object in the editor's
    /// scene view for one capture, as pressing F on it would, and puts the view back afterwards. It powers
    /// take_screenshot's focus_object, which used to take an execute script moving the editor camera by hand.
    /// <para>
    /// The view is put back because a screenshot is a read: it is allowed while the editor is read-only, and the person
    /// at the editor should not find their view moved by a look.
    /// </para>
    /// </summary>
    public interface IViewFraming
    {
        /// <summary>
        /// Runs on the main thread. Frames <paramref name="node"/> in the scene view the capture reads; disposing the
        /// result puts that view back as it was. Throws when there is no scene view to frame it in.
        /// </summary>
        IDisposable FrameInSceneView(ISceneNode node);
    }
}
