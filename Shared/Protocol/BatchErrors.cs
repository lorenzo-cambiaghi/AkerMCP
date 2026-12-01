using System;
using System.Collections.Generic;

namespace AkerMcp.Shared.Protocol
{
    /// <summary>
    /// The errors of a set_properties batch, kept short. A "Cannot resolve" lists every member of the type, so 64 edits
    /// that misspell one member came back as 64 copies of the list, tens of KB in the model's context. A repeat points at
    /// the result that already shows it, and a long error is cut.
    /// </summary>
    public sealed class BatchErrors
    {
        public const int MaxLength = 500;
        private readonly Dictionary<string, int> _firstAt = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>The error to report for the edit at <paramref name="index"/> (its place in results).</summary>
        public string Report(string error, int index)
        {
            if (_firstAt.TryGetValue(error, out var first)) return $"same error as results[{first}]";
            _firstAt[error] = index;
            return error.Length <= MaxLength ? error : error.Substring(0, MaxLength) + " ... (cut)";
        }
    }
}
