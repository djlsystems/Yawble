using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Concierge;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Ui;

namespace Yawble.Core.Scripts;

/// <summary>
/// The code concierge: a chat beside the designer's editor, scoped to one script, with an agent the person picks, that
/// builds, fixes and improves the script by editing its files.
/// <para>
/// A turn is ONE headless run of the agent's CLI through the same launcher as every run, as a member of the Concierge's
/// pseudo-team ("s-&lt;script id&gt;"), under the Concierge's policy. It has exactly one Yawble tool, served over the run's
/// own bus endpoint (<see cref="ScriptCodeTools"/>): a Test run of the files it is editing, as the team the designer
/// runs the script as; refused for a script no team uses. The run never has the script's folder: the app copies the working files into that member's own folder (the run's working directory)
/// before the turn, and after it writes back only what the agent changed, each file through the script's path rules
/// (<see cref="ScriptWorkingCopy.Apply"/>). So a turn can reach no other script, no team's folder and no .git, and what
/// it wrote runs on a trigger only once the person saves it.
/// </para>
/// <para>
/// The working files as they were just before a turn's changes landed are kept beside the scripts
/// (<see cref="ScriptFolders.CodeFolderOf"/>), not in the script's versions: Undo puts them back, for the latest turn
/// only and not once the person saved since. One turn per script at a time; while it runs the script's files are not
/// changed by anyone else through the designer.
/// </para>
/// </summary>
public sealed class ScriptCodeConcierge
{
    public const string TurnEvent = "scripts.codeTurn";
    public static readonly TimeSpan PushEvery = TimeSpan.FromMilliseconds(250);

    /// <summary>In the pseudo-member's home folder: the scripts skill and the last run's output, for the run to read.</summary>
    public const string ContextFolder = "code-concierge";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly ScriptStore _scripts;
    private readonly ScriptCodeStore _store;
    private readonly ScriptFolders _folders;
    private readonly Func<LaunchRequest, CancellationToken, Task<LaunchOutcome>> _launch;
    private readonly RunRegistry _registry;
    private readonly AppEvents? _events;
    private readonly Func<string, string>? _memberRoot;
    private readonly Func<CancellationToken, Task<string>> _defaultAgent;
    private readonly Func<string> _skill;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<long, Turn> _turns = new();

    /// <summary>Resolves an agent: a built-in's id or a custom agent's name (null: built-ins only).</summary>
    public IAgentResolver? AgentResolver { get; set; }

    /// <summary>
    /// Why Yawble Agent cannot run now (this computer not linked to Yawble Cloud, or not signed in there): one sentence, or null.
    /// Set by the app; a turn or a reply on Yawble Agent (or a custom agent on it) is refused "unavailable" with it.
    /// </summary>
    public Func<string?>? YawbleAgentNotReady { get; set; }

    private static void RefuseAgentThatDoesNotRun(ResolvedAgent agent)
    {
        if (Policy.AgentClis.RunRefusal(agent.Cli) is { } notice) throw new RpcException("not_offered", notice);
    }

    private void RefuseYawbleAgentNotReady(ResolvedAgent agent)
    {
        if (agent.Cli == Policy.AgentCli.YawbleAgent && YawbleAgentNotReady?.Invoke() is { } sentence) throw new RpcException("unavailable", sentence);
    }

    /// <summary>
    /// A script's going Debug run (by the script's id): a turn that starts while it is paused is told where, and reads
    /// its call stack and values from a file. Null: turns are told of no paused run.
    /// </summary>
    public Func<long, ScriptDebugSession?>? DebugOf { get; set; }

    /// <summary>The script runner, for a turn's Test run of its copy; null: turns have no tool (their bus endpoint answers that there is none).</summary>
    public ScriptRunner? Runner { get; set; }

    /// <summary>How long a turn's script_test_run waits for the run it started before it answers "still going".</summary>
    public TimeSpan TestRunWait { get; init; } = TimeSpan.FromMinutes(3);

