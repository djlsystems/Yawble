using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;

namespace Yawble.Core.Ui.Routes;

/// <summary>
/// What the person and a team say to each other: an instruction to the team's Manager, the questions waiting for the
/// person, and the person's answers (an answer may pick one of the question's options and apply its action).
/// </summary>
/// <param name="ownDispatch">The screens' own dispatch, through which an option's action is applied when <see cref="Dispatch"/> is unset.</param>
internal sealed class ConversationRoutes(BusEngine engine, Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ownDispatch) : BusRoutes(engine)
{
    /// <summary>
    /// The app's dispatcher as the current caller (RpcDispatcher.DispatchAsAsync), through which a decision option's
    /// action is applied, so it is the same call Team settings makes and is audited as that call. Unset: the screens' own
    /// dispatch, unaudited (cores without an audit log).
    /// </summary>
    public Func<string, JsonObject?, CancellationToken, Task<JsonNode?>>? Dispatch { get; set; }

    /// <summary>Whether this computer is a Mac: "Allow localhost (macOS)" applies only there. Tests set it.</summary>
    public Func<bool> IsMacOS { get; set; } = OperatingSystem.IsMacOS;

    private Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct) => ownDispatch(method, p, ct);

    /// <summary>This area's routes, each with whether it reads or changes.</summary>
    internal void Register(RouteTable routes)
    {
        routes.Change("bus.tellManager", async (p, ct) => await TellManagerAsync(p.Long("teamId"), p.OptStr("text") ?? "", ct, Attachments.Read(p.Object), p.OptLong("deliverableId")));
        routes.Read("bus.decisions", async (p, ct) => await DecisionsAsync(p.Long("teamId"), ct));
        // optionIndex (0-based, optional) picks one of the decision's options: its reply is the answer (text, when
        // also given, follows it), and its action, if any, is applied first as Team settings would (teams.localhost).
        // reopen (optional, default false): an old question (its deliverable has ended) is answered only with reopen true,
        // after the person said yes to reopening it; without it the answer is refused with reopen_needed and that question.
        routes.Change("bus.answer", async (p, ct) => await AnswerAsync(p.Long("teamId"), p.Long("seq"), OptionIndex(p) is not null ? p.OptStr("text") ?? "" : p.Str("text"),
            ct, Attachments.Read(p.Object), OptionIndex(p), Reopen(p)));
        routes.Read("bus.oldDecisions", async (p, ct) => await OldDecisionsAsync(p.Long("teamId"), ct));
        routes.Change("bus.closeObsolete", async (p, ct) => await CloseObsoleteAsync(p.Long("teamId"), p.Long("seq"), ct));
    }

    /// <summary>bus.answer's reopen: absent (false) or a flag.</summary>
    private static bool Reopen(RpcArgs p) => p["reopen"] switch
    {
        null => false,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        _ => throw new RpcException("bad_params", "reopen must be true or false"),
    };

    /// <summary>
    /// A team's old questions: unanswered, in deliverables that have ended (completed, closed, expired). Each row is shaped
    /// as bus.decisions' (no expiry warning) plus deliverableState, endedAt and age ("asked 24 days ago, deliverable
    /// expired 2026-11-20").
    /// </summary>
    private async Task<JsonNode?> OldDecisionsAsync(long teamId, CancellationToken ct)
    {
        var team = (await bus.TeamsForScreenAsync(ct)).SingleOrDefault(t => t.Id == teamId) ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
        var now = bus.UtcNow;
        var list = new JsonArray();
        foreach (var old in await bus.OldDecisionsForScreenAsync(team.Name, ct))
        {
            var m = old.Question;
            var ask = DecisionAsk.Read(m.Payload);
            var row = new JsonObject
            {
                ["teamId"] = teamId,
                ["seq"] = m.Seq,
                ["from"] = m.Source[(m.Source.IndexOf('/') + 1)..],
                ["question"] = ask.Question,
                ["summary"] = ask.Summary,
                ["details"] = ask.Details,
                ["deliverable"] = m.CorrelationId,
                ["at"] = m.OccurredAt.ToString("O"),
                ["deliverableState"] = old.DeliverableState,
                ["endedAt"] = old.EndedAt.ToString("O"),
                ["age"] = old.Age(now),
            };
            if (ask.Options is { } options) row["options"] = OptionsJson(options);
            list.Add(row);
        }
        return list;
    }

    /// <summary>Closes a question as obsolete (BusEngine.CloseDecisionObsoleteAsync): { seq } of the row recorded. Wakes nobody.</summary>
    private async Task<JsonNode?> CloseObsoleteAsync(long teamId, long seq, CancellationToken ct)
    {
        var team = (await bus.TeamsAsync(ct)).SingleOrDefault(t => t.Id == teamId) ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
        var row = await bus.CloseDecisionObsoleteAsync(team.Name, seq, ct);
        return new JsonObject { ["teamId"] = teamId, ["seq"] = row.Seq };
    }

    private async Task<JsonNode?> DecisionsAsync(long teamId, CancellationToken ct)
    {
        // A screen's read (a team's page polls it): nothing of it runs under the bus gate. An answer is checked under it.
        var team = (await bus.TeamsForScreenAsync(ct)).SingleOrDefault(t => t.Id == teamId) ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
        // The question a deliverable about to expire waits on carries the warning (its Needs-you line) and when it expires.
        var warnings = await bus.ExpiryWarningsForScreenAsync(team.Name, ct);
        var list = new JsonArray();
        foreach (var m in await bus.OpenDecisionsForScreenAsync(team.Name, ct))
        {
            var ask = DecisionAsk.Read(m.Payload);
            var row = new JsonObject
            {
                ["teamId"] = teamId,
                ["seq"] = m.Seq,
                ["from"] = m.Source[(m.Source.IndexOf('/') + 1)..],
                ["question"] = ask.Question,
                // The decision in one plain sentence, the answers as buttons, the findings (Markdown). Null / absent
                // for a question-only ask.
                ["summary"] = ask.Summary,
                ["details"] = ask.Details,
                ["deliverable"] = m.CorrelationId,
                ["at"] = m.OccurredAt.ToString("O"),
                ["expiresAt"] = warnings.TryGetValue(m.CorrelationId, out var warning) && warning.Question == m.Seq ? warning.ExpiresAt.ToString("O") : null,
                ["expiryWarning"] = warning is not null && warning.Question == m.Seq ? warning.Text : null,
            };
            if (ask.Options is { } options) row["options"] = OptionsJson(options);
            list.Add(row);
        }
        return list;
    }

    /// <summary>
    /// bus.decisions' options: [{ label, reply, action?, actionAvailable?, actionUnavailableReason? }]. An option with an
    /// action says whether this caller may apply it and, when not, why in plain words (the shell disables its button).
    /// </summary>
    private JsonArray OptionsJson(IReadOnlyList<DecisionOption> options) => new(options.Select(o =>
    {
        var node = new JsonObject { ["label"] = o.Label, ["reply"] = o.Reply };
        if (o.Action is { } action)
        {
            var reason = ActionUnavailable(action);
            node["action"] = action;
            node["actionAvailable"] = reason is null;
            node["actionUnavailableReason"] = reason;
        }
        return (JsonNode?)node;
    }).ToArray());

    /// <summary>What a Visitor reads on an option whose action they cannot apply.</summary>
    public const string VisitorActionReason = "Only a Workgroup Member, a Workgroup Owner or an Org Admin can change this; you are a Workgroup Visitor";

    /// <summary>What a caller that is not the person (the Concierge, a companion, an agent, a trigger) reads.</summary>
    public const string NotThePersonActionReason = "Only the person can pick this, in the app";

    public const string MacOnlyActionReason = "Only on macOS: Allow localhost applies to runs on a Mac";

    /// <summary>
    /// Null when the current caller may apply a decision action here; otherwise why not. The rights are those of the call the
    /// action makes (teams.localhost with on: a full-access change, RemoteAccess refuses it for a Visitor), and only the person
    /// answers: the window (Via App) or a full cloud viewer. "Allow localhost (macOS)" applies only on a Mac.
    /// </summary>
    internal string? ActionUnavailable(string action)
    {
        var actor = Provenance.Actor.Current;
        if (actor is { Via: Provenance.Actor.Cloud, ReadOnly: true }) return VisitorActionReason;
        if (actor is not { Via: Provenance.Actor.App or Provenance.Actor.Cloud }) return NotThePersonActionReason;
        return action switch
        {
            DecisionActions.AllowLocalhostMac => IsMacOS() ? null : MacOnlyActionReason,
            DecisionActions.CloseOverFail => null, // The person's yes; the bus records it on the answer
            _ => "The app does not know this action",
        };
    }

    /// <summary>bus.answer's optionIndex: absent, or a whole number (anything else is refused).</summary>
    private static int? OptionIndex(RpcArgs p) => p["optionIndex"] switch
    {
        null => null,
        JsonValue v when RpcArgs.WholeNumber(v, out var l) && l is >= 0 and <= int.MaxValue => (int)l,
        _ => throw new RpcException("bad_params", "optionIndex must be the option's number, from 0"),
    };

    /// <summary>
    /// The person's answer joins the asker's deliverable: an instruction to the asker, caused by the question. With
    /// <paramref name="optionIndex"/>, the answer is that option's reply (then <paramref name="text"/>, when given and
    /// different); an option with an action applies it through the app's dispatcher, the same call as Team settings
    /// (teams.localhost on, audited as that call), only after every check that can refuse the answer has passed and the
    /// decision is claimed (BusEngine.PersonAnswerAsync), so a refused or second answer changes nothing. A caller who may
    /// not apply it is refused and nothing is sent; an action that fails sends nothing either.
    /// </summary>
    private async Task<JsonNode?> AnswerAsync(long teamId, long seq, string text, CancellationToken ct, IReadOnlyList<(string Name, byte[] Bytes)>? images = null,
        int? optionIndex = null, bool reopen = false)
    {
        var team = (await bus.TeamsAsync(ct)).SingleOrDefault(t => t.Id == teamId) ?? throw new RpcException("no_such_team", $"there is no team {teamId}");
        var question = (await bus.OpenDecisionsAsync(team.Name, ct)).SingleOrDefault(m => m.Seq == seq);
        if (question is null)
        {
            // An old question: refused before anything is saved or applied unless the person said yes to reopening it.
            var old = (await bus.OldDecisionsAsync(team.Name, ct)).SingleOrDefault(o => o.Question.Seq == seq)
                ?? throw new RpcException("no_such_decision", BusEngine.AnsweredAlready);
            if (!reopen) throw new RpcException(OldDecision.ReopenNeeded, old.ReopenQuestion(bus.UtcNow));
            question = old.Question;
        }
        var asker = question.Source[(question.Source.IndexOf('/') + 1)..];
        string? action = null;
        if (optionIndex is { } index)
        {
            var options = DecisionAsk.Read(question.Payload).Options;
            if (options is null || index >= options.Count)
                throw new RpcException("bad_params", options is null ? "this question has no options" : $"optionIndex must be 0 to {options.Count - 1}");
            var option = options[index];
            // The text is what the person typed besides the option (the shell sends only that); the reply comes first, once.
            text = text.Trim().Length == 0 || text.Trim() == option.Reply ? option.Reply : option.Reply + "\n\n" + text.Trim();
            action = option.Action;
            if (action is not null && ActionUnavailable(action) is { } reason) throw new RpcException("forbidden", reason);
        }
        var repos = images is { Count: > 0 } ? bus.Repos ?? throw new RpcException("unavailable", "images need the app's data folder") : null;
        // The bus checks the answer (archived team, depth, still open, not being answered by another call) and
        // claims the decision before anything changes; the images are saved and the action applied only then, and the
        // reply is published right after. A refusal anywhere before leaves the setting as it was.
        var message = await bus.PersonAnswerAsync(team.Name, asker, text, seq, async (body, c) =>
        {
            if (repos is not null) body = Attachments.WithImages(body, Attachments.Save(Path.Combine(repos.TeamRoot(team.Name), Teams.TeamDocuments.Folder), images!));
            if (action is not null) await ApplyActionAsync(action, teamId, c);
            return body;
        }, ct, action, reopen);
        var result = new JsonObject { ["teamId"] = teamId, ["seq"] = message.Seq };
        if (action is not null) result["applied"] = action;
        return result;
    }

    /// <summary>A decision action, as the setting's own call (so its rights check and audit are the setting's).</summary>
    private async Task ApplyActionAsync(string action, long teamId, CancellationToken ct)
    {
        var dispatch = Dispatch ?? ((m, p, c) => DispatchAsync(m, p, c));
        switch (action)
        {
            case DecisionActions.AllowLocalhostMac:
                await dispatch("teams.localhost", new JsonObject { ["teamId"] = teamId, ["on"] = true }, ct);
                break;
            case DecisionActions.CloseOverFail:
                break; // No setting changes; BusEngine.PersonAnswerAsync records the yes on the answer
            default:
                throw new RpcException("bad_params", $"the app does not know the action '{action}'");
        }
    }
}
