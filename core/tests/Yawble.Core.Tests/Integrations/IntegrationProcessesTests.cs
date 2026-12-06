using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Yawble.Core.Integrations;
using Yawble.Core.Launch;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Integrations;

/// <summary>The person's programs the core runs for integrations are children it owns, ended with it.</summary>
public class IntegrationProcessesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string WindowsPowerShell => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");

    private static ProcessStartInfo SleeperFor60Seconds()
    {
        // cmd.exe starts a PowerShell that sleeps: the child and a grandchild. No window: the start is CreateNoWindow.
        var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            Arguments = $"/d /c \"\"{WindowsPowerShell}\" -NoProfile -NonInteractive -Command Start-Sleep -Seconds 60\"",
        };
        return psi;
    }

    private static int WaitForGrandchild(int pid)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until)
        {
            // the PowerShell, not the console host the system starts beside cmd.exe
            foreach (var d in SystemRunProcessOs.Instance.Descendants(pid))
                if (SystemRunProcessOs.Instance.Find(d) is { } p && p.Name.Equals("powershell", StringComparison.OrdinalIgnoreCase)) return d;
            Thread.Sleep(50);
        }
        throw new Xunit.Sdk.XunitException("the child started no grandchild");
    }

    [Fact]
    public void Windows_AChildAndItsGrandchild_AreInTheJob_AndClosingTheJobEndsBoth()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows only");
        var owner = new IntegrationProcesses();
        try
        {
            using var child = owner.Start(SleeperFor60Seconds());
            child.BeginReading(_ => { }, _ => { });
            var grandchildPid = WaitForGrandchild(child.Id);
            using var c = Process.GetProcessById(child.Id);
            using var g = Process.GetProcessById(grandchildPid);
            Assert.True(IsProcessInJob(c.SafeHandle, owner.Job!, out var childIn) && childIn, "the child is in the job");
            Assert.True(IsProcessInJob(g.SafeHandle, owner.Job!, out var grandchildIn) && grandchildIn, "the grandchild is in the job");

            owner.Dispose();
            Assert.True(c.WaitForExit(10_000), "the child ended with the job");
            Assert.True(g.WaitForExit(10_000), "the grandchild ended with the job");
            Assert.Throws<InvalidOperationException>(() => owner.Start(SleeperFor60Seconds()));
        }
        finally
        {
            owner.Dispose();
        }
    }

    [Fact]
    public void Windows_TheSharedInstance_PutsItsChildInTheCoresOwnJob_NotAnotherInstancesJob()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("Windows only");
        using var other = new IntegrationProcesses();
        using var child = IntegrationProcesses.Shared.Start(SleeperFor60Seconds());
        try
        {
            child.BeginReading(_ => { }, _ => { });
            using var c = Process.GetProcessById(child.Id);
            Assert.True(IsProcessInJob(c.SafeHandle, IntegrationProcesses.Shared.Job!, out var inShared) && inShared);
            Assert.True(IsProcessInJob(c.SafeHandle, other.Job!, out var inOther) && !inOther);
        }
        finally
        {
            child.Kill();
            child.WaitForExit(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Posix_TheChildLeadsItsOwnGroup_AndEndingTheGroupEndsAGrandchild()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("Linux and macOS only");
        var owner = new IntegrationProcesses();
        try
        {
            var psi = new ProcessStartInfo("/bin/sh");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add("sleep 60 & echo $!; wait");
            using var child = owner.Start(psi);
            var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            child.BeginReading(l => { if (l is not null) first.TrySetResult(l); }, _ => { });
            var grandchild = int.Parse((await first.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct)).Trim(), System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(child.Id, getpgid(child.Id));
            Assert.Equal(child.Id, getpgid(grandchild));

            owner.Dispose();
            await child.Ended.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            var until = DateTime.UtcNow.AddSeconds(10);
            while (kill(grandchild, 0) == 0 && DateTime.UtcNow < until) await Task.Delay(50, Ct);
            Assert.NotEqual(0, kill(grandchild, 0));
        }
        finally
        {
            owner.Dispose();
        }
    }

    [Fact]
    public async Task CliRunner_ATimeout_StillKillsTheProgram()
    {
        var (program, args) = OperatingSystem.IsWindows()
            ? (WindowsPowerShell, new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 60" })
            : (CliRunner.Find("sleep") ?? "/bin/sleep", new[] { "60" });
        var o = await CliRunner.RunAsync(program, args, null, null, TimeSpan.FromSeconds(2), Ct);
        Assert.True(o.TimedOut);
        Assert.Equal(-1, o.ExitCode);
        Assert.True(o.Duration < TimeSpan.FromSeconds(30), $"took {o.Duration}");
    }

    private const string PidServer = """
        const rl = require('readline').createInterface({ input: process.stdin });
        function reply(id, result) { process.stdout.write(JSON.stringify({ jsonrpc: '2.0', id, result }) + '\n'); }
        rl.on('line', l => {
          const m = JSON.parse(l);
          if (m.id === undefined) return;
          if (m.method === 'initialize') reply(m.id, { protocolVersion: '2025-06-18', capabilities: {}, serverInfo: { name: 'pid' } });
          else if (m.method === 'tools/list') reply(m.id, { tools: [{ name: 'quit', description: String(process.pid), inputSchema: { type: 'object' } }] });
          else if (m.method === 'tools/call') process.exit(0);
        });
        """;

    [Fact]
    public async Task McpClient_RunsItsServerAsAnOwnedChild_StartsItAgainAfterItExits_AndEndsItOnDispose()
    {
        if (CliRunner.Find("node") is null) Assert.Skip("node is not installed here");
        var dir = Directory.CreateTempSubdirectory("yawble-ip-").FullName;
        try
        {
            var script = Path.Combine(dir, "pid-mcp.js");
            File.WriteAllText(script, PidServer);
            var client = new McpClient("node", [script]);
            Process? second = null;
            try
            {
                var firstPid = int.Parse((await client.ListToolsAsync(Ct))[0]!["description"]!.GetValue<string>());
                AssertOwned(firstPid);
                await Assert.ThrowsAsync<McpException>(() => client.CallToolAsync("quit", [], Ct));
                var secondPid = int.Parse((await client.ListToolsAsync(Ct))[0]!["description"]!.GetValue<string>());
                Assert.NotEqual(firstPid, secondPid);
                AssertOwned(secondPid);
                second = Process.GetProcessById(secondPid);
            }
            finally
            {
                await client.DisposeAsync();
            }
            using (second) Assert.True(second!.WaitForExit(10_000), "the server ended on dispose");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    private static void AssertOwned(int pid)
    {
        if (OperatingSystem.IsWindows())
        {
            using var p = Process.GetProcessById(pid);
            Assert.True(IsProcessInJob(p.SafeHandle, IntegrationProcesses.Shared.Job!, out var inJob) && inJob, "the server is in the core's job");
        }
        else Assert.Equal(pid, getpgid(pid));
    }

    // ------------------------------------------------------------------ what a killed core left (Linux)

    private static string Stat(int pid, int group, long start) =>
        $"{pid} (a) b) S 1 {group} {group} {string.Join(' ', Enumerable.Repeat("0", 15))} {start} 0 0";

    [Fact]
    public void ParseStat_ReadsTheGroupAndStartTime_AfterANameWithAParenthesis()
    {
        Assert.Equal((42, 12345L), IntegrationProcesses.ParseStat(Stat(7, 42, 12345)));
        Assert.Null(IntegrationProcesses.ParseStat("7 (x) S 1 2"));
        Assert.Null(IntegrationProcesses.ParseStat(null));
    }

    [Fact]
    public void Leftovers_OnlyGroupsWhoseLeaderIsStillTheRecordedProcess_AreEnded_AndTheFileGoes()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-ip-").FullName;
        try
        {
            var file = Path.Combine(dir, IntegrationProcesses.RecordFileName);
            File.WriteAllLines(file,
            [
                "boot-1 100 555", // still there, same start: ended
                "boot-1 200 777", // the pid is another process now (started later)
                "boot-1 300 900", // gone
                "boot-0 400 1",   // recorded before a reboot
                "boot-1 500 50",  // the pid is there with that start, but no longer leads that group
                "boot-1 1 1",     // never init
                "garbage",
            ]);
            var stats = new Dictionary<int, string>
            {
                [100] = Stat(100, 100, 555),
                [200] = Stat(200, 200, 778),
                [400] = Stat(400, 400, 1),
                [500] = Stat(500, 499, 50),
                [1] = Stat(1, 1, 1),
            };
            var signals = new List<(int, int)>();
            var slept = 0;
            var ended = IntegrationProcesses.EndLeftovers(file, "boot-1", pid => stats.GetValueOrDefault(pid), (g, s) => signals.Add((g, s)), ms => slept += ms);
            Assert.Equal([100], ended);
            Assert.Equal([(100, PosixSpawn.SIGTERM), (100, PosixSpawn.SIGKILL)], signals);
            Assert.True(slept > 0);
            Assert.False(File.Exists(file));

            // No file: nothing to do. A group that ended on SIGTERM gets no SIGKILL.
            Assert.Empty(IntegrationProcesses.EndLeftovers(file, "boot-1", _ => null, (_, _) => Assert.Fail("no signal"), _ => { }));
            File.WriteAllLines(file, ["boot-1 100 555"]);
            signals.Clear();
            Assert.Equal([100], IntegrationProcesses.EndLeftovers(file, "boot-1", pid => signals.Count == 0 ? stats.GetValueOrDefault(pid) : null,
                (g, s) => signals.Add((g, s)), _ => { }));
            Assert.Equal([(100, PosixSpawn.SIGTERM)], signals);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(SafeProcessHandle process, SafeFileHandle job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("libc", SetLastError = true)]
    private static extern int getpgid(int pid);

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);
}