    private sealed class Turn(long scriptId, string cli, string? model, string member, ConciergeOutput output)
    {
        public long ScriptId { get; } = scriptId;
        public string Cli { get; } = cli;

        /// <summary>The model picked for the script when the turn began; null: the agent's default.</summary>
        public string? Model { get; } = model;
        public string Member { get; } = member;
        public ConciergeOutput Output { get; } = output;
        public volatile bool StopRequested;
        public long LastPush;
    }

    /// <param name="memberRoot">The folder of a member of the Concierge's pseudo-team, by its name; null: agents have no folders here.</param>
    /// <param name="defaultAgent">The agent a script's chat starts on (the Concierge's default).</param>
    /// <param name="skill">The scripts skill's text as it is now.</param>
    public ScriptCodeConcierge(ScriptStore scripts, ScriptCodeStore store, ScriptFolders folders,
        Func<LaunchRequest, CancellationToken, Task<LaunchOutcome>> launch, RunRegistry registry, AppEvents? events,
        Func<string, string>? memberRoot, Func<CancellationToken, Task<string>> defaultAgent, Func<string> skill, TimeProvider? clock = null)
    {
        _scripts = scripts;
        _store = store;
        _folders = folders;
        _launch = launch;
        _registry = registry;
        _events = events;
        _memberRoot = memberRoot;
        _defaultAgent = defaultAgent;
        _skill = skill;
        _clock = clock ?? TimeProvider.System;
        _registry.Added += Attach;
    }

    /// <summary>The script's member of the Concierge's pseudo-team: its own sandbox folder.</summary>
    public static string MemberOf(long scriptId) => "s-" + scriptId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Whether a turn runs on the script: its files are the turn's until it ends.</summary>
    public bool IsWorking(long scriptId) => _turns.ContainsKey(scriptId);

    /// <summary>Whether any script's chat is answering now.</summary>
    public bool AnyWorking => !_turns.IsEmpty;

    // ---------------------------------------------------------------- reading

    /// <summary>The script's chat: the agent and the model picked for it ("": the agent's default), its messages, and the turn that runs (or null).</summary>
    public async Task<JsonObject> ChatAsync(ScriptRow script, CancellationToken ct) => new()
    {
        ["scriptId"] = script.Id,
        ["agent"] = await AgentAsync(script, ct),
        ["model"] = ModelOf(script),
        ["messages"] = new JsonArray([.. _store.Messages(script.Id).Select(m => (JsonNode?)MessageJson(m))]),
        ["turn"] = _turns.TryGetValue(script.Id, out var turn) ? TurnJson(turn, "running", null) : null,
    };

    /// <summary>The agent picked for the script when it still resolves, else the default.</summary>
    private async Task<string> AgentAsync(ScriptRow script, CancellationToken ct) =>
        _store.Agent(script.Id) is { Length: > 0 } picked && AgentResolver.Canonical(picked) is { } agent ? agent : await _defaultAgent(ct);

    /// <summary>The model picked for the script, while the agent it was picked for is still the script's; "" otherwise (the agent's default).</summary>
    private string ModelOf(ScriptRow script) =>
        _store.Agent(script.Id) is { Length: > 0 } picked && AgentResolver.Canonical(picked) is not null ? _store.Model(script.Id) ?? "" : "";

    /// <summary>
    /// Picks the agent of the script's chat and, with <paramref name="model"/>, that agent's model ("" is its default).
    /// Without a model, another agent starts on its default model and the same agent keeps the model it has. The
    /// next turn runs with what is picked; a turn that runs is not changed.
    /// </summary>
    public async Task<JsonObject> SetAgentAsync(ScriptRow script, string cli, string? model, CancellationToken ct)
    {
        var agent = AgentResolver.Canonical(cli) ?? throw new RpcException("bad_params", $"no agent named '{cli}'");
        if (model is not null)
        {
            model = model.Trim();
            if (model.Length > 0 && !Agents.AgentModels.IsValidModel(model))
                throw new RpcException("bad_params", "a model name is letters, digits and . _ : / @ - only, at most 128 characters");
        }
        Pick(script, agent, await AgentAsync(script, ct));
        if (model is not null) _store.SetModel(script.Id, model);
        return new JsonObject { ["agent"] = agent, ["model"] = ModelOf(script) };
    }

