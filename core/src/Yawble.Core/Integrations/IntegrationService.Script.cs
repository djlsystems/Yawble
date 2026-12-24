using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Connections;
using Yawble.Core.Ipc;
using Yawble.Core.Storage;

namespace Yawble.Core.Integrations;

/// <summary>
/// Who makes a script's integration call: the team (by name), the script's member (its name, or "team/name"), the script run's id (written to
/// the call log) and whether the run is a Test run (then only a call that reads is sent).
/// </summary>
public sealed record ScriptCaller(string Team, string Member, long RunId, bool DryRun)
{
    /// <summary>The script's name, for the reason the person reads on a request for their approval.</summary>
    public string? Script { get; init; }

    /// <summary>Marks the time the call waits for the person (until what it returns is disposed): it does not count toward the script's timeout.</summary>
    public Func<IDisposable>? Waiting { get; init; }

    /// <summary>Told what the call waits for, for the run's log ("sms's CreateMessage waits for the person's approval in Needs you (request 7)").</summary>
    public Action<string>? Said { get; init; }

    /// <summary>
    /// The folders a mailbox send may attach files from: the team's documents and the folders granted to the script's member or its
    /// team, as real paths. Null or empty: a send attaches nothing.
    /// </summary>
    public IReadOnlyList<string>? AttachRoots { get; init; }
}

/// <summary>
/// What a script's API call returned: the HTTP status, the response's media type (without parameters, "" when none) and its body, scrubbed of
/// secrets and cut at 64 KB. A non-2xx is returned the same way.
/// <see cref="Sent"/> is false for a Test run's call that was not sent: Status is then 0 and Body says "would METHOD /path".
/// Status 0 with <see cref="Sent"/> true: nothing answered (a timeout, no connection); Body says why.
/// </summary>
public sealed record ScriptApiResult(int Status, string ContentType, string Body)
{
    public bool Sent { get; init; } = true;

    /// <summary>With <see cref="Sent"/> false: the team's rule asks first, so a live run's call waits for the person's approval before it is sent.</summary>
    public bool Asks { get; init; }

    /// <summary>the request that was sent (method, route template, host) and how long the app waited for an answer; null when unknown.</summary>
    public string? Method { get; init; }
    public string? Route { get; init; }
    public string? Host { get; init; }
    public double? TimeoutSeconds { get; init; }
}

/// <summary>
/// A script's integration call that was not made, with the reason as the call's error: the API is unknown or not turned on for the team, the
/// action is not allowed ("deny"), the person declined it ("ask": "declined: ..."), or the parameters or the sign-in do not fit. Nothing was sent.
/// </summary>
public sealed class ScriptApiRefusedException(string message) : Exception(message);

/// <summary>
/// An API operation a team could be allowed to call: the API's name, the action id, its HTTP method, route and summary, the
/// team, and the team's decision on it now ("allow", "ask" or "deny").
/// </summary>
public sealed record ApiActionToAllow(string Api, string Action, string Method, string Route, string Summary, long TeamId, string Team, string Decision);

/// <summary>
/// A script's calls of an API integration: the same rules as an agent's (the API turned on for the team, the action decided by
/// <see cref="ApiDecide"/>), the same sign-in (<see cref="ResolveSignInAsync"/>, <see cref="SendApiAsync"/>) and the same integration_calls
/// log, with the script's member as the caller (via "script", the script run's id in the args).
///
/// An action whose rule is "ask" raises the approval an agent's call raises: a request in integration_asks, as the script's member, that the
/// person answers in Needs you (once, always, keep asking; decline, never). Where an agent is answered "asked" and woken later, the
/// script's call waits (<see cref="ScriptCaller.Waiting"/>): approved, the request is sent and the call returns its result; declined, the call
/// fails with the person's note. A script's member is never told about a request (a tell would start the script).
/// - The script run ends while its request waits: the request is withdrawn (recorded as cancelled), so it cannot be approved for a run that
///   is gone. At the app's start every request a script run left waiting is withdrawn too (<see cref="WithdrawScriptAsks"/>): a run that
///   starts again from the top asks again.
/// - A Test run's changing call is not sent and not asked for; the result says a live run would ask (<see cref="ScriptApiResult.Asks"/>).
/// </summary>
public sealed partial class IntegrationService
{
    /// <summary>The person's answer to a script's request.</summary>
    private sealed record ScriptAskAnswer(bool Approved, string? Note, Provenance.Actor Who);

    /// <summary>The script calls that wait for the person, by their request's id. Under <see cref="_scriptAskGate"/> with the request's insert.</summary>
    private readonly Dictionary<long, TaskCompletionSource<ScriptAskAnswer>> _scriptAsks = [];
    private readonly Lock _scriptAskGate = new();

