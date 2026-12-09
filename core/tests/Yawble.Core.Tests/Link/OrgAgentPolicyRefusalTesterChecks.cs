using Yawble.Core.Link;
using Yawble.Core.Sandboxing;
using Xunit;

namespace Yawble.Core.Tests.Link;

/// <summary>
/// Tester checks of an org agent launch whose computer policy file cannot be written: the app log line, the refusal of a
/// task with no process started, an undo still launching with no variable, no policy still launching, and a good write
/// giving the variable with the policy's content.
/// </summary>
public class OrgAgentPolicyRefusalTesterChecks
{
    private const string Cause = "The computer policy could not be written to org-agent-policy.json, so Yawble Agent was not started: ";
    private const string LogStart = "Org actions: org-agent-policy.json not written, an agent task is not started (an undo goes ahead without the policy): ";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly YawbleAgentPolicyFile Policy = new("inst_Q1w2E3r4", "{\"managed\":true,\"version\":3}");

    private static (string Dir, string PolicyPath) NewDir()
    {
        var dir = Path.Combine(TestTemp.Root, "yawble-orgpolicy-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return (dir, Path.Combine(dir, YawbleAgentSteps.PolicyFileName));
    }

    [Fact]
    public void ManagedPolicyUnwritable_ReturnsTheCause_LogsTheLine_RemovesInheritedVariableAndEarlierFile()
    {
        var (_, path) = NewDir();
        Directory.CreateDirectory(path + ".tmp");
        File.WriteAllText(path, "{\"stale\":true}");
        var log = new List<string>();
        var env = new Dictionary<string, string?> { [AgentPresets.YawbleAgentPolicyVariable] = "C:\\inherited.json" };

        var refusal = YawbleAgentSteps.PolicyEnvironment(() => Policy, path, log.Add)(env);

        Assert.NotNull(refusal);
        Assert.StartsWith(Cause, refusal, StringComparison.Ordinal);
        Assert.True(refusal!.Length > Cause.Length, refusal);
        Assert.False(env.ContainsKey(AgentPresets.YawbleAgentPolicyVariable));
        Assert.False(File.Exists(path));
        var line = Assert.Single(log);
        Assert.StartsWith(LogStart, line, StringComparison.Ordinal);
        Assert.True(line.Length > LogStart.Length, line);
    }

    [Fact]
    public void NoPolicyOrNothingManaged_UnwritablePath_GoesAhead_WithNoVariable()
    {
        var (_, path) = NewDir();
        Directory.CreateDirectory(path + ".tmp");
        var log = new List<string>();
        var env = new Dictionary<string, string?> { [AgentPresets.YawbleAgentPolicyVariable] = "C:\\inherited.json" };

        Assert.Null(YawbleAgentSteps.PolicyEnvironment(() => null, path, log.Add)(env));
        Assert.False(env.ContainsKey(AgentPresets.YawbleAgentPolicyVariable));
        Assert.Empty(log);
    }

    [Fact]
    public void GoodWrite_GivesTheVariable_WithThePolicyContent()
    {
        var (_, path) = NewDir();
        var log = new List<string>();
        var env = new Dictionary<string, string?>();

        Assert.Null(YawbleAgentSteps.PolicyEnvironment(() => Policy, path, log.Add)(env));
        Assert.Equal(path, env[AgentPresets.YawbleAgentPolicyVariable]);
        Assert.Equal(Policy.Content, File.ReadAllText(path));
        Assert.False(File.Exists(path + ".tmp"));
        Assert.Empty(log);
    }

    [Fact]
    public async Task Launch_TaskRefusedWithNoProcess_UndoStillRuns_NoPolicyStillRuns()
    {
        var (dir, path) = NewDir();
        var exe = FakeAgentBinary.Make(dir);
        Directory.CreateDirectory(path + ".tmp");
        YawbleAgentPolicyFile? applied = Policy;
        var log = new List<string>();
        var policyEnv = YawbleAgentSteps.PolicyEnvironment(() => applied, path, log.Add);
        var sawVariable = new List<bool>();
        var agent = new YawbleAgentSteps(() => exe, () => "inst_Q1w2E3r4")
        {
            Environment = env =>
            {
                env["FAKE_RUN_EXIT"] = "0";
                env["FAKE_UNDO_EXIT"] = "0";
                var r = policyEnv(env);
                sawVariable.Add(env.ContainsKey(AgentPresets.YawbleAgentPolicyVariable));
                return r;
            },
        };
        var args = Path.Combine(dir, "args.txt");

        // Managed policy, unwritable: the task is refused with the cause, and the stand-in never ran.
        var refused = await agent.RunAsync("ab_x.1", new OrgAgentTask("Rename the reports", [], null), Ct);
        Assert.Equal(-1, refused.ExitCode);
        Assert.StartsWith(Cause, refused.Summary, StringComparison.Ordinal);
        Assert.False(File.Exists(args));
        Assert.Single(log);

        // An undo is not refused: it launches, with no variable.
        var undo = await agent.UndoAsync("ab_x.1", Ct);
        Assert.Equal(0, undo.ExitCode);
        Assert.Contains("undo --action ab_x.1", FakeAgentBinary.Read(dir, "args.txt"), StringComparison.Ordinal);
        Assert.False(sawVariable[^1]);
        Assert.Equal(2, log.Count);

        // No policy applied: the same unwritable path does not stop the task, no variable.
        File.Delete(args);
        applied = null;
        var ran = await agent.RunAsync("ab_x.2", new OrgAgentTask("Tidy", [], null), Ct);
        Assert.Equal(0, ran.ExitCode);
        Assert.Contains("--action-id ab_x.2", FakeAgentBinary.Read(dir, "args.txt"), StringComparison.Ordinal);
        Assert.False(sawVariable[^1]);
        Assert.Equal(2, log.Count);
    }
}
