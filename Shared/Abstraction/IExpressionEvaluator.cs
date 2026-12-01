using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AkerMcp.Shared.Abstraction
{
    /// <summary>
    /// Optional, next to an <see cref="ICodeExecutor"/> whose language is not C#. The probes of sample_state,
    /// assert_state and playtest are expressions the AI writes in the engine's language; on a C# engine the server wraps
    /// them into one execute script, which an engine that runs JavaScript, Python or Lua could not compile. An engine
    /// that implements this evaluates them itself, all in the same frame, and answers with one value or one error each.
    /// </summary>
    public interface IExpressionEvaluator
    {
        /// <returns>One entry per expression, in order.</returns>
        Task<IReadOnlyList<ExpressionValue>> Evaluate(IReadOnlyList<string> expressions, int timeoutMs, CancellationToken ct = default);
    }

    /// <summary>What one expression gave: its value as JSON (null for a null), or why it failed.</summary>
    public sealed class ExpressionValue
    {
        public JsonElement? Value { get; set; }
        public string? Error { get; set; }
    }
}
