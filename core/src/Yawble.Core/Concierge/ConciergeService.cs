using Yawble.Core.Agents.Profiles;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Policy;

namespace Yawble.Core.Concierge;

/// <summary>
/// The Concierge: the person's chats with an agent that knows every team here and acts on them for the person.
/// A turn is ONE headless run of the
/// conversation's agent CLI in a sandbox, given the whole context (<see cref="ConciergePrompt"/>), with the
/// Concierge's tools at its gateway (<see cref="ConciergeTools"/>). Conversations and their messages are kept
/// (<see cref="ConciergeStore"/>); while a turn runs, the reply streams to the window as concierge.turn pushes.
/// Each conversation has its own sandbox folder (team "_concierge", member "c-&lt;id&gt;"), and one turn at a time.
/// Between turns the Concierge keeps its follow-ups (<see cref="ConciergeWatcher"/>): the core posts team events the
/// conversation watches as updates (concierge.update pushes), and a watch with follow-up wakes the Concierge for a
/// review turn once the updates settle, never while a turn of that conversation runs.
/// </summary>
public sealed class ConciergeService
{
    public const string Team = "_concierge";
    public const string TurnEvent = "concierge.turn";
    public const string UpdateEvent = "concierge.update";
    public const string PlanEvent = "concierge.plan";
    public static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(2);
    public static readonly string[] Prefixes = ["concierge."];
    public static readonly TimeSpan PushEvery = TimeSpan.FromMilliseconds(250);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The action tools, set by the app once the Board and repositories exist.</summary>
    public ConciergeActions? Actions { get; set; }

    /// <summary>Resolves a conversation's agent: a built-in's id or a custom agent's name (null = built-ins only).</summary>
    public Agents.Profiles.IAgentResolver? AgentResolver { get; }

    private readonly ConciergeStore _store;
    private readonly BusEngine _bus;
    private readonly Func<LaunchRequest, CancellationToken, Task<LaunchOutcome>> _launch;
    private readonly RunRegistry _registry;
    private readonly Ui.AppEvents _events;
    private readonly Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> _ui;
    private readonly Func<CancellationToken, Task<string>> _defaultCli;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Turn> _turns = new();
    private readonly ConciergeWatcher _watcher;
    private readonly ConciergePlans _plans;
    private readonly TimeSpan _followUpAfter;
    /// <summary>Conversations whose updates asked for a review turn, and the wait until it may start (updates settle first).</summary>
    private readonly ConcurrentDictionary<string, ElapsedWait> _followUps = new();
    /// <summary>Conversations whose next review turn follows a program's result: it may ask for the next program.</summary>
    private readonly ConcurrentDictionary<string, byte> _carryOn = new();
    /// <summary>How many turns in a row each conversation carried on since the person last wrote there.</summary>
    private readonly ConcurrentDictionary<string, int> _carriedOn = new();
    /// <summary>
    /// The chats where something cost time since their last retrospective (a program failed or could not run, an
    /// approved action failed or its list moved on), and whether the newest result there was a success.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _eventful = new();
    /// <summary>The chats whose plan came to its end after something cost time: their next turn without a message is the retrospective.</summary>
    private readonly ConcurrentDictionary<string, byte> _retroDue = new();

    /// <summary>Chats whose next turn, once this one ends, compacts the notes and lessons (the prompt found them too long).</summary>
    private readonly ConcurrentDictionary<string, byte> _compactDue = new();

    /// <summary>The last compaction turn: the notes' version it started from, and when. One per version, <see cref="CompactEvery"/> apart.</summary>
    private (int NotesVersion, DateTimeOffset At)? _lastCompaction;

    /// <summary>The least time between two compaction turns.</summary>
    public static readonly TimeSpan CompactEvery = TimeSpan.FromHours(6);
    /// <summary>After this many turns in a row without a message from the person, a result is only posted: the person writes to go on.</summary>
    public const int MaxCarryOnTurns = 16;
    /// <summary>Whether each conversation's latest message from the person came through the Cloud Link: its review turns keep that scope.</summary>
    private readonly ConcurrentDictionary<string, bool> _remote = new();
    /// <summary>The chats whose agent does not run: their plan's due step is offered again after the person's next message, not at every tick.</summary>
    private readonly ConcurrentDictionary<string, byte> _planParked = new();

    /// <summary>Cancelled when the core stops: a plan's turn that this cuts off is offered again at the next start.</summary>
    private CancellationToken _closing = CancellationToken.None;

    private sealed class Turn(string conversationId, Agents.Profiles.ResolvedAgent agent, string? model, ConciergeOutput output)
    {
        public string ConversationId { get; } = conversationId;
        public string Cli { get; } = agent.Name;
        public Agents.Profiles.ResolvedAgent Agent { get; } = agent;
        public string? Model { get; } = model;
        public ConciergeOutput Output { get; } = output;
        public volatile bool StopRequested;
        public long LastPush;
    }

    /// <summary>
    /// What the Concierge's tools call: board.* and backlog.* go to the Board (made after the Concierge, so it is
    /// looked up per call), everything else to the screens' RPCs.
    /// </summary>
    public static Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> Route(
        Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui,
        Func<Func<string, JsonObject?, CancellationToken, Task<JsonNode?>>?> board) =>
        (method, p, ct) => Companion.CompanionRpc.Handles(method)
            // yawble-companion's pairings and approvals are the person's at the window, never a Concierge tool's.
            ? throw new RpcException("forbidden", Companion.CompanionRpc.WindowOnly)
            : Board.BoardService.Handles(method)
            ? (board() ?? throw new RpcException("not_ready", "the Board is still starting")).Invoke(method, p, ct)
            : ui(method, p, ct);

    public ConciergeService(ConciergeStore store, BusEngine bus, Func<LaunchRequest, CancellationToken, Task<LaunchOutcome>> launch,
        RunRegistry registry, Ui.AppEvents events, Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui,
        Func<CancellationToken, Task<string>> defaultCli, Agents.Profiles.IAgentResolver? agentResolver,
        TimeProvider? clock = null, TimeSpan? followUpAfter = null)
    {
        _store = store;
        _bus = bus;
        _launch = launch;
        _registry = registry;
        _events = events;
        _ui = ui;
        _defaultCli = defaultCli;
        AgentResolver = agentResolver;
        _clock = clock ?? TimeProvider.System;
        _watcher = new ConciergeWatcher(store, bus, _clock);
        _plans = new ConciergePlans(store, bus, _clock)
        {
            Changed = PublishPlan, Posted = PublishUpdate, Withdraw = WithdrawRequest, Audit = () => Actions?.Audit, HostTasks = () => Actions?.HostTasks?.Service,
        };
        _followUpAfter = followUpAfter ?? TimeSpan.FromSeconds(5);
        _registry.Added += Attach;
    }

    public static bool Handles(string method) => Prefixes.Any(p => method.StartsWith(p, StringComparison.Ordinal));

    /// <summary>The conversation's sandbox member: its own folder under the "_concierge" team.</summary>
    public static string MemberOf(string conversationId) => "c-" + conversationId[..Math.Min(12, conversationId.Length)];

