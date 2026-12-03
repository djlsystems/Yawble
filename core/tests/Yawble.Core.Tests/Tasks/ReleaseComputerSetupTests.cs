using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Companion;
using Yawble.Core.Concierge;
using Yawble.Core.Policy;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// "Set up this computer as a release computer": one plan listing everything, nothing before the approval, every step
/// after it, what is in place kept and said so, a failed step stopping the rest, a second run changing nothing, and the
/// platform from the OS. Fakes only: a fake host (the host tasks, network list, scripts and trigger as data), a fake
/// approval, a fake check; the Concierge tool on a temporary database with a bus whose runs never start.
/// </summary>
public sealed class ReleaseComputerSetupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Node = "/opt/homebrew/bin/node", ScriptNode = "/opt/homebrew/bin/node", RepoPath = "/Users/pat/src/Yawble", Commit = "0123456789abcdef0123456789abcdef01234567";

    /// <summary>The host as data: every change is recorded and changes what the next look sees.</summary>
    private sealed class FakeHost : IReleaseSetupHost
    {
        public long TeamId = 7;
        public string Team = "MacOS Deploy";
        public string? NodePath = Node;
        public List<HostTaskDef> Programs = [];
        public bool HostAllowed;
        public ReleaseScriptLook? Script;
        public ReleaseConnectionLook? Connection;
        public readonly List<string> Calls = [];
        public string? FailOn;

        private void Did(string call)
        {
            Calls.Add(call);
            if (FailOn is { } f && call.StartsWith(f, StringComparison.Ordinal)) throw new ArgumentException($"{call} could not be done");
        }

        public Task<ReleaseSetupLook> LookAsync(long teamId, string? repo, string platform, CancellationToken ct) =>
            Task.FromResult(new ReleaseSetupLook(TeamId, Team, repo ?? "main", RepoPath, Commit, NodePath, ScriptNode, [.. Programs], HostAllowed, Script, Connection));

        public Task SaveProgramAsync(long teamId, HostTaskDef def, CancellationToken ct)
        {
            Did($"program {def.Name}");
            Programs.RemoveAll(p => p.Name == def.Name);
            Programs.Add(def);
            return Task.CompletedTask;
        }

        public Task AllowHostAsync(long teamId, string host, CancellationToken ct)
        {
            Did($"host {host}");
            HostAllowed = true;
            return Task.CompletedTask;
        }

        public Task<long> AddScriptAsync(string repoPath, string folder, CancellationToken ct)
        {
            Did($"script add {repoPath} {folder}");
            Script = new ReleaseScriptLook(42, "feedbeef", false, [], false, null);
            return Task.FromResult(42L);
        }

        public Task SaveScriptAsync(long scriptId, CancellationToken ct)
        {
            Did($"script save {scriptId}");
            Script = Script! with { SavedCommit = "feedbeef" };
            return Task.CompletedTask;
        }

        public Task EnableScriptAsync(long scriptId, long teamId, CancellationToken ct)
        {
            Did($"script enable {scriptId} {teamId}");
            Script = Script! with { Enabled = true };
            return Task.CompletedTask;
        }

        public Task SetScriptSettingsAsync(long scriptId, long teamId, JsonObject values, CancellationToken ct)
        {
            Did($"settings {scriptId} {values.ToJsonString()}");
            Script = Script! with { Settings = values };
            return Task.CompletedTask;
        }

        public Task SetTriggerAsync(long scriptId, long teamId, int everySeconds, CancellationToken ct)
        {
            Did($"trigger {scriptId} {everySeconds}");
            Script = Script! with { TriggerOn = true };
            return Task.CompletedTask;
        }
    }

    private sealed class FakeCheck
    {
        public readonly List<(string Team, string Platform)> Runs = [];
        public Exception? Fails;

        public Task RunAsync(string team, string platform, CancellationToken ct)
        {
            Runs.Add((team, platform));
            return Fails is null ? Task.CompletedTask : Task.FromException(Fails);
        }
    }

    /// <summary>A fake approval: keeps the plan it was shown and runs the steps only when it says yes.</summary>
    private sealed class FakeApproval(bool yes)
    {
        public readonly List<string> Shown = [];

        public async Task<string> Approve(string plan, string key, Func<CancellationToken, Task<string>> run, CancellationToken ct)
        {
            Shown.Add(plan);
            return yes ? "ok: " + await run(ct) : "NOT DONE. waits for the person's approval";
        }
    }

    private static readonly ReleaseConnectionLook MacKeys = new(5, "Release keys (Mac)", ["key", "keyId", "issuer", "signingKey", "githubToken"]);

    private static (ReleaseComputerSetup Setup, FakeHost Host, FakeCheck Check) Make(Action<FakeHost>? set = null)
    {
        var host = new FakeHost();
        set?.Invoke(host);
        var check = new FakeCheck();
        return (new ReleaseComputerSetup(host, check.RunAsync), host, check);
    }

    private static readonly string[] AllSteps =
    [
        "program release-mac", "program release-mac-check", "host api.github.com", $"script add {RepoPath} scripts/release-watcher", "script enable 42 7",
        """settings 42 {"platform":"mac","task":"release-mac","repo":"djlsystems/Yawble","maxAttempts":3}""", "trigger 42 300",
    ];

    [Fact]
    public void ThePlatform_ComesFromTheComputersOs_AndAnyOtherOsIsRefusedWithWhy()
    {
        Assert.Equal("mac", ReleaseComputer.PlatformOf(TargetOs.MacOS));
        Assert.Equal("linux", ReleaseComputer.PlatformOf(TargetOs.Linux));
        var windows = Assert.Throws<ArgumentException>(() => ReleaseComputer.PlatformOf(TargetOs.Windows));
        Assert.StartsWith("refused: this computer runs Windows", windows.Message);
        Assert.Contains("Nothing was changed", windows.Message);
    }

    [Fact]
    public async Task ThePlan_ListsEverythingItCreatesOrChanges_ForTheMac()
    {
        var (setup, _, _) = Make(h => h.Connection = MacKeys);
        var plan = await setup.PlanAsync(7, null, "mac", Ct);
        var text = plan.Text;
        // The team and the repository; the script and the commit it is pinned to.
        Assert.Contains($"for team MacOS Deploy, repository main ({RepoPath}) at commit {Commit}", text);
        Assert.Contains($"Script release-watcher: add it from scripts/release-watcher of the repository main at commit {Commit}, saved as its version", text);
        // The trigger and its settings; the network host.
        Assert.Contains("Trigger \"release-watcher every 5 minutes\": Every 5 minutes, on", text);
        Assert.Contains("platform mac, task release-mac, repo djlsystems/Yawble, maxAttempts 3", text);
        Assert.Contains("api.github.com on MacOS Deploy's network allow list", text);
        // Each program: full path, arguments, folder, time limit.
        Assert.Contains($"Program release-mac on MacOS Deploy's list: add it\n   program {Node}; arguments scripts/release-platform.mjs, --platform, mac; folder . of the repository main; time limit 5400 s", text);
        Assert.Contains($"Program release-mac-check on MacOS Deploy's list: add it\n   program {Node}; arguments scripts/release-platform.mjs, --platform, mac, --check-setup; folder . of the repository main; time limit 600 s", text);
        Assert.Contains($"the watcher's program: {ScriptNode}, running main.js of release-watcher inside MacOS Deploy's sandbox; folder: the script's own; time limit:", text);
        // The secrets' Connection, its fields and the variables.
        Assert.Contains("APPLE_NOTARY_KEY ← Connection 'Release keys (Mac)' (key)", text);
        Assert.Contains("APPLE_NOTARY_KEY_ID ← Connection 'Release keys (Mac)' (keyId)", text);
        Assert.Contains("APPLE_NOTARY_ISSUER ← Connection 'Release keys (Mac)' (issuer)", text);
        Assert.Contains("LINUX_RELEASE_SIGNING_KEY ← Connection 'Release keys (Mac)' (signingKey)", text);
        Assert.Contains("GH_TOKEN ← Connection 'Release keys (Mac)' (githubToken)", text);
        Assert.Contains("Connection \"Release keys (Mac)\": found; the programs get APPLE_NOTARY_KEY from key, APPLE_NOTARY_KEY_ID from keyId, APPLE_NOTARY_ISSUER from issuer, LINUX_RELEASE_SIGNING_KEY from signingKey, GH_TOKEN from githubToken", text);
        Assert.Contains("Then run release-mac-check once and post its checklist in Needs you", text);
        Assert.Contains("Nothing here answers a prompt of the OS, runs sudo or makes a secret", text);
        Assert.Equal(7, plan.Steps.Count);
        Assert.DoesNotContain(plan.Steps, s => s.InPlace);
        // No name a program gets is the app's own.
        Assert.All(ReleaseComputer.Secrets("mac").Concat(ReleaseComputer.Secrets("linux")), s => Assert.False(HostTaskRules.IsCredentialName(s.Variable), s.Variable));
        HostTaskRules.Validate(ReleaseComputer.ReleaseDef("mac", Node, "main", ReleaseComputer.Bindings("mac", MacKeys)));
        HostTaskRules.Validate(ReleaseComputer.CheckDef("linux", "/usr/bin/node", "main", []));
    }

    [Fact]
    public async Task OnLinux_AMissingConnection_IsALineOfThePlan_NeverMade()
    {
        var (setup, host, _) = Make(h => h.Team = "Linux Deploy");
        var plan = await setup.PlanAsync(7, null, "linux", Ct);
        Assert.Contains("Connection \"Release keys (Linux)\" (fields signingKey, githubToken): missing. It is not made here: add it in Settings > Integrations > Connections", plan.Text);
        Assert.Contains("secrets: none from a Connection", plan.Text);
        Assert.Contains("arguments scripts/release-platform.mjs, --platform, linux;", plan.Text);
        Assert.Equal([("signingKey", "LINUX_RELEASE_SIGNING_KEY"), ("githubToken", "GH_TOKEN")], ReleaseComputer.Secrets("linux"));

        // With the Connection there, the variables come from it.
        host.Connection = new ReleaseConnectionLook(9, "Release keys (Linux)", ["signingKey", "githubToken"]);
        var found = (await setup.PlanAsync(7, null, "linux", Ct)).Text;
        Assert.Contains("LINUX_RELEASE_SIGNING_KEY ← Connection 'Release keys (Linux)' (signingKey); GH_TOKEN ← Connection 'Release keys (Linux)' (githubToken)", found);
        // A Connection missing a field binds nothing and says what is missing.
        host.Connection = new ReleaseConnectionLook(9, "Release keys (Linux)", ["githubToken"]);
        var partial = (await setup.PlanAsync(7, null, "linux", Ct)).Text;
        Assert.Contains("found, but not every field holds a value (needs signingKey, githubToken; has githubToken)", partial);
        Assert.Contains("secrets: none from a Connection", partial);
    }

    [Fact]
    public async Task TheMacConnection_AlsoNeedsSigningKey_ForTheReleaseKey()
    {
        Assert.Equal([("key", "APPLE_NOTARY_KEY"), ("keyId", "APPLE_NOTARY_KEY_ID"), ("issuer", "APPLE_NOTARY_ISSUER"), ("signingKey", "LINUX_RELEASE_SIGNING_KEY"), ("githubToken", "GH_TOKEN")], ReleaseComputer.Secrets("mac"));
        var (setup, _, _) = Make(h => h.Connection = new ReleaseConnectionLook(5, "Release keys (Mac)", ["key", "keyId", "issuer", "githubToken"]));
        var text = (await setup.PlanAsync(7, null, "mac", Ct)).Text;
        Assert.Contains("found, but not every field holds a value (needs key, keyId, issuer, signingKey, githubToken; has key, keyId, issuer, githubToken)", text);
        Assert.Contains("secrets: none from a Connection", text);
        Assert.Empty(ReleaseComputer.Bindings("mac", new ReleaseConnectionLook(5, "Release keys (Mac)", ["key", "keyId", "issuer", "githubToken"])));
    }

    [Fact]
    public async Task NothingHappens_BeforeTheApproval()
    {
        var (setup, host, check) = Make(h => h.Connection = MacKeys);
        var approval = new FakeApproval(yes: false);
        var answer = await setup.RequestAsync(7, null, "mac", approval.Approve, Ct);
        Assert.StartsWith("NOT DONE", answer);
        var shown = Assert.Single(approval.Shown);
        Assert.Contains("Program release-mac on", shown);
        Assert.Empty(host.Calls);
        Assert.Empty(check.Runs);
        Assert.Empty(host.Programs);
        Assert.False(host.HostAllowed);
        Assert.Null(host.Script);
    }

    [Fact]
    public async Task OnceApproved_EveryStepRunsInOrder_ThenTheCheck()
    {
        var (setup, host, check) = Make(h => h.Connection = MacKeys);
        var answer = await setup.RequestAsync(7, null, "mac", new FakeApproval(yes: true).Approve, Ct);
        Assert.Equal(AllSteps, host.Calls);
        Assert.Equal([("7", "mac")], check.Runs);
        Assert.StartsWith("ok: MacOS Deploy is set up as a release computer for mac.", answer);
        Assert.Contains("- Program release-mac: done", answer);
        Assert.Contains("- Watcher trigger: done", answer);
        Assert.Contains("- Run the check and post the checklist: done (the checklist is in Needs you)", answer);
        // The programs as saved take their secrets from the Connection.
        Assert.Equal(["APPLE_NOTARY_KEY", "APPLE_NOTARY_KEY_ID", "APPLE_NOTARY_ISSUER", "LINUX_RELEASE_SIGNING_KEY", "GH_TOKEN"], host.Programs.Single(p => p.Name == "release-mac").EnvFromConnections.Select(b => b.Name));
        Assert.Equal("5", host.Programs.Single(p => p.Name == "release-mac-check").EnvFromConnections[0].ConnectionId);
    }

    /// <summary>A check host for the real checklist: the team's release-&lt;platform&gt;-check "runs" and says what it is given.</summary>
    private sealed class FakeCheckHost(string output) : IReleaseCheckHost
    {
        public readonly List<(long TeamId, string Task)> Runs = [];

        public Task<long?> TeamIdAsync(string team, CancellationToken ct) => Task.FromResult<long?>(team is "7" ? 7 : null);

        public string? TeamName(long teamId) => teamId == 7 ? "MacOS Deploy" : null;

        public Task<ReleaseCheckRun> RunAsync(long teamId, string task, string requester, string reason, CancellationToken ct)
        {
            Runs.Add((teamId, task));
            return Task.FromResult(new ReleaseCheckRun(ReleaseCheckRun.Ran, "started", 1, ReleaseSetupChecklist.SetupExitCode, output));
        }

        public Task<bool> ScriptChangedAsync(long teamId, string task, CancellationToken ct) => Task.FromResult(false);

        public Task<string> UpdateCheckoutAsync(long teamId, string task, CancellationToken ct) => throw new InvalidOperationException("not asked here");

        public string OutputOf(TaskWake wake) => "";
    }

    [Fact]
    public async Task TheLastStep_RunsTheReleaseSetupChecklist_ForThatTeamAndPlatform_AndItsFailLineIsInTheEntry()
    {
        // The app's wiring (CoreServices.BindActionsToConcierge): the setup's check is the checklist's RunCheckAsync.
        var checkHost = new FakeCheckHost("""
            ok    gh signed in: yes
            FAIL  notary key: APPLE_NOTARY_KEY not set: Add the Connection Release keys (Mac) with fields key, keyId, issuer, githubToken
            RESULT: setup has 1 problem(s): notary key
            """);
        var checklist = new ReleaseSetupChecklist(checkHost);
        var host = new FakeHost { Connection = MacKeys };
        var setup = new ReleaseComputerSetup(host, checklist.RunCheckAsync);

        var answer = await setup.RequestAsync(7, null, "mac", new FakeApproval(yes: true).Approve, Ct);

        Assert.Equal(AllSteps, host.Calls);
        Assert.Equal([(7L, "release-mac-check")], checkHost.Runs);
        Assert.Contains("- Run the check and post the checklist: done (the checklist is in Needs you)", answer);
        var entry = Assert.Single(checklist.Entries());
        Assert.Equal((7L, "mac", ReleaseChecklistResult.Failing), (entry.TeamId, entry.Platform, entry.State));
        var fail = Assert.Single(entry.Lines, l => l.State == ReleaseCheckLine.Fail);
        Assert.Equal("notary key", fail.What);
        Assert.Contains("APPLE_NOTARY_KEY not set: Add the Connection Release keys (Mac)", fail.Text);
        Assert.Null(checklist.Entry(7, "linux"));
    }

    [Fact]
    public async Task WhatIsAlreadyInPlace_IsKept_AndTheResultSaysSo()
    {
        var bindings = ReleaseComputer.Bindings("mac", MacKeys);
        var (setup, host, check) = Make(h =>
        {
            h.Connection = MacKeys;
            // The person's own entries, with another description and check-after: still the same program, kept.
            h.Programs = [ReleaseComputer.ReleaseDef("mac", Node, "main", bindings) with { Description = "mine", CheckAfter = "my page" }, ReleaseComputer.CheckDef("mac", Node, "main", bindings)];
            h.HostAllowed = true;
            h.Script = new ReleaseScriptLook(42, "cafe0001", false, [], false, 30);
        });
        var plan = await setup.PlanAsync(7, null, "mac", Ct);
        Assert.Contains("Program release-mac on MacOS Deploy's list: already in place: kept", plan.Text);
        Assert.Contains("Script release-watcher: already in place: kept (saved version cafe0001)", plan.Text);
        Assert.Contains("time limit: 30 min", plan.Text);
        var result = await setup.ApplyAsync(plan, Ct);
        Assert.True(result.Ok);
        Assert.Equal(["script enable 42 7", """settings 42 {"platform":"mac","task":"release-mac","repo":"djlsystems/Yawble","maxAttempts":3}""", "trigger 42 300"], host.Calls);
        Assert.Contains("- Program release-mac: kept (already in place)", result.Text);
        Assert.Contains("- Program release-mac-check: kept (already in place)", result.Text);
        Assert.Contains("- Network host api.github.com: kept (already in place)", result.Text);
        Assert.Contains("- Script release-watcher: kept (already in place)", result.Text);
        Assert.Contains("- Use release-watcher on MacOS Deploy: done", result.Text);
        Assert.Single(check.Runs);

        // An entry that differs is changed, and the plan says what differs and that Always allow is asked again.
        host.Programs[0] = host.Programs[0] with { TimeoutSeconds = 3600 };
        var changed = await setup.PlanAsync(7, null, "mac", Ct);
        Assert.Contains("Program release-mac on MacOS Deploy's list: change it (its time limit); saving it asks Always allow again", changed.Text);
        // Without the Connection an entry's own secrets are left as they are, never taken away.
        host.Connection = null;
        Assert.Contains("Program release-mac-check on MacOS Deploy's list: already in place: kept", (await setup.PlanAsync(7, null, "mac", Ct)).Text);
    }

    [Fact]
    public async Task AFailedStep_StopsTheRest_AndTheResultSaysWhatIsDoneAndWhatIsNot()
    {
        var (setup, host, check) = Make(h => { h.Connection = MacKeys; h.FailOn = "host "; });
        var answer = await setup.RequestAsync(7, null, "mac", new FakeApproval(yes: true).Approve, Ct);
        Assert.Equal(AllSteps[..3], host.Calls);
        Assert.Empty(check.Runs);
        Assert.Contains("stopped: a step failed, and the steps after it were not done", answer);
        Assert.Contains("- Program release-mac: done", answer);
        Assert.Contains("- Program release-mac-check: done", answer);
        Assert.Contains("- Network host api.github.com: failed (host api.github.com could not be done)", answer);
        Assert.Contains("- Script release-watcher: not done", answer);
        Assert.Contains("- Use release-watcher on MacOS Deploy: not done", answer);
        Assert.Contains("- Watcher settings: not done", answer);
        Assert.Contains("- Watcher trigger: not done", answer);
        Assert.Contains("- Run the check and post the checklist: not done", answer);

        // Asked again once the cause is gone: what was done is kept, the rest is done.
        host.FailOn = null;
        host.Calls.Clear();
        var again = await setup.RequestAsync(7, null, "mac", new FakeApproval(yes: true).Approve, Ct);
        Assert.Equal(AllSteps[2..], host.Calls);
        Assert.Contains("- Program release-mac: kept (already in place)", again);
        Assert.Single(check.Runs);

        // A check that fails is said, after every step was done.
        check.Fails = new InvalidOperationException("release-mac-check is waiting for your answer");
        var checkFailed = await setup.ApplyAsync(await setup.PlanAsync(7, null, "mac", Ct), Ct);
        Assert.False(checkFailed.Ok);
        Assert.Contains("- Run the check and post the checklist: failed (release-mac-check is waiting for your answer)", checkFailed.Text);
    }

    [Fact]
    public async Task ASecondRun_ChangesNothing()
    {
        var (setup, host, check) = Make(h => h.Connection = MacKeys);
        await setup.RequestAsync(7, null, "mac", new FakeApproval(yes: true).Approve, Ct);
        Assert.Equal(AllSteps, host.Calls);
        var before = (host.Programs.ToList(), host.HostAllowed, host.Script);
        host.Calls.Clear();

        var plan = await setup.PlanAsync(7, null, "mac", Ct);
        Assert.True(plan.NothingToChange);
        Assert.Equal(7, plan.Steps.Count(s => s.Shown.Contains("already in place: kept", StringComparison.Ordinal)));
        var second = await setup.RequestAsync(7, null, "mac", new FakeApproval(yes: true).Approve, Ct);
        Assert.Empty(host.Calls);
        Assert.Equal(before.Item1, host.Programs);
        Assert.Equal(before.HostAllowed, host.HostAllowed);
        Assert.Equal(before.Script, host.Script);
        Assert.StartsWith("ok: MacOS Deploy is set up as a release computer for mac; nothing needed changing.", second);
        Assert.Equal(7, second.Split('\n').Count(l => l.EndsWith(": kept (already in place)", StringComparison.Ordinal)));
        // The check itself runs again (it changes no setup; its checklist entry is updated in place).
        Assert.Equal(2, check.Runs.Count);
    }

    [Fact]
    public async Task NoNodeJs_IsRefusedBeforeAnyPlan_AndChangesNothing()
    {
        var (setup, host, check) = Make(h => h.NodePath = null);
        var e = await Assert.ThrowsAsync<ArgumentException>(() => setup.RequestAsync(7, null, "mac", new FakeApproval(yes: true).Approve, Ct));
        Assert.Contains("no Node.js is found", e.Message);
        Assert.Empty(host.Calls);
        Assert.Empty(check.Runs);
    }

    // ------------------------------------------------------------------ the Concierge's tool and the companion

    [Fact]
    public async Task TheConciergesTool_ShowsThePlanFirst_AndRunsItOnlyOnThePersonsYesInALaterTurn()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner(), new BusOptions { IdleOffer = false });
        await bus.StartAsync(Ct);
        await bus.CreateTeamAsync("MacOS Deploy", "Manager", "claude", null, Ct);
        var teamId = (await bus.TeamsAsync(Ct)).Single().Id;
        var host = new FakeHost { TeamId = teamId, Connection = MacKeys };
        var check = new FakeCheck();
        var book = new ConfirmationBook();
        ConciergeTools Tools(ConciergeTurn turn, TargetOs os = TargetOs.MacOS)
        {
            var actions = new ConciergeActions(bus, (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()), (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject()),
                new ConciergeGit(new HostGit(Path.Combine(db.Dir, "empty.gitconfig")), new PersonGitPush(globalConfig: Path.Combine(db.Dir, "empty.gitconfig"))),
                (_, _) => Task.FromResult<IReadOnlyList<ActionRepo>>([]), book, turn: turn)
            { ReleaseSetupHost = host, ReleaseCheck = check.RunAsync, Os = () => os };
            return new ConciergeTools(bus, new ConciergeStore(db.ConnectionString), (_, _, _) => Task.FromResult<JsonNode?>(null), () => null, "c1", null, actions, false, turn);
        }
        var args = new JsonObject { ["team"] = "MacOS Deploy" };

        var (first, error) = await Tools(new ConciergeTurn("c1", byPerson: true, remote: false)).CallToolAsync(ConciergeReleaseSetup.Tool, args.DeepClone().AsObject(), Ct);
        Assert.False(error, first);
        Assert.StartsWith("NOT DONE.", first);
        Assert.Contains("Set up this computer as a release computer for mac, for team MacOS Deploy", first);
        Assert.Empty(host.Calls);

        var (yes, _) = await Tools(new ConciergeTurn("c1", byPerson: true, remote: false)).CallToolAsync(ConciergeReleaseSetup.Tool, args.DeepClone().AsObject(), Ct);
        Assert.StartsWith("ok: MacOS Deploy is set up as a release computer for mac.", yes);
        Assert.Equal(AllSteps.Select(s => s.Replace(" 7", $" {teamId}", StringComparison.Ordinal)), host.Calls);
        Assert.Equal([(teamId.ToString(System.Globalization.CultureInfo.InvariantCulture), "mac")], check.Runs);

        // On Windows it is refused with why, and nothing is asked.
        var (windows, refused) = await Tools(new ConciergeTurn("c2", byPerson: true, remote: false), TargetOs.Windows).CallToolAsync(ConciergeReleaseSetup.Tool, args.DeepClone().AsObject(), Ct);
        Assert.True(refused);
        Assert.StartsWith("refused: this computer runs Windows", windows);
        // Over the Cloud Link, and in a turn the person did not start, it is refused.
        Assert.True((await Tools(new ConciergeTurn("c3", byPerson: true, remote: true)).CallToolAsync(ConciergeReleaseSetup.Tool, args.DeepClone().AsObject(), Ct)).IsError);
        Assert.True((await Tools(new ConciergeTurn("c4", byPerson: false, remote: false)).CallToolAsync(ConciergeReleaseSetup.Tool, args.DeepClone().AsObject(), Ct)).IsError);
        Assert.Single(check.Runs);
    }

    [Fact]
    public void TheCompanion_OffersItAsADestructiveToolWhoseOwnFirstCallShowsThePlan()
    {
        Assert.Equal(CompanionLevel.Destructive, CompanionTools.LevelOf(ConciergeReleaseSetup.Tool, []));
        Assert.Contains(ConciergeReleaseSetup.Tool, CompanionTools.SelfConfirming);
        var def = CompanionTools.Definitions(CompanionLevel.Destructive).OfType<JsonObject>().Single(d => d["name"]!.GetValue<string>() == ConciergeReleaseSetup.Tool);
        Assert.False(def["inputSchema"]!["properties"]!.AsObject().ContainsKey("confirm"));
        Assert.Contains("approval in the Yawble window", def["description"]!.GetValue<string>());
        Assert.DoesNotContain(CompanionTools.Definitions(CompanionLevel.Act).OfType<JsonObject>(), d => d["name"]!.GetValue<string>() == ConciergeReleaseSetup.Tool);
        Assert.Contains(ConciergeReleaseSetup.Tool, ConciergeTools.LocalOnly);
        Assert.Contains(ConciergeReleaseSetup.Tool, ConciergeTools.Acting);
        Assert.Contains("release_computer_setup", ConciergePrompt.Role);
    }
}
