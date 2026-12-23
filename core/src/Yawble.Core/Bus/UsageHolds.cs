using System.Globalization;
using System.Text.Json.Nodes;
using Yawble.Core.Launch;
using static Yawble.Core.Bus.MessageFields;

namespace Yawble.Core.Bus;

/// <summary>
/// The rules of a run a rate or usage limit stopped (failure class "rate"), as the bus applies them:
/// <list type="bullet">
/// <item>Scope: a usage limit (plan, session, quota, Yawble Cloud's monthly limit) holds every member on the same agent
/// account (the agent CLI and the member's credential choice), in every team and deliverable; a rate limit holds only the
/// member it stopped. Held work stays queued where it is and starts when the hold ends.</item>
/// <item>A reset the provider stated is waited for as stated. An unknown reset waits 5 minutes, then 15, then an hour, then
/// the agent's own window (<see cref="AgentWindow"/>) for each further limit on the same hold in a row; a limit again
/// within <see cref="ImmediateRepeat"/> of the last wait ending is one step longer still.</item>
/// <item>A hold ends at its time; a member hold also when that member's later run ends; any hold when a person resumes it (bus.usageHoldResume, or an
/// answer to its question); or, for Yawble Cloud, when the cloud accepts calls again. An untimed (monthly) hold ends only so.</item>
/// <item>When a hold has ended and the limited member has no queued work, the deliverable's Manager (the Manager itself when
/// it was limited) is told to resume. A stated reset, a person's resume and the cloud's return do not count toward
/// <see cref="BusEngine.MaxAutomaticResumes"/>; unknown resets do, and once they are used up the person is asked (Needs you).</item>
/// </list>
/// Everything is read again from the log (the failed rows' run fields, <see cref="ClearedType"/> rows, completions), so
/// there is no state to lose.
/// </summary>
public static class UsageLimitPolicy
{
    /// <summary>The unknown-reset waits, step by step; past the last, <see cref="AgentWindow"/>.</summary>
    public static readonly IReadOnlyList<TimeSpan> UnknownLadder = [TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];

    /// <summary>A limit this soon after the last wait ended is evidence the wait was too short.</summary>
    public static readonly TimeSpan ImmediateRepeat = TimeSpan.FromMinutes(2);

    /// <summary>Limits further apart than this are not one run of limits (the unknown wait starts again).</summary>
    public static readonly TimeSpan StreakWindow = TimeSpan.FromHours(24);

    /// <summary>A host row: a person (or the service's return) ended a hold. Payload { holdKey, by }.</summary>
    public const string ClearedType = "usage.holdCleared";

    /// <summary>On a resume instruction: true when it does not count toward the cap.</summary>
    public const string FreeResumeField = "resetKnown";

    /// <summary>On a Needs you question about a hold: the failed row's seq, and the hold's key.</summary>
    public const string QuestionOfField = "usageHoldOf", QuestionKeyField = "usageHoldKey";

    public const string AgentScope = "agent", MemberScope = "member";

    /// <summary>The longest unknown wait, per agent CLI: its provider's own usage window, as its documentation describes it.</summary>
    public static TimeSpan AgentWindow(string? agent) => (agent is null ? null : Policy.AgentClis.Canonical(agent)) switch
    {
        "claude" => TimeSpan.FromHours(5),       // the plan's five-hour session window
        "codex" => TimeSpan.FromHours(5),        // the primary window (x-codex-primary-window-minutes 300)
        "antigravity" => TimeSpan.FromHours(5),  // the quota refresh window
        "copilot" => TimeSpan.FromHours(1),
        "grok" => TimeSpan.FromHours(2),
        "yawble-agent" => TimeSpan.FromHours(1),
        _ => TimeSpan.FromHours(5),
    };

    /// <summary>The unknown-reset wait at <paramref name="step"/> (0: the first).</summary>
    public static TimeSpan UnknownWait(int step, string? agent)
    {
        if (step < 0) step = 0;
        if (step < UnknownLadder.Count) return UnknownLadder[step];
        var window = AgentWindow(agent);
        return window > UnknownLadder[^1] ? window : UnknownLadder[^1];
    }