    /// <summary>Keeps the agent picked. The model stays only when it is the agent the script already has.</summary>
    private void Pick(ScriptRow script, string agent, string current) =>
        _store.SetAgent(script.Id, agent, keepModel: string.Equals(agent, current, StringComparison.Ordinal) && _store.Agent(script.Id) is { Length: > 0 });

    private static JsonObject MessageJson(ScriptCodeMessage m) => new()
    {
        ["id"] = m.Id, ["role"] = m.Role, ["text"] = m.Text, ["at"] = m.At, ["state"] = m.State, ["error"] = m.Error, ["cli"] = m.Cli,
        ["tools"] = JsonSerializer.SerializeToNode(m.Tools, Json),
        ["changes"] = m.Changes is null ? null : ChangesJson(m.Changes),
        ["undo"] = m.Undo,
    };

    private static JsonObject ChangesJson(ScriptChanges c) => new()
    {
        ["added"] = Paths(c.Added), ["changed"] = Paths(c.Changed), ["deleted"] = Paths(c.Deleted),
        ["leftOut"] = new JsonArray([.. c.LeftOut.Select(x => (JsonNode?)new JsonObject { ["path"] = x.Path, ["why"] = x.Why })]),
    };

    private static JsonArray Paths(IEnumerable<string> paths) => new([.. paths.Select(p => (JsonNode?)JsonValue.Create(p))]);

    // ---------------------------------------------------------------- a turn

