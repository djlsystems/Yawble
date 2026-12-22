using System.Diagnostics;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Real git, host only: <see cref="GitRepoBundler.Restore(string, string, string?, string?)"/> when the core was started in a
/// folder that is not in a git repository, as an installed app is. The test process itself runs inside this repository, so a
/// step without a folder of its own is given one outside any repository.
/// </summary>
public class GitRepoBundlerRestoreTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The product's starter, with <paramref name="current"/> in the place of the process's current folder.</summary>
    private sealed class StartedIn(string current) : IGitChildStarter
    {
        private readonly ProcessGitChildStarter _git = new();

        public IGitChild Start(string? cwd, IReadOnlyList<string> args) => _git.Start(cwd ?? current, args);
    }

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var error = p.StandardError.ReadToEndAsync(Ct);
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {args[0]} failed: {error.Result}");
        return output.Trim();
    }

    private static void InFolder(Action<string, GitRepoBundler> test)
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, "Host only: starts real programs whose pipes the agent sandbox changes.");
        var dir = Path.Combine(Path.GetTempPath(), "yawble-git-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            test(dir, new GitRepoBundler(new StartedIn(dir), GitRepoBundler.DefaultNoProgressTimeout, null, TimeSpan.FromMilliseconds(50)));
        }
        finally
        {
            // Git's object files are read-only on Windows.
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, true);
        }
    }

    private static string Repo(string dir)
    {
        var repo = Path.Combine(dir, "source");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "--allow-empty", "-m", "one");
        Git(repo, "branch", "team/alpha");
        return repo;
    }

    [Fact]
    public void ARepositoryIsRestored_WhenTheCoreWasNotStartedInARepository() => InFolder((dir, bundler) =>
    {
        var repo = Repo(dir);
        var bundle = Path.Combine(dir, "repo.bundle");
        bundler.Bundle(repo, bundle, "repo", Ct);
        var dest = Path.Combine(dir, "restored", "repo");

        bundler.Restore(bundle, dest, "alpha", "beta", "repo", Ct);

        var head = Git(repo, "rev-parse", "HEAD");
        Assert.Equal(head, Git(dest, "rev-parse", "refs/heads/main"));
        Assert.Equal(head, Git(dest, "rev-parse", "refs/heads/team/beta"));
        Assert.Equal("", Git(dest, "remote"));
    });

    [Fact]
    public void ADamagedBundleIsRefused_AndLeavesNoRepository() => InFolder((dir, bundler) =>
    {
        var bundle = Path.Combine(dir, "repo.bundle");
        bundler.Bundle(Repo(dir), bundle, "repo", Ct);
        var bytes = File.ReadAllBytes(bundle);
        File.WriteAllBytes(bundle, bytes[..^30]);
        var dest = Path.Combine(dir, "restored", "repo");

        Assert.Throws<InvalidOperationException>(() => bundler.Restore(bundle, dest, null, null, "repo", Ct));

        Assert.False(Directory.Exists(dest));
    });
}
