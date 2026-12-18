using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Link;
using Yawble.Core.Ops;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Ops;

/// <summary>
/// ops.doctorLast (the latest run kept, nothing run to answer it), the time ops.doctor answers with, and the Teams and
/// Logs warnings that say what is wrong with a link to where it is put right. Fakes only; the host teams over a temp database.
/// </summary>
public class DoctorLastTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 12, 4, 14, 2, 0, TimeSpan.Zero);
    private const long Gb = 1L << 30;

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CountingSystem : IDoctorSystem
    {
        public int Runs;
        public long Logs = 1024;
        public string QuickCheck() { Runs++; return "ok"; }
        public IReadOnlyList<string> AppliedMigrations() => ["0001"];
        public IReadOnlyList<string> ShippedMigrations() => ["0001"];
        public long FreeBytesOnDataDrive() => 50 * Gb;
        public IReadOnlyDictionary<string, long> TeamFolderSizes() => new Dictionary<string, long>();
        public long LogBytes() => Logs;
        public SandboxState Sandbox() => new(null, "done", null, null);
        public LinkState Link() => new("off", null);
    }

    private sealed class FakeTeams(params DoctorTeam[] list) : IDoctorTeams
    {
        public Task<IReadOnlyList<DoctorTeam>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<DoctorTeam>>(list);
        public Task ArchiveAsync(string team, CancellationToken ct) => Task.CompletedTask;
    }

    private static DoctorTeam Team(string name, int unattended, long id, string uid = "") =>
        new(name, false, false, Start, unattended, [], Id: id, Uid: uid);

    private static DoctorService Doctor(CountingSystem s, Clock clock, IDoctorTeams? teams = null) =>
        new(s, null, null, null, null, teams, clock);

    [Fact]
    public async Task DoctorLast_BeforeAnyRun_AnswersNulls_AndRunsNothing()
    {
        var system = new CountingSystem();
        var rpc = new DoctorRpc(Doctor(system, new Clock(Start)));

        var last = (JsonObject)(await rpc.DispatchAsync("ops.doctorLast", null, Ct))!;

        Assert.Null(last["checks"]);
        Assert.Null(last["checkedAt"]);
        Assert.True(last.ContainsKey("checks") && last.ContainsKey("checkedAt"));
        Assert.Equal(0, system.Runs);
    }

    [Fact]
    public async Task DoctorLast_AnswersTheLatestRunAndItsTime_WithoutRunningAgain()
    {
        var system = new CountingSystem();
        var clock = new Clock(Start);
        var doctor = Doctor(system, clock);
        var rpc = new DoctorRpc(doctor);

        var run = (JsonObject)(await rpc.DispatchAsync("ops.doctor", null, Ct))!;
        Assert.Equal("2026-12-04T14:02:00.0000000+00:00", run["checkedAt"]!.GetValue<string>());
        Assert.Equal(1, system.Runs);

        clock.Now = Start.AddHours(3);
        var last = (JsonObject)(await rpc.DispatchAsync("ops.doctorLast", new JsonObject(), Ct))!;
        Assert.Equal(1, system.Runs);
        Assert.Equal("2026-12-04T14:02:00.0000000+00:00", last["checkedAt"]!.GetValue<string>());
        Assert.Equal(run["checks"]!.ToJsonString(), last["checks"]!.ToJsonString());

        // A run by any caller (the app's own at start-up, the Concierge) is the one kept.
        system.Logs = 2 * Gb;
        await doctor.RunAsync(Ct);
        last = (JsonObject)(await rpc.DispatchAsync("ops.doctorLast", null, Ct))!;
        Assert.Equal("2026-12-04T17:02:00.0000000+00:00", last["checkedAt"]!.GetValue<string>());
        Assert.Equal("warn", last["checks"]!.AsArray().Single(c => c!["id"]!.GetValue<string>() == "logs")!["status"]!.GetValue<string>());
        Assert.Equal(Start.AddHours(3), doctor.Last!.CheckedAt);
    }

    [Fact]
    public async Task DoctorLast_IsAReadForTheAuditAndTheCloudLink_AndShapedLikeDoctor()
    {
        Assert.True(DoctorRpc.Handles("ops.doctorLast"));
        Assert.True(AuditLog.IsReadOnly("ops.doctorLast", null));
        Assert.True(RemoteAccess.Reads("ops.doctorLast", null));
        Assert.Null(RemoteAccess.Refusal("ops.doctorLast", null, RemoteAccess.Read));

        var rpc = new DoctorRpc(Doctor(new CountingSystem(), new Clock(Start)));
        await rpc.DispatchAsync("ops.doctor", null, Ct);
        var last = (await rpc.DispatchAsync("ops.doctorLast", null, Ct))!;
        var forVisitor = last.DeepClone();
        // A full viewer: everything but the Cloud Link's own check.
        RemoteAccess.ShapeResult("ops.doctorLast", last, RemoteAccess.Full);
        var ids = last["checks"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("cloudLink", ids);
        Assert.Contains("connections", ids);
        Assert.Contains("logs", ids);
        // A Visitor: the Connections check is left out too.
        RemoteAccess.ShapeResult("ops.doctorLast", forVisitor, RemoteAccess.Read);
        var visitorIds = forVisitor["checks"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("cloudLink", visitorIds);
        Assert.DoesNotContain("connections", visitorIds);
        Assert.Contains("logs", visitorIds);
        // Before any run there is no list to shape.
        var none = (await new DoctorRpc(Doctor(new CountingSystem(), new Clock(Start))).DispatchAsync("ops.doctorLast", null, Ct))!;
        RemoteAccess.ShapeResult("ops.doctorLast", none, RemoteAccess.Full);
        Assert.Null(none["checks"]);
    }

    [Theory]
    [InlineData(1, "Web: 1 open deliverable nobody is working")]
    [InlineData(2, "Web: 2 open deliverables nobody is working")]
    [InlineData(12, "Web: 12 open deliverables nobody is working")]
    public async Task Teams_UnattendedDeliverables_SayHowMany_AndLinkToThatTeamsDeliverables(int count, string text)
    {
        var doctor = Doctor(new CountingSystem(), new Clock(Start), new FakeTeams(Team("Web", count, 42), Team("Docs", 0, 43)));

        var check = (await doctor.RunAsync(Ct)).Single(c => c.Id == "teams");

        Assert.Equal(DoctorStatus.Warn, check.Status);
        Assert.Equal(text, check.Detail);
        var link = Assert.Single(check.Fixes!);
        Assert.Equal("open-deliverables:42", link.Id);
        Assert.Equal("Open Web's deliverables", link.Label);
        Assert.Equal("open", link.Kind);
        Assert.False(link.Confirm);
    }

    [Fact]
    public async Task Teams_TheDeliverablesLink_NamesTheTeamByItsUid_AndStaysAScreenTheCoreDoesNotRun()
    {
        const string uid = "0194c1a0-0000-7000-8000-000000000042";
        var doctor = Doctor(new CountingSystem(), new Clock(Start), new FakeTeams(Team("Web", 2, 42, uid)));
        var link = Assert.Single((await doctor.RunAsync(Ct)).Single(c => c.Id == "teams").Fixes!);
        Assert.Equal("open-deliverables:" + uid, link.Id);
        var ex = await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => doctor.RunFixAsync(link.Id, true, Ct));
        Assert.Contains("not a fix the core runs", ex.Message);
    }

    [Fact]
    public async Task Teams_WithNothingUnattended_OfferNoDeliverablesLink()
    {
        var check = (await Doctor(new CountingSystem(), new Clock(Start), new FakeTeams(Team("Web", 0, 42))).RunAsync(Ct)).Single(c => c.Id == "teams");
        Assert.Equal(DoctorStatus.Ok, check.Status);
        Assert.Empty(check.Fixes!);
    }

    [Fact]
    public async Task Teams_TheLinkIsAScreenNotAFixTheCoreRuns()
    {
        var doctor = Doctor(new CountingSystem(), new Clock(Start), new FakeTeams(Team("Web", 1, 42)));
        var ex = await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => doctor.RunFixAsync("open-deliverables:42", true, Ct));
        Assert.Contains("not a fix the core runs", ex.Message);
        ex = await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => doctor.RunFixAsync(DoctorService.OpenLogsRetentionFix, true, Ct));
        Assert.Contains("not a fix the core runs", ex.Message);
    }

    [Theory]
    [InlineData(0L, "ok")]
    [InlineData(Gb, "ok")]
    [InlineData(Gb + 1, "warn")]
    [InlineData(3 * Gb / 2, "warn")]
    public async Task Logs_OverTheLimit_SayTheSizeAndTheLimit_AndLinkToRetention(long bytes, string status)
    {
        var check = (await Doctor(new CountingSystem { Logs = bytes }, new Clock(Start)).RunAsync(Ct)).Single(c => c.Id == "logs");

        Assert.Equal(status, check.Status);
        if (status == "ok")
        {
            Assert.EndsWith(" of logs", check.Detail);
            Assert.Null(check.Fixes);
            return;
        }
        Assert.Matches(@"^[\d.,]+ GB of logs, more than 1 GB: keep them for fewer days in Logs > Retention$", check.Detail);
        var link = Assert.Single(check.Fixes!);
        Assert.Equal(DoctorService.OpenLogsRetentionFix, link.Id);
        Assert.Equal("open", link.Kind);
        Assert.Equal("Open log retention", link.Label);
    }

    [Fact]
    public async Task TheHostsTeams_CarryEachTeamsId_ForTheDeliverablesLink()
    {
        using var db = new TempDb();
        await using var engine = new BusEngine(db.OpenStore(), new ScriptedRunner());
        var alpha = await engine.CreateTeamAsync("Alpha", ct: Ct);
        var beta = await engine.CreateTeamAsync("Beta", ct: Ct);

        var teams = await new DoctorHostTeams(engine, db.ConnectionString).ListAsync(Ct);

        Assert.Equal(alpha, teams.Single(t => t.Name == "Alpha").Id);
        Assert.Equal(beta, teams.Single(t => t.Name == "Beta").Id);
        Assert.NotEqual(alpha, beta);
    }
}
