using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;

namespace Yawble.Core.Ui;

/// <summary>
/// Scripts over IPC (UiRpc hands every "scripts." method here). A script stands alone: its files, Save and its
/// versions, the starters a new one is made from, a duplicate, a script as one file (export, import), and its chat
/// with its code concierge. A team uses a script when the script is enabled on it (scripts.enable, scripts.disable):
/// the use has the team's member for it, its setting values and limits, and its runs and their output. Calls that mean
/// a use take the script's id and the team's (teamId), which may be left out when exactly one team uses the script.
/// A script is changed, saved, enabled, disabled, run, stopped, duplicated, exported and imported only by the person
/// (the window, or a full-access Cloud Link viewer): never by an agent, a trigger, or the Concierge or a paired
/// program by itself. A Visitor may call the other reads. The Concierge's and a paired program's script tools call
/// <see cref="WithThePersonsYes"/> for the person, each call after the person's yes to it.
/// <para>
/// Breakpoints and Debug runs (<see cref="WindowOnly"/>) are the app's own window's alone: a Debug run is started, moved
/// (Continue, the steps) and looked into (an expression, a value's properties) only there, and breakpoints are set
/// only there. Any viewer reads the breakpoints and where a Debug run is paused; the paused run's stack is given to
/// the window only.
/// </para>
/// </summary>
public sealed class ScriptsRpc
{
    public static readonly string[] Reads =
        ["scripts.list", "scripts.get", "scripts.read", "scripts.history", "scripts.runs", "scripts.runGet", "scripts.starters", "scripts.export", "scripts.proposals",
            "scripts.codeChat", "scripts.appSettings", "scripts.breakpoints", "scripts.debugState", "scripts.integrations",
            "scripts.explain"];

    /// <summary>The integrations a script may name (name and kind), for the script.json form's list; none when not given.</summary>
    public Func<IReadOnlyList<(string Name, string Kind)>>? IntegrationNames { get; set; }

    /// <summary>
    /// Breakpoints and a Debug run's controls: only the app's own window calls these (never a Cloud Link viewer, the
    /// Concierge or a paired program).
    /// </summary>
    public static readonly string[] WindowOnly =
        ["scripts.breakpointsSet", "scripts.debugStart", "scripts.debugCommand", "scripts.debugEvaluate", "scripts.debugProperties"];

    /// <summary>What a caller that is not the app's own window reads when it calls one of <see cref="WindowOnly"/>.</summary>
    public const string WindowOnlyRefusal = "breakpoints are set and a Debug run is started and controlled in the app on the computer itself";

    public static readonly string[] Changes =
    [
        "scripts.create", "scripts.write", "scripts.renameFile", "scripts.deleteFile", "scripts.save", "scripts.restore", "scripts.run", "scripts.stop",
        "scripts.settings", "scripts.delete", "scripts.newFolder", "scripts.duplicate", "scripts.import", "scripts.proposalAnswer",
        "scripts.enable", "scripts.disable",
        "scripts.codeSend", "scripts.codeStop", "scripts.codeUndo", "scripts.codeAgent", "scripts.setAppSettings",
        "scripts.explainRefresh",
    ];

    /// <summary>Calls that change a script's working files: refused while a turn of its code concierge runs (the files are the turn's).</summary>
    private static readonly string[] FileChanges = ["scripts.write", "scripts.renameFile", "scripts.deleteFile", "scripts.newFolder", "scripts.restore"];

    /// <summary>What a script exported as one file says it is (<c>yawbleScript</c> in the file).</summary>
    public const int FileFormat = 1;

    public const string OutputEvent = "scripts.output";
    public const string RunEvent = "scripts.runChanged";
    public const string ProposalsEvent = "scripts.proposalsChanged";
    /// <summary>A script's working files changed, whoever changed them: { id, path, hash } (path and hash null when more than one file may have).</summary>
    public const string FilesEvent = "scripts.filesChanged";
    /// <summary>A Debug run paused: { id, runId, reason, file, line, error } (the place only; the stack is scripts.debugState's).</summary>
    public const string DebugPausedEvent = "scripts.debugPaused";
    /// <summary>A paused Debug run went on, or ended: { id, runId }.</summary>
    public const string DebugResumedEvent = "scripts.debugResumed";
    /// <summary>A script's breakpoints changed: { id, breakpoints: [{ path, line }] }.</summary>
    public const string BreakpointsEvent = "scripts.breakpointsChanged";
    /// <summary>The code scripts.write is refused with when the file is not as the caller's baseHash says.</summary>
    public const string ChangedCode = "changed";

    public static bool Handles(string method) => method.StartsWith("scripts.", StringComparison.Ordinal);

    /// <summary>Whether a member is a script's member (its tile on the team's page is the script's).</summary>
    public bool IsScriptMember(long memberId) => _store.IsScriptMember(memberId);

    private readonly BusEngine _bus;
    private readonly ScriptStore _store;
    private readonly ScriptFolders _folders;
    private readonly ScriptRunner _runner;
    private readonly Func<string, string, bool> _teamHasIntegration;
    private readonly ScriptProposals? _proposals;
    private readonly ScriptTools? _tools;
    private readonly AppEvents? _events;

    /// <summary>The code concierge (a script's chat with an agent that edits its working files); null: not in this core.</summary>
    public ScriptCodeConcierge? Code { get; set; }

    /// <summary>The plain-language words of a script's Explain dialog (scripts.explain, scripts.explainRefresh); null: not in this core.</summary>
    public ScriptExplain? Explain { get; set; }

    /// <summary>The latest Save's check whether the script's words are written again (it starts the pass, it does not wait for it).</summary>
    internal Task ExplainAfterSave { get; private set; } = Task.CompletedTask;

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
        // An open editor hears of every change to its script's working files (the Concierge's, a code concierge turn's, another window's).
        if (events is not null)
            folders.WorkingFilesChanged += (key, path, hash) =>
            {
                if (_store.Find(key) is { } s) events.Publish(FilesEvent, new JsonObject { ["id"] = s.Id, ["path"] = path, ["hash"] = hash });
            };
        if (events is not null)
        {
            runner.Output += (runId, text) => events.Publish(OutputEvent, new JsonObject { ["runId"] = RunName(runId), ["text"] = text });
            runner.RunChanged += runId => events.Publish(RunEvent, RunEventJson(runId));
            runner.DebugChanged += session =>
            {
                if (session.Paused is { } paused)
                {
                    var data = PlaceJson(paused);
                    (data["id"], data["runId"]) = (session.ScriptId, RunName(session.RunId));
                    events.Publish(DebugPausedEvent, data);
                }
                else events.Publish(DebugResumedEvent, new JsonObject { ["id"] = session.ScriptId, ["runId"] = RunName(session.RunId) });
            };
            runner.BreakpointsChanged += PublishBreakpoints;
        }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, string> _runNames = new();

