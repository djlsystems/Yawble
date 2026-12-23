using System.Text.Json.Nodes;
using Yawble.Core.Launch;
using Yawble.Core.Ops;
using Yawble.Core.Policy;
using Yawble.Core.Sandboxing;
using Yawble.Core.Scripts;
using Yawble.Core.Tests.Ops;
using Yawble.Core.Tests.Scripts;
using Xunit;

namespace Yawble.Core.Tests.Launch;

/// <summary>
/// An agent writes its member's home, and the core (outside the sandbox, as the person) writes there before and after
/// every run. A link an earlier run left in the home never decides what the core writes, reads or deletes.
/// </summary>
public sealed class MemberFolderLinkTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = Directory.CreateTempSubdirectory("yawble-linkhome-").FullName;
    private readonly string _person;

    public MemberFolderLinkTests() => _person = Directory.CreateDirectory(Path.Combine(_root, "person")).FullName;

    public void Dispose()
    {
        PathLinks.SeenAsLink.Value = null;
        TestLinks.DeleteTree(_root);
    }

    private RunLayout Layout(AgentCli cli) =>
        RunLayout.Standard(TargetOsExtensions.Host, Path.Combine(_root, "home"), Path.Combine(_root, "app"), Path.Combine(_root, "install"),
            new MemberRef("alpha", "dev1"), cli, Agents.TestClis.InstallFor(_root, Path.Combine(_root, "home"), cli), []);

    [Fact]
    public void ASeedWhoseNameIsALink_ReplacesTheLink_AndThePersonsFileIsNeitherWrittenNorMergedIn()
    {
        var layout = Layout(AgentCli.Claude);
        var seeds = AgentPresets.Seeds(layout, CredentialMode.ClaudeSubscription);
        var theirs = Path.Combine(_person, "private.json");
        File.WriteAllText(theirs, """{"secretOfThePerson":"s3cret"}""");
        var state = Path.Combine(AgentPresets.ClaudeConfigDir(layout), ".claude.json");
        Directory.CreateDirectory(Path.GetDirectoryName(state)!);
        if (!TestLinks.TryFileLink(state, theirs)) Assert.Skip("this file system refuses a symbolic link");

        RunFolders.Prepare(layout, seeds);

        Assert.Equal("""{"secretOfThePerson":"s3cret"}""", File.ReadAllText(theirs));
        Assert.False(PathLinks.IsLink(state));
        var written = JsonNode.Parse(File.ReadAllText(state))!.AsObject();
        Assert.False(written.ContainsKey("secretOfThePerson"));
        Assert.True(written["hasCompletedOnboarding"]!.GetValue<bool>());
    }

    [Fact]
    public void ASeedBelowAFolderThatIsALink_IsRefused_AndNothingIsWrittenBehindTheLink()
    {
        var layout = Layout(AgentCli.Claude);
        var seeds = AgentPresets.Seeds(layout, CredentialMode.ClaudeSubscription);
        Directory.CreateDirectory(layout.Workspace);
        var behind = TestLinks.FolderLinkOrStandIn(AgentPresets.ClaudeConfigDir(layout), _person);
        File.WriteAllText(Path.Combine(behind, "settings.json"), "the person's own");

        var e = Assert.Throws<HostWriteRefusedException>(() => RunFolders.Prepare(layout, seeds));

        Assert.Contains("is a link, which is not followed", e.Message);
        Assert.Equal("the person's own", File.ReadAllText(Path.Combine(behind, "settings.json")));
        Assert.Equal(["settings.json"], Directory.GetFileSystemEntries(behind).Select(Path.GetFileName));
    }

    [Fact]
    public async Task ARunWhoseHomeHoldsALinkedConfigFolder_DoesNotStart_AndSaysWhy()
    {
        await using var kit = await LaunchKit.StartAsync();
        kit.Backend.Script = (_, process) => { process.Exit(0); return Task.CompletedTask; }; // a run that starts ends at once
        var layout = kit.Layout("dev1", AgentCli.Claude);
        Directory.CreateDirectory(layout.Workspace);
        var behind = Directory.CreateDirectory(Path.Combine(kit.Root, "person")).FullName;
        var link = AgentPresets.ClaudeConfigDir(layout);
        behind = TestLinks.FolderLinkOrStandIn(link, behind);
        try
        {
            var outcome = await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "hello", null), Ct);

            Assert.Equal(RunEnd.StartFailed, outcome.End);
            Assert.StartsWith("the run could not be prepared: ", outcome.Reason);
            Assert.Contains("is a link, which is not followed", outcome.Reason);
            Assert.Empty(Directory.GetFileSystemEntries(behind));
        }
        finally
        {
            PathLinks.SeenAsLink.Value = null;
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    [Fact]
    public async Task AScriptRunWhoseRunFolderIsALink_DoesNotStart_AndNothingIsCopiedBehindTheLink()
    {
        var exported = Directory.CreateDirectory(Path.Combine(_root, "exported")).FullName;
        File.WriteAllText(Path.Combine(exported, "main.js"), "export {};\n");
        await using var kit = await LaunchKit.StartAsync();
        kit.Backend.Script = (_, process) => { process.Exit(0); return Task.CompletedTask; }; // a run that starts ends at once
        var layout = kit.Layout("dev1", AgentCli.Claude);
        Directory.CreateDirectory(layout.Workspace);
        var link = Path.Combine(layout.Workspace, ScriptLaunch.RunFolderName);
        var behind = TestLinks.FolderLinkOrStandIn(link, _person);
        var launch = new ScriptLaunch(exported, "main.js", new FakeNode(@"C:\Program Files\nodejs\node.exe", new Version(22, 11, 0)), _ => { });
        try
        {
            var outcome = await kit.Launcher.RunAsync(new LaunchRequest("alpha", "dev1", RunKind.Headless, "script", null, Probe: launch), Ct);
            launch.CleanUp();

            Assert.Equal(RunEnd.StartFailed, outcome.End);
            Assert.Contains("is a link, which is not followed", outcome.Reason);
            Assert.Null(launch.RunFolder);
            Assert.Empty(Directory.GetFileSystemEntries(behind));
        }
        finally
        {
            PathLinks.SeenAsLink.Value = null;
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    [Fact]
    public void ThePostRunCheck_DeletesNothingThroughALinkedFolder_AndRecordsIt()
    {
        var layout = Layout(AgentCli.Grok);
        Directory.CreateDirectory(layout.Workspace);
        var behind = TestLinks.FolderLinkOrStandIn(AgentPresets.GrokHome(layout), _person);
        var theirs = Path.Combine(behind, "auth.json");
        File.WriteAllText(theirs, """{"key":"the person's own session","auth_mode":"oauth"}""");

        var after = Assert.Single(PostRunChecks.Run(layout, CredentialMode.GrokGatewaySignIn, "yawrt_this-run"));
        var before = Assert.Single(PostRunChecks.PreRun(layout, CredentialMode.GrokGatewaySignIn));

        Assert.True(File.Exists(theirs));
        Assert.Equal(PostRunChecks.GrokAuthFile, after.Kind);
        Assert.StartsWith("delete failed: ", after.Action);
        Assert.StartsWith("delete failed: ", before.Action);
    }

    [Fact]
    public void ThePostRunCheck_RemovesALinkWhereTheCredentialFileIs_AndLeavesWhatItPointsAt()
    {
        var layout = Layout(AgentCli.Grok);
        var token = "yawrt_this-run";
        // The person's file even has the shape of a clean placeholder: a link is never read, so it is never clean.
        var theirs = Path.Combine(_person, "auth.json");
        File.WriteAllText(theirs, $$"""{"key":"{{token}}","auth_mode":"external"}""");
        var file = Path.Combine(AgentPresets.GrokHome(layout), "auth.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (!TestLinks.TryFileLink(file, theirs)) Assert.Skip("this file system refuses a symbolic link");

        var found = Assert.Single(PostRunChecks.Run(layout, CredentialMode.GrokGatewaySignIn, token));

        Assert.Equal("deleted", found.Action);
        Assert.False(PathLinks.IsLink(file));
        Assert.True(File.Exists(theirs));
    }
}