    /// <summary>Why a request a script run left waiting is withdrawn.</summary>
    public const string ScriptRunEnded = "the script run that asked ended", ScriptRunGone = "the app restarted, and the script run that asked is gone";

    /// <summary>The waiting script call a request belongs to; null: none waits for it here.</summary>
    private TaskCompletionSource<ScriptAskAnswer>? ScriptWaiter(long askId)
    {
        lock (_scriptAskGate) return _scriptAsks.GetValueOrDefault(askId);
    }

    /// <summary>Whether a request was made by a script's member ("Team/Member" names a member of kind script).</summary>
    private bool IsScriptAsk(AskRow ask)
    {
        var slash = ask.Member.IndexOf('/');
        return slash > 0 && Scalar("SELECT count(*) FROM members WHERE team_id = $t AND name = $n COLLATE NOCASE AND kind = 'script';",
            ("$t", ask.TeamId), ("$n", ask.Member[(slash + 1)..])) > 0;
    }

    /// <summary>
    /// Withdraws a script's waiting request: recorded as cancelled in the call log and removed, so it can no longer be answered. False when
    /// it no longer waited (the person answered first).
    /// </summary>
    private bool WithdrawScriptAsk(AskRow ask, string why)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        if (Exec(c, tx, "DELETE FROM integration_asks WHERE id = $id AND state = 'pending';", ("$id", ask.Id)) == 0) return false;
        var slash = ask.Member.IndexOf('/');
        Insert(ask.Integration, slash > 0 ? ask.Member[..slash] : null, ask.Member, null, ask.Args, "cancelled", why, null, new Provenance.Actor(ScriptVia, null), c, tx);
        tx.Commit();
        AsksChanged?.Invoke();
        return true;
    }

    /// <summary>
    /// At the app's start: every request a script run left waiting for the person is withdrawn (a host task's request is its own service's
    /// to withdraw). The runs that asked are gone; one that starts again from the top asks again. Returns how many were withdrawn.
    /// </summary>
    public int WithdrawScriptAsks(string why = ScriptRunGone)
    {
        var withdrawn = 0;
        foreach (var ask in Asks(null, pendingOnly: true))
        {
            if (ask.Integration.StartsWith("task:", StringComparison.Ordinal) || ScriptWaiter(ask.Id) is not null || !IsScriptAsk(ask)) continue;
            if (WithdrawScriptAsk(ask, why)) withdrawn++;
        }
        return withdrawn;
    }

    /// <summary>
    /// Raises the approval for a script's call of an "ask" action and waits for the person's answer. Returns who approved; throws
    /// <see cref="ScriptApiRefusedException"/> when the person declined. When <paramref name="ct"/> ends first (the run ended) the request is withdrawn.
    /// </summary>
    private Task<Provenance.Actor> AskForScriptAsync(ScriptCaller caller, ApiRecord api, ApiOp op, long teamId, string member, JsonObject args, CancellationToken ct) =>
        AskForScriptAsync(caller, "api:" + api.Name, op.Id, $"{api.Name}'s {op.Id}", teamId, member, [op.Id, SecretScrubber.Scrub(args.ToJsonString())], ct);

    /// <summary>
    /// The request for the person's approval of a script's call of <paramref name="action"/> on <paramref name="integration"/> ("api:name",
    /// "email:name"), shown as <paramref name="label"/>, with <paramref name="askArgs"/> as the request's args; waits for the answer (see above).
    /// </summary>
    private async Task<Provenance.Actor> AskForScriptAsync(ScriptCaller caller, string integration, string action, string label, long teamId, string member,
        string[] askArgs, CancellationToken ct)
    {
        var run = caller.RunId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var reason = caller.Script is { Length: > 0 } script ? $"The script {Clip(script, 100)} calls it (script run {run})." : $"A script calls it (script run {run}).";
        var waiter = new TaskCompletionSource<ScriptAskAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        long id;
        // The request and its waiting call appear together: an answer always finds the call it is for.
        lock (_scriptAskGate)
        {
            id = Scalar(
                """
                INSERT INTO integration_asks (at, integration, team_id, member, args, reason, deliverable, causation_seq, action)
                VALUES ($at, $i, $t, $m, $a, $r, 0, 0, $action) RETURNING id;
                """,
                ("$at", Now()), ("$i", integration), ("$t", teamId), ("$m", member), ("$a", JsonSerializer.Serialize(askArgs)), ("$r", reason), ("$action", action));
            _scriptAsks[id] = waiter;
        }
        AsksChanged?.Invoke(); // the request waits from here: the call's "asked" line is written before it
        var ask = new AskRow(id, "", integration, teamId, member, askArgs, reason, 0, 0, "pending", null, null, null, action);
        try
        {
            caller.Said?.Invoke($"{label} waits for the person's approval in Needs you (request {id})");
            ScriptAskAnswer answer;
            using (caller.Waiting?.Invoke())
            {
                try { answer = await waiter.Task.WaitAsync(ct); }
                catch (OperationCanceledException)
                {
                    // The run is over. Approved in the same instant: nothing is sent for a run that is gone, and the log says so.
                    if (!WithdrawScriptAsk(ask, ScriptRunEnded) && waiter.Task is { IsCompletedSuccessfully: true, Result.Approved: true })
                        Insert(integration, caller.Team, member, null, askArgs, "cancelled", "approved, but " + ScriptRunEnded + "; nothing was sent", null, new Provenance.Actor(ScriptVia, null));
                    throw;
                }
            }
            if (answer.Approved) return answer.Who;
            throw new ScriptApiRefusedException($"declined: the person declined {label} (request {id})" +
                (string.IsNullOrWhiteSpace(answer.Note) ? "" : ": " + answer.Note.Trim()) + "; nothing was sent");
        }
        finally
        {
            lock (_scriptAskGate) _scriptAsks.Remove(id);
        }
    }

    /// <summary>The call log's "via" of a script's call.</summary>
    public const string ScriptVia = "script";

    private const string FormMediaType = "application/x-www-form-urlencoded";

    /// <summary>
    /// Calls <paramref name="action"/> of the API <paramref name="integration"/> ("name" or "api:name") for a script, with
    /// <paramref name="args"/> by name: path, query and header parameters, a form body's fields (or the body as "body"). Path parameters the
    /// API's Connection fills are left out. Throws <see cref="ScriptApiRefusedException"/> when the call is not made.
    /// </summary>
    public async Task<ScriptApiResult> CallForScriptAsync(ScriptCaller caller, string integration, string action, JsonObject args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var (teamId, teamName) = ScriptTeam(caller.Team);
        var api = ScriptApi(teamId, teamName, integration);
        var ops = ApiOps(api.Id);
        var id = action?.Trim() ?? "";
        var op = ops.FirstOrDefault(o => o.Id == id && !o.Gone)
            ?? throw new ScriptApiRefusedException($"refused: {api.Name} has no action '{Clip(SecretScrubber.Scrub(id), 100)}'");
        var team = ApiRulesOf(api.Id, teamId);
        var global = ApiRulesOf(api.Id, null);
        var (decision, rule) = ApiDecide(op, team, global);
        var ruleText = rule is null ? null : $"{rule.Layer}: {rule.Pattern}";
        var member = caller.Member.Contains('/', StringComparison.Ordinal) ? caller.Member : $"{teamName}/{caller.Member}";
        string[] callArgs = [op.Id, SecretScrubber.Scrub((args ?? []).ToJsonString()), $"script run {caller.RunId.ToString(System.Globalization.CultureInfo.InvariantCulture)}"];
        var who = new Provenance.Actor(ScriptVia, null);
        void Record(string d, string? r, CliOutput? output) => Insert("api:" + api.Name, teamName, member, null, callArgs, d, r, output, who);

        if (decision == Decisions.Deny)
        {
            Record(Decisions.Deny, ruleText, null);
            throw new ScriptApiRefusedException($"refused: {api.Name}'s {op.Id} is not allowed for {teamName}{(rule?.Layer == "floor" ? " (it reveals or changes a sign-in)" : "")}");
        }
        ApiRequest request;
        try { request = PlanApiRequest(api, op, args ?? [], PathFillsOf(api)); }
        catch (ArgumentException e) { throw new ScriptApiRefusedException("refused: " + ApiScrub(e.Message, null)); }
        // a Test run sends only what reads: anything else is described, not sent (and not logged or asked for: nothing happened)
        if (caller.DryRun && request.Method != HttpMethod.Get)
            return new ScriptApiResult(0, "text/plain", $"would {request.Method.Method} {request.Url.PathAndQuery}") { Sent = false, Asks = decision == Decisions.Ask };

        Provenance.Actor? approvedBy = null;
        if (decision == Decisions.Ask)
        {
            Record("asked", ruleText, null);
            approvedBy = await AskForScriptAsync(caller, api, op, teamId, member, args ?? [], ct);
            // Approved. What is sent is checked again as it stands now: the API or the action may have changed while the request waited.
            api = ApiRows(api.Name).FirstOrDefault() ?? throw new ScriptApiRefusedException($"refused: {api.Name} is no longer there");
            op = ApiOps(api.Id).FirstOrDefault(o => o.Id == id && !o.Gone) ?? throw new ScriptApiRefusedException($"refused: {api.Name} has no action '{id}' any more");
            if (op.Class == CommandClass.Credential)
                throw new ScriptApiRefusedException($"refused: {api.Name}'s {op.Id} reveals or changes a sign-in and is never allowed");
            try { request = PlanApiRequest(api, op, args ?? [], PathFillsOf(api)); }
            catch (ArgumentException e) { throw new ScriptApiRefusedException("refused: " + ApiScrub(e.Message, null)); }
        }

        var (sign, view, refusal, refusedFor) = await ResolveSignInAsync(api, op, ct);
        if (refusal is not null)
        {
            Record(Decisions.Deny, refusedFor, null);
            throw new ScriptApiRefusedException(refusal);
        }
        var result = await SendApiAsync(api, request, sign, view, teamId, ct);
        if (approvedBy is null) Record(Decisions.Allow, ruleText, result.Output);
        else Insert("api:" + api.Name, teamName, member, null, callArgs, "approved", null, result.Output, approvedBy);
        var answer = result.Status is { } status
            ? new ScriptApiResult(status, result.Media ?? "", result.Body ?? "")
            : new ScriptApiResult(0, "", result.Text);
        return answer with { Method = request.Method.Method, Route = op.Route, Host = request.Url.Host, TimeoutSeconds = ApiTimeout.TotalSeconds };
    }

    /// <summary>
    /// integration_action_allow: the operation <paramref name="action"/> of the API <paramref name="integration"/> ("name" or "api:name")
    /// that <paramref name="team"/> would be allowed, with the team's decision on it now ("allow", "ask" or "deny"). Reads only. Throws
    /// <see cref="ScriptApiRefusedException"/> when the team or the API is unknown, the API is not turned on for the team, the action is unknown
    /// or gone, or it is a sign-in (floor) action that is never allowed. A name the team's scripts use for an API a move renamed is that API,
    /// answered with its present name; when it was removed the call is refused, and no other API of that name is taken.
    /// </summary>
    public ApiActionToAllow ActionToAllow(string team, string integration, string action)
    {
        var (teamId, teamName) = ScriptTeam(team);
        // As an API's name only: without the kind, a mailbox's alias would come first.
        var named = ScriptNameFor(teamId, "api:" + ApiNameOf(integration));
        if (named.Removed) throw new ScriptApiRefusedException("refused: " + named.RemovedText);
        var api = ScriptApi(teamId, teamName, named.Name);
        var id = action?.Trim() ?? "";
        var op = ApiOps(api.Id).FirstOrDefault(o => o.Id == id);
        if (op is null) throw new ScriptApiRefusedException($"refused: {api.Name} has no action '{Clip(SecretScrubber.Scrub(id), 100)}'");
        if (op.Gone) throw new ScriptApiRefusedException($"refused: {api.Name}'s {op.Id} is gone: its spec no longer lists it");
        if (op.Class == CommandClass.Credential)
            throw new ScriptApiRefusedException($"refused: {api.Name}'s {op.Id} reveals or changes a sign-in: it is never allowed (the sign-in floor)");
        var decision = ApiDecide(op, ApiRulesOf(api.Id, teamId), ApiRulesOf(api.Id, null)).Decision;
        return new ApiActionToAllow(api.Name, op.Id, op.Method, op.Route, op.Summary, teamId, teamName, decision);
    }

    /// <summary>The team by its name (any case): its id and name as stored.</summary>
    private (long Id, string Name) ScriptTeam(string team)
    {
        using var c = Open();
        using var cmd = c.Command("SELECT id, name FROM teams;");
        using var r = cmd.ExecuteReader();
        var names = new List<(long Id, string Name)>();
        while (r.Read()) names.Add((r.GetInt64(0), r.GetString(1)));
        if (Bus.TeamNames.Normalize(team).Length > 0 && names.FirstOrDefault(t => Bus.TeamNames.Same(t.Name, team)) is { Id: > 0 } hit) return hit;
        throw new ScriptApiRefusedException($"refused: no team named '{Clip(team ?? "", 60)}'. Teams: {string.Join(", ", names.Select(t => t.Name))}");
    }

    /// <summary>An API's name without its kind ("api:name" is "name").</summary>
    private static string ApiNameOf(string? integration)
    {
        var name = (integration ?? "").Trim();
        return name.StartsWith("api:", StringComparison.OrdinalIgnoreCase) ? name[4..].Trim() : name;
    }

    /// <summary>The web API by its name ("name" or "api:name"), turned on for the team.</summary>
    private ApiRecord ScriptApi(long teamId, string teamName, string integration)
    {
        var name = ApiNameOf(integration);
        var api = name.Length == 0 ? null : ApiRows(name).FirstOrDefault();
        if (api is null) throw new ScriptApiRefusedException($"refused: no API named '{Clip(SecretScrubber.Scrub(name), 60)}'");
        if (api.Kind != "http") throw new ScriptApiRefusedException($"refused: {api.Name} is a website, not a web API");
        if (!ApisOfferedTo(teamId).Any(a => a.Id == api.Id)) throw new ScriptApiRefusedException($"refused: {api.Name} is not turned on for {teamName}");
        return api;
    }
}
