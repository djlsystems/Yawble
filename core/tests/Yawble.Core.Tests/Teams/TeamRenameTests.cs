using Microsoft.Data.Sqlite;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Renaming a team (teams.rename): the name rules (non-empty, no '/', unique ignoring case; a change of letter case alone
/// is a rename), refused while anything of the team runs, nothing on disk moves (the folder, the key and the branches
/// stay), the rows linked by id are found under the new name, the bus's addresses follow it (work waiting to start still
/// starts, as the new name), and the audit records it. Each test names its teams uniquely: the kept branch parts are
/// the process's. Fakes only: temp SQLite files, a scripted runner, no git.
/// </summary>
public class TeamRenameTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Unique(string name) => $"{name} {Guid.NewGuid().ToString("N")[..6]}";

    private static async Task WaitFor(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!done())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("the condition did not come true");
            await Task.Delay(10, Ct);
        }
    }

    private static List<string> Strings(TempDb db, string sql)
    {
        using var c = new SqliteConnection(db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var list = new List<string>();
        while (r.Read()) list.Add(r.GetString(0));
        return list;
    }

    [Fact]
    public async Task ARename_ChangesTheName_KeepsTheKeyFolderAndUid_AndIsAudited()
    {
        await using var rig = await TeamRig.StartAsync();
        var old = Unique("Quokka Works");
        var id = await rig.Create(old, "QW");
        var before = rig.Store.TeamKey(id)!;
        var root = rig.Repos.TeamRoot(old);
        var renamed = Unique("Wombat Works");

        var answer = (await rig.Call("teams.rename", new { teamId = id, name = "  " + renamed + "  " }))!.AsObject();
        Assert.Equal(before.Uid, answer["teamId"]!.GetValue<string>());
        Assert.Equal(renamed, answer["name"]!.GetValue<string>());
        Assert.Equal("QW", answer["key"]!.GetValue<string>());
        Assert.Equal("QW", answer["folder"]!.GetValue<string>());

        Assert.Equal(renamed, rig.Store.Team(id)!.Name);
        var after = rig.Store.TeamKey(id)!;
        Assert.Equal((before.Key, before.Uid), (after.Key, after.Uid));
        Assert.Empty(after.Aliases);
        // Nothing on disk moved: the same folder, found by the new name.
        Assert.Equal(root, rig.Repos.TeamRoot(renamed));
        Assert.True(Directory.Exists(root));
        Assert.Equal(Guid.Parse(before.Uid), TeamFolderNames.ReadMarker(root));
        Assert.Contains((await rig.Engine.TeamsAsync(Ct)), t => t.Name == renamed);
        Assert.DoesNotContain((await rig.Engine.TeamsAsync(Ct)), t => t.Name == old);

        var audit = rig.Audit.Recent().First(r => r.Method == "teams.rename");
        Assert.Equal("done", audit.Outcome);
    }

    [Fact]
    public async Task AnOldTeamsFolderNamedAfterItsName_StaysWhereItIs()
    {
        await using var rig = await TeamRig.StartAsync();
        var old = Unique("Platypus");
        long id;
        using (var store = rig.Db.OpenStore()) id = store.CreateTeam(old); // as a team made before folders were stored
        var root = rig.Repos.TeamRoot(old);
        Assert.Equal(Path.Combine(rig.App, "teams", old), root);
        Directory.CreateDirectory(Path.Combine(root, "members", "Ada", "repo"));
        var renamed = Unique("Echidna");
        await rig.Engine.RenameTeamAsync(id, renamed, Ct);
        Assert.Equal(root, rig.Repos.TeamRoot(renamed));
        Assert.Equal(Path.Combine(root, "members", "Ada"), rig.Repos.MemberRoot(renamed, "Ada"));
        Assert.True(Directory.Exists(Path.Combine(root, "members", "Ada", "repo")));
        Assert.False(Directory.Exists(Path.Combine(rig.App, "teams", renamed)));
    }

    [Theory]
    [InlineData("", "bad_name")]
    [InlineData("   ", "bad_name")]
    [InlineData("Web/Platform", "bad_name")]
    [InlineData(null, "bad_name")]
    public async Task ABadName_IsRefused_AndNothingChanges(string? name, string code)
    {
        await using var rig = await TeamRig.StartAsync();
        var old = Unique("Numbat");
        var id = await rig.Create(old);
        var e = await rig.Refused("teams.rename", new { teamId = id, name });
        Assert.Equal(code, e.Code);
        Assert.Equal(old, rig.Store.Team(id)!.Name);
    }

    [Fact]
    public async Task AnotherTeamsName_InAnyLetterCase_IsRefused_ButTheTeamsOwnNameInAnotherCaseIsARename()
    {
        await using var rig = await TeamRig.StartAsync();
        var first = Unique("Bilby");
        var second = Unique("Dingo");
        var a = await rig.Create(first);
        var b = await rig.Create(second);
        var e = await rig.Refused("teams.rename", new { teamId = b, name = first.ToUpperInvariant() });
        Assert.Equal(("exists", $"there is already a team named '{first.ToUpperInvariant()}'. Choose another name."), (e.Code, e.Message));
        Assert.Equal(second, rig.Store.Team(b)!.Name);

        await rig.Call("teams.rename", new { teamId = a, name = first.ToLowerInvariant() });
        Assert.Equal(first.ToLowerInvariant(), rig.Store.Team(a)!.Name);
        // The same name changes nothing.
        var same = (await rig.Call("teams.rename", new { teamId = a, name = first.ToLowerInvariant() }))!;
        Assert.Equal(first.ToLowerInvariant(), same["name"]!.GetValue<string>());

        var none = await rig.Refused("teams.rename", new { teamId = 9999, name = "Anything" });
        Assert.Equal("no_such_team", none.Code);
    }

    [Fact]
    public async Task ARename_IsRefusedWhileAMemberRuns_WithItsName_AndGoesAheadOnceItEnds()
    {
        await using var rig = await TeamRig.StartAsync();
        var old = Unique("Wallaby");
        var id = await rig.Create(old);
        await rig.Engine.AddMemberAsync(old, "Ada", ct: Ct);
        var release = new TaskCompletionSource<RunResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Runner.On($"{old}/Ada", (_, _) => release.Task);
        await rig.Engine.PersonTellAsync(old, "Ada", "work on it", ct: Ct);
        await WaitFor(() => rig.Runner.Admitted.Any(r => r.Member.Name == "Ada"));

        var renamed = Unique("Kangaroo");
        var e = await rig.Refused("teams.rename", new { teamId = id, name = renamed });
        Assert.Equal("busy", e.Code);
        Assert.Equal($"'{old}' cannot be renamed while Ada is running. Wait for that to finish, or stop it, then try again. Nothing was changed.", e.Message);
        Assert.Equal(old, rig.Store.Team(id)!.Name);

        release.SetResult(RunResult.Ok);
        // Once the run (and the Manager's run its end wakes) is over, the rename goes ahead.
        var until = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try { await rig.Call("teams.rename", new { teamId = id, name = renamed }); break; }
            catch (Yawble.Core.Ipc.RpcException busy) when (busy.Code == "busy" && DateTime.UtcNow < until) { await Task.Delay(10, Ct); }
        }
        Assert.Equal(renamed, rig.Store.Team(id)!.Name);
    }

    [Fact]
    public async Task WorkWaitingToStart_StillStartsAfterARename_AsTheNewName_AndTheBusFollowsTheName()
    {
        await using var rig = await TeamRig.StartAsync();
        var old = Unique("Koala");
        var id = await rig.Create(old);
        await rig.Engine.AddMemberAsync(old, "Ada", ct: Ct);
        await rig.Engine.PauseTeamAsync(old, Ct);
        var told = await rig.Engine.PersonTellAsync(old, "Ada", "after the rename", ct: Ct);

        var renamed = Unique("Possum");
        await rig.Engine.RenameTeamAsync(id, renamed, Ct);

        // The bus's addresses and the log follow the name; nothing is left under the old one.
        Assert.Equal([$"{renamed}/Ada"], Strings(rig.Db, $"SELECT DISTINCT subscriber FROM pending_deliveries WHERE subscriber LIKE '%/Ada'"));
        Assert.Contains($"{renamed}/Ada", Strings(rig.Db, "SELECT subscriber FROM cursors"));
        Assert.Contains($"{MessageTypes.InstructionPrefix}{renamed}/Ada", Strings(rig.Db, $"SELECT type FROM subscriptions WHERE subscriber = '{renamed}/Ada'"));
        Assert.Empty(Strings(rig.Db, $"SELECT subscriber FROM subscriptions WHERE subscriber LIKE '{old}/%'"));
        Assert.Equal($"{MessageTypes.InstructionPrefix}{renamed}/Ada", Strings(rig.Db, $"SELECT type FROM messages WHERE seq = {told.Seq}").Single());
        Assert.Empty(Strings(rig.Db, $"SELECT source FROM messages WHERE source LIKE '{old}/%' OR type LIKE '%{old}/%'"));
        Assert.Equal(renamed, rig.Store.MemberBySubscriber($"{renamed}/Ada")!.Team);
        Assert.Null(rig.Store.MemberBySubscriber($"{old}/Ada"));

        // The deliverable the tell made is found by the team's id under the new name; its name column follows.
        Assert.Contains(rig.Store.DeliverablesOf(renamed, -1), d => d.Id == told.CorrelationId);
        Assert.Equal([renamed.ToLowerInvariant()], Strings(rig.Db, $"SELECT team FROM deliverable_teams WHERE deliverable = {told.CorrelationId}"));

        await rig.Engine.ResumeTeamAsync(renamed, Ct);
        await WaitFor(() => rig.Runner.Admitted.Any(r => r.Member.Name == "Ada"));
        var run = rig.Runner.Admitted.Single(r => r.Member.Name == "Ada");
        Assert.Equal(renamed, run.Member.Team);
        Assert.Contains("after the rename", run.Items[0].Payload);
    }

    [Fact]
    public async Task TheBranchesKeepTheirNames_AcrossARestart_AndADeleteForgetsThem()
    {
        await using var rig = await TeamRig.StartAsync();
        var old = Unique("Quoll");
        var id = await rig.Create(old);
        var teamBranch = TeamRepos.TeamBranchFor(old);
        var adaBranch = TeamRepos.BranchFor(old, "Ada");
        var renamed = Unique("Dunnart");
        await rig.Engine.RenameTeamAsync(id, renamed, Ct);

        Assert.Equal(teamBranch, TeamRepos.TeamBranchFor(renamed));
        Assert.Equal(adaBranch, TeamRepos.BranchFor(renamed, "Ada"));
        Assert.Equal(TeamRepos.SlugOf(old), rig.Store.TeamBranchName(id));

        // A second rename keeps the first name's part.
        var third = Unique("Bettong");
        await rig.Engine.RenameTeamAsync(id, third, Ct);
        Assert.Equal(teamBranch, TeamRepos.TeamBranchFor(third));
        Assert.Equal(TeamRepos.SlugOf(renamed), TeamRepos.BranchPartOf(renamed)); // the name it no longer has: its own part

        // The app starts again: the kept part is read from the database.
        TeamRepos.KeepBranchPart(third, null);
        _ = new TeamRepos(rig.App, rig.Db.ConnectionString);
        Assert.Equal(teamBranch, TeamRepos.TeamBranchFor(third));

        await rig.Call("teams.delete", new { teamId = id, confirm = third });
        Assert.Equal(TeamRepos.TeamBranchPrefix + TeamRepos.SlugOf(third), TeamRepos.TeamBranchFor(third));
    }

    [Fact]
    public void TheStoresRename_RewritesOnlyTheTeamsOwnAddresses_AndLeavesAnotherTeamAlone()
    {
        using var db = new TempDb();
        using var store = db.OpenStore();
        var a = store.CreateTeam("Alpha");
        var ab = store.CreateTeam("Alphabet");
        store.AddMember(a, "Ada", MemberRole.Member);
        store.AddMember(ab, "Ada", MemberRole.Member);
        using (var c = new SqliteConnection(db.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = """
                INSERT INTO subscriptions (subscriber, type) VALUES ('Alpha/Ada', 'agent.instruction.Alpha/Ada'), ('Alphabet/Ada', 'agent.instruction.Alphabet/Ada');
                INSERT INTO cursors (subscriber, position) VALUES ('alpha/ada', 0), ('Alphabet/Ada', 0);
                """;
            cmd.ExecuteNonQuery();
        }
        store.InTransaction(() => store.RenameTeam(a, "Omega"));
        Assert.Equal(["Alphabet/Ada", "Omega/Ada"], Strings(db, "SELECT subscriber FROM subscriptions ORDER BY subscriber"));
        Assert.Equal(["agent.instruction.Alphabet/Ada", "agent.instruction.Omega/Ada"], Strings(db, "SELECT type FROM subscriptions ORDER BY type"));
        Assert.Equal(["Alphabet/Ada", "Omega/Ada"], Strings(db, "SELECT subscriber FROM cursors ORDER BY subscriber")); // any letter case
        Assert.Equal("Alphabet", store.Team(ab)!.Name);
    }
}
