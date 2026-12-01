namespace Yawble.Core.Bus;

// Compiled into Debug and test builds only: a Release core has no TestRunners/ folder (Yawble.Core.csproj).

/// <summary>Test-only runner (no sandbox, no CLI). Hang: runs until the core stops. Complete: a member hands back, then the run ends.</summary>
public sealed class FakeAgentRunner(FakeAgentRunner.Mode mode) : IAgentRunner
{
    public enum Mode { Hang, Complete }

    public async Task<RunResult> RunAsync(RunContext run, CancellationToken ct)
    {
        if (mode == Mode.Hang)
        {
            await Task.Delay(Timeout.Infinite, ct);
        }
        if (run.Member.Role == MemberRole.Member) await run.HandbackAsync($"fake run {run.RunId} done", ct);
        return RunResult.Ok;
    }
}
