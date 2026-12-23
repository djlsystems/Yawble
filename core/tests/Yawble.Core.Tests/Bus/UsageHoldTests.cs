using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Credentials;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Link;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// Rate and usage holds through the engine as production runs it (BusEngine, its store and sweep, the RPC routes), with a
/// manual clock and a scripted runner standing in for the agents: who a hold holds, how long an unknown reset waits, how a
/// hold ends (time, a person, the service's return, a run's end), and what stop and cancellation do to it.
/// </summary>
public class UsageHoldTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    private static RunResult Limited(string kind, DateTimeOffset? at, string reason = "the model's usage limit was reached")
    {
        var details = new Dictionary<string, object?> { [UsageLimitFields.Kind] = kind, [UsageLimitFields.ResetKnown] = at is not null };
        if (at is { } t) details[UsageLimitFields.RetryAfter] = t.ToString("O", CultureInfo.InvariantCulture);
        return new RunResult(false, reason, FailureClasses.Rate, details);
    }

    /// <summary>An engine with a manual clock; Alpha (its Manager on claude) and the members given; runs counted per member.</summary>
    private sealed class Bench : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(Now);
        public ScriptedRunner Runner { get; } = new();
        public ConcurrentDictionary<string, int> Runs { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ConcurrentDictionary<string, Func<int, RunContext, CancellationToken, Task<RunResult>>> Scripts { get; } = new(StringComparer.OrdinalIgnoreCase);
        public BusEngine Engine { get; private set; } = null!;
        public RpcDispatcher? Rpc { get; private set; }
        public long TeamId { get; private set; }

        public static async Task<Bench> StartAsync(bool rpc = false, params (string Team, string Name, string Cli)[] members)
        {
            var b = new Bench();
            b.Runner.Default = (run, ct) =>
            {
                var n = b.Runs.AddOrUpdate(run.Member.Qualified, 1, (_, v) => v + 1);
                return b.Scripts.TryGetValue(run.Member.Qualified, out var s) ? s(n, run, ct) : Task.FromResult(RunResult.Ok);
            };
            b.Engine = b.NewEngine();
            foreach (var team in members.Select(m => m.Team).Prepend("Alpha").Distinct()) await b.Engine.CreateTeamAsync(team, ct: Ct);
            foreach (var m in members) await b.Engine.AddMemberAsync(m.Team, m.Name, m.Cli, Ct);
            await b.Engine.StartAsync(Ct);
            if (rpc)
            {
                var terminals = new TerminalHub(new AppEvents());
                var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
                var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
                var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
                var ui = new UiRpc(b.Engine, new PolicyStore(b.Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                    new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, b.Engine), terminals, 16_384);
                b.Rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
            }
            b.TeamId = (await b.Engine.TeamsAsync(Ct)).Single(t => t.Name == "Alpha").Id;
            return b;
        }

        private BusEngine NewEngine()
        {
            var engine = new BusEngine(new BusStore(Db.ConnectionString, Clock), Runner, new BusOptions { SafetyPoll = TimeSpan.FromHours(1), IdleOffer = false });
            engine.TriggerClock = () => Clock.GetUtcNow();
            return engine;
        }

        /// <summary>The core stops and starts again on the same database.</summary>
        public async Task RestartAsync()
        {
            await Engine.DisposeAsync();
            Engine = NewEngine();
            await Engine.StartAsync(Ct);
        }

        public int RunsOf(string member) => Runs.GetValueOrDefault(member);

        public int Pending(string member)
        {
            using var s = Db.OpenStore();
            return s.Pending(member, started: false).Count;
        }

        public int Failed(string member)
        {
            using var s = Db.OpenStore();
            var m = s.AllMembers().Single(x => x.Qualified == member);
            return s.Runs().Count(r => r.MemberId == m.Id && r.State == "failed");
        }

        public async Task<IReadOnlyList<UsageHold>> Active() => await Engine.UsageHoldsAsync(false, Ct);

        public async Task<UsageHold> Latest() => (await Engine.UsageHoldsAsync(true, Ct)).MaxBy(h => h.FailedSeq)!;

        public async Task<JsonNode?> Call(string method, object? args = null) =>
            await Rpc!.DispatchAsync(method, args is null ? null : JsonSerializer.SerializeToNode(args)!.AsObject(), Ct);

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    // ------------------------------------------------------------------ scope

    [Fact]
    public async Task AUsageLimit_HoldsEveryMemberOnThatAccount_AcrossTeamsAndDeliverables_KeepsTheirWorkQueued_AndSurvivesARestart()
    {
        var retryAt = Now.AddMinutes(30);
        await using var b = await Bench.StartAsync(false, ("Alpha", "Ada", "claude"), ("Alpha", "Bob", "claude"), ("Alpha", "Cy", "codex"), ("Beta", "Dee", "claude"));
        b.Scripts["Alpha/Ada"] = (n, _, _) => Task.FromResult(n == 1 ? Limited(UsageLimitKinds.Usage, retryAt) : RunResult.Ok);

        await b.Engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        await Wait.UntilAsync(() => b.Failed("Alpha/Ada") == 1, "Ada's limited run ended");
        await b.Engine.PersonTellAsync("Alpha", "Bob", "review it", ct: Ct);
        await b.Engine.PersonTellAsync("Beta", "Dee", "another team's work", ct: Ct);
        await b.Engine.PersonTellAsync("Alpha", "Cy", "work on another account", ct: Ct);
        await Wait.UntilAsync(() => b.RunsOf("Alpha/Cy") == 1, "Cy (codex) runs: its account is not limited");
        await b.Engine.PumpPassAsync(Ct);

        var hold = Assert.Single(await b.Active());
        Assert.Equal("agent:claude/default", hold.Key);
        Assert.Equal(UsageLimitPolicy.AgentScope, hold.Scope);
        Assert.Equal(UsageLimitKinds.Usage, hold.Kind);
        Assert.True(hold.ResetKnown);
        Assert.Equal(retryAt, hold.Until);
        foreach (var held in new[] { "Alpha/Bob", "Beta/Dee", "Alpha/Manager" })
        {
            Assert.Equal(0, b.RunsOf(held));
            Assert.True(b.Pending(held) >= 1, held); // queued, not dropped (the Manager also has Cy's report waiting)
        }
        Assert.Equal(1, b.Pending("Alpha/Bob"));

        await b.RestartAsync();
        await b.Engine.PumpPassAsync(Ct);
        Assert.Equal(hold.FailedSeq, Assert.Single(await b.Active()).FailedSeq);
        Assert.Equal(0, b.RunsOf("Alpha/Bob"));

        b.Clock.Now = retryAt;
        await b.Engine.SweepTriggersAsync(b.Clock.Now, Ct);
        await Wait.UntilAsync(() => b.RunsOf("Alpha/Bob") == 1 && b.RunsOf("Beta/Dee") == 1 && b.RunsOf("Alpha/Manager") >= 1, "the held work starts at the reset");
        Assert.Empty(await b.Active());
        Assert.Equal("time", (await b.Latest()).EndedBy);
    }

    [Theory]
    [InlineData("agent:grok-unified/", "grok-unified")]
    [InlineData("agent:GROK-Unified/", "Grok-Unified")]
    public async Task AUsageHoldWaitingUnderTheOldGrokKey_HoldsMembersOnGrok_AndIsEndedByEitherKey(string oldKey, string oldAgent)
    {
        var retryAt = Now.AddMinutes(30);
        await using var b = await Bench.StartAsync(false, ("Alpha", "Ada", "grok"), ("Alpha", "Bob", "grok"));
        b.Scripts["Alpha/Ada"] = (n, _, _) => Task.FromResult(n == 1 ? Limited(UsageLimitKinds.Usage, retryAt) : RunResult.Ok);
        await b.Engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        await Wait.UntilAsync(() => b.Failed("Alpha/Ada") == 1, "Ada's limited run ended");
        var written = Assert.Single(await b.Active());
        Assert.StartsWith("agent:grok/", written.Key);
        var credential = written.Key["agent:grok/".Length..];

        // The log as an older version wrote it: the hold's key and agent under the old id.
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection(b.Db.ConnectionString))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "UPDATE messages SET payload = replace(replace(payload, $k, $o), $a, $n) WHERE payload LIKE '%usage%' OR payload LIKE '%agent:grok/%';";
            cmd.Parameters.AddWithValue("$k", "agent:grok/");
            cmd.Parameters.AddWithValue("$o", oldKey);
            cmd.Parameters.AddWithValue("$a", "\"agent\":\"grok\"");
            cmd.Parameters.AddWithValue("$n", $"\"agent\":\"{oldAgent}\"");
            cmd.ExecuteNonQuery();
        }
        await b.RestartAsync();

        var hold = Assert.Single(await b.Active());
        Assert.Equal("agent:grok/" + credential, hold.Key);
        Assert.Equal("grok", hold.Agent);
        Assert.True(hold.Holds("Alpha/Bob", "agent:grok/" + credential));
        Assert.True(hold.Holds("Alpha/Bob", oldKey + credential));

        await b.Engine.PersonTellAsync("Alpha", "Bob", "review it", ct: Ct);
        await b.Engine.PumpPassAsync(Ct);
        Assert.Equal(0, b.RunsOf("Alpha/Bob"));
        Assert.Equal(1, b.Pending("Alpha/Bob"));

        var resumed = await b.Engine.ResumeUsageHoldsAsync(oldKey + credential, null, "person", Ct);
        Assert.Single(resumed);
        Assert.Empty(await b.Active());
    }

    [Fact]
    public async Task AUsageHoldUnderTheOldGrokId_IsEndedByTheAgentName_WhicheverIdIsGiven()
    {
        await using var b = await Bench.StartAsync(true, ("Alpha", "Ada", "grok"));
        b.Scripts["Alpha/Ada"] = (n, _, _) => Task.FromResult(n == 1 ? Limited(UsageLimitKinds.Usage, Now.AddMinutes(30)) : RunResult.Ok);
        await b.Engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        await Wait.UntilAsync(() => b.Failed("Alpha/Ada") == 1, "Ada's limited run ended");
        Assert.Single(await b.Active());
        var resumed = (await b.Call("bus.usageHoldResume", new { agent = "Grok-Unified" }))!["resumed"]!.AsArray();
        Assert.Single(resumed);
        Assert.Empty(await b.Active());
    }

    [Fact]
    public async Task ARateLimit_HoldsOnlyThatMember_AndEndsWithItsNextRun()
    {
        var retryAt = Now.AddMinutes(10);
        await using var b = await Bench.StartAsync(false, ("Alpha", "Ada", "claude"), ("Alpha", "Bob", "claude"));
        b.Scripts["Alpha/Ada"] = (n, _, _) => Task.FromResult(n == 1 ? Limited(UsageLimitKinds.Rate, retryAt, "rate limited") : RunResult.Ok);

        var root = await b.Engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        await Wait.UntilAsync(() => b.Failed("Alpha/Ada") == 1, "Ada's limited run ended");
        await b.Engine.PersonTellAsync("Alpha", "Bob", "review it", ct: Ct);
        await Wait.UntilAsync(() => b.RunsOf("Alpha/Bob") == 1, "Bob, on the same account, is not held by a rate limit");
        await b.Engine.PersonTellAsync("Alpha", "Ada", "continue", root.Seq, Ct);
        await b.Engine.PumpPassAsync(Ct);
        Assert.Equal(1, b.RunsOf("Alpha/Ada"));
        var hold = Assert.Single(await b.Active());
        Assert.Equal("member:Alpha/Ada", hold.Key);

        b.Clock.Now = retryAt;
        await b.Engine.SweepTriggersAsync(b.Clock.Now, Ct);
        await Wait.UntilAsync(() => b.RunsOf("Alpha/Ada") == 2, "Ada's queued tell starts at the reset");
        await Wait.UntilAsync(async () => (await b.Latest()).EndedBy == "completed", "the run that ended ends the hold");
    }

    // ------------------------------------------------------------------ unknown resets

    [Fact]
    public async Task AnUnknownReset_Waits5Then15Then60MinutesThenTheAgentsWindow_AndAFinishedRunStartsAgain()
    {
        await using var b = await Bench.StartAsync(false, ("Alpha", "Ada", "codex"));
        var succeed = false;
        b.Scripts["Alpha/Ada"] = (_, _, _) => Task.FromResult(succeed ? RunResult.Ok : Limited(UsageLimitKinds.Usage, null));

        var expected = new[] { TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1), TimeSpan.FromHours(5), TimeSpan.FromHours(5) };
        for (var i = 0; i < expected.Length; i++)
        {
            await b.Engine.PersonTellAsync("Alpha", "Ada", $"try {i}", ct: Ct);
            await Wait.UntilAsync(() => b.Failed("Alpha/Ada") == i + 1, $"limit {i + 1}");
            var hold = await b.Latest();
            Assert.True(hold.Active);
            Assert.False(hold.ResetKnown);
            Assert.Equal(i, hold.Step);
            Assert.Equal(b.Clock.Now + expected[i], hold.Until);
            Assert.Equal("agent:codex/default", hold.Key);
            Assert.EndsWith($"(unknown-reset wait {i + 1})", hold.Reason);
            Assert.DoesNotContain("UTC", hold.Reason); // the instant is the hold's Until, not words in the reason
            b.Clock.Now = hold.Until!.Value.AddMinutes(10); // well after the wait: not an immediate repeat
        }

        // A run on the account that completes ends the run of limits: the next unknown reset starts at 5 minutes again.
        succeed = true;
        await b.Engine.PersonTellAsync("Alpha", "Ada", "works now", ct: Ct);
        await Wait.UntilAsync(() => b.RunsOf("Alpha/Ada") == expected.Length + 1 && b.Failed("Alpha/Ada") == expected.Length, "a run that completes");
        await Wait.UntilAsync(() => b.Engine.IsQuiescentAsync(Ct), "quiet");
        succeed = false;
        b.Clock.Now = b.Clock.Now.AddMinutes(1);
        await b.Engine.PersonTellAsync("Alpha", "Ada", "limited again", ct: Ct);
        await Wait.UntilAsync(() => b.Failed("Alpha/Ada") == expected.Length + 1, "a later limit");
        var fresh = await b.Latest();
        Assert.Equal(0, fresh.Step);
        Assert.Equal(b.Clock.Now.AddMinutes(5), fresh.Until);
    }

    [Fact]
    public async Task ALimitRightAfterTheWaitEnded_WaitsOneStepLonger()
    {
        await using var b = await Bench.StartAsync(false, ("Alpha", "Ada", "copilot"));
        b.Scripts["Alpha/Ada"] = (_, _, _) => Task.FromResult(Limited(UsageLimitKinds.Usage, null));

        await b.Engine.PersonTellAsync("Alpha", "Ada", "first", ct: Ct);
        await Wait.UntilAsync(() => b.Failed("Alpha/Ada") == 1, "the first limit");
        var first = await b.Latest();
        Assert.Equal(Now.AddMinutes(5), first.Until);

        b.Clock.Now = first.Until!.Value.AddSeconds(30); // the limit is back half a minute after the wait ended
        await b.Engine.PersonTellAsync("Alpha", "Ada", "again", ct: Ct);
        await Wait.UntilAsync(() => b.Failed("Alpha/Ada") == 2, "the second limit");
        var second = await b.Latest();
        Assert.Equal(2, second.Step); // 5 minutes was too short: 15 is skipped
        Assert.Equal(b.Clock.Now.AddHours(1), second.Until);
        Assert.Equal("superseded", (await b.Engine.UsageHoldsAsync(true, Ct)).Single(h => h.FailedSeq == first.FailedSeq).EndedBy);

        // Copilot's own window is an hour: past the ladder the wait stays an hour.
        Assert.Equal(TimeSpan.FromHours(1), UsageLimitPolicy.UnknownWait(3, "copilot"));
        Assert.Equal(TimeSpan.FromHours(2), UsageLimitPolicy.UnknownWait(9, "grok-unified"));
        Assert.Equal(TimeSpan.FromHours(5), UsageLimitPolicy.UnknownWait(3, "claude"));
    }

    // ------------------------------------------------------------------ Yawble Cloud's monthly limit

    private static RunResult MonthlyLimit() => SandboxAgentRunner.RateLimitedResult(
        new LaunchOutcome("run-1", RunEnd.Failed, null, null, []) { UsageUntimed = true, RateLimitKind = UsageLimitKinds.Monthly, RateLimitKnown = false });

    private static async Task<(Bench Bench, Message Root)> MonthlyAsync()
    {
        var b = await Bench.StartAsync(true, ("Alpha", "Ada", "yawble-agent"));
        b.Scripts["Alpha/Ada"] = (n, _, _) => Task.FromResult(n == 1 ? MonthlyLimit() : RunResult.Ok);
        var root = await b.Engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        await Wait.UntilAsync(() => b.Failed("Alpha/Ada") == 1, "Ada's run met the monthly limit");
        await b.Engine.PersonTellAsync("Alpha", "Ada", "continue", root.Seq, Ct);
        await b.Engine.PumpPassAsync(Ct);
        return (b, root);
    }

    [Fact]
    public async Task TheMonthlyLimit_IsUntimed_AsksOnce_AndEndsWhenTheCloudAcceptsCallsAgain()
    {
        var (b, root) = await MonthlyAsync();
        await using var _ = b;
        var hold = Assert.Single(await b.Active());
        Assert.Equal("agent:yawble-agent/default", hold.Key);
        Assert.Equal(UsageLimitKinds.Monthly, hold.Kind);
        Assert.Null(hold.Until);
        Assert.True(hold.ActionRequired);
        Assert.Equal(SandboxAgentRunner.MonthlyLimitReason, hold.Reason);

        // No time ends it: days later it still holds, and the person is asked once.
        b.Clock.Now = Now.AddDays(3);
        await b.Engine.SweepTriggersAsync(b.Clock.Now, Ct);
        await b.Engine.SweepTriggersAsync(b.Clock.Now, Ct);
        var question = Assert.Single(await b.Engine.OpenDecisionsAsync("Alpha", Ct));
        Assert.Contains("\"usageHoldKey\":\"agent:yawble-agent/default\"", question.Payload);
        Assert.Contains("monthly usage limit", question.Payload);
        await b.Engine.PumpPassAsync(Ct);
        Assert.Equal(1, b.RunsOf("Alpha/Ada"));
        Assert.Single(await b.Active());

        // "Leave it" keeps it waiting.
        var leave = JsonNode.Parse(question.Payload)!["options"]![1]!["reply"]!.GetValue<string>();
        await b.Engine.PersonAnswerAsync("Alpha", "Manager", leave, question.Seq, ct: Ct);
        await b.Engine.PumpPassAsync(Ct);
        Assert.Single(await b.Active());
        Assert.Equal(1, b.RunsOf("Alpha/Ada"));

        // The cloud accepts a call again (the model's own wiring): the hold ends and the queued work starts.
        var model = new YawbleAgentModel(CredentialService.FileFallback(Path.Combine(b.Db.Dir, "creds"), b.Db.ConnectionString))
        {
            CloudAvailableAgain = () => b.Engine.UsageAvailable(AgentClis.YawbleAgent),
        };
        model.NoteCloudRefusal("usage_limit", "the organization's monthly usage limit was reached");
        model.CloudCallOk();
        await Wait.UntilAsync(() => b.RunsOf("Alpha/Ada") == 2, "Ada's queued work starts");
        Assert.Equal("available", (await b.Latest()).EndedBy);

        // The Manager's resume for it is free: it does not count toward the cap.
        await b.Engine.SweepTriggersAsync(b.Clock.Now, Ct);
        using var s = b.Db.OpenStore();
        Assert.DoesNotContain(s.Deliverable(root.Seq), m => m.Payload.Contains($"\"{BusEngine.AutomaticResumeMarker}\":true")
            && !m.Payload.Contains("\"resetKnown\":true"));
    }

    [Fact]
    public async Task TheMonthlyLimit_APersonsResumeAnswer_EndsIt()
    {
        var (b, _) = await MonthlyAsync();
        await using var __ = b;
        await b.Engine.SweepTriggersAsync(b.Clock.Now, Ct);
        var question = Assert.Single(await b.Engine.OpenDecisionsAsync("Alpha", Ct));
        var resume = JsonNode.Parse(question.Payload)!["options"]![0]!["reply"]!.GetValue<string>();
        await b.Engine.PersonAnswerAsync("Alpha", "Manager", resume, question.Seq, ct: Ct);
        await Wait.UntilAsync(() => b.RunsOf("Alpha/Ada") == 2, "Ada's queued work starts");
        Assert.Empty(await b.Active());
        Assert.Equal("person", (await b.Latest()).EndedBy);
    }

    // ------------------------------------------------------------------ the RPCs and Health

    [Fact]
    public async Task TheRpcs_ListAndResumeHolds_WithExactParams()
    {
        var (b, _) = await MonthlyAsync();
        await using var __ = b;

        var listed = (await b.Call("bus.usageHolds", new { teamId = b.TeamId }))!.AsObject();
        Assert.Equal(new[] { "holds", "maxAutomaticResumes", "now" }, listed.Select(kv => kv.Key).Order());
        Assert.Equal(BusEngine.MaxAutomaticResumes, listed["maxAutomaticResumes"]!.GetValue<int>());
        var item = Assert.Single(listed["holds"]!.AsArray())!.AsObject();
        Assert.Equal(new[] { "actionRequired", "active", "agent", "credential", "deliverable", "endedBy", "evidence", "failedSeq", "key", "kind", "member",
            "reason", "resetKnown", "scope", "since", "step", "until" }, item.Select(kv => kv.Key).Order());
        Assert.Equal("Alpha/Ada", item["member"]!.GetValue<string>());
        Assert.Null(item["until"]);

        foreach (var bad in new object[] { new { }, new { key = "agent:yawble-agent/default", agent = "yawble-agent" }, new { key = " " } })
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => b.Call("bus.usageHoldResume", bad))).Code);
        Assert.Single(await b.Active());

        var resumed = (await b.Call("bus.usageHoldResume", new { key = "agent:yawble-agent/default" }))!.AsObject();
        Assert.Equal("Alpha/Ada", Assert.Single(resumed["resumed"]!.AsArray())!["member"]!.GetValue<string>());
        Assert.Empty((await b.Call("bus.usageHolds", new { teamId = b.TeamId }))!["holds"]!.AsArray());
        var all = Assert.Single((await b.Call("bus.usageHolds", new { all = true }))!["holds"]!.AsArray())!;
        Assert.Equal("person", all["endedBy"]!.GetValue<string>());
        Assert.Empty((await b.Call("bus.usageHoldResume", new { agent = "yawble-agent" }))!["resumed"]!.AsArray());
        await Wait.UntilAsync(() => b.RunsOf("Alpha/Ada") == 2, "Ada's queued work starts");
    }

    [Fact]
    public void TheRpcs_AreAllowedRemotely_ReadAndChangeAsTheyAre()
    {
        Assert.Null(RemoteAccess.Refusal("bus.usageHolds", null));
        Assert.Null(RemoteAccess.Refusal("bus.usageHoldResume", new JsonObject { ["key"] = "agent:claude/default" }));
        Assert.True(RemoteAccess.Reads("bus.usageHolds", null));
        Assert.False(RemoteAccess.Reads("bus.usageHoldResume", null));
        Assert.Null(RemoteAccess.Refusal("bus.usageHolds", null, RemoteAccess.Read));
        Assert.NotNull(RemoteAccess.Refusal("bus.usageHoldResume", new JsonObject { ["key"] = "k" }, RemoteAccess.Read));
        Assert.True(AuditLog.IsReadOnly("bus.usageHolds", new JsonObject { ["all"] = true }));
        Assert.False(AuditLog.IsReadOnly("bus.usageHoldResume", new JsonObject { ["key"] = "k" }));
    }

    [Fact]
    public void Health_SaysWhoWaitsAndUntilWhen()
    {
        var until = Now.AddHours(2);
        UsageHold Hold(string scope, string kind, DateTimeOffset? at, bool known, bool active = true) =>
            new(1, 2, "Alpha/Ada", scope == UsageLimitPolicy.AgentScope ? "agent:claude/default" : "member:Alpha/Ada", scope, "claude", "default", kind,
                at, known, at is null, 0, null, null, Now, active, active ? null : "time");

        var ok = DoctorService.UsageLimits([Hold(UsageLimitPolicy.AgentScope, UsageLimitKinds.Usage, until, true, active: false)], Now);
        Assert.Equal(DoctorStatus.Ok, ok.Status);
        Assert.Equal("usageLimits", ok.Id);

        var warn = DoctorService.UsageLimits([
            Hold(UsageLimitPolicy.AgentScope, UsageLimitKinds.Usage, until, false),
            Hold(UsageLimitPolicy.MemberScope, UsageLimitKinds.Rate, until, true),
            Hold(UsageLimitPolicy.AgentScope, UsageLimitKinds.Monthly, null, false),
        ], Now);
        Assert.Equal(DoctorStatus.Warn, warn.Status);
        // The detail names how long is left, never a clock time: the instants are in LimitWaits.
        Assert.Contains("every member on claude (default) waits for a usage limit for about 2 h more (the reset was not stated; the app's wait)", warn.Detail);
        Assert.Contains("Alpha/Ada waits for a rate limit for about 2 h more", warn.Detail);
        Assert.Contains("waits for Yawble Cloud's monthly usage limit until a person resumes it or the service accepts calls again", warn.Detail);
        Assert.DoesNotContain("UTC", warn.Detail);
        Assert.Equal([until, until, null], warn.LimitWaits!.Select(w => w.Until));
        Assert.Equal([false, true, false], warn.LimitWaits!.Select(w => w.ResetKnown));
    }

    // ------------------------------------------------------------------ stop and cancellation

    [Fact]
    public async Task AStoppedRun_IsNoLimit_AndLeavesAnotherAccountsHoldAsItWas()
    {
        var retryAt = Now.AddMinutes(30);
        await using var b = await Bench.StartAsync(false, ("Alpha", "Ada", "claude"), ("Alpha", "Cy", "codex"));
        b.Scripts["Alpha/Ada"] = (_, _, _) => Task.FromResult(Limited(UsageLimitKinds.Usage, retryAt));
        var started = new TaskCompletionSource();
        b.Scripts["Alpha/Cy"] = async (_, _, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return RunResult.Ok;
        };
        await b.Engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        await Wait.UntilAsync(() => b.Failed("Alpha/Ada") == 1, "Ada's limited run ended");
        var hold = Assert.Single(await b.Active());

        await b.Engine.PersonTellAsync("Alpha", "Cy", "long work", ct: Ct);
        await started.Task.WaitAsync(Ct);
        Assert.True(await b.Engine.StopMemberAsync("Alpha", "Cy", Ct));
        await Wait.UntilAsync(() => b.Failed("Alpha/Cy") == 1, "Cy's stopped run ended");

        var still = Assert.Single(await b.Active());
        Assert.Equal(hold, still);
    }

    [Fact]
    public async Task ARunCancelledByItsToolsToken_IsAFailure_NotALimit_AndTheHoldStays()
    {
        var retryAt = Now.AddMinutes(30);
        await using var b = await Bench.StartAsync(false, ("Alpha", "Ada", "claude"), ("Alpha", "Cy", "codex"));
        b.Scripts["Alpha/Ada"] = (_, _, _) => Task.FromResult(Limited(UsageLimitKinds.Usage, retryAt));
        b.Scripts["Alpha/Cy"] = (_, _, _) =>
        {
            using var tools = new CancellationTokenSource();
            tools.Cancel();
            tools.Token.ThrowIfCancellationRequested(); // a tool call's own token, not a stop
            return Task.FromResult(RunResult.Ok);
        };
        await b.Engine.PersonTellAsync("Alpha", "Ada", "build it", ct: Ct);
        await Wait.UntilAsync(() => b.Failed("Alpha/Ada") == 1, "Ada's limited run ended");
        var hold = Assert.Single(await b.Active());

        await b.Engine.PersonTellAsync("Alpha", "Cy", "work", ct: Ct);
        await Wait.UntilAsync(() => b.Failed("Alpha/Cy") == 1, "Cy's cancelled run ended");
        using (var s = b.Db.OpenStore())
        {
            var failed = s.RecentOfType(MessageTypes.Failed, 10).Single(m => m.Source == "Alpha/Cy");
            Assert.NotEqual(FailureClasses.Rate, JsonNode.Parse(failed.Payload)!["failureClass"]?.GetValue<string>());
        }
        Assert.Equal(hold, Assert.Single(await b.Active()));
    }
}
