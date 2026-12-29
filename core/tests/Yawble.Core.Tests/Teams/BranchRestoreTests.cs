using Yawble.Core.Teams;
using Xunit;
using static Yawble.Core.Tests.Teams.BranchRestartActionTests;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Starting a member's branch again, milestone two part B: the way back (git.branchRestore), the backup delete
/// (git.branchBackupDelete), and a team export after either. Throwaway repositories in temp folders; origin is the same fake as the
/// restart tests', except the tests that name the real push and the real clone, which skip inside an agent's sandbox (host run).
/// </summary>
public class BranchRestoreTests
{
    private static async Task<RestartAnswer> RestoreAsync(Rig r, string backupId, Func<CancellationToken, Task<string?>>? running = null)
    {
        var shown = await r.F.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", backupId, running ?? Idle, null, Ct);
        return await r.F.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", backupId, running ?? Idle, shown.Token, Ct);
    }

    private static string Folder(Rig r, string id) => Path.Combine(r.F.Repos.BranchRestartsRoot, id);

    private static int Places(Rig r, string file, params string[] backupIds) =>
        new[] { r.AdaClone }.Concat(backupIds.Select(i => Path.Combine(Folder(r, i), TeamRepos.RestartCloneFolder))).Count(d => File.Exists(Path.Combine(d, file)));

    private static void SetPushing(TeamsFixture f, Rig r, bool on) =>
        Sql(f, "UPDATE teams SET push_to_origin = $v WHERE id = $t;", ("$v", on ? 1 : 0), ("$t", r.Ada.TeamId));

    // ------------------------------------------------------------------ the way back

    [Fact]
    public async Task ARestore_PutsEveryCopyBack_KeepsWhatTheMemberHasInABackupOfItsOwn_AndCanItselfBeUndone()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;
        File.WriteAllText(Path.Combine(r.AdaClone, "since.txt"), "made after the restart");

        var shown = await f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", restart.BackupId, Idle, null, Ct);
        Assert.True(shown.Plan.OriginChanges);
        Assert.Equal(r.Old, shown.Plan.RestoreTo!.TeamSha);
        var result = (await RestoreAsync(r, restart.BackupId)).Result!;
        Assert.True(result.Finished);
        Assert.True(result.OriginUpdated);
        Assert.Contains("is back", result.Message);