    /// <summary>
    /// A script run as an event names it (ENG-S7): the number again when its team has no key or the run is gone. Kept per run,
    /// so a run's output (many events) reads the keys once.
    /// </summary>
    private string RunName(long runId)
    {
        if (_runNames.TryGetValue(runId, out var known)) return known;
        var shown = _store.Run(runId) is { } run
            ? Routes.Wire.ReadAsync(_bus, CancellationToken.None).GetAwaiter().GetResult().Shown(run.TeamId, Teams.IdentKind.ScriptRun, runId)
            : runId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return _runNames[runId] = shown;
    }

    /// <summary>The scripts.runChanged payload: the run as the answers show it (id "ENG-S7", teamId the team's uid).</summary>
    private JsonObject RunEventJson(long runId)
    {
        var json = _store.Run(runId) is { } run ? RunJson(run, withLog: false) : new JsonObject { ["id"] = runId };
        var wire = Routes.Wire.ReadAsync(_bus, CancellationToken.None).GetAwaiter().GetResult();
        wire.Rename(json, Teams.IdentKind.ScriptRun, Teams.IdentKind.ScriptRun);
        return json;
    }

    public async Task<JsonNode?> DispatchAsync(string method, JsonObject? p, CancellationToken ct)
    {
        try
        {
            if (Changes.Contains(method) || method == "scripts.export") PersonOnly(method);
            if (WindowOnly.Contains(method) && !AtTheWindow()) throw new RpcException("refused", WindowOnlyRefusal);
            if (FileChanges.Contains(method) && Code?.IsWorking(Long(p, "id")) == true)
                throw new ScriptProblem("the script's own Concierge is working on it: wait for it, or stop it");
            return method switch
            {
                "scripts.list" => List(OptLong(p, "teamId")),
                "scripts.get" => await GetAsync(Script(p), p, ct),
                "scripts.read" => Read(Script(p), Str(p, "path")),
                "scripts.history" => new JsonArray([.. (await _folders.HistoryAsync(Script(p).Key, 100, ct)).Select(v => (JsonNode?)new JsonObject
                    { ["commit"] = v.Commit, ["at"] = v.At, ["saverKind"] = v.SaverKind, ["who"] = v.Who, ["summary"] = v.Summary })]),
                "scripts.runs" => Runs(p),
                "scripts.runGet" => RunJson(_store.Run(Long(p, "runId")) ?? throw new RpcException("not_found", _store.NoRunText(Long(p, "runId"))), withLog: true),
                "scripts.integrations" => new JsonArray([.. (IntegrationNames?.Invoke() ?? []).Select(i => (JsonNode?)new JsonObject { ["name"] = i.Name, ["kind"] = i.Kind })]),
                "scripts.starters" => new JsonArray([.. ScriptStarters.All.Select(s => (JsonNode?)new JsonObject { ["id"] = s.Id, ["name"] = s.Name, ["description"] = s.Description })]),
                "scripts.export" => await ExportAsync(Script(p), ct),

                "scripts.create" => await CreateAsync(p, ct),
                "scripts.write" => Write(Script(p), Str(p, "path"), p?["text"]?.GetValue<string>() ?? "", p?["baseHash"] is JsonValue b && b.TryGetValue<string>(out var seen) ? seen : null),
                "scripts.renameFile" => Changed(s =>
                {
                    _folders.Rename(s.Key, Str(p, "path"), Str(p, "to"));
                    BreakpointsFollow(s, () => _store.RenameBreakpoints(s.Id, Str(p, "path"), Str(p, "to")));
                }, p),
                "scripts.deleteFile" => Changed(s =>
                {
                    _folders.DeleteFile(s.Key, Str(p, "path"));
                    BreakpointsFollow(s, () => _store.DeleteBreakpoints(s.Id, Str(p, "path")));
                }, p),
                "scripts.save" => await SaveAsync(Script(p), Flag(p, "disableBroken"), ct),
                "scripts.restore" => await RestoreAsync(Script(p), Str(p, "commit"), ct),
                "scripts.run" => Run(p),
                "scripts.stop" => new JsonObject { ["stopped"] = _runner.Stop(Long(p, "runId")) },
                "scripts.settings" => Settings(Use(p), p),
                "scripts.delete" => await DeleteAsync(Script(p), ct),
                "scripts.newFolder" => Changed(s => _folders.MakeFolder(s.Key, Str(p, "path")), p),
                "scripts.duplicate" => await DuplicateAsync(Script(p), OptStr(p, "name"), OptLong(p, "teamId"), ct),
                "scripts.import" => await ImportAsync(p, ct),
                "scripts.enable" => await EnableCallAsync(Script(p), Long(p, "teamId"), ct),
                "scripts.disable" => await DisableCallAsync(Script(p), Long(p, "teamId"), ct),
                "scripts.proposals" => new JsonArray([.. (_proposals?.Open() ?? []).Select(x => (JsonNode?)ProposalJson(x))]),
                "scripts.proposalAnswer" => await AnswerProposalAsync(Long(p, "id"), Str(p, "answer"), ct),
                "scripts.codeChat" => await TheCode.ChatAsync(Script(p), ct),
                "scripts.codeSend" => await TheCode.SendAsync(Script(p), Str(p, "text"), OptStr(p, "cli") is { Length: > 0 } cli ? cli : null, OptUse(Script(p), p), ct),
                "scripts.codeStop" => new JsonObject { ["stopped"] = TheCode.Stop(Long(p, "id")) },
                "scripts.codeUndo" => TheCode.Undo(Script(p)),
                "scripts.codeAgent" => await TheCode.SetAgentAsync(Script(p), Str(p, "cli"), p?["model"] is JsonValue ? OptStr(p, "model") ?? "" : null, ct),
                "scripts.explain" => await TheExplain.ExplainAsync(Script(p), ct),
                "scripts.explainRefresh" => await TheExplain.RefreshAsync(Script(p), ct),
                "scripts.appSettings" => AppSettings(),
                "scripts.setAppSettings" => SetAppSettings(p),
                "scripts.breakpoints" => BreakpointsJson(_store.Breakpoints(Script(p).Id)),
                "scripts.breakpointsSet" => SetBreakpoints(Script(p), p),
                "scripts.debugStart" => Run(p, debug: true),
                "scripts.debugState" => DebugState(Script(p), p),
                "scripts.debugCommand" => await DebugCommandAsync(p, ct),
                "scripts.debugEvaluate" => await Debug(p).EvaluateAsync((int)(OptLong(p, "frame") ?? 0), Str(p, "expression"), ct),
                "scripts.debugProperties" => await Debug(p).PropertiesAsync(Str(p, "ref"), ct),
                _ => throw new RpcException("unknown_method", $"there is no method {method}"),
            };
        }
        catch (ScriptProblem e) { throw new RpcException("refused", e.Message); }
        catch (BusRefusal e) { throw new RpcException(e.Code, e.Message); }
        catch (GitException e) { throw new RpcException("failed", e.Message); }
        catch (ArgumentException e) { throw new RpcException("refused", e.Message); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new RpcException("failed", e.Message); }
    }

    private ScriptExplain TheExplain => Explain ?? throw new RpcException("unavailable", "a script's words are not written in this core");