    /// <summary>
    /// The person's message starts a turn: the working files are copied for the agent, and its run starts. Returns once
    /// the turn runs; its reply streams as <see cref="TurnEvent"/> pushes.
    /// </summary>
    /// <param name="runAs">The team the designer runs the script as ("Run as"): the turn is told that team's names and its last run; null for a script no team uses.</param>
    public async Task<JsonObject> SendAsync(ScriptRow script, string text, string? cli, ScriptUse? runAs, CancellationToken ct)
    {
        text = text.Trim();
        if (text.Length == 0) throw new RpcException("empty", "write a message");
        if (text.Length > 20_000) throw new RpcException("too_long", "a message is at most 20,000 characters");
        var memberRoot = _memberRoot ?? throw new RpcException("unavailable", "agents cannot run on this computer");
        if (cli is not null) cli = AgentResolver.Canonical(cli) ?? throw new RpcException("bad_params", $"no agent named '{cli}'");
        var current = await AgentAsync(script, ct);
        var agentName = cli ?? current;
        var agent = AgentResolver.Resolve(agentName);
        RefuseAgentThatDoesNotRun(agent); // before the pick is kept
        if (cli is not null) Pick(script, cli, current);
        RefuseYawbleAgentNotReady(agent);
        var turn = new Turn(script.Id, agentName, ModelOf(script) is { Length: > 0 } picked ? picked : null, MemberOf(script.Id), new ConciergeOutput(agent.Cli));
        if (!_turns.TryAdd(script.Id, turn)) throw new RpcException("busy", "the script's own Concierge is still working on it: wait, or stop it");
        try
        {
            // The files as they are now, kept as the base of this turn's changes, and the agent's own copy of them.
            var root = memberRoot(turn.Member);
            var before = Path.Combine(_folders.CodeFolderOf(script.Key), "before");
            var copy = Path.Combine(root, "repo");
            _folders.CopyWorkingFiles(script.Key, before);
            ScriptWorkingCopy.Empty(copy);
            ScriptWorkingCopy.CopyTree(before, copy);

            // The agent writes its home: what the turn is given there is written through no link it left.
            var home = Path.Combine(root, "home");
            var context = Path.Combine(home, ContextFolder);
            ScriptWorkingCopy.Empty(context);
            var skillPath = Path.Combine(context, "scripts-skill.md");
            Ops.HostWrites.WriteAllText(home, skillPath, _skill());
            var last = (runAs is null ? _scripts.RunsOfScript(script.Id, 20) : _scripts.Runs(runAs.Id, 20))
                .FirstOrDefault(r => r.Working && r.Status != ScriptRunStatus.Running);
            string? lastRun = null, lastRunPath = null;
            if (last is not null)
            {
                lastRun = $"Run {last.Id} ({(last.Test ? "a Test run" : "a run")} of the working files, as team {last.Team}): {last.Status}"
                    + (last.ExitCode is { } code ? $", exit code {code}" : "") + (last.Reason is { Length: > 0 } reason ? $". {reason}" : "");
                lastRunPath = Path.Combine(context, "last-run.txt");
                Ops.HostWrites.WriteAllText(home, lastRunPath, $"{lastRun}\n\n{_scripts.Run(last.Id)?.Log ?? last.Log}");
            }

            // The script's Debug run, when it is paused: where, and its call stack and values as they are now.
            string? paused = null, pausedPath = null;
            if (DebugOf?.Invoke(script.Id) is { Paused: { } pause } session)
            {
                paused = ScriptDebugText.Place(session, pause);
                try
                {
                    var read = await ScriptDebugText.PausedAsync(session, pause, frame: null, open: null, ct);
                    pausedPath = Path.Combine(context, "paused-run.txt");
                    Ops.HostWrites.WriteAllText(home, pausedPath, read + "\n");
                }
                catch (ScriptProblem) { pausedPath = null; } // the run went on meanwhile: the place alone is told
            }

            _store.ClearUndo(script.Id);
            _store.AddUser(script.Id, text);
            var prompt = ScriptCodePrompt.Build(script, runAs?.Team, [.. _scripts.UsesOf(script.Id).Select(u => u.Team)],
                runAs is null ? new ScriptTeamNames([], [], []) : _store.TeamNames(runAs.TeamId), skillPath, lastRun, lastRunPath, _store.Messages(script.Id), paused, pausedPath);
            Publish(TurnJson(turn, "running", null));
            _ = Task.Run(() => RunTurnAsync(turn, script, runAs, agent, prompt, before, copy));
        }
        catch (Exception e)
        {
            _turns.TryRemove(script.Id, out _);
            if (e is IOException or UnauthorizedAccessException) throw new RpcException("failed", $"the script's files could not be copied for the turn: {e.Message}");
            throw;
        }
        return new JsonObject { ["started"] = true, ["agent"] = agentName };
    }

