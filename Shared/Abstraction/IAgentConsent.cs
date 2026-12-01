namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// Optional. An engine that lets the user grant and revoke an agent's access implements
    /// this, and the server stops working around the answer.
    ///
    /// It exists because refusal and inability used to look identical on the wire. An adapter
    /// that declined a screenshot returned null; so does an adapter that has no screen capture
    /// at all; and the server, seeing null, fell back to an OS-level window grab — which is
    /// exactly right for the second case and exactly wrong for the first. The user revoked the
    /// session and got a photograph of their screen anyway, taken by the half of the system
    /// their revocation never reached.
    ///
    /// The policy is enforced on both sides of the pipe. The plugin asks it before every request
    /// and declines (CONSENT_DECLINED) all of them while not granted, except the connection's own
    /// housekeeping (ping, get_consent, get_project_info), and every change while read-only. The
    /// server asks it before the calls that reach around the engine to the operating system. An
    /// engine that does not implement it is not policed — the answer is NOT_SUPPORTED, the server
    /// asks once per connection and never again, and no call pays for a rule that is not there.
    ///
    /// An adapter that implemented this before the plugin enforced it now has its inspect path
    /// declined while it reports not granted: that is what "not granted" says.
    /// </summary>
    public interface IAgentConsent
    {
        /// <summary>
        /// Whether the agent may act right now. Called before every request the plugin handles,
        /// on whatever thread the request arrived on and possibly on several at once, and by the
        /// server before an OS-level call — while the main thread may be the thing that is stuck.
        /// So it must be a cheap, thread-safe read of current state (volatile fields), never a
        /// prompt, a blocking wait or a main-thread call.
        /// </summary>
        ConsentState GetConsent();
    }

    /// <summary>What the engine's consent policy currently says.</summary>
    public class ConsentState
    {
        /// <summary>False when the user has revoked or not yet granted the session.</summary>
        public bool Granted { get; set; } = true;

        /// <summary>
        /// Why, in words a caller can act on and a user can recognise ("the session was
        /// revoked at 14:12"). Shown verbatim when a tool declines, so it is worth writing.
        /// </summary>
        public string? Reason { get; set; }

        /// <summary>
        /// Granted for looking only: reads go through, and every request that changes something — in the
        /// engine, or at the OS level (clicks, keys) — is declined with <see cref="Reason"/>. False by default,
        /// so a policy written before this existed means what it always meant.
        /// </summary>
        public bool ReadOnly { get; set; }
    }
}
