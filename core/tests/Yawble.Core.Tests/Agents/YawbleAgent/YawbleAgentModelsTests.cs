using Yawble.Core.Agents;
using Yawble.Core.Policy;
using Xunit;

namespace Yawble.Core.Tests.Agents.YawbleAgent;

/// <summary>
/// Yawble Agent's models in the pickers: what "yawble-agent models --json" prints (run through the fake, update check off,
/// with a timeout), the model its own config.json names, and the built-in list. Each entry's id (the deployment, what
/// --model takes) is the name, never its model field. Fakes only; settings files live in a test temp home.
/// </summary>
public sealed class YawbleAgentModelsTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _home = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "ya-models-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose()
    {
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private const string Exe = @"C:\fake\yawble-agent.exe";

    private CliModelListing Listing(FakeYawbleAgent fake) =>
        new(_home, _ => null, fake, cli => cli == AgentCli.YawbleAgent ? Exe : null, timeout: TimeSpan.FromSeconds(3));

    [Fact]
    public async Task TheListing_IsWhatModelsJsonPrints_RunWithItsUpdateCheckOffAndATimeout()
    {
        var fake = new FakeYawbleAgent();
        Assert.Equal(["gpt-5.4-mini", "team-coder"], await Listing(fake).ListAsync(AgentCli.YawbleAgent, Ct));
        var command = Assert.Single(fake.Commands);
        Assert.Equal(Exe, command.FileName);
        Assert.Equal(["models", "--json"], command.Arguments);
        Assert.Equal("1", command.Environment["YAWBLE_AGENT_NO_UPDATE"]);
        Assert.Equal(TimeSpan.FromSeconds(3), command.Timeout);
    }

    [Fact]
    public void AnEntryWhoseIdAndModelDisagree_IsListedByItsId_Only()
    {
        var printed = """
            [
              {"contextWindow": 200000, "format": "OpenAI", "id": "team-coder", "model": "gpt-5.1-codex"},
              {"contextWindow": 128000, "format": "OpenAI", "model": "gpt-5.1"},
              {"id": 5, "model": "gpt-4o"}
            ]
            """;
        Assert.Equal(["team-coder"], CliModelListing.YawbleAgentListing(printed));
    }

    [Fact]
    public void PaddedAndMixedCaseIds_AreTrimmed_AndListedOnceInAnyLetterCase()
    {
        var printed = """[{"id":"  GPT-5.4-Mini "},{"id":"gpt-5.4-mini"},{"id":"Team-Coder"},{"id":"   "},{"id":"bad name"}]""";
        Assert.Equal(["GPT-5.4-Mini", "Team-Coder"], CliModelListing.YawbleAgentListing(printed));
    }

    [Fact]
    public void TheAllForm_ListsOnlyTheAgenticDeployments()
    {
        var printed = """
            [
              {"id":"gpt-5.4-mini","model":"gpt-5.4-mini","status":"agentic","reason":""},
              {"id":"chatty","model":"gpt-4o","status":"chat-only","reason":"no tool call"},
              {"id":"gone","model":"x","status":"broken","reason":"404"},
              {"id":"Kimi-K2","model":"kimi-k2","status":" Agentic "}
            ]
            """;
        Assert.Equal(["gpt-5.4-mini", "Kimi-K2"], CliModelListing.YawbleAgentListing(printed));
    }

    [Fact]
    public void ABomOrAnObjectAroundTheList_IsRead_AndTheTableFormToo()
    {
        Assert.Equal(["gpt-5.4-mini"], CliModelListing.YawbleAgentListing("\uFEFF\r\n" + """{"models":[{"id":"gpt-5.4-mini"}]}"""));
        Assert.Equal(["gpt-5.4-mini", "team-coder"], CliModelListing.YawbleAgentListing(
            "DEPLOYMENT      FAMILY   CONTEXT\ngpt-5.4-mini    OpenAI   400000\nteam-coder      OpenAI   200000\n"));
        Assert.Empty(CliModelListing.YawbleAgentListing("[{\"id\":"));
        Assert.Empty(CliModelListing.YawbleAgentListing("{\"id\":\"x-1\"}"));
    }

    [Fact]
    public async Task AFailedTimedOutOrEmptyListing_GivesNone_SoTheOtherSourcesStand()
    {
        foreach (var fake in new[]
        {
            new FakeYawbleAgent { ExitCode = 1, ModelsOutput = "", Stderr = "error: yawble-agent is not configured" },
            new FakeYawbleAgent { TimesOut = true },
            new FakeYawbleAgent { ModelsOutput = "[]" },
            new FakeYawbleAgent { ModelsOutput = "discovering models...\n" },
        })
            Assert.Null(await Listing(fake).ListAsync(AgentCli.YawbleAgent, Ct));
        // Not found on this computer: nothing is run.
        var none = new FakeYawbleAgent();
        Assert.Null(await new CliModelListing(_home, _ => null, none, _ => null).ListAsync(AgentCli.YawbleAgent, Ct));
        Assert.Empty(none.Commands);
    }

    [Fact]
    public async Task ThePicker_OffersTheCliListing_ElseItsSettingsModel_ElseTheBuiltInDefault()
    {
        var listed = await new ModelCatalog(listing: Listing(new FakeYawbleAgent())).ListAsync(AgentCli.YawbleAgent, false, Ct);
        Assert.Equal(["gpt-5.4-mini", "team-coder"], listed.Models);
        Assert.Equal(ModelListFrom.Cli, listed.Source);

        var builtin = await new ModelCatalog().ListAsync(AgentCli.YawbleAgent, false, Ct);
        Assert.Equal(["gpt-5.4-mini"], builtin.Models);
        Assert.Equal(ModelListFrom.Builtin, builtin.Source);
    }

    [Fact]
    public void TheSettingsModel_IsConfigJsonsModel_InItsHomeOrYawbleAgentHome()
    {
        var settings = new CliModelSettings(_home, _ => null);
        Assert.Null(settings.DefaultModel(AgentCli.YawbleAgent));
        Directory.CreateDirectory(Path.Combine(_home, ".yawble-agent"));
        File.WriteAllText(Path.Combine(_home, ".yawble-agent", "config.json"), """{"baseUrl":"https://x.services.ai.azure.com","apiKey":"not-read","model":" team-coder "}""");
        Assert.Equal("team-coder", settings.DefaultModel(AgentCli.YawbleAgent));

        var custom = Path.Combine(_home, "elsewhere");
        Directory.CreateDirectory(custom);
        File.WriteAllText(Path.Combine(custom, "config.json"), """{"model":"gpt-5.4-mini"}""");
        Assert.Equal("gpt-5.4-mini", new CliModelSettings(_home, n => n == "YAWBLE_AGENT_HOME" ? custom : null).DefaultModel(AgentCli.YawbleAgent));
        // A relative YAWBLE_AGENT_HOME is not followed: the default home is read.
        Assert.Equal("team-coder", new CliModelSettings(_home, n => n == "YAWBLE_AGENT_HOME" ? "elsewhere" : null).DefaultModel(AgentCli.YawbleAgent));
    }

    [Fact]
    public void ItsUpdateCommand_IsItsOwn_AndItsInstallCommandIsTheOneLiner()
    {
        Assert.Equal([Exe, "update"], UpdateCommands.For(AgentCli.YawbleAgent, Exe));
        Assert.Contains(InstallCommands.For(AgentCli.YawbleAgent)!, a => a.Contains("cloud.yawble.ai/agent/install.ps1", StringComparison.Ordinal));
    }
}
