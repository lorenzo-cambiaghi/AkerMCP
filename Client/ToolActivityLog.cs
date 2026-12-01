using System;
using System.Collections.Generic;
using System.Threading;

namespace AkerMcp.Client
{
    /// <summary>One request the plugin answered, or a run of identical ones.</summary>
    public sealed class ToolActivity
    {
        /// <summary>When the request (the last of a run) started.</summary>
        public DateTime StartedUtc { get; set; }
        public string Method { get; set; } = "";

        /// <summary>What it was about: the object path, target or file it named, when it named one.</summary>
        public string? Target { get; set; }

        public long ElapsedMs { get; set; }
        public bool Succeeded { get; set; }

        /// <summary>Declined by the editor's consent policy (Pause AI, Read-only), not failed.</summary>
        public bool Declined { get; set; }

        /// <summary>The first line of the error, when it failed or was declined.</summary>
        public string? Error { get; set; }

        /// <summary>How many identical requests in a row this entry stands for: a poll is one line, not thirty.</summary>
        public int Count { get; set; } = 1;

        /// <summary>The last request of the run, so a failure found after answering (a reply too large) can be noted.</summary>
        public int RequestId { get; set; }

        internal bool SameAs(ToolActivity other) =>
            Method == other.Method && Target == other.Target && Succeeded == other.Succeeded
            && Declined == other.Declined && Error == other.Error;

        internal ToolActivity Copy() => (ToolActivity)MemberwiseClone();
    }

    /// <summary>
    /// The last requests the plugin answered, newest last, so the editor can show what the AI is doing while it does it:
    /// "1 AI client connected" said that something was there, never what it touched. A fixed ring, safe to write from the
    /// pipe threads and read from the editor's. A request identical to the one before it (the server polling the play
    /// state, assert_state polling its condition) adds to that entry's count instead of pushing the rest out.
    /// <see cref="Version"/> changes on every entry, so a panel repaints only when there is something new to show.
    /// Entries are never changed once handed out: a new count is a new entry in the same slot.
    /// </summary>
    public sealed class ToolActivityLog
    {
        public const int Capacity = 30;

        private readonly ToolActivity[] _ring = new ToolActivity[Capacity];
        private readonly object _lock = new object();
        private int _next;
        private int _count;
        private int _version;

        /// <summary>Changes with every entry: compare it with the one last drawn.</summary>
        public int Version => Volatile.Read(ref _version);

        public void Add(ToolActivity entry)
        {
            lock (_lock)
            {
                var lastSlot = (_next - 1 + Capacity) % Capacity;
                if (_count > 0 && _ring[lastSlot].SameAs(entry))
                {
                    var run = entry.Copy();
                    run.Count = _ring[lastSlot].Count + 1;
                    _ring[lastSlot] = run;
                }
                else
                {
                    _ring[_next] = entry;
                    _next = (_next + 1) % Capacity;
                    if (_count < Capacity) _count++;
                }
                _version++;
            }
        }

        /// <summary>
        /// A request logged as answered whose answer could not be sent after all: it becomes a failure. Out of a run
        /// of identical successes, it is taken out of the count and logged on its own.
        /// </summary>
        public void MarkFailed(int requestId, string error)
        {
            lock (_lock)
            {
                for (int i = 0; i < _count; i++)
                {
                    var slot = (_next - 1 - i + Capacity * 2) % Capacity;
                    var e = _ring[slot];
                    if (e.RequestId != requestId) continue;
                    var failed = e.Copy();
                    failed.Count = 1;
                    failed.Succeeded = false;
                    failed.Error = error;
                    if (e.Count > 1 && i == 0)
                    {
                        var rest = e.Copy();
                        rest.Count = e.Count - 1;
                        _ring[slot] = rest;
                        _ring[_next] = failed;
                        _next = (_next + 1) % Capacity;
                        if (_count < Capacity) _count++;
                    }
                    else
                    {
                        _ring[slot] = failed;
                    }
                    _version++;
                    return;
                }
            }
        }

        /// <summary>The entries kept, oldest first.</summary>
        public List<ToolActivity> Snapshot() => Snapshot(out _);

        /// <summary>The entries kept, oldest first, and the version they are: read together, so none is missed.</summary>
        public List<ToolActivity> Snapshot(out int version)
        {
            lock (_lock)
            {
                var list = new List<ToolActivity>(_count);
                var start = (_next - _count + Capacity) % Capacity;
                for (int i = 0; i < _count; i++) list.Add(_ring[(start + i) % Capacity]);
                version = _version;
                return list;
            }
        }

        /// <summary>Puts back entries saved before a domain reload, oldest first; the newest are kept if there are more.</summary>
        public void Restore(IEnumerable<ToolActivity> entries)
        {
            lock (_lock)
            {
                foreach (var e in entries)
                {
                    _ring[_next] = e;
                    _next = (_next + 1) % Capacity;
                    if (_count < Capacity) _count++;
                }
                _version++;
            }
        }
    }
}
