using System.Diagnostics;
using System.Text.Json;
using Yawble.Core.Bus;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>A clock that moves only when the test moves it.</summary>
internal sealed class QuotaClock : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>A measurer that answers what the test sets, counts its calls, and can be held until the test lets it go.</summary>
internal sealed class FakeMeasurer(long bytes) : IDiskMeasurer
{
    private int _calls;

    public long Value { get; set; } = bytes;
    public ManualResetEventSlim? Gate { get; set; }
    public int Calls => Volatile.Read(ref _calls);
    public List<IReadOnlyList<string>> Roots { get; } = [];

    public long Bytes(IReadOnlyList<string> roots)
    {
        lock (Roots) Roots.Add(roots);
        Gate?.Wait(TimeSpan.FromSeconds(30));
        Interlocked.Increment(ref _calls);
        return Value;
    }
}

/// <summary>
/// The shared part of run limits: the exact stop reasons, the disk quota (measured off the supervisor's thread, over it
/// the run's tree is killed), and a limit from any backend as the run's end reason on the run record, the member's card
/// and the run-ended message.
/// </summary>
public class RunLimitStopTests
{
    private const long Mb = 1024 * 1024;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly SupervisorOptions Fast = new() { Poll = TimeSpan.FromMilliseconds(5) };

    public static TheoryData<SandboxLimitKind, long, string> Reasons => new()
    {
        { SandboxLimitKind.Memory, 512, "stopped: memory limit (512 MB)" },
        { SandboxLimitKind.Cpu, 50, "stopped: CPU limit (50%)" },
        { SandboxLimitKind.Processes, 64, "stopped: process limit (64)" },
        { SandboxLimitKind.Disk, 2048, "stopped: disk quota (2048 MB)" },
    };

    [Theory]
    [MemberData(nameof(Reasons))]
    public void EachLimit_HasItsExactReason(SandboxLimitKind kind, long limit, string reason) =>
        Assert.Equal(reason, new SandboxLimitHit(kind, limit).Reason);