    public Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct) => HandleAsync(method, p, ct);

    private async Task<JsonNode?> HandleAsync(string method, RpcArgs p, CancellationToken ct) => method switch
    {
        "concierge.list" => new JsonArray(await Task.WhenAll(_store.List().Select(c => SummaryAsync(c, ct)))),
        "concierge.get" => await GetAsync(Id(p), ct),
        "concierge.send" => await SendAsync(p, ct),
        "concierge.stop" => new JsonObject { ["stopped"] = Stop(Id(p)) },
        "concierge.rename" => await RenameAsync(Id(p), p.Filled("title"), ct),
        "concierge.delete" => new JsonObject { ["deleted"] = Delete(Id(p)) },
        "concierge.setTeam" => await SetTeamAsync(Id(p), TeamId(p), ct),
        "concierge.read" => Read(Id(p)),
        "concierge.unwatch" => new JsonObject { ["stopped"] = EndWatch(Id(p), WatchId(p)) },
        "concierge.planStop" => new JsonObject { ["stopped"] = _plans.Stop(Id(p), PlanId(p)) },
        "concierge.setWatch" => SetWatch(Id(p), WatchId(p), p.Flag("followUp")),
        // Settings > Concierge: the default agent for new conversations (null = the first available on this computer).
        "concierge.defaults" => await DefaultsAsync(ct),
        // setDefaults saves what it carries: defaultAgent (when given) and notesLimit (when given).
        "concierge.setDefaults" => await SetDefaultsAsync(p, ct),
        // Settings > Concierge > Notes: the kept versions, one version's text, and Restore (a new version, written by the person).
        "concierge.notesVersions" => NotesVersionsJson(),
        "concierge.notesVersion" => NotesVersionJson((int)p.Long("version")),
        "concierge.notesRestore" => RestoreNotes((int)p.Long("version")),
        _ => throw new RpcException("unknown_method", $"no method named '{method}'"),
    };

    /// <summary>concierge.defaults: the default agent, the notes and lessons limits and their choices, and the notes now (size, version, saved).</summary>
    private async Task<JsonObject> DefaultsAsync(CancellationToken ct)
    {
        var selection = await SelectionAsync(ct);
        var notes = _store.NotesNow();
        return new JsonObject
        {
            ["defaultAgent"] = selection.SavedAgent,
            ["savedAgent"] = selection.SavedAgent,
            ["savedModel"] = selection.SavedModel,
            ["effectiveAgent"] = selection.Agent?.Name,
            ["effectiveModel"] = selection.Model,
            ["fallbackReason"] = selection.Reason,
            ["notesLimit"] = _store.NotesLimit(),
            ["notesLimits"] = new JsonArray([.. ConciergeStore.NotesLimits.Select(n => (JsonNode)n)]),
            ["lessonsLimit"] = _store.LessonsLimit(),
            ["lessonsLimits"] = new JsonArray([.. Skills.ConciergeRetros.Limits.Select(n => (JsonNode)n)]),
            ["notes"] = new JsonObject { ["chars"] = notes.Text.Length, ["version"] = notes.Version, ["updatedAt"] = notes.UpdatedAt },
        };
    }

    /// <summary>concierge.setDefaults: saves what it carries (defaultAgent, notesLimit, lessonsLimit); with none of them, the default agent (null).</summary>
    private async Task<JsonObject> SetDefaultsAsync(RpcArgs p, CancellationToken ct)
    {
        foreach (var key in new[] { "defaultAgent", "model" })
            if (p[key] is not null && p.OptStr(key) is null) throw new RpcException("bad_params", $"{key} must be text or null");
        var limits = p.Has("notesLimit") || p.Has("lessonsLimit");
        var setAgent = p.Object?.ContainsKey("defaultAgent") == true || (!limits && p.Object?.ContainsKey("model") != true);
        var setModel = p.Object?.ContainsKey("model") == true || setAgent;
        var agent = p.OptText("defaultAgent");
        if (setAgent && agent is not null) agent = AgentResolver.Canonical(agent) ?? throw new RpcException("bad_cli", $"no agent named '{agent}'");
        var model = p.OptText("model");
        if (model is not null && !Agents.AgentModels.IsValidModel(model)) throw new RpcException("bad_params", "model is invalid");
        try
        {
            if (p.Has("notesLimit")) _store.SetNotesLimit((int)p.Long("notesLimit"));
            if (p.Has("lessonsLimit")) _store.SetLessonsLimit((int)p.Long("lessonsLimit"));
        }
        catch (ArgumentException e) { throw new RpcException("bad_params", e.Message); }
        await _bus.SetConciergeSelectionAsync(setAgent, agent, setModel, model, ct);
        return await DefaultsAsync(ct);
    }

    public Func<CancellationToken, Task<IReadOnlyList<AgentChoice>>>? AvailableAgents { get; set; }
    public Func<Policy.AgentCli, string, CancellationToken, Task<bool>>? ModelOffered { get; set; }

    private sealed record Selection(string? SavedAgent, string? SavedModel, Agents.Profiles.ResolvedAgent? Agent, string? Model, string? Reason)
    {
        /// <summary>The saved agent does not run: a final answer, not one to try again.</summary>
        public bool Refused { get; init; }

        /// <summary>The agent a turn runs on, or the refusal.</summary>
        public Agents.Profiles.ResolvedAgent Required() =>
            Agent ?? throw new RpcException(Refused ? AgentDoesNotRun : AgentUnavailable, Reason ?? "no eligible agent is available");
    }

    /// <summary>The refusal code of a turn when no agent is ready (signed out, nothing installed).</summary>
    private const string AgentUnavailable = "unavailable";

    /// <summary>The refusal code of a turn whose agent does not run.</summary>
    private const string AgentDoesNotRun = "not_offered";

    private async Task<Selection> SelectionAsync(CancellationToken ct)
    {
        var (saved, model) = await _bus.ConciergeSelectionAsync(ct);
        var choices = AvailableAgents is null ? null : await AvailableAgents(ct);
        string? Reason(Agents.Profiles.ResolvedAgent candidate)
        {
            if (candidate.Cli == Policy.AgentCli.YawbleAgent && YawbleAgentNotReady?.Invoke() is { } why) return why;
            if (choices is null) return null;
            var choice = choices.FirstOrDefault(c => c.Cli == candidate.Cli.Id());
            return choice is { Ready: true } ? null : choice?.Detail ?? "agent is unavailable";
        }
        Agents.Profiles.ResolvedAgent? Find(string name) => AgentResolver.Canonical(name) is { } canonical ? AgentResolver.Resolve(canonical) : null;
        var chosen = saved is null ? null : Find(saved);
        // A saved agent that does not run stays saved, and no other agent answers in its place.
        if (chosen is not null && Policy.AgentClis.RunRefusal(chosen.Cli) is { } doesNotRun) return new Selection(saved, model, null, null, doesNotRun) { Refused = true };
        string? reason = saved is null ? null : chosen is null ? "saved agent is unavailable" : Reason(chosen);
        if (chosen is null || reason is not null)
        {
            chosen = null;
            if (choices is null)
            {
                // An agent that is not offered is never the automatic choice.
                var candidate = Find(await _defaultCli(ct)) is { } found && found.Cli.IsOffered() ? found : null;
                if (candidate is not null && Reason(candidate) is { } unavailable) reason ??= unavailable;
                else chosen = candidate;
            }
            else
                foreach (var choice in choices.Where(c => c.Ready && Policy.AgentClis.IsOffered(c.Cli)))
                    if (Find(choice.Cli) is { } candidate && Reason(candidate) is null) { chosen = candidate; break; }
        }
        var effectiveModel = reason is null ? model : null;
        if (chosen is not null && effectiveModel is not null && ModelOffered is not null && !await ModelOffered(chosen.Cli, effectiveModel, ct))
        {
            effectiveModel = null;
            reason = "saved model is unavailable";
        }
        if (chosen is null) reason ??= "no eligible agent is available";
        return new Selection(saved, model, chosen, effectiveModel, reason);
    }

    private JsonObject NotesVersionsJson() => new()
    {
        ["versions"] = new JsonArray([.. _store.NotesVersions().Select(v => (JsonNode)new JsonObject
        {
            ["version"] = v.Version, ["writer"] = v.Writer, ["at"] = v.At, ["chars"] = v.Chars,
        })]),
        ["current"] = _store.NotesNow().Version,
    };

    private JsonObject NotesVersionJson(int version) => new()
    {
        ["version"] = version,
        ["text"] = _store.NotesVersionText(version) ?? throw new RpcException("no_such_version", $"version {version} of the notes is not kept"),
    };

    /// <summary>Restore: the version's text becomes the notes again, as a new version written by the person (refused over the limit).</summary>
    private JsonObject RestoreNotes(int version)
    {
        var text = _store.NotesVersionText(version) ?? throw new RpcException("no_such_version", $"version {version} of the notes is not kept");
        if (text.Length > _store.NotesLimit())
            throw new RpcException("too_long", $"version {version} is {text.Length:N0} characters, over the notes limit of {_store.NotesLimit():N0}: raise the limit first");
        return new JsonObject { ["version"] = _store.SaveNotes(text, ConciergeStore.NotesWriterPerson), ["restored"] = version };
    }

    private async Task<string?> SetDefaultAgentAsync(RpcArgs p, CancellationToken ct)
    {
        var agent = p.OptStr("defaultAgent");
        if (!string.IsNullOrWhiteSpace(agent) && AgentResolver.Canonical(agent) is null)
            throw new RpcException("bad_cli", $"no agent named '{agent}'");
        try { return await _bus.SetConciergeDefaultAgentAsync(agent is null ? null : AgentResolver.Canonical(agent) ?? agent, ct); }
        catch (BusRefusal e) { throw new RpcException(e.Code, e.Message); }
    }

    /// <summary>
    /// Why Yawble Agent cannot run now (this computer not linked to Yawble Cloud, or not signed in there): one sentence, or null.
    /// Set by the app; a turn or Generate on Yawble Agent (or a custom agent on it) is refused "unavailable" with it.
    /// </summary>
    public Func<string?>? YawbleAgentNotReady { get; set; }

    private void RefuseYawbleAgentNotReady(string agent)
    {
        if (YawbleAgentNotReady is not { } notReady || AgentResolver.Canonical(agent) is not { } name) return;
        if (AgentResolver.Resolve(name).Cli == Policy.AgentCli.YawbleAgent && notReady() is { } sentence) throw new RpcException("unavailable", sentence);
    }

    /// <summary>The agent a new conversation (and Generate) uses: the saved default when it still resolves, else the first available.</summary>
    public async Task<string> DefaultAgentAsync(CancellationToken ct)
    {
        if (await _bus.ConciergeDefaultAgentAsync(ct) is { Length: > 0 } saved && AgentResolver.Canonical(saved) is { } agent) return agent;
        return await _defaultCli(ct);
    }

    // ---------------------------------------------------------------- Generate names (Settings > Teams)

    /// <summary>How many first names Generate asks for.</summary>
    public const int GenerateCount = 100;

    /// <summary>Generate's prompt: popular first names for the country, as one JSON array.</summary>
    public static string NamesPrompt(Teams.NameCountry country) =>
        $"""
        Reply with exactly {GenerateCount} popular first names for people in {country.DisplayName()} ({country.Label}, locale {country.Code}),
        a mix of common male and female names.
        Write each in plain Latin letters A-Z without accents (for example "Jose", "Zoe"); a hyphen inside a name is allowed;
        one word each, 2 to 20 letters. No surnames, no repeats.
        Reply with only a JSON array of strings, nothing before or after it, for example: ["Emma", "Liam"]
        Do not use any tools.
        """;

    private readonly ConcurrentDictionary<string, ConciergeOutput> _generating = new();

    /// <summary>
    /// Generate: one headless run of the Concierge's default agent with no Yawble tools, in a throwaway folder deleted
    /// afterwards, asked for popular first names of the country. The names in its reply, folded and cleaned; an error
    /// when the run fails or the reply has none. Nothing is saved.
    /// </summary>
    public async Task<IReadOnlyList<string>> GenerateNamesAsync(string countryCode, CancellationToken ct)
    {
        var country = Teams.MemberNameList.Country(countryCode) ?? throw new RpcException("bad_country", $"'{countryCode}' is not a country of the list");
        var cli = await DefaultAgentAsync(ct);
        if (AgentResolver.RunRefusal(cli) is { } doesNotRun) throw new RpcException(AgentDoesNotRun, doesNotRun);
        RefuseYawbleAgentNotReady(cli);
        var agent = AgentResolver.Resolve(cli);
        var name = "names-" + Guid.NewGuid().ToString("N")[..12];
        var output = new ConciergeOutput(agent.Cli);
        _generating[name] = output;
        try
        {
            var member = new LaunchMember(0, Team, name, agent.Cli, Agent: agent.RecordedAgent, Custom: agent.Argv, AgentModel: agent.Custom ? agent.DefaultModel : null);
            var outcome = await _launch(new LaunchRequest(Team, name, RunKind.Headless, NamesPrompt(country), null, Subject: member,
                Tools: new NoBusEndpoint()), ct);
            output.Complete();
            if (outcome.End != RunEnd.Completed)
                throw new RpcException("generate_failed", $"the {cli} run did not finish: {outcome.Reason ?? RunEnds.Code(outcome.End)}");
            if (output.Error is { } error) throw new RpcException("generate_failed", $"the {cli} run failed: {error}");
            var names = Teams.MemberNameList.FromReply(output.Text);
            if (names.Count == 0) throw new RpcException("no_names", $"the {cli} reply had no names; try Generate again");
            return names;
        }
        finally
        {
            _generating.TryRemove(name, out _);
            if (_bus.Repos is { } repos)
            {
                try
                {
                    var folder = repos.MemberRoot(Team, name);
                    if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Console.Error.WriteLine($"concierge: the Generate folder was not deleted: {e.Message}");
                }
            }
        }
    }

    // ---------------------------------------------------------------- reading

    /// <summary>Whether the Concierge is answering in any chat now.</summary>
    public bool AnyTurnGoing => !_turns.IsEmpty;

    private async Task<JsonNode> SummaryAsync(ConversationRow c, CancellationToken ct) => new JsonObject
    {
        ["id"] = c.Id,
        ["title"] = c.Title,
        ["cli"] = c.Cli,
        ["teamId"] = c.TeamId,
        ["team"] = await TeamNameAsync(c.TeamId, ct),
        ["createdAt"] = c.CreatedAt,
        ["updatedAt"] = c.UpdatedAt,
        ["running"] = _turns.ContainsKey(c.Id),
        ["unread"] = c.Unread,
        ["watching"] = _store.ActiveWatches(c.Id).Count,
    };

    private async Task<JsonNode?> GetAsync(string id, CancellationToken ct)
    {
        var c = _store.Get(id) ?? throw new RpcException("no_such_conversation", "that conversation is gone");
        var node = (JsonObject)await SummaryAsync(c, ct);
        node["messages"] = new JsonArray(_store.Messages(id).Select(m => (JsonNode?)MessageJson(m)).ToArray());
        node["turn"] = _turns.TryGetValue(id, out var turn) ? TurnJson(turn, "running", null) : null;
        node["watches"] = new JsonArray(_store.ActiveWatches(id).Select(w => (JsonNode?)WatchJson(w)).ToArray());
        node["plan"] = ConciergePlans.ToJson(_plans.Active(id));
        return node;
    }

    /// <summary>The chat's plan as it is now (null: none active), to every window that shows the chat.</summary>
    private void PublishPlan(string conversationId) => _events.Publish(PlanEvent, new JsonObject
    {
        ["conversationId"] = conversationId,
        ["plan"] = ConciergePlans.ToJson(_plans.Active(conversationId)),
    });

    /// <summary>An Update that was just kept in the chat, to every window.</summary>
    private void PublishUpdate(string conversationId, long messageId) => _events.Publish(UpdateEvent, new JsonObject
    {
        ["conversationId"] = conversationId,
        ["message"] = MessageJson(_store.Message(messageId)!),
        ["unread"] = _store.Get(conversationId)?.Unread ?? 0,
    });

    private static JsonObject WatchJson(WatchRow w) => new()
    {
        ["id"] = w.Id,
        ["team"] = w.Team,
        ["deliverable"] = w.Deliverable,
        ["what"] = w.What,
        ["followUp"] = w.FollowUp,
        ["createdAt"] = w.CreatedAt,
        ["expiresAt"] = w.ExpiresAt,
    };

    private static JsonObject MessageJson(ConciergeMessageRow m) => new()
    {
        ["id"] = m.Id,
        ["role"] = m.Role,
        ["text"] = m.Text,
        ["at"] = m.At,
        ["state"] = m.State,
        ["error"] = m.Error,
        ["tools"] = JsonSerializer.SerializeToNode(m.Tools, Json),
        ["cli"] = m.Cli,
        ["team"] = m.Team,
        ["kind"] = m.Kind,
    };

    private async Task<string?> TeamNameAsync(long? teamId, CancellationToken ct) =>
        teamId is null ? null : (await _bus.TeamsAsync(ct)).FirstOrDefault(t => t.Id == teamId)?.Name;

    // ---------------------------------------------------------------- a turn

    private async Task<JsonNode?> SendAsync(RpcArgs p, CancellationToken ct)
    {
        var images = Ui.Attachments.Read(p.Object);
        var text = (p.OptFilled("text") ?? "").Trim();
        if (text.Length == 0 && images.Count > 0) text = images.Count == 1 ? "Look at this image." : "Look at these images.";
        if (text.Length == 0) throw new RpcException("empty", "write a message");
        var cli = p.OptFilled("cli");
        if (cli is not null)
        {
            cli = AgentResolver.Canonical(cli) ?? throw new RpcException("bad_params", $"no agent named '{cli}'");
        }
        var id = p.OptFilled("id");
        var existing = id is null ? null : _store.Get(id) ?? throw new RpcException("no_such_conversation", "that conversation is gone");
        // Refused before anything is kept: a new chat asked on an agent that does not run, and a turn on one that cannot run now.
        if (id is null && AgentResolver.RunRefusal(cli) is { } doesNotRun) throw new RpcException(AgentDoesNotRun, doesNotRun);
        var selection = await SelectionAsync(ct);
        var selected = selection.Required();
        if (id is null) cli = selected.Name;
        ConversationRow conversation;
        if (id is null)
        {
            id = Guid.NewGuid().ToString("N");
            conversation = _store.Create(id, ConciergePrompt.Title(text), cli!, p.Object?.ContainsKey("teamId") == true ? TeamId(p) : null);
            // Its first agent, as a new member's is (from nothing).
            _bus.AgentChanges?.RecordSubjectChange(Agents.Profiles.AgentChangeLog.KindConciergeAgent, Agents.Profiles.AgentChangeLog.ConciergeSubject(id),
                new Agents.Profiles.AgentSetting("", ""), new Agents.Profiles.AgentSetting(conversation.Cli, ""), Agents.Profiles.AgentChangeLog.HowSettings);
        }
        else
        {
            conversation = _store.Get(id) ?? throw new RpcException("no_such_conversation", "that conversation is gone");
            if (_turns.ContainsKey(id)) throw new RpcException("busy", "the Concierge is still answering in this chat: wait, or stop it");
            if (p.Object?.ContainsKey("teamId") == true) _store.SetTeam(id, TeamId(p));
            conversation = _store.Get(id)!;
        }
        if (images.Count > 0)
        {
            // The conversation's own home folder (its sandbox's HOME, read/write to its runs and to no other agent).
            var repos = _bus.Repos ?? throw new RpcException("unavailable", "images need the app's data folder");
            var home = Path.Combine(repos.MemberRoot(Team, MemberOf(id)), "home");
            text = Ui.Attachments.WithImages(text, Ui.Attachments.Save(home, images, _clock));
        }
        await BeginTurnAsync(conversation, text, ct);
        return new JsonObject { ["id"] = id };
    }

    /// <summary>
    /// Starts a turn: for the person's <paramref name="text"/>, or with none, a review of the updates that arrived (a
    /// watch's follow-up), or the turn of the chat's plan when its next step is due. The person's message also covers any
    /// pending review: their turn sees the same updates.
    /// </summary>
    private async Task BeginTurnAsync(ConversationRow conversation, string? text, CancellationToken ct)
    {
        var id = conversation.Id;
        var selection = await SelectionAsync(ct);
        var agent = selection.Required();
        var turn = new Turn(id, agent, selection.Model, new ConciergeOutput(agent.Cli));
        if (!_turns.TryAdd(id, turn)) throw new RpcException("busy", "the Concierge is still answering in this chat");
        _agentWaits.TryRemove(id, out _); // a turn starts: the wait for an agent is over
        PlanRow? plan = null;
        try
        {
            if (conversation.Cli != agent.Name)
            {
                _store.SetCli(id, agent.Name);
                _bus.AgentChanges?.RecordSubjectChange(Agents.Profiles.AgentChangeLog.KindConciergeAgent, Agents.Profiles.AgentChangeLog.ConciergeSubject(id),
                    new Agents.Profiles.AgentSetting(conversation.Cli, ""), new Agents.Profiles.AgentSetting(agent.Name, selection.Model ?? ""),
                    Provenance.Actor.Current?.Via == Provenance.Actor.Concierge ? Agents.Profiles.AgentChangeLog.HowConciergeTool : Agents.Profiles.AgentChangeLog.HowSettings);
            }
            _followUps.TryRemove(id, out _);
            var byPerson = text is not null;
            // Who started this turn decides what its tools may do: only a message from the app's window on this computer is
            // local; anything else (the Cloud Link, or a caller not known) keeps to what a remote viewer may do, and so do
            // the review turns after it (one whose origin is unknown, after a restart, too). A review turn (no message
            // from the person) runs no action at all.
            var remote = byPerson ? Provenance.Actor.Current?.Via != Provenance.Actor.App : _remote.GetValueOrDefault(id, true);
            if (byPerson) _remote[id] = remote;
            var afterResult = _carryOn.TryRemove(id, out _) && text is null;
            long? personMessage = null;
            if (text is not null)
            {
                // Before the message is kept: a message from elsewhere never stands in the chat with its plan not held.
                _plans.PersonWrote(id, elsewhere: remote);
                _planParked.TryRemove(id, out _);
                personMessage = _store.AddMessage(id, "user", text);
                _store.MarkRead(id);
                _carriedOn.TryRemove(id, out _);
                // The person goes on with the plan: its retrospective waits for its end (what cost time is still remembered).
                if (_retroDue.TryRemove(id, out _)) _eventful[id] = true;
            }
            else
            {
                // The next step of the chat's plan is due: this is its turn, before a review, a retrospective or a compaction.
                // Whether the person's last message came from elsewhere is the plan's own hold, which outlives the app.
                plan = _plans.Offer(id);
                if (plan is not null) remote = false;
            }
            // In a chat with a plan nothing but its due step carries on.
            var carriesOn = afterResult && plan is null && _plans.Active(id) is null;
            // A plan's end after something cost time: this turn looks back on it (a result that arrived meanwhile comes first).
            var retro = text is null && !afterResult && plan is null && _retroDue.TryRemove(id, out _);
            // Notes or lessons the last prompt found too long: this turn compacts them (after a retrospective, if one is due).
            var compact = text is null && !afterResult && plan is null && !retro && _compactDue.TryRemove(id, out _);
            var focus = await TeamNameAsync(conversation.TeamId, ct);
            // A turn after a program's result carries on with what the person asked for at this computer: it may ask for
            // the next program. Over the Cloud Link, and past MaxCarryOnTurns in a row, it only reviews.
            carriesOn = carriesOn && !remote && _carriedOn.AddOrUpdate(id, 1, (_, n) => n + 1) <= MaxCarryOnTurns;
            // A message from a Cloud Link viewer with full access gets the window's tools, each asking for approval as in the
            // window; its reads still keep to what a cloud viewer may see.
            var actsRemote = remote && !(byPerson && Link.RemoteAccess.Permits(Provenance.Actor.Current));
            var scope = new ConciergeTurn(id, byPerson, actsRemote, carriesOn, runsPlan: plan is not null);
            var tools = new ConciergeTools(_bus, _store, _ui, () => focus, id, _clock, Actions?.ForTurn(scope), remote, scope) { Plans = _plans, PersonMessageId = personMessage };
            var lessons = new Skills.SkillCatalog(_store.ConnectionString).ConciergeRetrosNow();
            var notes = _store.NotesNow();
            var notesLimit = _store.NotesLimit();
            var lessonsLimit = _store.LessonsLimit();
            var built = ConciergePrompt.BuildTurn(await tools.TeamListAsync(ct), focus, notes.Text, _store.Messages(id), _clock.GetLocalNow(),
                review: text is null, pending: Actions?.PendingIn(id), carriesOn: carriesOn,
                waiting: Approvals?.PendingIn(id).Select(e => (e.Id, e.Tool, e.Plan)).ToList(), lessons: lessons.Body, retro: retro, notesLimit: notesLimit, lessonsLimit: lessonsLimit,
                compact: compact, plan: _plans.InPrompt(id) is { } shown ? ConciergePlans.ForPrompt(shown, byPerson, runsPlan: plan is not null) : null, runsPlan: plan is not null);
            if (compact) _lastCompaction = (notes.Version, _clock.GetUtcNow());
            else if (built.NeedsCompaction && CompactionAllowed(notes.Version)) _compactDue[id] = 0;
            // A turn whose prompt carries the notes (the lessons) whole may write them; one that saw only part must read them first.
            tools.NotesSeen = built.NotesWhole ? notes.Version : null;
            tools.LessonsSeen = built.LessonsWhole ? lessons.Version : null;
            var prompt = built.Text;
            Publish(TurnJson(turn, "running", null));
            _ = Task.Run(() => RunTurnAsync(turn, prompt, tools, carriesOn, plan?.Id));
        }
        catch
        {
            if (plan is not null) _plans.TakeBackOffer(plan.Id);
            _turns.TryRemove(id, out _);
            throw;
        }
    }

    // ---------------------------------------------------------------- keeping tabs (between turns)

    /// <summary>Runs <see cref="TickAsync"/> every <see cref="WatchEvery"/> until <paramref name="ct"/> is cancelled.</summary>
    public async Task WatchAsync(CancellationToken ct)
    {
        _closing = ct;
        using var timer = new PeriodicTimer(WatchEvery, _clock);
        try
        {
            do
            {
                try
                {
                    await TickAsync(ct);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Logs.Diag.Warning("concierge", $"concierge: watching failed this time: {e.GetType().Name}: {e.Message}",
                        ("check", "watches and due review turns"), ("exception", e.GetType().Name));
                }
            }
            while (await timer.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException)
        {
            // the core is stopping
        }
    }

    /// <summary>Posts what the watches and the plans were waiting for, then starts the turns that are due.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        _plans.Start();
        // The plans read no further than the watches have: an event is posted by the one or the other, never by both.
        var upTo = _plans.AnyActive ? await _bus.MaxSeqAsync(ct) : 0;
        foreach (var hit in await _watcher.PollAsync(ct))
        {
            _events.Publish(UpdateEvent, new JsonObject
            {
                ["conversationId"] = hit.ConversationId,
                ["message"] = MessageJson(hit.Message),
                ["unread"] = _store.Get(hit.ConversationId)?.Unread ?? 0,
            });
            // What happens in the deliverable the chat's plan waits for gives one turn, and the plan says when.
            if (hit.FollowUp && hit.Deliverable is { } about && _plans.AwaitedIn(hit.ConversationId) == about) continue;
            if (hit.FollowUp) _followUps[hit.ConversationId] = new ElapsedWait(_clock, _followUpAfter); // settle: later updates push it back
        }
        foreach (var news in await _plans.PollAsync(_watcher, upTo, ct)) TurnFollows(news);
        // A due step is tried at every tick, also in a chat parked after a refusal: an agent that becomes ready starts it by itself.
        var dueSteps = _plans.ToOffer().ToHashSet();
        foreach (var id in dueSteps)
            if (!_turns.ContainsKey(id)) _followUps.TryAdd(id, new ElapsedWait(_clock, _followUpAfter));
        foreach (var id in _agentWaits.Keys)
            if (!dueSteps.Contains(id)) _agentWaits.TryRemove(id, out _);
        foreach (var (id, settle) in _followUps)
        {
            if (!settle.Over || _turns.ContainsKey(id)) continue;
            if (_store.Get(id) is not { } conversation)
            {
                _followUps.TryRemove(id, out _);
                continue;
            }
            try
            {
                await BeginTurnAsync(conversation, null, ct);
            }
            catch (RpcException e) when (e.Code is AgentDoesNotRun or AgentUnavailable && dueSteps.Contains(id))
            {
                // A plan's due step waits for an agent: tried again at every tick (its entry stays), said once after a while.
                SayAgentWait(id, e);
            }
            catch (RpcException e) when (e.Code == AgentDoesNotRun)
            {
                // Not tried again at every tick: the updates stay in the chat for the next turn on another agent.
                _followUps.TryRemove(id, out _);
                _planParked[id] = 0;
            }
            catch (RpcException)
            {
                // a turn started in between: it sees the updates; nothing to review separately
            }
        }
    }

    /// <summary>How long a plan's due step may wait for an agent before the chat is told.</summary>
    public static readonly TimeSpan AgentWaitSaysAfter = TimeSpan.FromMinutes(5);

    /// <summary>A due step that was refused for want of an agent since <see cref="Since"/>; <see cref="Said"/> once the chat was told.</summary>
    private sealed class AgentWait(DateTimeOffset since)
    {
        public DateTimeOffset Since { get; } = since;
        public bool Said { get; set; }
    }

    private readonly ConcurrentDictionary<string, AgentWait> _agentWaits = new();

    /// <summary>
    /// The due step of the chat's plan was refused for want of an agent. After <see cref="AgentWaitSaysAfter"/> the chat is told,
    /// once for this wait (also over a restart: the Update is its own record, and a turn ends the wait).
    /// </summary>
    private void SayAgentWait(string id, RpcException refusal)
    {
        var now = _clock.GetUtcNow();
        var wait = _agentWaits.GetOrAdd(id, _ => new AgentWait(now));
        if (wait.Said || now - wait.Since < AgentWaitSaysAfter) return;
        wait.Said = true;
        if (_plans.AgentWaitSaid(id)) return;
        if (_plans.SayAgentWait(id, refusal.Message, notRunning: refusal.Code == AgentDoesNotRun) is not { } messageId) return;
        PublishUpdate(id, messageId);
        Logs.Diag.Warning("concierge", $"concierge: a plan's due step waits for an agent: {refusal.Message}",
            ("check", "plan step waits for an agent"), ("code", refusal.Code));
    }

    /// <summary>Something happened to what the chat's plan waits for: one turn follows, once its updates have settled.</summary>
    private void TurnFollows(PlanNews news)
    {
        if (news.CarryOn) _carryOn[news.ConversationId] = 0;
        _followUps[news.ConversationId] = new ElapsedWait(_clock, _followUpAfter);
    }

    /// <summary>
    /// A host task's result, for a run the Concierge or a companion client asked for: posted as an Update in the chat it was
    /// asked from (the same path as a watched deliverable's), or, for a companion client, nowhere (it checks host_task_status).
    /// False when the run was an agent's: the caller wakes the agent instead. One Update at the end, none while it runs.
    /// The Concierge then gets a turn in that chat to say what the result means and carry on with what the person asked
    /// for (<see cref="ConciergeTurn.CarriesOn"/>); an answer of "Don't allow" is only posted.
    /// </summary>
    /// <summary>
    /// The requests for the person's click that this service's chats make: an approved one runs here, in its chat, and its
    /// outcome is posted there.
    /// </summary>
    public ConciergeApprovals? Approvals { get; private set; }

    /// <summary>Takes the requests: the actions make them, an approval runs through <see cref="RunApprovedAsync"/>, the end is posted in the chat.</summary>
    public void Attach(ConciergeApprovals approvals)
    {
        Approvals = approvals;
        if (Actions is { } actions) actions.Approvals = approvals;
        approvals.Run = RunApprovedAsync;
        approvals.Finished = PostApprovalUpdate;
    }

    /// <summary>
    /// The call the person approved in the window, run as their own: the same tools as a turn of that chat which they
    /// started at this computer, allowed exactly the approved tool for the list they were shown.
    /// </summary>
    private async Task<(string Text, bool IsError)> RunApprovedAsync(ConciergeApprovals.Entry entry, string approver, CancellationToken ct)
    {
        if (_store.Get(entry.ConversationId) is not { } conversation) return ("the chat that asked for this was deleted; nothing was done", true);
        var focus = await TeamNameAsync(conversation.TeamId, ct);
        Task<(string Text, bool IsError)> CallAsync(JsonObject args, PlanCall? step, CancellationToken token)
        {
            var scope = new ConciergeTurn(entry.ConversationId, byPerson: true, remote: false) { Approved = (entry.Tool, entry.Key), Step = step };
            var tools = new ConciergeTools(_bus, _store, _ui, () => focus, entry.ConversationId, _clock, Actions?.ForTurn(scope), remote: false, scope);
            return tools.CallToolAsync(entry.Tool, args, token);
        }
        // A request a plan's step raised belongs to the plan: it runs once, while the plan is active, and its outcome is the step's.
        if (_plans.StepOfRequest(entry.ConversationId, entry.Id) is var (plan, step))
        {
            entry.PlanId = plan.Id;
            return await _plans.ApprovedAsync(plan, step, (call, args) => CallAsync(args, call, CancellationToken.None), ct);
        }
        return await CallAsync(entry.Args.DeepClone().AsObject(), null, ct);
    }

    /// <summary>A plan ended while a step of it waited for the person: its request no longer waits.</summary>
    private void WithdrawRequest(PlanStepRow step)
    {
        if (step.Request is not { } request) return;
        if (long.TryParse(request, out var ask)) Actions?.HostTasks?.Service.WithdrawAsk(ask, "the plan it belonged to ended");
        else Approvals?.Drop(request);
    }

    /// <summary>
    /// How a request for approval ended, as an Update in the chat that asked. The Concierge then gets a turn there to say
    /// what it means and carry on with what the person asked for; an answer of "Don't approve", and a list that moved on
    /// (a new request waits), are only posted.
    /// </summary>
    private void PostApprovalUpdate(ConciergeApprovals.Entry entry)
    {
        var conversationId = entry.ConversationId;
        if (_store.Get(conversationId) is null) return; // the chat was deleted meanwhile: nobody to tell
        var (kind, text) = ApprovalUpdate(entry);
        var id = _store.AddUpdate(conversationId, text, entry.Team ?? "", kind, null);
        _events.Publish(UpdateEvent, new JsonObject
        {
            ["conversationId"] = conversationId,
            ["message"] = MessageJson(_store.Message(id)!),
            ["unread"] = _store.Get(conversationId)?.Unread ?? 0,
        });
        if (entry.State is ConciergeApprovals.State.Failed or ConciergeApprovals.State.Changed) _eventful[conversationId] = false;
        else if (entry.State == ConciergeApprovals.State.Done && _eventful.ContainsKey(conversationId)) _eventful[conversationId] = true;
        if (entry.State == ConciergeApprovals.State.Denied) _plans.NotApproved(conversationId, entry.Id);
        if (entry.State is ConciergeApprovals.State.Done or ConciergeApprovals.State.Failed)
        {
            // After a plan's own step only its failure is carried on from: what was agreed is the plan, and it has ended.
            if (entry.PlanId is not { } planId || (entry.State == ConciergeApprovals.State.Failed && _plans.Get(planId) is { State: "failed" }))
                _carryOn[conversationId] = 0;
            _followUps[conversationId] = new ElapsedWait(_clock, _followUpAfter);
        }
    }

    /// <summary>The Update's kind and text for a request that ended.</summary>
    public static (string Kind, string Text) ApprovalUpdate(ConciergeApprovals.Entry entry)
    {
        var head = entry.Team is { Length: > 0 } team ? $"**{team}** · {entry.Tool}" : entry.Tool;
        var result = (entry.Result ?? "").Trim();
        if (result.Length > 4000) result = result[..4000] + " …(clipped)";
        return entry.State switch
        {
            ConciergeApprovals.State.Done => ("done", $"{head}: approved by the person in the app, and done\n\n```\n{result}\n```"),
            ConciergeApprovals.State.Failed => ("failed", $"{head}: approved by the person in the app, and it failed\n\n```\n{result}\n```"),
            ConciergeApprovals.State.Denied => ("blocked", $"{head}: the person chose Don't approve; nothing was done"),
            _ => ("blocked", $"{head}: {result}"),
        };
    }

    public bool TryPostTaskUpdate(Tasks.TaskWake wake, string team)
    {
        if (ConciergeHostTasks.IsCompanion(wake.Member)) return true;
        if (ConciergeHostTasks.ConversationOf(wake.Member) is not { } conversationId) return false;
        // A notice on the way (queued, or a queued run started) is no result: the chat gets its Update when the run is over.
        if (wake.Progress) return true;
        if (_store.Get(conversationId) is null) return true; // the chat was deleted meanwhile: nobody to tell
        var (kind, text) = ConciergeHostTasks.UpdateFor(wake, team);
        var id = _store.AddUpdate(conversationId, text, team, kind, null);
        _events.Publish(UpdateEvent, new JsonObject
        {
            ["conversationId"] = conversationId,
            ["message"] = MessageJson(_store.Message(id)!),
            ["unread"] = _store.Get(conversationId)?.Unread ?? 0,
        });
        // A result that is not a success cost time; a success after one is where a plan may end (the newest result decides).
        if (kind != "done") _eventful[conversationId] = false;
        else if (_eventful.ContainsKey(conversationId)) _eventful[conversationId] = true;
        // The run (or the answer) of a plan's step is the plan's: it says which turn follows, once, here or at the tick before.
        if (_plans.Follow(conversationId) is { } news)
        {
            TurnFollows(news);
            return true;
        }
        var ofPlan = wake.Run is { } run ? _plans.TookRun(conversationId, run.Id) : null;
        if (ofPlan == true) return true;
        if (!wake.Declined)
        {
            // The run of a plan that ended before it (the person stopped it): the result is reviewed, nothing more is run.
            if (ofPlan is null) _carryOn[conversationId] = 0;
            _followUps[conversationId] = new ElapsedWait(_clock, _followUpAfter);
        }
        return true;
    }

    /// <summary>
    /// An Update the app itself has for the person about a team (a deliverable's expiry warning): posted once, in the newest chat
    /// about that team, else the newest chat. False when there is no chat at all (Needs you still shows it).
    /// </summary>
    public bool PostAppUpdate(long teamId, string team, string text, string kind)
    {
        var chats = _store.List();
        if ((chats.FirstOrDefault(c => c.TeamId == teamId) ?? chats.FirstOrDefault()) is not { } chat) return false;
        var id = _store.AddUpdate(chat.Id, text, team, kind, null);
        _events.Publish(UpdateEvent, new JsonObject
        {
            ["conversationId"] = chat.Id,
            ["message"] = MessageJson(_store.Message(id)!),
            ["unread"] = _store.Get(chat.Id)?.Unread ?? 0,
        });
        return true;
    }

    /// <summary>
    /// A question an agent just raised: posted once as an Update. When an active watch covers it (its deliverable, or its
    /// team) the watcher posts it at its next poll, so nothing is posted here; otherwise it goes in the newest chat about
    /// the team, else the newest chat (<see cref="PostAppUpdate"/>). False when nothing was posted here.
    /// </summary>
    public bool PostDecisionUpdate(Yawble.Core.Bus.RaisedDecision d)
    {
        var q = d.Question;
        if (_store.ActiveWatches().Any(w => w.SinceSeq < q.Seq && (w.Deliverable is { } wf
                ? wf == q.CorrelationId
                : string.Equals(w.Team, d.Team, StringComparison.OrdinalIgnoreCase))))
            return false;
        // A plan that waits for its deliverable posts it in its own chat.
        if (_plans.AwaitedAnywhere(q.CorrelationId)) return false;
        return ConciergeWatcher.Describe(q, d.Team) is { } update && PostAppUpdate(d.TeamId, d.Team, update.Text, update.Kind);
    }

    private JsonNode Read(string id)
    {
        _store.MarkRead(id);
        return new JsonObject { ["unread"] = 0 };
    }

    private bool EndWatch(string conversationId, long watchId) =>
        _store.Watch(watchId) is { } w && w.ConversationId == conversationId && _store.EndWatch(watchId, "cancelled");

    private JsonNode SetWatch(string conversationId, long watchId, bool followUp)
    {
        if (_store.Watch(watchId) is not { State: "active" } w || w.ConversationId != conversationId)
            throw new RpcException("no_such_watch", "that watch has ended");
        _store.SetWatchFollowUp(watchId, followUp);
        return WatchJson(_store.Watch(watchId)!);
    }

    private static long WatchId(RpcArgs p) =>
        p["watchId"] is JsonValue v && v.TryGetValue<long>(out var id) ? id : throw new RpcException("bad_params", "watchId is required");

    private static long PlanId(RpcArgs p) => p.OptLong("planId") ?? throw new RpcException("bad_params", "planId is required");

    /// <summary>
    /// Whether a turn that carried on was the end of a plan worth looking back on: it asked for no further program, the
    /// newest result was a success, and something cost time on the way. Asked once: what cost time is then forgotten.
    /// </summary>
    private bool PlanEndedEventfully(string conversationId, ConciergeTools tools) =>
        !tools.AskedForProgram && _eventful.TryGetValue(conversationId, out var endedWell) && endedWell && _eventful.TryRemove(conversationId, out _);

    private async Task RunTurnAsync(Turn turn, string prompt, ConciergeTools tools, bool carriesOn = false, long? plan = null)
    {
        var agent = turn.Agent;
        var member = new LaunchMember(0, Team, MemberOf(turn.ConversationId), agent.Cli, Model: turn.Model, Agent: agent.RecordedAgent, Custom: agent.Argv, AgentModel: agent.Custom ? agent.DefaultModel : null);
        string state, text;
        string? error = null, runKey = null;
        try
        {
            var outcome = await _launch(new LaunchRequest(Team, member.Name, RunKind.Headless, prompt, null, Subject: member, Tools: tools), CancellationToken.None);
            runKey = outcome.RunKey;
            turn.Output.Complete();
            text = turn.Output.Text;
            (state, error) = outcome.End switch
            {
                RunEnd.Completed when turn.Output.Error is { } e => ("failed", e),
                RunEnd.Completed when text.Length == 0 => ("failed", "the agent gave no answer"),
                RunEnd.Completed => ("done", null),
                RunEnd.Stopped => ("stopped", null),
                _ => ("failed", outcome.Reason ?? RunEnds.Code(outcome.End)),
            };
            if (turn.StopRequested && state != "done") (state, error) = ("stopped", null);
        }
        catch (Exception e)
        {
            text = turn.Output.Text;
            state = "failed";
            error = e.Message;
        }
        try
        {
            _store.AddMessage(turn.ConversationId, "assistant", text, state, error, turn.Output.Tools, turn.Cli, runKey);
        }
        finally
        {
            try
            {
                // A turn the app's closing cut off did not decide anything: its step is offered again at the next start.
                if (plan is { } offered && (state == "done" || !_closing.IsCancellationRequested)) _plans.TurnOver(offered);
            }
            finally
            {
                _turns.TryRemove(turn.ConversationId, out _);
                Publish(TurnJson(turn, state, error, text));
            }
        }
        if (carriesOn && state != "stopped" && PlanEndedEventfully(turn.ConversationId, tools))
        {
            _retroDue[turn.ConversationId] = 0;
            _followUps[turn.ConversationId] = new ElapsedWait(_clock, _followUpAfter);
        }
        // A retrospective that stood back for the plan's turn follows it.
        if (plan is not null && _retroDue.ContainsKey(turn.ConversationId)) _followUps.TryAdd(turn.ConversationId, new ElapsedWait(_clock, _followUpAfter));
        // Notes the prompt found too long: a compaction turn follows (stopped by the person: not now).
        if (state == "stopped") _compactDue.TryRemove(turn.ConversationId, out _);
        else if (_compactDue.ContainsKey(turn.ConversationId)) _followUps.TryAdd(turn.ConversationId, new ElapsedWait(_clock, _followUpAfter));
    }

    /// <summary>A compaction turn may start: none yet, or the notes changed since the last one and <see cref="CompactEvery"/> passed.</summary>
    private bool CompactionAllowed(int notesVersion) =>
        _lastCompaction is not { } last || (last.NotesVersion != notesVersion && _clock.GetUtcNow() - last.At >= CompactEvery);

    /// <summary>Streams a turn's output into its pushes: the launcher adds the run before its output starts.</summary>
    private void Attach(LiveRun run)
    {
        if (run.Team != Team) return;
        if (_generating.TryGetValue(run.Member, out var names))
        {
            run.Output.Data += data => names.Write(data);
            return;
        }
        var turn = _turns.Values.FirstOrDefault(t => MemberOf(t.ConversationId) == run.Member);
        if (turn is null) return;
        run.Output.Data += data =>
        {
            turn.Output.Write(data);
            var now = _clock.GetTimestamp();
            if (_clock.GetElapsedTime(Interlocked.Read(ref turn.LastPush), now) < PushEvery) return;
            Interlocked.Exchange(ref turn.LastPush, now);
            Publish(TurnJson(turn, "running", null));
        };
    }

    private bool Stop(string id)
    {
        if (!_turns.TryGetValue(id, out var turn)) return false;
        turn.StopRequested = true;
        return _registry.Stop(Team, MemberOf(id));
    }

    private JsonObject TurnJson(Turn turn, string state, string? error, string? text = null) => new()
    {
        ["conversationId"] = turn.ConversationId,
        ["state"] = state,
        ["text"] = text ?? turn.Output.Text,
        ["tools"] = JsonSerializer.SerializeToNode(turn.Output.Tools, Json),
        ["error"] = error,
    };

    private void Publish(JsonObject e) => _events.Publish(TurnEvent, e);

    // ---------------------------------------------------------------- managing conversations

    private async Task<JsonNode?> RenameAsync(string id, string title, CancellationToken ct)
    {
        title = title.Trim();
        if (title.Length is 0 or > 120) throw new RpcException("bad_params", "a title needs 1 to 120 characters");
        _store.Rename(id, title);
        return await SummaryAsync(_store.Get(id) ?? throw new RpcException("no_such_conversation", "that conversation is gone"), ct);
    }

    private async Task<JsonNode?> SetTeamAsync(string id, long? teamId, CancellationToken ct)
    {
        _store.SetTeam(id, teamId);
        return await SummaryAsync(_store.Get(id) ?? throw new RpcException("no_such_conversation", "that conversation is gone"), ct);
    }

    private bool Delete(string id)
    {
        if (_turns.ContainsKey(id)) throw new RpcException("busy", "stop the Concierge's answer in this chat first");
        // Its plan ends first, as with Stop plan: the request a step waits on is taken back, and a click from now on runs nothing.
        if (_plans.Active(id) is { } plan) _plans.Stop(id, plan.Id);
        _followUps.TryRemove(id, out _);
        _carryOn.TryRemove(id, out _);
        _carriedOn.TryRemove(id, out _);
        _eventful.TryRemove(id, out _);
        _retroDue.TryRemove(id, out _);
        _compactDue.TryRemove(id, out _);
        _planParked.TryRemove(id, out _);
        Approvals?.Forget(id);
        _remote.TryRemove(id, out _);
        var title = _store.Get(id)?.Title;
        var gone = _store.Delete(id);
        if (gone && Deletions is { } record)
        {
            var actor = Provenance.Actor.Current ?? Provenance.Actor.Window;
            // The record is written to its file before the first wait, so a restart right after still sends it.
            _ = record.RecordAsync(id, title, actor.User ?? actor.Via, actor.Via);
        }
        return gone;
    }

    /// <summary>Records each deleted chat (cloud activity log when attached, a local audit line otherwise); set by the host.</summary>
    public ChatDeletionRecorder? Deletions { get; set; }

    private static string Id(RpcArgs p) => p.Filled("id");

    private static long? TeamId(RpcArgs p) =>
        p["teamId"] is JsonValue v && v.TryGetValue<long>(out var id) ? id : null;
}
