using System.Diagnostics;
using System.Text.Json.Nodes;
using Yawble.Core.Integrations;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// A temp git repository playing the person's checkout, a database with one team, and a service wired to them. Its
/// tasks run the test program's own stand-in (<see cref="StandInTask"/>) on a tracked file of steps, so a task is
/// pinned to that file as a real one is to its script, and no system shell starts.
/// </summary>
internal sealed class TaskFixture : IDisposable
{
    public TempDb Db { get; } = new();
    public string Repo { get; }
    public string Docs { get; }
    public HostGit Git { get; }
    public long TeamId { get; }
    public HostTaskService Svc { get; }
    public List<TaskWake> Wakes { get; } = [];
    public string BaseBranch { get; set; } = "main";

    public static bool IsWin => OperatingSystem.IsWindows();
    public bool Win => IsWin;
    public string ScriptPath => "scripts/run.task";

    /// <summary>Set with <c>withConnections</c>: Connections over an in-memory credential store, given to the service.</summary>
    public Connections.MemoryCredentialStore? Creds { get; }
    public Yawble.Core.Connections.ConnectionService? Conns { get; }

    public TaskFixture(bool withConnections = false)
    {
        if (withConnections)
        {
            Creds = new Connections.MemoryCredentialStore();
            Conns = new Yawble.Core.Connections.ConnectionService(Creds, Db.ConnectionString, log: _ => { });
        }
        Repo = Path.Combine(Db.Dir, "checkout");
        Docs = Path.Combine(Db.Dir, "docs");
        Git = new HostGit(Path.Combine(Db.Dir, "empty.gitconfig"));
        using (var s = Db.OpenStore()) TeamId = s.CreateTeam("Alpha");
        CopyTree(Template.Value, Repo);
        Svc = new HostTaskService(Db.ConnectionString, Git, (_, name) => name == "main" ? new TaskRepoInfo(Repo, BaseBranch) : null, _ => Docs,
            w => { lock (Wakes) Wakes.Add(w); return System.Threading.Tasks.Task.CompletedTask; }, connections: Conns, teamKeyOf: _ => Key)
        {
            // Asking again means a run again in the approval and queue tests; the reuse tests turn it on.
            ReuseEarlierPasses = false,
        };
    }

    /// <summary>
    /// The checkout every fixture starts from: made once per test process with the real git (init, two settings, one commit) and
    /// copied for each fixture, so no git process runs to set a fixture up. Nothing changes it after it is made.
    /// </summary>
    private static readonly Lazy<string> Template = new(() =>
    {
        var dir = Path.Combine(TestTemp.Root, "yawble-test-taskrepo-" + Environment.ProcessId);
        TestFiles.DeleteTree(dir);
        Directory.CreateDirectory(dir);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { TestFiles.DeleteTree(dir); } catch (Exception) { } };
        // The repository is a subfolder: HostGit writes its config file into the folder it is given, which must not be inside the repository.
        var repo = Path.Combine(dir, "repo");
        Directory.CreateDirectory(repo);
        var git = new HostGit(Path.Combine(dir, "empty.gitconfig"));
        void G(params string[] args) => git.RunAsync(repo, args).GetAwaiter().GetResult();
        G("init");
        G("config", "core.autocrlf", "false");
        G("config", "core.longpaths", "true");
        Directory.CreateDirectory(Path.Combine(repo, "scripts"));
        File.WriteAllText(Path.Combine(repo, "scripts", "run.task"), "print hello");
        File.WriteAllText(Path.Combine(repo, "other.txt"), "unpinned");
        G("add", "-A");
        G("-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "first");
        return repo;
    });

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)));
        foreach (var dir in Directory.GetDirectories(from)) CopyTree(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    /// <summary>The team's key, which names a run's log file; null (the team has none) until a test sets it.</summary>
    public string? Key { get; set; }

    public string G(params string[] args) => Git.RunAsync(Repo, args).GetAwaiter().GetResult();

    public void Write(string rel, string content)
    {
        var full = Path.Combine(Repo, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content.Replace("\r\n", "\n"));
    }

    public string Commit(string message)
    {
        G("add", "-A");
        G("-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", message);
        return G("rev-parse", "HEAD");
    }

    public HostTaskDef Def(string name = "build", Action<List<string>>? args = null, int timeout = 60, IEnumerable<string>? env = null, IEnumerable<string>? watch = null,
        string pinMode = PinModes.Files, string? script = null)
    {
        var list = new List<string> { StandInTask.ScriptArgument, script ?? ScriptPath };
        args?.Invoke(list);
        return HostTaskDef.Make(name, StandInTask.ProgramName, list, timeoutSeconds: timeout, envNames: env, watch: watch, pinMode: pinMode);
    }

    public Task<HostTask> SaveAsync(HostTaskDef d) => Svc.SaveAsync(TeamId, d);

    public Task<TaskRequestResult> Request(string name = "build", string reason = "need it", long deliverable = 1) =>
        Svc.RequestAsync(TeamId, name, reason, "Alpha/Ada", deliverable, 7);

    public async Task<TaskRunRow> Finish(TaskRequestResult r)
    {
        Assert.NotNull(r.RunId);
        await Svc.WaitForRunAsync(r.RunId!.Value);
        return Svc.Store.Run(r.RunId.Value)!;
    }

    public void Dispose() => Db.Dispose();
}

