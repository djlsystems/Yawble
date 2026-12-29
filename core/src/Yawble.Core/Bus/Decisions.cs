using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Policy;

namespace Yawble.Core.Bus;

/// <summary>
/// The actions an option of a needs_decision may carry. Fixed in the core: an agent can only name one, never apply
/// it; the core applies it when the person answers with that option (UiRpc bus.answer, optionIndex).
/// </summary>
public static class DecisionActions
{
    /// <summary>Turns on the team's "Allow localhost (macOS)" (teams.localhost), as Team settings > Network does.</summary>
    public const string AllowLocalhostMac = "team.allowLocalhostMac";

    /// <summary>
    /// The person says yes to closing the deliverable over a tester's FAIL on the decision's card (accepted,
    /// or won't-do). Only on a decision with <c>card</c> and <c>kind</c>; the app changes no setting, the bus records the
    /// yes on the answer (<c>closeOverFail</c>) and deliverable_complete then goes through, listing the card in closedOverFail.
    /// </summary>
    public const string CloseOverFail = "deliverable.closeOverFail";

    public static readonly IReadOnlyList<string> All = [AllowLocalhostMac, CloseOverFail];

    public static bool IsKnown(string? action) => action is not null && All.Contains(action, StringComparer.Ordinal);
}

/// <summary>
/// When the person has answered a needs_decision: a reply to it (causation = the question), or a reply to another
/// question of the same asker in the same deliverable sent after it (a second run asking the same thing twice is settled
/// by one answer). Nothing else the person (or the app in the person's name) tells the asker later settles it: a nudge,
/// a host or tool ask's outcome, a host task's result all carry the person's source but answer nothing, and a question
/// they settled vanished from Needs you while still unanswered. A question the person closed as obsolete
/// (<see cref="MessageTypes.DecisionObsolete"/>, a person row caused by it) is settled the same way. One rule for every
/// reader: <see cref="BusStore.OpenDecisions"/> and <see cref="BusStore.OldDecisions"/> in SQL, the rest through <see cref="Answer"/>.
/// Whether a question is open or old (its deliverable has ended) is the deliverable's state, not this rule.
/// </summary>
public static class DecisionAnswers
{
    /// <summary>The person's first message in <paramref name="thread"/> that answers <paramref name="question"/>, or null.</summary>
    public static Message? Answer(Message question, IReadOnlyList<Message> thread)
    {
        Dictionary<long, Message>? bySeq = null;
        foreach (var a in thread)
        {
            if (a.Source != MessageTypes.PersonSource || a.CausationSeq is not { } cause) continue;
            if (cause == question.Seq) return a;
            if (a.Seq <= question.Seq || a.CorrelationId != question.CorrelationId) continue;
            bySeq ??= thread.ToDictionary(m => m.Seq);
            if (bySeq.TryGetValue(cause, out var other) && other.Type == MessageTypes.NeedsDecision
                && string.Equals(other.Source, question.Source, StringComparison.Ordinal))
                return a;
        }
        return null;
    }

    public static bool IsAnswered(Message question, IReadOnlyList<Message> thread) => Answer(question, thread) is not null;

    /// <summary>
    /// The same rule in SQL: a condition that holds while the needs_decision row named <paramref name="question"/> (a table
    /// or alias of messages) is not answered. Every SQL reader uses it, so none keeps its own copy.
    /// </summary>
    public static string UnansweredSql(string question) =>
        $"""
        NOT EXISTS (SELECT 1 FROM messages a WHERE a.causation_seq = {question}.seq AND a.source = '{MessageTypes.PersonSource}')
                  AND NOT EXISTS (SELECT 1 FROM messages a JOIN messages o ON o.seq = a.causation_seq
                                  WHERE a.source = '{MessageTypes.PersonSource}' AND a.correlation_id = {question}.correlation_id
                                    AND a.seq > {question}.seq AND o.type = '{MessageTypes.NeedsDecision}' AND o.source = {question}.source)
        """;
}

/// <summary>A needs_decision just stored and open in Needs you: its team and the question's message.</summary>
public sealed record RaisedDecision(long TeamId, string Team, Message Question);

/// <summary>
/// An old question: unanswered, in a deliverable that has ended. <paramref name="DeliverableState"/> is how it ended
/// ("completed", "closed" or "expired"), <paramref name="EndedAt"/> when (as the Deliverables page's endedAt: its newest
/// end, or for an expiry the last activity before it).
/// </summary>
public sealed record OldDecision(Message Question, string DeliverableState, DateTimeOffset EndedAt)
{
    /// <summary>The refusal code of an answer to an old question given without reopen.</summary>
    public const string ReopenNeeded = "reopen_needed";

    /// <summary>The state word of a deliverable end message type.</summary>
    public static string StateOf(string endType) => endType switch
    {
        MessageTypes.DeliverableCompleted => "completed",
        MessageTypes.DeliverableClosed => "closed",
        _ => "expired",
    };

