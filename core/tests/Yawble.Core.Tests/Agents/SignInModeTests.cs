using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Launch;
using Yawble.Core.Sandboxing;
using Yawble.Core.Tests.Guardrail;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// Where an agent's model sign-in is during its runs, as the UI is told (agents.commandLine signInMode): "held" when the
/// gateway holds it, "copied" when the sign-in itself is inside the run. With the app's own wiring (HostSignInModes).
/// </summary>
public class SignInModeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class NoTerminal : IUpdateTerminal
    {
        public void Open(string title, IReadOnlyList<string> command) => throw new InvalidOperationException("no terminal in this test");
    }

    [Fact]
    public void TheHostSignInModesAreCopied_AndEveryOtherModeIsHeld()
    {
        foreach (var mode in Enum.GetValues<CredentialMode>())
            Assert.Equal(AgentPresets.IsHostSignIn(mode) || mode == CredentialMode.GrokUnifiedSignInCopyTrial ? AgentPresets.SignInCopied : AgentPresets.SignInHeld, AgentPresets.SignInMode(mode));
        Assert.Equal("held", AgentPresets.SignInMode(CredentialMode.CodexGatewaySignIn));
        Assert.Equal("held", AgentPresets.SignInMode(CredentialMode.ClaudeSubscription));
        Assert.Equal("copied", AgentPresets.SignInMode(CredentialMode.CodexHostSignIn));
        Assert.Equal("copied", AgentPresets.SignInMode(CredentialMode.AntigravityHostSignIn));
    }

    [Theory]
    [InlineData("claude", "held")]
    [InlineData("grok", "held")]
    [InlineData("codex", "held")]
    [InlineData("copilot", "held")]
    [InlineData("antigravity", "copied")]
    public async Task TheCommandLineRpc_SaysWhereTheAgentsSignInIs_ForTheAgentAndEachRunKind(string cli, string expected)
    {
        await using var kit = GuardrailKit.Create();
        var launcher = kit.Launcher(new ScriptedBackend(), new HostSignInModes());
        var rpc = new AgentInfoRpc(launcher, new AgentDefaultsStore(kit.ConnectionString), new ModelCatalog(), kit.Host.Clis, kit.Records,
            new SqliteMemberDirectory(kit.ConnectionString), new NoTerminal());

        var shown = (await rpc.DispatchAsync("agents.commandLine", new JsonObject { ["cli"] = cli }, Ct))!;

        Assert.Equal(expected, shown["signInMode"]!.GetValue<string>());
        // A Codex terminal session is held like its headless runs; Antigravity has its sign-in inside both.
        Assert.Equal(expected, shown["headless"]!["signInMode"]!.GetValue<string>());
        Assert.Equal(expected, shown["interactive"]!["signInMode"]!.GetValue<string>());
    }
}
