using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Launch;
using Yawble.Core.Tests.Teams;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// Starting a member's branch again through the Concierge: the whole plan first, the person's yes in a later turn, the way
/// back, the backups, and an open terminal. Throwaway repositories; origin and the new clone are the restart tests' fakes.
/// </summary>
public sealed class ConciergeBranchRestartTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Restart = "git_branch_restart", Restore = "git_branch_restore", Delete = "git_branch_backup_delete";

    /// <summary>The window's own routes over <paramref name="bus"/>, as the app gives them to the Concierge.</summary>
    internal static Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> Routes(BusEngine bus, string connectionString, TerminalHub? hub = null)
    {
        var terminals = hub ?? new TerminalHub(new AppEvents());
        var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
        var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
        var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
        var ui = new UiRpc(bus, new PolicyStore(connectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
            new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, bus), terminals, 16_384);
        return (method, p, ct) => ui.DispatchAsync(method, p, ct);
    }

    internal static async Task<BusEngine> BusAsync(TeamsFixture f)
    {
        var bus = new BusEngine(f.Db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false, Repos = f.Repos });
        await bus.StartAsync(Ct);
        return bus;
    }

    private static ConciergeActions Actions(BusEngine bus, TeamsFixture f, ConfirmationBook book, Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui, ConciergeTurn? turn = null) =>
        new(bus, ui, ui, new ConciergeGit(new HostGit(Path.Combine(f.Db.Dir, "empty.gitconfig")), f.Repos.Pusher),
            (_, _) => Task.FromResult<IReadOnlyList<ActionRepo>>([]), book, turn: turn ?? new ConciergeTurn("c1", byPerson: true, remote: false));

    private static async Task<string> Call(ConciergeActions a, string tool, JsonObject args)
    {
        try { return await a.TryCallAsync(tool, args.DeepClone().AsObject(), Ct) ?? throw new InvalidOperationException("not an action tool"); }
        catch (ArgumentException e) { return "REFUSED: " + e.Message; }
    }

    private static string Token(string text) => System.Text.RegularExpressions.Regex.Match(text, "confirm=\"([0-9a-f]+)\"").Groups[1].Value;

    private static JsonObject With(JsonObject args, string shown)
    {
        var yes = args.DeepClone().AsObject();
        yes["confirm"] = Token(shown);
        return yes;
    }

    private static Task<string> Backups(BusEngine bus, TeamsFixture f, Func<string, JsonObject?, CancellationToken, Task<JsonNode?>> ui) =>
        new ConciergeReadTools(bus, ui, f.Db.ConnectionString, remote: false).CallAsync(ConciergeReadTools.BranchBackups, new JsonObject { ["team"] = "Alpha" }, Ct);

    private static readonly JsonObject Ada = new() { ["team"] = "Alpha", ["member"] = "Ada" };

    [Fact]
    public async Task TheWholePlanIsShownFirst_OnlyALaterYesRunsIt_AndTheBackupIsListed_PutBack_AndDeleted()
    {
        using var f = new TeamsFixture();
        var r = await BranchRestartActionTests.RigAsync(f);
        await using var bus = await BusAsync(f);
        var ui = Routes(bus, f.Db.ConnectionString);
        var book = new ConfirmationBook();
        ConciergeActions Turn() => Actions(bus, f, book, ui);
        Assert.Equal("Alpha has no backups of restarted branches.", await Backups(bus, f, ui));

        var plan = (await f.Repos.GitBranchRestartAsync(r.Ada.TeamId, "Alpha", null, "Ada", null, null, Ct)).Plan;
        var first = Turn();
        var shown = await Call(first, Restart, Ada);
        Assert.StartsWith("NOT DONE", shown);
        Assert.Contains(plan.Text, shown);
        Assert.Contains($"- {r.Old[..12]} ada.txt", shown);
        Assert.Equal(r.Old, BranchRestartActionTests.TeamRef(r));
        Assert.False(BranchRestartActionTests.HasJournals(r));

        // The same turn cannot say yes for the person, with the token or without it.
        Assert.Contains("has not said yes yet", await Call(first, Restart, With(Ada, shown)));
        Assert.StartsWith("NOT DONE", await Call(first, Restart, Ada));
        Assert.False(BranchRestartActionTests.HasJournals(r));

        var done = await Call(Turn(), Restart, With(Ada, shown));
        Assert.StartsWith("ok:", done);
        Assert.Contains("now starts again from trunk", done);
        Assert.Equal(r.Trunk, BranchRestartActionTests.TeamRef(r));
        Assert.Equal(r.Trunk, r.Origin.Refs[r.AdaBranch]);

        var backup = Assert.Single(f.Repos.GitBranchBackups());
        var list = await Backups(bus, f, ui);
        Assert.Contains($"- {backup.Id}: Ada's {r.AdaBranch} in main", list);
        Assert.Matches(@"; [0-9.]+ (bytes|KB|MB|GB) in ", list);
        Assert.Contains("put it back (git_branch_restore): yes; delete it (git_branch_backup_delete): yes", list);

        // The way back, by the backup's id: the same two steps.
        var back = new JsonObject { ["team"] = "Alpha", ["backup"] = backup.Id };
        var backShown = await Call(Turn(), Restore, back);
        Assert.StartsWith("NOT DONE", backShown);
        Assert.Contains("Put Ada's old branch", backShown);
        Assert.Equal(r.Trunk, BranchRestartActionTests.TeamRef(r));
        Assert.StartsWith("ok:", await Call(Turn(), Restore, With(back, backShown)));
        Assert.Equal(r.Old, BranchRestartActionTests.TeamRef(r));

        // Put back once: the list says why it cannot be put back again, and it may still be deleted.
        list = await Backups(bus, f, ui);
        Assert.Contains("put it back (git_branch_restore): no; delete it (git_branch_backup_delete): yes", list);
        Assert.Contains("why not: it was put back on", list);
        Assert.Contains("REFUSED: refused: backup " + backup.Id + " was already put back", await Call(Turn(), Restore, back));

        var folder = Path.Combine(f.Repos.BranchRestartsRoot, backup.Id);
        var deleteShown = await Call(Turn(), Delete, back);
        Assert.StartsWith("NOT DONE", deleteShown);
        Assert.Contains("cannot be put back afterwards", deleteShown);
        Assert.True(Directory.Exists(folder));
        Assert.StartsWith("ok:", await Call(Turn(), Delete, With(back, deleteShown)));
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public async Task APlanThatChangedSinceItWasShown_IsShownAgain_AndNothingHappens()
    {
        using var f = new TeamsFixture();
        var r = await BranchRestartActionTests.RigAsync(f);
        await using var bus = await BusAsync(f);
        var ui = Routes(bus, f.Db.ConnectionString);
        var book = new ConfirmationBook();
        var shown = await Call(Actions(bus, f, book, ui), Restart, Ada);

        var newer = BranchRestartActionTests.Commit(r.Picked, "later.txt", "later"); // the base moved on
        var again = await Call(Actions(bus, f, book, ui), Restart, With(Ada, shown));
        Assert.StartsWith("NOT DONE", again);
        Assert.Contains("THE LIST CHANGED", again);
        Assert.Contains(newer[..12], again);
        Assert.Equal(r.Old, BranchRestartActionTests.TeamRef(r));
        Assert.False(BranchRestartActionTests.HasJournals(r));

        Assert.StartsWith("ok:", await Call(Actions(bus, f, book, ui), Restart, With(Ada, again)));
        Assert.Equal(newer, BranchRestartActionTests.TeamRef(r));
    }

    private static JsonObject Answer(string text, string token) =>
        new() { ["plan"] = new JsonObject { ["text"] = text, ["sizeBytes"] = 5L }, ["token"] = token };

    [Fact]
    public async Task AStaleAnswerAtTheVeryMoment_ShowsTheNewPlan_AndAnUnfinishedOnePassesItsWordsOn()
    {
        using var f = new TeamsFixture();
        f.Team();
        await using var bus = await BusAsync(f);
        var book = new ConfirmationBook();
        var confirmed = new List<string>();
        var moved = false;
        Task<JsonNode?> Ui(string method, JsonObject? p, CancellationToken ct)
        {
            Assert.Equal("git.branchRestart", method);
            var answer = moved ? Answer("the second plan", "t2") : Answer("the first plan", "t1");
            if (p!["confirm"]?.GetValue<string>() is not { } token) return Task.FromResult<JsonNode?>(answer);
            confirmed.Add(token);
            if (!moved)
            {
                moved = true;
                answer = Answer("the second plan", "t2");
                answer["stale"] = true;
            }
            else answer["result"] = new JsonObject { ["message"] = "It got as far as it could.", ["backupId"] = "b1", ["originUpdated"] = false, ["finished"] = false };
            return Task.FromResult<JsonNode?>(answer);
        }

        var shown = await Call(Actions(bus, f, book, Ui), Restart, Ada);
        Assert.Contains("the first plan", shown);
        var stale = await Call(Actions(bus, f, book, Ui), Restart, With(Ada, shown));
        Assert.StartsWith("NOT DONE", stale);
        Assert.Contains("THE LIST CHANGED", stale);
        Assert.Contains("the second plan", stale);
        Assert.Equal("ok: NOT FINISHED. It got as far as it could.", await Call(Actions(bus, f, book, Ui), Restart, With(Ada, stale)));
        Assert.Equal(["t1", "t2"], confirmed);
    }

    [Fact]
    public async Task AnOpenTerminalRefusesEveryOneOfThem_AtThePlanAndAtTheYes()
    {
        using var f = new TeamsFixture();
        var r = await BranchRestartActionTests.RigAsync(f);
        await using var bus = await BusAsync(f);
        var hub = new TerminalHub(new AppEvents());
        var ui = Routes(bus, f.Db.ConnectionString, hub);
        var book = new ConfirmationBook();
        var shown = await Call(Actions(bus, f, book, ui), Restart, Ada);
        Assert.StartsWith("NOT DONE", shown);

        var channel = TerminalHub.MemberChannel(r.Ada.Id);
        hub.Begin(channel, new TerminalSession("interactive", null, "2030-01-01T00:00:00Z", true, "claude"), null);
        Assert.Null(await bus.MemberBusyWhyAsync(r.Ada.Id, Ct)); // only the terminal knows
        Assert.Contains("its interactive session is open", await Call(Actions(bus, f, book, ui), Restart, Ada));
        Assert.Contains("its interactive session is open", await Call(Actions(bus, f, book, ui), Restart, With(Ada, shown)));
        Assert.False(BranchRestartActionTests.HasJournals(r));
        Assert.Equal(r.Old, BranchRestartActionTests.TeamRef(r));

        hub.End(channel, 0, null);
        Assert.StartsWith("ok:", await Call(Actions(bus, f, book, ui), Restart, With(Ada, shown)));
        var back = new JsonObject { ["team"] = "Alpha", ["backup"] = Assert.Single(f.Repos.GitBranchBackups()).Id };
        hub.Begin(channel, new TerminalSession("interactive", null, "2030-01-01T00:00:00Z", true, "claude"), null);
        Assert.Contains("its interactive session is open", await Call(Actions(bus, f, book, ui), Restore, back));
        Assert.Equal(r.Trunk, BranchRestartActionTests.TeamRef(r));
    }

    /// <summary>Needs git's local transport: a realign reads the member's clone.</summary>
    [Fact]
    public async Task ARealignIsRefusedAtTheYes_WhileTheTerminalIsOpen()
    {
        SandboxGit.RequireLocalTransport();
        using var f = new TeamsFixture();
        var r = await BranchRestartActionTests.RigAsync(f, originCopy: false);
        await using var bus = await BusAsync(f);
        var hub = new TerminalHub(new AppEvents());
        var ui = Routes(bus, f.Db.ConnectionString, hub);
        var book = new ConfirmationBook();
        var shown = await Call(Actions(bus, f, book, ui), "git_branch_realign", Ada);
        Assert.StartsWith("NOT DONE", shown);
        hub.Begin(TerminalHub.MemberChannel(r.Ada.Id), new TerminalSession("interactive", null, "2030-01-01T00:00:00Z", true, "claude"), null);
        Assert.Contains("its interactive session is open", await Call(Actions(bus, f, book, ui), "git_branch_realign", With(Ada, shown)));
        Assert.Equal(r.Old, BranchRestartActionTests.TeamRef(r));
    }

    [Fact]
    public async Task ABackupThatMayNotBeTouched_IsListedWithItsReason()
    {
        using var f = new TeamsFixture();
        f.Team();
        await using var bus = await BusAsync(f);
        static JsonObject Backup(string id, bool restore, bool delete, string? why = null, bool orphan = false)
        {
            var b = new JsonObject
            {
                ["id"] = id, ["repo"] = "main", ["branch"] = "members/alpha/ada", ["member"] = "Ada", ["at"] = "2026-12-26T10:00:00Z", ["path"] = "backups/" + id,
                ["sizeBytes"] = 3L << 20, ["state"] = restore ? "ready" : "unfinished", ["canRestore"] = restore, ["canDelete"] = delete,
            };
            if (why is not null) b["whyNot"] = why;
            if (orphan) b["orphan"] = true;
            return b;
        }
        var text = await Backups(bus, f, (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject
        {
            ["backups"] = new JsonArray(Backup("b3", true, false), Backup("b2", false, false, "the restart is not finished"), Backup("b1", false, true, "its team is gone", orphan: true)),
        }));
        Assert.Contains("newest first: 3, 9.0 MB in all", text);
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        int Row(string id) => Array.FindIndex(lines, l => l.StartsWith($"- {id}: Ada's members/alpha/ada in main", StringComparison.Ordinal));
        Assert.Contains("restore): yes; delete it (git_branch_backup_delete): no", lines[Row("b3") + 1]);
        Assert.Contains("why not: it is in use", lines[Row("b3") + 2]);
        Assert.Contains("restore): no; delete it (git_branch_backup_delete): no", lines[Row("b2") + 1]);
        Assert.Contains("why not: the restart is not finished", lines[Row("b2") + 2]);
        Assert.EndsWith("(its team no longer exists)", lines[Row("b1")]);
        Assert.Contains("restore): no; delete it (git_branch_backup_delete): yes", lines[Row("b1") + 1]);
    }

    // ------------------------------------------------------------------ the pointer: a branch refused because of a secret

    private static Dictionary<string, object?> Push(string result, string? reason, params string[] branches) =>
        new() { ["result"] = result, ["branches"] = branches, ["published"] = null, ["reason"] = reason };

    private static string Refused(string branch, string why) => PushRefusal.ReasonOf([(branch, why)]);

    private static string Secret(string commit) => PushRefusal.WhyOf(PushRefusalTests.Secrets((commit, "src/config.txt:1")));

    /// <summary>A later run's end, as the bus keeps it.</summary>
    private static void RunEnded(TeamsFixture f, Dictionary<string, object?> push)
    {
        using var store = f.Db.OpenStore();
        store.Append(new NewMessage(MessageTypes.Completed, System.Text.Json.JsonSerializer.Serialize(new { runId = 9, run = new Dictionary<string, object?> { [TeamRepoRunner.PushDetail] = push } }), "Alpha/Ada"));
    }

    private static async Task<(string NeedsYou, string Tidy)> SaidAsync(BusEngine bus, TeamsFixture f)
    {
        var tools = new ConciergeReadTools(bus, Routes(bus, f.Db.ConnectionString), f.Db.ConnectionString, remote: false);
        return (await tools.CallAsync(ConciergeReadTools.NeedsYou, [], Ct), await tools.CallAsync("git_tidy_plan", new JsonObject { ["team"] = "Alpha" }, Ct));
    }

    private static void Points(bool expected, (string NeedsYou, string Tidy) said, string branch)
    {
        foreach (var text in new[] { said.NeedsYou, said.Tidy })
        {
            var named = text.Contains($"{branch} in main: origin refused it at", StringComparison.Ordinal)
                && text.Contains("git_branch_restart (team Alpha, repo main, member Ada)", StringComparison.Ordinal);
            Assert.True(expected == named, text);
            if (!expected) Assert.DoesNotContain("secret in an old commit", text);
        }
    }

    [Fact]
    public async Task ABranchRefusedForASecret_IsNamedAfterTheRun_UntilItIsStartedAgain_AndAgainWhenItIsPutBack()
    {
        using var f = new TeamsFixture();
        var r = await BranchRestartActionTests.RigAsync(f, originCopy: false);
        // The run really ends here, so the refusal is read from where the bus keeps it.
        var details = new Dictionary<string, object?> { [TeamRepoRunner.PushDetail] = Push("Rejected", Refused(r.AdaBranch, Secret(r.Old)), r.AdaBranch) };
        await using var bus = new BusEngine(f.Db.OpenStore(), new ScriptedRunner { Default = (_, _) => Task.FromResult(new RunResult(true, null, null, details)) },
            new BusOptions { IdleOffer = false, Repos = f.Repos });
        await bus.StartAsync(Ct);
        Points(false, await SaidAsync(bus, f), r.AdaBranch);
        await bus.PersonTellAsync("Alpha", "Manager", "Go on", null, Ct);
        await Wait.UntilAsync(() => Ended(f), "the run's end");
        var said = await SaidAsync(bus, f);
        Points(true, said, r.AdaBranch);
        Assert.Contains(NeedsYouGuide.SecretInBranch.Resolves, said.NeedsYou);

        var book = new ConfirmationBook();
        var ui = Routes(bus, f.Db.ConnectionString);
        var shown = await Call(Actions(bus, f, book, ui), Restart, Ada);
        Points(true, await SaidAsync(bus, f), r.AdaBranch); // only shown, not done
        Assert.StartsWith("ok:", await Call(Actions(bus, f, book, ui), Restart, With(Ada, shown)));
        Points(false, await SaidAsync(bus, f), r.AdaBranch);

        // The old branch holds the commit again.
        var back = new JsonObject { ["team"] = "Alpha", ["backup"] = Assert.Single(f.Repos.GitBranchBackups()).Id };
        var backShown = await Call(Actions(bus, f, book, ui), Restore, back);
        Assert.StartsWith("ok:", await Call(Actions(bus, f, book, ui), Restore, With(back, backShown)));
        Points(true, await SaidAsync(bus, f), r.AdaBranch);
    }

    private static bool Ended(TeamsFixture f)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection(f.Db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM messages WHERE type = 'agent.completed';";
        return (long)cmd.ExecuteScalar()! > 0;
    }

    [Fact]
    public async Task ThePointerGoesAway_WhenTheBranchIsPushed_AndNeverComesForAnotherReason()
    {
        using var f = new TeamsFixture();
        var r = await BranchRestartActionTests.RigAsync(f, originCopy: false);
        await using var bus = await BusAsync(f);
        RunEnded(f, Push("Rejected", Refused(r.AdaBranch, PushRefusal.Rewritten), r.AdaBranch));
        Points(false, await SaidAsync(bus, f), r.AdaBranch);
        RunEnded(f, Push("Rejected", Refused(r.AdaBranch, Secret(r.Old)), r.AdaBranch));
        Points(true, await SaidAsync(bus, f), r.AdaBranch);
        // A push that never reached origin says nothing about the branch.
        RunEnded(f, Push("PushFailed", "could not resolve host", r.AdaBranch));
        Points(true, await SaidAsync(bus, f), r.AdaBranch);
        // The newest refusal is for another reason.
        RunEnded(f, Push("Rejected", Refused(r.AdaBranch, PushRefusal.Rewritten), r.AdaBranch));
        Points(false, await SaidAsync(bus, f), r.AdaBranch);

        // Pushed by a run.
        RunEnded(f, Push("Rejected", Refused(r.AdaBranch, Secret(r.Old)), r.AdaBranch));
        Points(true, await SaidAsync(bus, f), r.AdaBranch);
        RunEnded(f, Push("Published", null, r.AdaBranch));
        Points(false, await SaidAsync(bus, f), r.AdaBranch);

        // Pushed by the person (they allowed it on GitHub): origin has the commit, whatever the last run said.
        RunEnded(f, Push("Rejected", Refused(r.AdaBranch, Secret(r.Old)), r.AdaBranch));
        Points(true, await SaidAsync(bus, f), r.AdaBranch);
        AgentGit.Host(r.Picked, "update-ref", "refs/remotes/origin/" + r.AdaBranch, r.Old);
        Points(false, await SaidAsync(bus, f), r.AdaBranch);
    }

    [Fact]
    public async Task ABranchThatIsNoMembers_IsNamed_WithoutPointingToAnActionThatRefusesIt()
    {
        using var f = new TeamsFixture();
        var r = await BranchRestartActionTests.RigAsync(f, originCopy: false);
        await using var bus = await BusAsync(f);
        AgentGit.Host(r.Picked, "branch", "team/alpha", r.Old);
        RunEnded(f, Push("Rejected", Refused("team/alpha", Secret(r.Old)), "team/alpha"));
        var said = await SaidAsync(bus, f);
        foreach (var text in new[] { said.NeedsYou, said.Tidy })
        {
            Assert.Contains("team/alpha in main: origin refused it at", text);
            Assert.Contains("git_branch_restart does not apply to it", text);
        }
    }

    [Fact]
    public async Task OnlyThePersonStartsThem_NoAgentHasThem_AndAClientGetsThemWithTheApproval()
    {
        string[] changing = [Restart, Restore, Delete];
        var bus = Yawble.Core.Gateway.McpBusServer.ToolList().Select(t => t!["name"]!.GetValue<string>()).ToList();
        foreach (var tool in changing.Append(ConciergeReadTools.BranchBackups))
        {
            Assert.DoesNotContain(tool, bus);
            Assert.DoesNotContain(tool, ConciergePlans.StepTools);
        }
        foreach (var tool in changing)
        {
            Assert.Contains(tool, ConciergeActions.ToolNames);
            Assert.Contains(tool, ConciergeActions.LocalOnly);
            Assert.Contains(tool, CompanionTools.SelfConfirming);
            Assert.Equal(CompanionLevel.Destructive, CompanionTools.LevelOf(tool, []));
        }
        Assert.Equal(CompanionLevel.Read, CompanionTools.LevelOf(ConciergeReadTools.BranchBackups, []));

        using var f = new TeamsFixture();
        f.Team();
        await using var engine = await BusAsync(f);
        static Task<JsonNode?> Never(string method, JsonObject? p, CancellationToken ct) => throw new InvalidOperationException(method + " was called");
        foreach (var tool in changing)
        {
            var args = new JsonObject { ["team"] = "Alpha", ["member"] = "Ada", ["backup"] = "b1" };
            Assert.Contains("only for the person at this computer",
                await Call(Actions(engine, f, new ConfirmationBook(), Never, new ConciergeTurn("c1", byPerson: true, remote: true)), tool, args));
            Assert.Contains("not started by a message from the person",
                await Call(Actions(engine, f, new ConfirmationBook(), Never, new ConciergeTurn("c1", byPerson: false, remote: false)), tool, args));
        }
    }
}
