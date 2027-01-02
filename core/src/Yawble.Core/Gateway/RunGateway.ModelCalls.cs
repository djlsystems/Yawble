namespace Yawble.Core.Gateway;

/// <summary>
/// Each model call is told to the run once: when it came in (<see cref="RunGatewaySpec.ModelRequest"/>), and then how it
/// ended, an answer or why not. Every way out of the gateway that is not an answer is a failure.
/// </summary>
public sealed partial class RunGateway
{
    /// <summary>A POST to a messages, responses or chat/completions path: not count_tokens, model lists or anything else.</summary>
    internal static bool IsModelCall(string method, string path) =>
        method == "POST" && path is "/v1/messages" or "/v1/responses" or "/v1/chat/completions"
            or "/responses" or "/chat/completions" or "/backend-api/codex/responses";

    private sealed class ModelCall(Action<string?>? ended) : IDisposable
    {
        private Action<string?>? _ended = ended;

        /// <summary>The upstream's status, once it answered; null: there was no connection.</summary>
        public int? Status { get; set; }

        public void Answered() => End(null);

        public void Failed(int status)
        {
            Status = status;
            End(Why());
        }

        public void Ended(ModelAnswerVerdict verdict)
        {
            if (verdict == ModelAnswerVerdict.Answer) Answered();
            else End(verdict == ModelAnswerVerdict.Error ? $"status {Status}, an error in the answer" : Why());
        }

        public void Dispose() => End(Why());

        private string Why() => Status switch
        {
            null => "no connection",
            >= 200 and < 300 => $"status {Status}, no complete answer",
            _ => $"status {Status}",
        };

        private void End(string? why)
        {
            var report = _ended;
            _ended = null;
            report?.Invoke(why);
        }
    }
}