    private ScriptCodeConcierge TheCode => Code ?? throw new RpcException("unavailable", "the script's own Concierge is not available in this core");

    /// <summary>What a script tool of the Concierge or of a paired program calls once the person said yes to that exact call (Scripts/ScriptChatTools.cs).</summary>
    public static readonly string[] WithThePersonsYes = ["scripts.create", "scripts.save", "scripts.settings", "scripts.enable", "scripts.disable"];

    /// <summary>
    /// The person at the window or a full Cloud Link viewer: never an agent, a trigger, or the Concierge or a paired program
    /// by itself. A call of <see cref="WithThePersonsYes"/> by the Concierge or a paired program passes when it carries the
    /// person's yes to it (the actor's ApprovedBy).
    /// </summary>
    /// <summary>Settings > Scripts: { tellOtherTeams, runLimit } (whether a script's tell may go to another team; how many script runs go at once).</summary>
    private JsonObject AppSettings() => new() { ["tellOtherTeams"] = _store.TellOtherTeams(), ["runLimit"] = _store.RunLimit() };

    private JsonObject SetAppSettings(JsonObject? p)
    {
        if (p?["tellOtherTeams"] is not null)
        {
            if (p["tellOtherTeams"] is not JsonValue v || !v.TryGetValue<bool>(out var on)) throw new RpcException("bad_params", "tellOtherTeams is true or false");
            _store.SetTellOtherTeams(on);
        }
        if (p?["runLimit"] is not null)
        {
            if (OptLong(p, "runLimit") is not { } limit || limit is < ScriptStore.MinRunLimit or > ScriptStore.MaxRunLimit)
                throw new RpcException("bad_params", $"runLimit is a whole number from {ScriptStore.MinRunLimit} to {ScriptStore.MaxRunLimit}");
            _store.SetRunLimit((int)limit);
            _runner.LimitChanged();
        }
        return AppSettings();
    }

    private static Provenance.Actor PersonOnly(string method)
    {
        var who = Provenance.Actor.Current ?? Provenance.Actor.Window;
        if (who is { Via: Provenance.Actor.Concierge or Provenance.Actor.External, ApprovedBy: not null } && WithThePersonsYes.Contains(method)) return who;
        if (who.Via is not (Provenance.Actor.App or Provenance.Actor.Cloud) || who.ReadOnly)
            throw new RpcException("refused", "a script is changed, saved, enabled on a team and run by the person, on the Scripts page");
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

    /// <summary>
    /// scripts.create { name, description?, starter?, teamId? }: a new script with unsaved working files. With a team it
    /// is enabled on that team in the same step; without one it is used by no team yet (Unassigned).
    /// </summary>
    private async Task<JsonNode?> CreateAsync(JsonObject? p, CancellationToken ct)
    {
        var name = Str(p, "name").Trim();
        var description = (p?["description"]?.GetValue<string>() ?? "").Trim();
        var starter = OptStr(p, "starter") is { Length: > 0 } id
            ? ScriptStarters.Find(id) ?? throw new ScriptProblem($"there is no starter '{id}'")
            : ScriptStarters.Blank;
        return ScriptJson(await MakeAsync(OptLong(p, "teamId"), name, description, starter.Manifest(name, description), starter.Main, fill: null, ct));
    }

    /// <summary>
    /// Makes a script with its folder (script.json and the main file as unsaved working files), lets
    /// <paramref name="fill"/> put more into the folder (it is given the script's key), and with a team enables it there.
    /// Whatever fails, nothing is left behind: a script that cannot be enabled on the team asked for is not made.
    /// </summary>
    private async Task<ScriptRow> MakeAsync(long? teamId, string name, string description, ScriptManifest manifest, string main, Func<string, Task>? fill, CancellationToken ct)
    {
        if (name.Length == 0 || name.Length > 80) throw new ScriptProblem("a script needs a name of at most 80 characters");
        // The team's member first: a name the team already uses is refused before anything is made on disk.
        var member = teamId is { } team ? await _bus.AddScriptMemberAsync(team, name, ct) : null;
        string? key = null;
        ScriptRow? made = null;
        try
        {
            key = FreeKey(name);
            await _folders.CreateAsync(key, manifest, main, ct);
            if (fill is not null) await fill(key);
            made = _store.Add(key, name, description);
            if (member is not null) _store.Enable(made.Id, teamId!.Value, member.Id);
            return made;
        }
        catch
        {
            if (made is not null) _store.Delete(made.Id);
            if (key is not null) _folders.Delete(key);
            if (member is not null)
            {
                try { await _bus.RemoveMemberAsync(member.Id, CancellationToken.None); } catch (BusRefusal) { }
            }
            throw;
        }
    }

    /// <summary>A key from the name that no script has (a number after it when the plain one is taken).</summary>
    private string FreeKey(string name)
    {
        var plain = ScriptFolders.KeyFrom(name);
        var key = plain;
        for (var n = 2; _store.Find(key) is not null || Directory.Exists(_folders.FolderOf(key)); n++)
            key = plain.Length > 58 ? $"{plain[..58]}-{n}" : $"{plain}-{n}";
        return key;
    }

    /// <summary>
    /// scripts.duplicate { id, name?, teamId? }: a new, separate script from this one's saved version (its working files
    /// when it was never saved); nothing links the two afterwards. Without a team the duplicate is used by none
    /// (Unassigned); with one it is enabled there. It is saved at once when its files pass the Save checks (for the
    /// team, when one is given); else it stays as unsaved working files and the answer says what is wrong.
    /// </summary>
    private async Task<JsonNode?> DuplicateAsync(ScriptRow s, string? name, long? teamId, CancellationToken ct)
    {
        name = (name ?? "").Trim() is { Length: > 0 } given ? given : FreeName(s.Name);
        var made = await MakeAsync(teamId, name, s.Description, ScriptManifest.New(name, s.Description), "", async key =>
        {
            _folders.DeleteFile(key, ScriptManifest.DefaultMain);
            await _folders.ExportAsync(s.Key, s.SavedCommit, _folders.FolderOf(key), ct);
            // The duplicate's script.json carries its own name: a Save keeps the name it was given.
            try
            {
                var manifest = ScriptManifest.Parse(_folders.Read(key, ScriptManifest.File));
                if (manifest.Name != name) _folders.Write(key, ScriptManifest.File, (manifest with { Name = name }).ToJson());
            }
            catch (ScriptProblem) { }
        }, ct);
        var problems = ScriptChecks.Check(_folders.FolderOf(made.Key));
        var breaks = problems.Count == 0 ? Breaks(made, _folders.FolderOf(made.Key)) : [];
        var saved = problems.Count == 0 && breaks.Count == 0;
        if (saved) _store.Saved(made.Id, await _folders.SaveAsync(made.Key, Saver(), ct));
        return new JsonObject
        {
            ["script"] = ScriptJson(_store.Get(made.Id)!), ["saved"] = saved,
            ["problems"] = ProblemsJson([.. problems, .. breaks.SelectMany(b => b.Missing.Select(i => new ScriptProblem($"{b.Use.Team} has no integration '{i}'", ScriptManifest.File)))]),
        };
    }

    /// <summary>"Name copy", with a number when a script already has that name.</summary>
    private string FreeName(string name)
    {
        var all = _store.List();
        var copy = (name.Length > 70 ? name[..70] : name) + " copy";
        var free = copy;
        for (var n = 2; all.Any(x => string.Equals(x.Name, free, StringComparison.OrdinalIgnoreCase)); n++) free = $"{copy} {n}";
        return free;
    }

    /// <summary>
    /// A script's saved version as one file's content: its text files by path. A file that is not text (it holds a zero
    /// byte, or is larger than a script file may be) is left out and named in <c>skipped</c>.
    /// </summary>
    private async Task<JsonNode?> ExportAsync(ScriptRow s, CancellationToken ct)
    {
        if (s.SavedCommit is not { } commit) throw new ScriptProblem($"{s.Name} has no saved version to export; save it first");
        var folder = Path.Combine(_folders.Root, ".export-" + Guid.NewGuid().ToString("N"));
        var files = new JsonArray();
        var skipped = new JsonArray();
        try
        {
            await _folders.ExportAsync(s.Key, commit, folder, ct);
            foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.OrdinalIgnoreCase))
            {
                var path = Path.GetRelativePath(folder, file).Replace(Path.DirectorySeparatorChar, '/');
                var bytes = new FileInfo(file).Length <= ScriptFolders.MaxFileBytes ? File.ReadAllBytes(file) : null;
                if (bytes is null || Array.IndexOf(bytes, (byte)0) >= 0) skipped.Add(path);
                else files.Add(new JsonObject { ["path"] = path, ["text"] = new System.Text.UTF8Encoding(false).GetString(bytes) });
            }
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        return new JsonObject
        {
            ["yawbleScript"] = FileFormat, ["name"] = s.Name, ["description"] = s.Description, ["fileName"] = s.Key + ".yawble-script.json",
            ["files"] = files, ["skipped"] = skipped,
        };
    }

