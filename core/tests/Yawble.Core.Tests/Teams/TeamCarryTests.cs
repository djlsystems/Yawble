using System.IO.Compression;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The approvals and needs a team package carries: each kind is exported, imported into another database and found
/// restored there. A program's approval arrives as a carried pin (checked again before any run), a folder allow through
/// the binding mapping, an action allow only for an integration this computer has. Fakes only: no git, no program.
/// </summary>
public class TeamCarryTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-carry-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly TempDb _source = new();
    private readonly TempDb _target = new();
    private readonly long _alpha;

    public TeamCarryTests()
    {
        using var s = _source.OpenStore();
        _alpha = s.CreateTeam("Alpha");
    }

    public void Dispose()
    {
        _source.Dispose();
        _target.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class NoGit : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile) => throw new InvalidOperationException("no repositories here");
        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => throw new InvalidOperationException("no repositories here");
    }

    private static readonly CarriedPin Pin = new()
    {
        From = "SOURCE-PC", Command = """{"program":"tool","args":["run"]}""", Program = "tool", ProgramPath = @"C:\Tools\tool.exe",
        ProgramId = "sha256:" + new string('a', 64), Files = [("scripts/run.task", "b10b")],
    };

    private void Exec(TempDb db, string sql, params (string, object?)[] args)
    {
        using var c = Db.Open(db.ConnectionString);
        c.Exec(sql, args);
    }

    private long Scalar(TempDb db, string sql, params (string, object?)[] args)
    {
        using var c = Db.Open(db.ConnectionString);
        return c.ScalarLong(sql, args);
    }

    private string Export(IReadOnlyDictionary<string, CarriedPin>? pins = null)
    {
        var root = Directory.CreateDirectory(Path.Combine(_dir, "source-team")).FullName;
        var file = Path.Combine(_dir, "alpha.yawble-team");
        TeamPackage.Export(_source.ConnectionString, _alpha, file, new ExportSource(root, null, []), new NoGit(), pins: pins);
        return file;
    }

    private static JsonObject Manifest(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        using var r = new StreamReader(zip.GetEntry("manifest.json")!.Open());
        return JsonNode.Parse(r.ReadToEnd())!.AsObject();
    }

    private ImportResult Import(string file, Func<string, string?>? folderFor = null)
    {
        var app = Directory.CreateDirectory(Path.Combine(_dir, "target-app")).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(_dir, "target-temp")).FullName;
        return TeamPackageImport.Apply(file, _target.ConnectionString, null, new ImportContext
        {
            AppRoot = app, DataDir = Path.Combine(app, "data"), BranchPartRefusal = _ => null, KeyTaken = _ => false, FolderTaken = _ => false,
            Bundler = new NoGit(), TempDir = temp, FolderFor = folderFor, CarriedBy = "person",
        });
    }

    private HostTaskStore SourceTasks => new(_source.ConnectionString, TimeProvider.System);
    private HostTaskStore TargetTasks => new(_target.ConnectionString, TimeProvider.System);

    [Fact]
    public void AProgramsApproval_GoesWithItsSettings_AndArrivesAsACarriedPin_NotAsAnApprovalOfThisComputer()
    {
        var tasks = SourceTasks;
        var build = tasks.Save(_alpha, HostTaskDef.Make("build", "tool", ["run"]) with
        {
            RunsAtOnce = 16, MaxRunsPerDeliverable = 3, Inputs = ["src/**"], ReusePassedOf = ["test"],
        }, "person");
        tasks.SetApproval(build.Id, "dh-source", "fh-source", "{}", "[]", "c0ffee", new Yawble.Core.Provenance.Actor("app", "person"));
        // An approval that no longer covers what would run has no pin: it does not go.
        var lint = tasks.Save(_alpha, HostTaskDef.Make("lint", "tool", ["lint"]), "person");
        tasks.SetApproval(lint.Id, "dh-old", "fh-old", "{}", "[]", "c0ffee", new Yawble.Core.Provenance.Actor("app", "person"));

        var file = Export(new Dictionary<string, CarriedPin> { ["build"] = Pin });

        var programs = Manifest(file)["approvals"]!["programs"]!.AsArray();
        var carried = programs.Single(p => p!["name"]!.GetValue<string>() == "build")!;
        Assert.True(carried["alwaysAllow"]!.GetValue<bool>());
        Assert.Equal(16, carried["runsAtOnce"]!.GetValue<int>());
        Assert.Equal(3, carried["maxRunsPerDeliverable"]!.GetValue<int>());
        Assert.Equal("src/**", carried["inputs"]![0]!.GetValue<string>());
        Assert.Equal("test", carried["reusePassedOf"]![0]!.GetValue<string>());
        Assert.Equal("SOURCE-PC", carried["pin"]!["from"]!.GetValue<string>());
        Assert.False(programs.Single(p => p!["name"]!.GetValue<string>() == "lint")!["alwaysAllow"]!.GetValue<bool>());
        using (var zip = ZipFile.OpenRead(file)) Assert.Null(zip.GetEntry("db/host_task_approvals.jsonl")); // never as this computer's rows

        var result = Import(file);

        var target = TargetTasks;
        var arrived = target.Task(result.TeamId, "build")!;
        Assert.Equal(16, arrived.Def.RunsAtOnce);
        Assert.Equal(3, arrived.Def.MaxRunsPerDeliverable);
        Assert.Equal(["src/**"], arrived.Def.Inputs);
        Assert.Equal(["test"], arrived.Def.ReusePassedOf);
        var approval = target.Approval(arrived.Id)!;
        Assert.Equal(CarriedPin.Unmatched, approval.DefinitionHash); // matches no evaluation: only the pin check can make it cover
        Assert.Equal(Pin.ToJson(), approval.Carried!.ToJson());
        Assert.Equal("person", approval.ApprovedBy);
        Assert.Null(target.Approval(target.Task(result.TeamId, "lint")!.Id));
    }

    [Fact]
    public void AMembersPolicy_Arrives_WhenThisComputersPolicyTableHasTheColumnNoMigrationAdds()
    {
        long ada;
        using (var s = _source.OpenStore()) ada = s.AddMember(_alpha, "Ada", MemberRole.Member).Id;
        // Reading through the store is what adds policy_refused_start, on both computers.
        Assert.Null(new Yawble.Core.Policy.PolicyStore(_source.ConnectionString).PolicyRefusedStart(ada));
        Assert.Null(new Yawble.Core.Policy.PolicyStore(_target.ConnectionString).PolicyRefusedStart(1));
        Exec(_source, "INSERT INTO member_policy (member_id, override_json, policy_refused_start, updated_at) VALUES ($m, '{}', 'refused there', 't');", ("$m", ada));

        var result = Import(Export());

        Assert.Equal(1, Scalar(_target, "SELECT count(*) FROM member_policy p JOIN members m ON m.id = p.member_id WHERE m.team_id = $t AND p.override_json = '{}' AND p.policy_refused_start = 'refused there';", ("$t", result.TeamId)));
    }

    /// <summary>A chat about any team that names Alpha in a message and a watch, and one opened on Alpha.</summary>
    private void SourceChats()
    {
        Exec(_source, "INSERT INTO concierge_conversations (id, title, cli, team_id, created_at, updated_at) VALUES ('general', 'chat', 'claude', NULL, 't', 't'), ('of-alpha', 'chat', 'claude', $t, 't', 't');", ("$t", _alpha));
        Exec(_source, "INSERT INTO concierge_messages (conversation_id, role, text, at, team, team_id) VALUES ('general', 'update', 'Alpha finished', 't', 'Alpha', $t), ('of-alpha', 'user', 'hi', 't', 'Alpha', $t);", ("$t", _alpha));
        Exec(_source, "INSERT INTO concierge_watches (conversation_id, team, team_id, what, since_seq, created_at, expires_at, state) VALUES ('general', 'Alpha', $t, 'the release', 0, 't', 't', 'active');", ("$t", _alpha));
    }

    private const string ChatRows = "SELECT (SELECT count(*) FROM concierge_conversations) + (SELECT count(*) FROM concierge_messages) + (SELECT count(*) FROM concierge_watches);";

    [Fact]
    public void ConciergeChats_AreNeverInTheFile_AndDoNotStopTheImport()
    {
        SourceChats();

        var file = Export();
        using (var zip = ZipFile.OpenRead(file)) Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("concierge", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(Manifest(file)["tables"]!.AsArray(), t => t!["name"]!.GetValue<string>().StartsWith("concierge_", StringComparison.Ordinal));
        Import(file);

        Assert.Equal(0, Scalar(_target, ChatRows));
        Assert.Equal(5, Scalar(_source, ChatRows)); // the person's own are untouched
    }

    [Fact]
    public void AFileThatStillHoldsConciergeChats_IsImportedWithoutThem()
    {
        var file = Export();
        // As a file made before: a message of a chat the file does not hold.
        var row = $$"""{"id":1,"conversation_id":"general","role":"update","text":"x","at":"t","tools":"[]","team":"Alpha","team_id":{{_alpha}}}""" + "\n";
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("manifest.json")!;
            JsonObject manifest;
            using (var r = new StreamReader(entry.Open())) manifest = JsonNode.Parse(r.ReadToEnd())!.AsObject();
            var table = manifest["tables"]!.AsArray().First(t => t!["name"]!.GetValue<string>() == "teams")!.DeepClone().AsObject();
            table["name"] = "concierge_messages";
            table["sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(row))).ToLowerInvariant();
            manifest["tables"]!.AsArray().Add(table);
            entry.Delete();
            using (var w = new StreamWriter(zip.CreateEntry("manifest.json").Open())) w.Write(manifest.ToJsonString());
            using (var w = new StreamWriter(zip.CreateEntry("db/concierge_messages.jsonl").Open())) w.Write(row);
        }

        var result = Import(file);

        Assert.True(result.TeamId > 0);
        Assert.Equal(0, Scalar(_target, ChatRows));
    }

    [Fact]
    public void ANetworkAllow_RoundTrips()
    {
        Exec(_source, "INSERT INTO team_network_allows (team_id, host, added_by, added_at) VALUES ($t, 'api.example.test', 'person', 't');", ("$t", _alpha));
        var file = Export();
        Assert.Equal("api.example.test", Manifest(file)["approvals"]!["network"]![0]!["host"]!.GetValue<string>());

        var result = Import(file);
        Assert.Equal(1, Scalar(_target, "SELECT count(*) FROM team_network_allows WHERE team_id = $t AND host = 'api.example.test' AND added_by = 'person';", ("$t", result.TeamId)));
    }

    [Fact]
    public void AnActionAllow_IsCarriedInTheFile_AndTheImportAddsNone()
    {
        foreach (var db in new[] { _source, _target })
            Exec(db, "INSERT INTO integrations (kind, name, created_at, updated_at) VALUES ('cli', 'gh', 't', 't');");
        Exec(_source, "INSERT INTO integrations (kind, name, created_at, updated_at) VALUES ('cli', 'az', 't', 't');");
        Exec(_source, """
            INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at)
            SELECT id, $t, 'pr view *', 'allow', 't' FROM integrations WHERE name = 'gh';
            INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at)
            SELECT id, $t, 'pr merge *', 'ask', 't' FROM integrations WHERE name = 'gh';
            INSERT INTO integration_rules (integration_id, team_id, pattern, decision, created_at)
            SELECT id, $t, 'group list', 'allow', 't' FROM integrations WHERE name = 'az';
            """, ("$t", _alpha));

        var file = Export();
        var actions = Manifest(file)["approvals"]!["actions"]!.AsArray();
        Assert.Equal(2, actions.Count); // allows only
        Assert.Contains(actions, a => a!["kind"]!.GetValue<string>() == "integration" && a["name"]!.GetValue<string>() == "gh" && a["pattern"]!.GetValue<string>() == "pr view *");

        // The import itself adds no action allow, not even for an integration of the same name: they are added only after the person links
        // what they belong to, with its rules (the engine; TeamImportRulesTests).
        var result = Import(file);
        Assert.Equal(0, Scalar(_target, "SELECT count(*) FROM integration_rules WHERE team_id = $t;", ("$t", result.TeamId)));
        Assert.DoesNotContain(result.Needs, n => n.Contains("allowed action", StringComparison.Ordinal));
    }

    [Fact]
    public void AFolderAllow_IsMappedThroughItsBinding_AndAnUnmappedOneWaitsForTheMapping()
    {
        const string Work = @"D:\work\data", Other = @"D:\other";
        Exec(_source, "INSERT INTO team_folders (team_id, path, access, added_by, added_at) VALUES ($t, $p, 'readwrite', 'person', 't'), ($t, $o, 'read', 'person', 't');",
            ("$t", _alpha), ("$p", Work), ("$o", Other));
        using (var c = Db.Open(_source.ConnectionString))
        {
            TeamBindings.Bind(c, null, _alpha, TeamBindings.TeamFolder, Work, Work);
            TeamBindings.Bind(c, null, _alpha, TeamBindings.TeamFolder, Other, Other);
        }
        var file = Export();
        var folders = Manifest(file)["approvals"]!["folders"]!.AsArray();
        Assert.Contains(folders, f => f!["binding"]!.GetValue<string>() == Work && f["access"]!.GetValue<string>() == "readwrite");
        using (var zip = ZipFile.OpenRead(file)) Assert.Null(zip.GetEntry("db/team_folders.jsonl")); // never with the source's paths

        var here = Directory.CreateDirectory(Path.Combine(_dir, "mapped")).FullName;
        var result = Import(file, binding => binding == Work ? here : null);

        Assert.Equal(1, Scalar(_target, "SELECT count(*) FROM team_folders WHERE team_id = $t;", ("$t", result.TeamId)));
        Assert.Equal(1, Scalar(_target, "SELECT count(*) FROM team_folders WHERE team_id = $t AND path = $p AND access = 'readwrite' AND added_via = 'import';",
            ("$t", result.TeamId), ("$p", here)));
        using (var c = Db.Open(_target.ConnectionString))
        {
            Assert.Equal(here, TeamBindings.HostPath(c, result.TeamId, TeamBindings.TeamFolder, Work));
            Assert.Null(TeamBindings.HostPath(c, result.TeamId, TeamBindings.TeamFolder, Other));
        }
        Assert.Contains($"Map the folder {Other} to a folder on this computer; until then the members cannot use it", result.Needs);
    }

    [Fact]
    public void AFolderNeedLine_NeverHoldsASecretOfTheFilesBinding()
    {
        var secret = "hunter" + "2";
        var odd = $"https://user:{secret}@example.test/x";
        Exec(_source, "INSERT INTO team_folders (team_id, path, access, added_by, added_at) VALUES ($t, $p, 'read', 'person', 't');", ("$t", _alpha), ("$p", odd));
        using (var c = Db.Open(_source.ConnectionString)) TeamBindings.Bind(c, null, _alpha, TeamBindings.TeamFolder, odd, odd);

        var result = Import(Export(), _ => null);

        Assert.DoesNotContain(result.Needs, n => n.Contains(secret, StringComparison.Ordinal));
        Assert.Contains(result.Needs, n => n.StartsWith("Map the folder ", StringComparison.Ordinal) && n.Contains("example.test", StringComparison.Ordinal));
    }

    [Fact]
    public void WithNoMapping_AFolderThatExistsHere_MapsToItself()
    {
        var shared = Directory.CreateDirectory(Path.Combine(_dir, "shared")).FullName;
        Exec(_source, "INSERT INTO team_folders (team_id, path, access, added_by, added_at) VALUES ($t, $p, 'read', 'person', 't');", ("$t", _alpha), ("$p", shared));
        var result = Import(Export());
        Assert.Equal(1, Scalar(_target, "SELECT count(*) FROM team_folders WHERE team_id = $t AND path = $p;", ("$t", result.TeamId), ("$p", shared)));
    }

    [Fact]
    public void TheManifestNeeds_NameThePrograms_TheAgents_TheConnections_AndTheFolders()
    {
        using (var s = _source.OpenStore()) s.AddMember(_alpha, "Ada", Yawble.Core.Bus.MemberRole.Manager, "claude");
        Exec(_source, "INSERT INTO member_settings (member_id, model, updated_at) SELECT id, 'opus-x', 't' FROM members WHERE name = 'Ada' ON CONFLICT (member_id) DO UPDATE SET model = excluded.model;");
        var tasks = SourceTasks;
        var build = tasks.Save(_alpha, HostTaskDef.Make("build", "dotnet", ["test"],
            envFromConnections: [new EnvBinding("TOKEN", "conn-1", "token", "Deploy")]), "person");
        tasks.SetNeeds(build.Id, new TeamProgramNeed { Name = "build", Program = "dotnet", Toolchains = [new() { Name = "dotnet", MinVersion = "10" }] });
        Exec(_source, "INSERT INTO team_folders (team_id, path, access, added_by, added_at) VALUES ($t, 'D:\\work', 'read', 'person', 't');", ("$t", _alpha));

        var file = Export();
        var needs = TeamNeeds.Parse(Manifest(file)["needs"]!.ToJsonString());
        var program = Assert.Single(needs.Programs);
        Assert.Equal(("build", "dotnet", "main"), (program.Name, program.Program, program.Repo));
        Assert.Equal(("dotnet", "10"), (program.Toolchains.Single().Name, program.Toolchains.Single().MinVersion));
        var agent = Assert.Single(needs.Agents);
        Assert.Equal(("Ada", "claude", "opus-x"), (agent.Member, agent.Cli, agent.Model));
        var connection = Assert.Single(needs.Connections);
        Assert.Equal(("conn-1", "Deploy", false), (connection.Id, connection.Name, connection.CarriedSealed));
        var folder = Assert.Single(needs.Folders);
        Assert.Equal((@"D:\work", @"D:\work"), (folder.Binding, folder.SourcePath));

        // The preview reads them back for the dependency check.
        var preview = TeamPackageImport.Preview(file, _target.ConnectionString, null, _ => null);
        Assert.Equal("build", preview.Needs.Programs.Single().Name);
        Assert.NotNull(preview.Approvals);
    }

    [Fact]
    public void WhatIsThisComputersOwn_IsNotCarried_TheChecklistApprovalsAndFolderRowsAndAWaitingState()
    {
        using (var c = Db.Open(_source.ConnectionString))
        {
            var (_, skipped) = TeamPackageSchema.Plan(c);
            foreach (var table in new[] { "team_ready_items", "host_task_approvals", "team_folders" })
                Assert.Contains(skipped, s => s.Table == table);
        }
        Exec(_source, "INSERT INTO team_ready_items (team_id, kind, name, subject, fails, fix, created_at) VALUES ($t, 'signIn', 'claude', '', 'f', 'x', 't');", ("$t", _alpha));
        var tasks = SourceTasks;
        var build = tasks.Save(_alpha, HostTaskDef.Make("build", "dotnet", ["test"]), "person");
        tasks.SetNeeds(build.Id, new TeamProgramNeed { Name = "build", Program = "dotnet", Toolchains = [new() { Name = "dotnet" }] });
        tasks.SetWaiting(build.Id, "waiting: the .NET SDK");

        var file = Export();
        using (var zip = ZipFile.OpenRead(file)) Assert.Null(zip.GetEntry("db/team_ready_items.jsonl"));
        var result = Import(file);

        Assert.Equal(0, Scalar(_target, "SELECT count(*) FROM team_ready_items;"));
        var target = TargetTasks;
        var arrived = target.Task(result.TeamId, "build")!;
        Assert.Equal("dotnet", target.Needs(arrived.Id)!.Toolchains.Single().Name); // what it needs goes with it
        Assert.Null(target.Waiting(arrived.Id)); // what it waited for there is checked again here
    }

    [Fact]
    public void ABrokenPin_CarriesNoApproval()
    {
        var parsed = CarriedApprovals.Parse(JsonNode.Parse("""{"programs":[{"name":"build","pin":{"files":[{"nopath":1}]}}]}"""));
        Assert.Null(Assert.Single(parsed!.Programs).Pin);
        Assert.Null(CarriedApprovals.Parse(null)); // a package from before approvals were carried
    }
}
