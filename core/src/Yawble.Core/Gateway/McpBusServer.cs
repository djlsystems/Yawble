using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Teams;
using static Yawble.Core.Ipc.ToolDefinition;

namespace Yawble.Core.Gateway;

/// <summary>
/// The MCP tools for ONE run, served at bus.yawble.internal/mcp by that run's gateway. The caller's
/// identity — member, run, causation — comes from the run the gateway was started for, never from arguments: a
/// tool argument named "member" in tell is the recipient, nothing else can be addressed. The bus enforces the
/// rules (members tell only the Manager, deliverable ownership, depth limit) and refusals come back as tool errors.
/// Every call is first checked against <see cref="BusLimits"/> (text sizes, the member's write rate).
/// MCP over Streamable HTTP, JSON responses only (no server-initiated stream).
/// </summary>
public sealed class McpBusServer : IBusEndpoint
{
    public static readonly string[] SupportedProtocolVersions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];

    public static readonly IReadOnlyList<string> ToolNames =
        ["tell", "progress", "handback", "blocked", "needs_decision", "deliverable_complete", "status", "hiring", "hire", "board", "backlog", "skills_get", "skills_list", "wake_me", "deliverable_show", "deliverable_digest", "lease", "repo", "request_host", "request_tool",
         "request_folder", "team_retros_write", "team_lessons_topic_write", "scripts_list", "script_run", "script_result", "script_propose", "person_needs"];

    private readonly RunContext run;

    private readonly RefusedHostTally? refusedHosts;

    /// <summary>From here on the run knows its agent is offered the bus's tools; each request marks whether it reached them.</summary>
    /// <param name="refusedHosts">The run's refusals per host, told in a tool answer once there are many; null: nothing to tell.</param>
    public McpBusServer(RunContext run, RefusedHostTally? refusedHosts = null)
    {
        this.run = run;
        this.refusedHosts = refusedHosts;
        run.BusToolsServed();
    }

    public async Task<BusReply> HandleAsync(byte[] body, CancellationToken ct)
    {
        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return new BusReply(400, ErrorResponse(null, -32700, "parse error"));
        }
        if (parsed is JsonArray batch)
        {
            var replies = new JsonArray();
            foreach (var item in batch)
            {
                if (item is JsonObject o && await DispatchAsync(o, ct) is { } reply) replies.Add(reply);
            }
            return replies.Count == 0 ? new BusReply(202, null) : new BusReply(200, replies.ToJsonString());
        }
        if (parsed is not JsonObject message) return new BusReply(400, ErrorResponse(null, -32600, "invalid request"));
        var single = await DispatchAsync(message, ct);
        return single is null ? new BusReply(202, null) : new BusReply(200, single.ToJsonString());
    }

    /// <summary>One JSON-RPC message; null for a notification (no id).</summary>
    private async Task<JsonNode?> DispatchAsync(JsonObject message, CancellationToken ct)
    {
        var id = message["id"]?.DeepClone();
        var method = message["method"]?.GetValue<string>();
        if (id is null) return null; // notifications/initialized, notifications/cancelled: nothing to answer
        if (method is "tools/list" or "tools/call") run.BusToolsReached();
        JsonNode result;
        try
        {
            result = method switch
            {
                "initialize" => Initialize(message["params"] as JsonObject),
                "ping" => new JsonObject(),
                "tools/list" => new JsonObject { ["tools"] = AllTools() },
                "tools/call" => await CallAsync(message["params"] as JsonObject, ct),
                _ => throw new RpcError(-32601, $"method not found: {method}"),
            };
        }
        catch (RpcError e)
        {
            return JsonNode.Parse(ErrorResponse(id, e.Code, e.Message));
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
    }

    private static JsonObject Initialize(JsonObject? p)
    {
        var requested = p?["protocolVersion"]?.GetValue<string>();
        var version = requested is not null && SupportedProtocolVersions.Contains(requested) ? requested : SupportedProtocolVersions[0];
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "yawble-bus", ["version"] = CoreInfo.Version },
            ["instructions"] = "The team bus. Your identity, run and deliverable are set by the platform; tools act only for you.",
        };
    }

    private async Task<JsonNode> CallAsync(JsonObject? p, CancellationToken ct)
    {
        var name = p?["name"]?.GetValue<string>() ?? throw new RpcError(-32602, "tools/call needs a name");
        var args = p["arguments"] as JsonObject ?? [];
        var a = new RpcArgs(args, ArgErrors.Tool);
        try
        {
            // An agent's call over a size or rate limit is refused here, before anything is stored.
            run.Engine.CheckAgentCall(run, name, args);
            byte[]? png = null;
            var text = name switch
            {
                "tell" => await TellText(a, ct),
                "board" => await (run.Engine.Board ?? throw new BusRefusal("unavailable", "the board is not running")).BoardToolAsync(run, args, ct),
                "backlog" => (run.Engine.Board ?? throw new BusRefusal("unavailable", "the board is not running")).BacklogTool(run, args),
                "progress" => Sent(await run.ProgressAsync(a.Text("status", trim: false), OptionalNumber(a, "card", IdentKind.Card), ct)),
                "handback" => Sent(await run.HandbackAsync(a.Text("delivered", trim: false), OptionalNumber(a, "card", IdentKind.Card), ct)),
                "blocked" => Sent(await run.BlockedAsync(a.Text("reason", trim: false), OptionalInt(a, "item"), OptionalNumber(a, "card", IdentKind.Card), RequestIdsArg(args),
                    a.OptText("sentence", trim: false), ClosesArg(args), ct)),
                "needs_decision" => Sent(await run.NeedsDecisionAsync(
                    DecisionAsk.Parse(a.OptText("question", trim: false), a.OptText("summary", trim: false), args["options"], a.OptText("details", trim: false),
                        OptionalNumber(a, "card", IdentKind.Card), a.OptText("kind", trim: false), a.OptText("reason", trim: false)), ct)),
                "deliverable_complete" => DeclaredText(await run.DeliverableCompleteAsync(a.Text("delivered", trim: false),
                    OptionalNumber(a, "deliverable", IdentKind.Deliverable), a.OptText("personSaid", trim: false), ct)),
                "status" => await StatusTextAsync(ct),
                "hiring" => HiringText(await run.HiringOfferAsync(ct)),
                "hire" => Hired(await run.HireAsync(a.OptText("name", trim: false), a.OptText("cli", trim: false), a.OptText("job", trim: false), a.OptText("role", trim: false), ct)),
                "skills_get" => run.Skill(a.Text("name", trim: false)).Body,
                "wake_me" => Woken(await run.WakeMeAsync(OptionalInt(a, "minutes") ?? throw new RpcError(-32602, "wake_me needs minutes"), a.Text("note", trim: false), ct)),
                "skills_list" => string.Join(Environment.NewLine, run.Skills().Select(x => $"{x.Name} - {x.Description}")),
                "lease" => await run.LeaseAsync(a.OptText("action", trim: false) ?? "status", a.OptText("what", trim: false), ct),
                "repo" => await RepoText(run, args["branch"], ct),
                "request_host" => RequestHost(a, args),
                "request_tool" => await (run.Engine.ToolAsks ?? throw new BusRefusal("unavailable", "tool requests are not available here: hand back blocked on the tool instead"))
                    .RequestFromAgentAsync(run.Member, a.Text("tool", trim: false), a.Text("reason", trim: false), run.Correlation, run.Causation, ct),
                "request_folder" => await (run.Engine.FolderAsks ?? throw new BusRefusal("unavailable", "folder requests are not available here: hand back blocked on the folder instead"))
                    .RequestFromAgentAsync(run.Member, a.Text("path", trim: false), a.Text("access", trim: false), a.Text("reason", trim: false), a.OptText("member", trim: false),
                        run.Correlation, run.Causation, ct),
                "team_retros_write" => await run.TeamRetrosWriteAsync(a.Text("text", trim: false), ct),
                "person_needs" => await run.Engine.PersonNeedsAsync(run, args, ct),
                "team_lessons_topic_write" => await run.TeamLessonsTopicWriteAsync(a.Text("topic", trim: false), a.OptText("about", trim: false), a.OptText("text", trim: false) ?? "", ct),
                "scripts_list" => Scripts().List(run.Member),
                "script_run" => await Scripts().RunAsync(run, a.Text("name", trim: false), ScriptInput(args["input"]), ct),
                "script_result" => Scripts().Result(run.Member, OptionalNumber(a, "run", IdentKind.ScriptRun) ?? throw new RpcError(-32602, "script_result needs run")),
                "script_propose" => Scripts().Propose(run.Member, a.Text("name", trim: false), a.Text("does", trim: false), a.Text("replaces", trim: false), a.OptText("trigger", trim: false),
                    args["files"] as JsonObject),
                "deliverable_show" => DeliverableText(await run.DeliverableShowAsync(OptionalNumber(a, "deliverable", IdentKind.Deliverable) ?? run.Correlation, ct)),
                "deliverable_digest" => await run.Engine.DeliverableDigestAsync(run, OptionalNumber(a, "deliverable", IdentKind.Deliverable), ct),
                _ when run.Engine.Integrations?.IsTool(name) == true => await CallIntegrationAsync(name, args, img => png = img, ct),
                _ => throw new RpcError(-32602, $"unknown tool: {name}"),
            };
            return ToolResult(WithLeaseNotice(name, WithRefusedHosts(text)), isError: false, png);
        }
        catch (BusRefusal refusal)
        {
            return ToolResult(WithLeaseNotice(name, WithRefusedHosts($"refused ({refusal.Code}): {refusal.Message}")), isError: true);
        }
        catch (ArgumentException e)
        {
            return ToolResult(WithRefusedHosts(e.Message), isError: true);
        }
    }

    /// <summary>A host refused many times is told in the reply to the run's next tool call (<see cref="RefusedHostTally"/>).</summary>
    private string WithRefusedHosts(string text) => refusedHosts?.TakeNotice() is { } notice ? $"{notice}\n\n{text}" : text;

    /// <summary>
    /// tell: the instruction, and for the Manager's tell with a card that names hosts (board plan/edit hosts), those not
    /// already allowed for the member are asked in one Needs you entry at the card's start; the reply says what was asked.
    /// </summary>
    private async Task<string> TellText(RpcArgs a, CancellationToken ct)
    {
        var to = a.Text("member", trim: false);
        var card = OptionalNumber(a, "card", IdentKind.Card);
        var message = await run.TellAsync(to, a.Text("instruction", trim: false), card, ct);
        var text = Sent(message);
        if (card is not { } id || run.Member.Role != MemberRole.Manager || run.Engine.NetworkAsks is not { } asks || run.Engine.Board is not { } board) return text;
        if (board.CardHosts(run.Member.Team, id) is not { } named) return text;
        try
        {
            return asks.AskForCard(run.Member.Team, to.Trim(), id, named.Title, named.Hosts, run.Correlation, message.Seq) is { } asked ? $"{text}{Environment.NewLine}{asked}" : text;
        }
        catch (ArgumentException e)
        {
            return $"{text}{Environment.NewLine}Card {id}'s hosts were not asked: {e.Message}";
        }
    }

    /// <summary>blocked's optional closes: a list of deliverable numbers ("ENG-D12", "12" or 12); null when none are given.</summary>
    private List<long>? ClosesArg(JsonObject args)
    {
        if (args["closes"] is null) return null;
        const string Shape = "closes is a list of deliverable numbers, e.g. [\"ENG-D12\", \"ENG-D15\"]";
        if (args["closes"] is not JsonArray arr) throw new BusRefusal("bad_param", Shape);
        var list = new List<long>();
        foreach (var n in arr)
        {
            if (n is not JsonValue v) throw new BusRefusal("bad_param", Shape);
            if (v.TryGetValue<long>(out var l)) list.Add(l);
            else if (v.TryGetValue<string>(out var s) && Ident.NumberOf(s, IdentKind.Deliverable, run.Engine.KeysOfTeam(run.Member.TeamId)) is { } d) list.Add(d);
            else throw new BusRefusal("bad_param", $"closes has {v.ToJsonString()}, which is not a deliverable number: {Ident.Expected(IdentKind.Deliverable)}");
        }
        return list.Count == 0 ? null : list;
    }

    /// <summary>blocked's optional requests: a list of request ids (strings such as "host:97"); null when none are given.</summary>
    private static List<string>? RequestIdsArg(JsonObject args)
    {
        if (args["requests"] is null) return null;
        if (args["requests"] is not JsonArray arr)
            throw new ArgumentException("requests is a list of request ids, e.g. [\"host:97\", \"tool:3\"]");
        var ids = arr.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim()
            : throw new ArgumentException("requests is a list of request ids, e.g. [\"host:97\", \"tool:3\"]")).ToList();
        return ids.Count == 0 ? null : ids;
    }

    /// <summary>
    /// request_host: one host (host), or several in one call (hosts, a list; host may also list several, comma separated):
    /// every host asked is one Needs you entry. host and hosts together are one list.
    /// </summary>
    private string RequestHost(RpcArgs a, JsonObject args)
    {
        var asks = run.Engine.NetworkAsks ?? throw new BusRefusal("unavailable", "network requests are not available here: hand back blocked on the host instead");
        var reason = a.Text("reason", trim: false);
        if (args["hosts"] is not { } list) return asks.RequestFromAgent(run.Member, a.Text("host", trim: false), reason, run.Correlation, run.Causation);
        List<string?> given = list switch
        {
            JsonArray arr => [.. arr.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new ArgumentException("hosts is a list of host names, e.g. [\"api.nuget.org\", \"registry.npmjs.org\"]"))],
            JsonValue v when v.TryGetValue<string>(out var s) => [s],
            _ => throw new ArgumentException("hosts is a list of host names, e.g. [\"api.nuget.org\", \"registry.npmjs.org\"]"),
        };
        if (a.OptText("host", trim: false) is { } one) given.Insert(0, one);
        return asks.RequestFromAgent(run.Member, given, reason, run.Correlation, run.Causation);
    }

    /// <summary>
    /// A run given the heavy-work lease while it waited in the queue is told in the reply to its next tool call (a run
    /// cannot be sent a bus message mid-run). The lease tool's own reply already says it.
    /// </summary>
    private string WithLeaseNotice(string tool, string text)
    {
        if (tool == "lease") return text;
        return run.Engine.TakeLeaseNotice(run.RunId) is { } notice ? $"[heavy-work lease] {notice}\n\n{text}" : text;
    }

    private static readonly JsonSerializerOptions RpcJson = new(JsonSerializerDefaults.Web);

    private string Sent(Message m)
    {
        var keys = run.Engine.KeysOfTeam(run.Member.TeamId);
        return $"ok: message {Ident.Show(keys, IdentKind.Message, m.Seq)} in deliverable {Ident.Show(keys, IdentKind.Deliverable, m.CorrelationId)}";
    }

    /// <summary>What deliverable_complete's answer adds: what the app does after the run (Teams.TeamRepoRunner), so nobody promises more.</summary>
    internal const string DeclaredNext = ". After this run ends the app pushes the team branch and tries to open its pull request into the base; " +
        "the Concierge's Update reports its address or why none was opened. End your turn.";

    /// <summary><see cref="DeclaredNext"/> for this team: other words when a writable repository of it is set to Pull requests: never.</summary>
    internal static string DeclaredNextFor(Bus.BusEngine engine, long teamId)
    {
        var (auto, never) = engine.PullRequestModesOf(teamId);
        return Teams.RepoPullRequests.DeclaredNext(DeclaredNext, auto, never);
    }

    /// <summary>deliverable_complete's answer: what happens next, then the retrospective when it is due in this run.</summary>
    private string DeclaredText(Message completed) =>
        Sent(completed) + DeclaredNextFor(run.Engine, run.Member.TeamId)
        + (run.RetroDue == completed.CorrelationId ? Bus.BusEngine.RetroInRunText(completed.CorrelationId) : "");

    private static string Woken(DateTimeOffset due) =>
        $"ok: you will be woken at {due.UtcDateTime:yyyy-MM-dd HH:mm} UTC with your note. End your turn now; do not wait.";

    /// <summary>
    /// status: the roster, then {"bottleneck": the team's bottleneck line or null} (Teams.Bottleneck), then the team's host
    /// runs (programs run on this computer for it, running or queued), then the computer's run slots (how many members can
    /// run at once: the limit on parallel work).
    /// </summary>
    private async Task<string> StatusTextAsync(CancellationToken ct)
    {
        var members = await run.StatusAsync(ct);
        var roster = JsonSerializer.Serialize(members, RpcJson);
        var bottleneck = JsonSerializer.Serialize(new { bottleneck = Teams.Bottleneck.Line(members) }, RpcJson);
        var slots = await run.Engine.RunSlotsAsync(ct);
        // Programs run on this computer for the team: the team is busy while one goes, even with no agent running.
        var hostLines = await run.Engine.HostRunLinesAsync(await run.Engine.HostRunsNowAsync(run.Member.TeamId, ct), ct);
        var hostRuns = hostLines.Count == 0 ? "Host runs of your team: none."
            : $"Host runs of your team (programs run on this computer; the team is busy while one goes): {string.Join("; ", hostLines)}.";
        return roster + Environment.NewLine + bottleneck + Environment.NewLine + hostRuns + Environment.NewLine
            + $"Run slots: {slots.Running} in use of {slots.Limit} on this computer{(slots.Scripts > 0 ? $" ({slots.Scripts} by a script's run)" : "")}; {slots.QueuedText}";
    }

    /// <summary>
    /// hiring: with a hire list, its rows (role, description, agent, model, and whether the agent can run now) and the rule;
    /// without one, every agent and whether it can run now.
    /// </summary>
    private static string HiringText(HiringOffer offer)
    {
        if (!offer.On)
            return JsonSerializer.Serialize(new
            {
                hiring = "off",
                message = "The person turned off new hiring for this team: give the card to one of your existing members",
                members = offer.Members ?? [],
            }, RpcJson);
        return offer.HireList.Count == 0
            ? JsonSerializer.Serialize(offer.Agents, RpcJson)
            : JsonSerializer.Serialize(new
            {
                hireList = offer.HireList,
                rule = "Hire only these roles: hire with role (and name only to give a first name). The agent, model and job are the row's; " +
                       "a different cli or job is refused. Hire only rows whose agent is ready." +
                       (offer.HireList.Any(r => r.RoleMissing) ? " A row whose description says its role is not on this computer has no job of its own: a hire of it needs job." : "") +
                       (offer.HireList.Any(r => r.Setting is not null)
                           ? " A row's setting is how many of it the person wants: \"count: N\" is N of that role; \"1 per N <Role>\" is one for every N busy members of that role."
                           : ""),
            }, RpcJson);
    }

    private static string Hired(MemberRow m) =>
        $"ok: hired {m.Name} ({m.Cli}{(m.Model.Length > 0 ? ", " + m.Model : "")}){(m.HireRole is { } role ? " as " + role : "")} into team {m.Team}. Address it as '{m.Name}' every time (tell, its branch {Teams.TeamRepos.BranchFor(m.Team, m.Name)}). Its clone and branch are made at its first run. Give it work with tell.";

    /// <summary>The <c>repo</c> tool. With a <paramref name="branch"/>, also where that branch is on each repository's origin right now.</summary>
    private static async Task<string> RepoText(RunContext run, JsonNode? branch, CancellationToken ct)
    {
        var repos = run.Engine.Repos ?? throw new BusRefusal("unavailable", "this team has no repository here");
        string? asked = null;
        if (branch is not null && !(branch is JsonValue value && value.TryGetValue(out asked) && Teams.TeamRepos.IsAskableBranch(asked)))
            throw new BusRefusal("bad_branch", "branch must be one branch's name, like main: not empty, not starting with '-', with no '*', space, '..' or control character");
        var st = await repos.GitStatusAsync(run.Member.TeamId, run.Member.Team, ct);
        var lines = new List<string>
        {
            $"Team repository ({(st.Managed ? "made by the app" : "the person's own")}), base branch {st.BaseBranch}{(st.Origin is null ? ", no origin" : $", origin {st.Origin}")}.",
            $"Team branch {st.TeamBranch}: {st.TeamAheadOfBase} commit(s) ahead of {st.BaseBranch}, {st.TeamBehindBase} behind.",
        };
        if (st.BaseAheadOfOrigin is { } a && st.BaseBehindOrigin is { } b) lines.Add($"{st.BaseBranch} against origin: {a} ahead, {b} behind.");
        foreach (var m in st.Members)
            lines.Add($"  {m.Branch} {m.Sha[..Math.Min(8, m.Sha.Length)]}: {m.AheadOfBase} ahead of {st.BaseBranch}; {(m.InTeamBranch ? "merged into the team branch" : "NOT merged into the team branch")}");
        if (asked is not null)
        {
            lines.Add($"Branch {asked} on origin, asked just now:");
            foreach (var line in await repos.BranchOnOriginAsync(run.Member.TeamId, run.Member.Team, asked, ct)) lines.Add("  " + line);
        }
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>A thread as plain lines an agent reads: "#seq time  source  type: the text".</summary>
    internal static string DeliverableText(IReadOnlyList<Message> thread)
    {
        if (thread.Count == 0) return "No such deliverable on your team.";
        var lines = thread.Select(m =>
        {
            string body;
            try
            {
                var o = JsonNode.Parse(m.Payload) as JsonObject;
                body = o is null ? m.Payload
                    : string.Join(" | ", new[] { "text", "status", "delivered", "reason", "question", "answer" }
                        .Select(k => o[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null).Where(s => s is not null))
                      is { Length: > 0 } joined ? joined : m.Payload;
                // The cards the person accepted closing over a tester's FAIL, in the board's words.
                if (m.Type == MessageTypes.DeliverableCompleted && Board.ClosedOverFail.Read(o) is { Count: > 0 } overFail)
                    body += " | " + string.Join(" | ", overFail.Select(e => $"card {e.Card}: {e.Line}"));
            }
            catch (JsonException) { body = m.Payload; }
            if (body.Length > 1200) body = body[..1199] + "…";
            return $"#{m.Seq} {m.OccurredAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC {m.Source} {m.Type}: {body}";
        });
        return string.Join(Environment.NewLine, lines);
    }

    private IScriptTools Scripts() => run.Engine.Scripts ?? throw new BusRefusal("unavailable", "scripts are not available here");

    /// <summary>A script's input as the agent gave it: a JSON value, or text that is read as JSON when it is JSON.</summary>
    private static JsonNode? ScriptInput(JsonNode? input)
    {
        if (input is JsonValue v && v.TryGetValue<string>(out var text))
        {
            try { return JsonNode.Parse(text); }
            catch (JsonException) { return JsonValue.Create(text); }
        }
        return input?.DeepClone();
    }

    /// <summary>
    /// A row number parameter: <c>"ENG-1713"</c>, <c>"1713"</c> or <c>1713</c> (a bare number is the caller's own team's). Null
    /// when absent; refused (bad_param) when given but not a number of this kind or naming another team.
    /// </summary>
    private long? OptionalNumber(RpcArgs args, string name, IdentKind kind)
    {
        if (args[name] is not JsonValue v) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s)) return null;
        if (v.TryGetValue<string>(out s) && Ident.NumberOf(s, kind, run.Engine.KeysOfTeam(run.Member.TeamId)) is { } n) return n;
        throw new BusRefusal("bad_param", $"{name} is {Ident.Expected(kind)}");
    }

    private static int? OptionalInt(RpcArgs args, string name) =>
        args[name] is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : v.TryGetValue<string>(out var s) && int.TryParse(s, out var j) ? j : null) : null;

    private async Task<string> CallIntegrationAsync(string name, JsonObject args, Action<byte[]?> setPng, CancellationToken ct)
    {
        var reply = await run.Engine.Integrations!.CallToolReplyAsync(run, name, args, ct);
        setPng(reply.Png);
        return reply.Text;
    }

    internal static JsonObject ToolResult(string text, bool isError, byte[]? png = null)
    {
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        if (png is { Length: > 0 }) content.Add(new JsonObject { ["type"] = "image", ["data"] = Convert.ToBase64String(png), ["mimeType"] = "image/png" });
        return new JsonObject { ["content"] = content, ["isError"] = isError };
    }

    /// <summary>The platform's tools and the integrations enabled for the run's team.</summary>
    private JsonArray AllTools()
    {
        var tools = Tools();
        foreach (var t in run.Engine.Integrations?.ToolsFor(run.Member.TeamId) ?? []) tools.Add(t);
        return tools;
    }

    /// <summary>The bus's own tools as an agent sees them (tests read their wording).</summary>
    public static JsonArray ToolList() => Tools();

    private static JsonArray Tools() =>
    [
        Tool("tell", "Instruct a member of your team (the Manager), or, as a member, the Manager. Joins your current deliverable.",
            ("member", "string", "Who to tell, by name.", true), ("instruction", "string", "The full instruction.", true),
            ("card", "integer", "The Manager: the planned board card this is for (board plan's id); the member takes it.", false)),
        Tool("board", "Your team's board: show the cards by lane, or one card in full (show with card: its description and trail - read it before working a card); the Manager plans cards (one per piece of work, unassigned, then tell a member with card), edits, moves them, or comments.",
            ("action", "string", "show (default), plan, edit, move or comment.", false),
            ("title", "string", "plan / edit: the card's title, a short line a person can read.", false),
            ("body", "string", "plan / edit: what the piece is, its files, and how it is checked.", false),
            ("item", "string", "plan: the backlog item it comes from, e.g. B007.", false),
            ("card", "integer", "show (one card in full) / move / comment / edit: the card's id.", false),
            ("lane", "string", "move: todo, in-progress, blocked or done.", false),
            ("note", "string", "move: why.", false),
            ("text", "string", "comment: what to say on the card.", false),
            ToolParam.Strings("hosts", "plan / edit: the hosts the card's work needs (e.g. api.nuget.org); those not already allowed are asked in one Needs you entry " +
                                       "when you tell a member the card. edit: replaces the list ([] clears it).", false)),
        Tool("backlog", "The Manager: list your team's backlog items, read one dispatched to your team (the spec to cut into cards), or add an item: on your own only for a real bug or issue that was seen going wrong; anything else only when the person asked for it. After a team import items have new numbers and older texts keep the old ones: show says what each old number in an item's text is now, and was looks one up.",
            ("action", "string", "list (default), show, was or add.", false), ("item", "string", "show: the item, e.g. B007. was: the number it had before an import.", false),
            ("title", "string", "add: a short title.", false), ("body", "string", "add: what and why; for a bug, where it was seen.", false),
            ("type", "string", "add (needed): what kind of work it is; pick the type that best fits the work. " +
                               string.Join(" ", Yawble.Core.Board.BacklogTypes.Meanings.Select(m => $"{m.Type}: {m.Meaning}.")), false)),
        Tool("lease", "The computer's heavy-work lease: take it (acquire) before the repository's full test suite, a full build, an image build or anything else heavy, " +
                      "and release it as soon as that command finishes. When busy you are queued in order: call wait and repeat it until you hold the lease; " +
                      "never end your turn or start a timer to wait for it.",
            ("action", "string", "acquire, wait (blocks until you hold it, up to 5 minutes; repeat while queued), release (also leaves the queue) or status (default).", false),
            ("what", "string", "acquire or wait: the step, e.g. 'full test suite'.", false)),
        Tool("repo", "The team repository's branches: the team branch against the base, each member's branch (ahead of the base, merged into the team branch or not), and the origin if any. " +
            "With branch it also answers which commit that branch is at on origin right now, for every repository of the team.",
            ("branch", "string", "A branch's name, like main: origin is asked for its commit (nothing is fetched or changed).", false)),
        Tool("progress", "Say what you are doing right now. Shown on your card; resets your idle clock.",
            ("status", "string", "One short line of current state.", true), CardParam),
        Tool("handback", "Hand finished work back to your Manager; wakes it in the same deliverable.",
            ("delivered", "string", ReportText("What you finished: the summary names the branch and commit; then what changed, the tests " +
                "(what ran and passed, what could not run and why) and anything left open"), true), CardParam),
        Tool("blocked", "Stop without finishing, and say why. With item, blocks only that numbered item of your batch. " +
                        "The Manager's blocked reaches the person, and needs sentence: ONE plain line, at most " + Bus.BusEngine.BlockedSentenceMaxChars +
                        " characters, saying what the person must do (\"Tell me whether the parser plan is finished.\"); no card or run numbers, no status report. " +
                        "Give closes when the person is asked to close deliverables: the ask ends when they all have ended. " +
                        "To complete another deliverable the person said is finished, use deliverable_complete with deliverable and personSaid instead.",
            ("reason", "string", ReportText("Why you stopped: the summary says what is in the way; then what you tried and what would unblock it"), true),
            ("sentence", "string", "The Manager: required. What the person must do, in one plain line of at most " + Bus.BusEngine.BlockedSentenceMaxChars +
                " characters, no line break, no card or run numbers; the detail stays in reason. A member may leave it out. Refused (never cut) when missing, longer or on several lines.", false),
            ToolParam.Strings("closes", "The Manager only: the open deliverables of your team (at most " + Bus.BusEngine.BlockedClosesMax +
                ") the person is asked to close. When every one has ended, the ask ends too.", false),
            ("item", "integer", "Optional: the batch item number.", false),
            ToolParam.Strings("requests", "Optional: the requests the person must approve for you to go on, as ids with their kind (host:97 for network request 97, tool:3, folder:2, ask:12 for an integration, host task or program ask). " +
                "The entry in Needs you clears on its own when none of them is pending.", false), CardParam),
        NeedsDecisionTool(),
        Tool("deliverable_complete", "Declare the deliverable done (its owner, or the Manager). Refused while other work in it is running or pending, " +
            "and while a card's latest tester hand-back is a FAIL unless the person said yes to closing over it (needs_decision with card and kind). " +
            "After your run ends the app pushes the team branch and tries to open its pull request into the base; the Concierge's Update reports " +
            "its address or why none was opened, so name the branch and commit and never promise that a pull request opens after the push.",
            ("delivered", "string", ReportText("What was delivered: the summary names the branch and commit; then each item delivered, the tests " +
                "and anything left open"), true),
            ("deliverable", "integer", "The Manager only: another open deliverable of your team that the person said is finished or asked you to close. " +
                "Every check runs on that deliverable, and the completion lands in its thread; your own deliverable stays open. Needs personSaid.", false),
            ("personSaid", "string", "With deliverable: the person's own words, copied exactly from a message they sent to this team " +
                "(at least " + Bus.BusEngine.PersonSaidMinWords + " words and " + Bus.BusEngine.PersonSaidMinChars + " characters). Refused when they are not in such a message; " +
                "another agent's message that quotes the person does not count. Kept in the completion's record.", false)),
        Tool("status", "Your team: roster, who is running, who is queued for a run slot (with position), and each member's waiting instructions with why they wait (waitState: queued for a slot, waits-for-run with waitsFor, held for a paused team, pending); then the computer's run slots in use and their limit."),
        Tool("hiring", "The Manager: who you may hire. With a hire list: its roles (role, description, agent, model) and whether each agent can run on this computer now; " +
                       "without one: the agent CLIs and whether each can run now."),
        Tool("hire", "The Manager: add a member to your team. It starts idle; give it work with tell.",
            ("role", "string", "The role to hire, one of the hire list's (see hiring); required when the team has a hire list. " +
                "Its row gives the agent, model and job.", false),
            ("name", "string", "The job word alone, one word: 'Developer', 'Tester' (default: the role). The app adds a first name from the person's list; the answer gives " +
                "the id to address it by ('DeveloperPriya'). Only when a refusal asks for one: the job, a space, then a first name as the refusal says.", false),
            ("cli", "string", "Which agent CLI runs it (see hiring). Default: your own, or the hire list row's.", false),
            ("job", "string", "Its standing job on the team, e.g. 'Developer: writes the code' or 'Tester: builds and tests'. With a hire list: leave it out, unless hiring says the row's role is not on this computer.", false)),
        Tool("skills_get", "Load a skill: your role text (manager or member) or any skill skills_list offers you.",
            ("name", "string", "The skill's name, e.g. manager, member, team-git.", true)),
        Tool("skills_list", "The skills offered to you: name and one line each. Load one with skills_get."),
        Tool("deliverable_show", "Read a deliverable's whole thread, oldest first: who was told what, progress, hand-backs, questions, how it ended. Use it after a restart, a nudge or an idle reminder to see where the work stands.",
            ("deliverable", "integer", "The deliverable's number (default: the one you are working in now).", false)),
        Tool("deliverable_digest", "The Manager: the facts of how one of your team's deliverables went, by member and card: runs (time, how each ended, exit codes), " +
                                "failed and repeated commands, files edited many times, tests that failed then passed, lease waits, host and tool asks, " +
                                "blocked reports, questions to the person, work sent back. For a retrospective (skills_get retrospective).",
            ("deliverable", "integer", "The deliverable's number (default: the one you are working in now, or the one your retro item is for).", false)),
        Tool("wake_me", "Be woken once, later, in the work you are doing now: after this many minutes you get a run with your note. Use it to check again later instead of waiting or sleeping; then end your turn.",
            ("minutes", "integer", "How long from now (1 to 10080, a week).", true),
            ("note", "string", "What to look at when you are woken.", true)),
        Tool("request_host", "Ask the person to allow the hosts your work needs (a 403 \"host not on this agent's allowlist\", e.g. api.nuget.org for dotnet restore). " +
                             "Name every host the card needs in ONE call (hosts): they are one Needs you entry the person answers with one click. " +
                             "The person answers in Needs you; an allowed host is reachable from your next run. Then hand back blocked on those hosts: " +
                             "never retry in a loop, never try another site. A 502 \"name did not resolve\" (header X-Yawble-Gateway) is not a refusal: " +
                             "the host is allowed and its name does not exist in DNS; do not ask for it, report it to the Manager.",
            ("host", "string", "One exact host name, e.g. api.nuget.org (no scheme, port, path or wildcard). Give host or hosts.", false),
            ToolParam.Strings("hosts", $"Several exact host names in one call, e.g. [\"api.nuget.org\", \"registry.npmjs.org\"] (at most {Integrations.NetworkAskFilter.MaxHostsPerRequest}).", false),
            ("reason", "string", "One line on what you need it for, e.g. 'restore NuGet packages for the xUnit test project'.", true)),
        Tool("request_tool", "Ask the person to install a developer tool your work needs that is not on this computer: " +
                             string.Join(", ", Integrations.ToolCatalog.Names) + ". The person installs it from Needs you; it is on PATH from your next run. " +
                             "Then hand back blocked on that tool: never install it yourself, never retry in a loop.",
            ("tool", "string", "One of: " + string.Join(", ", Integrations.ToolCatalog.Names) + ".", true),
            ("reason", "string", "One line on what you need it for, e.g. 'build and test the .NET 10 console app'.", true)),
        Tool("request_folder", "Ask the person for read or read-write access to a folder on this computer outside your own folders (e.g. a data folder the work reads " +
                               "or writes). The person approves or denies in Needs you; an approved folder is reachable from your next run. Ask with request_folder; " +
                               "never ask the person to edit the policy by hand. Then hand back blocked on that folder: never retry in a loop or reach it another way. " +
                               "Refused at once: relative paths, drive roots, the user profile folder, secrets and Yawble's own folders, other teams' folders, system folders.",
            ("path", "string", @"The folder's full absolute path, e.g. Z:\smokesessions or /srv/data.", true),
            ("access", "string", "read or readwrite: only what the work needs.", true),
            ("reason", "string", "One line on what you need it for, e.g. 'read the recorded smoke sessions the tests replay'.", true),
            ("member", "string", "The Manager only: the member of your own team the access is for (default: yourself).", false)),
        Tool("team_retros_write", "The Manager: write your team's lessons, the team_retros skill every run of your team gets in its prompt (live at once). " +
                                  "Give the WHOLE new text: start from the current text (in your prompt under \"" + Skills.TeamRetros.PromptHeading + "\", or skills_get team_retros), " +
                                  "keep the person's edits, merge, reword or drop lessons, add at most a few new ones. Layout: a short list under a few headings " +
                                  "(e.g. ## Building and testing, ## Git, ## Working with the person), one lesson per line: \"- <lesson> (<date>, deliverable <id>)\". " +
                                  $"At most {Skills.TeamRetros.MaxChars} characters. Refused when the text changed since you read it: read it again and merge. " +
                                  "Each write is kept as a version the person can see and restore. No secrets, tokens, personal data or command output.",
            ("text", "string", "The whole new text of team_retros (Markdown), at most " + Skills.TeamRetros.MaxChars + " characters.", true)),
        Tool("team_lessons_topic_write", "The Manager: write one of your team's lesson topics, the skill lessons-<topic>. team_retros (in every prompt) keeps the lessons most runs act on; " +
                                         "a lesson only some work needs (one tool, one area of the repository, releases) goes to a topic instead of being dropped. A topic is not in the prompt: " +
                                         "every run sees it in its list of skills, by its about line, and loads it with skills_get when its work touches it. " +
                                         "Give the WHOLE new text of the topic: load it first with skills_get lessons-<topic> when it exists, keep the person's edits, merge. Same line layout as team_retros. " +
                                         $"At most {Skills.TeamLessonTopics.MaxChars} characters a topic and {Skills.TeamLessonTopics.MaxTopics} topics. An empty text removes the topic. " +
                                         "Each write is kept as a version the person can see and restore. No secrets, tokens, personal data or command output.",
            ("topic", "string", "The topic's short name: lower-case letters, digits and hyphens, e.g. git, e2e-tests, release.", true),
            ("about", "string", $"One line on what the topic's lessons cover, shown in every run's list of skills (at most {Skills.TeamLessonTopics.AboutChars} characters). Required for a new topic.", false),
            ("text", "string", "The whole new text of the topic (Markdown), or empty to remove it.", true)),
        Tool("scripts_list", "The scripts enabled on your team: programs the person saved for steps a team repeats (a build and check, a release step, a report). " +
                             "Each line says what the script does, the input it takes and how its last run went. Before you do known, repeated steps by hand, look here."),
        Tool("script_run", "Run one of the saved scripts enabled on your team, as your team, and get its outcome: its status, its result and the last lines of its output. One tool call instead of " +
                           "doing the steps yourself. It waits up to 10 minutes; a script still going then is read later with script_result. Refused while that script runs.",
            ("name", "string", "The script's name, as scripts_list shows it.", true),
            ("input", "string", "What the script needs, as scripts_list says (text, or JSON as text). Leave out when it needs none.", false)),
        Tool("script_result", "A script run of your team as it stands now: its status, result and last output lines.",
            ("run", "integer", "The run's number, as script_run gave it.", true)),
        Tool("script_propose", "The Manager: propose a script to the person when your team keeps doing the same known steps by hand (the same procedure in more than one " +
                               "deliverable, a member asked to run the same checks again, a trigger that wakes an agent only to find nothing to do). The proposal waits on the " +
                               "person's Scripts page; nothing is made or run until the person makes it and saves it, and it is then enabled on your team. When a script " +
                               "that does this exists and is not enabled on your team (scripts_list names those), give its name: the proposal is then that the person " +
                               "enable it on your team, and no new script is made. One open proposal at a time; never propose again what the person declined. " +
                               "Load the scripts skill first.",
            ("name", "string", "A short name for the script, e.g. 'Build and check'; or the name of a script that exists, to propose enabling it on your team.", true),
            ("does", "string", "What the script would do, step by step, in plain words.", true),
            ("replaces", "string", "The repeated work it takes over: which deliverables, which steps, how often.", true),
            ("trigger", "string", "What should start it, in words (e.g. 'every push to the team branch', 'every 5 minutes'). Optional.", false),
            ("files", "object", "Optional draft files: an object of path to text, e.g. { \"main.js\": \"...\", \"script.json\": \"...\" }.", false)),
        PersonNeedsTool(),
    ];

    /// <summary>person_needs: the Manager's whole list of what this run's deliverable will need from the person.</summary>
    private static JsonObject PersonNeedsTool()
    {
        var tool = Tool("person_needs",
            "The Manager: tell the person early what this deliverable will need from them, so they can answer while they are there. set (default) " +
            "writes the WHOLE list, replacing the former one (a line whose key was there is updated, a key left out is taken off; [] says nothing is " +
            "needed); show reads it with each line's state. A line approves nothing: each request is still made and answered as before.",
            ("action", "string", "set (default) or show.", false));
        var line = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["key"] = Field("string", $"Names the line: a-z, 0-9 and '-', at most {PersonNeedRules.MaxKey}, unique in the list."),
                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray([.. PersonNeedRules.Kinds.Select(k => (JsonNode)JsonValue.Create(k)!)]) },
                ["what"] = Field("string", $"One line of plain words for the person, at most {PersonNeedRules.MaxWhat} characters."),
                ["when"] = Field("string", $"Optional: one line, at most {PersonNeedRules.MaxWhen} characters, e.g. 'probably this evening'."),
                ["cards"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "integer" }, ["description"] = $"Optional: up to {PersonNeedRules.MaxCards} cards of this deliverable held until it is answered." },
                ["request"] = Field("string", "Optional: the waiting request it became (host:97, tool:3, folder:2, ask:12), of this team and deliverable."),
                ["done"] = Field("boolean", "Optional: settled without a request (the person merged it, say)."),
            },
            ["required"] = new JsonArray("key", "kind", "what"),
            ["additionalProperties"] = false,
        };
        tool["inputSchema"]!["properties"]!["lines"] = new JsonObject
        {
            ["type"] = "array",
            ["description"] = $"set: the whole list, at most {PersonNeedRules.MaxLines} lines.",
            ["maxItems"] = PersonNeedRules.MaxLines,
            ["items"] = line,
        };
        return tool;

        static JsonObject Field(string type, string description) => new() { ["type"] = type, ["description"] = description };
    }

    /// <summary>A long report is shown formatted on the card and in the deliverable: a summary line first, then Markdown.</summary>
    private static ToolParam CardParam => ToolParam.Of("card", "integer",
        "Optional: the board card this report is about (one of your own cards of your team). Without it, the report goes to your newest open card. " +
        "A card that is not yours is refused and nothing moves.", false);

    private static string ReportText(string what) =>
        what + ". Write Markdown: a one-sentence summary on the first line, then the details as short bullet lists or short paragraphs, " +
        "one item per line, with real line breaks between them (never one long paragraph).";

    /// <summary>
    /// needs_decision with summary (one plain sentence), options (2-4 answers as buttons, one may carry an allowlisted
    /// action the app applies when the person picks it), details (the findings, Markdown). question stays accepted.
    /// </summary>
    private static JsonObject NeedsDecisionTool()
    {
        var tool = Tool("needs_decision",
            "Ask the person to decide something. Put the decision first in plain words (summary), the answers they can pick as options " +
            "(each one a button), and your findings in details. Never number findings so they read as choices: the choices are the options. " +
            "The answer arrives as a new instruction in this deliverable. Then end your turn: do not also call blocked for the same thing.",
            ("summary", "string", "The decision in one plain sentence a person reads first, e.g. 'Should the team's runs reach localhost on macOS?'.", false),
            ("details", "string", "What you found and why it matters, in Markdown (lists, tables). Shown under the summary.", false),
            ("question", "string", "Older form, still accepted: the whole decision as Markdown in one text. Prefer summary, options and details.", false),
            ("card", "integer", "Only to close the deliverable over a tester's FAIL: the card the tester failed. Then give kind, and the yes option carries action " +
                                DecisionActions.CloseOverFail + " (with no options the app gives a yes and a no). deliverable_complete goes through once the person picks the yes.", false),
            ("kind", "string", "With card: accept-fail (accept the FAIL as it is and close) or wont-do (the card will not be done; needs a reason).", false),
            ("reason", "string", "With card: why. Required for wont-do; for accept-fail, why the FAIL can be accepted.", false));
        tool["inputSchema"]!["properties"]!["kind"]!["enum"] = new JsonArray("accept-fail", "wont-do");
        tool["inputSchema"]!["properties"]!["options"] = new JsonObject
        {
            ["type"] = "array",
            ["description"] = $"{DecisionAsk.MinOptions} to {DecisionAsk.MaxOptions} answers the person can pick. label: the button (at most {DecisionAsk.MaxLabel} characters); " +
                              "reply: the answer you get when it is picked; action (optional, at most one option): a change the app makes for the person " +
                              $"when they pick it - only {DecisionActions.AllowLocalhostMac} (turns on the team's 'Allow localhost (macOS)'; only for runs on a Mac, refused on any other computer) or, with card and kind, " +
                              $"{DecisionActions.CloseOverFail} (the person's yes to closing over the tester's FAIL). " +
                              "You never make that change yourself.",
            ["minItems"] = DecisionAsk.MinOptions,
            ["maxItems"] = DecisionAsk.MaxOptions,
            ["items"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["label"] = new JsonObject { ["type"] = "string", ["maxLength"] = DecisionAsk.MaxLabel },
                    ["reply"] = new JsonObject { ["type"] = "string" },
                    ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(DecisionActions.All.Select(a => (JsonNode?)a).ToArray()) },
                },
                ["required"] = new JsonArray("label", "reply"),
                ["additionalProperties"] = false,
            },
        };
        return tool;
    }

    private static string ErrorResponse(JsonNode? id, int code, string message) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    }.ToJsonString();

    private sealed class RpcError(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }
}

/// <summary>The role text skills_get returns. Same for every CLI; Teams/Roles/*.md.</summary>
public static class RoleText
{
    public static string For(string name) => Teams.RoleTexts.For(name);

    public static string Manager => Teams.RoleTexts.Manager;

    public static string Member => Teams.RoleTexts.Member;
}