    /// <summary>
    /// scripts.import { file, teamId? }: a new script from an exported file, as unsaved working files: the person reads
    /// it and saves it like any other, under the same path rules and Save checks. With a team it is enabled there;
    /// without one it is used by no team yet.
    /// </summary>
    private async Task<JsonNode?> ImportAsync(JsonObject? p, CancellationToken ct)
    {
        var teamId = OptLong(p, "teamId");
        JsonObject file;
        try
        {
            file = (p?["file"] is JsonValue v && v.TryGetValue<string>(out var text) ? JsonNode.Parse(text) : p?["file"]) as JsonObject
                ?? throw new ScriptProblem("that is not a script file");
        }
        catch (System.Text.Json.JsonException) { throw new ScriptProblem("that is not a script file: it is not JSON"); }
        if (OptLong(file, "yawbleScript") is not { } format) throw new ScriptProblem("that is not a script file");
        if (format > FileFormat) throw new ScriptProblem("that script file needs a newer Yawble");
        if (file["files"] is not JsonArray list || list.Count == 0) throw new ScriptProblem("that script file holds no files");
        if (list.Count > ScriptFolders.MaxFiles) throw new ScriptProblem($"a script holds at most {ScriptFolders.MaxFiles} files");
        var entries = list.Select(item => (Path: OptStr(item as JsonObject, "path"), Text: OptStr(item as JsonObject, "text"))).ToList();
        if (entries.Any(e => e.Path is null || e.Text is null)) throw new ScriptProblem("that script file is damaged: each file needs its path and its text");

        // The name its own script.json gives, when that reads; else the name the file carries.
        var name = OptStr(file, "name")?.Trim() ?? "";
        var description = OptStr(file, "description")?.Trim() ?? "";
        if (entries.LastOrDefault(e => e.Path == ScriptManifest.File).Text is { } json)
        {
            try
            {
                var manifest = ScriptManifest.Parse(json);
                (name, description) = (manifest.Name, manifest.Description);
            }
            catch (ScriptProblem) { }
        }
        if (name.Length == 0) throw new ScriptProblem("that script file does not name its script");

        var made = await MakeAsync(teamId, name, description, ScriptManifest.New(name, description), "", key =>
        {
            _folders.DeleteFile(key, ScriptManifest.DefaultMain);
            foreach (var (path, text) in entries) _folders.Write(key, path!, text!);
            return Task.CompletedTask;
        }, ct);
        return ScriptJson(made);
    }

    // ------------------------------------------------------------------ a team's use of a script

    /// <summary>What a script is refused with when a call needs a team's use of it and no team uses it.</summary>
    public static string NotEnabledAnywhere(string name) =>
        $"{name} is not enabled on any team: enable it on a team first (Teams… on the Scripts page, or the team's settings, Scripts)";

    /// <summary>
    /// Enables a script on a team: the team gets a member of kind script for it. Refused, with the names, when the
    /// script's script.json (its saved version's; the working file's before the first Save) lists an integration the
    /// team does not have, and when the team already has a member of the script's name.
    /// </summary>
    public async Task<ScriptUse> EnableAsync(ScriptRow s, long teamId, CancellationToken ct)
    {
        var team = (await _bus.TeamsAsync(ct)).FirstOrDefault(t => t.Id == teamId) ?? throw new RpcException("not_found", "there is no such team");
        if (_store.UseOf(s.Id, teamId) is not null) throw new ScriptProblem($"{s.Name} is already enabled on {team.Name}");
        var missing = (await RunManifestAsync(s, ct))?.Integrations.Where(i => !_teamHasIntegration(team.Name, i)).ToList() ?? [];
        if (missing.Count > 0)
            throw new ScriptProblem($"{team.Name} has no integration {Quoted(missing)}, which {s.Name} calls (its script.json lists {(missing.Count == 1 ? "it" : "them")}): " +
                                    $"give {team.Name} {(missing.Count == 1 ? "that integration" : "those integrations")} first. Nothing was changed.");
        var member = await _bus.AddScriptMemberAsync(teamId, s.Name, ct);
        try { return _store.Enable(s.Id, teamId, member.Id); }
        catch (Exception e)
        {
            try { await _bus.RemoveMemberAsync(member.Id, CancellationToken.None); } catch (BusRefusal) { }
            // Deleted since it was read (with another team, say): the use has no script to point at.
            if (e is Microsoft.Data.Sqlite.SqliteException && _store.Get(s.Id) is null)
                throw new ScriptProblem($"{s.Name} was deleted meanwhile. Nothing was changed.");
            throw;
        }
    }

    /// <summary>
    /// Disables a script on a team: the team's member for it is removed with its triggers, setting values and saved
    /// values, and the use's run history goes with it. The member's data folder is left on disk, like a removed
    /// member's. The script, its files and its other teams are untouched.
    /// </summary>
    public async Task DisableAsync(ScriptUse use, CancellationToken ct)
    {
        if (_runner.IsRunning(use.Id)) throw new ScriptProblem($"{use.Name} is running on {use.Team}; stop it first");
        await _bus.RemoveMemberAsync(use.MemberId, ct); // the use, its runs and saved values go with the member
        _store.SetFolderQueue(use.Id, null);
    }

