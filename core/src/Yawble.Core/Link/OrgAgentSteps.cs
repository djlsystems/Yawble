using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Yawble.Core.Sandboxing;

namespace Yawble.Core.Link;

/// <summary>What a yawble-agent task step or its undo came to: the exit code, a one-line summary and the output kept here.</summary>
public sealed record OrgAgentOutcome(int ExitCode, string Summary, string Output);

/// <summary>Runs a "yawble-agent task" step of an org action, and undoes one.</summary>
public interface IOrgAgentSteps
{
    /// <summary>Launches yawble-agent headless for step <paramref name="actionId"/> (<c>&lt;bundleId&gt;.&lt;n&gt;</c>).</summary>
    Task<OrgAgentOutcome> RunAsync(string actionId, OrgAgentTask task, CancellationToken ct);

    /// <summary><c>yawble-agent undo --action &lt;actionId&gt;</c>: exit 0 undone, 3 changed since, 4 no undo data.</summary>
    Task<OrgAgentOutcome> UndoAsync(string actionId, CancellationToken ct);
}

/// <summary>A yawble-agent task's params, read: the prompt, the tools it may use without asking, the folder it starts in.</summary>
public sealed partial record OrgAgentTask(string Prompt, IReadOnlyList<string> AllowTools, string? Folder)
{
    public const int MaxPrompt = 20_000, MaxTools = 50;

