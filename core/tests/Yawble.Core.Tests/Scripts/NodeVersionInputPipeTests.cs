using System.Diagnostics;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Scripts;

/// <summary>
/// The Node.js version check: one limit covers the exit and the output, a timeout is asked again, an answer is remembered.
/// The first tests start a stand-in program with a short limit; the last two are host only and start a real node from a
/// helper process whose input is a pipe that never closes, with a read pending (the core's own situation).
/// </summary>
public class NodeVersionInputPipeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly TimeSpan Short = TimeSpan.FromSeconds(2);

    private static string NewPath() => Path.Combine(TestTemp.Root, "yawble-node-" + Guid.NewGuid().ToString("N"), "node");

    private static Func<string, ProcessStartInfo> Start(string mode, params string[] rest) => _ => StandInTask.Node(mode, rest);

    [Fact]
    public void ANodeThatNeverExits_GivesNullWithinTheLimit()
    {
        var clock = Stopwatch.StartNew();
        Assert.Null(NodeProgram.VersionOf(NewPath(), Short, Start(StandInTask.NeverMode)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"the ask took {clock.Elapsed}");
    }

    [Fact]
    public void ANodeThatExitsWhileAChildKeepsItsOutputOpen_GivesNullWithinTheLimit()
    {
        var clock = Stopwatch.StartNew();
        Assert.Null(NodeProgram.VersionOf(NewPath(), Short, Start(StandInTask.ChildMode)));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"the ask took {clock.Elapsed}");
    }

    [Fact]
    public void ATimeout_IsAskedAgainNextTime()
    {
        var path = NewPath();
        Assert.Null(NodeProgram.VersionOf(path, Short, Start(StandInTask.NeverMode)));
        Assert.Equal(new Version(22, 3, 1), NodeProgram.VersionOf(path, TimeSpan.FromSeconds(30), Start(StandInTask.AnswerMode, "v22.3.1")));
    }

    [Fact]
    public void ANormalAnswer_IsParsedAndRemembered()
    {
        var path = NewPath();
        Assert.Equal(new Version(22, 3, 1), NodeProgram.VersionOf(path, TimeSpan.FromSeconds(30), Start(StandInTask.AnswerMode, "v22.3.1")));
        // Asked again, the stand-in that never exits is not started: the remembered answer comes back.
        var clock = Stopwatch.StartNew();
        Assert.Equal(new Version(22, 3, 1), NodeProgram.VersionOf(path, Short, Start(StandInTask.NeverMode)));
        Assert.True(clock.Elapsed < Short);
    }

    [Fact]
    public void AnAnswerThatIsNotAVersion_IsRemembered()
    {
        var path = NewPath();
        Assert.Null(NodeProgram.VersionOf(path, TimeSpan.FromSeconds(30), Start(StandInTask.AnswerMode, "not a version")));
        Assert.Null(NodeProgram.VersionOf(path, TimeSpan.FromSeconds(30), Start(StandInTask.AnswerMode, "v22.3.1")));
    }

    private static string? FindNode()
    {
        var name = OperatingSystem.IsWindows() ? "node.exe" : "node";
        foreach (var folder in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var path = Path.Combine(folder.Trim('"'), name);
                if (File.Exists(path)) return path;
            }
            catch (ArgumentException) { }
        }
        return null;
    }

    /// <summary>Runs the helper with its input pipe held open; Ended is false when it did not finish within <paramref name="limit"/> (its tree is killed).</summary>
    private static (bool Ended, int ExitCode, string Output, TimeSpan Took) RunHelper(string mode, string node, TimeSpan limit)
    {
        var clock = Stopwatch.StartNew();
        using var helper = Process.Start(StandInTask.Node(mode, node))!;
        var output = helper.StandardOutput.ReadToEndAsync(Ct);
        _ = helper.StandardError.ReadToEndAsync(Ct);
        // The helper's input stays open and nothing is written to it.
        if (helper.WaitForExit(limit))
        {
            helper.WaitForExit();
            return (true, helper.ExitCode, output.Result.Trim(), clock.Elapsed);
        }
        helper.Kill(entireProcessTree: true);
        helper.WaitForExit();
        return (false, -1, "", clock.Elapsed);
    }

    [Fact]
    public void TheProductsAsk_GetsAVersionWhileTheCoresInputHasAReadPending()
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, "Host only: starts real programs whose pipes the agent sandbox changes.");
        var node = FindNode();
        Assert.SkipWhen(node is null, "No node on PATH.");
        var (ended, code, output, took) = RunHelper(StandInTask.ProductNodeMode, node!, TimeSpan.FromSeconds(60));
        Assert.True(ended, "the version check did not finish within 60 seconds");
        Assert.Equal(0, code);
        Assert.True(Version.TryParse(output, out _), $"expected a version, got '{output}' after {took}");
    }

    [Fact]
    public void ANodeThatInheritsTheCoresInput_IsTheOneThatHangs()
    {
        Assert.SkipWhen(SandboxGit.InsideWindowsSandbox, "Host only: starts real programs whose pipes the agent sandbox changes.");
        var node = FindNode();
        Assert.SkipWhen(node is null, "No node on PATH.");
        var (ended, code, output, took) = RunHelper(StandInTask.InheritNodeMode, node!, TimeSpan.FromSeconds(30));
        Assert.False(ended, $"node finished with code {code} ('{output}') after {took}: inheriting the input does not hang here");
    }
}
