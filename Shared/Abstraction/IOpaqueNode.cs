namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// A node whose engine object lives in another process — an engine reached through `aker-mcp remote` (JavaScript,
    /// Python, Lua). Its <see cref="ISceneNode.UnderlyingObject"/> is a stand-in, nothing to reflect on: inspect
    /// describes it by its declared surface at any depth, and set_property hands it the value as the caller wrote it (a
    /// <c>System.Text.Json.JsonElement</c>), since no CLR type on this side says what to convert it to. Its
    /// GetProperty may return a JsonElement too, which goes back out as it came.
    /// </summary>
    public interface IOpaqueNode
    {
    }
}
