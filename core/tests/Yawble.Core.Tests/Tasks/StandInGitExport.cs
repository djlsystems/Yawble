using System.Diagnostics;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// The stand-in that is the core as far as git can tell: a process whose own standard input is a pipe that never closes,
/// with a read pending on it (as Program.cs keeps on the pipe from the window), which then bundles a repository with git.
/// It runs in a process of its own so the test process's standard handles are never touched.
/// </summary>
internal static partial class StandInTask
{
    /// <summary>Followed by the mode (<see cref="InheritMode"/> or <see cref="StarterMode"/>), a repository and a bundle file.</summary>
    public const string GitExportArgument = "--stand-in-git-export";

    /// <summary>git started as before the fix: it inherits this process's standard input.</summary>
    public const string InheritMode = "inherit";

    /// <summary>git started by the product's <see cref="ProcessGitChildStarter"/>.</summary>
    public const string StarterMode = "starter";

    /// <summary>The helper that, with a pending read on its input, bundles <paramref name="repo"/> into <paramref name="bundle"/> by <paramref name="mode"/>.</summary>
    public static ProcessStartInfo GitExport(string mode, string repo, string bundle)
    {
        var start = Self(GitExportArgument, mode, repo, bundle);
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        return start;
    }

    private static int RunGitExport(string mode, string repo, string bundle)
    {
        // The pending read, on a thread of its own, on the pipe this process was started with.
        var reader = new Thread(() =>
        {
            using var stdin = Console.OpenStandardInput();
            var buffer = new byte[256];
            while (stdin.Read(buffer, 0, buffer.Length) > 0) { }
        }) { IsBackground = true };
        reader.Start();
        Thread.Sleep(500);

        if (mode == StarterMode)
        {
            new GitRepoBundler().Bundle(repo, bundle, "repo", CancellationToken.None);
            Console.Out.WriteLine("bundled");
            return 0;
        }

        var psi = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = repo };
        foreach (var a in new[] { "bundle", "create", "--progress", bundle, "--all" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        Console.Out.WriteLine("bundled");
        return p.ExitCode;
    }
}