    private async Task RunTurnAsync(Turn turn, ScriptRow script, ScriptUse? runAs, ResolvedAgent agent, string prompt, string before, string copy)
    {
        // The model picked for the script goes the way a team member's own model does; without one the agent's default applies.
        var member = new LaunchMember(0, ConciergeService.Team, turn.Member, agent.Cli, Model: turn.Model, Agent: agent.RecordedAgent, Custom: agent.Argv,
            AgentModel: agent.Custom ? agent.DefaultModel : null);
        string state, text;
        string? error = null;
        try
        {
            // No bus run: the run's gateway serves it the one tool of ScriptCodeTools (a Test run of its copy as the
            // "Run as" team) and nothing else, so it reaches no other script and acts on no team.
            IBusEndpoint tools = Runner is { } runner ? new ScriptCodeTools(_scripts, runner, script, runAs, copy, TestRunWait) : new NoBusEndpoint();
            var outcome = turn.StopRequested
                ? new LaunchOutcome("", RunEnd.Stopped, null, null, [])
                : await _launch(new LaunchRequest(ConciergeService.Team, member.Name, RunKind.Headless, prompt, null, Subject: member, Tools: tools),
                    CancellationToken.None);
            turn.Output.Complete();
            text = turn.Output.Text;
            (state, error) = outcome.End switch
            {
                RunEnd.Completed when turn.Output.Error is { } e => ("failed", e),
                RunEnd.Completed => ("done", null),
                RunEnd.Stopped => ("stopped", null),
                _ => ("failed", outcome.Reason ?? RunEnds.Code(outcome.End)),
            };
            if (turn.StopRequested && state != "done") (state, error) = ("stopped", null);
        }
        catch (Exception e)
        {
            text = turn.Output.Text;
            (state, error) = ("failed", e.Message);
        }

        // What the agent changed in its copy goes into the script, however the run ended: the person sees the list and can undo it.
        var changes = ScriptChanges.None;
        var undo = false;
        string? savedCommit = null;
        try
        {
            if (_scripts.Get(script.Id) is { } current)
            {
                savedCommit = current.SavedCommit;
                var kept = Path.Combine(_folders.CodeFolderOf(script.Key), "undo");
                _folders.CopyWorkingFiles(script.Key, kept);
                changes = ScriptWorkingCopy.Apply(_folders, script.Key, before, copy);
                undo = changes.Any;
                if (!undo) ScriptWorkingCopy.Remove(kept);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ScriptProblem)
        {
            (state, error) = ("failed", $"the turn's files could not be copied back: {e.Message}");
        }
        try
        {
            ScriptWorkingCopy.Remove(before);
            ScriptWorkingCopy.Remove(copy);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next turn empties them first */ }

        long? id = null;
        try
        {
            if (_scripts.Get(script.Id) is not null)
                id = _store.AddAssistant(script.Id, text, state, error, turn.Cli, turn.Output.Tools, changes, savedCommit, undo);
        }
        finally
        {
            _turns.TryRemove(script.Id, out _);
            var done = TurnJson(turn, state, error, text);
            if (id is { } message && _store.Message(message) is { } row) done["message"] = MessageJson(row);
            Publish(done);
        }
    }

    // ---------------------------------------------------------------- one reply, no tools

    private readonly ConcurrentDictionary<string, ConciergeOutput> _replies = new(StringComparer.Ordinal);

    /// <summary>The member a script's one-reply runs (its Explain words) go as: its own folder, never the chat's.</summary>
    public static string ReplyMemberOf(long scriptId) => "x-" + scriptId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// One headless run of the script's chat agent (and the model picked for it), with no Yawble tools and none of the
    /// script's files in its folder, which is deleted afterwards: the prompt is all it reads. Returns its reply text;
    /// throws <see cref="RpcException"/> when the run did not finish or failed. One at a time per script.
    /// </summary>
    public async Task<string> ReplyAsync(ScriptRow script, string prompt, CancellationToken ct)
    {
        var memberRoot = _memberRoot ?? throw new RpcException("unavailable", "agents cannot run on this computer");
        var cli = await AgentAsync(script, ct);
        var agent = AgentResolver.Resolve(cli);
        RefuseAgentThatDoesNotRun(agent);
        RefuseYawbleAgentNotReady(agent);
        var name = ReplyMemberOf(script.Id);
        var output = new ConciergeOutput(agent.Cli);
        if (!_replies.TryAdd(name, output)) throw new RpcException("busy", "an answer about this script is already being written");
        try
        {
            var member = new LaunchMember(0, ConciergeService.Team, name, agent.Cli, Model: ModelOf(script) is { Length: > 0 } model ? model : null,
                Agent: agent.RecordedAgent, Custom: agent.Argv, AgentModel: agent.Custom ? agent.DefaultModel : null);
            var outcome = await _launch(new LaunchRequest(ConciergeService.Team, name, RunKind.Headless, prompt, null, Subject: member, Tools: new NoBusEndpoint()), ct);
            output.Complete();
            if (outcome.End != RunEnd.Completed) throw new RpcException("failed", $"the {cli} run did not finish: {outcome.Reason ?? RunEnds.Code(outcome.End)}");
            if (output.Error is { } error) throw new RpcException("failed", $"the {cli} run failed: {error}");
            return output.Text;
        }
        finally
        {
            _replies.TryRemove(name, out _);
            try { ScriptWorkingCopy.Remove(memberRoot(name)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* an empty leftover folder; the next run of it starts afresh */ }
        }
    }

    /// <summary>Streams a turn's output into its pushes: the launcher adds the run before its output starts.</summary>
    private void Attach(LiveRun run)
    {
        if (run.Team != ConciergeService.Team) return;
        if (_replies.TryGetValue(run.Member, out var reply))
        {
            run.Output.Data += reply.Write;
            return;
        }
        var turn = _turns.Values.FirstOrDefault(t => t.Member == run.Member);
        if (turn is null) return;
        // Stop pressed while the run was still starting.
        if (turn.StopRequested) run.Stop();
        run.Output.Data += data =>
        {
            turn.Output.Write(data);
            var now = _clock.GetTimestamp();
            if (_clock.GetElapsedTime(Interlocked.Read(ref turn.LastPush), now) < PushEvery) return;
            Interlocked.Exchange(ref turn.LastPush, now);
            Publish(TurnJson(turn, "running", null));
        };
    }

    public bool Stop(long scriptId)
    {
        if (!_turns.TryGetValue(scriptId, out var turn)) return false;
        turn.StopRequested = true;
        _registry.Stop(ConciergeService.Team, turn.Member);
        return true;
    }

    private static JsonObject TurnJson(Turn turn, string state, string? error, string? text = null) => new()
    {
        ["scriptId"] = turn.ScriptId,
        ["state"] = state,
        ["text"] = text ?? turn.Output.Text,
        ["tools"] = JsonSerializer.SerializeToNode(turn.Output.Tools, Json),
        ["error"] = error,
        ["cli"] = turn.Cli,
    };

    private void Publish(JsonObject e) => _events?.Publish(TurnEvent, e);

    // ---------------------------------------------------------------- undo, and a deleted script

    /// <summary>
    /// Puts the working files back exactly as they were before the latest turn's changes landed. Refused for any other
    /// turn, while a turn runs, and once the person saved since (the saved versions are in History).
    /// </summary>
    public JsonObject Undo(ScriptRow script)
    {
        if (IsWorking(script.Id)) throw new RpcException("busy", "the script's own Concierge is still working on it: wait, or stop it");
        if (_store.LatestTurn(script.Id) is not { Undo: ScriptCodeMessage.UndoReady } last)
            throw new RpcException("refused", "there is no turn to undo: Undo is for the latest turn only");
        if (!string.Equals(script.SavedCommit, last.SavedCommit, StringComparison.Ordinal))
            throw new RpcException("refused", "you saved the script since that turn, so it is not undone here. History has the earlier versions: Restore one.");
        var kept = Path.Combine(_folders.CodeFolderOf(script.Key), "undo");
        _folders.PutBackWorkingFiles(script.Key, kept);
        _store.Undone(last.Id);
        ScriptWorkingCopy.Remove(kept);
        return new JsonObject { ["undone"] = true, ["message"] = MessageJson(_store.Message(last.Id)!) };
    }

    /// <summary>A script was deleted: its member's sandbox folder goes too (its chat goes with its row, its kept files with its folder).</summary>
    public void Forget(ScriptRow script)
    {
        if (_memberRoot is null) return;
        try { ScriptWorkingCopy.Remove(_memberRoot(MemberOf(script.Id))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* an empty leftover folder of a member nobody runs */ }
    }
}