    [GeneratedRegex(@"^[A-Za-z0-9_.:\-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ToolForm();

    /// <summary>
    /// <c>agent.run</c>'s params: <c>prompt</c> (required, at most 20 000 characters), <c>allowTools</c> (optional, up
    /// to 50 tool names of letters, digits, <c>_ . : -</c>), <c>folder</c> (optional, an absolute path). Null and the
    /// reason when they are not that.
    /// </summary>
    public static (OrgAgentTask? Task, string? Problem) Read(JsonObject p)
    {
        if (OrgStepRules.Text(p["prompt"]) is not { } prompt || prompt.Trim().Length == 0) return (null, "agent.run needs a prompt");
        if (prompt.Length > MaxPrompt) return (null, $"agent.run's prompt is longer than {MaxPrompt} characters");
        var tools = new List<string>();
        if (p["allowTools"] is { } t)
        {
            if (t is not JsonArray a || a.Count > MaxTools) return (null, $"agent.run's allowTools is a list of at most {MaxTools} tool names");
            foreach (var item in a)
            {
                if (OrgStepRules.Text(item) is not { } name || !ToolForm().IsMatch(name)) return (null, "agent.run's allowTools holds a name that is not a tool name");
                tools.Add(name);
            }
        }
        string? folder = null;
        if (p["folder"] is { } f)
        {
            if (OrgStepRules.Text(f) is not { } path || path.IndexOf('\0') >= 0 || !Path.IsPathFullyQualified(path))
                return (null, "agent.run's folder is not an absolute path");
            folder = path;
        }
        return (new OrgAgentTask(prompt, tools, folder), null);
    }
}

/// <summary>
/// yawble-agent as an org action runs it, on this computer as the person (not in a team's sandbox: its file edits are
/// the action's, and <c>yawble-agent undo</c> puts them back). A task is
/// <c>yawble-agent --no-update-check --output-format stream-json --allow-tools &lt;tools&gt; --action-id &lt;bundleId&gt;.&lt;n&gt; --journal -p &lt;prompt&gt;</c>
/// with <c>YAWBLE_INSTANCE_ID</c> set to this computer's instance id and, while a managed computer policy is applied,
/// <c>YAWBLE_AGENT_POLICY</c> (<see cref="PolicyEnvironment"/>); when that policy's file cannot be written the task is
/// refused before any process starts. An undo is <c>yawble-agent undo --action &lt;id&gt;</c>, never refused for that.
/// Both are given at most <see cref="Limit"/>; the output is kept up to <see cref="MaxOutput"/> characters.
/// </summary>
public sealed class YawbleAgentSteps(Func<string?> binary, Func<string?> instanceId) : IOrgAgentSteps
{
    public const string InstanceVariable = "YAWBLE_INSTANCE_ID";
    public const int MaxOutput = 64_000;
    public static readonly TimeSpan DefaultLimit = TimeSpan.FromHours(1);

    public TimeSpan Limit { get; init; } = DefaultLimit;

    /// <summary>
    /// More of the launch's environment, applied after <c>YAWBLE_INSTANCE_ID</c> and before the process starts. It returns
    /// null to go ahead, or why the launch must not start: a task launch is then refused (exit -1 with that reason as its
    /// summary, which the run handler sends as <c>agent_failed</c>) and no process starts. The core sets it to
    /// <see cref="PolicyEnvironment"/>, so each launch gets the computer policy's file while a managed one is applied and a
    /// task is not started without it.
    /// </summary>
    public Func<IDictionary<string, string?>, string?>? Environment { get; set; }

    /// <summary>The file an org launch's <c>YAWBLE_AGENT_POLICY</c> names, in the core's data folder.</summary>
    public const string PolicyFileName = "org-agent-policy.json";

    /// <summary>
    /// The computer policy for each launch: while <paramref name="file"/> gives one (a managed policy, agent.* keys only,
    /// in the shape of the cloud's GET /api/agent/policy), it is written fresh to <paramref name="path"/> and
    /// <c>YAWBLE_AGENT_POLICY</c> names it; otherwise (none applied, or one that manages nothing) the variable is removed,
    /// also one this process inherited, and the file from an earlier launch is deleted (a failed delete is only logged).
    /// When a managed policy's file cannot be written the variable is removed, the earlier file deleted, and the reason
    /// returned, so a task launch fails closed rather than run without the org's policy.
    /// </summary>
    public static Func<IDictionary<string, string?>, string?> PolicyEnvironment(Func<YawbleAgentPolicyFile?> file, string path, Action<string>? log = null) => env =>
    {
        string? refusal = null;
        if (file() is { } policy)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + ".tmp";
                File.WriteAllText(temp, policy.Content);
                File.Move(temp, path, overwrite: true);
                env[AgentPresets.YawbleAgentPolicyVariable] = path;
                return null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                log?.Invoke($"Org actions: {PolicyFileName} not written, an agent task is not started (an undo goes ahead without the policy): {e.Message}");
                refusal = $"The computer policy could not be written to {PolicyFileName}, so Yawble Agent was not started: {e.Message}";
            }
        }
        env.Remove(AgentPresets.YawbleAgentPolicyVariable);
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"Org actions: {PolicyFileName} not deleted: {e.Message}");
        }
        return refusal;
    };

    /// <summary>The arguments of a task launch.</summary>
    public static IReadOnlyList<string> RunArguments(string actionId, OrgAgentTask task) =>
    [
        "--no-update-check", "--output-format", "stream-json",
        "--allow-tools", string.Join(',', task.AllowTools),
        "--action-id", actionId, "--journal",
        "-p", task.Prompt,
    ];

    public static IReadOnlyList<string> UndoArguments(string actionId) => ["undo", "--action", actionId];

    public Task<OrgAgentOutcome> RunAsync(string actionId, OrgAgentTask task, CancellationToken ct) =>
        LaunchAsync(RunArguments(actionId, task), task.Folder, ResultLine, refusable: true, ct);

    // An undo is never refused for an environment problem: putting an action's edits back must still work when the
    // policy file cannot be written, so it launches with no YAWBLE_AGENT_POLICY.
    public Task<OrgAgentOutcome> UndoAsync(string actionId, CancellationToken ct) =>
        LaunchAsync(UndoArguments(actionId), null, FirstJsonLine, refusable: false, ct);

    private async Task<OrgAgentOutcome> LaunchAsync(IReadOnlyList<string> args, string? folder, Func<string, string?> summaryOf, bool refusable, CancellationToken ct)
    {
        if (binary() is not { } exe || !File.Exists(exe))
            return new OrgAgentOutcome(-1, "Yawble Agent is not installed on this computer", "");
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            WorkingDirectory = folder is not null && Directory.Exists(folder) ? folder : System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment[InstanceVariable] = instanceId() ?? "";
        if (Environment?.Invoke(psi.Environment) is { } refusal && refusable)
            return new OrgAgentOutcome(-1, refusal, "");
        using var process = new Process { StartInfo = psi };
        var output = new StringBuilder();
        var errors = new StringBuilder();
        void Keep(StringBuilder into, string? line)
        {
            if (line is null) return;
            lock (into)
            {
                if (into.Length < MaxOutput) into.Append(line).Append('\n');
            }
        }
        process.OutputDataReceived += (_, e) => Keep(output, e.Data);
        process.ErrorDataReceived += (_, e) => Keep(errors, e.Data);
        try
        {
            if (!process.Start()) return new OrgAgentOutcome(-1, "Yawble Agent could not be started", "");
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new OrgAgentOutcome(-1, $"Yawble Agent could not be started ({e.GetType().Name})", "");
        }
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            ct.ThrowIfCancellationRequested();
            return new OrgAgentOutcome(-1, $"Yawble Agent did not finish within {Limit.TotalMinutes:0} minutes", Cut(output.ToString()));
        }
        // The streams' last lines.
        process.WaitForExit();
        string text;
        lock (output) text = output.ToString();
        string err;
        lock (errors) err = errors.ToString();
        var all = Cut(text + (err.Length > 0 ? "\n" + err : ""));
        var summary = summaryOf(text) ?? LastLine(err) ?? LastLine(text) ?? $"Yawble Agent ended with exit code {process.ExitCode}";
        return new OrgAgentOutcome(process.ExitCode, summary, all);
    }

    private static string Cut(string s) => ActionDeliveryClient.Cut(s, MaxOutput);

    private static string? LastLine(string s) => s.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();

    /// <summary>The stream-json <c>result</c> line's text (its <c>result</c>, else its <c>summary</c>).</summary>
    internal static string? ResultLine(string stdout)
    {
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Reverse())
        {
            if (Parse(line) is { } o && OrgStepRules.Text(o["type"]) == "result")
                return OrgStepRules.Text(o["result"]) ?? OrgStepRules.Text(o["summary"]);
        }
        return null;
    }

    /// <summary>The undo's one JSON line: its <c>summary</c> or <c>message</c>, else the line as written.</summary>
    internal static string? FirstJsonLine(string stdout)
    {
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Parse(line) is { } o) return OrgStepRules.Text(o["summary"]) ?? OrgStepRules.Text(o["message"]) ?? line;
        }
        return null;
    }

    private static JsonObject? Parse(string line)
    {
        if (!line.StartsWith('{')) return null;
        try { return JsonNode.Parse(line) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
