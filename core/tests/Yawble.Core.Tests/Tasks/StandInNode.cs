using System.Diagnostics;
using Yawble.Core.Scripts;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// Stand-ins for <c>node --version</c>: a program that never exits, one that exits while a child keeps its output open,
/// one that answers, and (host only) the core as far as node can tell: a process whose own standard input is a pipe that
/// never closes with a read pending, which asks for the version of a real node.
/// </summary>
internal static partial class StandInTask
{
    /// <summary>Followed by a mode (<see cref="NeverMode"/>, <see cref="ChildMode"/>, <see cref="AnswerMode"/>, <see cref="LingerMode"/>, <see cref="ProductNodeMode"/> or <see cref="InheritNodeMode"/>) and its arguments.</summary>
    public const string NodeArgument = "--stand-in-node";

    /// <summary>Never exits (it ends itself after a minute so a missed kill leaves nothing behind).</summary>
    public const string NeverMode = "never";

    /// <summary>Starts a child that keeps the output open for a while, then exits at once.</summary>
    public const string ChildMode = "child";

    /// <summary>Prints the version in its argument and exits.</summary>
    public const string AnswerMode = "answer";

    /// <summary>Only keeps the output open for a while; the child of <see cref="ChildMode"/>.</summary>
    public const string LingerMode = "linger";

    /// <summary>With a read pending on its input, asks <see cref="NodeProgram.VersionOf(string)"/> for the node in its argument.</summary>
    public const string ProductNodeMode = "product";

    /// <summary>With a read pending on its input, starts the node in its argument the old way: nothing redirected but the output.</summary>
    public const string InheritNodeMode = "inherit";

    /// <summary>What to start for a node stand-in in <paramref name="mode"/>; the program path of the ask is not used.</summary>
    public static ProcessStartInfo Node(string mode, params string[] rest)
    {
        var start = Self([NodeArgument, mode, .. rest]);
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        return start;
    }

    private static int RunNode(string mode, string[] rest)
    {
        switch (mode)
        {
            case NeverMode:
                Thread.Sleep(TimeSpan.FromMinutes(1));
                return 0;
            case LingerMode:
                Thread.Sleep(TimeSpan.FromSeconds(20));
                return 0;
            case ChildMode:
                {
                    // The child inherits this process's output, so it holds the pipe after this process is gone.
                    var child = Self(NodeArgument, LingerMode);
                    child.RedirectStandardInput = false;
                    child.RedirectStandardOutput = false;
                    child.RedirectStandardError = false;
                    Process.Start(child);
                    Console.Out.WriteLine("v22.0.0");
                    Console.Out.Flush();
                    return 0;
                }
            case AnswerMode:
                Console.Out.WriteLine(rest.Length > 0 ? rest[0] : "v22.1.0");
                return 0;
        }

        // Host helpers: the pending read, on a thread of its own, on the pipe this process was started with.
        var reader = new Thread(() =>
        {
            using var stdin = Console.OpenStandardInput();
            var buffer = new byte[256];
            while (stdin.Read(buffer, 0, buffer.Length) > 0) { }
        }) { IsBackground = true };
        reader.Start();
        Thread.Sleep(500);

        var node = rest[0];
        if (mode == ProductNodeMode)
        {
            var version = NodeProgram.VersionOf(node);
            Console.Out.WriteLine(version is null ? "none" : version.ToString());
            return version is null ? 1 : 0;
        }

        var psi = new ProcessStartInfo(node, "--version") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        Console.Out.WriteLine(output.Result.Trim());
        return p.ExitCode;
    }
}
