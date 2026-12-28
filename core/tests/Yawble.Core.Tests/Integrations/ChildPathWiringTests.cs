using Xunit;
using Yawble.Core.Concierge;
using Yawble.Core.Integrations;
using Yawble.Core.Tasks;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Integrations;

/// <summary>
/// Each caller that starts a person's program prepares the child's PATH through the lookup: extended on a faked macOS host,
/// kept when the person set or named PATH (task, CLI call, MCP server), unchanged on a faked Windows host. No process starts.
/// </summary>
public sealed class ChildPathWiringTests
{
    private const string Extended = "/usr/bin:/opt/homebrew/bin";

    private static CliLookupHost Host(CliLookupOs os) => new(os, () => "/usr/bin", () => null, _ => [], _ => [], _ => false, d => d == "/opt/homebrew/bin");

    private static Dictionary<string, string?> Env(string path = "/usr/bin") => new() { ["PATH"] = path };

    private static TaskProcessOptions Options(bool keep) => new()
    {
        Program = "gh", WorkingDirectory = ".", Environment = new Dictionary<string, string>(), Timeout = TimeSpan.FromSeconds(1), LogPath = "x.log", KeepPath = keep,
    };

    [Fact]
    public void ATaskChildGetsTheFoldersAppendedOnMac()
    {
        var env = Env();
        TaskProcess.PrepareChildPath(env, Options(keep: false), Host(CliLookupOs.Mac));
        Assert.Equal(Extended, env["PATH"]);
    }

    [Fact]
    public void ATaskThatNamesPathKeepsItAsSet()
    {
        var env = Env();
        TaskProcess.PrepareChildPath(env, Options(keep: true), Host(CliLookupOs.Mac));
        Assert.Equal("/usr/bin", env["PATH"]);
    }

    [Fact]
    public void ATaskChildOnWindowsIsUnchanged()
    {
        var env = Env("C:\\bin");
        TaskProcess.PrepareChildPath(env, Options(keep: false), Host(CliLookupOs.Windows));
        Assert.Equal("C:\\bin", env["PATH"]);
    }

    [Fact]
    public void ACliCallGetsTheFoldersAppendedUnlessThePersonSetPath()
    {
        var plain = Env();
        CliRunner.PrepareEnvironment(plain, "/usr/bin/gh", new Dictionary<string, string> { ["A"] = "1" }, Host(CliLookupOs.Mac));
        Assert.Equal(Extended, plain["PATH"]);
        Assert.Equal("1", plain["A"]);
        var set = Env();
        CliRunner.PrepareEnvironment(set, "/usr/bin/gh", new Dictionary<string, string> { ["PATH"] = "/mine" }, Host(CliLookupOs.Mac));
        Assert.Equal("/mine", set["PATH"]);
    }

    [Fact]
    public void ACliCallOnWindowsIsUnchanged()
    {
        var env = Env("C:\\bin");
        CliRunner.PrepareEnvironment(env, "gh", null, Host(CliLookupOs.Windows));
        Assert.Equal("C:\\bin", env["PATH"]);
        Assert.Equal("1", env["CI"]);
    }

    [Fact]
    public void AnMcpServerGetsTheFoldersAppendedUnlessItsEnvironmentHasPath()
    {
        var plain = Env();
        McpClient.PrepareEnvironment(plain, "/usr/bin/node", new Dictionary<string, string> { ["TOKEN"] = "t" }, Host(CliLookupOs.Mac));
        Assert.Equal(Extended, plain["PATH"]);
        var set = Env();
        McpClient.PrepareEnvironment(set, "/usr/bin/node", new Dictionary<string, string> { ["PATH"] = "/mine" }, Host(CliLookupOs.Mac));
        Assert.Equal("/mine", set["PATH"]);
        var windows = Env("C:\\bin");
        McpClient.PrepareEnvironment(windows, "node", null, Host(CliLookupOs.Windows));
        Assert.Equal("C:\\bin", windows["PATH"]);
    }

    [Theory]
    [InlineData("gh", "GH_PROMPT_DISABLED")]
    [InlineData("glab", "NO_PROMPT")]
    [InlineData("az", "AZURE_CORE_NO_COLOR")]
    public void APullRequestCliGetsTheFoldersAndItsNoPromptVariable(string cli, string variable)
    {
        var env = Env();
        PullRequestProviders.PrepareHostEnvironment(env, cli, "/usr/bin/" + cli, Host(CliLookupOs.Mac));
        Assert.Equal(Extended, env["PATH"]);
        Assert.Equal("1", env[variable]);
        var windows = Env("C:\\bin");
        PullRequestProviders.PrepareHostEnvironment(windows, cli, cli, Host(CliLookupOs.Windows));
        Assert.Equal("C:\\bin", windows["PATH"]);
    }

    [Fact]
    public void TheConciergesGhGetsTheFoldersOnMacAndNoneOnWindows()
    {
        var env = Env();
        HostGh.PrepareEnvironment(env, "/usr/bin/gh", Host(CliLookupOs.Mac));
        Assert.Equal(Extended, env["PATH"]);
        Assert.Equal("1", env["GH_PROMPT_DISABLED"]);
        var windows = Env("C:\\bin");
        HostGh.PrepareEnvironment(windows, "gh", Host(CliLookupOs.Windows));
        Assert.Equal("C:\\bin", windows["PATH"]);
    }
}
