using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;

namespace Yawble.Core.Ui;

/// <summary>
/// Scripts over IPC (UiRpc hands every "scripts." method here): the list, a script's files, Save and its versions,
/// runs and their output. A script is changed, saved, run and stopped only by the person (the window, or a full-access
/// Cloud Link viewer): never by an agent, the Concierge, a trigger or a paired program. A Visitor may call the reads.
/// The Concierge's and a paired program's script tools call <see cref="WithThePersonsYes"/> for the person, each call after the person's yes to it.
/// </summary>
public sealed class ScriptsRpc
{
    public static readonly string[] Reads =
        ["scripts.list", "scripts.get", "scripts.read", "scripts.history", "scripts.runs", "scripts.runGet", "scripts.proposals"];

    public static readonly string[] Changes =
    [
        "scripts.create", "scripts.write", "scripts.renameFile", "scripts.deleteFile", "scripts.save", "scripts.restore", "scripts.run", "scripts.stop",
        "scripts.settings", "scripts.delete", "scripts.proposalAnswer",
    ];

    public const string OutputEvent = "scripts.output";
    public const string RunEvent = "scripts.runChanged";
    public const string ProposalsEvent = "scripts.proposalsChanged";

    public static bool Handles(string method) => method.StartsWith("scripts.", StringComparison.Ordinal);

    /// <summary>Whether a member is a script's member (its tile on the team's page is the script's).</summary>
    public bool IsScriptMember(long memberId) => _store.IsScriptMember(memberId);

    /// <summary>What a new script's main file holds.</summary>
    public const string StarterMain = """
        // What started this run is in `trigger`; `settings` are this script's settings; `saved` keeps values between runs.
        import { trigger, settings, saved, log, tell, output } from 'yawble';

        log('started by', trigger.kind);

        const runs = saved.get('runs', 0) + 1;
        await saved.set('runs', runs);
        log(`this is run ${runs}`);

        await output({ runs });

        """;

    private readonly BusEngine _bus;
    private readonly ScriptStore _store;
    private readonly ScriptFolders _folders;
    private readonly ScriptRunner _runner;
    private readonly Func<string, string, bool> _teamHasIntegration;
    private readonly ScriptProposals? _proposals;
    private readonly ScriptTools? _tools;
    private readonly AppEvents? _events;

    /// <param name="teamHasIntegration">Whether a team (by name) has an integration of a name: a Save refuses one it lacks.</param>
    public ScriptsRpc(BusEngine bus, ScriptStore store, ScriptFolders folders, ScriptRunner runner, AppEvents? events, Func<string, string, bool> teamHasIntegration)
        : this(bus, store, folders, runner, events, null, null, teamHasIntegration) { }

    /// <param name="proposals">The Managers' proposals of scripts; null: there are none to answer.</param>
    public ScriptsRpc(BusEngine bus, ScriptStore store, ScriptFolders folders, ScriptRunner runner, AppEvents? events, ScriptProposals? proposals, ScriptTools? tools,
        Func<string, string, bool> teamHasIntegration)
    {
        _proposals = proposals;
        _tools = tools;
        _events = events;
        if (tools is not null && events is not null) tools.Proposed += _ => events.Publish(ProposalsEvent, null);
        _bus = bus;
        _store = store;
        _folders = folders;
        _runner = runner;
        _teamHasIntegration = teamHasIntegration;
        if (events is not null)
        {
            runner.Output += (runId, text) => events.Publish(OutputEvent, new JsonObject { ["runId"] = runId, ["text"] = text });
            runner.RunChanged += runId => events.Publish(RunEvent, _store.Run(runId) is { } run ? RunJson(run, withLog: false) : new JsonObject { ["id"] = runId });
        }
    }

