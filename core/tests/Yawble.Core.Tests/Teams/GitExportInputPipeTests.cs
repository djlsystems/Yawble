using System.Diagnostics;
using Yawble.Core.Tests.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Real git, host only: a git started by a process whose standard input is a pipe that never closes and has a read
/// pending (the core's own situation) must still finish a bundle. The process under test is a helper
/// (<see cref="StandInTask.GitExport"/>), so the test process's own standard handles are not touched.
/// </summary>
public class GitExportInputPipeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Repo(string dir)
    {
        var repo = Path.Combine(dir, "repo");
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "a.txt"), "a");
        Git(repo, "init", "-q");
        Git(repo, "add", "a.txt");
        Git(repo, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "one");
        return repo;
    }

    private static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var error = p.StandardError.ReadToEndAsync(Ct);
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {args[^1]} failed: {error.Result}");
    }

    /// <summary>Runs the helper with its input pipe held open; true when it ended within <paramref name="limit"/> (else its tree is killed).</summary>
    private static (bool Ended, int ExitCode) RunHelper(string mode, string repo, string bundle, TimeSpan limit)
    {
        using var helper = Process.Start(StandInTask.GitExport(mode, repo, bundle))!;
        _ = helper.StandardOutput.ReadToEndAsync(Ct);
        _ = helper.StandardError.ReadToEndAsync(Ct);
        // The helper's input stays open and nothing is written to it.
        if (helper.WaitForExit(limit)) return (true, helper.ExitCode);
        helper.Kill(entireProcessTree: true);
        helper.WaitForExit();
        return (false, -1);
    }

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "yawble-git-pipe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void TheProductsStarter_BundlesWhileTheCoresInputHasAReadPending()
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, "Host only: starts real programs whose pipes the agent sandbox changes.");
        var dir = NewDir();
        try
        {
            var repo = Repo(dir);
            var bundle = Path.Combine(dir, "out.bundle");
            var (ended, code) = RunHelper(StandInTask.StarterMode, repo, bundle, TimeSpan.FromSeconds(60));
            Assert.True(ended, "the bundle did not finish within 60 seconds");
            Assert.Equal(0, code);
            Assert.True(new FileInfo(bundle).Length > 0);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    [Fact]
    public void AGitThatInheritsTheCoresInput_IsTheOneThatHangs()
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, "Host only: starts real programs whose pipes the agent sandbox changes.");
        var dir = NewDir();
        try
        {
            var repo = Repo(dir);
            var bundle = Path.Combine(dir, "out.bundle");
            // The test passes by waiting out this limit. Keep it well above a normal bundle (under 1 s), so a slow git does not count as a hang.
            var (ended, code) = RunHelper(StandInTask.InheritMode, repo, bundle, TimeSpan.FromSeconds(10));
            Assert.False(ended, $"git finished with code {code}: inheriting the input does not hang here");
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