    private async Task<JsonNode?> EnableCallAsync(ScriptRow s, long teamId, CancellationToken ct)
    {
        await EnableAsync(s, teamId, ct);
        return ScriptJson(_store.Get(s.Id)!);
    }

    private async Task<JsonNode?> DisableCallAsync(ScriptRow s, long teamId, CancellationToken ct)
    {
        var use = _store.UseOf(s.Id, teamId) ?? throw new ScriptProblem($"{s.Name} is not enabled on that team");
        await DisableAsync(use, ct);
        return ScriptJson(_store.Get(s.Id)!);
    }

    /// <summary>The script.json a run reads: the saved version's; before the first Save, the working file's. Null when it does not read.</summary>
    private async Task<ScriptManifest?> RunManifestAsync(ScriptRow s, CancellationToken ct)
    {
        try
        {
            return ScriptManifest.Parse(s.SavedCommit is { } commit
                ? await _folders.ReadSavedAsync(s.Key, commit, ScriptManifest.File, ct)
                : _folders.Read(s.Key, ScriptManifest.File));
        }
        catch (ScriptProblem) { return null; }
    }

    private static string Quoted(IEnumerable<string> names) => string.Join(", ", names.Select(n => $"'{n}'"));

    /// <summary>A team that uses the script and lacks integrations the files in <paramref name="folder"/> name.</summary>
    private sealed record Break(ScriptUse Use, IReadOnlyList<string> Missing);

    /// <summary>The teams using the script that a Save of the files in <paramref name="folder"/> would leave without an integration script.json names.</summary>
    private List<Break> Breaks(ScriptRow s, string folder)
    {
        ScriptManifest manifest;
        try { manifest = ScriptManifest.Parse(File.ReadAllText(Path.Combine(folder, ScriptManifest.File))); }
        catch (Exception e) when (e is ScriptProblem or IOException) { return []; }
        return [.. _store.UsesOf(s.Id)
            .Select(u => new Break(u, [.. manifest.Integrations.Where(i => !_teamHasIntegration(u.Team, i))]))
            .Where(b => b.Missing.Count > 0)];
    }

    /// <summary>
    /// scripts.get { id, teamId? }: the script with its files, and under <c>use</c> the team's use of it (the team
    /// given; the script's only team when none is): its setting values and whether it ever ran for real there. Null
    /// when no team is meant.
    /// </summary>
    private async Task<JsonNode?> GetAsync(ScriptRow s, JsonObject? p, CancellationToken ct)
    {
        var json = ScriptJson(s);
        json["files"] = new JsonArray([.. _folders.Files(s.Key).Select(f => (JsonNode?)new JsonObject { ["path"] = f.Path, ["size"] = f.Size, ["folder"] = f.Folder })]);
        json["unsaved"] = await _folders.HasUnsavedAsync(s.Key, ct);
        if (OptUse(s, p) is { } use)
        {
            var u = UseJson(use);
            u["settings"] = _store.Settings(use.MemberId);
            // False until the script ran for real once on this team: the designer asks before that first Run.
            u["ranLive"] = _store.HasLiveRun(use.Id);
            json["use"] = u;
        }
        else json["use"] = null;
        try
        {
            var manifest = ScriptManifest.Parse(_folders.Read(s.Key, ScriptManifest.File));
            json["manifest"] = JsonNode.Parse(manifest.ToJson());
        }
        catch (ScriptProblem e) { json["manifestProblem"] = e.Message; }
        return json;
    }

    private JsonObject Read(ScriptRow s, string path)
    {
        var (text, hash) = _folders.ReadWithHash(s.Key, path);
        return new JsonObject { ["path"] = path, ["text"] = text, ["hash"] = hash };
    }

    /// <summary>
    /// Writes a working file. With <paramref name="baseHash"/> (the hash scripts.read or the last scripts.write gave; ""
    /// for a file that was not there) the write is refused, code <see cref="ChangedCode"/>, when the file changed since:
    /// the caller reloads it, or writes again without a baseHash to overwrite. Without one the file is written as it is.
    /// </summary>
    private JsonObject Write(ScriptRow s, string path, string text, string? baseHash)
    {
        if (baseHash is null) _folders.Write(s.Key, path, text);
        else if (!_folders.WriteUnchanged(s.Key, path, text, baseHash, out _))
            throw new RpcException(ChangedCode, $"{path} changed since it was read: reload it, or overwrite it with what you have");
        return new JsonObject { ["ok"] = true, ["hash"] = _folders.Hash(s.Key, path) };
    }

