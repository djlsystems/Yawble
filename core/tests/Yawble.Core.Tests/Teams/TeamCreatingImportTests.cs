using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Storage;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// What a move that creates changes in how a team's programs arrive: no carried approval or pin (the program asks until the person allows it
/// again), and each binding to a Connection kept by the package's key so it is bound only through the id map of the creation, never by name. A
/// file import and a move as today are unchanged. Two real databases, no git.
/// </summary>
public class TeamCreatingImportTests : IDisposable
{
    private readonly string _dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-creating-" + Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly TempDb _source = new();
    private readonly TempDb _target = new();
    private readonly long _alpha;
    private const long TwilioHere = 41;

    public TeamCreatingImportTests()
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

    private static void Exec(TempDb db, string sql, params (string, object?)[] args)
    {
        using var c = Db.Open(db.ConnectionString);
        c.Exec(sql, args);
    }

    /// <summary>The source: a program "build" with an Always allow reading Connection 7 and Connection 8, a program "plain" with neither.</summary>
    private string Export()
    {
        var tasks = new HostTaskStore(_source.ConnectionString, TimeProvider.System);
        var build = tasks.Save(_alpha, HostTaskDef.Make("build", "tool", ["run"]) with
        {
            EnvFromConnections = [new EnvBinding("TWILIO", "7", "token", "Twilio"), new EnvBinding("OTHER", "8", "token", "Other")],
        }, "person");
        tasks.SetApproval(build.Id, "dh-source", "fh-source", "{}", "[]", "c0ffee", new Yawble.Core.Provenance.Actor("app", "person"));
        tasks.Save(_alpha, HostTaskDef.Make("plain", "tool", ["lint"]), "person");
        var root = Directory.CreateDirectory(Path.Combine(_dir, "source-team")).FullName;
        var file = Path.Combine(_dir, "alpha.yawble-team");
        TeamPackage.Export(_source.ConnectionString, _alpha, file, new ExportSource(root, null, []), new NoGit(), pins: new Dictionary<string, CarriedPin> { ["build"] = Pin });
        return file;
    }

