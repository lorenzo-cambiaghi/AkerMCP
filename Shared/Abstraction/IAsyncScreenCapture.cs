using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// Optional, on an <see cref="IScreenCapture"/>: a capture that waits for another process, such as a frame a Godot
    /// game takes of itself and hands back through the editor's main thread. Called off the main thread, for the same
    /// reason as <see cref="IAsyncPlayModeController"/>.
    /// <para>
    /// Null means this view is not one it captures that way: the plugin then calls <see cref="IScreenCapture.CaptureView"/>
    /// on the main thread, as for an engine without this interface. It is not asked for a framed capture (focus_object).
    /// </para>
    /// </summary>
    public interface IAsyncScreenCapture
    {
        Task<(byte[] bytes, string contentType)?> CaptureViewAsync(string viewType, CancellationToken ct);
    }
}
