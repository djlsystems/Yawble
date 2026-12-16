using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Launch;
using Yawble.Core.Policy;

namespace Yawble.Core.Bus;

/// <summary>
/// Rate and usage holds (<see cref="UsageLimitPolicy"/>): a limited run's row is settled with its hold's key, scope and
/// wait before it is stored; screens and Health read the holds; a person, or the service's return, ends one.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>A member's agent account (team/name to "agent:&lt;cli&gt;/&lt;credential&gt;") as the members table says now. Under the gate.</summary>
    private Func<string, string?> AgentKeys()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in _store.MemberRows()) map[$"{m.Team}/{m.Name}"] = UsageLimitPolicy.AgentKey(AgentIdOf(m.Cli), CredentialOf(m.Credential));
        return q => map.GetValueOrDefault(q);
    }

    /// <summary>The built-in agent CLI a member's cli names (a custom agent's base CLI); the name as given, lower case, when unknown.</summary>
    internal string AgentIdOf(string? cli)
    {
        var name = (cli ?? "").Trim();
        try
        {
            if (AgentResolver?.Find(name) is { } found) return found.Cli.Id();
        }
        catch (ArgumentException) { }
        return name.ToLowerInvariant();
    }

    private static string CredentialOf(string? credential) => string.IsNullOrWhiteSpace(credential) ? "default" : credential.Trim();

    /// <summary>
    /// A rate-limited run's result as stored: its run fields get the hold's key, scope, agent and credential, and an unknown
    /// reset gets the escalating wait (retryAfter, backoffStep, resetKnown false) and a reason that says so. A stated reset
    /// keeps its time. An untimed limit keeps none. Under the gate. Never throws: a result it cannot read is stored as given.
    /// </summary>
    private RunResult SettleLimit(RunContext run, RunResult result)
    {
        // A result without the launcher's run details (a runner other than the sandbox's) is stored as given.
        if (result.Details is null) return result;
        try
        {
            var d = result.Details is null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(result.Details);
            var now = _store.Clock.GetUtcNow();
            var row = _store.MemberRows(memberId: run.Member.Id).SingleOrDefault();
            var agent = AgentIdOf(row?.Cli);
            var credential = CredentialOf(row?.Credential);
            var transcript = RateLimitedRun.Is(result.FailureClass, result.Reason);
            var kind = d.GetValueOrDefault(UsageLimitFields.Kind) as string is { } k && k is UsageLimitKinds.Rate or UsageLimitKinds.Usage or UsageLimitKinds.Monthly
                ? k : transcript ? UsageLimitKinds.Rate : UsageLimitKinds.Usage;
            var untimed = d.GetValueOrDefault(UsageLimitFields.ActionRequired) is true;
            DateTimeOffset? until = d.GetValueOrDefault(UsageLimitFields.RetryAfter) is string s
                && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
            var known = d.GetValueOrDefault(UsageLimitFields.ResetKnown) is bool b ? b && until is not null : until is not null;
            var scope = UsageLimitKinds.IsAccountWide(kind) ? UsageLimitPolicy.AgentScope : UsageLimitPolicy.MemberScope;
            var key = scope == UsageLimitPolicy.AgentScope ? UsageLimitPolicy.AgentKey(agent, credential) : UsageLimitPolicy.MemberKey(run.Member.Qualified);
            d[UsageLimitFields.Kind] = kind;
            d[UsageLimitFields.Agent] = agent;
            d[UsageLimitFields.Credential] = credential;
            d[UsageLimitFields.Scope] = scope;
            d[UsageLimitFields.Key] = key;
            var reason = result.Reason;
            if (untimed)
            {
                d.Remove(UsageLimitFields.RetryAfter);
                d[UsageLimitFields.ResetKnown] = false;
                d[UsageLimitFields.ActionRequired] = true;
            }
            else if (!known)
            {
                var step = UsageHolds.NextStep(_store, key, scope, run.Member.Qualified, now, AgentKeys());
                var wait = now + UsageLimitPolicy.UnknownWait(step, agent);
                d[UsageLimitFields.RetryAfter] = wait.ToString("O", CultureInfo.InvariantCulture);
                d[UsageLimitFields.ResetKnown] = false;
                d[UsageLimitFields.Step] = step;
                var limit = UsageLimitKinds.IsAccountWide(kind) ? "usage limit" : "rate limit";
                reason = transcript
                    ? TranscriptRateLimit.Reason(wait)
                    : $"the model's {limit} was reached and it did not say when it resets; the app waits until " +
                      $"{wait.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} UTC (unknown-reset wait {step + 1})";
            }
            else d[UsageLimitFields.ResetKnown] = true;
            return result with { Reason = reason, Details = d };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log($"run {run.RunId} of {run.Member.Qualified}: its limit could not be settled: {e.GetType().Name}: {e.Message}");
            return result;
        }
    }

    /// <summary>
    /// Ends the hold a usage question asked about, when <paramref name="decision"/> is one and the answer is not its
    /// "leave it" option (any other answer, the resume option or the person's own words, ends it). Under the gate.
    /// </summary>
    private void ClearHoldAnswered(long decision, string answer)
    {
        if (_store.Find(decision) is not { } question || MessageFields.Payload(question) is not { } payload) return;
        if (payload[UsageLimitPolicy.QuestionKeyField] is not JsonValue v || !v.TryGetValue<string>(out var key)) return;
        if (payload[UsageLimitPolicy.QuestionOfField] is not JsonValue f || !f.TryGetValue<long>(out var failedSeq)) return;
        var leave = payload["options"] is JsonArray { Count: >= 2 } options && options[1]?["reply"] is JsonValue r
            && r.TryGetValue<string>(out var leaveReply) && string.Equals(answer.Trim(), leaveReply.Trim(), StringComparison.OrdinalIgnoreCase);
        if (leave || answer.TrimStart().StartsWith("Leave it", StringComparison.OrdinalIgnoreCase)) return;
        AppendCleared(key, failedSeq, "person");
    }

    private void AppendCleared(string key, long failedSeq, string by) =>
        _store.Append(new NewMessage(UsageLimitPolicy.ClearedType,
            JsonSerializer.Serialize(new Dictionary<string, string> { [UsageLimitFields.Key] = key, ["by"] = by }),
            MessageTypes.HostSource, failedSeq));

    /// <summary>The agent account keys of <paramref name="team"/>'s members now.</summary>
    public Task<IReadOnlyList<string>> AgentAccountsOfTeamAsync(string team, CancellationToken ct) =>
        WithGate(() => (IReadOnlyList<string>)_store.MemberRows()
            .Where(m => string.Equals(m.Team, team, StringComparison.OrdinalIgnoreCase))
            .Select(m => UsageLimitPolicy.AgentKey(AgentIdOf(m.Cli), CredentialOf(m.Credential))).Distinct(StringComparer.OrdinalIgnoreCase).ToList(), ct);

    /// <summary>
    /// The members a usage or rate limit holds now whose wait ends by itself (a timed hold, with a stated reset or an
    /// automatic resume still left): nothing is the person's move for them. Switch agent and Resume now are optional. An untimed
    /// hold, or one whose automatic resumes are used up, is not here: the person is asked, and that question counts.
    /// </summary>
    public Task<IReadOnlyList<LimitWait>> LimitWaitsAsync(CancellationToken ct) =>
        WithGate(() =>
        {
            var keys = AgentKeys();
            var now = _store.Clock.GetUtcNow();
            var holds = UsageHolds.Read(_store, now, keys).Where(h => h.Active && h.Until is not null && !h.ActionRequired
                && (h.ResetKnown || h.Step + 1 < MaxAutomaticResumes)).ToList();
            var list = new List<LimitWait>();
            if (holds.Count == 0) return (IReadOnlyList<LimitWait>)list;
            foreach (var m in _store.MemberRows())
            {
                var q = $"{m.Team}/{m.Name}";
                var mine = holds.Where(h => h.Holds(q, keys(q))).OrderByDescending(h => h.Until).FirstOrDefault();
                if (mine is not null) list.Add(new LimitWait(m.TeamId, m.Team, m.Name, mine.Until!.Value, mine.ResetKnown, mine.Agent, mine.Kind, mine.Deliverable));
            }
            return list;
        }, ct);

    /// <summary>The holds now: the active ones, or with <paramref name="all"/> every recent one (ended ones say how).</summary>
    public Task<IReadOnlyList<UsageHold>> UsageHoldsAsync(bool all, CancellationToken ct) =>
        WithGate(() => (IReadOnlyList<UsageHold>)UsageHolds.Read(_store, _store.Clock.GetUtcNow(), AgentKeys()).Where(h => all || h.Active).ToList(), ct);

    /// <summary>
    /// Ends the active holds that <paramref name="key"/> names (or, with <paramref name="agent"/>, every agent hold on that
    /// CLI): a person's resume ("person") or the service accepting calls again ("available"). The Manager is told to resume
    /// at the next sweep (free: it does not count toward the cap). Returns the holds ended. At least one of key and agent.
    /// </summary>
    public Task<IReadOnlyList<UsageHold>> ResumeUsageHoldsAsync(string? key, string? agent, string by, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key) && string.IsNullOrWhiteSpace(agent)) throw new BusRefusal("bad_hold", "name the hold's key, or an agent");
        if (by is not ("person" or "available")) throw new ArgumentOutOfRangeException(nameof(by));
        return WithGate(() =>
        {
            var ended = new List<UsageHold>();
            foreach (var h in UsageHolds.Read(_store, _store.Clock.GetUtcNow(), AgentKeys()).Where(h => h.Active))
            {
                var match = !string.IsNullOrWhiteSpace(key)
                    ? string.Equals(h.Key, key.Trim(), StringComparison.OrdinalIgnoreCase)
                    : h.Scope == UsageLimitPolicy.AgentScope && string.Equals(h.Agent, agent!.Trim(), StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
                AppendCleared(h.Key, h.FailedSeq, by);
                ended.Add(h);
                Log($"{h.Kind} hold {h.Key} ended by {by} (deliverable {h.Deliverable})");
            }
            if (ended.Count > 0) Signal();
            return (IReadOnlyList<UsageHold>)ended;
        }, ct);
    }

    /// <summary>The service accepts model calls again for <paramref name="agent"/>: its holds end (fire and forget; errors are logged).</summary>
    public void UsageAvailable(string agent) =>
        _ = ResumeUsageHoldsAsync(null, agent, "available", CancellationToken.None).ContinueWith(
            t => Log($"ending {agent}'s holds failed: {t.Exception?.GetBaseException().Message}"), TaskContinuationOptions.OnlyOnFaulted);
}

