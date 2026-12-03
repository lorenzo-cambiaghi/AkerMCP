#nullable enable

namespace AkerMcp.Unity
{
    /// <summary>
    /// One Ctrl+Z step per MCP request that changes something. Unity starts a new undo group on a mouse or key event, and
    /// requests arrive with neither: an AI's create and the edits after it all landed in one group, so a single Ctrl+Z took
    /// back several calls at once (measured in AkerMcpEditorChecks).
    /// <para>
    /// The group is opened by the request's first change (<see cref="BeginChange"/>), not when the request starts: a read
    /// that arrives while the user is dragging a handle or a slider would otherwise cut that drag into two Ctrl+Z steps,
    /// and reads are most of the traffic (inspect, get_property, the polls of refresh_scripts and get_play_state). When the
    /// request ends, everything it recorded is collapsed into its group, so an execute script or a Unity API that starts
    /// groups of its own is still one step.
    /// </para>
    /// <para>
    /// Called on the main thread only: by the dispatcher around each request, and by every adapter path that records undo.
    /// Outside a request (a menu item, a user action) <see cref="BeginChange"/> does nothing.
    /// </para>
    /// </summary>
    public static class UnityUndoGroup
    {
        private static bool _inRequest;
        private static int _group = -1;

        public static void RequestStarting()
        {
            _inRequest = true;
            _group = -1;
        }

        /// <summary>Called before a request records its first change; opens the request's group once.</summary>
        public static void BeginChange(string name)
        {
#if UNITY_EDITOR
            if (!_inRequest || _group >= 0) return;
            UnityEditor.Undo.IncrementCurrentGroup();
            UnityEditor.Undo.SetCurrentGroupName(name);
            _group = UnityEditor.Undo.GetCurrentGroup();
#endif
        }

        public static void RequestFinished()
        {
#if UNITY_EDITOR
            if (_group >= 0) UnityEditor.Undo.CollapseUndoOperations(_group);
#endif
            _inRequest = false;
            _group = -1;
        }
    }
}
