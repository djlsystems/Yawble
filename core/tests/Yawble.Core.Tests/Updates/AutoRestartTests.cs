using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Ipc;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Updates;
using Xunit;

namespace Yawble.Core.Tests.Updates;

/// <summary>
/// Update automatically: the quiet-moment rules, the countdown and what cancels it, Not now, Restart now, the 24 hour
/// text, the development run and who may call what. Fakes only: a fake clock, a fake feed and signature check, and fake
/// answers for what is going on (no real run, viewer, restart or installer).
/// </summary>
public sealed class AutoRestartTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Base = UpdateService.ReleasesUrl + "/download/v2026.11.20.1/";
    private readonly TempDb _db = new();

    public void Dispose() => _db.Dispose();

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public void Add(TimeSpan by) => Now += by;
    }

    private sealed class Feed(ReleaseInfo latest, Dictionary<string, byte[]> files) : IReleaseFeed
    {
        public Task<ReleaseInfo?> LatestAsync(CancellationToken ct) => Task.FromResult<ReleaseInfo?>(latest);
        public Task<string> ReadTextAsync(string url, CancellationToken ct) => Task.FromResult(Encoding.UTF8.GetString(files[url]));
        public Task DownloadAsync(string url, string file, Action<long>? progress, CancellationToken ct) => File.WriteAllBytesAsync(file, files[url], ct);
    }

    private sealed class Check : IInstallerCheck
    {
        public string? Problem(string file) => null;
    }

    /// <summary>What is going on, as the tests set it.</summary>
    private sealed class Busy
    {
        public bool Agents, HostRuns, Viewers, Concierge, ScriptChat;
        public QuietSources Sources => new(_ => Task.FromResult(Agents), _ => Task.FromResult(HostRuns), () => Viewers, () => Concierge, () => ScriptChat);
    }

    private sealed class Rig
    {
        public required Clock Clock { get; init; }
        public required UpdateService Updates { get; init; }
        public required AutoRestart Auto { get; init; }
        public required Busy Busy { get; init; }
        public required List<string> Log { get; init; }
    }

    private async Task<Rig> ReadyAsync(bool canInstall = true, string? problem = null, bool readyUpdate = true, bool managed = false)
    {
        var name = "Yawble-Setup-2026.11.20.1-x64.exe";
        var bytes = Encoding.UTF8.GetBytes("a made-up installer");
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var files = new Dictionary<string, byte[]> { [Base + name] = bytes, [Base + "SHA256SUMS"] = Encoding.UTF8.GetBytes($"{hash}  {name}\n") };
        var release = new ReleaseInfo("2026.11.20.1", "v2026.11.20.1", UpdateService.ReleasesUrl + "/tag/v2026.11.20.1",
            [new ReleaseAsset(name, Base + name, bytes.Length), new ReleaseAsset("SHA256SUMS", Base + "SHA256SUMS", 100)]);
        var clock = new Clock();
        var log = new List<string>();
        var updates = new UpdateService(_db.Dir, _db.ConnectionString, "2026.11.12.1", new Feed(release, files), new Check(), canInstall, "x64",
            clock, log.Add, () => managed, installProblem: problem);
        if (readyUpdate) await updates.CheckAsync(download: true, Ct);
        var busy = new Busy();
        var auto = new AutoRestart(updates, _db.ConnectionString, clock, log.Add) { Sources = busy.Sources };
        return new Rig { Clock = clock, Updates = updates, Auto = auto, Busy = busy, Log = log };
    }

    private static string Phase(AutoRestart a) => a.Status()["phase"]!.GetValue<string>();

    private static string[] Waiting(AutoRestart a) =>
        a.Status()["waitingFor"]!.AsArray().Select(n => n!["id"]!.GetValue<string>()).ToArray();

    /// <summary>Ten quiet minutes after the window was last used (it is used when the core starts).</summary>
    private static void Quiet(Rig r) => r.Clock.Add(AutoRestart.QuietFor + TimeSpan.FromSeconds(1));

    private async Task<Rig> OnAsync()
    {
        var r = await ReadyAsync();
        r.Auto.Set(true);
        Quiet(r);
        return r;
    }

    [Fact]
    public async Task TheSetting_IsOffByDefault_AndNothingHappensWhileOff()
    {
        var r = await ReadyAsync();
        var s = r.Auto.Status();
        Assert.False(s["on"]!.GetValue<bool>());
        Assert.Equal("off", Phase(r.Auto));
        Quiet(r);
        await r.Auto.TickAsync(Ct);
        Assert.Equal("off", Phase(r.Auto));
        Assert.Null(r.Auto.Status()["countdown"]);
    }

    [Fact]
    public async Task OnAndAQuietMoment_StartsATwoMinuteCountdown()
    {
        var r = await OnAsync();
        await r.Auto.TickAsync(Ct);
        var s = r.Auto.Status();
        Assert.Equal("countdown", s["phase"]!.GetValue<string>());
        Assert.Equal(120, s["countdown"]!["secondsLeft"]!.GetValue<int>());
        Assert.Contains(r.Log, l => l.Contains("a quiet moment; restarting to update"));
    }

    [Theory]
    [InlineData("agents")]
    [InlineData("hostRuns")]
    [InlineData("viewers")]
    [InlineData("concierge")]
    [InlineData("scriptChat")]
    public async Task EachBlocker_KeepsItWaiting_AndNothingIsHeld(string blocker)
    {
        var r = await OnAsync();
        switch (blocker)
        {
            case "agents": r.Busy.Agents = true; break;
            case "hostRuns": r.Busy.HostRuns = true; break;
            case "viewers": r.Busy.Viewers = true; break;
            case "concierge": r.Busy.Concierge = true; break;
            case "scriptChat": r.Busy.ScriptChat = true; break;
        }
        await r.Auto.TickAsync(Ct);
        Assert.Equal("waiting", Phase(r.Auto));
        Assert.Equal([blocker], Waiting(r.Auto));
        Assert.Null(r.Auto.Status()["countdown"]);

        // The blocker ends: the next check (a minute on) is quiet.
        r.Busy.Agents = r.Busy.HostRuns = r.Busy.Viewers = r.Busy.Concierge = r.Busy.ScriptChat = false;
        r.Clock.Add(AutoRestart.Recheck);
        await r.Auto.TickAsync(Ct);
        Assert.Equal("countdown", Phase(r.Auto));
    }

    [Fact]
    public async Task OtherSessionsTheWindowReports_BlockToo()
    {
        var r = await OnAsync();
        r.Auto.WindowInput(otherSessions: 1);
        Quiet(r);
        await r.Auto.TickAsync(Ct);
        Assert.Equal(["viewers"], Waiting(r.Auto));
        r.Auto.WindowInput(otherSessions: 0);
        Quiet(r);
        await r.Auto.TickAsync(Ct);
        Assert.Equal("countdown", Phase(r.Auto));
    }

    [Fact]
    public async Task WindowInputInTheLastTenMinutes_Blocks_AndTenQuietMinutesFree()
    {
        var r = await OnAsync();
        r.Auto.WindowInput(null);
        r.Clock.Add(TimeSpan.FromMinutes(9));
        await r.Auto.TickAsync(Ct);
        Assert.Equal(["windowInput"], Waiting(r.Auto));
        r.Clock.Add(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        await r.Auto.TickAsync(Ct);
        Assert.Equal("countdown", Phase(r.Auto));
    }

    [Fact]
    public async Task TheCountdown_IsCancelledByInput_AndTheWindowCountsAsUsedAgain()
    {
        var r = await OnAsync();
        await r.Auto.TickAsync(Ct);
        r.Clock.Add(TimeSpan.FromSeconds(30));
        var s = r.Auto.WindowInput(null);
        Assert.Equal("waiting", s["phase"]!.GetValue<string>());
        Assert.Null(s["countdown"]);
        Assert.Contains(r.Log, l => l.Contains("cancelled: the window was used"));
        // Past the old end nothing restarts, and the next try waits for ten quiet minutes.
        r.Clock.Add(TimeSpan.FromMinutes(3));
        await r.Auto.TickAsync(Ct);
        Assert.Equal("waiting", Phase(r.Auto));
        Assert.Equal(["windowInput"], Waiting(r.Auto));
    }

    [Fact]
    public async Task TheCountdownEnd_IsDue_WhenStillQuiet_AndWaitingWhenARunStartedMeanwhile()
    {
        var r = await OnAsync();
        await r.Auto.TickAsync(Ct);
        r.Clock.Add(TimeSpan.FromSeconds(119));
        await r.Auto.TickAsync(Ct);
        Assert.Equal("countdown", Phase(r.Auto));
        r.Clock.Add(TimeSpan.FromSeconds(2));
        Assert.True(r.Auto.NeedsLook());
        await r.Auto.TickAsync(Ct);
        Assert.Equal("due", Phase(r.Auto));

        var other = await OnAsync2();
        await other.Auto.TickAsync(Ct);
        other.Busy.Agents = true;
        other.Clock.Add(AutoRestart.Countdown + TimeSpan.FromSeconds(1));
        await other.Auto.TickAsync(Ct);
        Assert.Equal("waiting", Phase(other.Auto));
        Assert.Equal(["agents"], Waiting(other.Auto));
    }

    // A second rig over the same data folder: its own clock, answers and countdown.
    private Task<Rig> OnAsync2() => OnAsync();

    [Fact]
    public async Task NotNow_SkipsThisMoment_AndTheNextTryIsAnHourLater()
    {
        var r = await OnAsync();
        await r.Auto.TickAsync(Ct);
        var s = r.Auto.NotNow();
        Assert.Equal("waiting", s["phase"]!.GetValue<string>());
        Assert.NotNull(s["notNowUntil"]);
        r.Clock.Add(TimeSpan.FromMinutes(59));
        await r.Auto.TickAsync(Ct); // quiet, but it stays skipped
        Assert.Equal("waiting", Phase(r.Auto));
        Assert.Equal(["notNow"], Waiting(r.Auto));
        r.Clock.Add(TimeSpan.FromMinutes(1) + TimeSpan.FromSeconds(1));
        await r.Auto.TickAsync(Ct);
        Assert.Equal("countdown", Phase(r.Auto));
    }

    [Fact]
    public async Task RestartNow_IsDueAtOnce_EvenWhileBusy_AndBeginRecordsIt()
    {
        var r = await OnAsync();
        r.Busy.Agents = true;
        await r.Auto.TickAsync(Ct);
        Assert.Equal("waiting", Phase(r.Auto));
        Assert.Equal("due", r.Auto.RestartNow()["phase"]!.GetValue<string>());
        var begun = r.Auto.Begin();
        Assert.Equal("2026.11.20.1", begun["version"]!.GetValue<string>());
        Assert.Equal("restarting", Phase(r.Auto));
        Assert.Contains(r.Log, l => l.Contains("restarting to update to 2026.11.20.1 by itself"));
        // A second window cannot take it again.
        Assert.Equal("unavailable", Assert.Throws<RpcException>(() => r.Auto.Begin()).Code);
    }

    [Fact]
    public async Task BeginWithoutADueRestart_IsRefused()
    {
        var r = await OnAsync();
        Assert.Equal("unavailable", Assert.Throws<RpcException>(() => r.Auto.Begin()).Code);
    }

    [Fact]
    public async Task AfterTheRestart_TheUpdatedItselfLineIsOffered_OnceUntilDismissed()
    {
        var r = await OnAsync();
        r.Auto.RestartNow();
        r.Auto.Begin();
        Assert.Null(r.Auto.Status()["updatedItself"]); // still the old version
        // The app restarted: the same data, now running the new version.
        var after = new AutoRestart(new UpdateService(_db.Dir, _db.ConnectionString, "2026.11.20.1", new Feed(new ReleaseInfo("2026.11.20.1", "v", "u", []), []), new Check(), true, "x64", r.Clock),
            _db.ConnectionString, r.Clock);
        var line = after.Status()["updatedItself"]!;
        Assert.Equal("2026.11.20.1", line["version"]!.GetValue<string>());
        Assert.NotNull(line["at"]);
        Assert.NotNull(after.Status()["updatedItself"]); // kept until the window says it showed it
        Assert.Null(after.DismissUpdatedItself()["updatedItself"]);
    }

    [Fact]
    public async Task WithoutAQuietMomentFor24Hours_TheBannerTextIsOffered()
    {
        var r = await OnAsync();
        r.Busy.Agents = true;
        await r.Auto.TickAsync(Ct);
        r.Clock.Add(TimeSpan.FromHours(23));
        await r.Auto.TickAsync(Ct);
        Assert.False(r.Auto.Status()["longWait"]!.GetValue<bool>());
        r.Clock.Add(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        await r.Auto.TickAsync(Ct);
        var s = r.Auto.Status();
        Assert.True(s["longWait"]!.GetValue<bool>());
        Assert.Equal("Waiting for a quiet moment to restart (agents have been busy)", s["longWaitText"]!.GetValue<string>());
        Assert.Equal("waiting", s["phase"]!.GetValue<string>()); // still waiting, still not held
    }

    [Fact]
    public async Task NothingHappens_WithoutAReadyUpdate()
    {
        var r = await ReadyAsync(readyUpdate: false);
        r.Auto.Set(true);
        Quiet(r);
        await r.Auto.TickAsync(Ct);
        Assert.Equal("idle", Phase(r.Auto));
        Assert.Equal("unavailable", Assert.Throws<RpcException>(() => r.Auto.RestartNow()).Code);
    }

    [Fact]
    public async Task DevelopmentRun_RefusesTheSetting_AndNeverActs()
    {
        var r = await ReadyAsync(canInstall: false, problem: UpdateService.DevRunProblem, readyUpdate: false);
        var e = Assert.Throws<RpcException>(() => r.Auto.Set(true));
        Assert.Contains("development run", e.Message);
        Quiet(r);
        await r.Auto.TickAsync(Ct);
        var s = r.Auto.Status();
        Assert.False(s["effective"]!.GetValue<bool>());
        Assert.Equal(UpdateService.DevRunProblem, s["disabledReason"]!.GetValue<string>());
        Assert.Equal("off", s["phase"]!.GetValue<string>());
    }

    [Fact]
    public async Task WithAutomaticChecksOff_TheSettingIsKept_ButHasNoEffect()
    {
        var r = await ReadyAsync();
        r.Auto.Set(true);
        r.Updates.SetAuto(false);
        Quiet(r);
        await r.Auto.TickAsync(Ct);
        var s = r.Auto.Status();
        Assert.True(s["on"]!.GetValue<bool>());
        Assert.False(s["effective"]!.GetValue<bool>());
        Assert.Contains("Check for updates automatically is off", s["disabledReason"]!.GetValue<string>());
        Assert.Equal("off", s["phase"]!.GetValue<string>());
        r.Updates.SetAuto(true);
        await r.Auto.TickAsync(Ct);
        Assert.Equal("countdown", Phase(r.Auto));
    }

    [Fact]
    public async Task ManagedUpdates_RefuseTheSetting()
    {
        var r = await ReadyAsync(managed: true, readyUpdate: false);
        Assert.Contains("managed", Assert.Throws<RpcException>(() => r.Auto.Set(true)).Message);
    }

    [Fact]
    public async Task TurningItOff_StopsACountdown()
    {
        var r = await OnAsync();
        await r.Auto.TickAsync(Ct);
        Assert.Equal("countdown", Phase(r.Auto));
        r.Auto.Set(false);
        await r.Auto.TickAsync(Ct);
        Assert.Equal("off", Phase(r.Auto));
    }

    [Fact]
    public async Task ARestartTheWindowNeverMade_IsTriedAgainAfterTheGrace()
    {
        var r = await OnAsync();
        r.Auto.RestartNow();
        r.Auto.Begin();
        await r.Auto.TickAsync(Ct);
        Assert.Equal("restarting", Phase(r.Auto));
        r.Clock.Add(AutoRestart.RestartingGrace + TimeSpan.FromSeconds(1));
        await r.Auto.TickAsync(Ct);
        Assert.Equal("countdown", Phase(r.Auto));
    }

    [Fact]
    public async Task OnlyTheAppsOwnWindowDrivesIt_AViewerReadsTheSettingOnly()
    {
        var r = await OnAsync();
        var rpc = new UpdateRpc(r.Updates, r.Auto);
        var cloud = new Actor(Actor.Cloud, "someone@example.com");
        using (Actor.Use(cloud))
        {
            Assert.NotNull(await rpc.DispatchAsync("updates.autoStatus", null, Ct));
            foreach (var m in new[] { "updates.setAutoRestart", "updates.windowInput", "updates.autoNotNow", "updates.autoRestartNow", "updates.autoBegin", "updates.autoDismiss" })
                Assert.Equal("forbidden", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync(m, new JsonObject { ["on"] = false }, Ct))).Code);
        }
        using (Actor.Use(new Actor(Actor.App, "person")))
        {
            var on = (JsonObject)(await rpc.DispatchAsync("updates.setAutoRestart", new JsonObject { ["on"] = false }, Ct))!;
            Assert.False(on["on"]!.GetValue<bool>());
            Assert.Equal("bad_params", (await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync("updates.setAutoRestart", null, Ct))).Code);
            var input = (JsonObject)(await rpc.DispatchAsync("updates.windowInput", new JsonObject { ["otherSessions"] = 2 }, Ct))!;
            Assert.True(input.ContainsKey("phase"));
        }
    }

    [Fact]
    public async Task WithoutTheAutoRestart_TheCallsAreUnknown()
    {
        var r = await ReadyAsync();
        var e = await Assert.ThrowsAsync<RpcException>(() => new UpdateRpc(r.Updates).DispatchAsync("updates.autoStatus", null, Ct));
        Assert.Equal("unknown_method", e.Code);
    }
}