    [Fact]
    public void ASandboxExit_CarriesNoLimitUnlessGivenOne()
    {
        Assert.Null(new SandboxExit(0, false).Limit);
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Disk, 5), new SandboxExit(1, false, new SandboxLimitHit(SandboxLimitKind.Disk, 5)).Limit);
    }

    // ---- DiskQuota

    [Fact]
    public async Task Check_NeverWaitsOnAMeasure_AndReadsItsResultAtALaterCall()
    {
        var clock = new QuotaClock();
        using var gate = new ManualResetEventSlim(false);
        var measurer = new FakeMeasurer(3 * Mb) { Gate = gate };
        var quota = new DiskQuota(["/members/dev1"], 2, measurer, clock, TimeSpan.FromSeconds(30));

        var sw = Stopwatch.StartNew();
        Assert.Null(quota.Check()); // starts the measure, held by the gate
        Assert.Null(quota.Check());
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"Check waited {sw.Elapsed}");
        Assert.Equal(0, measurer.Calls);

        gate.Set();
        await Wait.UntilAsync(() => measurer.Calls == 1, "the measure to finish");
        SandboxLimitHit? hit = null;
        await Wait.UntilAsync(() => (hit = quota.Check()) is not null, "the quota to see the finished measure");
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Disk, 2), hit);
        Assert.Equal(3 * Mb, quota.LastBytes);
        Assert.Equal(["/members/dev1"], measurer.Roots[0]);
    }

    [Fact]
    public async Task UnderTheQuota_ItMeasuresAgainOnlyEachInterval_AndExactlyTheQuotaIsNotOver()
    {
        var clock = new QuotaClock();
        var measurer = new FakeMeasurer(2 * Mb);
        var quota = new DiskQuota(["/m"], 2, measurer, clock, TimeSpan.FromSeconds(30));
        Assert.Null(quota.Check());
        await Wait.UntilAsync(() => measurer.Calls == 1, "the first measure");
        for (var i = 0; i < 20; i++) Assert.Null(quota.Check());
        Assert.Equal(1, measurer.Calls);
        Assert.Equal(2 * Mb, quota.LastBytes);

        clock.Advance(TimeSpan.FromSeconds(29));
        Assert.Null(quota.Check());
        Assert.Equal(1, measurer.Calls);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(quota.Check());
        await Wait.UntilAsync(() => measurer.Calls == 2, "the second measure, 30 s later");

        measurer.Value = 2 * Mb + 1;
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Disk, 2), quota.Final());
    }

    // ---- The supervisor

    [Fact]
    public async Task OverTheQuota_TheSupervisorKillsTheTree_AndEndsWithTheDiskQuota()
    {
        var p = new FakeProcess(RunKind.Headless);
        var quota = new DiskQuota(["/m"], 5, new FakeMeasurer(6 * Mb), TimeProvider.System, TimeSpan.FromMilliseconds(10));
        var exit = await new RunSupervisor(p, 600, 0, new RunActivity(TimeProvider.System), null, options: Fast, disk: quota).RunAsync(Ct);
        Assert.Equal(RunEnd.Failed, exit.End);
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Disk, 5), exit.Limit);
        Assert.Equal("stopped: disk quota (5 MB)", exit.Limit?.Reason);
        Assert.Equal(1, p.KillCalls);
        Assert.Equal(0, p.TimeoutKillCalls);
        Assert.False(exit.TreeSurvived);
    }

    [Fact]
    public async Task UnderTheQuota_TheRunRunsOn_AndIsMeasuredOnceMoreWhenItEnds()
    {
        var p = new FakeProcess(RunKind.Headless);
        var measurer = new FakeMeasurer(4 * Mb);
        var quota = new DiskQuota(["/m"], 5, measurer, TimeProvider.System, TimeSpan.FromMilliseconds(10));
        var run = new RunSupervisor(p, 600, 0, new RunActivity(TimeProvider.System), null, options: Fast, disk: quota).RunAsync(Ct);
        await Wait.UntilAsync(() => measurer.Calls >= 3, "several measures while it runs");
        Assert.False(run.IsCompleted);
        Assert.Equal(0, p.KillCalls);

        var before = measurer.Calls;
        p.Exit(0);
        var exit = await run;
        Assert.Equal(RunEnd.Completed, exit.End);
        Assert.Null(exit.Limit);
        Assert.True(measurer.Calls > before, "measured once more at the end");
    }

    [Fact]
    public async Task ARunThatEndsOnItsOwnOverTheQuota_EndsWithTheDiskQuota()
    {
        var p = new FakeProcess(RunKind.Headless);
        p.Exit(0);
        // A long interval: the only measure is the one at the end.
        var measurer = new FakeMeasurer(7 * Mb);
        var quota = new DiskQuota(["/m"], 5, measurer, new QuotaClock(), TimeSpan.FromHours(1));
        var exit = await new RunSupervisor(p, 600, 0, new RunActivity(TimeProvider.System), null, options: Fast, disk: quota).RunAsync(Ct);
        Assert.Equal(RunEnd.Failed, exit.End);
        Assert.Equal(0, exit.ExitCode);
        Assert.Equal("stopped: disk quota (5 MB)", exit.Limit?.Reason);
        Assert.Equal(0, p.KillCalls);
    }

    [Theory]
    [MemberData(nameof(Reasons))]
    public async Task ABackendsLimit_EndsTheRunFailed_EvenOnExitCodeZero(SandboxLimitKind kind, long limit, string reason)
    {
        var p = new FakeProcess(RunKind.Headless);
        p.ExitWith(new SandboxExit(0, false, new SandboxLimitHit(kind, limit)));
        var exit = await new RunSupervisor(p, 600, 0, new RunActivity(TimeProvider.System), null, options: Fast).RunAsync(Ct);
        Assert.Equal(RunEnd.Failed, exit.End);
        Assert.Equal(reason, exit.Limit?.Reason);
    }

    // ---- The measurer, on real folders

    [Fact]
    public void TheMeasurer_SumsRegularFiles_AndNeverCountsOrFollowsALink()
    {
        var root = Directory.CreateTempSubdirectory("disk-").FullName;
        try
        {
            var member = Path.Combine(root, "member");
            var outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(Path.Combine(member, "repo", "src"));
            Directory.CreateDirectory(Path.Combine(member, "home"));
            Directory.CreateDirectory(outside);
            File.WriteAllBytes(Path.Combine(member, "repo", "src", "a.bin"), new byte[1000]);
            File.WriteAllBytes(Path.Combine(member, "home", "b.bin"), new byte[234]);
            var big = Path.Combine(outside, "big.bin");
            using (var f = File.Create(big)) f.SetLength(50 * Mb);
            File.WriteAllBytes(Path.Combine(outside, "more.bin"), new byte[4096]);
            Assert.Equal(1234, FileTreeMeasurer.Under(member));

            var linked = 0;
            // A folder link out of the member's folder (a junction on Windows, which needs no privilege).
            var folderLink = Path.Combine(member, "home", "elsewhere");
            if (OperatingSystem.IsWindows())
            {
                using var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{folderLink}\" \"{outside}\"")
                { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
                mk.WaitForExit();
                if (mk.ExitCode == 0) linked++;
            }
            else
            {
                Directory.CreateSymbolicLink(folderLink, outside);
                linked++;
            }
            // A file link to the big file outside (Windows: needs the symbolic-link privilege or developer mode).
            try
            {
                File.CreateSymbolicLink(Path.Combine(member, "repo", "big.bin"), big);
                linked++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
            if (linked == 0) Assert.Skip("this host lets the test make no link at all");

            Assert.Equal(1234, FileTreeMeasurer.Under(member));
            Assert.Equal(1234, FileTreeMeasurer.Instance.Bytes([member]));
            // The links themselves are still there, and so is what they point at.
            Assert.True(File.Exists(big));
            Assert.Equal(50 * Mb, new FileInfo(big).Length);
            // A root that is itself a link counts nothing; a missing root counts nothing.
            Assert.Equal(0, FileTreeMeasurer.Under(folderLink));
            Assert.Equal(0, FileTreeMeasurer.Under(Path.Combine(root, "missing")));
        }
        finally
        {
            RemoveTree(root);
        }
    }

    // ---- The launcher: the run record, the card and the run-ended message

    [Theory]
    [MemberData(nameof(Reasons))]
    public async Task ABackendsLimit_IsTheReasonOnTheRunRecord_TheCard_AndTheRunEndedMessage(SandboxLimitKind kind, long limit, string reason)
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Backend.Script = (req, p) =>
        {
            p.ExitWith(new SandboxExit(0, false, new SandboxLimitHit(kind, limit)));
            return Task.CompletedTask;
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        var message = await kit.OutcomeAsync("dev1");
        await AssertStoppedOn(kit, message, reason);
    }

    [Fact]
    public async Task OverTheDiskQuota_TheLauncherKillsTheRun_AndEndsItOnTheQuota()
    {
        var measurer = new FakeMeasurer(9 * Mb);
        await using var kit = await LaunchKit.StartAsync(diskMb: 8, diskMeasurer: measurer);
        FakeProcess? spawned = null;
        // The run never ends on its own: only the quota ends it.
        kit.Backend.Script = (req, p) => { spawned = p; return Task.CompletedTask; };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        var message = await kit.OutcomeAsync("dev1");
        await AssertStoppedOn(kit, message, "stopped: disk quota (8 MB)");
        Assert.Equal(1, spawned!.KillCalls);
        // The member's own folder is what is measured.
        Assert.Equal([kit.Layout("dev1", Yawble.Core.Policy.AgentCli.Claude).MemberRoot], measurer.Roots[0]);
    }

    [Fact]
    public async Task UnderTheDiskQuota_TheLaunchedRunCompletes()
    {
        var measurer = new FakeMeasurer(1 * Mb);
        await using var kit = await LaunchKit.StartAsync(diskMb: 8, diskMeasurer: measurer);
        kit.Backend.Script = async (req, p) =>
        {
            await Wait.UntilAsync(() => measurer.Calls >= 2, "measures while it runs");
            p.Exit(0);
        };
        await kit.Bus.PersonTellAsync("alpha", "dev1", "build it", ct: Ct);
        var message = await kit.OutcomeAsync("dev1");
        Assert.Equal(MessageTypes.Completed, message.Type);
        Assert.Equal("completed", kit.Records.All().Single(r => r.Member == "dev1").EndClass);
    }

    private static async Task AssertStoppedOn(LaunchKit kit, Message message, string reason)
    {
        Assert.Equal(MessageTypes.Failed, message.Type);
        Assert.StartsWith($"dev1's run failed: {reason}.", BatchText.TextOf(message));
        var payload = JsonDocument.Parse(message.Payload).RootElement;
        Assert.Equal(reason, payload.GetProperty("reason").GetString());
        Assert.Equal(FailureClasses.Failed, payload.GetProperty("failureClass").GetString());
        Assert.Equal(reason, payload.GetProperty("run").GetProperty("limit").GetString());

        var record = kit.Records.All().Single(r => r.Member == "dev1");
        Assert.Equal(("failed", reason), (record.EndClass, record.Reason));

        long teamId;
        using (var store = kit.Db.OpenStore()) teamId = store.TeamIdOf("alpha")!.Value;
        var card = (await kit.Bus.AgentCardsAsync(teamId, Ct)).Single(c => c.Member.Name == "dev1");
        Assert.Equal(("failed", reason), (card.LastRunState, card.LastRunReason));
        Assert.True(card.LastRunFailed);
    }

    // ---- A real program on this host

    [Fact]
    public async Task ARealProgramWritingPastASmallQuota_IsStopped()
    {
        var root = Directory.CreateTempSubdirectory("quota-").FullName;
        try
        {
            var data = Path.Combine(root, "member");
            var scripts = Path.Combine(root, "scripts");
            Directory.CreateDirectory(data);
            Directory.CreateDirectory(scripts);
            // The test's own program: writes 1 MB files, one every 50 ms, up to 200 MB if nothing stops it.
            ProcessStartInfo info;
            if (OperatingSystem.IsWindows())
            {
                var script = Path.Combine(scripts, "fill.ps1");
                File.WriteAllText(script,
                    "$d = $args[0]; $b = New-Object byte[] 1048576\r\n" +
                    "for ($i = 0; $i -lt 200; $i++) { [IO.File]::WriteAllBytes((Join-Path $d \"f$i.bin\"), $b); Start-Sleep -Milliseconds 50 }\r\n");
                info = new ProcessStartInfo("powershell.exe");
                foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, data }) info.ArgumentList.Add(a);
            }
            else
            {
                var script = Path.Combine(scripts, "fill.sh");
                File.WriteAllText(script,
                    "i=0\nwhile [ $i -lt 200 ]; do head -c 1048576 /dev/zero > \"$1/f$i.bin\"; i=$((i+1)); sleep 0.05; done\n");
                info = new ProcessStartInfo("/bin/sh");
                info.ArgumentList.Add(script);
                info.ArgumentList.Add(data);
            }
            info.UseShellExecute = false;
            info.RedirectStandardOutput = true;
            info.RedirectStandardError = true;
            using var process = new HostProcess(Process.Start(info)!);
            var quota = new DiskQuota([data], 3, clock: TimeProvider.System, every: TimeSpan.FromMilliseconds(100));
            var exit = await new RunSupervisor(process, 120, 0, new RunActivity(TimeProvider.System), null,
                options: new SupervisorOptions { Poll = TimeSpan.FromMilliseconds(20) }, disk: quota).RunAsync(Ct);

            Assert.Equal(RunEnd.Failed, exit.End);
            Assert.Equal("stopped: disk quota (3 MB)", exit.Limit?.Reason);
            Assert.False(exit.TreeSurvived);
            Assert.True(process.Killed, "the program was killed, not left to finish");
            var written = Directory.GetFiles(data).Length;
            Assert.InRange(written, 4, 199);
            // Stopped: nothing more is written after the kill.
            await Task.Delay(500, Ct);
            Assert.Equal(written, Directory.GetFiles(data).Length);
        }
        finally
        {
            RemoveTree(root);
        }
    }

    /// <summary>A plain host process as a sandbox handle: Kill ends its whole tree.</summary>
    private sealed class HostProcess(Process p) : ISandboxProcess
    {
        public bool Killed { get; private set; }
        public int Id => p.Id;
        public Stream? Output => p.StandardOutput.BaseStream;
        public Stream? Error => p.StandardError.BaseStream;
        public Stream? Input => null;

        public SandboxExit? TryWait() => p.HasExited ? new SandboxExit(p.ExitCode, false) : null;

        public void Kill()
        {
            Killed = true;
            if (!p.HasExited) p.Kill(entireProcessTree: true);
        }

        public void KillForTimeout() => Kill();

        public void Resize(PtySize size) { }

        public void Dispose()
        {
            if (!p.HasExited) p.Kill(entireProcessTree: true);
            p.Dispose();
        }
    }

    // A recursive delete removes a link itself and never follows it (a junction or symbolic link to a folder included).
    private static void RemoveTree(string root)
    {
        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
