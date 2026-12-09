using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// The kernel memory watchdog: states from the paged pool's share of RAM against the policy's thresholds, one log line per
/// change, Needs You (warn once per core process, hold with Run anyway), Run anyway until the pool falls below hold, a
/// null source, the two policy keys, ops.kernelMemory's shape, the doctor's check and system_status's line. A fake source
/// only: no real counter is read and no program is started.
/// </summary>
public class KernelMemoryWatchdogTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const long Mb = 1024 * 1024;
    private const long Ram = 16_384 * Mb; // 16 GB
    private static readonly DateTimeOffset Start = new(2026, 12, 9, 10, 0, 0, TimeSpan.Zero);

    private sealed class FakeSource : IKernelPoolSource
    {
        public KernelPoolSample? Next;
        public int Reads;

        public KernelPoolSample? Read() { Reads++; return Next; }

        /// <summary>The paged pool at this percent of 16 GB (rounded up to the byte), up 3 days 4 hours.</summary>
        public FakeSource At(int percent, long? fmfn = null)
        {
            Next = new KernelPoolSample((Ram * percent + 99) / 100, fmfn, Ram, TimeSpan.FromHours(76));
            return this;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Rig
    {
        public readonly FakeSource Source = new();
        public readonly List<string> Log = [];
        public readonly List<KernelMemoryStatus> Changes = [];
        public readonly Clock Clock = new();
        public AppPolicy App = GlobalPolicy.Default.App;
        public readonly KernelMemoryWatchdog Dog;

        public Rig()
        {
            Dog = new KernelMemoryWatchdog(Source, () => App, Log.Add, Clock);
            Dog.StateChanged += Changes.Add;
        }

        public KernelMemoryStatus At(int percent)
        {
            Clock.Now += TimeSpan.FromMinutes(1);
            Source.At(percent);
            return Dog.Sample();
        }
    }

    // ------------------------------------------------------------------ states

    [Theory]
    [InlineData(0, KernelMemoryState.Ok)]
    [InlineData(24, KernelMemoryState.Ok)]
    [InlineData(25, KernelMemoryState.Warn)]
    [InlineData(39, KernelMemoryState.Warn)]
    [InlineData(40, KernelMemoryState.Hold)]
    [InlineData(95, KernelMemoryState.Hold)]
    public void EachThresholdCrossing_GivesTheRightState(int percent, string state)
    {
        var rig = new Rig();
        var s = rig.At(percent);
        Assert.Equal(state, s.State);
        Assert.Equal(percent, s.PercentOfRam);
        Assert.Equal(16_384L * percent / 100, s.PagedPoolMb);
        Assert.Equal(25, s.WarnPercent);
        Assert.Equal(40, s.HoldPercent);
        Assert.Equal(76 * 3600L, s.UptimeSeconds);
        Assert.Equal(state == KernelMemoryState.Hold, rig.Dog.Holds);
        Assert.Equal(s, rig.Dog.Current);
    }

    [Fact]
    public void TheThresholds_AreReadFromThePolicyAtEachSample()
    {
        var rig = new Rig();
        Assert.Equal(KernelMemoryState.Ok, rig.At(20).State);
        rig.App = rig.App with { KernelPoolWarnPercent = 10, KernelPoolHoldPercent = 20 };
        var s = rig.At(20);
        Assert.Equal(KernelMemoryState.Hold, s.State);
        Assert.Equal((10, 20), (s.WarnPercent, s.HoldPercent));
    }

    [Fact]
    public void AnUnreadablePolicy_UsesTheDefaults()
    {
        var log = new List<string>();
        var dog = new KernelMemoryWatchdog(new FakeSource().At(30), () => throw new InvalidOperationException("locked"), log.Add);
        var s = dog.Sample();
        Assert.Equal(KernelMemoryState.Warn, s.State);
        Assert.Equal((25, 40), (s.WarnPercent, s.HoldPercent));
    }

    [Fact]
    public void OneLogLine_PerStateChange_NeverPerSample()
    {
        var rig = new Rig();
        rig.At(10);
        rig.At(11);
        rig.At(12);
        Assert.Single(rig.Log);
        Assert.StartsWith("kernel memory: not-applicable -> ok", rig.Log[0]);
        rig.At(30);
        rig.At(31);
        rig.At(32);
        Assert.Equal(2, rig.Log.Count);
        Assert.StartsWith("kernel memory: ok -> warn: paged pool 4.7 GB (30% of RAM; warn at 25%, hold at 40%)", rig.Log[1]);
        rig.At(45);
        rig.At(46);
        Assert.Equal(3, rig.Log.Count);
        Assert.StartsWith("kernel memory: warn -> hold", rig.Log[2]);
        Assert.Equal([KernelMemoryState.Ok, KernelMemoryState.Warn, KernelMemoryState.Hold], rig.Changes.Select(c => c.State));
    }

    // ------------------------------------------------------------------ Needs You

    [Fact]
    public void Warn_RaisesNeedsYouOncePerBoot_EvenWarnOkWarn()
    {
        var rig = new Rig();
        rig.At(30);
        var first = Assert.Single(rig.Dog.NeedsYou());
        Assert.Equal(KernelMemoryWatchdog.WarnKind, first.Kind);
        Assert.False(first.RunAnyway);
        Assert.Equal("The kernel paged pool is 4.7 GB (30% of RAM) after 3 d 4 h up; a reboot clears it", first.Title);
        rig.At(31);
        Assert.Equal(first, Assert.Single(rig.Dog.NeedsYou())); // not raised again per sample
        rig.At(10);
        Assert.Empty(rig.Dog.NeedsYou());
        rig.At(30);
        Assert.Empty(rig.Dog.NeedsYou()); // once per core process
        Assert.Equal(3, rig.Log.Count);    // still one line per change
    }

    [Fact]
    public void Hold_RaisesAnItemWithRunAnyway_AndRunAnywayTakesItAway()
    {
        var rig = new Rig();
        rig.At(45);
        var item = Assert.Single(rig.Dog.NeedsYou());
        Assert.Equal(KernelMemoryWatchdog.HoldKind, item.Kind);
        Assert.True(item.RunAnyway);
        Assert.Equal("held: the kernel paged pool is 7.1 GB (45% of RAM, hold at 40%); a reboot clears it, or Run anyway in Needs You", item.Title);
        rig.At(46);
        Assert.Equal(item, Assert.Single(rig.Dog.NeedsYou()));
        rig.Dog.Override();
        Assert.Empty(rig.Dog.NeedsYou());
    }

    // ------------------------------------------------------------------ Run anyway

    [Fact]
    public void Override_HoldsUntilThePoolFallsBelowHold_ThenClears()
    {
        var rig = new Rig();
        rig.At(45);
        Assert.True(rig.Dog.Holds);
        Assert.Equal(new KernelMemoryHold(7372, 45, 40), rig.Dog.HoldReason);
        var changesBefore = rig.Changes.Count;

        var s = rig.Dog.Override();
        Assert.True(s.OverrideActive);
        Assert.Equal(KernelMemoryState.Hold, s.State);
        Assert.False(rig.Dog.Holds);
        Assert.Null(rig.Dog.HoldReason);
        Assert.Equal(changesBefore + 1, rig.Changes.Count);

        // Still at or above hold: Run anyway stays on.
        Assert.True(rig.At(50).OverrideActive);
        Assert.True(rig.At(40).OverrideActive);
        Assert.False(rig.Dog.Holds);

        // Below hold: it clears, and a new hold holds again.
        var below = rig.At(39);
        Assert.Equal(KernelMemoryState.Warn, below.State);
        Assert.False(below.OverrideActive);
        var again = rig.At(41);
        Assert.False(again.OverrideActive);
        Assert.True(rig.Dog.Holds);
        Assert.Single(rig.Dog.NeedsYou(), n => n.Kind == KernelMemoryWatchdog.HoldKind);
    }

    [Fact]
    public void Override_OutsideAHold_DoesNothing()
    {
        var rig = new Rig();
        rig.At(30);
        var s = rig.Dog.Override();
        Assert.False(s.OverrideActive);
        rig.At(45);
        Assert.True(rig.Dog.Holds);
    }

    [Fact]
    public void ARestartedCore_ForgetsRunAnyway()
    {
        var rig = new Rig();
        rig.At(45);
        rig.Dog.Override();
        var next = new KernelMemoryWatchdog(new FakeSource().At(45), () => GlobalPolicy.Default.App);
        next.Sample();
        Assert.True(next.Holds);
    }

    // ------------------------------------------------------------------ not applicable

    [Fact]
    public void ANullSource_IsNotApplicable_AndNothingElseChanges()
    {
        var rig = new Rig();
        Assert.Equal(KernelMemoryState.NotApplicable, rig.Dog.Current.State);
        var s = rig.Dog.Sample();
        rig.Dog.Sample();
        Assert.Equal(new KernelMemoryStatus(KernelMemoryState.NotApplicable, 0, null, 0, 0, 25, 40, false), s);
        Assert.False(rig.Dog.Holds);
        Assert.Null(rig.Dog.HoldReason);
        Assert.Empty(rig.Log);
        Assert.Empty(rig.Changes);
        Assert.Empty(rig.Dog.NeedsYou());
        Assert.False(rig.Dog.Override().OverrideActive);
        Assert.Equal(2, rig.Source.Reads);
        Assert.Null(NotApplicableKernelPoolSource.Instance.Read());
    }

    [Fact]
    public void ASourceThatStopsReading_GoesNotApplicable_AndReleasesAHold()
    {
        var rig = new Rig();
        rig.At(45);
        rig.Source.Next = null;
        var s = rig.Dog.Sample();
        Assert.Equal(KernelMemoryState.NotApplicable, s.State);
        Assert.False(rig.Dog.Holds);
        Assert.Empty(rig.Dog.NeedsYou());
        Assert.Equal("kernel memory: hold -> not-applicable", rig.Log[^1]);
    }

    // ------------------------------------------------------------------ policy

    [Fact]
    public void Policy_Defaults_Are25And40_AndAreNotWritten()
    {
        var d = GlobalPolicy.Default;
        Assert.Equal((25, 40), (d.App.KernelPoolWarn, d.App.KernelPoolHold));
        Assert.Empty(PolicyMerger.CheckGlobal(d));
        var json = d.ToJson();
        Assert.False(json["app"]!.AsObject().ContainsKey("kernelPoolWarnPercent"));
        Assert.False(json["app"]!.AsObject().ContainsKey("kernelPoolHoldPercent"));
    }

    [Fact]
    public void Policy_ReadsAndWritesBothKeys()
    {
        var json = GlobalPolicy.Default.ToJson();
        json["app"]!["kernelPoolWarnPercent"] = 30;
        json["app"]!["kernelPoolHoldPercent"] = 50;
        var p = GlobalPolicy.Parse(json.ToJsonString());
        Assert.Equal((30, 50), (p.App.KernelPoolWarn, p.App.KernelPoolHold));
        Assert.Empty(PolicyMerger.CheckGlobal(p));
        var back = p.ToJson()["app"]!;
        Assert.Equal(30, back["kernelPoolWarnPercent"]!.GetValue<int>());
        Assert.Equal(50, back["kernelPoolHoldPercent"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(40, 40, "global app.kernelPoolWarnPercent must be below app.kernelPoolHoldPercent")]
    [InlineData(50, 40, "global app.kernelPoolWarnPercent must be below app.kernelPoolHoldPercent")]
    [InlineData(4, 40, "global app.kernelPoolWarnPercent must be 5..95")]
    [InlineData(25, 96, "global app.kernelPoolHoldPercent must be 5..95")]
    [InlineData(null, 20, "global app.kernelPoolWarnPercent must be below app.kernelPoolHoldPercent")] // default warn 25
    [InlineData(45, null, "global app.kernelPoolWarnPercent must be below app.kernelPoolHoldPercent")] // default hold 40
    public void Policy_RefusesWarnAtOrAboveHold_AndOutOfRange(int? warn, int? hold, string error)
    {
        var g = GlobalPolicy.Default with { App = GlobalPolicy.Default.App with { KernelPoolWarnPercent = warn, KernelPoolHoldPercent = hold } };
        Assert.Equal([error], PolicyMerger.CheckGlobal(g));
    }

    [Theory]
    [InlineData(5, 95)]
    [InlineData(94, 95)]
    [InlineData(5, 6)]
    public void Policy_AcceptsTheEdges(int warn, int hold)
    {
        var g = GlobalPolicy.Default with { App = GlobalPolicy.Default.App with { KernelPoolWarnPercent = warn, KernelPoolHoldPercent = hold } };
        Assert.Empty(PolicyMerger.CheckGlobal(g));
    }

    [Fact]
    public void Policy_ANonIntegerKey_IsRefusedWhenParsed()
    {
        var json = GlobalPolicy.Default.ToJson();
        json["app"]!["kernelPoolWarnPercent"] = "high";
        var e = Assert.Throws<PolicyException>(() => GlobalPolicy.Parse(json.ToJsonString()));
        Assert.Contains("global: app.kernelPoolWarnPercent must be an integer", e.Errors);
    }

    [Fact]
    public void Policy_SaveGlobal_RefusesWarnAtOrAboveHold()
    {
        using var db = new TempDb();
        var store = new PolicyStore(db.ConnectionString);
        var bad = GlobalPolicy.Default with { App = GlobalPolicy.Default.App with { KernelPoolWarnPercent = 40, KernelPoolHoldPercent = 30 } };
        var e = Assert.Throws<PolicyException>(() => store.SaveGlobal(bad));
        Assert.Contains("global app.kernelPoolWarnPercent must be below app.kernelPoolHoldPercent", e.Errors);
    }

    // ------------------------------------------------------------------ ops.kernelMemory

    [Fact]
    public async Task OpsKernelMemory_HasTheContractShape_AndOverrideAnswersTheSameObject()
    {
        var rig = new Rig();
        rig.Source.At(45, fmfn: 2048 * Mb);
        rig.Dog.Sample();
        var rpc = new KernelMemoryRpc(rig.Dog);

        var o = (JsonObject)(await rpc.DispatchAsync("ops.kernelMemory", null, Ct))!;
        Assert.Equal(["state", "pagedPoolMb", "fmfnMb", "percentOfRam", "uptimeSeconds", "warnPercent", "holdPercent", "override"], o.Select(kv => kv.Key));
        Assert.Equal("hold", o["state"]!.GetValue<string>());
        Assert.Equal(7372, o["pagedPoolMb"]!.GetValue<long>());
        Assert.Equal(2048, o["fmfnMb"]!.GetValue<long>());
        Assert.Equal(45, o["percentOfRam"]!.GetValue<int>());
        Assert.Equal(76 * 3600L, o["uptimeSeconds"]!.GetValue<long>());
        Assert.Equal(25, o["warnPercent"]!.GetValue<int>());
        Assert.Equal(40, o["holdPercent"]!.GetValue<int>());
        Assert.False(o["override"]!.GetValue<bool>());

        var after = (JsonObject)(await rpc.DispatchAsync("ops.kernelMemoryOverride", null, Ct))!;
        Assert.Equal(o.Select(kv => kv.Key), after.Select(kv => kv.Key));
        Assert.True(after["override"]!.GetValue<bool>());
        Assert.False(rig.Dog.Holds);
    }

    [Fact]
    public async Task OpsKernelMemory_NotApplicable_HasANullFmfn_AndTheExactStateString()
    {
        var rpc = new KernelMemoryRpc(new Rig().Dog);
        var o = (JsonObject)(await rpc.DispatchAsync("ops.kernelMemory", null, Ct))!;
        Assert.Equal("not-applicable", o["state"]!.GetValue<string>());
        Assert.True(o.ContainsKey("fmfnMb"));
        Assert.Null(o["fmfnMb"]);
    }

    [Fact]
    public async Task OpsKernelMemory_ReachesTheWatchdog_ThroughTheDispatcher()
    {
        var rig = new Rig();
        rig.At(30);
        var dispatcher = new Ipc.RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], kernelMemory: new KernelMemoryRpc(rig.Dog));
        var o = (JsonObject)(await dispatcher.DispatchAsync("ops.kernelMemory", null, Ct))!;
        Assert.Equal("warn", o["state"]!.GetValue<string>());
        Assert.True(Yawble.Core.Provenance.AuditLog.IsReadOnly("ops.kernelMemory", null));
        Assert.False(Yawble.Core.Provenance.AuditLog.IsReadOnly("ops.kernelMemoryOverride", null));
        Assert.True(Yawble.Core.Link.RemoteAccess.Reads("ops.kernelMemory", null));
        Assert.False(Yawble.Core.Link.RemoteAccess.Reads("ops.kernelMemoryOverride", null));
    }

    [Fact]
    public void TheHoldReason_HasItsTextAndWireShape()
    {
        var h = new KernelMemoryHold(10_240, 42, 40);
        Assert.Equal("held: the kernel paged pool is 10 GB (42% of RAM, hold at 40%); a reboot clears it, or Run anyway in Needs You", h.Text);
        Assert.Equal("""{"pagedPoolMb":10240,"percentOfRam":42,"holdPercent":40}""", KernelMemoryRpc.HoldJson(h).ToJsonString());
    }

    // ------------------------------------------------------------------ doctor

    [Fact]
    public void DoctorCheck_SaysEachState()
    {
        var ok = DoctorService.KernelMemory(new KernelMemoryStatus("ok", 1638, null, 10, 76 * 3600, 25, 40, false));
        Assert.Equal(("kernelMemory", "Kernel memory", "ok"), (ok.Id, ok.Title, ok.Status));
        Assert.Equal("paged pool 1.5 GB (10% of RAM; warn at 25%, hold at 40%); up 3 d 4 h", ok.Detail);

        var warn = DoctorService.KernelMemory(new KernelMemoryStatus("warn", 4915, 2048, 30, 76 * 3600, 25, 40, false));
        Assert.Equal("warn", warn.Status);
        Assert.Equal("paged pool 4.7 GB (30% of RAM; warn at 25%, hold at 40%), FMfn 2 GB; up 3 d 4 h; a reboot clears it", warn.Detail);

        var hold = DoctorService.KernelMemory(new KernelMemoryStatus("hold", 7372, null, 45, 5400, 25, 40, false));
        Assert.Equal("warn", hold.Status);
        Assert.Equal("hold, new runs wait: paged pool 7.1 GB (45% of RAM; warn at 25%, hold at 40%); up 1 h 30 min; a reboot clears it, or Run anyway in Needs You", hold.Detail);

        var anyway = DoctorService.KernelMemory(new KernelMemoryStatus("hold", 7372, null, 45, 300, 25, 40, true));
        Assert.StartsWith("hold, Run anyway is on until it falls below 40%: ", anyway.Detail);
        Assert.EndsWith("up 5 min; a reboot clears it", anyway.Detail);

        var na = DoctorService.KernelMemory(new KernelMemoryStatus("not-applicable", 0, null, 0, 0, 25, 40, false));
        Assert.Equal(("ok", "not applicable on this computer"), (na.Status, na.Detail));
    }

    private sealed class QuietSystem : IDoctorSystem
    {
        public string QuickCheck() => "ok";
        public IReadOnlyList<string> AppliedMigrations() => ["0001"];
        public IReadOnlyList<string> ShippedMigrations() => ["0001"];
        public long FreeBytesOnDataDrive() => 50L << 30;
        public IReadOnlyDictionary<string, long> TeamFolderSizes() => new Dictionary<string, long>();
        public long LogBytes() => 1024;
        public SandboxState Sandbox() => new(null, "done", null, null);
        public LinkState Link() => new("off", null);
    }

    [Fact]
    public async Task Doctor_ListsTheKernelMemoryCheck_WhenTheWatchdogIsWired_AndAHoldIsNotAFailure()
    {
        var rig = new Rig();
        rig.At(45);
        var doctor = new DoctorService(new QuietSystem(), null, null, null, null, null, rig.Clock, kernelMemory: rig.Dog);
        var checks = await doctor.RunAsync(Ct);
        var check = Assert.Single(checks, c => c.Id == DoctorService.KernelMemoryCheck);
        Assert.Equal("warn", check.Status);
        Assert.StartsWith("hold, new runs wait: paged pool 7.1 GB (45% of RAM", check.Detail);
        Assert.Equal(0, doctor.LastFailCount);

        var without = await new DoctorService(new QuietSystem(), null, null, null, null, null, rig.Clock).RunAsync(Ct);
        Assert.DoesNotContain(without, c => c.Id == DoctorService.KernelMemoryCheck);
    }

    // ------------------------------------------------------------------ system_status

    [Theory]
    [InlineData(30, false, "Kernel memory: paged pool 4.7 GB (30% of RAM), state warn.")]
    [InlineData(45, false, "Kernel memory: paged pool 7.1 GB (45% of RAM), state hold (new runs wait; Run anyway is in Needs you).")]
    [InlineData(45, true, "Kernel memory: paged pool 7.1 GB (45% of RAM), state hold (Run anyway is on).")]
    [InlineData(-1, false, "Kernel memory: not applicable on this computer.")]
    public async Task SystemStatus_HasOneKernelMemoryLine(int percent, bool anyway, string line)
    {
        var rig = new Rig();
        if (percent >= 0) rig.At(percent);
        if (anyway) rig.Dog.Override();
        var rpc = new KernelMemoryRpc(rig.Dog);
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        var tools = new ConciergeReadTools(bus, (method, p, ct) => KernelMemoryRpc.Handles(method)
            ? rpc.DispatchAsync(method, p, ct)
            : throw new Ipc.RpcException("unknown_method", method), db.ConnectionString, remote: true);
        var text = await tools.CallAsync("system_status", [], Ct);
        Assert.Single(text.Split('\n'), l => l.StartsWith("Kernel memory:", StringComparison.Ordinal));
        Assert.Contains(line, text.Split('\n').Select(l => l.TrimEnd('\r')));
    }

    [Fact]
    public async Task SystemStatus_SaysWhenKernelMemoryCannotBeRead()
    {
        using var db = new TempDb();
        await using var bus = new BusEngine(db.OpenStore(), new UnavailableRunner());
        var tools = new ConciergeReadTools(bus, (method, _, _) => throw new Ipc.RpcException("unknown_method", method), db.ConnectionString, remote: true);
        Assert.Contains("Kernel memory: not available from here", await tools.CallAsync("system_status", [], Ct));
    }
}
