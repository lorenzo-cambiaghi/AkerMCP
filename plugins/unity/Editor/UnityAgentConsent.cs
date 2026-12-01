#nullable enable

using System;
using UnityEditor;
using AkerMcp.Shared.Abstraction;

namespace AkerMcp.Unity
{
    /// <summary>
    /// The user's say over the agent, from Window > AkerMcp: Pause AI declines every request, Read-only lets the agent
    /// look but not change anything. The server reads it too before any OS-level tool (window capture, clicks, keys), so
    /// a pause is not routed around through the screen.
    /// <para>
    /// Kept in SessionState, so a recompile does not lift a pause; a new editor session starts unpaused. GetConsent is
    /// called from the pipe's thread, where SessionState is not to be touched: the state lives in volatile fields, written
    /// on the main thread (the window, or the load after a domain reload) and read from anywhere.
    /// </para>
    /// </summary>
    [InitializeOnLoad]
    public sealed class UnityAgentConsent : IAgentConsent
    {
        private const string PausedKey = "AkerMcp.AgentPaused";
        private const string ReadOnlyKey = "AkerMcp.AgentReadOnly";
        private const string SinceKey = "AkerMcp.AgentConsentSince";

        private static volatile bool _paused;
        private static volatile bool _readOnly;
        private static volatile string _since = "";

        static UnityAgentConsent()
        {
            _paused = SessionState.GetBool(PausedKey, false);
            _readOnly = SessionState.GetBool(ReadOnlyKey, false);
            _since = SessionState.GetString(SinceKey, "");
        }

        /// <summary>Every request is declined. Main thread only.</summary>
        public static bool Paused
        {
            get => _paused;
            set
            {
                if (_paused == value) return;
                _paused = value;
                SessionState.SetBool(PausedKey, value);
                Stamp();
            }
        }

        /// <summary>Requests that change something are declined; reads go through. Main thread only.</summary>
        public static bool ReadOnly
        {
            get => _readOnly;
            set
            {
                if (_readOnly == value) return;
                _readOnly = value;
                SessionState.SetBool(ReadOnlyKey, value);
                Stamp();
            }
        }

        public ConsentState GetConsent()
        {
            if (_paused)
                return new ConsentState { Granted = false, Reason = $"the user paused the AI in Window > AkerMcp{_since}" };
            if (_readOnly)
                return new ConsentState { Granted = true, ReadOnly = true, Reason = $"read-only, set in Window > AkerMcp{_since}" };
            return new ConsentState();
        }

        private static void Stamp()
        {
            _since = " at " + DateTime.Now.ToString("HH:mm");
            SessionState.SetString(SinceKey, _since);
        }
    }
}
