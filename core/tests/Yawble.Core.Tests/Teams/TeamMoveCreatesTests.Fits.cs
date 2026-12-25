using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>What the new computer's preview says of itself for the person who decides: its disk, its agent programs and their sign-ins.</summary>
public partial class TeamMoveCreatesTests
{
    /// <summary>A computer whose look at an agent program does not end until it is let go.</summary>
    private sealed class HangingProbe(ManualResetEventSlim hang) : IDependencyProbe
    {
        public int Asked;
        public string? ResolveProgram(string program) => null;
        public string? Toolchain(string name) => null;
        public bool CliInstalled(string cli) { Interlocked.Increment(ref Asked); hang.Wait(); return true; }
        public bool CliSignedIn(string cli) => true;
        public bool ConnectionExists(long teamId, string name) => false;
        public bool FolderMappable(long teamId, string binding) => false;
        public bool ModelKnown(string cli, string model) => true;
    }

    /// <summary>The needs as they come over the wire: members on their agent programs, and a program, a Connection and a folder this computer lacks.</summary>
    private static JsonNode NeedsOf(params (string Member, string Cli)[] agents) => JsonNode.Parse(new TeamNeeds
    {
        Agents = [.. agents.Select(a => new TeamAgentNeed { Member = a.Member, Cli = a.Cli, Model = "a-model" })],
        Programs = [new TeamProgramNeed { Name = Never, Program = Never, Toolchains = [new TeamToolchainNeed { Name = "node" }] }],
        Connections = [new TeamConnectionNeed { Name = Never }],
        Folders = [new TeamFolderNeed { Binding = Never, SourcePath = @"C:\" + Never }],
    }.ToJson())!;

    /// <summary>The dialog's question: no move has begun, so there is no move id.</summary>
    private static Task<JsonObject> AskFits(Move m, JsonNode? needs)
    {
        var message = m.Message("teams.movePreview", ("role", "target"), ("teamKey", ""));
        message.Remove("moveId");
        if (needs is not null) message["needs"] = needs.DeepClone();
        return m.TargetLink.HandleAsync(message, Ct);
    }

    private static (string Agent, string SignIn) Fits(JsonObject answer)
    {
        Assert.True(answer["ok"]!.GetValue<bool>());
        Assert.Null(answer["dependencies"]);
        return (answer["agent"]!.ToJsonString(), answer["signIn"]!.ToJsonString());
    }

    [Theory]
    [InlineData("", "", """{"state":"missing","count":3}""", """{"state":"unknown"}""")]
    [InlineData("claude", "", """{"state":"missing","count":1}""", """{"state":"missing"}""")]
    [InlineData("claude", "claude", """{"state":"missing","count":1}""", """{"state":"ready"}""")]
    [InlineData("claude,codex", "claude", """{"state":"ready","count":0}""", """{"state":"missing"}""")]
    [InlineData("claude,codex", "claude,codex", """{"state":"ready","count":0}""", """{"state":"ready"}""")]
    public async Task TheNewComputer_SaysWhetherItsAgentProgramsAreThere_InStatesAndANumberOnly(string installed, string signedIn, string agent, string signIn)
    {
        var m = await NewMove();
        m.TargetConfirmed = false;
        var probe = new FakeDependencyProbe();
        foreach (var cli in installed.Split(',', StringSplitOptions.RemoveEmptyEntries)) probe.InstalledClis.Add(cli);
        foreach (var cli in signedIn.Split(',', StringSplitOptions.RemoveEmptyEntries)) probe.SignedInClis.Add(cli);
        m.Target.Engine.DependencyProbe = probe;
        // Ada is there twice and counts once.
        var needs = NeedsOf(("Ada", "claude"), ("Ben", "claude"), ("Chi", "codex"), ("ada", "claude"));

        var answer = await AskFits(m, needs);

        Assert.Equal((agent, signIn), Fits(answer));
        Assert.All(probe.Asked, a => Assert.True(a.StartsWith("cli:", StringComparison.Ordinal) || a.StartsWith("signin:", StringComparison.Ordinal), a));
        foreach (var never in new[] { Never, "claude", "codex", "Ada", "Chi" }) Assert.DoesNotContain(never, answer.ToJsonString() + string.Join("\n", m.LinkLog));

        // The same check as the move's: with a move id its list is as it always was, and it names what is missing.
        var running = await m.ToTarget("teams.movePreview", ("role", "target"), ("needs", needs.DeepClone()));
        Assert.False(running.ContainsKey("agent") || running.ContainsKey("signIn"));
        var missing = running["dependencies"]!["missing"]!.AsArray().Select(i => Text(i!["kind"])).ToList();
        Assert.Equal(agent.Contains("missing"), missing.Contains("cli"));
        Assert.Equal(signIn.Contains("missing"), missing.Contains("signIn"));
        Assert.Contains("program", missing);
    }

    [Fact]
    public async Task AnAgentThatIsNotOffered_IsMissing_AlsoWhenItIsInstalled()
    {
        var m = await NewMove();
        var probe = new FakeDependencyProbe();
        foreach (var cli in new[] { "claude", "grok-unified" }) { probe.InstalledClis.Add(cli); probe.SignedInClis.Add(cli); }
        m.Target.Engine.DependencyProbe = probe;
        Assert.Equal(("""{"state":"missing","count":1}""", """{"state":"ready"}"""), Fits(await AskFits(m, NeedsOf(("Ada", "claude"), ("Ben", "grok-unified")))));
        Assert.Equal(("""{"state":"missing","count":1}""", """{"state":"unknown"}"""), Fits(await AskFits(m, NeedsOf(("Ben", "grok-unified")))));
    }

    [Fact]
    public async Task WithoutNeeds_NothingIsSaidOfAgents_AndWithoutAProbe_TheyAreUnknown()
    {
        var m = await NewMove();
        var without = await AskFits(m, null);
        Assert.False(without.ContainsKey("agent") || without.ContainsKey("signIn"));
        Assert.True(without.ContainsKey("dependencies"));
        Assert.Null(without["dependencies"]);

        Assert.Equal(("""{"state":"unknown"}""", """{"state":"unknown"}"""), Fits(await AskFits(m, NeedsOf(("Ada", "claude")))));
        // A team without an agent misses none, and there is no program to be signed in to.
        m.Target.Engine.DependencyProbe = new FakeDependencyProbe();
        Assert.Equal(("""{"state":"ready","count":0}""", """{"state":"unknown"}"""), Fits(await AskFits(m, NeedsOf())));
    }

    [Fact]
    public async Task ACheckOfTheAgentsThatHangs_IsUnknown_AndIsNotStartedTwice()
    {
        var m = await NewMove();
        Assert.Equal(TimeSpan.FromSeconds(3), m.In.AgentChecks.Limit);
        m.In.AgentChecks.Limit = TimeSpan.FromMilliseconds(100);
        using var hang = new ManualResetEventSlim();
        var probe = new HangingProbe(hang);
        m.Target.Engine.DependencyProbe = probe;
        var needs = NeedsOf(("Ada", "claude"));
        var unknown = ("""{"state":"unknown"}""", """{"state":"unknown"}""");
        try
        {
            Assert.Equal(unknown, Fits(await AskFits(m, needs)));
            Assert.Equal(unknown, Fits(await AskFits(m, needs)));
            Assert.Equal(1, probe.Asked);

            // The running move's check waits as long as it takes.
            var running = m.ToTarget("teams.movePreview", ("role", "target"), ("needs", needs.DeepClone()));
            Assert.NotSame(running, await Task.WhenAny(running, Task.Delay(300, Ct)));
            hang.Set();
            Assert.False((await running)["dependencies"]!["ready"]!.GetValue<bool>());
        }
        finally { hang.Set(); }
        var again = unknown;
        for (var i = 0; i < 100 && again == unknown; i++)
        {
            again = Fits(await AskFits(m, needs));
            if (again == unknown) await Task.Delay(10, Ct);
        }
        Assert.Equal(("""{"state":"ready","count":0}""", """{"state":"ready"}"""), again);
    }

    [Fact]
    public async Task TheDisk_IsAbsentWhenItCannotBeRead_AndIsZeroOnlyWhenItIsFull()
    {
        var m = await NewMove();
        m.In.FreeBytesOf = _ => 12345;
        var answer = await AskFits(m, null);
        Assert.Equal("""{"freeBytes":12345}""", answer["disk"]!.ToJsonString());
        Assert.Equal(12345, answer["freeBytes"]!.GetValue<long>());

        m.In.FreeBytesOf = _ => 0;
        Assert.Equal("""{"freeBytes":0}""", (await AskFits(m, null))["disk"]!.ToJsonString());

        m.In.FreeBytesOf = _ => throw new IOException(Never);
        var unread = await AskFits(m, null);
        Assert.True(unread["ok"]!.GetValue<bool>());
        Assert.False(unread.ContainsKey("disk"));
        Assert.Equal(0, unread["freeBytes"]!.GetValue<long>());
        Assert.DoesNotContain(Never, unread.ToJsonString() + m.Target.AllLog);
    }
}
