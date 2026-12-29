using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Starting a member's branch again, milestone one: the plan and its token with every fact, the refusals the plan decides,
/// the backups list, and that a confirm with a valid token changes nothing yet. Throwaway repositories in temp folders only.
/// A test that reads the member's clone through git's local transport skips inside an agent's sandbox.
/// </summary>
public class BranchRestartPlanTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Id = ["-c", "user.name=Person", "-c", "user.email=p@example.invalid"];

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static string? Rev(string repo, string reference)
    {
        var r = AgentGit.Run(repo, Path.GetTempPath(), "rev-parse", "--verify", "-q", reference);
        return r.ExitCode == 0 ? r.Stdout : null;
    }

    private static string Commit(string repo, string file, string text)
    {
        File.WriteAllText(Path.Combine(repo, file), text);
        AgentGit.Host(repo, "add", file);
        AgentGit.Host(repo, [.. Id, "commit", "-q", "-m", file]);
        return AgentGit.Host(repo, "rev-parse", "HEAD");
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(from)) Copy(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    private sealed record Rig(TeamsFixture F, MemberRef Ada, MemberRef Ben, string Picked, string? Bare, string Trunk, string AdaClone, string AdaBranch, string BenBranch);

    /// <summary>
    /// Team Alpha on a person's repository; Ada and Ben have clones, made by copying the repository (no git transport), each on
    /// its own branch at the base commit.
    /// </summary>
    private static async Task<Rig> RigAsync(TeamsFixture f, bool origin = true)
    {
        var (_, ada, ben) = f.Team();
        // An origin that is only a remote entry and a remote-tracking ref: nothing here runs git's transport.
        var picked = Path.Combine(f.Db.Dir, "local-repo");
        string? bare = null;
        Directory.CreateDirectory(picked);
        AgentGit.Host(picked, "init", "-q", "-b", "trunk");
        var first = Commit(picked, "README.md", "# service\n");
        if (origin)
        {
            bare = Path.Combine(f.Db.Dir, "origin.git");
            AgentGit.Host(f.Db.Dir, "init", "-q", "--bare", bare);
            AgentGit.Host(picked, "remote", "add", "origin", bare);
            AgentGit.Host(picked, "update-ref", "refs/remotes/origin/trunk", first);
        }
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", picked, Ct);
        var repo = f.Repos.RepoOf(ada.TeamId)!;
        foreach (var m in new[] { ada, ben })
        {
            var path = f.Repos.CheckoutOf(m, repo).ClonePath;
            Copy(picked, path);
            if (origin) AgentGit.Host(path, "remote", "remove", "origin");
            AgentGit.Host(path, "switch", "-q", "-c", TeamRepos.BranchFor("Alpha", m.Name));
        }
        // The clone rows a first run records (PrepareAsync does the same after its clone, which needs git's transport).
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(f.Db.ConnectionString))
        {
            conn.Open();
            foreach (var m in new[] { ada, ben })
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO member_clones (member_id, path, branch, created_at) VALUES ($m, $p, $b, '2026-12-26T00:00:00Z');";
                cmd.Parameters.AddWithValue("$m", m.Id);
                cmd.Parameters.AddWithValue("$p", f.Repos.CheckoutOf(m, repo).ClonePath);
                cmd.Parameters.AddWithValue("$b", TeamRepos.BranchFor("Alpha", m.Name));
                cmd.ExecuteNonQuery();
            }
        }
        return new Rig(f, ada, ben, picked, bare, AgentGit.Host(picked, "rev-parse", "trunk"), f.Repos.CheckoutOf(ada, repo).ClonePath,
            TeamRepos.BranchFor("Alpha", "Ada"), TeamRepos.BranchFor("Alpha", "Ben"));
    }

    private static Func<CancellationToken, Task<string?>> Idle => _ => Task.FromResult<string?>(null);

    private static Task<RestartAnswer> Plan(Rig r, string? confirm = null, string member = "Ada") =>
        r.F.Repos.GitBranchRestartAsync(r.Ada.TeamId, "Alpha", null, member, Idle, confirm, Ct);

    /// <summary>Ada's team copy gets one commit of its own (in the person's repository; trunk stays checked out).</summary>
    private static string AdaTeamCommit(Rig r)
    {
        AgentGit.Host(r.Picked, "switch", "-q", "-c", r.AdaBranch, r.Trunk);
        var sha = Commit(r.Picked, "ada.txt", "ada");
        AgentGit.Host(r.Picked, "switch", "-q", "trunk");
        return sha;
    }

    private static void WriteManifest(Rig r, string id, string phase, string member = "Ada")
    {
        var m = new RestartManifest
        {
            Id = id, TeamId = r.Ada.TeamId, Team = "Alpha", Member = member, Repo = "main", Branch = r.AdaBranch, BaseBranch = "trunk",
            BaseSha = r.Trunk, TeamSha = r.Trunk, At = "2026-12-26T10:00:00Z", Phase = phase,
        };
        var dir = Path.Combine(r.F.Repos.BranchRestartsRoot, id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, TeamRepos.RestartManifestFile), JsonSerializer.Serialize(m, Web));
    }

    private static void NothingChanged(Rig r, string? teamAda)
    {
        Assert.Equal(teamAda, Rev(r.Picked, "refs/heads/" + r.AdaBranch));
        Assert.True(Directory.Exists(Path.Combine(r.AdaClone, ".git")));
        Assert.False(Directory.Exists(r.F.Repos.BranchRestartsRoot) && Directory.EnumerateDirectories(r.F.Repos.BranchRestartsRoot).Any());
    }

    [Fact]
    public async Task ThePlan_NamesTheTeamsCopyItsLostCommits_AndWhoElseHoldsThem()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var mine = AdaTeamCommit(r);
        AgentGit.Host(r.Picked, "branch", r.BenBranch + "-copy", mine);
        AgentGit.Host(r.Picked, "branch", "-f", r.BenBranch, mine);
        AgentGit.Host(r.Picked, "update-ref", "refs/remotes/origin/" + r.AdaBranch, mine);

        var answer = await Plan(r);
        var plan = answer.Plan;
        Assert.False(answer.Stale);
        Assert.Equal("main", plan.Repo);
        Assert.Equal(r.AdaBranch, plan.Branch);
        Assert.Equal("trunk", plan.BaseBranch);
        Assert.Equal(r.Trunk, plan.NewSha);
        Assert.Equal(mine, plan.TeamSha);
        Assert.Equal(mine, plan.OriginSha);
        Assert.True(plan.OriginChanges);
        Assert.Contains("--force-with-lease", plan.OriginNote);
        Assert.Equal(1, plan.LostCount);
        Assert.Equal([new RestartCommit(mine, "ada.txt")], plan.LostCommits);
        Assert.Contains(plan.AlsoIn, a => a.Branch == r.BenBranch && a.Member == "Ben");
        Assert.Contains(plan.AlsoIn, a => a.Branch == r.BenBranch + "-copy" && a.Member is null);
        Assert.DoesNotContain(plan.AlsoIn, a => a.Branch == r.AdaBranch);
        Assert.Equal(f.Repos.BranchRestartsRoot, plan.BackupPath);
        Assert.True(plan.SizeBytes > 0);
        Assert.Contains("Files that were not committed are kept in the backup only", plan.Text);
        Assert.Contains("1 commit", plan.Text);
        NothingChanged(r, mine);
    }

    [Fact]
    public async Task ACommitThatIsInTheBaseAsACherryPick_IsNotLost()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var mine = AdaTeamCommit(r);
        AgentGit.Host(r.Picked, [.. Id, "cherry-pick", "-x", mine]);

        var plan = (await Plan(r)).Plan;
        Assert.Equal(0, plan.LostCount);
        Assert.Empty(plan.LostCommits);
        Assert.DoesNotContain("No commit would be lost", plan.Text);
        Assert.Contains("No commit without an equivalent in trunk was found", plan.Text);
        Assert.Contains("Merge commits are not listed", plan.Text);
        Assert.Contains("a new clone", plan.Text);
        Assert.DoesNotContain("next start", plan.Text);
    }

    [Fact]
    public async Task AFailedComparison_IsSaidInThePlan_NeverAsNoCommitWouldBeLost()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        // A remote-tracking ref at a commit whose parent object is missing: git cherry cannot walk it.
        var tree = AgentGit.Host(r.Picked, "rev-parse", "HEAD^{tree}");
        var raw = Path.Combine(f.Db.Dir, "broken-commit.txt");
        File.WriteAllText(raw, $"tree {tree}\nparent {new string('a', 40)}\nauthor A <a@example.invalid> 1700000000 +0000\ncommitter A <a@example.invalid> 1700000000 +0000\n\nbroken\n");
        var broken = AgentGit.Host(r.Picked, "hash-object", "-t", "commit", "-w", "--literally", raw);
        AgentGit.Host(r.Picked, "update-ref", "refs/remotes/origin/" + r.AdaBranch, broken);

        var plan = (await Plan(r)).Plan;
        Assert.Contains("could not compare", plan.Text);
        Assert.DoesNotContain("No commit", plan.Text);
    }

    [Fact]
    public async Task AlsoIn_LooksAtEveryLostCommit_NotOnlyTheListedFifty()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        AgentGit.Host(r.Picked, "switch", "-q", "-c", r.AdaBranch, r.Trunk);
        var oldest = Commit(r.Picked, "f0.txt", "0");
        for (var i = 1; i < 53; i++) Commit(r.Picked, $"f{i}.txt", $"{i}");
        AgentGit.Host(r.Picked, "switch", "-q", "trunk");
        AgentGit.Host(r.Picked, "branch", "-f", r.BenBranch, oldest);

        var plan = (await Plan(r)).Plan;
        Assert.Equal(53, plan.LostCount);
        Assert.DoesNotContain(plan.LostCommits, c => c.Sha == oldest);
        Assert.Contains(plan.AlsoIn, a => a.Branch == r.BenBranch && a.Member == "Ben");
    }

    [Fact]
    public async Task WhenOriginHasNoCopyOfTheBranch_OriginIsLeftAlone_AndTheNoteSaysSo()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var plan = (await Plan(r)).Plan;
        Assert.Null(plan.OriginSha);
        Assert.False(plan.OriginChanges);
        Assert.Contains("Origin has no copy", plan.OriginNote);
        Assert.Contains("left alone", plan.OriginNote);
    }

    [Fact]
    public async Task OnlyFiftyLostCommitsAreListed_AndTheCountIsFull()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        AgentGit.Host(r.Picked, "switch", "-q", "-c", r.AdaBranch, r.Trunk);
        for (var i = 0; i < 53; i++) Commit(r.Picked, $"f{i}.txt", $"{i}");
        AgentGit.Host(r.Picked, "switch", "-q", "trunk");

        var plan = (await Plan(r)).Plan;
        Assert.Equal(53, plan.LostCount);
        Assert.Equal(TeamRepos.MaxTidyCommits, plan.LostCommits.Count);
        Assert.Equal("f52.txt", plan.LostCommits[0].Subject);
    }

    [Fact]
    public async Task OriginIsAhead_TheNewCommitIsOriginsBase()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var ahead = Commit(r.Picked, "more.txt", "more");
        AgentGit.Host(r.Picked, "update-ref", "refs/remotes/origin/trunk", ahead);
        AgentGit.Host(r.Picked, "reset", "-q", "--hard", r.Trunk);

        Assert.Equal(ahead, (await Plan(r)).Plan.NewSha);
    }

    [Fact]
    public async Task WithoutAnOrigin_OnlyThisComputerChanges_AndPushingOffSaysSo()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f, origin: false);
        var local = (await Plan(r)).Plan;
        Assert.False(local.OriginChanges);
        Assert.Null(local.OriginSha);
        Assert.Contains("no origin", local.OriginNote);

        using var g = new TeamsFixture();
        var o = await RigAsync(g);
        g.Repos.SetPushesToOrigin(o.Ada.TeamId, false);
        var off = (await Plan(o)).Plan;
        Assert.False(off.OriginChanges);
        Assert.Contains("pushing to origin is off", off.OriginNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnUnreadableClone_IsNotARefusal_ThePlanSaysItIsKeptWhole()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var alternates = Path.Combine(r.AdaClone, ".git", "objects", "info", "alternates");
        Directory.CreateDirectory(Path.GetDirectoryName(alternates)!);
        File.WriteAllText(alternates, Path.Combine(r.Picked, ".git", "objects") + "\n");

        var plan = (await Plan(r)).Plan;
        Assert.Null(plan.CloneSha);
        Assert.Contains("cannot be read", plan.CloneNote);
        Assert.Contains("kept whole", plan.CloneNote);
    }

    /// <summary>Breaks the clone's config so git fails reading it; the text it prints holds the line number, so each call's error differs.</summary>
    private static void BreakConfig(Rig r, int line)
    {
        var config = Path.Combine(r.AdaClone, ".git", "config");
        // The file keeps its size whichever line is bad: the plan counts the clone's size.
        var rows = Enumerable.Range(1, 12).Select(i => i == line ? "=== not a config line" : "# a comment line ").ToList();
        File.WriteAllText(config, string.Join('\n', rows) + "\n");
    }

    [Fact]
    public async Task AnUnreadableClone_WhoseGitErrorChangesEachTime_StillAcceptsTheTokenOfTheFirstAnswer()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        BreakConfig(r, 1);
        var first = await Plan(r);
        BreakConfig(r, 4);
        var second = await Plan(r);

        Assert.Null(first.Plan.CloneSha);
        Assert.Contains("cannot be read by git", first.Plan.CloneNote);
        Assert.DoesNotContain("fatal", first.Plan.CloneNote, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("fatal", first.Plan.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("=== not a config line", first.Plan.Text, StringComparison.Ordinal);
        Assert.Equal(first.Token, second.Token);

        BreakConfig(r, 7);
        var yes = await Plan(r, first.Token);
        Assert.False(yes.Stale);
        Assert.Equal(first.Token, yes.Token);
    }

    [Fact]
    public async Task TheToken_ChangesWhenTheCloneGoesFromReadableToUnreadable_AndBack()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var config = Path.Combine(r.AdaClone, ".git", "config");
        var good = File.ReadAllText(config);
        var readable = await Plan(r);
        Assert.NotNull(readable.Plan.CloneSha);

        BreakConfig(r, 2);
        var broken = await Plan(r);
        Assert.Null(broken.Plan.CloneSha);
        Assert.NotEqual(readable.Token, broken.Token);
        Assert.True((await Plan(r, readable.Token)).Stale);

        File.WriteAllText(config, good);
        var again = await Plan(r);
        Assert.Equal(readable.Token, again.Token);
        Assert.True((await Plan(r, broken.Token)).Stale);
    }

    [Fact]
    public async Task ThePlansCloneFacts_TheCloneTip_CommitsOnlyTheCloneHas_AndADetachedHead()
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, SandboxGit.Reason);
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        File.WriteAllText(Path.Combine(r.AdaClone, "c.txt"), "c");
        AgentGit.Host(r.AdaClone, "add", "c.txt");
        AgentGit.Host(r.AdaClone, [.. Id, "commit", "-q", "-m", "only the clone"]);
        var cloneTip = AgentGit.Host(r.AdaClone, "rev-parse", "HEAD");

        var plan = (await Plan(r)).Plan;
        Assert.Equal(cloneTip, plan.CloneSha);
        Assert.Null(plan.CloneHeadSha);
        Assert.Equal(1, plan.LostCount);
        Assert.Equal("only the clone", plan.LostCommits[0].Subject);

        AgentGit.Host(r.AdaClone, "checkout", "-q", "--detach", "HEAD");
        File.WriteAllText(Path.Combine(r.AdaClone, "d.txt"), "d");
        AgentGit.Host(r.AdaClone, "add", "d.txt");
        AgentGit.Host(r.AdaClone, [.. Id, "commit", "-q", "-m", "on a detached head"]);
        var head = AgentGit.Host(r.AdaClone, "rev-parse", "HEAD");
        var detached = (await Plan(r)).Plan;
        Assert.Equal(cloneTip, detached.CloneSha);
        Assert.Equal(head, detached.CloneHeadSha);
        Assert.Equal(2, detached.LostCount);
        Assert.Contains("detached", detached.CloneNote);
    }

    [Fact]
    public async Task TheToken_IsTheSameForTheSameFacts_AndAnotherWhenAnyFactMoves()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var first = await Plan(r);
        var again = await Plan(r);
        Assert.Equal(first.Token, again.Token);

        AdaTeamCommit(r);
        var moved = await Plan(r);
        Assert.NotEqual(first.Token, moved.Token);
    }

    [Fact]
    public async Task AConfirmWithAnOldToken_AnswersStaleWithTheNewPlan_AndChangesNothing()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var shown = await Plan(r);
        var mine = AdaTeamCommit(r);

        var stale = await Plan(r, shown.Token);
        Assert.True(stale.Stale);
        Assert.NotEqual(shown.Token, stale.Token);
        Assert.Equal(mine, stale.Plan.TeamSha);
        Assert.Equal(1, stale.Plan.LostCount);
        NothingChanged(r, mine);
    }

    [Fact]
    public async Task Refused_WhileTheMemberRunsOrItsTerminalIsOpen_AndChangesNothing()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        foreach (var why in new[] { "run 7", "its interactive session is open" })
        {
            var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() =>
                r.F.Repos.GitBranchRestartAsync(r.Ada.TeamId, "Alpha", null, "Ada", _ => Task.FromResult<string?>(why), null, Ct));
            Assert.Equal("running", refused.Code);
            Assert.Contains(why, refused.Message);
        }
        NothingChanged(r, null);
    }

    [Fact]
    public async Task Refused_ForAnUnknownMember_TheBaseBranch_ABranchCheckedOutHere_AndAnUnfinishedRestart()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);

        var nobody = await Assert.ThrowsAsync<TeamGitRefusal>(() => Plan(r, member: "Zed"));
        Assert.Equal("no_such_member", nobody.Code);

        WriteManifest(r, "20261226-100000-ada", RestartPhases.Pushing);
        var open = await Assert.ThrowsAsync<TeamGitRefusal>(() => Plan(r));
        Assert.Equal("unfinished", open.Code);
        Assert.Contains("20261226-100000-ada", open.Message);
        Assert.Contains("pushing", open.Message);
        // Only that member's: Ben is not held up by it.
        Assert.NotNull((await Plan(r, member: "Ben")).Token);
        Directory.Delete(f.Repos.BranchRestartsRoot, true);

        AgentGit.Host(r.Picked, "switch", "-q", "-c", r.AdaBranch, r.Trunk);
        var checkedOut = await Assert.ThrowsAsync<TeamGitRefusal>(() => Plan(r));
        Assert.Equal("checked_out", checkedOut.Code);
        AgentGit.Host(r.Picked, "switch", "-q", "trunk");

        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(f.Db.ConnectionString))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE member_clones SET branch = 'trunk' WHERE member_id = $m;";
            cmd.Parameters.AddWithValue("$m", r.Ada.Id);
            cmd.ExecuteNonQuery();
        }
        var protectedBranch = await Assert.ThrowsAsync<TeamGitRefusal>(() => Plan(r));
        Assert.Equal("protected", protectedBranch.Code);
    }

    [Fact]
    public async Task Refused_WhenTheCloneFolderIsALink()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "a junction is made with mklink /J");
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var real = r.AdaClone + "-real";
        Directory.Move(r.AdaClone, real);
        var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{r.AdaClone}\" \"{real}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        made.WaitForExit();
        Assert.SkipWhen(made.ExitCode != 0, "this computer would not make a junction");

        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => Plan(r));
        Assert.Equal("clone", refused.Code);
        Directory.Delete(r.AdaClone);
        Directory.Move(real, r.AdaClone);
    }

    [Fact]
    public async Task TheBackupsList_ShowsReadyAndUnfinishedOnes_AndAnUnreadableJournal()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        Assert.Empty(f.Repos.GitBranchBackups());
        WriteManifest(r, "20261226-100000-ada", RestartPhases.Done);
        Directory.CreateDirectory(Path.Combine(f.Repos.BranchRestartsRoot, "20261226-100000-ada", TeamRepos.RestartCloneFolder));
        WriteManifest(r, "20261226-110000-ada", RestartPhases.Moving);
        Directory.CreateDirectory(Path.Combine(f.Repos.BranchRestartsRoot, "broken"));
        File.WriteAllText(Path.Combine(f.Repos.BranchRestartsRoot, "broken", TeamRepos.RestartManifestFile), "{ not json");

        var list = f.Repos.GitBranchBackups();
        Assert.Equal(["broken", "20261226-110000-ada", "20261226-100000-ada"], list.Select(b => b.Id));
        var ready = list.Single(b => b.Id == "20261226-100000-ada");
        Assert.Equal("ready", ready.State);
        Assert.True(ready.CanRestore);
        Assert.Equal(r.Trunk, ready.TeamSha);
        var open = list.Single(b => b.Id == "20261226-110000-ada");
        Assert.Equal("unfinished", open.State);
        Assert.False(open.CanRestore);
        Assert.Contains("moving", open.WhyNot);
        Assert.Equal("unfinished", list.Single(b => b.Id == "broken").State);
    }

    [Fact]
    public async Task RestoreAndDeletePlans_AreTwoStep_RefuseAnUnfinishedOrUnknownBackup_AndChangeNothingYet()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        WriteManifest(r, "done-1", RestartPhases.Done);
        Directory.CreateDirectory(Path.Combine(f.Repos.BranchRestartsRoot, "done-1", TeamRepos.RestartCloneFolder));
        File.WriteAllText(Path.Combine(f.Repos.BranchRestartsRoot, "done-1", TeamRepos.RestartCloneFolder, "x.txt"), "x");

        var restore = await f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", "done-1", Idle, null, Ct);
        Assert.Equal(r.Trunk, restore.Plan.RestoreTo!.TeamSha);
        Assert.Contains("Put", restore.Plan.Text);
        Assert.Equal(restore.Token, (await f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", "done-1", Idle, null, Ct)).Token);
        Assert.True((await f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", "done-1", Idle, "old", Ct)).Stale);
        var running = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", "done-1", _ => Task.FromResult<string?>("run 3"), null, Ct));
        Assert.Equal("running", running.Code);
        // An unfinished restart holds the member's other backups back too, and cannot be put back or deleted itself.
        WriteManifest(r, "open-1", RestartPhases.Pushed);
        Assert.Equal("unfinished", (await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", "open-1", Idle, null, Ct))).Code);
        Assert.Equal("unfinished", (await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", "done-1", Idle, null, Ct))).Code);
        Assert.Equal("no_such_backup", (await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", "..", Idle, null, Ct))).Code);

        var del = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", "done-1", null, Ct);
        Assert.False(del.Stale);
        Assert.True(del.SizeBytes > 0);
        Assert.Contains("cannot be put back", del.Text);
        Assert.True((await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", "done-1", "old", Ct)).Stale);
        Assert.Equal("unfinished", (await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", "open-1", null, Ct))).Code);
        Assert.True(Directory.Exists(Path.Combine(f.Repos.BranchRestartsRoot, "done-1", TeamRepos.RestartCloneFolder)));
    }

    [Fact]
    public async Task TheRoutesJson_HasTheContractsFields_AndLeavesAbsentOptionalOnesOut()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var mine = AdaTeamCommit(r);
        var json = GitRoutes.RestartAnswerJson(await Plan(r));
        var plan = json["plan"]!.AsObject();
        foreach (var key in new[] { "repo", "branch", "member", "baseBranch", "newSha", "cloneSha", "teamSha", "originSha", "originChanges", "lostCommits", "lostCount", "alsoIn", "backupPath", "sizeBytes", "text" })
            Assert.True(plan.ContainsKey(key), key);
        Assert.False(plan.ContainsKey("restoreTo"));
        Assert.False(plan.ContainsKey("cloneHeadSha"));
        Assert.Equal(mine, (string?)plan["teamSha"]);
        Assert.Equal(mine, (string?)plan["lostCommits"]![0]!["sha"]);
        Assert.False(json.ContainsKey("stale"));

        WriteManifest(r, "done-1", RestartPhases.Done);
        var b = GitRoutes.RestartAnswerJson(await f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", "done-1", Idle, "old", Ct));
        Assert.True((bool)b["stale"]!);
        Assert.NotNull(b["plan"]!["restoreTo"]);
    }

    [Fact]
    public async Task AnExtraRepository_HasItsOwnPlan()
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, SandboxGit.Reason);
        using var f = new TeamsFixture();
        var (_, ada, _) = f.Team();
        var (picked, _) = TeamReposTests.PersonsRepoWithOrigin(f);
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", picked, Ct);
        var cloud = Path.Combine(f.Db.Dir, "cloud");
        Directory.CreateDirectory(cloud);
        AgentGit.Host(cloud, "init", "-q", "-b", "trunk");
        var cloudTrunk = Commit(cloud, "c.md", "cloud");
        await f.Repos.AddExtraAsync(ada.TeamId, "Alpha", "cloud", cloud, null, writable: true, Ct);
        await f.Repos.PrepareAsync(ada, Ct);

        var plan = (await f.Repos.GitBranchRestartAsync(ada.TeamId, "Alpha", "cloud", "Ada", Idle, null, Ct)).Plan;
        Assert.Equal("cloud", plan.Repo);
        Assert.Equal(cloudTrunk, plan.NewSha);
        Assert.False(plan.OriginChanges);
    }
}