    public static string AgentKey(string agent, string credential) => $"agent:{agent}/{credential}";

    public static string MemberKey(string qualified) => $"member:{qualified}";

    /// <summary>
    /// A stored hold key as it is read now: "agent:grok-unified/..." (any letter case) is "agent:grok/...", because the one Grok
    /// agent was stored under both ids. Any other key is returned unchanged. The bus log is not rewritten.
    /// </summary>
    public static string ReadKey(string key)
    {
        const string prefix = "agent:";
        if (key is null || !key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return key!;
        var slash = key.IndexOf('/', prefix.Length);
        var agent = slash < 0 ? key[prefix.Length..] : key[prefix.Length..slash];
        var canonical = Policy.AgentClis.Canonical(agent);
        return canonical == agent.Trim() && canonical == agent ? key : prefix + canonical + (slash < 0 ? "" : key[slash..]);
    }

    /// <summary>A stored hold agent id as it is read now (see <see cref="ReadKey"/>).</summary>
    public static string? ReadAgent(string? agent) => agent is null ? null : Policy.AgentClis.Canonical(agent);
}

/// <summary>
/// One hold, as the screens, Health and the sweep read it. <paramref name="Until"/> is null for an untimed hold;
/// <paramref name="Active"/> is whether it holds now; <paramref name="EndedBy"/> says why it ended ("time", "completed",
/// "person", "available") when it has.
/// </summary>
public sealed record UsageHold(
    long FailedSeq, long Deliverable, string Member, string Key, string Scope, string? Agent, string? Credential, string Kind,
    DateTimeOffset? Until, bool ResetKnown, bool ActionRequired, int Step, string? Reason, string? Evidence, DateTimeOffset Since,
    bool Active, string? EndedBy)
{
    /// <summary>A row from before holds had keys: a transcript rate limit holds its member and is never resumed; any other is resumed by time and holds nobody.</summary>
    public bool Unkeyed { get; init; }

    /// <summary>An unkeyed usage-limit row: resumed by time, never held.</summary>
    public bool HoldsNobody { get; init; }

    /// <summary>Whether this hold holds <paramref name="member"/> (team/name) whose agent account key is <paramref name="agentKey"/>.</summary>
    public bool Holds(string member, string? agentKey) =>
        Active && (Scope == UsageLimitPolicy.AgentScope
            ? agentKey is not null && string.Equals(UsageLimitPolicy.ReadKey(Key), UsageLimitPolicy.ReadKey(agentKey), StringComparison.OrdinalIgnoreCase)
            : string.Equals(Member, member, StringComparison.OrdinalIgnoreCase));

    public JsonObject ToJson() => new()
    {
        ["failedSeq"] = FailedSeq,
        ["deliverable"] = Deliverable,
        ["member"] = Member,
        ["key"] = Key,
        ["scope"] = Scope,
        ["agent"] = Agent,
        ["credential"] = Credential,
        ["kind"] = Kind,
        ["until"] = Until?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        ["resetKnown"] = ResetKnown,
        ["actionRequired"] = ActionRequired,
        ["step"] = Step,
        ["reason"] = Reason,
        ["evidence"] = Evidence,
        ["since"] = Since.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
        ["active"] = Active,
        ["endedBy"] = EndedBy,
    };
}

/// <summary>Reads the holds from the log. The caller holds the gate (or reads a store of its own).</summary>
internal static class UsageHolds
{
    /// <summary>How many of the newest failed, completed and cleared rows are read.</summary>
    internal const int Window = 400;