    public async Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct)
    {
        try
        {
            if (Changes.Contains(method)) PersonOnly(method);
            return method switch
            {
                "scripts.list" => new JsonArray([.. _store.List(OptLong(p, "teamId")).Select(s => (JsonNode?)ScriptJson(s))]),
                "scripts.get" => await GetAsync(Script(p), ct),
                "scripts.read" => Read(Script(p), Str(p, "path")),
                "scripts.history" => new JsonArray([.. (await _folders.HistoryAsync(Script(p).TeamId, Script(p).Key, 100, ct)).Select(v => (JsonNode?)new JsonObject
                    { ["commit"] = v.Commit, ["at"] = v.At, ["saverKind"] = v.SaverKind, ["who"] = v.Who, ["summary"] = v.Summary })]),
                "scripts.runs" => new JsonArray([.. _store.Runs(OptLong(p, "id"), (int)Math.Clamp(OptLong(p, "limit") ?? 50, 1, 500)).Select(r => (JsonNode?)RunJson(r, withLog: false))]),
                "scripts.runGet" => RunJson(_store.Run(Long(p, "runId")) ?? throw new RpcException("not_found", "there is no such run"), withLog: true),

                "scripts.create" => await CreateAsync(p, ct),
                "scripts.write" => Changed(s => _folders.Write(s.TeamId, s.Key, Str(p, "path"), p?["text"]?.GetValue<string>() ?? ""), p),
                "scripts.renameFile" => Changed(s => _folders.Rename(s.TeamId, s.Key, Str(p, "path"), Str(p, "to")), p),
                "scripts.deleteFile" => Changed(s => _folders.DeleteFile(s.TeamId, s.Key, Str(p, "path")), p),
                "scripts.save" => await SaveAsync(Script(p), ct),
                "scripts.restore" => await RestoreAsync(Script(p), Str(p, "commit"), ct),
                "scripts.run" => Run(Script(p), p),
                "scripts.stop" => new JsonObject { ["stopped"] = _runner.Stop(Long(p, "runId")) },
                "scripts.settings" => Settings(Script(p), p),
                "scripts.delete" => await DeleteAsync(Script(p), ct),
                "scripts.proposals" => new JsonArray([.. (_proposals?.Open() ?? []).Select(x => (JsonNode?)ProposalJson(x))]),
                "scripts.proposalAnswer" => await AnswerProposalAsync(Long(p, "id"), Str(p, "answer"), ct),
                _ => throw new RpcException("unknown_method", $"there is no method {method}"),
            };
        }
        catch (ScriptProblem e) { throw new RpcException("refused", e.Message); }
        catch (BusRefusal e) { throw new RpcException(e.Code, e.Message); }
        catch (GitException e) { throw new RpcException("failed", e.Message); }
        catch (ArgumentException e) { throw new RpcException("refused", e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RpcException("failed", e.Message); }
    }

    /// <summary>What a script tool of the Concierge or of a paired program calls once the person said yes to that exact call (Scripts/ScriptChatTools.cs).</summary>
    public static readonly string[] WithThePersonsYes = ["scripts.create", "scripts.save", "scripts.settings"];

    /// <summary>
    /// The person at the window or a full Cloud Link viewer: never an agent, a trigger, or the Concierge or a paired program
    /// by itself. A call of <see cref="WithThePersonsYes"/> by the Concierge or a paired program passes when it carries the
    /// person's yes to it (the actor's ApprovedBy).
    /// </summary>
    private static Provenance.Actor PersonOnly(string method)
    {
        var who = Provenance.Actor.Current ?? Provenance.Actor.Window;
        if (who is { Via: Provenance.Actor.Concierge or Provenance.Actor.External, ApprovedBy: not null } && WithThePersonsYes.Contains(method)) return who;
        if (who.Via is not (Provenance.Actor.App or Provenance.Actor.Cloud) || who.ReadOnly)
            throw new RpcException("refused", "a script is changed, saved and run by the person, on the Scripts page");
        return who;
    }

    /// <summary>Who saves, for the version's record: the person at this computer, the cloud account, or the Concierge (or a paired program) with who said yes.</summary>
    private static ScriptSaver Saver()
    {
        var who = Provenance.Actor.Current ?? Provenance.Actor.Window;
        if (who is { Via: Provenance.Actor.Concierge or Provenance.Actor.External, ApprovedBy: { } yes })
            return new ScriptSaver("concierge", who.Client is { } program ? $"{yes} (asked by {program})" : yes);
        return who.Via == Provenance.Actor.Cloud ? new ScriptSaver("cloud", who.User ?? "a cloud viewer") : new ScriptSaver("person", who.User ?? Provenance.Actor.LocalUser);
    }

    // ------------------------------------------------------------------ scripts

    private async Task<JsonNode?> CreateAsync(JsonObject? p, CancellationToken ct)
    {
        var teamId = Long(p, "teamId");
        var name = Str(p, "name").Trim();
        if (name.Length == 0 || name.Length > 80) throw new ScriptProblem("a script needs a name of at most 80 characters");
        var description = (p?["description"]?.GetValue<string>() ?? "").Trim();
        var key = ScriptFolders.KeyFrom(name);
        for (var n = 2; _store.Find(teamId, key) is not null || Directory.Exists(_folders.FolderOf(teamId, key)); n++)
            key = ScriptFolders.KeyFrom(name) is { Length: > 58 } k ? $"{k[..58]}-{n}" : $"{ScriptFolders.KeyFrom(name)}-{n}";
        // The member first: a name the team already uses is refused before anything is made on disk.
        var member = await _bus.AddWorkflowMemberAsync(teamId, name, ct);
        try
        {
            await _folders.CreateAsync(teamId, key, ScriptManifest.New(name, description), StarterMain, ct);
            return ScriptJson(_store.Add(teamId, key, name, description, member.Id));
        }
        catch
        {
            _folders.Delete(teamId, key);
            try { await _bus.RemoveMemberAsync(member.Id, CancellationToken.None); } catch (BusRefusal) { }
            throw;
        }
    }

    private async Task<JsonNode?> GetAsync(ScriptRow s, CancellationToken ct)
    {
        var json = ScriptJson(s);
        json["files"] = new JsonArray([.. _folders.Files(s.TeamId, s.Key).Select(f => (JsonNode?)new JsonObject { ["path"] = f.Path, ["size"] = f.Size, ["folder"] = f.Folder })]);
        json["unsaved"] = await _folders.HasUnsavedAsync(s.TeamId, s.Key, ct);
        json["settings"] = _store.Settings(s.MemberId);
        try
        {
            var manifest = ScriptManifest.Parse(_folders.Read(s.TeamId, s.Key, ScriptManifest.File));
            json["manifest"] = JsonNode.Parse(manifest.ToJson());
        }
        catch (ScriptProblem e) { json["manifestProblem"] = e.Message; }
        return json;
    }

    private JsonObject Read(ScriptRow s, string path) => new() { ["path"] = path, ["text"] = _folders.Read(s.TeamId, s.Key, path) };

    private JsonObject Changed(Action<ScriptRow> change, JsonObject? p)
    {
        var s = Script(p);
        change(s);
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>Checks the working files and saves them as a version: from then on triggers, tells and agents run it.</summary>
    private async Task<JsonNode?> SaveAsync(ScriptRow s, CancellationToken ct)
    {
        var problems = ScriptChecks.Check(_folders.FolderOf(s.TeamId, s.Key), s.Team, name => _teamHasIntegration(s.Team, name));
        if (problems.Count > 0)
            return new JsonObject
            {
                ["saved"] = false,
                ["problems"] = new JsonArray([.. problems.Select(x => (JsonNode?)new JsonObject { ["message"] = x.Message, ["file"] = x.File, ["line"] = x.Line })]),
            };
        var commit = await _folders.SaveAsync(s.TeamId, s.Key, Saver(), ct);
        _store.Saved(s.Id, commit);
        var manifest = ScriptManifest.Parse(_folders.Read(s.TeamId, s.Key, ScriptManifest.File));
        _store.Describe(s.Id, manifest.Name, manifest.Description);
        return new JsonObject { ["saved"] = true, ["commit"] = commit, ["script"] = ScriptJson(_store.Get(s.Id)!) };
    }

    private async Task<JsonNode?> RestoreAsync(ScriptRow s, string commit, CancellationToken ct)
    {
        await _folders.RestoreAsync(s.TeamId, s.Key, commit, ct);
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>A run of the working files from the designer; with test: tells and changing calls are simulated.</summary>
    private JsonObject Run(ScriptRow s, JsonObject? p)
    {
        var test = p?["test"] is JsonValue t && t.TryGetValue<bool>(out var b) && b;
        var input = p?["input"]?.DeepClone() ?? new JsonObject { ["kind"] = "person" };
        var start = _runner.Start(s.Id, test ? "test" : "person", input,
            new ScriptRunOptions(Test: test, Working: true, Settings: p?["settings"] as JsonObject is { } v ? (JsonObject)v.DeepClone() : null,
                TellReplies: p?["tellReplies"] as JsonObject is { } r ? (JsonObject)r.DeepClone() : null));
        return new JsonObject { ["started"] = start.Started, ["runId"] = start.RunId, ["reason"] = start.Reason };
    }

    private JsonObject Settings(ScriptRow s, JsonObject? p)
    {
        if (p?["values"] is JsonObject values) _store.SetSettings(s.MemberId, (JsonObject)values.DeepClone());
        if (p is not null && (p.ContainsKey("timeoutMin") || p.ContainsKey("maxTells")))
        {
            var timeout = p.ContainsKey("timeoutMin") ? (int?)OptLong(p, "timeoutMin") : s.TimeoutMin;
            if (timeout is < 1 or > 60 * 24 * 30) throw new ScriptProblem("a timeout is between 1 minute and 30 days, or none");
            var maxTells = (int)(OptLong(p, "maxTells") ?? s.MaxTells);
            if (maxTells is < 0 or > 1000) throw new ScriptProblem("the most tells a run may send is between 0 and 1000");
            _store.Limits(s.Id, timeout, maxTells);
        }
        return ScriptJson(_store.Get(s.Id)!);
    }

    private async Task<JsonNode?> DeleteAsync(ScriptRow s, CancellationToken ct)
    {
        if (_runner.IsRunning(s.Id)) throw new ScriptProblem($"{s.Name} is running; stop it first");
        await _bus.RemoveMemberAsync(s.MemberId, ct); // its script, runs and saved values go with the member
        _folders.Delete(s.TeamId, s.Key);
        return new JsonObject { ["deleted"] = true };
    }

    // ------------------------------------------------------------------ a Manager's proposals

    /// <summary>
    /// The person's answer to a Manager's proposal: "create" makes a script of that team with the Manager's draft files as
    /// unsaved working files (nothing runs until it is saved), "later" closes it, "never" closes it and the Manager is told
    /// not to suggest it again.
    /// </summary>
    private async Task<JsonNode?> AnswerProposalAsync(long id, string answer, CancellationToken ct)
    {
        var proposals = _proposals ?? throw new RpcException("unavailable", "there are no proposals here");
        var proposal = proposals.Get(id) ?? throw new RpcException("not_found", "there is no such proposal");
        if (proposal.State != ScriptProposalState.Open) throw new ScriptProblem("that proposal was already answered");
        var result = new JsonObject { ["answer"] = answer };
        switch (answer)
        {
            case "create":
            {
                var created = (JsonObject)(await CreateAsync(new JsonObject { ["teamId"] = proposal.TeamId, ["name"] = proposal.Name, ["description"] = proposal.Does }, ct))!;
                var script = _store.Get(created["id"]!.GetValue<long>())!;
                var skipped = _tools?.WriteDraft(proposal, script) ?? [];
                proposals.Answer(id, ScriptProposalState.Created, script.Id);
                result["script"] = ScriptJson(script);
                result["skipped"] = new JsonArray([.. skipped.Select(x => (JsonNode?)JsonValue.Create(x))]);
                break;
            }
            case "later": proposals.Answer(id, ScriptProposalState.Later); break;
            case "never": proposals.Answer(id, ScriptProposalState.Never); break;
            default: throw new RpcException("invalid_params", "answer is create, later or never");
        }
        _events?.Publish(ProposalsEvent, null);
        return result;
    }

    private static JsonObject ProposalJson(ScriptProposal x) => new()
    {
        ["id"] = x.Id, ["teamId"] = x.TeamId, ["team"] = x.Team, ["name"] = x.Name, ["does"] = x.Does, ["replaces"] = x.Replaces, ["trigger"] = x.Trigger,
        ["files"] = new JsonArray([.. (x.Files ?? []).Select(f => (JsonNode?)JsonValue.Create(f.Key))]), ["proposedBy"] = x.ProposedBy, ["createdAt"] = x.CreatedAt,
    };

    // ------------------------------------------------------------------ shapes

    private JsonObject ScriptJson(ScriptRow s)
    {
        var last = _store.Runs(s.Id, 1).FirstOrDefault();
        return new JsonObject
        {
            ["id"] = s.Id, ["teamId"] = s.TeamId, ["team"] = s.Team, ["key"] = s.Key, ["name"] = s.Name, ["description"] = s.Description,
            ["memberId"] = s.MemberId, ["member"] = s.Member, ["saved"] = s.SavedCommit is not null, ["savedCommit"] = s.SavedCommit,
            ["timeoutMin"] = s.TimeoutMin, ["maxTells"] = s.MaxTells, ["updatedAt"] = s.UpdatedAt,
            ["running"] = _runner.IsRunning(s.Id),
            ["lastRun"] = last is null ? null : RunJson(last, withLog: false),
        };
    }

    private static JsonObject RunJson(ScriptRunRow r, bool withLog)
    {
        var json = new JsonObject
        {
            ["id"] = r.Id, ["scriptId"] = r.ScriptId, ["startedBy"] = r.StartedBy, ["status"] = r.Status, ["exitCode"] = r.ExitCode, ["reason"] = r.Reason,
            ["commit"] = r.Commit, ["test"] = r.Test, ["working"] = r.Working, ["restarts"] = r.Restarts, ["startedAt"] = r.StartedAt, ["endedAt"] = r.EndedAt,
        };
        if (withLog)
        {
            json["log"] = r.Log;
            json["input"] = r.Input?.DeepClone();
            json["result"] = r.Result?.DeepClone();
        }
        return json;
    }

    // ------------------------------------------------------------------ parameters

    private ScriptRow Script(JsonObject? p) => _store.Get(Long(p, "id")) ?? throw new RpcException("not_found", "there is no such script");

    private static long Long(JsonObject? p, string key) => OptLong(p, key) ?? throw new RpcException("invalid_params", $"{key} is needed");

    private static long? OptLong(JsonObject? p, string key) =>
        p?[key] is JsonValue v ? v.TryGetValue<long>(out var n) ? n : v.TryGetValue<int>(out var i) ? i : null : null;

    private static string Str(JsonObject? p, string key) =>
        p?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new RpcException("invalid_params", $"{key} is needed");
}