    /// <summary>
    /// What the person is asked before an answer reopens the deliverable (and the refusal's text without reopen). It says
    /// how long ago it ended, never a date: a calendar day depends on the reader's zone, and the row carries endedAt.
    /// </summary>
    public string ReopenQuestion(DateTimeOffset now) => ReopenText(EndedAt, now);

    public static string ReopenText(DateTimeOffset endedAt, DateTimeOffset now) =>
        $"This deliverable ended {Ago(now - endedAt)}. Reopen it and wake the Manager?";

    /// <summary>
    /// "asked 24 days ago, deliverable expired 19 days ago": elapsed time only, never "today" or a date. Whether it was
    /// asked today is the viewer's calendar day, which the shell decides from the row's at.
    /// </summary>
    public string Age(DateTimeOffset now) => $"asked {Ago(now - Question.OccurredAt)}, deliverable {DeliverableState} {Ago(now - EndedAt)}";

    /// <summary>"less than an hour ago", "1 hour ago", "5 hours ago", "1 day ago", "24 days ago".</summary>
    public static string Ago(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.FromHours(1)) return "less than an hour ago";
        if (elapsed < TimeSpan.FromDays(1))
        {
            var hours = (int)elapsed.TotalHours;
            return hours == 1 ? "1 hour ago" : $"{hours} hours ago";
        }
        var days = (int)elapsed.TotalDays;
        return days == 1 ? "1 day ago" : $"{days} days ago";
    }
}

/// <summary>One answer the person can pick: the button's label, the reply sent as the answer, and the allowlisted action (if any).</summary>
public sealed record DecisionOption(string Label, string Reply, string? Action = null);