    private JsonObject Changed(Action<ScriptRow> change, JsonObject? p)
    {
        var s = Script(p);
        change(s);
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>
    /// scripts.save { id, disableBroken? }: checks the working files and saves them as a version: from then on every
    /// team that uses the script runs it. Files that fail the check are not saved (problems). A save that would leave a
    /// team without an integration script.json names is not made either: the answer lists those teams (breaks:
    /// [{ teamId, team, integrations }]). With disableBroken the script is disabled on those teams first, then saved:
    /// a save never leaves a use enabled that it broke.
    /// </summary>
    private async Task<JsonNode?> SaveAsync(ScriptRow s, bool disableBroken, CancellationToken ct)
    {
        var folder = _folders.FolderOf(s.Key);
        var problems = ScriptChecks.Check(folder);
        var breaks = Breaks(s, folder);
        if (problems.Count > 0 || (breaks.Count > 0 && !disableBroken))
            return new JsonObject
            {
                ["saved"] = false,
                ["problems"] = ProblemsJson(problems),
                ["breaks"] = BreaksJson(breaks),
            };
        if (breaks.FirstOrDefault(b => _runner.IsRunning(b.Use.Id)) is { } going)
            throw new ScriptProblem($"{s.Name} is running on {going.Use.Team}; stop it first, then save and disable it there");
        foreach (var b in breaks) await DisableAsync(b.Use, ct);
        var commit = await _folders.SaveAsync(s.Key, Saver(), ct);
        _store.Saved(s.Id, commit);
        var manifest = ScriptManifest.Parse(_folders.Read(s.Key, ScriptManifest.File));
        _store.Describe(s.Id, manifest.Name, manifest.Description);
        // A script that has words gets them written again for this version, in the background; one without waits for the person.
        if (Explain is { } explain && _store.Get(s.Id) is { } savedRow) ExplainAfterSave = Task.Run(() => explain.SafeAfterSaveAsync(savedRow), CancellationToken.None);
        return new JsonObject
        {
            ["saved"] = true, ["commit"] = commit, ["script"] = ScriptJson(_store.Get(s.Id)!),
            ["disabled"] = new JsonArray([.. breaks.Select(b => (JsonNode?)JsonValue.Create(b.Use.Team))]),
        };
    }

    private static JsonArray BreaksJson(IEnumerable<Break> breaks) => new([.. breaks.Select(b => (JsonNode?)new JsonObject
    {
        ["teamId"] = b.Use.TeamId, ["team"] = b.Use.Team,
        ["integrations"] = new JsonArray([.. b.Missing.Select(i => (JsonNode?)JsonValue.Create(i))]),
    })]);

    private async Task<JsonNode?> RestoreAsync(ScriptRow s, string commit, CancellationToken ct)
    {
        await _folders.RestoreAsync(s.Key, commit, ct);
        return new JsonObject { ["ok"] = true };
    }

    // ------------------------------------------------------------------ breakpoints and a Debug run

    /// <summary>
    /// Whether the caller is the app's own window (the person at this computer), with nothing read-only about it, or a Cloud Link
    /// viewer with full access.
    /// </summary>
    private static bool AtTheWindow() => (Provenance.Actor.Current ?? Provenance.Actor.Window) is var who
        && (who is { Via: Provenance.Actor.App, ReadOnly: false } || Link.RemoteAccess.Permits(who));

    private static JsonArray BreakpointsJson(IEnumerable<ScriptBreakpoint> breakpoints) =>
        new([.. breakpoints.Select(b => (JsonNode?)new JsonObject { ["path"] = b.Path, ["line"] = b.Line })]);

    /// <summary>scripts.breakpointsSet { id, path, lines }: the breakpoints of one file are these lines; a going Debug run of the script takes them at once.</summary>
    private JsonArray SetBreakpoints(ScriptRow s, JsonObject? p)
    {
        if (p?["lines"] is not JsonArray lines) throw new RpcException("invalid_params", "lines is needed");
        var wanted = lines.Select(n => n is JsonValue v && v.TryGetValue<int>(out var line) ? line : throw new RpcException("invalid_params", "lines is a list of line numbers")).ToList();
        var path = Str(p, "path").Replace((char)92, '/').Trim('/');
        if (path.Length == 0 || path.Split('/').Any(part => part is "" or "." or "..")) throw new ScriptProblem("that is not a file of the script");
        _store.SetBreakpoints(s.Id, path, wanted);
        return BreakpointsChanged(s.Id);
    }

    /// <summary>The script's breakpoints changed: a going Debug run takes them, and every open editor hears of it.</summary>
    private JsonArray BreakpointsChanged(long scriptId)
    {
        var all = _store.Breakpoints(scriptId);
        foreach (var session in _runner.DebugsOfScript(scriptId)) session.SetBreakpoints(all);
        var json = BreakpointsJson(all);
        _events?.Publish(BreakpointsEvent, new JsonObject { ["id"] = scriptId, ["breakpoints"] = json.DeepClone() });
        return json;
    }

    private void PublishBreakpoints(long scriptId) =>
        _events?.Publish(BreakpointsEvent, new JsonObject { ["id"] = scriptId, ["breakpoints"] = BreakpointsJson(_store.Breakpoints(scriptId)) });

    /// <summary>A file was renamed or deleted: its breakpoints go with it.</summary>
    private void BreakpointsFollow(ScriptRow s, Action change)
    {
        var before = _store.Breakpoints(s.Id);
        if (before.Count == 0) return;
        change();
        if (!before.SequenceEqual(_store.Breakpoints(s.Id))) BreakpointsChanged(s.Id);
    }

    /// <summary>Where a run is paused: { reason, file, line, error }.</summary>
    private static JsonObject PlaceJson(ScriptPause paused) =>
        new() { ["reason"] = paused.Reason, ["file"] = paused.File, ["line"] = paused.Line, ["error"] = paused.Error };

    /// <summary>
    /// scripts.debugState { id, teamId? }: the going Debug run of the team's use of the script (of the script in any
    /// team when no team is given), { runId, teamId, paused }. paused is null while it goes, else
    /// { reason, file, line, error, since, holding, frames }: frames (the call stack: { index, function, file, line,
    /// column, own, scopes: [{ type, name, ref }] }) only for the app's own window.
    /// </summary>
    private JsonObject DebugState(ScriptRow s, JsonObject? p)
    {
        var session = OptLong(p, "teamId") is not null ? (OptUse(s, p) is { } use ? _runner.DebugOfUse(use.Id) : null) : _runner.DebugOfScript(s.Id);
        if (session is null) return new JsonObject { ["runId"] = null, ["paused"] = null };
        var state = new JsonObject { ["runId"] = session.RunId, ["teamId"] = _store.Run(session.RunId)?.TeamId, ["paused"] = null };
        if (session.Paused is not { } paused) return state;
        var json = PlaceJson(paused);
        json["since"] = paused.Since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture);
        json["holding"] = new JsonArray([.. (session.Holding?.Invoke() ?? []).Select(h => (JsonNode?)JsonValue.Create(h))]);
        if (AtTheWindow())
            json["frames"] = new JsonArray([.. paused.Frames.Select((f, i) => (JsonNode?)new JsonObject
            {
                ["index"] = i, ["function"] = f.Function, ["file"] = f.File, ["line"] = f.Line, ["column"] = f.Column, ["own"] = f.Own,
                ["scopes"] = new JsonArray([.. f.Scopes.Select(x => (JsonNode?)new JsonObject { ["type"] = x.Type, ["name"] = x.Name, ["ref"] = x.Ref })]),
            })]);
        state["paused"] = json;
        return state;
    }

    private ScriptDebugSession Debug(JsonObject? p) =>
        _runner.DebugOf(Long(p, "runId")) ?? throw new RpcException("refused", "that run is not a going Debug run");

    /// <summary>scripts.debugCommand { runId, command }: resume (Continue), stepOver, stepInto or stepOut. Stop is scripts.stop.</summary>
    private async Task<JsonNode?> DebugCommandAsync(JsonObject? p, CancellationToken ct)
    {
        var command = Str(p, "command");
        if (!ScriptDebugSession.Moves.Contains(command)) throw new RpcException("invalid_params", "command is resume, stepOver, stepInto or stepOut");
        await Debug(p).CommandAsync(command, null, ct);
        return new JsonObject { ["ok"] = true };
    }

    /// <summary>
    /// scripts.run { id, teamId? }: a real run of the working files from the designer, started by the person, as the
    /// team given (the script's only team when none is). A run is always a team's: a script no team uses is refused
    /// with <see cref="NotEnabledAnywhere"/>. With <paramref name="debug"/>
    /// (scripts.debugStart) it is a Debug run: it stops at the script's breakpoints. A Test run is not started here:
    /// it is the Concierge's and a paired program's script_test_run, so a call that asks for one is refused and runs nothing.
    /// </summary>
    private JsonObject Run(JsonObject? p, bool debug = false)
    {
        if (p?["test"] is JsonValue t && t.TryGetValue<bool>(out var test) && test) throw new RpcException("refused", NoTestRunHere);
        var start = _runner.Start(Use(p).Id, "person", new JsonObject { ["kind"] = "person" }, new ScriptRunOptions(Working: true, Debug: debug));
        return new JsonObject { ["started"] = start.Started, ["runId"] = start.RunId, ["reason"] = start.Reason };
    }

