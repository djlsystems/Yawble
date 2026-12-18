using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Sandboxing;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Ui;
using Xunit;
using PolicyMember = Yawble.Core.Policy.MemberRef;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// A team's stored folder (0100 teams.folder): the migration gives every team its folder as it was (its name); every path
/// of the team (its root, its members' folders, its clone folder, the run layout's grants and denials) is built from it;
/// a new team's folder is named after its key, a digit added when a team or a folder on disk has the name or the name is a
/// device name, with team.json holding its uid. Existing folders are never renamed. Fakes only: temp SQLite files and
/// temp folders, a scripted runner, no git.
/// </summary>
public class TeamFolderTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ------------------------------------------------------------------ the migration

    [Fact]
    public void TheMigration_GivesEveryTeamItsFolderAsItWas_ItsName_AndNoKeptBranchPart()
    {
        using var db = new TempDb();
        using (var c = new SqliteConnection(db.ConnectionString))
        {
            c.Open();
            // Back to the schema before 0100: no folder, no branch_name, not applied. Teams written by raw SQL, as then.
            Exec(c, """
                DROP INDEX ux_teams_folder;
                ALTER TABLE teams DROP COLUMN folder; ALTER TABLE teams DROP COLUMN branch_name;
                DELETE FROM schema_migrations WHERE name = '0100_team_folders';
                INSERT INTO teams (id, name, created_at) VALUES (1, 'Web Platform', '2025-01-01T00:00:00Z'), (2, 'ops', '2025-01-02T00:00:00Z'), (4, 'Équipe', '2025-01-03T00:00:00Z');
                """);
        }
        Assert.Contains("0100_team_folders", SchemaMigrator.Migrate(db.ConnectionString));
        using var store = new BusStore(db.ConnectionString);
        Assert.Equal("Web Platform", store.TeamFolder(1));
        Assert.Equal("ops", store.TeamFolder(2));
        Assert.Equal("Équipe", store.TeamFolder(4));
        Assert.All(new long[] { 1, 2, 4 }, id => Assert.Null(store.TeamBranchName(id)));
        // Folder names are unique ignoring case.
        using var check = new SqliteConnection(db.ConnectionString);
        check.Open();
        Assert.Throws<SqliteException>(() => Exec(check, "UPDATE teams SET folder = 'OPS' WHERE id = 1;"));
    }

    // ------------------------------------------------------------------ paths

    [Fact]
    public void AnOldTeam_ItsPathsAreBuiltFromItsStoredFolder_ItsName_FoundInAnyLetterCase()
    {
        using var db = new TempDb();
        var app = Path.Combine(db.Dir, "app");
        long id;
        using (var store = db.OpenStore()) id = store.CreateTeam("Web Platform");
        var repos = new TeamRepos(app, db.ConnectionString);
        Assert.Equal("Web Platform", repos.FolderOf("Web Platform"));
        Assert.Equal(Path.Combine(app, "teams", "Web Platform"), repos.TeamRoot("Web Platform"));
        Assert.Equal(Path.Combine(app, "teams", "Web Platform"), repos.TeamRoot("web platform"));
        Assert.Equal(Path.Combine(app, "teams", "Web Platform", "members", "Ada"), repos.MemberRoot("WEB PLATFORM", "Ada"));
        Assert.Equal(Path.Combine(app, "repos", "Web Platform"), repos.ClonePathFor("Web Platform"));
        Assert.Equal(Path.Combine(app, "teams", "Web Platform", "repo"), repos.DefaultRepoPath("Web Platform"));
        // A name no team has yet (a team being made): the name itself.
        Assert.Equal(Path.Combine(app, "teams", "Not Yet"), repos.TeamRoot("Not Yet"));
        Assert.Equal(Path.Combine(app, "repos", "Not Yet"), repos.ClonePathFor("Not Yet"));
    }

    [Fact]
    public void ATeamWhoseFolderIsStored_ItsPathsFollowTheFolder_NotItsName()
    {
        using var db = new TempDb();
        var app = Path.Combine(db.Dir, "app");
        using (var store = db.OpenStore()) store.CreateTeam("Web Platform", folder: "WP");
        var repos = new TeamRepos(app, db.ConnectionString);
        Assert.Equal(Path.Combine(app, "teams", "WP"), repos.TeamRoot("Web Platform"));
        Assert.Equal(Path.Combine(app, "teams", "WP", "members", "Ada"), repos.MemberRoot("Web Platform", "Ada"));
        Assert.Equal(Path.Combine(app, "repos", "WP"), repos.ClonePathFor("Web Platform"));
        Assert.Equal(Path.Combine(app, "teams", "WP", TeamDocuments.Folder), Path.Combine(repos.TeamRoot("Web Platform"), TeamDocuments.Folder));
    }

    [Fact]
    public void AStoreMadeTeam_WhoseNameIsAnotherTeamsFolder_GetsADigit()
    {
        using var db = new TempDb();
        using var store = db.OpenStore();
        store.CreateTeam("Web Platform", folder: "WP");
        var wp = store.CreateTeam("wp");
        Assert.Equal("wp2", store.TeamFolder(wp));
    }

    [Fact]
    public void TheRunLayout_GrantsAndDeniesByTheTeamsFolders()
    {
        var root = OperatingSystem.IsWindows() ? @"C:\app" : "/app";
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var me = new PolicyMember("Web Platform", "Ada") { Folder = "WP" };
        var everyone = new[]
        {
            me,
            new PolicyMember("Web Platform", "Bo") { Folder = "WP" },
            new PolicyMember("Old Team", "Cy"), // no folder given: its name
        };
        var layout = RunLayout.Standard(TargetOsExtensions.Host, home, root, install, me, AgentCli.Claude,
            CliInstall.Missing(TargetOsExtensions.Host, Path.Combine(install, "bin"), "claude"), everyone);
        Assert.Equal(Path.Combine(root, "teams", "WP"), layout.TeamRoot);
        Assert.Equal(Path.Combine(root, "teams", "WP", "members", "Ada"), layout.MemberRoot);
        Assert.Equal(Path.Combine(root, "teams", "WP", "members", "Ada", "repo"), layout.ClonePath);
        Assert.Equal([Path.Combine(root, "teams", "WP", "members", "Bo")], layout.OtherMemberRoots);
        Assert.Equal([Path.Combine(root, "teams", "Old Team")], layout.OtherTeamRoots);
        Assert.Equal("Old Team", new PolicyMember("Old Team", "Cy").TeamFolder);
    }

    [Fact]
    public void TheLaunchersMemberDirectory_GivesEachMemberItsTeamsFolder()
    {
        using var db = new TempDb();
        using (var store = db.OpenStore())
        {
            var web = store.CreateTeam("Web Platform", folder: "WP");
            store.AddMember(web, "Ada", MemberRole.Member);
            var old = store.CreateTeam("Old Team");
            store.AddMember(old, "Cy", MemberRole.Member);
        }
        var directory = new SqliteMemberDirectory(db.ConnectionString);
        Assert.Equal("WP", directory.Find("web platform", "ada")!.Folder);
        Assert.Equal("Old Team", directory.Find("Old Team", "Cy")!.Folder);
        Assert.Equal(["WP", "Old Team"], directory.All().Select(m => m.TeamFolder));
    }

    [Fact]
    public void ThePolicyScreensLayout_UsesTheTeamsFolders()
    {
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\app\data" : "/app/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var layouts = new MemberLayouts(dataDir, install, home) { FolderOf = t => t == "Web Platform" ? "WP" : t };
        var ada = new MemberRow(1, 1, "Web Platform", "Ada", "member", "claude", "", "", "default");
        var cy = new MemberRow(2, 2, "Old Team", "Cy", "member", "claude", "", "", "default");
        var layout = layouts.For(ada, [ada, cy]);
        Assert.Equal(Path.Combine(layouts.AppDataRoot, "teams", "WP", "members", "Ada"), layout.MemberRoot);
        Assert.Equal([Path.Combine(layouts.AppDataRoot, "teams", "Old Team")], layout.OtherTeamRoots);
        Assert.Contains(Path.Combine(layouts.AppDataRoot, "teams", "WP"), layouts.Sample([ada, cy]).OtherTeamRoots);
    }

    // ------------------------------------------------------------------ new teams

    [Theory]
    [InlineData("WP", new string[0], new string[0], "WP")]
    [InlineData("WP", new[] { "WP" }, new string[0], "WP2")]          // a team has the folder
    [InlineData("WP", new[] { "wp", "WP2" }, new string[0], "WP3")]   // ignoring case
    [InlineData("WP", new string[0], new[] { "WP" }, "WP2")]          // a folder on disk
    [InlineData("CON", new string[0], new string[0], "CON2")]         // a Windows device name
    [InlineData("COM", new string[0], new string[0], "COM")]
    [InlineData("COM1", new string[0], new string[0], "COM12")]       // COM1 is a device, COM12 is not
    [InlineData("LPT", new[] { "LPT" }, new string[0], "LPT10")]      // LPT2 to LPT9 are devices
    public void APick_TakesTheKey_OrTheKeyWithTheSmallestFreeNumber(string key, string[] teams, string[] onDisk, string folder)
    {
        bool Taken(string f) => teams.Contains(f, StringComparer.OrdinalIgnoreCase) || onDisk.Contains(f, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(folder, TeamFolderNames.Pick(key, Taken));
    }

    [Fact]
    public async Task ANewTeam_GetsAFolderNamedAfterItsKey_WithTeamJsonHoldingItsUid()
    {
        await using var rig = await TeamRig.StartAsync();
        var id = await rig.Create("Web Platform");
        var key = rig.Store.TeamKey(id)!;
        Assert.Equal("WP", key.Key);
        Assert.Equal("WP", rig.Store.TeamFolder(id));
        var root = Path.Combine(rig.App, "teams", "WP");
        Assert.Equal(root, rig.Repos.TeamRoot("Web Platform"));
        Assert.Equal(Path.Combine(root, "members", "Manager"), rig.Repos.MemberRoot("Web Platform", "Manager"));
        Assert.Equal(Path.Combine(rig.App, "repos", "WP"), rig.Repos.ClonePathFor("Web Platform"));

        var marker = Path.Combine(root, TeamFolderNames.MarkerFile);
        Assert.True(File.Exists(marker));
        var json = JsonNode.Parse(File.ReadAllText(marker))!.AsObject();
        Assert.Equal(["uid"], json.Select(p => p.Key));
        Assert.Equal(key.Uid, json["uid"]!.GetValue<string>());
        Assert.Equal(Guid.Parse(key.Uid), TeamFolderNames.ReadMarker(root));
        Assert.False(Directory.Exists(Path.Combine(rig.App, "teams", "Web Platform")));
    }

    [Fact]
    public async Task ANewTeamsKeyFolder_ThatATeamOrAFolderOnDiskHas_GetsADigit_AndNoFolderIsTouched()
    {
        await using var rig = await TeamRig.StartAsync();
        // An old team whose folder is its name, PLATFORM in another case; a folder on disk named like a key; a repos clone.
        using (var store = rig.Db.OpenStore()) store.CreateTeam("Platform");
        Directory.CreateDirectory(Path.Combine(rig.App, "teams", "DS"));
        File.WriteAllText(Path.Combine(rig.App, "teams", "DS", "keep.txt"), "someone's");
        Directory.CreateDirectory(Path.Combine(rig.App, "repos", "OPS"));

        var platform = await rig.Create("Platform Two", "platform");
        var ds = await rig.Create("Data Science");
        var ops = await rig.Create("Ops");
        Assert.Equal(("PLATFORM", "PLATFORM2"), (rig.Store.TeamKey(platform)!.Key, rig.Store.TeamFolder(platform)));
        Assert.Equal(("DS", "DS2"), (rig.Store.TeamKey(ds)!.Key, rig.Store.TeamFolder(ds)));
        Assert.Equal(("OPS", "OPS2"), (rig.Store.TeamKey(ops)!.Key, rig.Store.TeamFolder(ops)));
        Assert.Equal("someone's", File.ReadAllText(Path.Combine(rig.App, "teams", "DS", "keep.txt")));
        Assert.False(File.Exists(Path.Combine(rig.App, "teams", "DS", TeamFolderNames.MarkerFile)));
        Assert.True(File.Exists(Path.Combine(rig.App, "teams", "DS2", TeamFolderNames.MarkerFile)));
        Assert.Equal(Path.Combine(rig.App, "teams", "Platform"), rig.Repos.TeamRoot("Platform"));
    }

    [Fact]
    public async Task ADeletedTeamsKeyFolder_IsRemovedWithIt()
    {
        await using var rig = await TeamRig.StartAsync();
        var id = await rig.Create("Web Platform");
        Assert.True(Directory.Exists(Path.Combine(rig.App, "teams", "WP")));
        await rig.Call("teams.delete", new { teamId = id, confirm = "Web Platform" });
        Assert.False(Directory.Exists(Path.Combine(rig.App, "teams", "WP")));
    }

    [Fact]
    public void AMarker_ThatIsMissingOrUnreadable_GivesNoUid()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-marker-").FullName;
        try
        {
            Assert.Null(TeamFolderNames.ReadMarker(dir));
            File.WriteAllText(Path.Combine(dir, TeamFolderNames.MarkerFile), "{ not json");
            Assert.Null(TeamFolderNames.ReadMarker(dir));
            File.WriteAllText(Path.Combine(dir, TeamFolderNames.MarkerFile), "{\"uid\": \"nope\"}");
            Assert.Null(TeamFolderNames.ReadMarker(dir));
            var uid = Guid.CreateVersion7();
            TeamFolderNames.WriteMarker(Path.Combine(dir, "new"), uid);
            Assert.Equal(uid, TeamFolderNames.ReadMarker(Path.Combine(dir, "new")));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}

/// <summary>
/// A core for the team folder and rename tests: a temp database, the app's data folder under it, team repositories over
/// it, a scripted runner, and the window's RPCs through the real dispatcher with the audit.
/// </summary>
internal sealed class TeamRig : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public TempDb Db { get; } = new();
    public string App => Path.Combine(Db.Dir, "app");
    public TeamRepos Repos { get; private set; } = null!;
    public BusEngine Engine { get; private set; } = null!;
    public BusStore Store { get; private set; } = null!;
    public ScriptedRunner Runner { get; } = new();
    public RpcDispatcher Rpc { get; private set; } = null!;
    public AuditLog Audit { get; private set; } = null!;

    public static async Task<TeamRig> StartAsync()
    {
        var rig = new TeamRig();
        rig.Repos = new TeamRepos(rig.App, rig.Db.ConnectionString);
        rig.Store = rig.Db.OpenStore();
        rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString), rig.Runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Repos = rig.Repos });
        await rig.Engine.StartAsync(Ct);
        var terminals = new TerminalHub(new AppEvents());
        var policies = new PolicyStore(rig.Db.ConnectionString);
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = Path.Combine(rig.App, "data");
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(rig.Engine, policies, new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, rig.Engine), terminals, 16_384);
        rig.Audit = new AuditLog(rig.Db.ConnectionString);
        rig.Rpc = new RpcDispatcher(new SandboxPlatformInfo(), () => [], ui: ui, audit: rig.Audit);
        return rig;
    }

    public async Task<JsonNode?> Call(string method, object? args = null, Actor? actor = null) =>
        await WireId.WithTeamNumberAsync(Engine, method, Rpc.DispatchAsAsync(actor ?? Actor.Window, method, args is null ? null : System.Text.Json.JsonSerializer.SerializeToNode(args)!.AsObject(), Ct));

    public async Task<RpcException> Refused(string method, object? args = null) =>
        await Assert.ThrowsAsync<RpcException>(() => Call(method, args));

    public async Task<long> Create(string name, string? key = null) =>
        (await Call("teams.create", key is null
            ? new { noRepo = true, name, managerCli = "claude", members = Array.Empty<object>() }
            : (object)new { noRepo = true, name, managerCli = "claude", members = Array.Empty<object>(), key }))!["teamId"]!.GetValue<long>();

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        Store.Dispose();
        Db.Dispose();
    }
}