/// <summary>
/// What a needs_decision asks, as stored in its message payload:
/// <c>{ question, summary?, options?: [{ label, reply, action? }], details? }</c>. A call with only question is stored as
/// before (<c>{ question }</c>). A call with a summary and no question stores the summary as the question too, so every
/// reader of "question" keeps working.
/// </summary>
public sealed record DecisionAsk(string Question, string? Summary = null, IReadOnlyList<DecisionOption>? Options = null, string? Details = null,
    CloseOverFail? Close = null)
{
    public const int MinOptions = 2, MaxOptions = 4, MaxLabel = 40;

    /// <summary>The line the card and the lists show: the summary when there is one, else the question.</summary>
    public string Headline => Summary ?? Question;

    /// <summary>
    /// The tool's arguments, checked: question or summary (at least one), options 2-4 (each a label of at most 40 characters
    /// and a reply; at most one with an action, and that action allowlisted), details. Refused (nothing stored) otherwise.
    /// <paramref name="options"/> may be the array itself or a string holding it as JSON (some CLIs send arrays as text).
    /// </summary>
    /// <remarks>
    /// With <paramref name="card"/>, the decision asks the person to close the deliverable over that card's
    /// tester FAIL: <paramref name="kind"/> is required (accept-fail or wont-do), and a won't-do needs a
    /// <paramref name="reason"/>. Exactly one option must then carry the action deliverable.closeOverFail (the yes); with no
    /// options the core gives two (the yes, and "fix it first"). The action is refused on a decision without a card.
    /// </remarks>
    public static DecisionAsk Parse(string? question, string? summary, JsonNode? options, string? details,
        long? card = null, string? kind = null, string? reason = null)
    {
        question = Trimmed(question);
        summary = Trimmed(summary);
        details = Trimmed(details);
        reason = Trimmed(reason);
        if (question is null && summary is null) throw new BusRefusal("bad_decision", "give the decision's summary (one plain sentence), or a question");
        var list = ParseOptions(options);
        CloseOverFail? close = null;
        if (card is { } id)
        {
            if (Trimmed(kind) is null) throw new BusRefusal("bad_decision", "with card, give kind: accept-fail (accept the tester's FAIL and close) or wont-do (the card will not be done)");
            close = new CloseOverFail(id, CloseOverFail.ParseKind(kind), reason);
            if (close.Kind == CloseOverFail.WontDo && reason is null) throw new BusRefusal("bad_decision", $"a won't-do needs a reason: say why card {id} will not be done");
            list ??= DefaultCloseOptions(close);
            if (list.Count(o => o.Action == DecisionActions.CloseOverFail) != 1)
                throw new BusRefusal("bad_decision", $"with card, exactly one option (the yes) must carry action {DecisionActions.CloseOverFail}");
        }
        else if (kind is not null && Trimmed(kind) is not null) throw new BusRefusal("bad_decision", "kind goes with card: name the card the tester failed");
        else if (list?.Any(o => o.Action == DecisionActions.CloseOverFail) == true)
            throw new BusRefusal("bad_decision", $"action {DecisionActions.CloseOverFail} needs card and kind: name the card the tester failed");
        return new DecisionAsk(question ?? summary!, summary, list, details, close);
    }

    /// <summary>What an agent reads when it offers Allow localhost on a computer that is not a Mac.</summary>
    public const string MacOnlyActionRefusal =
        $"action {DecisionActions.AllowLocalhostMac} applies only to runs on a Mac, and this team does not run on one: ask again without that option";

    /// <summary>Refuses (nothing stored) an ask with an option whose action does not apply to runs on <paramref name="os"/>.</summary>
    public void RefuseActionsNotFor(TargetOs os)
    {
        if (os != TargetOs.MacOS && Options?.Any(o => o.Action == DecisionActions.AllowLocalhostMac) == true)
            throw new BusRefusal("bad_decision", MacOnlyActionRefusal);
    }

    private static IReadOnlyList<DecisionOption> DefaultCloseOptions(CloseOverFail c) => c.Kind == CloseOverFail.WontDo
        ? [new("Yes, won't do it", $"Yes: card {c.Card} is won't-do. Close the deliverable.", DecisionActions.CloseOverFail),
           new("No, do the card", $"No: card {c.Card} is to be done. Fix it and have the tester verify it again.")]
        : [new("Accept and close", $"Yes: accept the FAIL on card {c.Card} and close the deliverable.", DecisionActions.CloseOverFail),
           new("No, fix it first", $"No: fix card {c.Card} and have the tester verify it again.")];

    private static IReadOnlyList<DecisionOption>? ParseOptions(JsonNode? node)
    {
        if (node is null) return null;
        if (node is JsonValue text && text.TryGetValue<string>(out var s))
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            try { node = JsonNode.Parse(s); }
            catch (JsonException) { throw new BusRefusal("bad_decision", "options must be an array of { label, reply, action? }"); }
        }
        if (node is not JsonArray array) throw new BusRefusal("bad_decision", "options must be an array of { label, reply, action? }");
        if (array.Count is < MinOptions or > MaxOptions)
            throw new BusRefusal("bad_decision", $"give {MinOptions} to {MaxOptions} options (you gave {array.Count})");
        var list = new List<DecisionOption>();
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject o) throw new BusRefusal("bad_decision", $"option {i + 1} must be {{ label, reply, action? }}");
            foreach (var key in o.Select(kv => kv.Key))
                if (key is not ("label" or "reply" or "action")) throw new BusRefusal("bad_decision", $"option {i + 1} has an unknown field '{key}' (label, reply, action)");
            var label = Trimmed(Str(o, "label", i)) ?? throw new BusRefusal("bad_decision", $"option {i + 1} needs a label");
            if (label.Length > MaxLabel) throw new BusRefusal("bad_decision", $"option {i + 1}'s label is {label.Length} characters; at most {MaxLabel}");
            var reply = Trimmed(Str(o, "reply", i)) ?? throw new BusRefusal("bad_decision", $"option {i + 1} needs a reply (the answer it sends)");
            var action = Trimmed(Str(o, "action", i));
            if (action is not null && !DecisionActions.IsKnown(action))
                throw new BusRefusal("bad_decision", $"option {i + 1}'s action '{action}' is not one the app knows ({string.Join(", ", DecisionActions.All)})");
            list.Add(new DecisionOption(label, reply, action));
        }
        if (list.Count(o => o.Action is not null) > 1) throw new BusRefusal("bad_decision", "at most one option may carry an action");
        if (list.Select(o => o.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != list.Count)
            throw new BusRefusal("bad_decision", "each option needs its own label");
        return list;
    }

    private static string? Str(JsonObject o, string key, int i) => o[key] switch
    {
        null => null,
        JsonValue v when v.TryGetValue<string>(out var s) => s,
        _ => throw new BusRefusal("bad_decision", $"option {i + 1}'s {key} must be text"),
    };

    private static string? Trimmed(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>The payload stored: only the fields given (a question-only ask is <c>{"question": ...}</c>).</summary>
    public JsonObject ToPayload()
    {
        var o = new JsonObject { ["question"] = Question };
        if (Summary is not null) o["summary"] = Summary;
        if (Options is not null)
            o["options"] = new JsonArray(Options.Select(x =>
            {
                var item = new JsonObject { ["label"] = x.Label, ["reply"] = x.Reply };
                if (x.Action is not null) item["action"] = x.Action;
                return (JsonNode?)item;
            }).ToArray());
        if (Details is not null) o["details"] = Details;
        if (Close is not null) o["closeOverFail"] = Close.ToJson();
        return o;
    }

    /// <summary>A stored needs_decision read back; a payload that is not an object gives its text as the question. Never throws.</summary>
    public static DecisionAsk Read(string payload)
    {
        JsonObject? o = null;
        try { o = JsonNode.Parse(payload) as JsonObject; } catch (JsonException) { }
        if (o is null) return new DecisionAsk(payload);
        static string? S(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
        List<DecisionOption>? options = null;
        if (o["options"] is JsonArray a)
        {
            options = [];
            foreach (var n in a)
                if (n is JsonObject x && S(x, "label") is { } label && S(x, "reply") is { } reply) options.Add(new DecisionOption(label, reply, S(x, "action")));
        }
        return new DecisionAsk(S(o, "question") ?? S(o, "summary") ?? payload, S(o, "summary"), options, S(o, "details"), CloseOverFail.Read(o["closeOverFail"]));
    }
}
