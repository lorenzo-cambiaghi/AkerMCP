namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// Optional, on the <see cref="IEngineCapabilities"/> of an engine whose window is not this process's: one reached
    /// through `aker-mcp remote` runs in another process (a browser, Blender), and this process is the bridge's console.
    /// The OS-level fallbacks of take_screenshot and send_input find the engine's window through get_window_info; without
    /// this they found the console the bridge runs in, and input meant for the game was typed into a terminal.
    /// </summary>
    public interface IEngineWindow
    {
        /// <summary>The engine's process id; 0 when it cannot say (a web page does not know its browser's).</summary>
        int ProcessId { get; }

        /// <summary>A substring of the engine window's title; null when it has none to give. Never a guess.</summary>
        string? WindowTitle { get; }
    }
}