    private ImportResult Import(string file, bool creating)
    {
        var app = Directory.CreateDirectory(Path.Combine(_dir, "target-app" + (creating ? "-c" : ""))).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(_dir, "target-temp" + (creating ? "-c" : ""))).FullName;
        return TeamPackageImport.Apply(file, _target.ConnectionString, creating ? "Moved" : null, new ImportContext
        {
            AppRoot = app, DataDir = Path.Combine(app, "data"), BranchPartRefusal = _ => null, KeyTaken = _ => false, FolderTaken = _ => false,
            Bundler = new NoGit(), TempDir = temp, CarriedBy = "person", Creating = creating,
        });
    }

    private HostTaskStore TargetTasks => new(_target.ConnectionString, TimeProvider.System);

    private JsonArray RawBindings(long team, string name)
    {
        using var c = Db.Open(_target.ConnectionString);
        return (JsonArray)JsonNode.Parse(c.Query("SELECT env_from_connections FROM host_tasks WHERE team_id = $t AND name = $n;", r => r.GetString(0), ("$t", team), ("$n", name)).Single())!;
    }

    private void TargetHasOldConnectionsOfTheSameNames()
    {
        Exec(_target, "INSERT INTO connections (id, name, store_key, kind, fields, created_at, updated_at) VALUES ($i, 'Twilio', 'old', 'secret', '[]', '2026-01-01', '2026-01-01');", ("$i", TwilioHere));
        Exec(_target, "INSERT INTO connections (id, name, store_key, kind, fields, created_at, updated_at) VALUES (42, 'Other', 'old2', 'secret', '[]', '2026-01-01', '2026-01-01');");
    }

    [Fact]
    public void AMoveThatCreates_BringsAProgramWithoutItsApproval_AndSaysItIsOff_AFileImportStillCarriesIt()
    {
        var file = Export();
        var moved = Import(file, creating: true);
        var tasks = TargetTasks;
        Assert.NotNull(tasks.Task(moved.TeamId, "build"));
        Assert.Null(tasks.Approval(tasks.Task(moved.TeamId, "build")!.Id));
        Assert.Contains(moved.Needs, n => n.StartsWith("build asks before each run until you allow it always", StringComparison.Ordinal));

        // today's behaviour, unchanged: a file import carries the approval as a pin, and says nothing about it being off
        using var other = new TempDb();
        var app = Directory.CreateDirectory(Path.Combine(_dir, "file-app")).FullName;
        var imported = TeamPackageImport.Apply(file, other.ConnectionString, null, new ImportContext
        {
            AppRoot = app, DataDir = Path.Combine(app, "data"), BranchPartRefusal = _ => null, KeyTaken = _ => false, FolderTaken = _ => false,
            Bundler = new NoGit(), TempDir = Directory.CreateDirectory(Path.Combine(_dir, "file-temp")).FullName, CarriedBy = "person",
        });
        var fileTasks = new HostTaskStore(other.ConnectionString, TimeProvider.System);
        Assert.NotNull(fileTasks.Approval(fileTasks.Task(imported.TeamId, "build")!.Id));
        Assert.DoesNotContain(imported.Needs, n => n.Contains("asks before each run until you allow it always", StringComparison.Ordinal));
    }

    [Fact]
    public void ABindingOfAMoveThatCreates_KeepsThePackagesKey_AFileImportsBindingDoesNot()
    {
        var file = Export();
        var moved = Import(file, creating: true);
        var build = RawBindings(moved.TeamId, "build");
        Assert.Equal(["connection:7", "connection:8"], build.Select(b => (string)b!["connectionKey"]!));
        Assert.All(build, b => Assert.Equal("", (string)b!["connectionId"]!));
        // the program still reads as a program with open bindings
        Assert.All(TargetTasks.Task(moved.TeamId, "build")!.Def.EnvFromConnections, b => Assert.True(b.IsOpen));

        using var other = new TempDb();
        var app = Directory.CreateDirectory(Path.Combine(_dir, "file-app")).FullName;
        var imported = TeamPackageImport.Apply(file, other.ConnectionString, null, new ImportContext
        {
            AppRoot = app, DataDir = Path.Combine(app, "data"), BranchPartRefusal = _ => null, KeyTaken = _ => false, FolderTaken = _ => false,
            Bundler = new NoGit(), TempDir = Directory.CreateDirectory(Path.Combine(_dir, "file-temp")).FullName, CarriedBy = "person",
        });
        using var c = Db.Open(other.ConnectionString);
        var raw = (JsonArray)JsonNode.Parse(c.Query("SELECT env_from_connections FROM host_tasks WHERE team_id = $t AND name = 'build';", r => r.GetString(0), ("$t", imported.TeamId)).Single())!;
        Assert.All(raw, b => Assert.Null(b!["connectionKey"]));
    }

    [Fact]
    public void WhenTheOriginalTeamIsHereWithTheSameProgramAndBinding_ACopyKeepsItWorking_AMoveThatCreatesOpensEveryBindingWithItsKey()
    {
        var file = Export();
        var original = TeamPackageImport.Apply(file, _target.ConnectionString, null, ContextFor("first", creating: false));
        // the original here has the program with the very same binding, working
        Exec(_target, "UPDATE host_tasks SET env_from_connections = $e WHERE team_id = $t AND name = 'build';",
            ("$e", """[{"name":"TWILIO","connectionId":"7","field":"token","connectionName":"Twilio"},{"name":"OTHER","connectionId":"8","field":"token","connectionName":"Other"}]"""), ("$t", original.TeamId));

        var copy = TeamPackageImport.Apply(file, _target.ConnectionString, "Copy", ContextFor("copy", creating: false), newKey: "CPY", asCopy: true);
        Assert.Equal(["7", "8"], TargetTasks.Task(copy.TeamId, "build")!.Def.EnvFromConnections.Select(b => b.ConnectionId));   // today's exception, unchanged

        var moved = TeamPackageImport.Apply(file, _target.ConnectionString, "Moved", ContextFor("moved", creating: true), newKey: "MVD", asCopy: true);
        var bindings = RawBindings(moved.TeamId, "build");
        Assert.Equal(["connection:7", "connection:8"], bindings.Select(b => (string)b!["connectionKey"]!));
        Assert.All(bindings, b => Assert.Equal("", (string)b!["connectionId"]!));
    }

    private ImportContext ContextFor(string tag, bool creating)
    {
        var app = Directory.CreateDirectory(Path.Combine(_dir, "ctx-app-" + tag)).FullName;
        return new ImportContext
        {
            AppRoot = app, DataDir = Path.Combine(app, "data"), BranchPartRefusal = _ => null, KeyTaken = _ => false, FolderTaken = _ => false,
            Bundler = new NoGit(), TempDir = Directory.CreateDirectory(Path.Combine(_dir, "ctx-temp-" + tag)).FullName, CarriedBy = "person", Creating = creating,
        };
    }

    [Fact]
    public void BindThroughIds_SetsABindingOnlyThroughTheIdMap_ASameNamedConnectionThatWasHereIsNeverRead_AndAnUnmappedOneStaysOpenByName()
    {
        TargetHasOldConnectionsOfTheSameNames();
        var moved = Import(Export(), creating: true);
        // the move made "Twilio (2)" (the name was taken) and did not map the other Connection
        Exec(_target, "INSERT INTO connections (id, name, store_key, kind, fields, created_at, updated_at) VALUES (77, 'Twilio (2)', 'new', 'secret', '[]', '2026-01-01', '2026-01-01');");
        var ids = new Dictionary<string, long> { ["connection:7"] = 77 };

        using var c = Db.Open(_target.ConnectionString);
        var done = c.InTransaction(tx => TeamProgramBindings.BindThroughIds(c, tx, moved.TeamId, ids));

        Assert.Equal([new TeamProgramBindings.ProgramBinding("build", "TWILIO", "Twilio")], done.Bound);
        Assert.Equal([new TeamProgramBindings.ProgramBinding("build", "OTHER", "Other")], done.Open);
        var bindings = TargetTasks.Task(moved.TeamId, "build")!.Def.EnvFromConnections;
        var twilio = bindings.Single(b => b.Name == "TWILIO");
        Assert.Equal(("77", "Twilio (2)"), (twilio.ConnectionId, twilio.ConnectionName));   // never the old "Twilio" (41)
        Assert.NotEqual(TwilioHere.ToString(), twilio.ConnectionId);
        var other = bindings.Single(b => b.Name == "OTHER");
        Assert.True(other.IsOpen);
        Assert.Equal("Other", other.ConnectionName);
        // the old Connection of that name was here and was not taken: by name it would have been
        Assert.Null(RawBindings(moved.TeamId, "build").Select(b => b!["connectionKey"]).FirstOrDefault(k => k is not null));
    }

    [Fact]
    public void BindThroughIds_WithNoMapAtAll_LeavesEveryBindingOpen_AndNeverFallsBackToTheName()
    {
        TargetHasOldConnectionsOfTheSameNames();
        var moved = Import(Export(), creating: true);
        using var c = Db.Open(_target.ConnectionString);
        var done = c.InTransaction(tx => TeamProgramBindings.BindThroughIds(c, tx, moved.TeamId, new Dictionary<string, long>()));
        Assert.Empty(done.Bound);
        Assert.Equal(["OTHER", "TWILIO"], done.Open.Select(o => o.Variable).Order(StringComparer.Ordinal));
        Assert.All(TargetTasks.Task(moved.TeamId, "build")!.Def.EnvFromConnections, b => Assert.True(b.IsOpen));
    }

    [Fact]
    public void BindThroughIds_LeavesABindingThatAlreadyHasAConnectionAlone_AndAMappedIdWhoseConnectionIsGoneStaysOpen()
    {
        var moved = Import(Export(), creating: true);
        Exec(_target, "INSERT INTO connections (id, name, store_key, kind, fields, created_at, updated_at) VALUES (77, 'Twilio (2)', 'new', 'secret', '[]', '2026-01-01', '2026-01-01');");
        using var c = Db.Open(_target.ConnectionString);
        var first = c.InTransaction(tx => TeamProgramBindings.BindThroughIds(c, tx, moved.TeamId, new Dictionary<string, long> { ["connection:7"] = 77, ["connection:8"] = 999 }));
        Assert.Equal(["TWILIO"], first.Bound.Select(b => b.Variable));
        Assert.Equal(["OTHER"], first.Open.Select(b => b.Variable));
        // run again: the bound one is not touched, the open one is reported again (its key was dropped, so it is open by name)
        var again = c.InTransaction(tx => TeamProgramBindings.BindThroughIds(c, tx, moved.TeamId, new Dictionary<string, long> { ["connection:7"] = 5 }));
        Assert.Empty(again.Bound);
        Assert.Equal(["OTHER"], again.Open.Select(b => b.Variable));
        Assert.Equal("77", TargetTasks.Task(moved.TeamId, "build")!.Def.EnvFromConnections.Single(b => b.Name == "TWILIO").ConnectionId);
    }
}