    /// <summary>
    /// Every recent limit row, newest last, each with whether it holds now. Only the newest row of a key can hold; an
    /// older one on the same key has ended ("superseded" by that newer limit, which carries the wait on).
    /// <paramref name="agentKeyOf"/> gives a member's (team/name) agent account key now, or null.
    /// </summary>
    internal static IReadOnlyList<UsageHold> Read(BusStore store, DateTimeOffset now, Func<string, string?> agentKeyOf)
    {
        var failed = store.RecentOfType(MessageTypes.Failed, Window);
        var rows = new List<UsageHold>();
        foreach (var f in failed)
            if (FromRow(f) is { } h) rows.Add(h);
        if (rows.Count == 0) return rows;

        var completed = store.RecentOfType(MessageTypes.Completed, Window);
        var cleared = new List<(long Seq, string Key, string By)>();
        foreach (var c in store.RecentOfType(UsageLimitPolicy.ClearedType, Window))
            if (Payload(c) is { } p && Text(p, UsageLimitFields.Key) is { } key) cleared.Add((c.Seq, UsageLimitPolicy.ReadKey(key), Text(p, "by") ?? "person"));
        var newest = rows.GroupBy(r => r.Key, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Max(r => r.FailedSeq), StringComparer.OrdinalIgnoreCase);

        var result = new List<UsageHold>(rows.Count);
        foreach (var h in rows)
        {
            string? ended = null;
            if (newest[h.Key] != h.FailedSeq) ended = "superseded";
            else if (cleared.LastOrDefault(c => c.Seq > h.FailedSeq && string.Equals(c.Key, h.Key, StringComparison.OrdinalIgnoreCase)) is { Key: not null } c)
                ended = c.By;
            // A member hold follows the member's latest run only: a later run of it that completed or ended otherwise ends it.
            // An agent hold is not ended by another member's completion (that run may have started before the limit).
            else if (h.Scope == UsageLimitPolicy.MemberScope
                     && completed.Any(m => m.Seq > h.FailedSeq && OnHold(h, m.Source, agentKeyOf))) ended = "completed";
            else if (h.Scope == UsageLimitPolicy.MemberScope
                     && failed.Any(m => m.Seq > h.FailedSeq && string.Equals(m.Source, h.Member, StringComparison.OrdinalIgnoreCase)))
                ended = "superseded";
            else if (h.Until is { } until && until <= now) ended = "time";
            var active = ended is null && !h.HoldsNobody;
            result.Add(h with { Active = active, EndedBy = ended });
        }
        return result;
    }

    private static bool OnHold(UsageHold h, string source, Func<string, string?> agentKeyOf) =>
        h.Scope == UsageLimitPolicy.AgentScope
            ? agentKeyOf(source) is { } ak && string.Equals(UsageLimitPolicy.ReadKey(ak), h.Key, StringComparison.OrdinalIgnoreCase)
            : string.Equals(source, h.Member, StringComparison.OrdinalIgnoreCase);