[Trait("Speed", "Slow")]
public class HostTaskTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ------------------------------------------------------------------ 1. hashes

    [Fact]
    public async Task TheDefinitionHashChangesForEachFieldAndNotForARename()
    {
        using var f = new TaskFixture();
        var baseDef = f.Def(watch: ["other.txt"]);
        var p = await f.Svc.PreviewAsync(f.TeamId, baseDef, Ct);
        Assert.NotNull(p.ProgramResolved);
        string H(HostTaskDef d, string? program = null) => TaskPinning.Definition(f.TeamId, d, program ?? p.ProgramResolved!).Hash;
        var h = H(baseDef);

        Assert.Equal(h, H(baseDef with { Name = "renamed" }));
        Assert.Equal(h, H(baseDef with { EnvNames = [], Watch = ["other.txt"] }));
        Assert.NotEqual(h, H(baseDef with { Args = [.. baseDef.Args, "x"] }));
        Assert.NotEqual(h, H(baseDef with { Workdir = "scripts" }));
        Assert.NotEqual(h, H(baseDef with { TimeoutSeconds = 61 }));
        Assert.NotEqual(h, H(baseDef with { EnvNames = ["FOO"] }));
        Assert.NotEqual(h, H(baseDef with { Watch = ["other.txt", "x"] }));
        Assert.NotEqual(h, H(baseDef with { PinMode = PinModes.Commit }));
        Assert.NotEqual(h, H(baseDef, @"C:\elsewhere\program.exe"));
        Assert.NotEqual(h, H(baseDef with { Repo = "other" }));
        Assert.Equal(H(baseDef with { EnvNames = ["B", "A"] }), H(baseDef with { EnvNames = ["A", "B"] })); // sorted
    }

    [Fact]
    public async Task TheFilesHashFollowsPinnedFilesOnly_AndCommitModeFollowsTheCommit()
    {
        using var f = new TaskFixture();
        var def = f.Def();
        var before = await f.Svc.PreviewAsync(f.TeamId, def, Ct);
        Assert.Contains(f.ScriptPath, before.Pins!.Files.Select(x => x.Path));
        var h0 = TaskPinning.FilesHash(before.Pins.Files);

        f.Write("other.txt", "changed"); // not pinned
        f.Commit("unpinned");
        Assert.Equal(h0, TaskPinning.FilesHash((await f.Svc.PreviewAsync(f.TeamId, def, Ct)).Pins!.Files));

        f.Write(f.ScriptPath, "# changed");
        f.Commit("script");
        Assert.NotEqual(h0, TaskPinning.FilesHash((await f.Svc.PreviewAsync(f.TeamId, def, Ct)).Pins!.Files));

        // commit mode: an approval is for one commit, whatever changed.
        var commitDef = f.Def("c", pinMode: PinModes.Commit);
        await f.SaveAsync(commitDef);
        var ask = await f.Request("c");
        Assert.Equal(RequestKind.Asked, ask.Kind);
        var started = await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct);
        await f.Finish(started);
        Assert.Equal(RequestKind.Started, (await RequestAndFinish(f, "c")).Kind);
        f.Write("other.txt", "yet another");
        f.Commit("any commit");
        Assert.Equal(RequestKind.Asked, (await f.Request("c")).Kind);
    }

    private static async Task<TaskRequestResult> RequestAndFinish(TaskFixture f, string name)
    {
        var r = await f.Request(name);
        if (r.RunId is { } id) await f.Svc.WaitForRunAsync(id);
        return r;
    }

    // ------------------------------------------------------------------ 3-6. approvals

    [Fact]
    public async Task AnAlwaysApprovalStopsApplyingWhenTheScriptChanges_AndTheAskShowsTheFileWithOldAndNewHashes()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());

        var first = await f.Request();
        Assert.Equal(RequestKind.Asked, first.Kind);
        var approved = await f.Svc.ApproveAsync(first.AskId!.Value, always: true, Ct);
        var run = await f.Finish(approved);
        Assert.Equal(0, run.ExitCode);
        Assert.Contains(f.Wakes, w => w.Text.Contains("exit 0") && w.Text.Contains("hello"));

        var second = await f.Request(); // runs without asking
        Assert.Equal(RequestKind.Started, second.Kind);
        await f.Finish(second);

        f.Write(f.ScriptPath, "print evil");
        f.Commit("script changed on base");
        var third = await f.Request();
        Assert.Equal(RequestKind.Asked, third.Kind);
        var detail = JsonNode.Parse(f.Svc.Store.Ask(third.AskId!.Value)!.DetailJson!)!;
        var file = detail["changed"]!["files"]!.AsArray().Single()!;
        Assert.Equal(f.ScriptPath, file["path"]!.GetValue<string>());
        Assert.Equal("changed", file["change"]!.GetValue<string>());
        Assert.NotEqual(file["oldBlob"]!.GetValue<string>(), file["newBlob"]!.GetValue<string>());
        Assert.Contains("+", file["diff"]!.GetValue<string>());
        Assert.Contains("evil", file["diff"]!.GetValue<string>());
    }

    [Fact]
    public async Task ApprovingAfterTheBaseMovedClosesTheAskAsStale_RunsNothing_AndAsksAgain()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());
        var ask = await f.Request();
        f.Write(f.ScriptPath, "print new");
        f.Commit("merge landed while the dialog was open");

        var r = await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct);
        Assert.Equal(RequestKind.Asked, r.Kind);
        Assert.StartsWith("stale", r.Text);
        Assert.Empty(f.Svc.Store.Runs(1));
        Assert.Null(f.Svc.Store.Approval(1)); // not even "Always" was stored
        var old = f.Svc.Store.Ask(ask.AskId.Value)!;
        Assert.Equal("declined", old.State);
        Assert.StartsWith("stale:", old.Note);
        Assert.Equal(r.AskId, f.Svc.Store.PendingAsk(1)!.Id);
        Assert.Contains(f.Wakes, w => w.Text.Contains("went stale"));
    }

    [Fact]
    public async Task RevertingToAnOlderApprovedScriptAsksAgain()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());
        await f.Finish(await f.Svc.ApproveAsync((await f.Request()).AskId!.Value, true, Ct)); // A approved

        f.Write(f.ScriptPath, "# B");
        f.Commit("B");
        var b = await f.Request();
        await f.Finish(await f.Svc.ApproveAsync(b.AskId!.Value, true, Ct)); // B approved, replaces A
        Assert.Equal(RequestKind.Started, (await RequestAndFinish(f, "build")).Kind);

        f.Write(f.ScriptPath, "print hello"); // back to A
        f.Commit("A again");
        Assert.Equal(RequestKind.Asked, (await f.Request()).Kind);
    }

    [Fact]
    public async Task RunOnceLeavesNoStandingApproval()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());
        await f.Finish(await f.Svc.ApproveAsync((await f.Request()).AskId!.Value, always: false, Ct));
        Assert.Null(f.Svc.Store.Approval(1));
        Assert.Equal(RequestKind.Asked, (await f.Request()).Kind);
    }
    [Fact]
    public async Task AlwaysStoresTheApprovalAtTheShownHashes_AndAnEditOfTheTaskDeletesIt()
    {
        using var f = new TaskFixture();
        var task = await f.SaveAsync(f.Def());
        var ask = await f.Request();
        await f.Finish(await f.Svc.ApproveAsync(ask.AskId!.Value, always: true, Ct));
        var a1 = f.Svc.Store.Approval(task.Id)!;
        Assert.Equal(f.Svc.Store.Ask(ask.AskId.Value)!.DefinitionHash, a1.DefinitionHash);
        Assert.Equal(f.Svc.Store.Ask(ask.AskId.Value)!.FilesHash, a1.FilesHash);
        Assert.Equal("always", await f.Svc.ApprovalStateAsync(f.Svc.Store.TaskById(task.Id)!, Ct));

        // Always replaces an older approval: change the script, ask, approve Always again.
        f.Write(f.ScriptPath, "# v2");
        f.Commit("v2");
        Assert.Equal("always-but-changed", await f.Svc.ApprovalStateAsync(f.Svc.Store.TaskById(task.Id)!, Ct));
        var ask2 = await f.Request();
        await f.Finish(await f.Svc.ApproveAsync(ask2.AskId!.Value, true, Ct));
        var a2 = f.Svc.Store.Approval(task.Id)!;
        Assert.NotEqual(a1.FilesHash, a2.FilesHash);

        await f.SaveAsync(f.Def() with { TimeoutSeconds = 99 }); // an edit
        Assert.Null(f.Svc.Store.Approval(task.Id));
    }

    // ------------------------------------------------------------------ 7. preconditions

    [Fact]
    public async Task AFileThatDiffersOnlyInItsLineEndings_IsNotAChange_AndARealEditBesideItStillIs()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());
        f.Write("notes.txt", "one\ntwo\n");
        f.Write("more.txt", "three\nfour\n");
        f.Commit("two text files");
        var notes = Path.Combine(f.Repo, "notes.txt");
        var more = Path.Combine(f.Repo, "more.txt");

        async Task<TaskRequestResult> Refused()
        {
            var r = await f.Request();
            Assert.Equal(RequestKind.Refused, r.Kind);
            Assert.Equal(4, r.Precondition);
            return r;
        }

        // A real edit is a change, whatever its line endings; so is a file git does not know, and a staged one.
        File.WriteAllText(notes, "one\r\ntwo\r\n");
        File.WriteAllText(more, "three\r\nfour\r\nfive\r\n");
        Assert.Contains("more.txt", (await Refused()).Text);
        File.WriteAllText(more, "three\r\nfour\r\n");

        f.Write("new.txt", "x");
        await Refused();
        File.Delete(Path.Combine(f.Repo, "new.txt"));

        f.G("add", "notes.txt");
        await Refused();
        f.G("reset", "-q");

        // The person's git wrote both files with their system's line endings: every line reads as changed to a git
        // without their config, and nothing in them is.
        Assert.Equal(RequestKind.Asked, (await f.Request()).Kind);
    }

    [Fact]
    public async Task PreconditionsRefuse_WithoutCreatingAnAsk()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());
        async Task<TaskRequestResult> Refused(int precondition)
        {
            var r = await f.Request();
            Assert.Equal(RequestKind.Refused, r.Kind);
            Assert.Equal(precondition, r.Precondition);
            Assert.Empty(f.Svc.Store.PendingAsks());
            return r;
        }

        // dirty tracked file
        f.Write("other.txt", "dirty");
        var dirty = await Refused(4);
        Assert.Contains("other.txt", dirty.Text);
        f.G("checkout", "--", "other.txt");

        // untracked file: exactly the deploy script that must not run
        f.Write("scripts/deploy.task", "x");
        Assert.Contains("deploy.task", (await Refused(4)).Text);
        File.Delete(Path.Combine(f.Repo, "scripts", "deploy.task"));

        // staged file
        f.Write("other.txt", "staged");
        f.G("add", "other.txt");
        await Refused(4);
        f.G("reset", "-q", "--hard");

        // wrong branch, then detached HEAD
        f.G("checkout", "-q", "-b", "feature");
        Assert.Contains("feature", (await Refused(3)).Text);
        f.G("checkout", "-q", "--detach");
        Assert.Contains("detached", (await Refused(3)).Text);
        f.G("checkout", "-q", "main");

        // the repository is not there
        f.BaseBranch = "nope";
        await Refused(3);
        f.BaseBranch = "main";
        Assert.Equal(RequestKind.Asked, (await f.Request()).Kind); // all clear again: now it asks
    }

    [Fact]
    public async Task AWorkdirOutsideTheRepoIsNotSaved_AJunctionOutIsRefused_AMissingProgramIsRefused()
    {
        using var f = new TaskFixture();
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(f.Def() with { Workdir = ".." }));
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(f.Def() with { Workdir = "a/../../b" }));
        await Assert.ThrowsAsync<ArgumentException>(() => f.SaveAsync(f.Def() with { Program = "no-such-program-xyz" }));

        f.Write("scripts/tool.exe", "not really");
        f.Commit("tool");
        await f.SaveAsync(HostTaskDef.Make("tool", "scripts/tool.exe", timeoutSeconds: 30));
        f.G("rm", "-q", "scripts/tool.exe");
        f.Commit("remove tool");
        var gone = await f.Request("tool");
        Assert.Equal(6, gone.Precondition);
        Assert.Empty(f.Svc.Store.PendingAsks());

        if (!OperatingSystem.IsWindows()) return;
        var outside = Directory.CreateDirectory(Path.Combine(f.Db.Dir, "outside")).FullName;
        var link = Path.Combine(f.Repo, "scripts", "evil");
        if (!TestFiles.TryCreateJunction(link, outside)) return; // this file system has no junctions: the rest of the test needs one
        File.AppendAllText(Path.Combine(f.Repo, ".git", "info", "exclude"), "scripts/evil\n");
        // saving through a junction is refused at once
        await Assert.ThrowsAsync<ArgumentException>(() => f.SaveAsync(f.Def("viaLink") with { Workdir = "scripts/evil" }));
    }

    // ------------------------------------------------------------------ 8. dedup, cooldown, rate limit

    [Fact]
    public async Task ASecondRequestReturnsTheSameAsk_ADeclineStartsACooldown_AndTheTeamIsRateLimited()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());
        var first = await f.Request();
        var again = await f.Request();
        Assert.Equal(RequestKind.AlreadyWaiting, again.Kind);
        Assert.Equal(first.AskId, again.AskId);
        Assert.Single(f.Svc.Store.PendingAsks());

        await f.Svc.DeclineAsync(first.AskId!.Value, "not now", Ct);
        Assert.Contains(f.Wakes, w => w.Text.Contains("declined") && w.Text.Contains("not now"));
        var cooled = await f.Request();
        Assert.Equal(RequestKind.Refused, cooled.Kind);
        Assert.Contains("not now", cooled.Text);

        // the declined ask no longer waits, so it does not count: other tasks still ask, up to the limit of waiting asks
        for (var i = 0; i < HostTaskService.MaxAsksPerTeamPerHour; i++) await f.SaveAsync(f.Def($"t{i}"));
        for (var i = 0; i < HostTaskService.MaxAsksPerTeamPerHour; i++) Assert.Equal(RequestKind.Asked, (await f.Request($"t{i}")).Kind);
        await f.SaveAsync(f.Def("tx"));
        var limited = await f.Request("tx");
        Assert.Equal(RequestKind.Refused, limited.Kind);
        Assert.Contains("requests waiting", limited.Text);
    }

    [Fact]
    public void TheDefaults_AreTenWaitingAsksAnHour_AndSixteenRunsAtOnce()
    {
        Assert.Equal(10, HostTaskService.MaxAsksPerTeamPerHour);
        Assert.Equal(16, HostTaskRules.MaxRunsAtOnce);
    }

    [Fact]
    public async Task TheAskLimit_CountsWaitingAsksOnly_AnAnsweredAskFreesItsSlot_AndACompanionAskIsFree()
    {
        using var f = new TaskFixture();
        var max = HostTaskService.MaxAsksPerTeamPerHour;
        var asks = new List<long>();
        for (var i = 0; i < max; i++)
        {
            await f.SaveAsync(f.Def($"t{i}"));
            var r = await f.Request($"t{i}");
            Assert.Equal(RequestKind.Asked, r.Kind);
            asks.Add(r.AskId!.Value);
        }
        await f.SaveAsync(f.Def("more"));
        var limited = await f.Request("more");
        Assert.Equal(RequestKind.Refused, limited.Kind);
        // the refusal says the limit, when the next ask is possible, and that the person can add the program themselves
        Assert.Contains($"limit is {max}", limited.Text);
        Assert.Matches(@"in \d+ minutes? at the latest", limited.Text);
        Assert.Contains("when the person answers one of them", limited.Text);
        Assert.Contains("Settings > Integrations > Programs agents may run > Add a program yourself", limited.Text);

        // a companion asks at the person's word: never counted, never refused
        var companion = await f.Svc.RequestAsync(f.TeamId, "more", "the person said so", "_companion/x", 1, 7, Ct, askerKind: "companion");
        Assert.Equal(RequestKind.Asked, companion.Kind);
        Assert.Equal(max, f.Svc.Store.AsksSince(f.TeamId, DateTimeOffset.UtcNow.AddHours(-1))); // the companion's ask is not among them
        await f.Svc.DeclineAsync(companion.AskId!.Value, "no", Ct);

        // allowed once: the ask is answered and its slot is free
        await f.Finish(await f.Svc.ApproveAsync(asks[0], always: false, Ct));
        Assert.Equal(max - 1, f.Svc.Store.AsksSince(f.TeamId, DateTimeOffset.UtcNow.AddHours(-1)));
        await f.SaveAsync(f.Def("after"));
        Assert.Equal(RequestKind.Asked, (await f.Request("after")).Kind);
        // and a decline frees one as well
        await f.Svc.DeclineAsync(asks[1], "no", Ct);
        await f.SaveAsync(f.Def("again"));
        Assert.Equal(RequestKind.Asked, (await f.Request("again")).Kind);
    }

    [Fact]
    public async Task ARequestThatStartsOrStopsWaiting_SaysSo_HoweverItEnds()
    {
        using var f = new TaskFixture();
        var changed = 0;
        f.Svc.Store.AsksChanged = () => changed++;
        await f.SaveAsync(f.Def());

        var first = await f.Request();
        Assert.Equal(1, changed); // it waits for the person
        await f.Request();
        Assert.Equal(1, changed); // the same request again: nothing new waits

        await f.Svc.DeclineAsync(first.AskId!.Value, "not now", Ct);
        Assert.Equal(2, changed); // declined: it no longer waits

        await f.SaveAsync(f.Def("other"));
        var second = await f.Request("other");
        Assert.Equal(3, changed);
        Assert.True(f.Svc.WithdrawAsk(second.AskId!.Value, "the script run that asked ended"));
        Assert.Equal(4, changed); // withdrawn with nobody's click
        Assert.False(f.Svc.WithdrawAsk(second.AskId!.Value, "the script run that asked ended"));
        Assert.Equal(4, changed); // it no longer waited: nothing changed
    }

    // ------------------------------------------------------------------ validation

    [Fact]
    public void ValidationRefusesShellWrappers_AppEnvNames_AndBadLimits()
    {
        var ok = HostTaskDef.Make("x", "dotnet", ["test"]);
        HostTaskRules.Validate(ok);
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(HostTaskDef.Make("x", "cmd", ["/c", "dir"])));
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(HostTaskDef.Make("x", "pwsh", ["-Command", "ls"])));
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(HostTaskDef.Make("x", "powershell", ["-EncodedCommand", "AAA"])));
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(HostTaskDef.Make("x", "bash", ["-c", "ls"])));
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(ok with { EnvNames = ["YAWBLE_RUN_TOKEN"] }));
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(ok with { EnvNames = ["ANTHROPIC_API_KEY"] }));
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(ok with { EnvNames = ["A=b"] }));
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(ok with { TimeoutSeconds = 5 }));
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(ok with { TimeoutSeconds = 7201 }));
        Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(ok with { Name = "Bad Name" }));
        HostTaskRules.Validate(HostTaskDef.Make("x", "pwsh", ["-NoProfile", "-File", "scripts/x.ps1"]));
    }

    [Fact]
    public async Task AProgramWithNothingToPinButItsCommandLineIsSavedAsSuch()
    {
        using var f = new TaskFixture();
        // a program on PATH with no script and no watch pins nothing: the entry itself says only its command line is pinned
        var bare = HostTaskDef.Make("bare", StandInTask.ProgramName, ["--version"]);
        Assert.True((await f.SaveAsync(bare)).Def.CommandLineOnly);
        Assert.False((await f.SaveAsync(f.Def())).Def.CommandLineOnly);
        // a watch glob that matches nothing is a warning
        var p = await f.Svc.PreviewAsync(f.TeamId, f.Def(watch: ["nothing/**"]), Ct);
        Assert.Contains(p.Pins!.Warnings, w => w.Contains("nothing/**"));
    }

    // ------------------------------------------------------------------ 9. runner

    /// <summary>
    /// A shell script, for the two tests of process groups: they need a shell's own "$$", "&amp;" and "trap", and
    /// run on Linux and macOS only.
    /// </summary>
    private static (string Program, string[] Args) PosixScript(string dir, string body)
    {
        var sh = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(sh, body);
        return (CliRunner.Find("sh")!, [sh]);
    }

    private static TaskProcessOptions Options(string dir, (string Program, string[] Args) s, TimeSpan timeout, Dictionary<string, string>? env = null,
        IReadOnlyList<string>? secrets = null, long cap = 50L * 1024 * 1024) => new()
    {
        Program = s.Program, Args = s.Args, WorkingDirectory = dir, Timeout = timeout, LogPath = Path.Combine(dir, "logs", Guid.NewGuid().ToString("N") + ".log"),
        Environment = env ?? TaskProcess.BuildEnvironment([], Environment.GetEnvironmentVariable).Env, SecretValues = secrets ?? [], LogCapBytes = cap,
    };

    [Fact]
    public async Task TheTimeLimitKillsTheWholeTree_IncludingADetachedGrandchild()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-task-").FullName;
        try
        {
            var pidFile = Path.Combine(dir, "child.pid");
            // The task is this test program as a stand-in: it starts a second copy that only waits, writes that
            // copy's process id, and waits too. Left alone, both end by themselves after 30 seconds.
            var s = StandInTask.Tree(pidFile, seconds: 30);
            var watch = Stopwatch.StartNew();
            var r = await TaskProcess.RunAsync(Options(dir, s, TimeSpan.FromSeconds(5)), Ct);
            Assert.True(r.TimedOut);
            Assert.Equal("timeout", r.KilledBy);
            Assert.Null(r.ExitCode);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(25), "the run ended with its program, not at the time limit");
            Assert.True(File.Exists(pidFile), "the stand-in did not start its second copy before the time limit");
            var pid = int.Parse(File.ReadAllText(pidFile).Trim());
            await Wait.UntilAsync(() => !IsAlive(pid), "the grandchild to be gone after the time limit");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task OnPosix_TheTaskLeadsItsOwnProcessGroup_AndABackgroundChildGoesWhenItEnds()
    {
        if (TaskFixture.IsWin) Assert.Skip("process groups are Linux's and macOS's (Windows uses a Job Object)");
        var dir = Directory.CreateTempSubdirectory("yawble-task-").FullName;
        try
        {
            var pidFile = Path.Combine(dir, "child.pid");
            // No setsid binary is involved: the group comes from posix_spawn. ps is on every Linux and macOS.
            var s = PosixScript(dir, $"echo \"pid=$$ pgid=$(ps -o pgid= -p $$ | tr -d ' ')\"\nsleep 30 &\necho $! > '{pidFile}'\nexit 3");
            var r = await TaskProcess.RunAsync(Options(dir, s, TimeSpan.FromSeconds(60)), Ct);
            Assert.Equal(3, r.ExitCode);
            Assert.Null(r.KilledBy);
            var m = System.Text.RegularExpressions.Regex.Match(r.Tail, @"pid=(\d+) pgid=(\d+)");
            Assert.True(m.Success, r.Tail);
            Assert.Equal(m.Groups[1].Value, m.Groups[2].Value);
            var pid = int.Parse(File.ReadAllText(pidFile).Trim());
            await Wait.UntilAsync(() => !IsAlive(pid), "the background child to be gone after the task");
            Assert.DoesNotContain("No such process", r.Tail);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task OnPosix_ACancelKillsTheGroup_WithNoKillNoiseInTheLog()
    {
        if (TaskFixture.IsWin) Assert.Skip("process groups are Linux's and macOS's (Windows uses a Job Object)");
        var dir = Directory.CreateTempSubdirectory("yawble-task-").FullName;
        try
        {
            var pidFile = Path.Combine(dir, "child.pid");
            var s = PosixScript(dir, $"trap 'exit 0' TERM\nsleep 30 &\necho $! > '{pidFile}'\necho started\nwait");
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            var o = Options(dir, s, TimeSpan.FromSeconds(60));
            var run = TaskProcess.RunAsync(o, cancel.Token);
            for (var i = 0; i < 100 && !File.Exists(pidFile); i++) await Task.Delay(100, Ct);
            cancel.Cancel();
            var r = await run;
            Assert.Equal("person", r.KilledBy);
            var pid = int.Parse(File.ReadAllText(pidFile).Trim());
            await Wait.UntilAsync(() => !IsAlive(pid), "the background child to be gone after the cancel");
            var log = File.ReadAllText(o.LogPath);
            Assert.DoesNotContain("kill:", log);
            Assert.DoesNotContain("No such process", log);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    private static bool IsAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }

    [Fact]
    public async Task OutputPastTheCapStillGoesToTheTailButNotTheLog_AndDoesNotKillTheProcess()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-task-").FullName;
        try
        {
            var s = StandInTask.Script(dir, "lines 3000");
            var o = Options(dir, s, TimeSpan.FromSeconds(60), cap: 2000);
            var r = await TaskProcess.RunAsync(o, Ct);
            Assert.Equal(0, r.ExitCode);
            Assert.True(r.Truncated);
            Assert.True(r.OutputBytes > 20000);
            var log = File.ReadAllText(o.LogPath);
            Assert.True(log.Length < 2600);
            Assert.Contains("log cut at", log);
            Assert.EndsWith("line 3000", r.Tail);
            Assert.True(r.Tail.Split('\n').Length <= 200);
            Assert.Equal(r.LogSha256, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(o.LogPath))).ToLowerInvariant());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public void OnWindows_AProgramsPathStartsWithAnAzThatWritesUtf8_AndNothingChangesWithoutAnAzureCli()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("yawble-task-").FullName;
        try
        {
            // A stand-in for the Azure CLI's folders: empty files, never started.
            var wbin = Directory.CreateDirectory(Path.Combine(dir, "CLI2", "wbin")).FullName;
            var python = Path.Combine(dir, "CLI2", "python.exe");
            File.WriteAllText(Path.Combine(wbin, "az.cmd"), "");
            File.WriteAllText(python, "");
            var other = Directory.CreateDirectory(Path.Combine(dir, "other")).FullName;
            var shims = Path.Combine(dir, "shims");

            var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = $"{other};{wbin}" };
            TaskProcess.PutUtf8AzureCliFirst(env, shims);

            Assert.Equal($"{shims};{other};{wbin}", env["PATH"]);
            Assert.Equal($"@SET AZ_INSTALLER=MSI\r\n@\"{python}\" -X utf8 -IBm azure.cli %*\r\n", File.ReadAllText(Path.Combine(shims, "az.cmd")));

            var without = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["PATH"] = other };
            TaskProcess.PutUtf8AzureCliFirst(without, Path.Combine(dir, "unused"));
            Assert.Equal(other, without["PATH"]);
            Assert.False(Directory.Exists(Path.Combine(dir, "unused")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData("\u001b[Kdeploy stopped", "deploy stopped")]
    [InlineData("\u001b[1;31mERROR\u001b[0m: no", "ERROR: no")]
    [InlineData("\u001b]0;title\u0007ready", "ready")]
    [InlineData("plain [K] text", "plain [K] text")]
    public void ALoggedLineHasNoTerminalControlSequences(string line, string logged) => Assert.Equal(logged, TaskProcess.Plain(line));

    [Fact]
    public async Task TheChildGetsOnlyTheBasicsAndTheNamedVariables_AndNamedValuesAreRedactedExactly()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-task-").FullName;
        Environment.SetEnvironmentVariable("YAWBLE_RUN_TOKEN", "run-token-should-not-pass-12345");
        Environment.SetEnvironmentVariable("HOSTTASK_UNNAMED", "unnamed-value-should-not-pass");
        Environment.SetEnvironmentVariable("HOSTTASK_NAMED", "named-value-passes-1234567");
        try
        {
            var s = StandInTask.Script(dir,
                "print token=[${YAWBLE_RUN_TOKEN}] unnamed=[${HOSTTASK_UNNAMED}] named=[${HOSTTASK_NAMED}] ci=[${CI}] absent=[${HOSTTASK_ABSENT}]");
            var (env, missing, secrets) = TaskProcess.BuildEnvironment(["HOSTTASK_NAMED", "HOSTTASK_ABSENT"], Environment.GetEnvironmentVariable);
            Assert.Equal(["HOSTTASK_ABSENT"], missing);
            var o = Options(dir, s, TimeSpan.FromSeconds(60), env, secrets);
            var r = await TaskProcess.RunAsync(o, Ct);
            Assert.Equal(0, r.ExitCode);
            Assert.Contains("token=[]", r.Tail);
            Assert.Contains("unnamed=[]", r.Tail);
            Assert.Contains("ci=[1]", r.Tail);
            Assert.Contains("absent=[]", r.Tail);
            Assert.Contains("named=[[redacted]]", r.Tail); // present in the child, never in the log or the message
            Assert.DoesNotContain("named-value-passes", File.ReadAllText(o.LogPath));
            Assert.DoesNotContain("run-token-should-not-pass", r.Tail);
        }
        finally
        {
            Environment.SetEnvironmentVariable("YAWBLE_RUN_TOKEN", null);
            Environment.SetEnvironmentVariable("HOSTTASK_UNNAMED", null);
            Environment.SetEnvironmentVariable("HOSTTASK_NAMED", null);
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task AHostProgramGetsYawbleHostTaskAndYawbleTeam()
    {
        using var f = new TaskFixture();
        f.Write(f.ScriptPath, "print task=[${YAWBLE_HOST_TASK}] team=[${YAWBLE_TEAM}]");
        f.Commit("names script");
        await f.SaveAsync(f.Def("cloud-test-ref"));

        var run = await f.Svc.RunNowAsync(f.TeamId, "cloud-test-ref", Ct);
        Assert.Equal(RequestKind.Started, run.Kind);
        await f.Svc.WaitForRunAsync(run.RunId!.Value);
        var log = File.ReadAllText(f.Svc.Store.Run(run.RunId.Value)!.LogPath!);
        Assert.Contains("task=[cloud-test-ref] team=[Alpha]", log); // the fixture's team is named Alpha
    }

    [Fact]
    public async Task OneRunAtATimePerTaskAndPerCheckout_ACancelStopsItAndTheAgentIsTold_AndARestartMarksItInterrupted()
    {
        using var f = new TaskFixture();
        var flag = Path.Combine(f.Db.Dir, "stop.flag");
        f.Write(f.ScriptPath, $"wait-for {flag} 60");
        f.Commit("long script");
        await f.SaveAsync(f.Def("long"));
        await f.SaveAsync(f.Def("second"));

        var run = await f.Svc.RunNowAsync(f.TeamId, "long", Ct);
        Assert.Equal(RequestKind.Started, run.Kind);
        // A busy task or checkout queues the run (HostTaskQueueTests); these leave the queue at once.
        var sameTask = await f.Svc.RunNowAsync(f.TeamId, "long", Ct);
        Assert.Equal(RequestKind.Queued, sameTask.Kind);
        Assert.Null(sameTask.Precondition);
        var sameRepo = await f.Svc.RunNowAsync(f.TeamId, "second", Ct);
        Assert.Equal(RequestKind.Queued, sameRepo.Kind);
        Assert.True(f.Svc.Cancel(sameTask.RunId!.Value));
        Assert.True(f.Svc.Cancel(sameRepo.RunId!.Value));
        var agent = await f.Request("second"); // an agent's request while busy is asked as usual
        Assert.Equal(RequestKind.Asked, agent.Kind);

        Assert.True(f.Svc.Cancel(run.RunId!.Value));
        await f.Svc.WaitForRunAsync(run.RunId.Value);
        var done = f.Svc.Store.Run(run.RunId.Value)!;
        Assert.Equal("stopped", done.State); // the person stopped it: recorded as stopped, not done
        Assert.Equal("person", done.KilledBy);
        Assert.NotNull(done.LogPath);
        Assert.True(File.Exists(done.LogPath));
        Assert.Equal(f.Repo, f.Repo); // the checkout is untouched by the run
        Assert.False(done.DirtyAfter);

        // free again
        var free = await f.Svc.RunNowAsync(f.TeamId, "second", Ct);
        Assert.Equal(RequestKind.Started, free.Kind);
        File.WriteAllText(flag, "x");
        await f.Svc.WaitForRunAsync(free.RunId!.Value);

        // a run left 'running' when the app died
        var task = f.Svc.Store.Task(f.TeamId, "long")!;
        var stuck = f.Svc.Store.InsertRun(task, f.Repo, null, null, "abc", "d", "f", "p", null, null);
        Assert.Equal(1, f.Svc.Recover());
        Assert.Equal("interrupted", f.Svc.Store.Run(stuck)!.State);
        Assert.Equal("app-exit", f.Svc.Store.Run(stuck)!.KilledBy);
    }

    [Fact]
    public async Task ARunRecordsTheCommitAndNotesWhenTheCheckoutIsLeftDirty()
    {
        using var f = new TaskFixture();
        f.Write(f.ScriptPath, "write stray.txt x\nprint done");
        var head = f.Commit("dirtying script");
        await f.SaveAsync(f.Def());
        var started = await f.Svc.RunNowAsync(f.TeamId, "build", Ct);
        var run = await f.Finish(started);
        Assert.Equal(head, run.CommitSha);
        Assert.Equal(head, run.HeadAfter);
        Assert.True(run.DirtyAfter);
        Assert.Equal(0, run.ExitCode);
        Assert.Equal(started.RunId, run.Id);
        Assert.StartsWith(Path.Combine(f.Docs, "task-runs"), run.LogPath);
        Assert.Matches(@"build-\d+-\d{8}-\d{6}\.log$", run.LogPath);
    }

    [Fact]
    public async Task ALogIsNamedByTheRunIdentifierOnceTheTeamHasAKeyAndOlderLogsKeepTheirNames()
    {
        using var f = new TaskFixture();
        await f.SaveAsync(f.Def());
        var before = await f.Finish(await f.Svc.RunNowAsync(f.TeamId, "build", Ct));
        Assert.Matches(@"build-\d+-\d{8}-\d{6}\.log$", before.LogPath);

        f.Key = "eng";
        var after = await f.Finish(await f.Svc.RunNowAsync(f.TeamId, "build", Ct));
        Assert.Matches($@"build-ENG-T{after.Id}-\d{{8}}-\d{{6}}\.log$", after.LogPath);

        // The earlier log is still found under the name it was written with.
        Assert.True(File.Exists(before.LogPath));
        Assert.Equal(before.LogPath, f.Svc.LogPathOf(before.Id));
        Assert.Equal(after.LogPath, f.Svc.LogPathOf(after.Id));
    }

    // ------------------------------------------------------------------ a checkout behind origin

    /// <summary>Asks, allows once and waits for the run: the start message and the agent's wake-up.</summary>
    private static async Task<(string Started, string Woken)> RunOnce(TaskFixture f)
    {
        await f.SaveAsync(f.Def());
        var ask = await f.Request();
        Assert.Equal(RequestKind.Asked, ask.Kind);
        var started = await f.Svc.ApproveAsync(ask.AskId!.Value, always: false, Ct);
        Assert.Equal(RequestKind.Started, started.Kind);
        var run = await f.Finish(started);
        Assert.Equal(0, run.ExitCode);
        return (started.Text, f.Wakes.Single(w => w.Run?.Id == run.Id).Text);
    }

    [Fact]
    public async Task ACheckoutBehindOrigin_StillRuns_AndTheStartAndTheResultSayHowFarBehind()
    {
        using var f = new TaskFixture();
        var here = f.G("rev-parse", "HEAD");
        f.Write("other.txt", "one");
        f.Commit("origin one");
        f.Write("other.txt", "two");
        var tip = f.Commit("origin two");
        f.G("update-ref", "refs/remotes/origin/" + f.BaseBranch, tip);
        f.G("reset", "-q", "--hard", here);

        var (started, woken) = await RunOnce(f);
        var line = $"The checkout is 2 commit(s) behind origin/{f.BaseBranch}: run git_checkout_update first to build current code.";
        Assert.Contains(line, started);
        Assert.Contains(line, woken);
        Assert.Equal(line, HostTaskService.BehindText(2, f.BaseBranch));

        var now = await f.Svc.RunNowAsync(f.TeamId, "build", Ct);
        await f.Finish(now);
        Assert.Contains(line, now.Text);
    }

    [Fact]
    public async Task ACheckoutUpToDateWithOrigin_SaysNothingAboutIt()
    {
        using var f = new TaskFixture();
        f.G("update-ref", "refs/remotes/origin/" + f.BaseBranch, f.G("rev-parse", "HEAD"));
        var (started, woken) = await RunOnce(f);
        Assert.DoesNotContain("behind origin", started);
        Assert.DoesNotContain("behind origin", woken);
    }

    [Fact]
    public async Task ACheckoutWithNoOrigin_SaysNothingAboutIt()
    {
        using var f = new TaskFixture();
        var (started, woken) = await RunOnce(f);
        Assert.DoesNotContain("behind origin", started);
        Assert.DoesNotContain("behind origin", woken);
    }
}
