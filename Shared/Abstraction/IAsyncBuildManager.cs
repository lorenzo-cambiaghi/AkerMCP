using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// Optional, on an <see cref="IBuildManager"/>: a build that does not hold the editor. <see cref="IBuildManager.Build"/>
    /// is dispatched to the main thread and holds it for the whole build; an engine whose build is an external process
    /// (a headless Godot export, a Stride `dotnet build`) implements this instead, and the plugin calls it off the main
    /// thread, so the editor stays usable for the minutes it takes.
    /// <para>
    /// The implementation dispatches to the main thread itself for what reads the editor (presets, the project), runs
    /// the process off it, and honours <paramref name="ct"/>: it is cancelled when the AI client cancels build_player or
    /// the server gives up on it, and the process tree is killed then.
    /// </para>
    /// </summary>
    public interface IAsyncBuildManager
    {
        Task<BuildResult> BuildAsync(BuildRequest request, CancellationToken ct);
    }
}