        Assert.Equal(r.Old, TeamRef(r));
        Assert.Equal(r.Old, r.Origin.Refs[r.AdaBranch]);
        Assert.Equal(r.Old, Rev(r.Picked, "refs/remotes/origin/" + r.AdaBranch));
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(r.AdaClone, Wip)));
        Assert.False(File.Exists(Path.Combine(r.AdaClone, "since.txt")));
        // What the member had is whole in the restore's own backup, with its own bundle and manifest.
        var own = Folder(r, result.BackupId);
        Assert.Equal("made after the restart", File.ReadAllText(Path.Combine(own, TeamRepos.RestartCloneFolder, "since.txt")));
        Assert.Contains(r.Trunk, AgentGit.Host(r.Picked, "bundle", "list-heads", Path.Combine(own, TeamRepos.RestartBundleFile)));
        Assert.Equal("", AgentGit.Host(r.Picked, "for-each-ref", "refs/sandbox/"));

        // The backup that was put back stays listed, and says so; the restore's backup can be put back in its turn.
        var list = f.Repos.GitBranchBackups();
        Assert.Equal(2, list.Count);
        var first = list.Single(b => b.Id == restart.BackupId);
        Assert.False(first.CanRestore);
        Assert.Contains("it was put back on", first.WhyNot);
        Assert.Contains(result.BackupId, first.WhyNot);
        Assert.Equal("ready", first.State);
        Assert.True(list.Single(b => b.Id == result.BackupId).CanRestore);
        Assert.Equal("no_way_back", (await Assert.ThrowsAsync<TeamGitRefusal>(() => RestoreAsync(r, restart.BackupId))).Code);
        Assert.Null(f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));

        // The undo.
        var undone = (await RestoreAsync(r, result.BackupId)).Result!;
        Assert.True(undone.Finished);
        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
        Assert.Equal("made after the restart", File.ReadAllText(Path.Combine(r.AdaClone, "since.txt")));
        Assert.False(File.Exists(Path.Combine(r.AdaClone, Wip)));
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(Folder(r, undone.BackupId), TeamRepos.RestartCloneFolder, Wip)));
    }

    [Fact]
    public async Task APutBack_OfAClone_WhoseGitErrorChangesBetweenThePlanAndTheYes_StillGoesThrough()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;
        BreakCloneConfig(r, 1);
        var shown = await f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", restart.BackupId, Idle, null, Ct);
        Assert.Contains("cannot be read by git", shown.Plan.CloneNote);
        Assert.DoesNotContain("fatal", shown.Plan.Text, StringComparison.OrdinalIgnoreCase);
        BreakCloneConfig(r, 9);

        var answer = await f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", restart.BackupId, Idle, shown.Token, Ct);

        Assert.False(answer.Stale);
        Assert.True(answer.Result!.Finished);
        Assert.Equal(r.Old, TeamRef(r));
    }
    [Fact]
    public async Task APutBack_RemovesTheParkedWorkAndTheConflict_SoTheNextFetchBackReadsTheRestoredClone()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;
        var restore = (await RestoreAsync(r, restart.BackupId)).Result!;
        Assert.Equal(r.Old, TeamRef(r));
        await ParkConflictAsync(r); // conflicts with the copy that is back
        Assert.NotNull(Staging(r));

        Assert.True((await RestoreAsync(r, restore.BackupId)).Result!.Finished);

        Assert.Null(Staging(r));
        var state = await f.Repos.SyncStateAsync(r.Ada.TeamId, Ct);
        Assert.Empty(state.Members);
        Assert.Null(state.Note);
    }

    [Fact]
    public async Task ARestore_LeavesOriginAlone_WhenTheRestartDidNotChangeIt_AndSaysWhy()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        SetPushing(f, r, false);
        var restart = (await GoAsync(r)).Result!;
        Assert.False(f.Repos.RestartJournals().Single().Manifest!.OriginChanged);
        SetPushing(f, r, true);

        var shown = await f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", restart.BackupId, Idle, null, Ct);
        Assert.False(shown.Plan.OriginChanges);
        Assert.Contains("did not change it", shown.Plan.OriginNote);
        var result = (await RestoreAsync(r, restart.BackupId)).Result!;
        Assert.True(result.Finished);
        Assert.False(result.OriginUpdated);
        Assert.Empty(r.Origin.Calls);
        Assert.Equal(r.Old, r.Origin.Refs[r.AdaBranch]);
        Assert.Equal(r.Old, TeamRef(r));
    }

    [Fact]
    public async Task ARestore_WithPushingOff_ChangesOnlyThisComputer()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
        var calls = r.Origin.Calls.Count;
        SetPushing(f, r, false);

        var shown = await f.Repos.GitBranchRestoreAsync(r.Ada.TeamId, "Alpha", restart.BackupId, Idle, null, Ct);
        Assert.False(shown.Plan.OriginChanges);
        Assert.Contains("Pushing to origin is off", shown.Plan.OriginNote);
        var result = (await RestoreAsync(r, restart.BackupId)).Result!;
        Assert.True(result.Finished);
        Assert.Equal(calls, r.Origin.Calls.Count);
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
        Assert.Equal(r.Old, TeamRef(r));
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(r.AdaClone, Wip)));
    }

    [Fact]
    public async Task APushGitHubRefusesForTheOldCommits_ChangesNothing_BothCloneFoldersStayWhereTheyWere_AndGivesPushRefusalsReason()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;
        r.Origin.RefuseWith = " ! [remote rejected] abc -> branch (protected branch hook declined)\nremote: error: GH006: Protected branch update failed for refs/heads/x.\nremote: error: Changes must be made through a pull request.";

        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => RestoreAsync(r, restart.BackupId));
        Assert.Equal("push_rejected", refused.Code);
        Assert.Contains("a rule of the repository refused it", refused.Message);
        Assert.DoesNotContain("remote:", refused.Message);
        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
        Assert.True(File.Exists(Path.Combine(r.AdaClone, "fresh.txt")));
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(Folder(r, restart.BackupId), TeamRepos.RestartCloneFolder, Wip)));
        Assert.Equal(restart.BackupId, Assert.Single(f.Repos.RestartJournals()).Manifest!.Id);
        Assert.Equal("", AgentGit.Host(r.Picked, "for-each-ref", "refs/sandbox/"));
        Assert.True(Assert.Single(f.Repos.GitBranchBackups()).CanRestore);
    }

    [Fact]
    public async Task OldCommitsGitHasDropped_AreTakenFromTheBackupsBundle_AndTheTemporaryRefsAreGone()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;
        Drop(r);
        Assert.NotEqual(0, AgentGit.Run(r.Picked, Path.GetTempPath(), "cat-file", "-e", r.Old + "^{commit}").ExitCode);

        var result = (await RestoreAsync(r, restart.BackupId)).Result!;
        Assert.True(result.Finished);
        Assert.Equal(r.Old, TeamRef(r));
        Assert.Equal(r.Old, r.Origin.Refs[r.AdaBranch]);
        Assert.Equal("", AgentGit.Host(r.Picked, "for-each-ref", "refs/sandbox/"));
    }

    [Fact]
    public async Task ABundleThatCannotBeRead_RefusesTheRestoreBeforeAnythingChanges()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;
        Drop(r);
        File.WriteAllText(Path.Combine(Folder(r, restart.BackupId), TeamRepos.RestartBundleFile), "this is not a bundle");

        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => RestoreAsync(r, restart.BackupId));
        Assert.Equal("no_way_back", refused.Code);
        Assert.Contains("Nothing changed", refused.Message);
        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.True(File.Exists(Path.Combine(r.AdaClone, "fresh.txt")));
        Assert.Equal(restart.BackupId, Assert.Single(f.Repos.RestartJournals()).Manifest!.Id);
        Assert.Equal("", AgentGit.Host(r.Picked, "for-each-ref", "refs/sandbox/"));
    }

    /// <summary>Nothing keeps the old commits in the team repository any more (as after git gc).</summary>
    private static void Drop(Rig r)
    {
        AgentGit.Host(r.Picked, "reflog", "expire", "--expire=now", "--all");
        AgentGit.Host(r.Picked, "gc", "-q", "--prune=now");
    }

    // ------------------------------------------------------------------ a stop between any two phases

    [Theory]
    [InlineData(RestartPhases.Pushing)]
    [InlineData(RestartPhases.Pushed)]
    [InlineData(RestartPhases.Moved)]
    public async Task AStopBetweenPhases_NeverLosesEitherCloneFolder_AndTheRecoveryFinishesFromTheManifests(string phase)
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;

        r.F.Repos.RestartPhaseReached = reached => { if (reached == phase) throw new StopHere(); };
        await Assert.ThrowsAsync<StopHere>(() => RestoreAsync(r, restart.BackupId));
        r.F.Repos.RestartPhaseReached = null;
        var own = f.Repos.RestartJournals().Single(j => j.Manifest!.Id != restart.BackupId).Manifest!;
        Assert.Equal("restore", own.Kind);
        Assert.Equal(restart.BackupId, own.RestoresId);
        // Each folder is in exactly one place: the old clone in the first backup, the member's current clone in the restore's backup.
        Assert.Equal(1, Places(r, Wip, restart.BackupId, own.Id));
        Assert.Equal(1, Places(r, "fresh.txt", restart.BackupId, own.Id));
        Assert.Contains("cannot start yet", f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));
        Assert.Equal("unfinished", (await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", restart.BackupId, null, Ct))).Code);

        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.All(f.Repos.RestartJournals(), j => Assert.Equal(RestartPhases.Done, j.Manifest!.Phase));
        Assert.Equal(r.Old, TeamRef(r));
        Assert.Equal(r.Old, r.Origin.Refs[r.AdaBranch]);
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(r.AdaClone, Wip)));
        Assert.Equal(1, Places(r, "fresh.txt", restart.BackupId, own.Id));
        Assert.True(File.Exists(Path.Combine(Folder(r, own.Id), TeamRepos.RestartCloneFolder, "fresh.txt")));
        Assert.Contains("it was put back", f.Repos.GitBranchBackups().Single(b => b.Id == restart.BackupId).WhyNot);
        Assert.Null(f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));
    }

    [Fact]
    public async Task AStopWhileTheCloneMovesAway_IsRolledBack_AndTheRestoreCanBeAskedAgain()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;
        r.F.Repos.RestartPhaseReached = reached => { if (reached == RestartPhases.Moving) throw new StopHere(); };
        await Assert.ThrowsAsync<StopHere>(() => RestoreAsync(r, restart.BackupId));
        r.F.Repos.RestartPhaseReached = null;
        Assert.True(File.Exists(Path.Combine(r.AdaClone, "fresh.txt")));

        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(restart.BackupId, Assert.Single(f.Repos.RestartJournals()).Manifest!.Id);
        Assert.True(File.Exists(Path.Combine(r.AdaClone, "fresh.txt")));
        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.True((await RestoreAsync(r, restart.BackupId)).Result!.Finished);
        Assert.Equal(r.Old, TeamRef(r));
    }

    [Fact]
    public async Task AStopFollowedByAnAppStart_FinishesTheRestoreInTheBackground()
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, SandboxGit.Reason);
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;
        r.F.Repos.RestartPhaseReached = reached => { if (reached == RestartPhases.Pushed) throw new StopHere(); };
        await Assert.ThrowsAsync<StopHere>(() => RestoreAsync(r, restart.BackupId));
        r.F.Repos.RestartPhaseReached = null;

        await f.Repos.FetchBackAllAsync([r.Ada, r.Ben], Ct);
        await f.Repos.RestartRecovery;
        Assert.All(f.Repos.RestartJournals(), j => Assert.Equal(RestartPhases.Done, j.Manifest!.Phase));
        Assert.Equal(r.Old, TeamRef(r));
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(r.AdaClone, Wip)));
    }

    [Fact]
    public async Task AStopFollowedByTheMembersStart_FinishesTheRestoreFirst()
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, SandboxGit.Reason);
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;
        r.F.Repos.RestartPhaseReached = reached => { if (reached == RestartPhases.Pushed) throw new StopHere(); };
        await Assert.ThrowsAsync<StopHere>(() => RestoreAsync(r, restart.BackupId));
        r.F.Repos.RestartPhaseReached = null;

        var checkout = await f.Repos.PrepareAsync(r.Ada, Ct);
        Assert.Equal(r.AdaClone, checkout.ClonePath);
        Assert.All(f.Repos.RestartJournals(), j => Assert.Equal(RestartPhases.Done, j.Manifest!.Phase));
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(r.AdaClone, Wip)));
        Assert.Equal(r.Old, TeamRef(r));
    }

    // ------------------------------------------------------------------ a team export

    private static bool BundleHolds(Rig r, string bundle, string sha)
    {
        var scratch = Path.Combine(r.F.Db.Dir, "export-check-" + Guid.NewGuid().ToString("N")[..8]);
        AgentGit.Host(r.F.Db.Dir, "init", "-q", "--bare", scratch);
        AgentGit.Host(scratch, "fetch", "-q", "--no-tags", bundle, "+refs/*:refs/exported/*");
        return AgentGit.Run(scratch, Path.GetTempPath(), "cat-file", "-e", sha + "^{commit}").ExitCode == 0;
    }

    [Fact]
    public async Task ATeamExport_AfterARestart_DoesNotHoldTheOldCommits_NorAfterARestoreWasRefused()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var before = Path.Combine(f.Db.Dir, "before.bundle");
        new GitRepoBundler().Bundle(r.Picked, before, "repo", Ct);
        Assert.True(BundleHolds(r, before, r.Old), "the check sees the old commit while the branch still has it");

        var restart = (await GoAsync(r)).Result!;
        var after = Path.Combine(f.Db.Dir, "after.bundle");
        new GitRepoBundler().Bundle(r.Picked, after, "repo", Ct);
        Assert.False(BundleHolds(r, after, r.Old));

        // A restore GitHub refuses: git no longer has the old commits, so they are taken from the backup's bundle for the push and must not stay.
        Drop(r);
        r.Origin.RefuseWith = " ! [remote rejected] abc -> branch (protected branch hook declined)";
        await Assert.ThrowsAsync<TeamGitRefusal>(() => RestoreAsync(r, restart.BackupId));
        var refused = Path.Combine(f.Db.Dir, "refused.bundle");
        new GitRepoBundler().Bundle(r.Picked, refused, "repo", Ct);
        Assert.False(BundleHolds(r, refused, r.Old));
        Assert.Equal("", AgentGit.Host(r.Picked, "for-each-ref", "--contains", r.Old, "refs/"));
    }

    // ------------------------------------------------------------------ deleting a backup

    private static async Task<(Rig R, string First, string Second)> TwoBackupsAsync(TeamsFixture f)
    {
        var r = await RigAsync(f);
        var first = (await GoAsync(r)).Result!.BackupId;
        // A second restart: the new clone becomes the second backup (the ids differ by their random part).
        var second = (await GoAsync(r)).Result!.BackupId;
        Assert.NotEqual(first, second);
        return (r, first, second);
    }

    [Fact]
    public async Task ABackupDelete_IsTwoStep_RemovesOnlyThatFolder_AndSaysItIsDone()
    {
        using var f = new TeamsFixture();
        var (r, first, second) = await TwoBackupsAsync(f);

        var plan = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", first, null, Ct);
        Assert.False(plan.Stale);
        Assert.Null(plan.Result);
        Assert.Contains("cannot be put back afterwards", plan.Text);
        Assert.True(Directory.Exists(Folder(r, first)));
        var stale = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", first, "old", Ct);
        Assert.True(stale.Stale);
        Assert.Null(stale.Result);
        Assert.True(Directory.Exists(Folder(r, first)));

        var done = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", first, plan.Token, Ct);
        Assert.Contains("is deleted", done.Result);
        Assert.False(Directory.Exists(Folder(r, first)));
        Assert.True(Directory.Exists(Folder(r, second)));
        Assert.Equal(second, Assert.Single(f.Repos.GitBranchBackups()).Id);
        Assert.Equal("fresh.txt", Path.GetFileName(Directory.GetFiles(Path.Combine(Folder(r, second), TeamRepos.RestartCloneFolder), "fresh.txt").Single()));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../x")]
    [InlineData("a\\b")]
    [InlineData("C:")]
    [InlineData("")]
    [InlineData("20200101-000000-abcdef")]
    public async Task ABackupDelete_NeedsAnIdThatIsListedExactly_NeverAPath(string id)
    {
        using var f = new TeamsFixture();
        var (r, first, _) = await TwoBackupsAsync(f);
        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, null, Ct));
        Assert.Equal("no_such_backup", refused.Code);
        Assert.True(Directory.Exists(Folder(r, first)));
        // A path that reaches a listed backup through another name is no id either.
        var around = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", "x/../" + first, null, Ct));
        Assert.Equal("no_such_backup", around.Code);
    }

    private static bool MakeJunction(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        made.WaitForExit();
        return made.ExitCode == 0;
    }

    [Fact]
    public async Task ABackupFolderThatIsALink_IsRefused_AndALinkInsideIsRemovedNeverFollowed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "a junction is made with mklink /J");
        using var f = new TeamsFixture();
        var (r, first, second) = await TwoBackupsAsync(f);

        // A link inside a backup: the delete removes the link and never what is behind it.
        var outside = Path.Combine(f.Db.Dir, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "not part of the backup");
        var inside = Path.Combine(Folder(r, first), TeamRepos.RestartCloneFolder, "link");
        Assert.SkipUnless(MakeJunction(inside, outside), "this computer would not make a junction");
        var plan = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", first, null, Ct);
        var done = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", first, plan.Token, Ct);
        Assert.Contains("is deleted", done.Result);
        Assert.False(Directory.Exists(Folder(r, first)));
        Assert.Equal("not part of the backup", File.ReadAllText(Path.Combine(outside, "keep.txt")));

        // A backup folder that is itself a link.
        var real = Folder(r, second) + "-real";
        Directory.Move(Folder(r, second), real);
        Assert.SkipUnless(MakeJunction(Folder(r, second), real), "this computer would not make a junction");
        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", second, null, Ct));
        Assert.Equal("link", refused.Code);
        Assert.False(f.Repos.GitBranchBackups().Single(b => b.Id == second).CanDelete);
        Assert.True(File.Exists(Path.Combine(real, TeamRepos.RestartManifestFile)));
        Directory.Delete(Folder(r, second));
        Directory.Move(real, Folder(r, second));
    }

    [Fact]
    public async Task ADeleteThatFailsHalfway_SaysSo_KeepsTheBackupListedAndCanBeTriedAgain()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "an open file keeps a folder from being deleted on Windows only");
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var id = (await GoAsync(r)).Result!.BackupId;
        var held = Path.Combine(Folder(r, id), TeamRepos.RestartCloneFolder, Wip);
        var plan = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, null, Ct);

        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct));
            Assert.Equal("delete_failed", refused.Code);
            Assert.Contains("stays listed", refused.Message);
        }
        var listed = Assert.Single(f.Repos.GitBranchBackups());
        Assert.Equal(id, listed.Id);
        Assert.False(listed.CanRestore);
        Assert.Contains("failed halfway", listed.WhyNot);
        Assert.Equal("no_way_back", (await Assert.ThrowsAsync<TeamGitRefusal>(() => RestoreAsync(r, id))).Code);

        var again = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, null, Ct);
        var done = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, again.Token, Ct);
        Assert.Contains("is deleted", done.Result);
        Assert.Empty(f.Repos.GitBranchBackups());
    }

    [Fact]
    public async Task ABackupThatARestoreIsPuttingBack_CannotBeDeleted_UntilTheRestoreIsFinished()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var restart = (await GoAsync(r)).Result!;
        r.F.Repos.RestartPhaseReached = reached => { if (reached == RestartPhases.Pushed) throw new StopHere(); };
        await Assert.ThrowsAsync<StopHere>(() => RestoreAsync(r, restart.BackupId));
        r.F.Repos.RestartPhaseReached = null;

        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", restart.BackupId, null, Ct));
        Assert.Equal("unfinished", refused.Code);
        await f.Repos.RecoverRestartsAsync(null, Ct);
        // Put back: the old clone has moved out of it, and the plan is allowed again.
        var plan = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", restart.BackupId, null, Ct);
        Assert.False(plan.Stale);
    }

    // ------------------------------------------------------------------ the real push and the real clone (host)

    [Fact]
    public async Task ARestartAndARestore_WithTheRealPushAndTheRealClone_AgainstABareOrigin()
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, SandboxGit.Reason);
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        f.Repos.RestartOriginSeam = null;
        f.Repos.RestartCloneSeam = null;
        AgentGit.Host(r.Picked, "push", "-q", "origin", "trunk", r.AdaBranch);
        Assert.Equal(r.Old, AgentGit.Host(r.Bare, "rev-parse", "refs/heads/" + r.AdaBranch));

        var restart = (await GoAsync(r)).Result!;
        Assert.True(restart.Finished, restart.Message);
        Assert.True(restart.OriginUpdated);
        Assert.Equal(r.Trunk, AgentGit.Host(r.Bare, "rev-parse", "refs/heads/" + r.AdaBranch));
        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.True(Directory.Exists(Path.Combine(r.AdaClone, ".git")));
        Assert.Equal(r.AdaBranch, AgentGit.Host(r.AdaClone, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.False(File.Exists(Path.Combine(r.AdaClone, Wip)));

        var restore = (await RestoreAsync(r, restart.BackupId)).Result!;
        Assert.True(restore.Finished, restore.Message);
        Assert.Equal(r.Old, AgentGit.Host(r.Bare, "rev-parse", "refs/heads/" + r.AdaBranch));
        Assert.Equal(r.Old, TeamRef(r));
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(r.AdaClone, Wip)));
        Assert.True(Directory.Exists(Path.Combine(r.AdaClone, ".git")));
    }

    [Fact]
    public async Task ARestartAndARestore_OfAnExtraRepository_UseThatRepositorysOwnBranchAndClone()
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
        var branch = TeamRepos.BranchFor("Alpha", "Ada");
        AgentGit.Host(cloud, "switch", "-q", "-c", "side", cloudTrunk);
        var mine = Commit(cloud, "mine.txt", "mine");
        AgentGit.Host(cloud, "branch", "-f", branch, mine);
        AgentGit.Host(cloud, "switch", "-q", "trunk");
        AgentGit.Host(cloud, "branch", "-D", "side");
        var clonePath = f.Repos.ExtraClonePath("Alpha", "Ada", "cloud");
        File.WriteAllText(Path.Combine(clonePath, "wip.txt"), "uncommitted");

        var shown = await f.Repos.GitBranchRestartAsync(ada.TeamId, "Alpha", "cloud", "Ada", Idle, null, Ct);
        var restart = (await f.Repos.GitBranchRestartAsync(ada.TeamId, "Alpha", "cloud", "Ada", Idle, shown.Token, Ct)).Result!;
        Assert.True(restart.Finished, restart.Message);
        Assert.Equal(cloudTrunk, AgentGit.Host(cloud, "rev-parse", "refs/heads/" + branch));
        Assert.False(File.Exists(Path.Combine(clonePath, "wip.txt")));

        var plan = await f.Repos.GitBranchRestoreAsync(ada.TeamId, "Alpha", restart.BackupId, Idle, null, Ct);
        Assert.Equal("cloud", plan.Plan.Repo);
        var restore = (await f.Repos.GitBranchRestoreAsync(ada.TeamId, "Alpha", restart.BackupId, Idle, plan.Token, Ct)).Result!;
        Assert.True(restore.Finished, restore.Message);
        Assert.Equal(mine, AgentGit.Host(cloud, "rev-parse", "refs/heads/" + branch));
        Assert.Equal("uncommitted", File.ReadAllText(Path.Combine(clonePath, "wip.txt")));
    }
}
