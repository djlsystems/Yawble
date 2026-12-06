using System.Reflection;
using System.Text.Json.Nodes;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using PolicyMember = Yawble.Core.Policy.MemberRef;

namespace Yawble.Core.Scripts;

/// <summary>
/// One script run as a launch: the script member's real launch (its layout, effective policy, gateway, run token and
/// compiled request, as for an agent of its team) with only the command line swapped for <c>node &lt;main&gt;</c>.
/// The script's files, with the Yawble module beside them, are copied into the member's own workspace for the run and
/// removed after it, so a run can change neither the saved script nor another run's copy.
/// </summary>
/// <param name="exported">A folder of the files to run (a saved version, or the working files).</param>
/// <param name="main">The entry file inside it (script.json's main).</param>
/// <param name="output">Given the run's output as it arrives.</param>
/// <param name="debug">
/// A Debug run: Node.js starts the module's debug entry (<see cref="DebugEntry"/>) with YAWBLE_SCRIPT_DEBUG=1 and the
/// main file's name in YAWBLE_SCRIPT_MAIN. The entry starts a helper thread inside the run's own process that sets the
/// breakpoints and talks to the app over the run's bus, then imports the main file. No port is opened and Node.js gets
/// no inspect option: the sandbox is the same as for any run.
/// </param>
/// <param name="errorOutput">Given the run's standard error apart; null: it goes to <paramref name="output"/> with standard output.</param>
public sealed class ScriptLaunch(string exported, string main, INodeProgram node, Action<ReadOnlyMemory<byte>> output, bool debug = false,
    Action<ReadOnlyMemory<byte>>? errorOutput = null) : ILaunchProbe
{
    /// <summary>In the member's workspace: one folder per run (its run key) under this.</summary>
    public const string RunFolderName = ".yawble-script";

    /// <summary>The module's files, embedded in the core (Scripts/Module/yawble).</summary>
    public static readonly IReadOnlyList<string> ModuleFiles = ["index.js", "package.json", DebugEntry, "debug-worker.js", "debug-core.js"];

    /// <summary>The module's file a Debug run starts with, in place of the script's main file.</summary>
    public const string DebugEntry = "debug-boot.js";

    private const string ResourcePrefix = "Yawble.Core.ScriptModule.";

    public IReadOnlyList<PolicyMember> ExtraMembers => [];
    public LaunchMember? Synthetic => null;

    /// <summary>
    /// The launch's own bound, the longest any script run goes: 30 days. A script's own timeout is its runner's to keep
    /// (it ends a run that passes it). The sandbox takes its limit as milliseconds in 32 bits (at most 49 days).
    /// </summary>
    public static readonly TimeSpan Longest = TimeSpan.FromDays(30);

    public TimeSpan MaxWall => Longest;
    public bool OwnWallClock => true;
    public Action<ReadOnlyMemory<byte>>? Output => output;
    public Action<ReadOnlyMemory<byte>>? ErrorOutput => errorOutput;

    /// <summary>The launch's run key, once the launch reached <see cref="Rewrite"/> (the live run in the registry: Stop).</summary>
    public string? RunKey { get; private set; }

    /// <summary>Where this run's copy of the script is, once made.</summary>
    public string? RunFolder { get; private set; }

    private string? _workspace;

    public JsonObject Rewrite(LaunchProbeContext context)
    {
        var layout = context.Layout;
        var found = node.Find(layout.Os, layout.HostToolFolders) ?? throw new LaunchProbeRefusedException(NodeProgram.MissingMessage);
        if (found.Version < NodeProgram.Minimum) throw new LaunchProbeRefusedException(NodeProgram.TooOldMessage(found.Version));

        RunKey = context.RunKey;
        var folder = Path.Combine(layout.Workspace, RunFolderName, context.RunKey);
        // The member's runs write its workspace: the run's folder is made only below plain folders, never through a link.
        Ops.HostWrites.CreateDirectory(layout.Workspace, folder);
        _workspace = layout.Workspace;
        RunFolder = folder;
        CopyTree(exported, folder);
        WriteModule(Path.Combine(folder, "node_modules", "yawble"));
        var entry = Path.Combine(folder, main.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(entry)) throw new LaunchProbeRefusedException($"the script's main file {main} is not there");
        var data = Path.Combine(layout.Workspace, "data");
        Ops.HostWrites.CreateDirectory(layout.Workspace, data);

        var request = (JsonObject)context.Request.DeepClone();
        var process = (JsonObject)request["process"]!;
        process["commandLine"] = CommandLine.Join(layout.Os, [found.Path, debug ? Path.Combine(folder, "node_modules", "yawble", DebugEntry) : entry]);
        // A minute past the supervisor's own limit, so the supervisor ends an overlong run and records why.
        process["timeout"] = (long)(MaxWall + TimeSpan.FromMinutes(1)).TotalMilliseconds;
        var env = (JsonArray)process["env"]!;
        var added = new Dictionary<string, string> { ["YAWBLE_SCRIPT"] = "1", ["YAWBLE_SCRIPT_DATA"] = data };
        // Set for a Debug run, and taken out of any other run's environment: nothing else turns breakpoints on.
        string[] debugOnly = ["YAWBLE_SCRIPT_DEBUG", "YAWBLE_SCRIPT_MAIN"];
        if (debug) (added[debugOnly[0]], added[debugOnly[1]]) = ("1", main.Replace('\\', '/'));
        for (var i = env.Count - 1; i >= 0; i--)
            if (env[i]?.GetValue<string>() is { } pair && pair.Split('=', 2)[0] is { } name && (added.ContainsKey(name) || debugOnly.Contains(name))) env.RemoveAt(i);
        foreach (var (name, value) in added) env.Add($"{name}={value}");
        return request;
    }

    /// <summary>
    /// Removes this run's copy of the script (after the launch returned, however it ended). Nothing is removed through
    /// a link the run left where its folder is.
    /// </summary>
    public void CleanUp()
    {
        if (RunFolder is not { } folder || _workspace is not { } workspace) return;
        if (Ops.PathLinks.FirstLink(workspace, Path.GetRelativePath(workspace, folder)) is not null || !Directory.Exists(folder)) return;
        try { Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)), overwrite: true);
    }

    /// <summary>Writes the Yawble module where <c>import ... from 'yawble'</c> finds it from the script's files.</summary>
    public static void WriteModule(string folder)
    {
        Directory.CreateDirectory(folder);
        var assembly = typeof(ScriptLaunch).Assembly;
        foreach (var name in ModuleFiles)
        {
            using var resource = assembly.GetManifestResourceStream(ResourcePrefix + name)
                ?? throw new InvalidOperationException($"the Yawble module's {name} is not in this build");
            using var file = File.Create(Path.Combine(folder, name));
            resource.CopyTo(file);
        }
    }
}