    public const string NoTestRunHere = "a Test run is not started from the window: ask the Concierge to test-run the script. Nothing was run.";

    /// <summary>scripts.settings { id, teamId?, values?, timeoutMin?, maxTells? }: a team's setting values and limits for the script. Each team has its own.</summary>
    private JsonObject Settings(ScriptUse s, JsonObject? p)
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
        return ScriptJson(_store.Get(s.ScriptId)!);
    }

    /// <summary>
    /// scripts.delete { id }: the script goes with its files, versions and chat, and every team's use of it goes with
    /// it (each team's member for it, with its triggers, setting values, saved values and runs). The answer names the
    /// teams it was removed from.
    /// </summary>
    private async Task<JsonNode?> DeleteAsync(ScriptRow s, CancellationToken ct)
    {
        var uses = _store.UsesOf(s.Id);
        if (uses.FirstOrDefault(u => _runner.IsRunning(u.Id)) is { } going) throw new ScriptProblem($"{s.Name} is running on {going.Team}; stop it first");
        if (Code?.IsWorking(s.Id) == true) throw new ScriptProblem($"the script's own Concierge is working on {s.Name}; stop it first");
        foreach (var use in uses) await DisableAsync(use, ct);
        _store.Delete(s.Id); // its chat and breakpoints go with it
        DeleteFiles(s);
        return new JsonObject { ["deleted"] = true, ["teams"] = new JsonArray([.. uses.Select(u => (JsonNode?)JsonValue.Create(u.Team))]) };
    }

    /// <summary>What a script leaves on disk once its rows are gone: its files with their versions, and its own Concierge's folder.</summary>
    private void DeleteFiles(ScriptRow s)
    {
        _folders.Delete(s.Key);
        Code?.Forget(s);
    }

    /// <summary>What became of the scripts a team delete was asked to delete too.</summary>
    /// <param name="Deleted">The names of the scripts deleted.</param>
    /// <param name="Kept">The scripts that stayed, each with why.</param>
    /// <param name="Left">What could not be removed from disk of a deleted script, in words.</param>
    internal sealed record ScriptsOfDeletedTeam(IReadOnlyList<string> Deleted, IReadOnlyList<(string Name, string Why)> Kept, IReadOnlyList<string> Left);

    /// <summary>Only the person deletes a script, with its team too: the same rule as scripts.delete.</summary>
    internal static void RefuseDeleteUnlessPerson() => PersonOnly("scripts.delete");

    /// <summary>The scripts a team uses.</summary>
    internal IReadOnlyList<ScriptUse> UsesOfTeam(long teamId) => _store.UsesOfTeam(teamId);

    /// <summary>
    /// After a team was deleted: deletes those of its scripts the person picked, each only when no team uses it now. A script
    /// goes as with scripts.delete, and the same things keep it: a run still going, its own Concierge working on it. The team
    /// is gone already, so nothing throws here: what stays is named with why. An id of no script is passed over.
    /// </summary>
    /// <param name="ids">The scripts the person picked.</param>
    /// <param name="used">The deleted team's uses, read as it was deleted.</param>
    internal ScriptsOfDeletedTeam DeleteWithTeam(IEnumerable<long> ids, IReadOnlyList<ScriptUse> used)
    {
        var deleted = new List<string>();
        var kept = new List<(string, string)>();
        var left = new List<string>();
        foreach (var id in ids.Distinct())
        {
            var name = used.FirstOrDefault(u => u.ScriptId == id)?.Name ?? $"script {id}";
            try
            {
                if (_store.Get(id) is not { } s) continue;
                name = s.Name;
                if (WhyKept(s, used) is { } why)
                {
                    kept.Add((name, why));
                    continue;
                }
                if (!_store.DeleteUnused(id))
                {
                    if (_store.Get(id) is not null) kept.Add((name, UsedBy(id) ?? "another team was using it"));
                    continue;
                }
                deleted.Add(name);
                // Its rows are gone, so it is deleted; files in use are named like the team's own.
                try { DeleteFiles(s); }
                catch (Exception e) { left.Add($"{_folders.FolderOf(s.Key)}: {e.Message}"); }
            }
            catch (Exception e) { kept.Add((name, $"it could not be deleted: {e.Message}")); }
        }
        return new ScriptsOfDeletedTeam(deleted, kept, left);
    }

    /// <summary>Why a picked script stays although its team was deleted; null when nothing seen here keeps it.</summary>
    private string? WhyKept(ScriptRow s, IReadOnlyList<ScriptUse> used) =>
        used.All(u => u.ScriptId != s.Id) ? "the deleted team did not use it"
        : UsedBy(s.Id) is { } others ? others
        : _runner.IsScriptRunning(s.Id) ? "a run of it was still going"
        : Code?.IsWorking(s.Id) == true ? "its own Concierge is working on it"
        : null;

    /// <summary>"it is enabled on Ops, QA"; null when no team uses the script.</summary>
    private string? UsedBy(long scriptId) =>
        _store.UsesOf(scriptId) is { Count: > 0 } uses ? $"it is enabled on {string.Join(", ", uses.Select(u => u.Team))}" : null;

    // ------------------------------------------------------------------ a Manager's proposals

    /// <summary>
    /// The person's answer to a Manager's proposal. "create" (or "enable") says yes: a proposal of a new script makes
    /// one with the Manager's draft files as unsaved working files and enables it on that team (nothing runs until it is
    /// saved); a proposal to enable a script that exists enables it on that team. "later" closes it; "never" closes it
    /// and the Manager is told not to suggest it again.
    /// </summary>
    private async Task<JsonNode?> AnswerProposalAsync(long id, string answer, CancellationToken ct)
    {
        var proposals = _proposals ?? throw new RpcException("unavailable", "there are no proposals here");
        var proposal = proposals.Get(id) ?? throw new RpcException("not_found", "there is no such proposal");
        if (proposal.State != ScriptProposalState.Open) throw new ScriptProblem("that proposal was already answered");
        var result = new JsonObject { ["answer"] = answer };
        switch (answer)
        {
            case "create" or "enable" when proposal.Kind == ScriptProposalKind.Enable:
            {
                var script = (proposal.ScriptId is { } existing ? _store.Get(existing) : null)
                             ?? throw new ScriptProblem($"the script {proposal.Name} is not there any more: answer the proposal with Not now");
                await EnableAsync(script, proposal.TeamId, ct);
                proposals.Answer(id, ScriptProposalState.Created, script.Id);
                result["script"] = ScriptJson(_store.Get(script.Id)!);
                result["skipped"] = new JsonArray();
                break;
            }
            case "create" or "enable":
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
            default: throw new RpcException("invalid_params", "answer is create, enable, later or never");
        }
        _events?.Publish(ProposalsEvent, null);
        return result;
    }

    private static JsonObject ProposalJson(ScriptProposal x) => new()
    {
        ["id"] = x.Id, ["teamId"] = x.TeamId, ["team"] = x.Team, ["name"] = x.Name, ["does"] = x.Does, ["replaces"] = x.Replaces, ["trigger"] = x.Trigger,
        ["files"] = new JsonArray([.. (x.Files ?? []).Select(f => (JsonNode?)JsonValue.Create(f.Key))]), ["proposedBy"] = x.ProposedBy, ["createdAt"] = x.CreatedAt,
        ["kind"] = x.Kind, ["scriptId"] = x.Kind == ScriptProposalKind.Enable ? x.ScriptId : null,
    };

    // ------------------------------------------------------------------ shapes

    /// <summary>scripts.list { teamId? }: every script, or the scripts enabled on one team.</summary>
    private JsonArray List(long? teamId)
    {
        var all = _store.List();
        if (teamId is { } team)
        {
            var enabled = _store.UsesOfTeam(team).Select(u => u.ScriptId).ToHashSet();
            all = [.. all.Where(s => enabled.Contains(s.Id))];
        }
        return new JsonArray([.. all.Select(s => (JsonNode?)ScriptJson(s))]);
    }

    /// <summary>
    /// scripts.runs { id?, teamId?, limit? }: the latest runs, newest first: of one team's use of a script (id and
    /// teamId), of a script in every team (id), of a team's scripts (teamId), or of all.
    /// </summary>
    private JsonArray Runs(JsonObject? p)
    {
        var limit = (int)Math.Clamp(OptLong(p, "limit") ?? 50, 1, 500);
        IReadOnlyList<ScriptRunRow> runs;
        if (OptLong(p, "id") is { } id)
            runs = OptLong(p, "teamId") is { } team
                ? (_store.UseOf(id, team) is { } use ? _store.Runs(use.Id, limit) : [])
                : _store.RunsOfScript(id, limit);
        else
            runs = OptLong(p, "teamId") is { } team ? [.. _store.Runs(null, 500).Where(r => r.TeamId == team).Take(limit)] : _store.Runs(null, limit);
        return new JsonArray([.. runs.Select(r => (JsonNode?)RunJson(r, withLog: false))]);
    }

    /// <summary>
    /// A script on the wire: itself, and under <c>teams</c> each team that uses it (<see cref="UseJson"/>). running:
    /// whether a run of it goes in any team; lastRun: its newest run in any team.
    /// </summary>
    private JsonObject ScriptJson(ScriptRow s)
    {
        var uses = _store.UsesOf(s.Id);
        var last = _store.RunsOfScript(s.Id, 1).FirstOrDefault();
        return new JsonObject
        {
            ["id"] = s.Id, ["key"] = s.Key, ["name"] = s.Name, ["description"] = s.Description,
            ["saved"] = s.SavedCommit is not null, ["savedCommit"] = s.SavedCommit, ["updatedAt"] = s.UpdatedAt,
            ["teams"] = new JsonArray([.. uses.Select(u => (JsonNode?)UseJson(u))]),
            ["running"] = uses.Any(u => _runner.IsRunning(u.Id)),
            ["lastRun"] = last is null ? null : RunJson(last, withLog: false),
        };
    }

    /// <summary>A team's use of a script on the wire: the team, its member for the script, its limits, whether its run goes, its last run, and its newest reports (<see cref="ReportsShown"/>).</summary>
    private JsonObject UseJson(ScriptUse u)
    {
        var last = _store.Runs(u.Id, 1).FirstOrDefault();
        return new JsonObject
        {
            ["useId"] = u.Id, ["teamId"] = u.TeamId, ["team"] = u.Team, ["memberId"] = u.MemberId, ["member"] = u.Member,
            ["timeoutMin"] = u.TimeoutMin, ["maxTells"] = u.MaxTells,
            ["running"] = _runner.IsRunning(u.Id),
            ["lastRun"] = last is null ? null : RunJson(last, withLog: false),
            ["reports"] = new JsonArray([.. _store.Reports(u.Id, ReportsShown).Select(r => (JsonNode?)new JsonObject
            {
                ["id"] = r.Id, ["runId"] = r.RunId, ["text"] = r.Text, ["test"] = r.Test, ["at"] = r.At,
            })]),
        };
    }

    /// <summary>How many of a use's newest reports its JSON carries (<c>reports</c>, newest first).</summary>
    public const int ReportsShown = 5;

    private static JsonArray ProblemsJson(IEnumerable<ScriptProblem> problems) =>
        new([.. problems.Select(x => (JsonNode?)new JsonObject { ["message"] = x.Message, ["file"] = x.File, ["line"] = x.Line })]);

    /// <summary>A run on the wire, with the team it ran as (teamId, team). A Debug run says so (debug), and a going one that is paused says where (paused: { reason, file, line, error }).</summary>
    private JsonObject RunJson(ScriptRunRow r, bool withLog)
    {
        var json = new JsonObject
        {
            ["id"] = r.Id, ["scriptId"] = r.ScriptId, ["teamId"] = r.TeamId, ["team"] = r.Team, ["startedBy"] = r.StartedBy, ["status"] = r.Status, ["exitCode"] = r.ExitCode, ["reason"] = r.Reason,
            ["commit"] = r.Commit, ["test"] = r.Test, ["working"] = r.Working, ["restarts"] = r.Restarts, ["startedAt"] = r.StartedAt, ["endedAt"] = r.EndedAt,
            ["debug"] = r.Debug,
        };
        if (r.Debug && r.Status == ScriptRunStatus.Running && _runner.DebugOf(r.Id)?.Paused is { } paused) json["paused"] = PlaceJson(paused);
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

    /// <summary>
    /// The team's use a call means: the script's use by the team given (teamId), or its only use when no team is given.
    /// Null when no team is given and the script has none or more than one.
    /// </summary>
    private ScriptUse? OptUse(ScriptRow s, JsonObject? p)
    {
        if (OptLong(p, "teamId") is { } teamId)
            return _store.UseOf(s.Id, teamId) ?? throw new ScriptProblem($"{s.Name} is not enabled on that team");
        var uses = _store.UsesOf(s.Id);
        return uses.Count == 1 ? uses[0] : null;
    }

    /// <summary>The team's use a call needs ({ id, teamId? }); refused when no team uses the script, or more than one does and none is given.</summary>
    private ScriptUse Use(JsonObject? p)
    {
        var s = Script(p);
        return OptUse(s, p) ?? throw new ScriptProblem(_store.UsesOf(s.Id).Count == 0
            ? NotEnabledAnywhere(s.Name)
            : $"{s.Name} is used by more than one team: say which team it runs as");
    }

    private static bool Flag(JsonObject? p, string key) => p?[key] is JsonValue v && v.TryGetValue<bool>(out var on) && on;

    private static long Long(JsonObject? p, string key) => OptLong(p, key) ?? throw new RpcException("invalid_params", $"{key} is needed");

    private static long? OptLong(JsonObject? p, string key) =>
        p?[key] is JsonValue v ? v.TryGetValue<long>(out var n) ? n : v.TryGetValue<int>(out var i) ? i : null : null;

    private static string? OptStr(JsonObject? p, string key) => p?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string Str(JsonObject? p, string key) =>
        p?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new RpcException("invalid_params", $"{key} is needed");
}
