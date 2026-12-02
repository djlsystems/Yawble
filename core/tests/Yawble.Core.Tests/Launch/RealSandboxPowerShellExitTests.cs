using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// Against the real Windows sandbox: PowerShell started directly (no cmd.exe wrapper, as Claude Code does with
/// CLAUDE_CODE_DISABLE_WINDOWS_SHELL_LAUNCHER=1) reports its own exit code and output, and with the run's pinned
/// PSModulePath it sees only the system module folders (no relative entry). Skipped where the proxy-mode sandbox
/// cannot start (RealSandboxHost.SkipUnlessAvailable) and off Windows.
/// </summary>
[Collection(RealSandboxCollection.Name)]
[Trait("Speed", "Slow")]
public class RealSandboxPowerShellExitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string PowerShellExe = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";

    private static async Task<(int Exit, string Output)> Run(string commandLine)
    {
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        var cwd = Directory.CreateTempSubdirectory("yawble-pwsh-").FullName;
        var request = RealSandboxHost.WindowsRequest(commandLine, cwd, ((IPEndPoint)proxy.LocalEndpoint).Port);
        var env = (JsonArray)request["process"]!["env"]!;
        env.Add($"{AgentPresets.PowerShellModulePathVariable}={AgentPresets.WindowsPowerShellModulePath}");
        using var p = RealSandboxHost.Backend().Spawn(request.ToJsonString());
        var read = Task.Run(async () =>
        {
            using var buffer = new MemoryStream();
            await p.Output!.CopyToAsync(buffer, Ct);
            return Encoding.UTF8.GetString(buffer.ToArray());
        }, Ct);
        SandboxExit? exit;
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while ((exit = p.TryWait()) is null && DateTime.UtcNow < deadline) await Task.Delay(50, Ct);
        Assert.NotNull(exit);
        var output = "";
        try { output = await read.WaitAsync(TimeSpan.FromSeconds(5), Ct); }
        catch (Exception e) when (e is IOException or TimeoutException) { }
        return (exit!.Value.ExitCode, output);
    }

    private static string Direct(string command) =>
        CommandLine.Join(TargetOs.Windows, [PowerShellExe, "-NoProfile", "-NonInteractive", "-Command", command]);

    private static void SkipUnlessWindowsSandbox()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "the ProcessContainer PowerShell exit code is Windows-only");
        RealSandboxHost.SkipUnlessAvailable();
    }

    [Fact]
    public async Task PowerShellStartedDirectlyReturnsItsOwnExitCode()
    {
        SkipUnlessWindowsSandbox();
        var (exit, _) = await Run(Direct("exit 7"));
        Assert.Equal(7, exit);
    }

    [Fact]
    public async Task PowerShellStartedDirectlyPrintsItsOutputAndExitsZero()
    {
        SkipUnlessWindowsSandbox();
        var (exit, output) = await Run(Direct("echo ok"));
        Assert.Equal(0, exit);
        Assert.Equal("ok", output.Trim());
    }

    /// <summary>
    /// As Claude Code's PowerShell tool does with the launcher off: a parent inside the container starts powershell.exe
    /// directly with its output redirected; the child's exit code and output come back unchanged, and the child's
    /// PSModulePath is exactly the pinned system folders (Windows PowerShell adds no relative personal entry).
    /// </summary>
    [Fact]
    public async Task AChildPowerShellStartedDirectlyInsideTheContainerKeepsItsExitCodeAndThePinnedModulePath()
    {
        SkipUnlessWindowsSandbox();
        var script =
            "$psi = New-Object System.Diagnostics.ProcessStartInfo; " +
            $"$psi.FileName = '{PowerShellExe}'; " +
            "$psi.Arguments = '-NoProfile -NonInteractive -Command \"$env:PSModulePath; exit 7\"'; " +
            "$psi.UseShellExecute = $false; $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true; " +
            "$c = [System.Diagnostics.Process]::Start($psi); $o = $c.StandardOutput.ReadToEnd(); $c.WaitForExit(); " +
            "Write-Output ('@child=' + $c.ExitCode); Write-Output ('@path=' + $o.Trim()); exit 0";
        var (exit, output) = await Run(RealSandboxHost.Script(TargetOs.Windows, "", script));
        Assert.Equal(0, exit);
        Assert.Contains("@child=7", output);
        Assert.Contains("@path=" + AgentPresets.WindowsPowerShellModulePath, output);
        var path = output.Split('\n').Single(l => l.StartsWith("@path=", StringComparison.Ordinal))[6..].Trim();
        Assert.All(path.Split(';'), e => Assert.True(Path.IsPathFullyQualified(e), $"relative module path entry '{e}'"));
    }
}
