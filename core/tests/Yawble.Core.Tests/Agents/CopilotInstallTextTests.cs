using System.Text.Json.Nodes;
using Yawble.Core.Agents;
using Yawble.Core.Bus;
using Yawble.Core.Ipc;
using Yawble.Core.Launch;
using Yawble.Core.Policy;
using Yawble.Core.Provenance;
using Yawble.Core.Tests.Launch;
using Xunit;

namespace Yawble.Core.Tests.Agents;

/// <summary>
/// The commands a person reads for installing and updating GitHub Copilot: those of their own system and their own kind of
/// install. Off Windows no terminal opens, so the answer names the command. A fake terminal: nothing is installed.
/// </summary>
public class CopilotInstallTextTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class FakeTerminal : IUpdateTerminal
    {
        public List<IReadOnlyList<string>> Opened { get; } = [];
        public void Open(string title, IReadOnlyList<string> command) => Opened.Add(command);
    }

    private readonly FakeTerminal _terminal = new();

    private AgentInfoRpc Rpc(LaunchKit kit, TargetOs os, DetectedCli copilot) =>
        new(kit.Launcher, kit.Defaults, new ModelCatalog(), new FakeCliDetector(copilot), kit.Records, new SqliteMemberDirectory(kit.Db.ConnectionString), _terminal)
        {
            TerminalOs = os,
        };

    private static async Task<string> RefusedAsync(AgentInfoRpc rpc, string method)
    {
        using var _ = Actor.Use(Actor.Window);
        var e = await Assert.ThrowsAsync<RpcException>(() => rpc.DispatchAsync(method, new JsonObject { ["cli"] = "copilot" }, Ct));
        Assert.Equal("unavailable", e.Code);
        return e.Message;
    }

    [Theory]
    [InlineData(TargetOs.MacOS)]
    [InlineData(TargetOs.Linux)]
    public void OffWindows_TheInstallHelpNamesGitHubsWaysThere_AndNotWinGet(TargetOs os)
    {
        var help = new CopilotDetector().InstallHelp(os);
        Assert.Contains("curl -fsSL https://gh.io/copilot-install | bash", help);
        Assert.Contains("brew install --cask copilot-cli", help);
        Assert.Contains("npm install -g @github/copilot", help);
        Assert.Contains("/login", help);
        Assert.DoesNotContain("winget", help);
    }

    [Fact]
    public void OnWindows_TheInstallHelpIsAsBefore()
    {
        Assert.Equal("Install GitHub Copilot CLI yourself (with Node.js 22+: npm install -g @github/copilot; or winget install GitHub.Copilot), then "
            + "sign in once in your own terminal: run 'copilot' and type /login. Then reopen this dialog. Official page: https://github.com/features/copilot/cli",
            new CopilotDetector().InstallHelp(TargetOs.Windows));
    }

    [Theory]
    [InlineData(TargetOs.MacOS)]
    [InlineData(TargetOs.Linux)]
    public async Task OffWindows_InstallOpensNoTerminal_AndNamesTheCommand(TargetOs os)
    {
        await using var kit = await LaunchKit.StartAsync();
        var said = await RefusedAsync(Rpc(kit, os, TestClis.Missing("copilot")), "agents.install");
        Assert.EndsWith("run this in your own terminal: curl -fsSL https://gh.io/copilot-install | bash", said);
        Assert.Empty(_terminal.Opened);
    }

    public static TheoryData<string, string, string> Updates => new()
    {
        { "/usr/local/lib/node_modules/@github/copilot/npm-loader.js", "npm", "npm install -g @github/copilot" },
        { "/opt/homebrew/Caskroom/copilot-cli/1.0.73/copilot", "homebrew", "brew upgrade --cask copilot-cli" },
        { "/opt/homebrew/Caskroom/copilot-cli@prerelease/1.0.74/copilot", "homebrew", "brew upgrade --cask copilot-cli@prerelease" },
        { "/home/u/.local/bin/copilot", "native", "copilot update" },
        { "/usr/local/bin/copilot", "native", "curl -fsSL https://gh.io/copilot-install | sudo bash" },
        { "/home/u/.local/share/gh/copilot/copilot", "native", "gh copilot --remove, then gh copilot" },
        { "/data/xdg/gh/copilot/copilot", "native", "gh copilot --remove, then gh copilot" },
        { "/usr/bin/copilot", "other", "Update GitHub Copilot the way you installed it." },
    };

    [Theory]
    [MemberData(nameof(Updates))]
    public async Task OffWindows_UpdateOpensNoTerminal_AndNamesTheWayThatFitsTheInstall(string exe, string kind, string way)
    {
        await using var kit = await LaunchKit.StartAsync();
        foreach (var os in new[] { TargetOs.MacOS, TargetOs.Linux })
        {
            var said = await RefusedAsync(Rpc(kit, os, TestClis.Found("copilot", exe, [], [], kind)), "agents.checkForUpdates");
            Assert.StartsWith("The app opens a terminal for an update on Windows only. ", said);
            Assert.EndsWith(way, said);
            // The GitHub CLI's copy: that Copilot can update it is not documented, so it is not said.
            if (CopilotDetector.IsGhCopy(exe)) Assert.DoesNotContain("copilot update", said);
        }
        Assert.Empty(_terminal.Opened);
    }

    [Fact]
    public async Task OnWindows_BothOpenATerminalAsBefore()
    {
        await using var kit = await LaunchKit.StartAsync();
        using var _ = Actor.Use(Actor.Window);
        var p = new JsonObject { ["cli"] = "copilot" };
        await Rpc(kit, TargetOs.Windows, TestClis.Missing("copilot")).DispatchAsync("agents.install", p, Ct);
        await Rpc(kit, TargetOs.Windows, TestClis.Found("copilot", @"C:\c\copilot.exe", [], [], "winget")).DispatchAsync("agents.checkForUpdates", p, Ct);
        Assert.Equal(["winget install --id GitHub.Copilot --exact --source winget", @"C:\c\copilot.exe update"], _terminal.Opened.Select(c => string.Join(' ', c)));
    }
}
