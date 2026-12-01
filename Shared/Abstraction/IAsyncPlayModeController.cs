using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// Optional, on an <see cref="IPlayModeController"/>: a pause and a step that wait for the game without holding the
    /// editor. <see cref="IPlayModeController.SetPaused"/> and <see cref="IPlayModeController.Step"/> are dispatched to the
    /// main thread; a game that runs in a process of its own (Godot's) answers through the editor's main thread, so a step
    /// that waited there for its frames would wait for ever. The plugin calls these off the main thread instead.
    /// <para>
    /// The implementation dispatches to the main thread itself for what touches the editor, and answers with the state
    /// once the game has done what was asked (the frames stepped, not only requested).
    /// </para>
    /// </summary>
    public interface IAsyncPlayModeController
    {
        Task<PlayState> SetPausedAsync(bool paused, CancellationToken ct);
        Task<PlayState> StepAsync(int frames, CancellationToken ct);
    }
}
