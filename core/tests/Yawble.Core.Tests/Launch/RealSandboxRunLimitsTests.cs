using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Against the real Windows sandbox, the run limits on the job that holds wxc-exec (WindowsRunLimits): a test program that
/// allocates past memoryMb is stopped with "stopped: memory limit (N MB)", one that starts children past maxProcesses
/// with "stopped: process limit (N)", and busy loops under cpuPercent run throttled and are not stopped. The programs
/// are this class's own PowerShell scripts, run in the ProcessContainer. Skipped where the proxy-mode sandbox cannot
/// start (RealSandboxHost.SkipUnlessAvailable) and off Windows.
/// </summary>
[Collection(RealSandboxCollection.Name)]
[Trait("Speed", "Slow")]
public class RealSandboxRunLimitsTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string PowerShellExe = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";

    private static void SkipUnlessWindowsSandbox()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the run limits on a Job Object are Windows-only");
        RealSandboxHost.SkipUnlessAvailable();
    }

    private static ComputeLimits Compute(int? memoryMb = null, int? cpuPercent = null, int? maxProcesses = null) =>
        new(600, 3600, memoryMb, cpuPercent, maxProcesses);

    /// <summary>Runs <paramref name="script"/> headless in the sandbox with <paramref name="compute"/>'s limits.</summary>
    private async Task<(SandboxExit Exit, string Output)> Run(string script, ComputeLimits compute, int seconds = 120)
    {
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var cwd = Path.Combine(TestTemp.Root, "yawble-limits-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(cwd);
        var request = RealSandboxHost.WindowsRequest(RealSandboxHost.Script(TargetOs.Windows, "", script), cwd,
            ((IPEndPoint)proxy.LocalEndpoint).Port, timeoutMs: seconds * 1000);
        // The launcher's path: the backend's WithLimits, then a plain headless Spawn.
        var backend = Assert.IsAssignableFrom<IRunLimitedBackend>(RealSandboxHost.Backend());
        using var p = backend.WithLimits(compute).Spawn(request.ToJsonString());
        var read = Task.Run(async () =>
        {
            using var buffer = new MemoryStream();
            await p.Output!.CopyToAsync(buffer, Ct);
            return Encoding.UTF8.GetString(buffer.ToArray());
        }, Ct);
        SandboxExit? exit;
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while ((exit = p.TryWait()) is null && DateTime.UtcNow < deadline) await Task.Delay(50, Ct);
        if (exit is null) p.Kill();
        var text = "";
        try { text = await read.WaitAsync(TimeSpan.FromSeconds(5), Ct); }
        catch (Exception e) when (e is IOException or TimeoutException) { }
        output.WriteLine($"exit {exit?.ExitCode} limit {exit?.Limit?.Reason}\n{text}");
        Assert.NotNull(exit);
        return (exit!.Value, text);
    }

    /// <summary>Allocates (and writes) 50 MB at a time, up to 2000 MB, printing the total after each.</summary>
    private const string Allocate = """
        '@started'
        $held = New-Object System.Collections.ArrayList
        for ($i = 1; $i -le 40; $i++) {
          $b = New-Object byte[] (50MB)
          for ($j = 0; $j -lt $b.Length; $j += 4096) { $b[$j] = 1 }
          [void]$held.Add($b)
          '@mb=' + ($i * 50)
        }
        '@done'
        Start-Sleep -Seconds 60
        """;

    [Fact]
    public async Task AProgramThatAllocatesPastTheMemoryLimitIsStoppedForIt()
    {
        SkipUnlessWindowsSandbox();
        var (exit, text) = await Run(Allocate, Compute(memoryMb: 400));
        Assert.Contains("@started", text);
        Assert.DoesNotContain("@done", text);
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Memory, 400), exit.Limit);
        Assert.Equal("stopped: memory limit (400 MB)", exit.Limit!.Value.Reason);
    }

    /// <summary>Starts 12 children that each sleep, printing each one started.</summary>
    private const string Spawn = $$"""
        '@started'
        for ($i = 1; $i -le 12; $i++) {
          $null = Start-Process '{{PowerShellExe}}' -ArgumentList '-NoProfile', '-NonInteractive', '-Command', 'Start-Sleep -Seconds 60' -NoNewWindow -PassThru
          '@child=' + $i
        }
        '@done'
        Start-Sleep -Seconds 60
        """;

    [Fact]
    public async Task AProgramThatStartsChildrenPastTheProcessLimitIsStoppedForIt()
    {
        SkipUnlessWindowsSandbox();
        var (exit, text) = await Run(Spawn, Compute(maxProcesses: 8));
        Assert.Contains("@started", text);
        Assert.DoesNotContain("@done", text);
        Assert.Equal(new SandboxLimitHit(SandboxLimitKind.Processes, 8), exit.Limit);
        Assert.Equal("stopped: process limit (8)", exit.Limit!.Value.Reason);
    }

    /// <summary>
    /// One busy-loop child per logical processor for 6 s; then the children's CPU time over (processors x elapsed): about
    /// 1 unthrottled, about cpuPercent/100 under the hard cap.
    /// </summary>
    private const string Busy = $$"""
        $n = [Environment]::ProcessorCount
        $loop = '$end = (Get-Date).AddSeconds(6); while ((Get-Date) -lt $end) { }'
        $sw = [Diagnostics.Stopwatch]::StartNew()
        $kids = @(1..$n | ForEach-Object { $k = Start-Process '{{PowerShellExe}}' -ArgumentList '-NoProfile', '-NonInteractive', '-Command', $loop -NoNewWindow -PassThru; $null = $k.Handle; $k })
        $kids | ForEach-Object { $_.WaitForExit() }
        $elapsed = $sw.Elapsed.TotalSeconds
        $cpu = ($kids | ForEach-Object { $_.TotalProcessorTime.TotalSeconds } | Measure-Object -Sum).Sum
        '@n=' + $n
        '@ratio=' + ($cpu / ($n * $elapsed)).ToString([Globalization.CultureInfo]::InvariantCulture)
        exit 0
        """;

    [Fact]
    public async Task BusyLoopsUnderTheCpuLimitRunThrottledAndAreNotStopped()
    {
        SkipUnlessWindowsSandbox();
        var (exit, text) = await Run(Busy, Compute(cpuPercent: 10));
        Assert.Equal(0, exit.ExitCode);
        Assert.Null(exit.Limit);
        var line = text.Split('\n').Select(l => l.Trim()).Single(l => l.StartsWith("@ratio=", StringComparison.Ordinal));
        var ratio = double.Parse(line[7..], CultureInfo.InvariantCulture);
        // A 10% hard cap: well under the ~1.0 an unthrottled loop on every processor reaches.
        Assert.InRange(ratio, 0.0, 0.25);
    }
}