    /// <summary>A failed row of class "rate" as a hold (not yet judged active), or null.</summary>
    internal static UsageHold? FromRow(Message failed)
    {
        if (Payload(failed) is not { } p || Text(p, "failureClass") != FailureClasses.Rate) return null;
        var run = p["run"] as JsonObject;
        var reason = Text(p, "reason");
        DateTimeOffset? until = run is not null && Text(run, UsageLimitFields.RetryAfter) is { } ra
            && DateTimeOffset.TryParse(ra, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
        var key = run is null ? null : Text(run, UsageLimitFields.Key) is { } stored ? UsageLimitPolicy.ReadKey(stored) : null;
        if (key is null)
        {
            // Rows from before holds had keys: a transcript rate limit held its member; a usage limit held nobody.
            var transcript = RateLimitedRun.Is(FailureClasses.Rate, reason);
            if (until is null) return null;
            return new UsageHold(failed.Seq, failed.CorrelationId, failed.Source, UsageLimitPolicy.MemberKey(failed.Source), UsageLimitPolicy.MemberScope,
                null, null, transcript ? UsageLimitKinds.Rate : UsageLimitKinds.Usage, until, transcript, false, 0, reason, null, failed.OccurredAt, true, null)
            { Unkeyed = true, HoldsNobody = !transcript };
        }
        var actionRequired = run![UsageLimitFields.ActionRequired] is JsonValue ar && ar.TryGetValue<bool>(out var b) && b;
        var known = run[UsageLimitFields.ResetKnown] is JsonValue rk && rk.TryGetValue<bool>(out var k) ? k : until is not null;
        var step = run[UsageLimitFields.Step] is JsonValue sv && sv.TryGetValue<int>(out var s) ? s : 0;
        if (until is null && !actionRequired) return null;
        return new UsageHold(failed.Seq, failed.CorrelationId, failed.Source, key,
            Text(run, UsageLimitFields.Scope) ?? UsageLimitPolicy.MemberScope, UsageLimitPolicy.ReadAgent(Text(run, UsageLimitFields.Agent)), Text(run, UsageLimitFields.Credential),
            Text(run, UsageLimitFields.Kind) ?? UsageLimitKinds.Rate, until, known, actionRequired, step, reason, Text(run, UsageLimitFields.Evidence),
            failed.OccurredAt, true, null);
    }

    /// <summary>
    /// The unknown-reset step for a new limit on <paramref name="key"/> at <paramref name="now"/>: one more than the last
    /// unknown limit on that key when that one was recent (within <see cref="UsageLimitPolicy.StreakWindow"/>) and no run on
    /// the hold completed since; plus one when the limit came again within <see cref="UsageLimitPolicy.ImmediateRepeat"/>
    /// of the last wait ending.
    /// </summary>
    internal static int NextStep(BusStore store, string key, string scope, string member, DateTimeOffset now, Func<string, string?> agentKeyOf)
    {
        var last = store.RecentOfType(MessageTypes.Failed, Window).Select(FromRow).OfType<UsageHold>()
            .Where(h => !h.Unkeyed && string.Equals(h.Key, UsageLimitPolicy.ReadKey(key), StringComparison.OrdinalIgnoreCase)).LastOrDefault();
        if (last is null || now - last.Since > UsageLimitPolicy.StreakWindow) return 0;
        var probe = last with { Scope = scope, Member = member };
        if (store.RecentOfType(MessageTypes.Completed, Window).Any(m => m.Seq > last.FailedSeq && OnHold(probe, m.Source, agentKeyOf))) return 0;
        var step = last.ResetKnown ? 0 : last.Step + 1;
        if (last.Until is { } ended && now >= ended - UsageLimitPolicy.ImmediateRepeat && now - ended <= UsageLimitPolicy.ImmediateRepeat) step++;
        return step;
    }

    /// <summary>The resumes in <paramref name="thread"/> that count toward the cap (a free one says resetKnown true).</summary>
    internal static int CountedResumes(IReadOnlyList<Message> thread) =>
        thread.Count(m => m.Payload.Contains($"\"{BusEngine.AutomaticResumeMarker}\":true", StringComparison.Ordinal)
            && !m.Payload.Contains($"\"{UsageLimitPolicy.FreeResumeField}\":true", StringComparison.Ordinal));

    /// <summary>Whether the person was asked about the failed row <paramref name="seq"/> (exhausted resumes, or an untimed hold).</summary>
    internal static bool Asked(IReadOnlyList<Message> thread, long seq) =>
        thread.Any(m => m.Type == MessageTypes.NeedsDecision && m.Payload.Contains($"\"{UsageLimitPolicy.QuestionOfField}\":{seq}", StringComparison.Ordinal));

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>
/// A member a usage or rate limit holds whose wait ends by itself at <paramref name="Until"/> (UTC): the team shows it as a
/// pause, never as "Waiting on you". <paramref name="ResetKnown"/>: the provider stated the reset (false: the app's own wait).
/// </summary>
public sealed record LimitWait(long TeamId, string Team, string Member, DateTimeOffset Until, bool ResetKnown, string? Agent, string Kind, long Deliverable);

