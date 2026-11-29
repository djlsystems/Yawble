using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Scripts;
using Yawble.Core.Teams;

namespace Yawble.Core.Ui;

/// <summary>
/// Scripts over IPC (UiRpc hands every "scripts." method here): the list, a script's files, Save and its versions,
/// runs and their output, the starters a new script is made from, a copy for another team, and a script as one file
/// (export, import), and the script's chat with its code concierge. A script is changed, saved, run, stopped, copied, exported and imported only by the person (the
/// window, or a full-access Cloud Link viewer): never by an agent, a trigger, or the Concierge or a paired program by
/// itself. A Visitor may call the other reads. The Concierge's and a paired program's script tools call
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
            "scripts.codeChat", "scripts.appSettings", "scripts.breakpoints", "scripts.debugState"];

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
        "scripts.settings", "scripts.delete", "scripts.newFolder", "scripts.copy", "scripts.import", "scripts.proposalAnswer",
        "scripts.codeSend", "scripts.codeStop", "scripts.codeUndo", "scripts.codeAgent", "scripts.setAppSettings",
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
            folders.WorkingFilesChanged += (teamId, key, path, hash) =>
            {
                if (_store.Find(teamId, key) is { } s) events.Publish(FilesEvent, new JsonObject { ["id"] = s.Id, ["path"] = path, ["hash"] = hash });
            };
        if (events is not null)
        {
            runner.Output += (runId, text) => events.Publish(OutputEvent, new JsonObject { ["runId"] = runId, ["text"] = text });
            runner.RunChanged += runId => events.Publish(RunEvent, _store.Run(runId) is { } run ? RunJson(run, withLog: false) : new JsonObject { ["id"] = runId });
            runner.DebugChanged += session =>
            {
                if (session.Paused is { } paused)
                {
                    var data = PlaceJson(paused);
                    (data["id"], data["runId"]) = (session.ScriptId, session.RunId);
                    events.Publish(DebugPausedEvent, data);
                }
                else events.Publish(DebugResumedEvent, new JsonObject { ["id"] = session.ScriptId, ["runId"] = session.RunId });
            };
            runner.BreakpointsChanged += PublishBreakpoints;
        }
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
                "scripts.list" => new JsonArray([.. _store.List(OptLong(p, "teamId")).Select(s => (JsonNode?)ScriptJson(s))]),
                "scripts.get" => await GetAsync(Script(p), ct),
                "scripts.read" => Read(Script(p), Str(p, "path")),
                "scripts.history" => new JsonArray([.. (await _folders.HistoryAsync(Script(p).TeamId, Script(p).Key, 100, ct)).Select(v => (JsonNode?)new JsonObject
                    { ["commit"] = v.Commit, ["at"] = v.At, ["saverKind"] = v.SaverKind, ["who"] = v.Who, ["summary"] = v.Summary })]),
                "scripts.runs" => new JsonArray([.. _store.Runs(OptLong(p, "id"), (int)Math.Clamp(OptLong(p, "limit") ?? 50, 1, 500)).Select(r => (JsonNode?)RunJson(r, withLog: false))]),
                "scripts.runGet" => RunJson(_store.Run(Long(p, "runId")) ?? throw new RpcException("not_found", _store.NoRunText(Long(p, "runId"))), withLog: true),
                "scripts.starters" => new JsonArray([.. ScriptStarters.All.Select(s => (JsonNode?)new JsonObject { ["id"] = s.Id, ["name"] = s.Name, ["description"] = s.Description })]),
                "scripts.export" => await ExportAsync(Script(p), ct),

                "scripts.create" => await CreateAsync(p, ct),
                "scripts.write" => Write(Script(p), Str(p, "path"), p?["text"]?.GetValue<string>() ?? "", p?["baseHash"] is JsonValue b && b.TryGetValue<string>(out var seen) ? seen : null),
                "scripts.renameFile" => Changed(s =>
                {
                    _folders.Rename(s.TeamId, s.Key, Str(p, "path"), Str(p, "to"));
                    BreakpointsFollow(s, () => _store.RenameBreakpoints(s.Id, Str(p, "path"), Str(p, "to")));
                }, p),
                "scripts.deleteFile" => Changed(s =>
                {
                    _folders.DeleteFile(s.TeamId, s.Key, Str(p, "path"));
                    BreakpointsFollow(s, () => _store.DeleteBreakpoints(s.Id, Str(p, "path")));
                }, p),
                "scripts.save" => await SaveAsync(Script(p), ct),
                "scripts.restore" => await RestoreAsync(Script(p), Str(p, "commit"), ct),
                "scripts.run" => Run(Script(p), p),
                "scripts.stop" => new JsonObject { ["stopped"] = _runner.Stop(Long(p, "runId")) },
                "scripts.settings" => Settings(Script(p), p),
                "scripts.delete" => await DeleteAsync(Script(p), ct),
                "scripts.newFolder" => Changed(s => _folders.MakeFolder(s.TeamId, s.Key, Str(p, "path")), p),
                "scripts.copy" => await CopyAsync(Script(p), Long(p, "teamId"), ct),
                "scripts.import" => await ImportAsync(p, ct),
                "scripts.proposals" => new JsonArray([.. (_proposals?.Open() ?? []).Select(x => (JsonNode?)ProposalJson(x))]),
                "scripts.proposalAnswer" => await AnswerProposalAsync(Long(p, "id"), Str(p, "answer"), ct),
                "scripts.codeChat" => await TheCode.ChatAsync(Script(p), ct),
                "scripts.codeSend" => await TheCode.SendAsync(Script(p), Str(p, "text"), OptStr(p, "cli") is { Length: > 0 } cli ? cli : null, ct),
                "scripts.codeStop" => new JsonObject { ["stopped"] = TheCode.Stop(Long(p, "id")) },
                "scripts.codeUndo" => TheCode.Undo(Script(p)),
                "scripts.codeAgent" => await TheCode.SetAgentAsync(Script(p), Str(p, "cli"), p?["model"] is JsonValue ? OptStr(p, "model") ?? "" : null, ct),
                "scripts.appSettings" => AppSettings(),
                "scripts.setAppSettings" => SetAppSettings(p),
                "scripts.breakpoints" => BreakpointsJson(_store.Breakpoints(Script(p).Id)),
                "scripts.breakpointsSet" => SetBreakpoints(Script(p), p),
                "scripts.debugStart" => Run(Script(p), p, debug: true),
                "scripts.debugState" => DebugState(Script(p)),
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

    private ScriptCodeConcierge TheCode => Code ?? throw new RpcException("unavailable", "the script's own Concierge is not available in this core");

    /// <summary>What a script tool of the Concierge or of a paired program calls once the person said yes to that exact call (Scripts/ScriptChatTools.cs).</summary>
    public static readonly string[] WithThePersonsYes = ["scripts.create", "scripts.save", "scripts.settings"];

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
        var name = Str(p, "name").Trim();
        var description = (p?["description"]?.GetValue<string>() ?? "").Trim();
        var starter = OptStr(p, "starter") is { Length: > 0 } id
            ? ScriptStarters.Find(id) ?? throw new ScriptProblem($"there is no starter '{id}'")
            : ScriptStarters.Blank;
        return ScriptJson(await MakeAsync(Long(p, "teamId"), name, description, starter.Manifest(name, description), starter.Main, fill: null, ct));
    }

    /// <summary>
    /// Makes a script of a team with its member and its folder (script.json and the main file as unsaved working files),
    /// then lets <paramref name="fill"/> put more into the folder (it is given the script's key). Whatever fails, nothing
    /// is left behind.
    /// </summary>
    private async Task<ScriptRow> MakeAsync(long teamId, string name, string description, ScriptManifest manifest, string main, Func<string, Task>? fill, CancellationToken ct)
    {
        if (name.Length == 0 || name.Length > 80) throw new ScriptProblem("a script needs a name of at most 80 characters");
        var key = ScriptFolders.KeyFrom(name);
        for (var n = 2; _store.Find(teamId, key) is not null || Directory.Exists(_folders.FolderOf(teamId, key)); n++)
            key = ScriptFolders.KeyFrom(name) is { Length: > 58 } k ? $"{k[..58]}-{n}" : $"{ScriptFolders.KeyFrom(name)}-{n}";
        // The member first: a name the team already uses is refused before anything is made on disk.
        var member = await _bus.AddScriptMemberAsync(teamId, name, ct);
        try
        {
            await _folders.CreateAsync(teamId, key, manifest, main, ct);
            if (fill is not null) await fill(key);
            return _store.Add(teamId, key, name, description, member.Id);
        }
        catch
        {
            _folders.Delete(teamId, key);
            try { await _bus.RemoveMemberAsync(member.Id, CancellationToken.None); } catch (BusRefusal) { }
            throw;
        }
    }

    /// <summary>
    /// Copies a script's saved version into a new script and member of another team; nothing links the two afterwards.
    /// The copy is saved at once when it passes that team's Save checks; a copy that does not (it names an integration
    /// the team lacks) stays as unsaved working files, and the answer says what is wrong.
    /// </summary>
    private async Task<JsonNode?> CopyAsync(ScriptRow s, long teamId, CancellationToken ct)
    {
        if (s.SavedCommit is not { } commit) throw new ScriptProblem($"{s.Name} has no saved version to copy; save it first");
        if (teamId == s.TeamId) throw new ScriptProblem($"{s.Name} is already a script of {s.Team}; pick another team");
        var made = await MakeAsync(teamId, s.Name, s.Description, ScriptManifest.New(s.Name, s.Description), "", async key =>
        {
            _folders.DeleteFile(teamId, key, ScriptManifest.DefaultMain);
            await _folders.ExportAsync(s.TeamId, s.Key, commit, _folders.FolderOf(teamId, key), ct);
        }, ct);
        var problems = ScriptChecks.Check(_folders.FolderOf(made.TeamId, made.Key), made.Team, name => _teamHasIntegration(made.Team, name));
        if (problems.Count == 0) _store.Saved(made.Id, await _folders.SaveAsync(made.TeamId, made.Key, Saver(), ct));
        return new JsonObject { ["script"] = ScriptJson(_store.Get(made.Id)!), ["saved"] = problems.Count == 0, ["problems"] = ProblemsJson(problems) };
    }

    /// <summary>
    /// A script's saved version as one file's content: its text files by path. A file that is not text (it holds a zero
    /// byte, or is larger than a script file may be) is left out and named in <c>skipped</c>.
    /// </summary>
    private async Task<JsonNode?> ExportAsync(ScriptRow s, CancellationToken ct)
    {
        if (s.SavedCommit is not { } commit) throw new ScriptProblem($"{s.Name} has no saved version to export; save it first");
        var folder = Path.Combine(Path.GetDirectoryName(_folders.FolderOf(s.TeamId, s.Key))!, ".export-" + Guid.NewGuid().ToString("N"));
        var files = new JsonArray();
        var skipped = new JsonArray();
        try
        {
            await _folders.ExportAsync(s.TeamId, s.Key, commit, folder, ct);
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
    /// Makes a new script of a team from an exported file, as unsaved working files: the person reads it and saves it
    /// like any other, under the same path rules and Save checks.
    /// </summary>
    private async Task<JsonNode?> ImportAsync(JsonObject? p, CancellationToken ct)
    {
        var teamId = Long(p, "teamId");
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
            _folders.DeleteFile(teamId, key, ScriptManifest.DefaultMain);
            foreach (var (path, text) in entries) _folders.Write(teamId, key, path!, text!);
            return Task.CompletedTask;
        }, ct);
        return ScriptJson(made);
    }

    private async Task<JsonNode?> GetAsync(ScriptRow s, CancellationToken ct)
    {
        var json = ScriptJson(s);
        json["files"] = new JsonArray([.. _folders.Files(s.TeamId, s.Key).Select(f => (JsonNode?)new JsonObject { ["path"] = f.Path, ["size"] = f.Size, ["folder"] = f.Folder })]);
        json["unsaved"] = await _folders.HasUnsavedAsync(s.TeamId, s.Key, ct);
        json["settings"] = _store.Settings(s.MemberId);
        // False until the script ran for real once: the designer asks before that first Run.
        json["ranLive"] = _store.HasLiveRun(s.Id);
        try
        {
            var manifest = ScriptManifest.Parse(_folders.Read(s.TeamId, s.Key, ScriptManifest.File));
            json["manifest"] = JsonNode.Parse(manifest.ToJson());
        }
        catch (ScriptProblem e) { json["manifestProblem"] = e.Message; }
        return json;
    }

    private JsonObject Read(ScriptRow s, string path)
    {
        var (text, hash) = _folders.ReadWithHash(s.TeamId, s.Key, path);
        return new JsonObject { ["path"] = path, ["text"] = text, ["hash"] = hash };
    }

    /// <summary>
    /// Writes a working file. With <paramref name="baseHash"/> (the hash scripts.read or the last scripts.write gave; ""
    /// for a file that was not there) the write is refused, code <see cref="ChangedCode"/>, when the file changed since:
    /// the caller reloads it, or writes again without a baseHash to overwrite. Without one the file is written as it is.
    /// </summary>
    private JsonObject Write(ScriptRow s, string path, string text, string? baseHash)
    {
        if (baseHash is null) _folders.Write(s.TeamId, s.Key, path, text);
        else if (!_folders.WriteUnchanged(s.TeamId, s.Key, path, text, baseHash, out _))
            throw new RpcException(ChangedCode, $"{path} changed since it was read: reload it, or overwrite it with what you have");
        return new JsonObject { ["ok"] = true, ["hash"] = _folders.Hash(s.TeamId, s.Key, path) };
    }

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
                ["problems"] = ProblemsJson(problems),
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

    // ------------------------------------------------------------------ breakpoints and a Debug run

    /// <summary>Whether the caller is the app's own window (the person at this computer), with nothing read-only about it.</summary>
    private static bool AtTheWindow() => (Provenance.Actor.Current ?? Provenance.Actor.Window) is { Via: Provenance.Actor.App, ReadOnly: false };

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
        _runner.DebugOfScript(scriptId)?.SetBreakpoints(all);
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
    /// scripts.debugState { id }: the script's going Debug run, { runId, paused }. paused is null while it goes, else
    /// { reason, file, line, error, since, holding, frames }: frames (the call stack: { index, function, file, line,
    /// column, own, scopes: [{ type, name, ref }] }) only for the app's own window.
    /// </summary>
    private JsonObject DebugState(ScriptRow s)
    {
        if (_runner.DebugOfScript(s.Id) is not { } session) return new JsonObject { ["runId"] = null, ["paused"] = null };
        var state = new JsonObject { ["runId"] = session.RunId, ["paused"] = null };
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
    /// A real run of the working files from the designer, started by the person. With <paramref name="debug"/>
    /// (scripts.debugStart) it is a Debug run: it stops at the script's breakpoints. A Test run is not started here:
    /// it is the Concierge's and a paired program's script_test_run, so a call that asks for one is refused and runs nothing.
    /// </summary>
    private JsonObject Run(ScriptRow s, JsonObject? p, bool debug = false)
    {
        if (p?["test"] is JsonValue t && t.TryGetValue<bool>(out var test) && test) throw new RpcException("refused", NoTestRunHere);
        var start = _runner.Start(s.Id, "person", new JsonObject { ["kind"] = "person" }, new ScriptRunOptions(Working: true, Debug: debug));
        return new JsonObject { ["started"] = start.Started, ["runId"] = start.RunId, ["reason"] = start.Reason };
    }

    public const string NoTestRunHere = "a Test run is not started from the window: ask the Concierge to test-run the script. Nothing was run.";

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
        if (Code?.IsWorking(s.Id) == true) throw new ScriptProblem($"the script's own Concierge is working on {s.Name}; stop it first");
        await _bus.RemoveMemberAsync(s.MemberId, ct); // its script, runs, saved values and chat go with the member
        _folders.Delete(s.TeamId, s.Key);
        Code?.Forget(s);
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

    private static JsonArray ProblemsJson(IEnumerable<ScriptProblem> problems) =>
        new([.. problems.Select(x => (JsonNode?)new JsonObject { ["message"] = x.Message, ["file"] = x.File, ["line"] = x.Line })]);

    /// <summary>A run on the wire. A Debug run says so (debug), and a going one that is paused says where (paused: { reason, file, line, error }).</summary>
    private JsonObject RunJson(ScriptRunRow r, bool withLog)
    {
        var json = new JsonObject
        {
            ["id"] = r.Id, ["scriptId"] = r.ScriptId, ["startedBy"] = r.StartedBy, ["status"] = r.Status, ["exitCode"] = r.ExitCode, ["reason"] = r.Reason,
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

    private static long Long(JsonObject? p, string key) => OptLong(p, key) ?? throw new RpcException("invalid_params", $"{key} is needed");

    private static long? OptLong(JsonObject? p, string key) =>
        p?[key] is JsonValue v ? v.TryGetValue<long>(out var n) ? n : v.TryGetValue<int>(out var i) ? i : null : null;

    private static string? OptStr(JsonObject? p, string key) => p?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static string Str(JsonObject? p, string key) =>
        p?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : throw new RpcException("invalid_params", $"{key} is needed");
}
