using System.IO.Compression;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Agents.Profiles;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Ui.Routes;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A team file from before the one Grok agent: its agents and models are moved on the way in, the preview lists what will
/// move, the dependency check asks once, about Grok, and the result says it. A later file is not changed. A package is made
/// "before" by taking the move's step out of its manifest. Fakes only: no git, no program, temp databases.
/// </summary>
public sealed class TeamImportOneGrokTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-one-grok-").FullName;
    private readonly List<IDisposable> _owned = [];

    public void Dispose()
    {
        foreach (var d in _owned) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class NoGit : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile) => throw new NotSupportedException();
        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => throw new NotSupportedException();
    }

    private sealed class NoGitScripts : IScriptFolderMaker
    {
        public string? Make(string folder, bool save, CancellationToken ct) => null;
    }

    private sealed class Computer(string root, TempDb db, BusEngine engine, List<string> log)
    {
        public string Root => root;
        public BusEngine Engine => engine;
        public List<string> Log => log;
        public string ConnectionString => db.ConnectionString;

        public void Exec(string sql, params (string, object?)[] args)
        {
            using var c = Db.Open(db.ConnectionString);
            c.Exec(sql, args);
        }

        /// <summary>The rows of a query, a line each, fields with '|' between them.</summary>
        public string Rows(string sql, params (string, object?)[] args)
        {
            using var c = Db.Open(db.ConnectionString);
            return string.Join("\n", c.Query(sql, r => string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "null" : r.GetValue(i).ToString())), args));
        }
    }

    private async Task<Computer> NewComputer(string name)
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, name)).FullName;
        var db = new TempDb();
        var log = new List<string>();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Log = line => { lock (log) log.Add(line); } })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new NoGit(), ScriptFolderMaker = new NoGitScripts() };
        await engine.StartAsync(Ct);
        _owned.Add(db);
        _owned.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Computer(root, db, engine, log);
    }

    /// <summary>Team Alpha with Ada on <paramref name="agent"/> and what else <paramref name="seed"/> adds ($t is the team), exported.</summary>
    private async Task<(Computer Source, string File)> Export(string agent, string model = "", string credential = "default", string? seed = null)
    {
        var pc = await NewComputer("source");
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        pc.Exec("""
            DELETE FROM team_hire_list;
            UPDATE members SET cli = $a WHERE name = 'Ada';
            INSERT INTO member_settings (member_id, model, credential, updated_at) SELECT id, $m, $c, 'then' FROM members WHERE name = 'Ada'
            ON CONFLICT (member_id) DO UPDATE SET model = excluded.model, credential = excluded.credential;
            """, ("$a", agent), ("$m", model), ("$c", credential));
        if (seed is not null) pc.Exec(seed, ("$t", id), ("$a", agent));
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await pc.Engine.ExportTeamAsync(id, file, Ct);
        return (pc, file);
    }

    private const string HireScriptAndChat = """
        INSERT INTO team_hire_list (team_id, role, agent, model, position) VALUES ($t, 'Developer', $a, 'typed', 1), ($t, 'Writer', 'claude', 'typed', 2);
        INSERT INTO members (team_id, name, role, kind, cli, created_at) VALUES ($t, 'Nightly', 'member', 'script', '', 'then');
        INSERT INTO scripts (id, key, name, code_agent, code_model, created_at, updated_at) VALUES (7, 'nightly', 'Nightly', $a, 'typed', 'then', 'then');
        INSERT INTO script_uses (script_id, team_id, member_id, created_at) SELECT 7, $t, id, 'then' FROM members WHERE name = 'Nightly';
        INSERT INTO concierge_conversations (id, title, cli, team_id, created_at, updated_at) VALUES ('c1', 'Plans', $a, $t, 'then', 'then');
        """;

    private static JsonObject Manifest(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        using var r = new StreamReader(zip.GetEntry("manifest.json")!.Open());
        return JsonNode.Parse(r.ReadToEnd())!.AsObject();
    }

    /// <summary>The file as the version before the move would have written it: its schema steps lack the move's.</summary>
    private static string MadeBefore(string file, Action<JsonObject>? change = null)
    {
        var manifest = Manifest(file);
        var steps = manifest["schema"]!["migrations"]!.AsArray();
        Assert.True(steps.Remove(steps.Single(n => n!.GetValue<string>() == GrokMove.Migration)));
        change?.Invoke(manifest);
        var old = Path.Combine(Path.GetDirectoryName(file)!, "old-" + Path.GetFileName(file));
        File.Copy(file, old);
        using var zip = ZipFile.Open(old, ZipArchiveMode.Update);
        zip.GetEntry("manifest.json")!.Delete();
        using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
        w.Write(manifest.ToJsonString());
        return old;
    }

    private static string Line(AgentMoveItem i) => $"{i.Kind}|{i.Name}|{i.FromAgent}|{i.ToAgent}|{i.FromModel ?? "null"}|{i.ToModel ?? "null"}";

    private static string? MoveLine(ImportResult r) => r.Needs.SingleOrDefault(n => n.StartsWith("Grok is one agent now", StringComparison.Ordinal));

    private const string AdasRow = "SELECT m.cli, s.model, s.credential FROM members m JOIN member_settings s ON s.member_id = m.id WHERE m.name = 'Ada' AND m.team_id = $t";

    // ------------------------------------------------------------ a file from before

    [Theory]
    [InlineData("grok", "grok-4.7")]
    [InlineData("grok-unified", "typed")]
    public async Task AFileFromBefore_MovesMembersHiresScriptsAndChats_AsItsPreviewListed(string id, string model)
    {
        var (_, made) = await Export(id, "typed", "login", HireScriptAndChat);
        var file = MadeBefore(made);
        var target = await NewComputer("target");

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);

        Assert.True(preview.CanImport); // it blocks nothing
        var expected = new List<string> { $"member|Ada|{id}|grok|typed|{model}", $"hire|Developer|{id}|grok|typed|{model}", $"script|Nightly|{id}|grok|typed|{model}" };
        if (id == "grok-unified") expected.Insert(2, $"chat|Plans|{id}|grok|null|null"); // the old id is the new one, and a chat has no model
        Assert.Equal(expected, preview.AgentMoves.Select(Line));
        var json = TeamRoutes.PreviewJson(preview)["agentMoves"]!.AsArray();
        Assert.Equal(expected.Count, json.Count);
        Assert.Equal(["kind", "name", "fromAgent", "toAgent", "fromModel", "toModel"], json[0]!.AsObject().Select(p => p.Key));

        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Equal($"grok|{model}|default", target.Rows(AdasRow, ("$t", result.TeamId)));
        // The hire list comes with the file, so it moves too.
        Assert.Equal($"Developer|grok|{model}\nWriter|claude|typed", target.Rows("SELECT role, agent, model FROM team_hire_list ORDER BY position"));
        Assert.Equal($"grok|{model}", target.Rows("SELECT code_agent, code_model FROM scripts"));
        Assert.Equal("grok", target.Rows("SELECT cli FROM concierge_conversations"));

        var line = MoveLine(result)!;
        Assert.StartsWith($"Grok is one agent now: 1 member and {expected.Count - 1} settings were moved (Member: Ada", line);
        Assert.Contains("sign-in choice reset to the default", line);
        Assert.Contains("Hire list: Developer", line);
        Assert.EndsWith(AgentMoveNotice.NeedsText, line);
        Assert.DoesNotContain("1.0", line);
        // An import is no move of this computer: no record and no notice in the bell.
        Assert.Equal("0", target.Rows("SELECT count(*) FROM agent_changes WHERE how = 'migration'"));
        Assert.Equal("0", target.Rows("SELECT count(*) FROM app_defaults WHERE key = 'agents.moveNotice'"));
    }

    [Fact]
    public async Task AMemberOfTheOldGrok_WithNothingStoredToChange_IsListedToo()
    {
        var (_, made) = await Export("grok", "grok-4.6");
        var target = await NewComputer("target");

        var preview = await target.Engine.ImportPreviewAsync(MadeBefore(made), null, Ct);

        Assert.Equal(["member|Ada|grok|grok|grok-4.6|grok-4.6"], preview.AgentMoves.Select(Line));
    }

    [Theory]
    [InlineData("no list")]
    [InlineData("no schema")]
    [InlineData("not a list")]
    public async Task AFileWithNoUsableListOfSchemaSteps_CountsAsMadeBefore(string how)
    {
        var (_, made) = await Export("grok-unified", "grok-4-fast");
        var file = MadeBefore(made, m =>
        {
            if (how == "no schema") m.Remove("schema");
            else if (how == "no list") m["schema"]!.AsObject().Remove("migrations");
            else m["schema"]!["migrations"] = new JsonObject();
        });
        var target = await NewComputer("target");

        Assert.Equal(["member|Ada|grok-unified|grok|grok-4-fast|grok-4.7"], (await target.Engine.ImportPreviewAsync(file, null, Ct)).AgentMoves.Select(Line));
        var result = await target.Engine.ImportTeamAsync(file, null, Ct);
        Assert.Equal("grok|grok-4.7|default", target.Rows(AdasRow, ("$t", result.TeamId)));
    }

    [Theory]
    [InlineData("login")]
    [InlineData("apiKey")]
    public async Task AnOldGrokMembersSignInChoice_BecomesTheDefault_AndAnotherAgentsStays(string choice)
    {
        var (_, made) = await Export("grok", "", choice, """
            INSERT INTO members (team_id, name, role, cli, created_at) VALUES ($t, 'Bo', 'member', 'claude', 'then');
            INSERT INTO member_settings (member_id, credential, updated_at) SELECT id, 'login', 'then' FROM members WHERE name = 'Bo';
            """);
        var target = await NewComputer("target");

        var result = await target.Engine.ImportTeamAsync(MadeBefore(made), null, Ct);

        Assert.Equal("grok||default", target.Rows(AdasRow, ("$t", result.TeamId)));
        Assert.Equal("claude|login", target.Rows("SELECT m.cli, s.credential FROM members m JOIN member_settings s ON s.member_id = m.id WHERE m.name = 'Bo'"));
        Assert.Contains("Member: Ada, sign-in choice reset to the default", MoveLine(result));
    }

    [Fact]
    public async Task ATeamWithNoGrok_ListsNothing_AndTheResultSaysNothing()
    {
        var (_, made) = await Export("claude", "typed", "login");
        var file = MadeBefore(made);
        var target = await NewComputer("target");

        Assert.Empty((await target.Engine.ImportPreviewAsync(file, null, Ct)).AgentMoves);
        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Null(MoveLine(result));
        Assert.Equal("claude|typed|login", target.Rows(AdasRow, ("$t", result.TeamId)));
    }

    // ------------------------------------------------------------ a file from after

    [Fact]
    public async Task AFileFromAfter_IsNotChanged()
    {
        // On the one Grok agent these are what the person chose, whatever they were called before.
        var (_, file) = await Export("grok", "typed", "login", HireScriptAndChat);
        var target = await NewComputer("target");

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);
        Assert.Empty(preview.AgentMoves);
        Assert.Empty(TeamRoutes.PreviewJson(preview)["agentMoves"]!.AsArray());
        Assert.Equal("typed", preview.Needs.Agents.Single(a => a.Member == "Ada").Model);
        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Equal("grok|typed|login", target.Rows(AdasRow, ("$t", result.TeamId)));
        Assert.Equal("Developer|grok|typed\nWriter|claude|typed", target.Rows("SELECT role, agent, model FROM team_hire_list ORDER BY position"));
        Assert.Equal("grok|typed", target.Rows("SELECT code_agent, code_model FROM scripts"));
        Assert.Null(MoveLine(result));
        Assert.False(Manifest(file)["needs"]!.AsObject().ContainsKey("oneGrok")); // a file says it by its schema steps alone
    }

    // ------------------------------------------------------------ the dependency check

    [Fact]
    public async Task TheDependencyCheck_OfAFileWithBothIds_AsksOnce_AboutGrok_AndSoDoesTheChecklist()
    {
        var (_, made) = await Export("grok", "typed", seed: """
            INSERT INTO members (team_id, name, role, cli, created_at) VALUES ($t, 'Bo', 'member', 'grok-unified', 'then');
            UPDATE members SET cli = 'grok' WHERE role = 'manager';
            """);
        var file = MadeBefore(made);
        var target = await NewComputer("target");
        var probe = new FakeDependencyProbe();
        target.Engine.DependencyProbe = probe;

        var missing = (await target.Engine.ImportDependenciesAsync(await target.Engine.ImportPreviewAsync(file, null, Ct), Ct)).Missing;
        Assert.Equal([(TeamDependencyCheck.Cli, "grok")], missing.Select(m => (m.Kind, m.Name)));
        Assert.Contains("Ada", missing[0].Fix);
        Assert.Contains("Bo", missing[0].Fix);

        var result = await target.Engine.ImportTeamAsync(file, null, Ct, goAheadAnyway: true);
        Assert.Equal(["grok"], (await target.Engine.ReadyChecklistAsync(result.TeamId, Ct)).Select(i => i.Name));

        // With Grok here, the model asked about is the one the import stores.
        probe.InstalledClis.Add("grok");
        probe.SignedInClis.Add("grok");
        await target.Engine.ImportDependenciesAsync(await target.Engine.ImportPreviewAsync(file, "Alpha (2)", Ct), Ct);
        Assert.Contains("model:grok/grok-4.7", probe.Asked);
        Assert.DoesNotContain(probe.Asked, a => a.Contains("unified") || a.Contains("typed"));
    }

    // ------------------------------------------------------------ a custom agent's name

    [Theory]
    [InlineData("grok", "grok-4-fast", "grok-4.7", "default", true)]  // based on Grok here: only a retired model is replaced
    [InlineData("grok", "typed", "typed", "default", true)]
    [InlineData("claude", "grok-4-fast", "grok-4-fast", "login", false)] // the same name is another agent here
    [InlineData(null, "grok-4-fast", "grok-4-fast", "login", false)]     // no agent of that name here
    public async Task ACustomAgentsName_IsJudgedByTheAgentOfThatNameHere(string? basedOn, string model, string expected, string credential, bool moves)
    {
        var (_, made) = await Export("My-Grok", model, "login");
        var file = MadeBefore(made);
        var target = await NewComputer("target");
        if (basedOn is not null)
            target.Exec("INSERT INTO agent_profiles (name, base_cli, created_at, updated_at) VALUES ('my-grok', $b, 'then', 'then');", ("$b", basedOn));

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);
        Assert.Equal(moves ? [$"member|Ada|My-Grok|My-Grok|{model}|{expected}"] : [], preview.AgentMoves.Select(Line));
        Assert.Equal(expected, preview.Needs.Agents.Single(a => a.Member == "Ada").Model);
        Assert.Equal(expected, TeamPackageImport.NeedsOfFile(file, target.ConnectionString).Needs.Agents.Single(a => a.Member == "Ada").Model);
        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Equal($"My-Grok|{expected}|{credential}", target.Rows(AdasRow, ("$t", result.TeamId)));
        Assert.Equal(moves, MoveLine(result) is not null);
        lock (target.Log) Assert.Equal(basedOn is null, target.Log.Any(l => l.Contains("'My-Grok' is no agent here; left as it is")));
    }

    // ------------------------------------------------------------ a copy, a failure, and text of the file

    [Fact]
    public async Task ACopy_IsMoved_AndTheOriginalHereIsNot()
    {
        var (source, made) = await Export("grok-unified", "grok-4-fast", seed: HireScriptAndChat);

        var result = await source.Engine.ImportTeamAsync(MadeBefore(made), "Alpha (2)", Ct, asCopy: true);

        Assert.Equal("grok|grok-4.7|default", source.Rows(AdasRow, ("$t", result.TeamId)));
        Assert.Equal("grok", source.Rows("SELECT cli FROM concierge_conversations WHERE team_id = $t", ("$t", result.TeamId)));
        Assert.NotNull(MoveLine(result));
        // The rows of the team that was here are this computer's own: only its own migration may move them.
        Assert.Equal("grok-unified|grok-4-fast", source.Rows("SELECT m.cli, s.model FROM members m JOIN member_settings s ON s.member_id = m.id WHERE m.name = 'Ada' AND m.team_id <> $t", ("$t", result.TeamId)));
        Assert.Equal("grok-unified", source.Rows("SELECT cli FROM concierge_conversations WHERE id = 'c1'"));
    }

    [Fact]
    public async Task AMoveThatFailsInStaging_LeavesTheDatabaseAndTheFoldersAsTheyWere()
    {
        // A chat without an id: the move cannot read it, after it has already changed the members.
        var (_, made) = await Export("grok-unified", seed: "INSERT INTO concierge_conversations (id, title, cli, team_id, created_at, updated_at) VALUES (NULL, 'Plans', 'grok', $t, 'then', 'then');");
        var file = MadeBefore(made);
        var target = await NewComputer("target");
        const string Everything = "SELECT (SELECT count(*) FROM teams), (SELECT count(*) FROM members), (SELECT count(*) FROM messages), (SELECT count(*) FROM concierge_conversations), (SELECT count(*) FROM agent_changes), (SELECT count(*) FROM app_defaults)";
        string Folders() => string.Join("\n", Directory.EnumerateFileSystemEntries(target.Root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
        var (rows, folders) = (target.Rows(Everything), Folders());

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);
        Assert.True(preview.CanImport); // the list never blocks the import; the import says what is wrong
        Assert.Empty(preview.AgentMoves);
        await Assert.ThrowsAsync<InvalidOperationException>(() => target.Engine.ImportTeamAsync(file, null, Ct));

        Assert.Equal(rows, target.Rows(Everything));
        Assert.Equal(folders, Folders());
        // Only the move stops it: the same team in a file from after it arrives.
        Assert.True((await target.Engine.ImportTeamAsync(made, null, Ct)).TeamId > 0);
    }

    [Fact]
    public async Task TheListAndTheResult_NeverHoldASecretOfTheFile()
    {
        var secret = "hunter" + "2";
        var (_, made) = await Export("grok-unified", "https://user:" + secret + "@example.test/x",
            seed: $"INSERT INTO concierge_conversations (id, title, cli, team_id, created_at, updated_at) VALUES ('c1', 'use password={secret} here', $a, $t, 'then', 'then');");
        var file = MadeBefore(made);
        var target = await NewComputer("target");

        var json = TeamRoutes.PreviewJson(await target.Engine.ImportPreviewAsync(file, null, Ct))["agentMoves"]!.ToJsonString();
        var line = MoveLine(await target.Engine.ImportTeamAsync(file, null, Ct))!;

        Assert.Contains("chat", json);
        Assert.DoesNotContain(secret, json);
        Assert.Contains("Concierge chat: use password=[hidden]", line);
        Assert.DoesNotContain(secret, line);
    }

    [Fact]
    public void AResultWithALongList_NamesTheFirst_AndCountsTheRest()
    {
        var items = Enumerable.Range(1, 23).Select(i => new AgentMoveItem("member", "Alpha", $"M{i}", "grok", "grok", null, null, [], false)).ToList();
        var line = AgentMoveNotice.ImportLine(items);
        Assert.StartsWith("Grok is one agent now: 23 members were moved (Member: M1; ", line);
        Assert.Contains("Member: M20; and 3 more). ", line);
        Assert.DoesNotContain("M21", line);
    }
}
