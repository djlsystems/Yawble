using System.Text.Json;
using Yawble.Core.Bus;
using Yawble.Core.Teams;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Starting a member's branch again, milestone two part A: the restart itself, its phases, its recovery after a stop, and every
/// place that must leave an unfinished branch alone. Throwaway repositories in temp folders. Origin is a fake that answers the two
/// commands the restart sends it (ls-remote, push), and the new clone is a fake folder, so git's local transport is not needed
/// except by the tests that name it (they skip inside an agent's sandbox, for the host run).
/// </summary>
public class BranchRestartActionTests
{
    internal static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] Id = ["-c", "user.name=Person", "-c", "user.email=p@example.invalid"];

    internal sealed class StopHere : Exception;

    internal static string Commit(string repo, string file, string text)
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

    internal static string? Rev(string repo, string reference)
    {
        var r = AgentGit.Run(repo, Path.GetTempPath(), "rev-parse", "--verify", "-q", reference);
        return r.ExitCode == 0 ? r.Stdout : null;
    }

    /// <summary>GitHub's side: the answers the restart gets for ls-remote and push, with the state it keeps.</summary>
    internal sealed class FakeOrigin
    {
        public Dictionary<string, string> Refs { get; } = [];
        public List<string> Calls { get; } = [];
        public string? RefuseWith { get; set; }
        public bool Down { get; set; }

        public Task<GitResult> Run(IReadOnlyList<string> args, CancellationToken ct)
        {
            Calls.Add(args[0]);
            if (Down) return Task.FromResult(new GitResult(128, "", "fatal: unable to access 'https://user:secret@example.invalid/x.git/': Could not resolve host"));
            if (args[0] == "ls-remote")
            {
                var name = args[^1]["refs/heads/".Length..];
                return Task.FromResult(new GitResult(0, Refs.TryGetValue(name, out var s) ? $"{s}\t{args[^1]}" : "", ""));
            }
            var lease = args.First(a => a.StartsWith("--force-with-lease=", StringComparison.Ordinal))["--force-with-lease=".Length..];
            var colon = lease.IndexOf(':');
            var branch = lease["refs/heads/".Length..colon];
            var expect = lease[(colon + 1)..];
            var spec = args[^1];
            if (RefuseWith is not null) return Task.FromResult(new GitResult(1, "", RefuseWith));
            if (Refs.GetValueOrDefault(branch) != expect) return Task.FromResult(new GitResult(1, "", " ! [rejected] x -> y (stale info)"));
            Refs[branch] = spec[..spec.IndexOf(':')];
            return Task.FromResult(new GitResult(0, "", ""));
        }
    }

    internal sealed record Rig(TeamsFixture F, MemberRef Ada, MemberRef Ben, string Picked, string Bare, string Trunk, string Old, string AdaClone, string BenClone,
        string AdaBranch, string BenBranch, FakeOrigin Origin, string Marker);

    internal const string Wip = "wip.txt";

    /// <summary>
    /// What every rig starts from, made once per test run with the real git and then copied for each test: git (a process each
    /// on Windows) is run for the template only. <c>Picked</c> is the person's repository with its one commit, <c>Final</c> the same
    /// repository with Ada's own branch added (only its .git differs), <c>Bare</c> the empty origin folder, and <c>Clone</c> a member's
    /// clone (no remote, on the member's own branch) by name. The origin url in the template's config is the template's own bare path.
    /// </summary>
    private sealed record Template(string Dir, string Picked, string Final, string Bare, string First, string Old, Dictionary<string, string> Clones);

    private static readonly Lazy<Template> RigTemplate = new(BuildTemplate);

    private static Template BuildTemplate()
    {
        var dir = Path.Combine(TestTemp.Root, "yawble-test-restartrig-" + Environment.ProcessId);
        TestFiles.DeleteTree(dir);
        Directory.CreateDirectory(dir);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { TestFiles.DeleteTree(dir); } catch (Exception) { } };
        var picked = Path.Combine(dir, "picked");
        Directory.CreateDirectory(picked);
        AgentGit.Host(picked, "init", "-q", "-b", "trunk");
        var first = Commit(picked, "README.md", "# service\n");
        var bare = Path.Combine(dir, "origin.git");
        AgentGit.Host(dir, "init", "-q", "--bare", bare);
        AgentGit.Host(picked, "remote", "add", "origin", bare);
        AgentGit.Host(picked, "update-ref", "refs/remotes/origin/trunk", first);
        var clones = new Dictionary<string, string>();
        foreach (var name in new[] { "Ada", "Ben" })
        {
            var path = Path.Combine(dir, "clone-" + name);
            Copy(picked, path);
            AgentGit.Host(path, "remote", "remove", "origin");
            AgentGit.Host(path, "switch", "-q", "-c", TeamRepos.BranchFor("Alpha", name));
            clones[name] = path;
        }
        var final = Path.Combine(dir, "final");
        Copy(picked, final);
        AgentGit.Host(final, "switch", "-q", "-c", TeamRepos.BranchFor("Alpha", "Ada"), "trunk");
        var old = Commit(final, "ada.txt", "ada");
        AgentGit.Host(final, "switch", "-q", "trunk");
        return new Template(dir, picked, final, bare, first, old, clones);
    }

    /// <summary>Copies a folder; a file that is already there and read-only (a git object, named by its content) is left as it is.</summary>
    private static void CopyOver(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
        {
            var target = Path.Combine(to, Path.GetFileName(file));
            if (File.Exists(target) && File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly)) continue;
            File.Copy(file, target, overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(from)) CopyOver(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    /// <summary>The prepared repository's origin url (the template's bare folder) is this test's bare folder.</summary>
    private static void PointOriginAt(string repo, string templateBare, string bare)
    {
        var config = Path.Combine(repo, ".git", "config");
        var text = File.ReadAllText(config);
        var changed = text.Replace(InConfig(templateBare), InConfig(bare), StringComparison.Ordinal);
        if (changed == text) throw new InvalidOperationException("the prepared repository's origin url was not found in its config");
        File.WriteAllText(config, changed);
    }

    /// <summary>Git writes a path into its config with every backslash doubled.</summary>
    private static string InConfig(string path) => path.Replace("\\", "\\\\", StringComparison.Ordinal);

    /// <summary>
    /// Alpha on a person's repository: Ada's team copy holds one commit of its own (<c>Old</c>), origin (the fake, and a remote
    /// entry with a remote-tracking ref) has it too, and Ada's clone holds an uncommitted file. Fresh clones are fake folders.
    /// The repositories are copies of one prepared set (<see cref="RigTemplate"/>): no git runs here except one update-ref.
    /// </summary>
    internal static async Task<Rig> RigAsync(TeamsFixture f, bool originCopy = true)
    {
        var t = RigTemplate.Value;
        var first = t.First;
        var (_, ada, ben) = f.Team();
        var picked = Path.Combine(f.Db.Dir, "local-repo");
        Copy(t.Picked, picked);
        var bare = Path.Combine(f.Db.Dir, "origin.git");
        Copy(t.Bare, bare);
        PointOriginAt(picked, t.Bare, bare);
        await f.Repos.UseExistingRepoAsync(ada.TeamId, "Alpha", picked, Ct);
        var repo = f.Repos.RepoOf(ada.TeamId)!;
        var adaBranch = TeamRepos.BranchFor("Alpha", "Ada");
        var benBranch = TeamRepos.BranchFor("Alpha", "Ben");
        foreach (var m in new[] { ada, ben })
        {
            var path = f.Repos.CheckoutOf(m, repo).ClonePath;
            Copy(t.Clones[m.Name], path);
        }
        var adaClone = f.Repos.CheckoutOf(ada, repo).ClonePath;
        File.WriteAllText(Path.Combine(adaClone, Wip), "not committed");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection(f.Db.ConnectionString))
        {
            conn.Open();
            foreach (var m in new[] { ada, ben })
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO member_clones (member_id, path, branch, fetched_sha, created_at) VALUES ($m, $p, $b, $s, '2026-12-26T00:00:00Z');";
                cmd.Parameters.AddWithValue("$m", m.Id);
                cmd.Parameters.AddWithValue("$p", f.Repos.CheckoutOf(m, repo).ClonePath);
                cmd.Parameters.AddWithValue("$b", TeamRepos.BranchFor("Alpha", m.Name));
                cmd.Parameters.AddWithValue("$s", first);
                cmd.ExecuteNonQuery();
            }
        }
        // Ada's own branch in the team's copy: what the template's second repository has more than the first (refs, logs, objects).
        CopyOver(Path.Combine(t.Final, ".git"), Path.Combine(picked, ".git"));
        PointOriginAt(picked, t.Bare, bare);
        var old = t.Old;
        var origin = new FakeOrigin();
        origin.Refs["trunk"] = first;
        if (originCopy)
        {
            origin.Refs[adaBranch] = old;
            AgentGit.Host(picked, "update-ref", "refs/remotes/origin/" + adaBranch, old);
        }
        f.Repos.RestartOriginSeam = origin.Run;
        f.Repos.RestartCloneSeam = (temp, _) =>
        {
            Directory.CreateDirectory(temp);
            File.WriteAllText(Path.Combine(temp, "fresh.txt"), "new clone");
            return Task.CompletedTask;
        };
        return new Rig(f, ada, ben, picked, bare, first, old, adaClone, f.Repos.CheckoutOf(ben, repo).ClonePath, adaBranch, benBranch, origin, Wip);
    }

    internal static Func<CancellationToken, Task<string?>> Idle => _ => Task.FromResult<string?>(null);

    internal static async Task<RestartAnswer> GoAsync(Rig r, Func<CancellationToken, Task<string?>>? running = null, string member = "Ada")
    {
        var shown = await r.F.Repos.GitBranchRestartAsync(r.Ada.TeamId, "Alpha", null, member, running ?? Idle, null, Ct);
        var answer = await r.F.Repos.GitBranchRestartAsync(r.Ada.TeamId, "Alpha", null, member, running ?? Idle, shown.Token, Ct);
        // Nothing changes between the two calls, so a Stale answer is a fault, not something to ask again: it fails here with both plans.
        if (answer.Stale)
            Assert.Fail("The yes was answered Stale although nothing changed since the plan was shown. The plan differed in one of these fields:\n"
                + "shown:  " + Describe(shown.Plan) + "\n"
                + "second: " + Describe(answer.Plan));
        return answer;
    }

    private static string Describe(RestartPlan p) =>
        $"CloneNote={p.CloneNote ?? "null"} | CloneSha={p.CloneSha ?? "null"} | CloneHeadSha={p.CloneHeadSha ?? "null"} | TeamSha={p.TeamSha ?? "null"} | OriginSha={p.OriginSha ?? "null"} | "
        + $"OriginChanges={p.OriginChanges} | OriginNote={p.OriginNote ?? "null"} | LostCount={p.LostCount} | SizeBytes={p.SizeBytes} | Text={p.Text}";

    /// <summary>
    /// Breaks the member's clone config so git cannot read the clone; the error git prints holds the line number, so a different
    /// <paramref name="line"/> is a different error text. The clone folder is made a git folder first when it is not one.
    /// </summary>
    internal static void BreakCloneConfig(Rig r, int line)
    {
        if (!Directory.Exists(Path.Combine(r.AdaClone, ".git"))) AgentGit.Host(r.AdaClone, "init", "-q");
        var config = Path.Combine(r.AdaClone, ".git", "config");
        // The file keeps its size whichever line is bad: the plan counts the clone's size.
        var rows = Enumerable.Range(1, 12).Select(i => i == line ? "=== not a config line" : "# a comment line ").ToList();
        File.WriteAllText(config, string.Join('\n', rows) + "\n");
    }

    [Fact]
    public async Task ARestart_OfAClone_WhoseGitErrorChangesBetweenThePlanAndTheYes_StillGoesThrough()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        BreakCloneConfig(r, 1);
        var shown = await f.Repos.GitBranchRestartAsync(r.Ada.TeamId, "Alpha", null, "Ada", Idle, null, Ct);
        Assert.Contains("cannot be read by git", shown.Plan.CloneNote);
        BreakCloneConfig(r, 9);

        var answer = await f.Repos.GitBranchRestartAsync(r.Ada.TeamId, "Alpha", null, "Ada", Idle, shown.Token, Ct);

        Assert.False(answer.Stale);
        Assert.True(answer.Result!.Finished);
        Assert.Equal(r.Trunk, TeamRef(r));
    }
    internal static string TeamRef(Rig r) => Rev(r.Picked, "refs/heads/" + r.AdaBranch)!;

    internal static RestartManifest OnlyJournal(Rig r)
    {
        var all = r.F.Repos.RestartJournals();
        return Assert.Single(all).Manifest!;
    }

    internal static bool HasJournals(Rig r) =>
        Directory.Exists(r.F.Repos.BranchRestartsRoot) && Directory.EnumerateDirectories(r.F.Repos.BranchRestartsRoot).Any();

    // ------------------------------------------------------------------ the whole restart

    [Fact]
    public async Task ARestart_MovesTheCloneIntoABackup_SetsBothCopiesToTheBase_MakesTheNewClone_AndKeepsTheOldCommits()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);

        var answer = await GoAsync(r);
        var result = answer.Result!;
        Assert.True(result.Finished);
        Assert.True(result.OriginUpdated);
        Assert.Contains("now starts again from trunk", result.Message);

        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
        Assert.Equal(r.Trunk, Rev(r.Picked, "refs/remotes/origin/" + r.AdaBranch));
        var backup = Path.Combine(f.Repos.BranchRestartsRoot, result.BackupId);
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(backup, TeamRepos.RestartCloneFolder, Wip)));
        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);
        Assert.Equal(r.Old, OnlyJournal(r).TeamSha);
        Assert.Equal(r.Trunk, OnlyJournal(r).BaseSha);
        Assert.True(OnlyJournal(r).OriginChanged);

        // The new clone is in place, and the old clone's files are not.
        Assert.True(File.Exists(Path.Combine(r.AdaClone, "fresh.txt")));
        Assert.False(File.Exists(Path.Combine(r.AdaClone, Wip)));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(r.AdaClone)!, "repo.restart-*"));

        // The old commits are in the backup's bundle, and in no ref, reflog or branch of the team repository.
        var heads = AgentGit.Host(r.Picked, "bundle", "list-heads", Path.Combine(backup, TeamRepos.RestartBundleFile));
        Assert.Contains(r.Old, heads);
        Assert.Equal("", AgentGit.Host(r.Picked, "for-each-ref", "--contains", r.Old, "refs/"));
        Assert.DoesNotContain(r.Old, AgentGit.Run(r.Picked, Path.GetTempPath(), "reflog", "show", "refs/heads/" + r.AdaBranch).Stdout);
        Assert.Equal("", AgentGit.Host(r.Picked, "for-each-ref", "refs/sandbox/"));

        // The realign log has them, and the backup is listed ready.
        var log = File.ReadAllText(Path.Combine(r.Picked, ".git", TeamRepos.RealignLog));
        Assert.Contains(r.Old, log);
        Assert.Contains(result.BackupId, log);
        var listed = Assert.Single(f.Repos.GitBranchBackups());
        Assert.Equal("ready", listed.State);
        Assert.True(listed.CanRestore);
        Assert.Null(f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));

        var json = GitRoutes.RestartAnswerJson(answer);
        Assert.Equal(result.BackupId, (string?)json["result"]!["backupId"]);
        Assert.True((bool)json["result"]!["finished"]!);
        Assert.True((bool)json["result"]!["originUpdated"]!);
    }

    [Fact]
    public async Task WhenOriginHasNoCopyOfTheBranch_NothingIsSentToOrigin_AndTheRestartStillFinishes()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f, originCopy: false);
        var result = (await GoAsync(r)).Result!;
        Assert.True(result.Finished);
        Assert.False(result.OriginUpdated);
        Assert.Empty(r.Origin.Calls);
        Assert.False(r.Origin.Refs.ContainsKey(r.AdaBranch));
        Assert.False(OnlyJournal(r).OriginChanged);
        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.Contains("Origin has no copy", result.Message);
    }

    [Fact]
    public async Task APushGitHubRefuses_GivesPushRefusalsReason_PutsTheCloneBack_AndChangesNothing()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        r.Origin.RefuseWith = " ! [remote rejected] abc -> branch (protected branch hook declined)\nremote: error: GH006: Protected branch update failed for refs/heads/x.\nremote: error: Changes must be made through a pull request.";

        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => GoAsync(r));
        Assert.Equal("push_rejected", refused.Code);
        Assert.Contains("a rule of the repository refused it", refused.Message);
        Assert.DoesNotContain("remote:", refused.Message);
        Assert.DoesNotContain("[remote rejected]", refused.Message);
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(r.AdaClone, Wip)));
        Assert.Equal(r.Old, TeamRef(r));
        Assert.Equal(r.Old, r.Origin.Refs[r.AdaBranch]);
        Assert.False(HasJournals(r));
        Assert.Empty(f.Repos.GitBranchBackups());
    }

    [Fact]
    public async Task OriginOutOfReach_RollsBack_WithNoSecretInTheReason()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        r.Origin.Down = true;
        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => GoAsync(r));
        Assert.Equal("push_failed", refused.Code);
        Assert.DoesNotContain("secret", refused.Message);
        Assert.True(File.Exists(Path.Combine(r.AdaClone, Wip)));
        Assert.Equal(r.Old, TeamRef(r));
        Assert.False(HasJournals(r));
    }

    [Fact]
    public async Task OriginMovedSinceItWasFetched_IsNotOverwritten_AndNothingChanges()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var shown = await f.Repos.GitBranchRestartAsync(r.Ada.TeamId, "Alpha", null, "Ada", Idle, null, Ct);
        r.Origin.Refs[r.AdaBranch] = new string('a', 40);
        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchRestartAsync(r.Ada.TeamId, "Alpha", null, "Ada", Idle, shown.Token, Ct));
        Assert.Equal("push_rejected", refused.Code);
        Assert.Equal(new string('a', 40), r.Origin.Refs[r.AdaBranch]);
        Assert.True(File.Exists(Path.Combine(r.AdaClone, Wip)));
        Assert.False(HasJournals(r));
    }

    [Fact]
    public async Task RunningIsAskedAgainAfterTheManifestIsWritten_AndASessionQueuedMeanwhileRefuses()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var sawManifest = new List<bool>();
        Task<string?> Running(CancellationToken _)
        {
            // Asked for the plan, for the confirm's plan, and once more after the manifest is written: only the last one refuses.
            sawManifest.Add(HasJournals(r));
            return Task.FromResult<string?>(HasJournals(r) ? "an interactive session is queued or open" : null);
        }
        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => GoAsync(r, Running));
        Assert.Equal("running", refused.Code);
        Assert.Equal([false, false, true], sawManifest);        Assert.True(File.Exists(Path.Combine(r.AdaClone, Wip)));
        Assert.Equal(r.Old, TeamRef(r));
        Assert.False(HasJournals(r));
        Assert.Empty(r.Origin.Calls);
    }

    [Fact]
    public async Task ALockedCloneFolder_IsAPlainRefusal_AndNothingChanged()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "an open file keeps a folder from being renamed on Windows only");
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        using var held = new FileStream(Path.Combine(r.AdaClone, Wip), FileMode.Open, FileAccess.Read, FileShare.None);
        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => GoAsync(r));
        Assert.Equal("folder", refused.Code);
        Assert.Contains("Nothing changed", refused.Message);
        Assert.Equal(r.Old, TeamRef(r));
        Assert.False(HasJournals(r));
        Assert.Empty(r.Origin.Calls);
    }

    // ------------------------------------------------------------------ a stop, and the way the app finishes

    internal static async Task StopAtAsync(Rig r, string phase)
    {
        var phases = new List<string>();
        r.F.Repos.RestartPhaseReached = reached => { phases.Add(reached); if (reached == phase) throw new StopHere(); };
        try
        {
            var answer = await GoAsync(r);
            Assert.Fail($"The restart did not reach the phase '{phase}'. It answered Stale={answer.Stale}, Result={(answer.Result is null ? "none" : $"Finished={answer.Result.Finished}, Message={answer.Result.Message}")}; phases reached: [{string.Join(", ", phases)}].");
        }
        catch (StopHere)
        {
        }
        finally
        {
            r.F.Repos.RestartPhaseReached = null;
        }
    }

    [Fact]
    public async Task AStopAfterGitHubsCopyWasSet_AnotherMembersRunPublishes_AndTheOldCommitsDoNotGoBackToOrigin()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
        Assert.Equal(r.Old, TeamRef(r));
        Assert.Equal(RestartPhases.Pushed, OnlyJournal(r).Phase);

        // The team's copy still holds the old commits and origin's remote-tracking ref is at the base: a plain fast-forward.
        var report = await f.Repos.PublishAsync(r.Ben, Ct);
        Assert.Equal(TeamPublishResult.NothingToPublish, report.Result);
        Assert.DoesNotContain(r.AdaBranch, report.Branches);
        Assert.Null(Rev(r.Bare, "refs/heads/" + r.AdaBranch));
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
    }

    [Fact]
    public async Task AStopAfterGitHubsCopyWasSet_ASyncLeavesTheBranchAlone_AndTheRecoveryFinishesFromTheManifest()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        AgentGit.Host(r.Picked, "switch", "-q", "trunk");
        var next = Commit(r.Picked, "next.txt", "next");
        r.Origin.Refs["trunk"] = next;
        await StopAtAsync(r, RestartPhases.Pushed);

        var sync = await f.Repos.SyncBranchesAsync(r.Ada.TeamId, "Alpha", "1", Ct, force: true);
        Assert.DoesNotContain(r.AdaBranch, sync.Moved);
        Assert.Equal(r.Old, TeamRef(r));

        // The recovery uses the commits the manifest recorded: the team's copy goes from Old to the base the restart chose.
        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(next, TeamRef(r));
        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);
        Assert.True(File.Exists(Path.Combine(r.AdaClone, "fresh.txt")));
        Assert.False(File.Exists(Path.Combine(r.AdaClone, Wip)));
        Assert.Null(f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));
        // Now the sync may move it.
        Commit(r.Picked, "later.txt", "later");
        var again = await f.Repos.SyncBranchesAsync(r.Ada.TeamId, "Alpha", "2", Ct, force: true);
        Assert.Contains(r.AdaBranch, again.Moved);
    }

    [Fact]
    public async Task AStopInTheMiddleOfTheNewClone_LeavesNoHalfCloneWhereAStartLooks_AndTheRecoveryMakesIt()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        f.Repos.RestartCloneSeam = (temp, _) =>
        {
            Directory.CreateDirectory(temp);
            File.WriteAllText(Path.Combine(temp, "half.txt"), "half");
            throw new StopHere();
        };
        await Assert.ThrowsAsync<StopHere>(() => GoAsync(r));

        Assert.False(Directory.Exists(r.AdaClone) && Directory.EnumerateFileSystemEntries(r.AdaClone).Any(), "no half clone at the clone folder");
        Assert.NotEmpty(Directory.GetDirectories(Path.GetDirectoryName(r.AdaClone)!, "repo.restart-*"));
        Assert.Equal(RestartPhases.Moved, OnlyJournal(r).Phase);
        Assert.NotNull(f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));
        Assert.Null(f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ben"));

        // An empty repo folder (a terminal's sandbox makes one) counts as none.
        Directory.CreateDirectory(r.AdaClone);
        f.Repos.RestartCloneSeam = (temp, _) =>
        {
            Directory.CreateDirectory(temp);
            File.WriteAllText(Path.Combine(temp, "fresh.txt"), "new clone");
            return Task.CompletedTask;
        };
        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);
        Assert.True(File.Exists(Path.Combine(r.AdaClone, "fresh.txt")));
        Assert.False(File.Exists(Path.Combine(r.AdaClone, "half.txt")));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(r.AdaClone)!, "repo.restart-*"));
    }

    [Fact]
    public async Task ACloneThatFailsToMake_KeepsTheRestartOpen_OnlyForThatMember_AndThePlainReasonIsGiven()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        f.Repos.RestartCloneSeam = (temp, _) =>
        {
            Directory.CreateDirectory(temp);
            throw new IOException("the disk is full");
        };
        var result = (await GoAsync(r)).Result!;
        Assert.False(result.Finished);
        Assert.Contains("cannot start until it is finished", result.Message);
        Assert.Contains("disk is full", result.Message);
        Assert.Contains("tries again when it starts", result.Message);
        Assert.DoesNotContain("by itself", result.Message);
        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(r.AdaClone)!, "repo.restart-*"));
        Assert.Contains("cannot start yet", f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));

        // Only Ada's start is refused (PrepareAsync recovers first and cannot).
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Repos.PrepareAsync(r.Ada, Ct));
        Assert.Contains("not finished", refused.Message);
        Assert.Null(f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ben"));
    }

    [Fact]
    public async Task AStopBeforeTheClonewasMoved_IsRolledBack_AndAStopWhilePushing_PushesAgainFromTheManifest()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Moving);
        Assert.True(File.Exists(Path.Combine(r.AdaClone, Wip)));
        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.False(HasJournals(r));
        Assert.True(File.Exists(Path.Combine(r.AdaClone, Wip)));
        Assert.Equal(r.Old, TeamRef(r));
        Assert.Empty(r.Origin.Calls);

        // Stopped after the clone moved, before origin was asked: the recovery asks, pushes with the lease on the recorded commit, and goes on.
        await StopAtAsync(r, RestartPhases.Pushing);
        Assert.False(File.Exists(Path.Combine(r.AdaClone, Wip)));
        Assert.Equal(r.Old, r.Origin.Refs[r.AdaBranch]);
        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.Equal(RestartPhases.Done, f.Repos.RestartJournals().Last().Manifest!.Phase);
    }

    [Fact]
    public async Task WhileOriginCannotBeReached_TheRecoveryWaits_AndRefusesOnlyThatMembersStart()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushing);
        r.Origin.Down = true;
        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(RestartPhases.Pushing, OnlyJournal(r).Phase);
        Assert.Equal(r.Old, TeamRef(r));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Repos.PrepareAsync(r.Ada, Ct));
        Assert.Contains("cannot start yet", refused.Message);
        Assert.DoesNotContain("secret", refused.Message);
        // Ben has a clone with files: his start is not held up (his start reads the clone through git's local transport).
        if (!SandboxGit.InsideWindowsSandbox)
        {
            var ben = await f.Repos.PrepareAsync(r.Ben, Ct);
            Assert.Equal(r.BenClone, ben.ClonePath);
        }

        r.Origin.Down = false;
        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
    }

    [Fact]
    public async Task AnEmptyRepoFolderAtTheMovingPhase_CountsAsNone_AndTheRestartGoesOn()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        // The clone is in the backup; a terminal's sandbox made an empty repo folder. Put the phase back to "moving".
        var folder = f.Repos.RestartJournals().Single().Folder;
        var m = OnlyJournal(r);
        m.Phase = RestartPhases.Moving;
        File.WriteAllText(Path.Combine(folder, TeamRepos.RestartManifestFile), JsonSerializer.Serialize(m, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        Directory.CreateDirectory(r.AdaClone);

        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(folder, TeamRepos.RestartCloneFolder, Wip)));
    }

    [Fact]
    public async Task AtAppStart_TheRecoveryRunsInTheBackground_AndTheMemberIsSkippedByTheFetchBack()
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, SandboxGit.Reason);
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushing);
        r.Origin.Down = true;

        await f.Repos.FetchBackAllAsync([r.Ada, r.Ben], Ct);
        await f.Repos.RestartRecovery;
        Assert.Equal(RestartPhases.Pushing, OnlyJournal(r).Phase);
        Assert.Null(f.Repos.Row(r.Ada.Id)!.LastError);
        Assert.Contains(f.Log, l => l.Contains("start-up fetch-back skipped"));

        r.Origin.Down = false;
        await f.Repos.FetchBackAllAsync([r.Ada, r.Ben], Ct);
        await f.Repos.RestartRecovery;
        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);
    }

    // ------------------------------------------------------------------ every place that moves, pushes or deletes a branch

    private static async Task<Rig> OpenRestartAsync(TeamsFixture f)
    {
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        return r;
    }

    [Fact]
    public async Task Realign_Refuses_ABranchWithAnUnfinishedRestart()
    {
        using var f = new TeamsFixture();
        var r = await OpenRestartAsync(f);
        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchRealignAsync(r.Ada.TeamId, "Alpha", null, "Ada", Idle, ct: Ct));
        Assert.Equal("unfinished", refused.Code);
        Assert.Equal(r.Old, TeamRef(r));
    }

    [Fact]
    public async Task TheDialogsDelete_Refuses_ABranchWithAnUnfinishedRestart()
    {
        using var f = new TeamsFixture();
        var r = await OpenRestartAsync(f);
        var plan = await f.Repos.GitDeleteBranchesAsync(r.Ada.TeamId, "Alpha", ["Ada", "Ben"], null, [r.AdaBranch], false, [r.AdaBranch], null, Ct);
        Assert.Contains("REFUSED", plan.Plan);
        Assert.Contains("not finished", plan.Plan);
        Assert.True(plan.Empty);
        Assert.Equal(r.Old, TeamRef(r));
    }

    [Fact]
    public async Task TheConciergesDeletePushAndSync_RefuseABranchWithAnUnfinishedRestart_AtPlanTimeAndAtTheMomentOfActing()
    {
        using var f = new TeamsFixture();
        var r = await OpenRestartAsync(f);
        var git = new global::Yawble.Core.Concierge.ConciergeGit(f.Repos.Git, f.Repos.Pusher);
        string? Open(string b) => f.Repos.UnfinishedRestartOfBranch(r.Ada.TeamId, b);
        var repo = new global::Yawble.Core.Concierge.ActionRepo("main", r.Picked, "trunk", [], Open);

        var plan = await git.PlanDeleteAsync(repo, [r.AdaBranch], [r.AdaBranch], true, Ct);
        Assert.Contains("REFUSED", plan.Text);
        Assert.True(plan.Empty);
        await Assert.ThrowsAsync<ArgumentException>(() => git.SyncBranchAsync(repo, r.AdaBranch, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => git.PushBranchAsync(repo, r.AdaBranch, Ct));
        Assert.Equal(r.Old, TeamRef(r));

        // Planned while the branch was free, then a restart began: the run keeps it.
        var free = new global::Yawble.Core.Concierge.ActionRepo("main", r.Picked, "trunk", []);
        var freePlan = await git.PlanDeleteAsync(free, [r.AdaBranch], [r.AdaBranch], false, Ct);
        Assert.False(freePlan.Empty);
        var done = await new global::Yawble.Core.Concierge.ConciergeGit(f.Repos.Git, f.Repos.Pusher)
            .PlanDeleteAsync(new global::Yawble.Core.Concierge.ActionRepo("main", r.Picked, "trunk", [], b => b == r.AdaBranch ? "held" : null), [r.AdaBranch], [r.AdaBranch], false, Ct);
        Assert.True(done.Empty);
        Assert.Equal(r.Old, TeamRef(r));
    }

    [Fact]
    public async Task TheFetchBackOfAMemberWithAnUnfinishedRestart_FetchesNothingAndRecordsNoError()
    {
        using var f = new TeamsFixture();
        var r = await OpenRestartAsync(f);
        var fetched = await f.Repos.FetchBackAsync(r.Ada, Ct);
        Assert.Null(fetched.Error);
        Assert.Null(f.Repos.Row(r.Ada.Id)!.LastError);
        Assert.Equal(r.Old, TeamRef(r));
    }

    [Fact]
    public async Task TheMergedBranchesTidyOnOrigin_LeavesABranchWithAnUnfinishedRestart()
    {
        using var f = new TeamsFixture();
        var r = await OpenRestartAsync(f);
        // The branch looks merged (the old commit is in the base) and origin's copy is at the base: the tidy would delete it.
        AgentGit.Host(r.Picked, "merge", "-q", "--ff-only", r.AdaBranch);
        AgentGit.Host(r.Picked, "update-ref", "refs/remotes/origin/trunk", r.Old);
        var report = await f.Repos.PublishAsync(r.Ben, Ct);
        Assert.Equal(TeamPublishResult.NothingToPublish, report.Result);
        Assert.DoesNotContain(f.Log, l => l.Contains("on origin", StringComparison.Ordinal));
        Assert.Equal(r.Old, TeamRef(r));
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
    }

    // ------------------------------------------------------------------ sessions

    private static async Task<BusEngine> EngineAsync(TeamsFixture f, int slots = 4)
    {
        var bus = new BusEngine(f.Db.OpenStore(), new UnavailableRunner(), new BusOptions { Repos = f.Repos, IdleOffer = false, MaxConcurrentAgents = () => slots });
        await bus.StartAsync(Ct);
        return bus;
    }

    [Fact]
    public async Task ASessionQueuedOrOpenWithNoOutput_IsSeenByTheRunningCheck_AndTheTerminalHubDoesNotSeeIt()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await using var bus = await EngineAsync(f, slots: 1);
        var hold = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        // Ben's session takes the one slot; Ada's waits in the queue with no terminal output.
        var benTicket = await bus.RequestSessionAsync("Alpha", "Ben", async t => { started.TrySetResult(); await hold.Task.WaitAsync(t); }, Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var adaTicket = await bus.RequestSessionAsync("Alpha", "Ada", _ => Task.CompletedTask, Ct);
        Assert.False(adaTicket.Admission.IsCompleted);

        Assert.False(new Yawble.Core.Ui.TerminalHub(new Yawble.Core.Ui.AppEvents()).IsLive(Yawble.Core.Ui.TerminalHub.MemberChannel(r.Ada.Id)));
        var why = await bus.MemberBusyWhyAsync(r.Ada.Id, Ct);
        Assert.Contains("interactive session", why);

        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => GoAsync(r, token => bus.MemberBusyWhyAsync(r.Ada.Id, token)));
        Assert.Equal("running", refused.Code);
        Assert.True(File.Exists(Path.Combine(r.AdaClone, Wip)));
        Assert.False(HasJournals(r));

        hold.SetResult();
        await adaTicket.Completion.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Null(adaTicket.StartRefusal);
        await benTicket.Completion.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task ASessionIsRefusedWhenItIsAskedFor_AndAgainWhenItsBodyStarts_WhileTheRestartIsNotFinished()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await using var bus = await EngineAsync(f, slots: 1);
        var hold = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var benTicket = await bus.RequestSessionAsync("Alpha", "Ben", async t => { started.TrySetResult(); await hold.Task.WaitAsync(t); }, Ct);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        var ran = false;
        var adaTicket = await bus.RequestSessionAsync("Alpha", "Ada", _ => { ran = true; return Task.CompletedTask; }, Ct);

        // The restart begins (its manifest is on disk) while Ada's session waits in the queue.
        await StopAtAsync(r, RestartPhases.Moving);
        hold.SetResult();
        await adaTicket.Completion.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.False(ran);
        Assert.Contains("cannot start yet", adaTicket.StartRefusal);
        await benTicket.Completion.WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var refused = await Assert.ThrowsAsync<BusRefusal>(() => bus.RequestSessionAsync("Alpha", "Ada", _ => Task.CompletedTask, Ct));
        Assert.Equal("unfinished", refused.Code);
        // Ben is not held up.
        var ben = await bus.RequestSessionAsync("Alpha", "Ben", _ => Task.CompletedTask, Ct);
        await ben.Completion.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        Assert.Null(ben.StartRefusal);
    }

    [Fact]
    public async Task TheGuardrailChecksSlot_ReportsAnUnfinishedRestartInsteadOfRunningNothing()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Moving);
        await using var bus = await EngineAsync(f);
        var slot = global::Yawble.Core.Guardrail.GuardrailRunSlots.From(bus);
        var ran = false;
        var refused = await Assert.ThrowsAsync<global::Yawble.Core.Guardrail.GuardrailException>(() => slot("Alpha", "Ada", _ => { ran = true; return Task.CompletedTask; }, Ct, null));
        Assert.Equal("unfinished", refused.Code);
        Assert.False(ran);
    }

    // ------------------------------------------------------------------ the second part: fixes after the review

    internal static void Sql(TeamsFixture f, string sql, params (string, object)[] args)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection(f.Db.ConnectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task AJournalAReaderHasOpen_IsReplacedOnceTheReaderLetsGo_AndOneThatCannotBeReadIsNeverTakenForNone()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        var file = Path.Combine(f.Repos.RestartJournals().Single().Folder, TeamRepos.RestartManifestFile);

        // A reader (sharing as the app's own reads do) is open while the recovery writes: the write tries again and goes through.
        var reader = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var letGo = Task.Delay(80, Ct).ContinueWith(_ => reader.Dispose(), TaskScheduler.Default);
        await f.Repos.RecoverRestartsAsync(null, Ct);
        await letGo;
        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);

        // A journal that exists but cannot be read just now counts as open for everyone, never as none.
        var locked = Path.Combine(f.Repos.BranchRestartsRoot, "locked-1");
        Directory.CreateDirectory(locked);
        var lockedFile = Path.Combine(locked, TeamRepos.RestartManifestFile);
        File.WriteAllText(lockedFile, "{}");
        using (new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Contains("cannot be read just now", f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ben"));
            Assert.Contains("cannot be read just now", f.Repos.UnfinishedRestartOfBranch(r.Ada.TeamId, r.BenBranch));
            Assert.Equal("unfinished", (await Assert.ThrowsAsync<TeamGitRefusal>(() => GoAsync(r, member: "Ben"))).Code);
        }
        Assert.Null(f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ben"));
    }

    [Fact]
    public async Task AFailureAfterTheCloneMoved_IsAnsweredAsNotFinished_WithThePlainReason_AndTheAppFinishesItLater()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        f.Repos.RestartPhaseReached = p => { if (p == RestartPhases.Pushing) throw new IOException("the disk went away"); };
        var result = (await GoAsync(r)).Result!;
        f.Repos.RestartPhaseReached = null;
        Assert.False(result.Finished);
        Assert.Contains("the disk went away", result.Message);
        Assert.Contains("tries again when it starts", result.Message);
        Assert.Contains("next run starts", result.Message);
        Assert.Contains("is refused", result.Message);
        Assert.DoesNotContain("by itself", result.Message);
        Assert.Equal(RestartPhases.Pushing, OnlyJournal(r).Phase);
        Assert.False(File.Exists(Path.Combine(r.AdaClone, Wip)));
        Assert.Contains("tries again when it starts", f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));

        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);
        Assert.Equal(r.Trunk, TeamRef(r));
    }

    [Fact]
    public async Task ACancelledRequest_DoesNotStopTheRestartHalfway_OnceTheCloneBeganToMove()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var shown = await f.Repos.GitBranchRestartAsync(r.Ada.TeamId, "Alpha", null, "Ada", Idle, null, Ct);
        using var closed = new CancellationTokenSource();
        f.Repos.RestartPhaseReached = p => { if (p == RestartPhases.Moving) closed.Cancel(); };
        var answer = await f.Repos.GitBranchRestartAsync(r.Ada.TeamId, "Alpha", null, "Ada", Idle, shown.Token, closed.Token);
        f.Repos.RestartPhaseReached = null;
        Assert.True(closed.IsCancellationRequested);
        Assert.True(answer.Result!.Finished);
        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
        Assert.True(File.Exists(Path.Combine(r.AdaClone, "fresh.txt")));
        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);
    }

    [Fact]
    public async Task TheTrackingRefsReflogIsExpired_AlsoWhenTheTeamHasNoCopyOfTheBranch()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        AgentGit.Host(r.Picked, "update-ref", "-d", "refs/heads/" + r.AdaBranch);
        var result = (await GoAsync(r)).Result!;
        Assert.True(result.Finished);
        Assert.True(result.OriginUpdated);
        Assert.Equal(r.Trunk, Rev(r.Picked, "refs/remotes/origin/" + r.AdaBranch));
        Assert.DoesNotContain(r.Old[..7], AgentGit.Run(r.Picked, Path.GetTempPath(), "reflog", "show", "refs/remotes/origin/" + r.AdaBranch).Stdout);
        Assert.Equal("", AgentGit.Host(r.Picked, "for-each-ref", "--contains", r.Old, "refs/"));
        Assert.Null(Rev(r.Picked, "refs/heads/" + r.AdaBranch));
    }

    [Fact]
    public async Task AFolderAtTheCloneFolder_CountsAsTheCloneOnlyWhenItIsAReadableGitClone_ElseTheRestartStaysOpenAndNothingIsDeleted()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Moved);
        Directory.CreateDirectory(r.AdaClone);
        File.WriteAllText(Path.Combine(r.AdaClone, "stray.txt"), "x");

        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(RestartPhases.Moved, OnlyJournal(r).Phase);
        Assert.Contains("not a readable git clone", f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));
        Assert.True(File.Exists(Path.Combine(r.AdaClone, "stray.txt")));

        Copy(Path.Combine(r.BenClone, ".git"), Path.Combine(r.AdaClone, ".git"));
        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);
        Assert.True(File.Exists(Path.Combine(r.AdaClone, "stray.txt")));
    }

    [Fact]
    public async Task AMemberRemovedDuringARestart_LeavesTheBackupListedAndDeletable_AndTheOldCloneIsStillThere()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        Sql(f, "DELETE FROM member_clones WHERE member_id = $m;", ("$m", r.Ada.Id));
        Sql(f, "DELETE FROM members WHERE id = $m;", ("$m", r.Ada.Id));

        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(RestartPhases.Pushed, OnlyJournal(r).Phase);
        var listed = Assert.Single(f.Repos.GitBranchBackups());
        Assert.Equal("unfinished", listed.State);
        Assert.False(listed.CanRestore);
        Assert.Contains("no longer a member", listed.WhyNot);
        Assert.Contains("delete this backup", listed.WhyNot);
        Assert.Equal("not committed", File.ReadAllText(Path.Combine(listed.Path, TeamRepos.RestartCloneFolder, Wip)));
        // A member hired later under the same name is held back until the backup is deleted.
        Assert.Contains("cannot start yet", f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));

        var plan = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", listed.Id, null, Ct);
        Assert.Contains("last copy", plan.Text);
        Assert.Contains("never finished", plan.Text);
        var done = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", listed.Id, plan.Token, Ct);
        Assert.Contains("is deleted", done.Result);
        Assert.Empty(f.Repos.GitBranchBackups());
        Assert.Null(f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));
        AssertOldCommitsGone(r);
    }

    [Fact]
    public async Task ATeamRenamedDuringARestart_IsFinishedUnderItsNewName_AndATeamDeletedLeavesTheBackupForAnyTeamsDialog()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Moved);
        // A rename keeps the team's folder (teams.folder) and its branches.
        Sql(f, "UPDATE teams SET folder = COALESCE(NULLIF(folder, ''), name) WHERE id = $t;", ("$t", r.Ada.TeamId));
        Sql(f, "UPDATE teams SET name = 'Beta' WHERE id = $t;", ("$t", r.Ada.TeamId));
        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);
        Assert.Contains(f.Log, l => l.Contains("team Beta: restarted", StringComparison.Ordinal));
        Assert.DoesNotContain(f.Log, l => l.Contains("team Alpha: restarted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADeletedTeamsBackup_IsListedAsAnOrphan_AndAnotherTeamMayDeleteIt_ButNeverPutItBack()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var result = (await GoAsync(r)).Result!;
        var otherTeamId = f.Team("Other").Ada.TeamId;
        var other = f.Repos;
        Sql(f, "DELETE FROM teams WHERE id = $t;", ("$t", r.Ada.TeamId));
        var listed = Assert.Single(f.Repos.GitBranchBackups());
        Assert.True(listed.Orphan);
        // Another team's dialog: the delete plan is allowed, a restore is not (no such backup for it).
        var plan = await other.GitBranchBackupDeleteAsync(otherTeamId, "Other", result.BackupId, null, Ct);
        Assert.Contains("no longer exists", plan.Text);
        Assert.Contains("last copy", plan.Text);
        Assert.Equal("no_such_backup", (await Assert.ThrowsAsync<TeamGitRefusal>(() => other.GitBranchRestoreAsync(otherTeamId, "Other", result.BackupId, Idle, null, Ct))).Code);
        var done = await other.GitBranchBackupDeleteAsync(otherTeamId, "Other", result.BackupId, plan.Token, Ct);
        Assert.Contains("is deleted", done.Result);
        Assert.Empty(f.Repos.GitBranchBackups());
    }

    [Fact]
    public async Task AMemberRemovedDuringARestartAndHiredAgainUnderTheSameName_IsHeldBackWithTheWayOut_AndStartsAfterTheBackupIsDeleted()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        Sql(f, "DELETE FROM member_clones WHERE member_id = $m;", ("$m", r.Ada.Id));
        Sql(f, "DELETE FROM members WHERE id = $m;", ("$m", r.Ada.Id));
        MemberRef again;
        using (var store = f.Db.OpenStore()) again = store.AddMember(r.Ada.TeamId, "Ada", MemberRole.Member, "claude");

        // The member of that name exists again but has no clone record: the restart can never be finished.
        var listed = Assert.Single(f.Repos.GitBranchBackups());
        Assert.Equal("unfinished", listed.State);
        Assert.False(listed.CanRestore);
        Assert.True(listed.CanDelete);
        Assert.Contains("no clone of", listed.WhyNot);
        Assert.Contains("delete this backup", listed.WhyNot);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => f.Repos.PrepareAsync(again, Ct));
        Assert.Contains("cannot start yet", refused.Message);
        Assert.Contains("deleted in the Git dialog", refused.Message);
        Assert.Equal(RestartPhases.Pushed, OnlyJournal(r).Phase);

        var plan = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", listed.Id, null, Ct);
        Assert.Contains("last copy", plan.Text);
        Assert.Contains("has no clone of", plan.Text);
        Assert.Contains("moves from", plan.Text);
        var done = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", listed.Id, plan.Token, Ct);
        Assert.Contains("is deleted", done.Result);
        Assert.Empty(f.Repos.GitBranchBackups());
        Assert.Null(f.Repos.UnfinishedRestartReason(r.Ada.TeamId, "Ada"));
        // The team's copy is at the base, so a clone made now is not made from the old commits; nothing in the team repository holds them.
        AssertOldCommitsGone(r);
    }

    /// <summary>The team's copy is at the base commit, GitHub's is untouched by the delete, and no ref or branch reflog holds the old commit.</summary>
    private static void AssertOldCommitsGone(Rig r)
    {
        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);
        Assert.Equal("", AgentGit.Host(r.Picked, "for-each-ref", "--contains", r.Old, "--format=%(refname)"));
        foreach (var name in new[] { "refs/heads/" + r.AdaBranch, "refs/remotes/origin/" + r.AdaBranch })
            Assert.DoesNotContain(r.Old, AgentGit.Run(r.Picked, Path.GetTempPath(), "reflog", "show", "--format=%H", name).Stdout);
    }

    private static async Task<MemberRef> RemoveAdaAsync(Rig r, bool hireAgain)
    {
        Sql(r.F, "DELETE FROM member_clones WHERE member_id = $m;", ("$m", r.Ada.Id));
        Sql(r.F, "DELETE FROM members WHERE id = $m;", ("$m", r.Ada.Id));
        await Task.CompletedTask;
        if (!hireAgain) return r.Ada;
        using var store = r.F.Db.OpenStore();
        return store.AddMember(r.Ada.TeamId, "Ada", MemberRole.Member, "claude");
    }

    private static async Task<(BackupDeletePlan Plan, string Id)> PlanAsync(Rig r)
    {
        var id = Assert.Single(r.F.Repos.GitBranchBackups()).Id;
        return (await r.F.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, null, Ct), id);
    }

    [Fact]
    public async Task APushStoppedBeforeItsAnswer_WithGitHubAtTheBase_MovesTheTeamsCopyToTheBase_WhenTheBackupIsDeleted()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushing);
        r.Origin.Refs[r.AdaBranch] = r.Trunk;
        await RemoveAdaAsync(r, false);
        var (plan, id) = await PlanAsync(r);
        Assert.Contains("moves from", plan.Text);
        await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct);
        Assert.Empty(f.Repos.GitBranchBackups());
        AssertOldCommitsGone(r);
    }

    [Fact]
    public async Task APushStoppedBeforeItsAnswer_WithGitHubStillAtTheOldCommit_LeavesBothCopiesAlone_AndTheLastCopyIsOfTheCloneOnly()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushing);
        await RemoveAdaAsync(r, false);
        var (plan, id) = await PlanAsync(r);
        Assert.Contains("stay where they are", plan.Text);
        Assert.Contains("last copy of the old clone, and", plan.Text);
        Assert.DoesNotContain("old clone and the old commits", plan.Text);
        await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct);
        Assert.Empty(f.Repos.GitBranchBackups());
        Assert.Equal(r.Old, TeamRef(r));
        Assert.Equal(r.Old, r.Origin.Refs[r.AdaBranch]);
    }

    [Fact]
    public async Task APushStoppedBeforeItsAnswer_WithGitHubDown_IsRefusedAsPushFailed_AndNothingChanges_UntilGitHubAnswers()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushing);
        r.Origin.Refs[r.AdaBranch] = r.Trunk;
        await RemoveAdaAsync(r, false);
        r.Origin.Down = true;
        var id = Assert.Single(f.Repos.GitBranchBackups()).Id;
        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, null, Ct));
        Assert.Equal("push_failed", refused.Code);
        Assert.DoesNotContain("secret", refused.Message);
        Assert.True(Directory.Exists(Path.Combine(f.Repos.BranchRestartsRoot, id)));
        Assert.Equal(r.Old, TeamRef(r));

        r.Origin.Down = false;
        var (plan, _) = await PlanAsync(r);
        await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct);
        AssertOldCommitsGone(r);
    }

    [Fact]
    public async Task AnAnswerThatChangesBetweenThePlanAndTheDelete_ShowsANewPlan_AndChangesNothing()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushing);
        await RemoveAdaAsync(r, false);
        var (plan, id) = await PlanAsync(r);
        r.Origin.Refs[r.AdaBranch] = r.Trunk;
        var stale = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct);
        Assert.True(stale.Stale);
        Assert.Contains("moves from", stale.Text);
        Assert.Equal(r.Old, TeamRef(r));
        Assert.True(Directory.Exists(Path.Combine(f.Repos.BranchRestartsRoot, id)));
    }

    [Fact]
    public async Task ARestartStoppedWhileMoving_LeavesBothCopiesAlone_WhenTheBackupIsDeleted()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Moving);
        await RemoveAdaAsync(r, true);
        r.Origin.Calls.Clear();
        var (plan, id) = await PlanAsync(r);
        Assert.Contains("stay where they are", plan.Text);
        await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct);
        Assert.Empty(f.Repos.GitBranchBackups());
        Assert.Equal(r.Old, TeamRef(r));
        Assert.Equal(r.Old, r.Origin.Refs[r.AdaBranch]);
        Assert.Empty(r.Origin.Calls);
    }

    [Fact]
    public async Task ATeamsCopyAtAThirdCommit_IsNotMoved_AndThePlanSaysItStaysWhereItIs()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        AgentGit.Host(r.Picked, "switch", "-q", r.AdaBranch);
        var third = Commit(r.Picked, "third.txt", "third");
        AgentGit.Host(r.Picked, "switch", "-q", "trunk");
        await RemoveAdaAsync(r, true);
        var (plan, id) = await PlanAsync(r);
        Assert.Contains("stays where it is", plan.Text);
        Assert.DoesNotContain("moves from", plan.Text);
        var done = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct);
        Assert.Contains("stays at", done.Result);
        Assert.Equal(third, TeamRef(r));
        Assert.Empty(f.Repos.GitBranchBackups());
    }

    [Fact]
    public async Task ATeamsCopyThatIsAlreadyAtTheBase_IsLeftAndItsReflogsAreStillCleared()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Moved);
        await RemoveAdaAsync(r, true);
        var (plan, id) = await PlanAsync(r);
        Assert.Contains("already at the base", plan.Text);
        await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct);
        AssertOldCommitsGone(r);
    }

    /// <summary>The shared view's fetch through a bundle of the team repository, so no git transport between folders is needed.</summary>
    private static void UseBundleFetch(TeamsFixture f)
    {
        f.Repos.SharedFetchSeam = (shared, repo, _) =>
        {
            var file = Path.Combine(f.Db.Dir, Guid.NewGuid().ToString("N") + ".bundle");
            AgentGit.Host(repo, "bundle", "create", "-q", file, "--branches");
            AgentGit.Host(shared, "fetch", "-q", "--no-tags", "--prune", file, "+refs/heads/*:refs/heads/*");
            File.Delete(file);
            return Task.CompletedTask;
        };
    }

    private static string SharedBundleHeads(Rig r)
    {
        var shared = r.F.Repos.SharedRepoPath("Alpha");
        return AgentGit.Host(shared, "bundle", "list-heads", Path.Combine(shared, TeamRepos.SharedBundleFile));
    }

    [Theory]
    [InlineData(RestartPhases.Moved)]
    [InlineData(RestartPhases.Pushed)]
    public async Task ARestartStoppedAfterTheTeamsCopyWasMoved_RefreshesTheSharedBundleWhenTheBackupIsDeleted(string phase)
    {
        using var f = new TeamsFixture();
        UseBundleFetch(f);
        var r = await RigAsync(f);
        await StopAtAsync(r, phase);
        // The restart moved the team's copy to the base but stopped before the shared bundle was refreshed: the bundle still holds the old commit.
        AgentGit.Host(r.Picked, "update-ref", "refs/heads/" + r.AdaBranch, r.Old);
        await f.Repos.UpdateSharedAtAsync(f.Repos.SharedRepoPath("Alpha"), r.Picked, "trunk", Ct);
        Assert.Contains(r.Old, SharedBundleHeads(r));
        AgentGit.Host(r.Picked, "update-ref", "refs/heads/" + r.AdaBranch, r.Trunk);
        await RemoveAdaAsync(r, true);
        var (plan, id) = await PlanAsync(r);
        Assert.Contains("already at the base", plan.Text);
        await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct);
        Assert.Empty(f.Repos.GitBranchBackups());
        Assert.DoesNotContain(r.Old, SharedBundleHeads(r));
        Assert.Contains(r.Trunk, SharedBundleHeads(r));
    }

    [Fact]
    public async Task ARestartThatLeftGitHubAlone_StillMovesTheTeamsCopy_AndThePlanDoesNotSayGitHubIsAtTheBase()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        // Pushing was off: the restart went from moving straight to pushed and never changed GitHub's copy, which still holds the old commit.
        var folder = Path.Combine(f.Repos.BranchRestartsRoot, OnlyJournal(r).Id);
        var m = OnlyJournal(r).Copy();
        m.OriginChanged = false;
        f.Repos.SaveManifest(folder, m);
        r.Origin.Refs[r.AdaBranch] = r.Old;
        await RemoveAdaAsync(r, true);
        r.Origin.Calls.Clear();
        var (plan, id) = await PlanAsync(r);
        Assert.Contains("left GitHub's copy", plan.Text);
        Assert.Contains("only the team's copy on this computer moves", plan.Text);
        Assert.DoesNotContain("is already at the base", plan.Text);
        Assert.DoesNotContain("last copy of the old clone and the old commits", plan.Text);
        Assert.Contains("last copy of the old clone, and", plan.Text);
        await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct);
        Assert.Empty(f.Repos.GitBranchBackups());
        Assert.Equal(r.Trunk, TeamRef(r));
        Assert.Equal(r.Old, r.Origin.Refs[r.AdaBranch]);
        Assert.Empty(r.Origin.Calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APushStoppedBeforeItsAnswer_WithGitHubAtAThirdCommitOrWithoutTheBranch_LeavesBothCopiesAlone_AndNamesWhatIsThere(bool branchGone)
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushing);
        var third = new string('b', 40);
        if (branchGone) r.Origin.Refs.Remove(r.AdaBranch); else r.Origin.Refs[r.AdaBranch] = third;
        await RemoveAdaAsync(r, false);
        var (plan, id) = await PlanAsync(r);
        Assert.Contains("stay where they are", plan.Text);
        Assert.DoesNotContain("with the old commits", plan.Text);
        Assert.DoesNotContain("still at the old commit", plan.Text);
        Assert.Contains(branchGone ? "GitHub has no such branch" : third[..7], plan.Text);
        await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct);
        Assert.Empty(f.Repos.GitBranchBackups());
        Assert.Equal(r.Old, TeamRef(r));
        if (branchGone) Assert.False(r.Origin.Refs.ContainsKey(r.AdaBranch)); else Assert.Equal(third, r.Origin.Refs[r.AdaBranch]);
    }

    [Fact]
    public async Task ATeamsCopyThatCannotBeMoved_RefusesTheDelete_AndTheBackupStaysWhole()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        await RemoveAdaAsync(r, true);
        var (plan, id) = await PlanAsync(r);
        // A lock file on the branch makes git's compare-and-swap fail.
        var gitDir = AgentGit.Host(r.Picked, "rev-parse", "--absolute-git-dir");
        var lockFile = Path.Combine(gitDir, "refs", "heads", r.AdaBranch.Replace('/', Path.DirectorySeparatorChar) + ".lock");
        File.WriteAllText(lockFile, "");
        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct));
        Assert.Equal("delete_failed", refused.Code);
        Assert.Contains("kept whole", refused.Message);
        var folder = Path.Combine(f.Repos.BranchRestartsRoot, id);
        Assert.True(File.Exists(Path.Combine(folder, TeamRepos.RestartManifestFile)));
        Assert.True(Directory.Exists(Path.Combine(folder, TeamRepos.RestartCloneFolder)));
        Assert.Null(f.Repos.ReadJournal(folder)!.DeleteTriedAt);
        Assert.Equal(r.Old, TeamRef(r));

        File.Delete(lockFile);
        await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", id, plan.Token, Ct);
        AssertOldCommitsGone(r);
    }

    /// <summary>The step the rehire test above leaves out: after the backup is deleted the member really starts, with a clone made
    /// through git's local transport. It skips inside an agent's sandbox, so it runs on the host.</summary>
    [Fact]
    public async Task AMemberHiredAgainUnderTheSameName_StartsAfterTheBackupIsDeleted_AndGetsACloneAtTheBaseCommit()
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, SandboxGit.Reason);
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        Sql(f, "DELETE FROM member_clones WHERE member_id = $m;", ("$m", r.Ada.Id));
        Sql(f, "DELETE FROM members WHERE id = $m;", ("$m", r.Ada.Id));
        MemberRef again;
        using (var store = f.Db.OpenStore()) again = store.AddMember(r.Ada.TeamId, "Ada", MemberRole.Member, "claude");
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Repos.PrepareAsync(again, Ct));

        var listed = Assert.Single(f.Repos.GitBranchBackups());
        var plan = await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", listed.Id, null, Ct);
        await f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", listed.Id, plan.Token, Ct);

        var started = await f.Repos.PrepareAsync(again, Ct);
        Assert.True(Directory.Exists(Path.Combine(started.ClonePath, ".git")));
        Assert.Equal(r.Trunk, Rev(started.ClonePath, "HEAD"));
        Assert.Equal(r.AdaBranch, AgentGit.Host(started.ClonePath, "rev-parse", "--abbrev-ref", "HEAD"));
        Assert.False(File.Exists(Path.Combine(started.ClonePath, Wip)));
    }

    [Fact]
    public async Task AMemberWithoutACloneRecordOfTheAddedRepository_CanOnlyDeleteItsUnfinishedBackup_WhileOneWithTheRecordCannot()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        // The main repository's clone record is there: the restart is open, nothing deletes it.
        var open = Assert.Single(f.Repos.GitBranchBackups());
        Assert.False(open.CanDelete);
        Assert.Equal("unfinished", (await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", open.Id, null, Ct))).Code);

        // The same journal, made in an added repository: no extra clone record of that name, so it is the same as a removed member.
        var extra = Path.Combine(f.Db.Dir, "extra-repo");
        Directory.CreateDirectory(extra);
        AgentGit.Host(extra, "init", "-q", "-b", "trunk");
        Commit(extra, "x.txt", "x");
        await f.Repos.AddExtraAsync(r.Ada.TeamId, "Alpha", "cloud", extra, null, writable: true, Ct);
        var journal = f.Repos.RestartJournals().Single();
        var m = journal.Manifest!.Copy();
        m.Id = "extra-1";
        m.Repo = "cloud";
        var folder = Path.Combine(f.Repos.BranchRestartsRoot, m.Id);
        Directory.CreateDirectory(folder);
        f.Repos.SaveManifest(folder, m);
        var listed = f.Repos.GitBranchBackups().Single(b => b.Id == "extra-1");
        Assert.True(listed.CanDelete);
        Assert.False(listed.CanRestore);
        Assert.Contains("no clone of cloud", listed.WhyNot);
    }

    [Fact]
    public async Task CanDelete_IsTrueForAFinishedBackup_AndAnUnfinishedOneThatIsGone_AndFalseForAnOpenOne_OneInUseByARestore_AndAnUnreadableJournal()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var done = (await GoAsync(r)).Result!;
        var ready = Assert.Single(f.Repos.GitBranchBackups());
        Assert.Equal("ready", ready.State);
        Assert.True(ready.CanDelete);

        // A restore that is not finished and uses the backup: the folder is needed.
        var restore = f.Repos.ReadJournal(Path.Combine(f.Repos.BranchRestartsRoot, done.BackupId))!.Copy();
        restore.Id = "restore-1";
        restore.Kind = RestartKinds.Restore;
        restore.RestoresId = done.BackupId;
        restore.Phase = RestartPhases.Moved;
        var restoreFolder = Path.Combine(f.Repos.BranchRestartsRoot, restore.Id);
        Directory.CreateDirectory(restoreFolder);
        f.Repos.SaveManifest(restoreFolder, restore);
        var all = f.Repos.GitBranchBackups();
        Assert.False(all.Single(b => b.Id == done.BackupId).CanDelete);
        Assert.False(all.Single(b => b.Id == "restore-1").CanDelete);
        Assert.Equal("unfinished", (await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.GitBranchBackupDeleteAsync(r.Ada.TeamId, "Alpha", done.BackupId, null, Ct))).Code);

        // The member is removed: both can only be deleted (the restore's own team and member are gone).
        Sql(f, "DELETE FROM member_clones WHERE member_id = $m;", ("$m", r.Ada.Id));
        Sql(f, "DELETE FROM members WHERE id = $m;", ("$m", r.Ada.Id));
        all = f.Repos.GitBranchBackups();
        Assert.True(all.Single(b => b.Id == "restore-1").CanDelete);
        Assert.False(all.Single(b => b.Id == done.BackupId).CanDelete); // still used by the open restore

        // An unreadable journal can be neither put back nor deleted.
        var bad = Path.Combine(f.Repos.BranchRestartsRoot, "bad-1");
        Directory.CreateDirectory(bad);
        File.WriteAllText(Path.Combine(bad, TeamRepos.RestartManifestFile), "this is not json");
        var unreadable = f.Repos.GitBranchBackups().Single(b => b.Id == "bad-1");
        Assert.False(unreadable.CanDelete);
        Assert.False(unreadable.CanRestore);
    }

    [Fact]
    public async Task MakeMain_IsRefusedWithUnfinished_WhileARestartOfTheTeamIsOpen_AndNothingChanges()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var extra = Path.Combine(f.Db.Dir, "extra-repo");
        Directory.CreateDirectory(extra);
        AgentGit.Host(extra, "init", "-q", "-b", "trunk");
        Commit(extra, "x.txt", "x");
        await f.Repos.AddExtraAsync(r.Ada.TeamId, "Alpha", "cloud", extra, null, writable: true, Ct);
        await StopAtAsync(r, RestartPhases.Pushed);
        var mainBefore = f.Repos.RepoOf(r.Ada.TeamId)!.Path;

        var refused = await Assert.ThrowsAsync<TeamGitRefusal>(() => f.Repos.MakeMainAsync(r.Ada.TeamId, "Alpha", "cloud", _ => Task.FromResult<IReadOnlyList<string>>([]), Ct));
        Assert.Equal("unfinished", refused.Code);
        Assert.Contains("after it is finished", refused.Message);
        Assert.Equal(mainBefore, f.Repos.RepoOf(r.Ada.TeamId)!.Path);
        Assert.Equal(["cloud"], f.Repos.ExtrasOf(r.Ada.TeamId).Select(e => e.Name));
        Assert.Equal(RestartPhases.Pushed, OnlyJournal(r).Phase);
        Assert.Single(f.Repos.GitBranchBackups());
    }

    [Fact]
    public async Task AResetThatRemovesTheWorkingCopies_IsRefused_WhileTheMembersRestartIsNotFinished()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await StopAtAsync(r, RestartPhases.Pushed);
        await using var bus = await EngineAsync(f);
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => bus.ResetTeamAsync("Alpha", ["Ada"], new TeamResetOptions(false, false, true, false), Ct));
        Assert.Equal("unfinished", refused.Code);
        Assert.Contains("cannot start yet", refused.Message);
        Assert.Contains("Nothing was changed", refused.Message);
    }

    // ------------------------------------------------------------------ work parked for the old branch

    /// <summary>Work parked at the staging ref that conflicts with Ada's copy (both add ada.txt), kept as Ada's conflict.</summary>
    internal static async Task<string> ParkConflictAsync(Rig r)
    {
        var work = TeamSyncTests.BranchWithWork(r.Picked, "park/tmp", "ada.txt", "another version\n");
        AgentGit.Host(r.Picked, "update-ref", TeamRepos.FetchStagingPrefix + r.AdaBranch, work);
        AgentGit.Host(r.Picked, "update-ref", "-d", "refs/heads/park/tmp");
        var state = await r.F.Repos.SyncStateAsync(r.Ada.TeamId, Ct);
        Assert.Equal("Ada", Assert.Single(state.Members).Member);
        return work;
    }

    internal static string? Staging(Rig r) => Rev(r.Picked, TeamRepos.FetchStagingPrefix + r.AdaBranch);

    [Fact]
    public async Task ARestart_SetsTheParkedWorkToTheBase_AndTheConflictIsGone_WithTheOldCommitsInNoRef()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        await ParkConflictAsync(r);

        Assert.True((await GoAsync(r)).Result!.Finished);

        Assert.Equal(r.Trunk, Staging(r));
        var state = await f.Repos.SyncStateAsync(r.Ada.TeamId, Ct);
        Assert.Empty(state.Members);
        Assert.Null(state.Note);
        Assert.Equal("", AgentGit.Host(r.Picked, "for-each-ref", "--contains", r.Old, "refs/"));
    }

    [Fact]
    public async Task ARestartOfATeamWithNoCopyOfItsOwn_AlsoClearsTheConflict()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f, originCopy: false);
        await ParkConflictAsync(r);
        AgentGit.Host(r.Picked, "branch", "-q", "-D", r.AdaBranch);
        // The branch is gone: the conflict is read as gone on the next look, and the restart leaves the ref at the base.
        Assert.True((await GoAsync(r)).Result!.Finished);
        Assert.Equal(r.Trunk, Staging(r));
        Assert.Empty((await f.Repos.SyncStateAsync(r.Ada.TeamId, Ct)).Members);
    }

    [Fact]
    public async Task ARolledBackRestart_KeepsTheParkedWorkAndTheConflict()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var work = await ParkConflictAsync(r);
        r.Origin.RefuseWith = " ! [remote rejected] abc -> branch (protected branch hook declined)";

        await Assert.ThrowsAsync<TeamGitRefusal>(() => GoAsync(r));

        Assert.Equal(work, Staging(r));
        Assert.Single((await f.Repos.SyncStateAsync(r.Ada.TeamId, Ct)).Members);
    }

    [Fact]
    public async Task AStopBetweenPhases_ThenTheRecovery_ClearsTheConflict_AndDoingItAgainIsHarmless()
    {
        using var f = new TeamsFixture();
        var r = await RigAsync(f);
        var work = await ParkConflictAsync(r);
        await StopAtAsync(r, RestartPhases.Pushed);
        Assert.Equal(work, Staging(r)); // nothing has moved the team's copy yet

        await f.Repos.RecoverRestartsAsync(null, Ct);

        Assert.Equal(RestartPhases.Done, OnlyJournal(r).Phase);
        Assert.Equal(r.Trunk, Staging(r));
        Assert.Empty((await f.Repos.SyncStateAsync(r.Ada.TeamId, Ct)).Members);
        await f.Repos.RecoverRestartsAsync(null, Ct);
        Assert.Equal(r.Trunk, Staging(r));
    }
}