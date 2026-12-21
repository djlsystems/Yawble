using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The destination's dependency check of a team's needs (<see cref="TeamDependencyCheck"/>): each kind found and missing,
/// each missing item with its plain fix, and the <c>dependencies</c> answer's field names. The computer is a
/// <see cref="FakeDependencyProbe"/>; nothing real is probed.
/// </summary>
public class TeamDependencyCheckTests
{
    private static TeamNeeds Program(TeamProgramNeed p) => new() { Programs = [p] };

    private static DependencyMissing Only(DependencyResult r)
    {
        Assert.False(r.Ready);
        return Assert.Single(r.Missing);
    }

    [Fact]
    public void NoNeeds_AreReady_AndNothingIsAsked()
    {
        var probe = new FakeDependencyProbe();
        var r = TeamDependencyCheck.Run(new TeamNeeds(), probe);
        Assert.True(r.Ready);
        Assert.Empty(r.Missing);
        Assert.Empty(probe.Asked);
    }

    [Fact]
    public void AProgramOnThePath_IsFound_AndOneThatIsNot_IsMissingWithItsFix()
    {
        var needs = Program(new TeamProgramNeed { Name = "build", Program = "pwsh" });
        var probe = new FakeDependencyProbe();
        var m = Only(TeamDependencyCheck.Run(needs, probe));
        Assert.Equal(("program", "build"), (m.Kind, m.Name));
        Assert.Equal("install pwsh or put it on this computer's PATH, or give the program's full path", m.Fix);

        probe.WithProgram("pwsh", @"C:\Program Files\PowerShell\7\pwsh.exe");
        Assert.True(TeamDependencyCheck.Run(needs, probe).Ready);
    }

    [Fact]
    public void AProgramByFullPath_IsFound_OrMissing_AndOneInsideARepository_IsNotLookedFor()
    {
        var full = OperatingSystem.IsWindows() ? @"C:\Tools\deploy.exe" : "/opt/tools/deploy";
        var needs = Program(new TeamProgramNeed { Name = "deploy", Program = full });
        var probe = new FakeDependencyProbe();
        var m = Only(TeamDependencyCheck.Run(needs, probe));
        Assert.Equal("program", m.Kind);
        Assert.Equal($"install the program at {full}, or change the entry to where it is on this computer", m.Fix);
        probe.WithProgram(full, full);
        Assert.True(TeamDependencyCheck.Run(needs, probe).Ready);

        var inRepo = new FakeDependencyProbe();
        Assert.True(TeamDependencyCheck.Run(Program(new TeamProgramNeed { Name = "s", Program = "scripts/build.ps1" }), inRepo).Ready);
        Assert.DoesNotContain(inRepo.Asked, a => a.StartsWith("program:", StringComparison.Ordinal));
    }

    [Fact]
    public void ARepositoryThatWillNotExistAfterTheImport_IsMissing_AndOneThatWill_IsFound()
    {
        var needs = Program(new TeamProgramNeed { Name = "build", Program = "scripts/b.ps1", Repo = "tools" });
        var m = Only(TeamDependencyCheck.Run(needs, new FakeDependencyProbe(), repos: ["main"]));
        Assert.Equal(("repo", "tools"), (m.Kind, m.Name));
        Assert.Equal("add the repository tools to the team, or change build to run in one it has", m.Fix);

        Assert.True(TeamDependencyCheck.Run(needs, new FakeDependencyProbe(), repos: ["main", "Tools"]).Ready);
        // Without the list of repositories, the repository is not checked.
        Assert.True(TeamDependencyCheck.Run(needs, new FakeDependencyProbe()).Ready);
    }

    [Fact]
    public void AFolderThatWillNotExist_IsMissing_AndOneCarriedOrMappable_IsFound()
    {
        var needs = Program(new TeamProgramNeed { Name = "sort", Program = "run.cmd", Folder = "drop" });
        var probe = new FakeDependencyProbe().WithProgram("run.cmd", "x");
        var m = Only(TeamDependencyCheck.Run(needs, probe, folders: ["docs"]));
        Assert.Equal(("folder", "drop"), (m.Kind, m.Name));
        Assert.Equal("map the folder drop to a folder on this computer, or change sort to run in one that exists", m.Fix);

        Assert.True(TeamDependencyCheck.Run(needs, probe, folders: ["drop"]).Ready);
        probe.MappableFolders.Add("drop");
        Assert.True(TeamDependencyCheck.Run(needs, probe, folders: []).Ready);
    }

    [Fact]
    public void AToolchain_IsFound_Missing_OrOlder_AtTheHighestMinimumAnyProgramStates()
    {
        var needs = new TeamNeeds
        {
            Programs =
            [
                new TeamProgramNeed { Name = "a", Program = "scripts/a", Toolchains = [new() { Name = "node", MinVersion = "18" }] },
                new TeamProgramNeed { Name = "b", Program = "scripts/b", Toolchains = [new() { Name = "Node", MinVersion = "20.1" }, new() { Name = "git" }] },
            ],
        };
        var probe = new FakeDependencyProbe().WithToolchain("git", "2.45.1.windows.1");
        var m = Only(TeamDependencyCheck.Run(needs, probe));
        Assert.Equal(("toolchain", "node"), (m.Kind, m.Name));
        Assert.Equal("install Node.js 20.1 or newer", m.Fix);
        Assert.Equal(1, probe.Asked.Count(a => a == "toolchain:node")); // asked once for two programs

        probe.WithToolchain("node", "v18.19.0");
        m = Only(TeamDependencyCheck.Run(needs, probe));
        Assert.Equal("node v18.19.0 is older than 20.1: install Node.js 20.1 or newer", m.Fix);

        probe.WithToolchain("node", "v20.11.0");
        Assert.True(TeamDependencyCheck.Run(needs, probe).Ready);
    }

    [Fact]
    public void AToolchain_IsCheckedOnlyWhenAProgramNeedsIt()
    {
        var probe = new FakeDependencyProbe();
        var needs = new TeamNeeds { Agents = [new() { Member = "Ada", Cli = "claude" }], Folders = [new() { Binding = "work" }] };
        TeamDependencyCheck.Run(needs, probe);
        Assert.DoesNotContain(probe.Asked, a => a.StartsWith("toolchain:", StringComparison.Ordinal));
    }

    [Fact]
    public void AnAgentCli_IsFound_NotInstalled_OrNotSignedIn_OncePerCli_NamingItsMembers()
    {
        var needs = new TeamNeeds { Agents = [new() { Member = "Ada", Cli = "claude" }, new() { Member = "Bo", Cli = "Claude" }] };
        var probe = new FakeDependencyProbe();
        var m = Only(TeamDependencyCheck.Run(needs, probe));
        Assert.Equal(("cli", "claude"), (m.Kind, m.Name));
        Assert.Equal("install the claude CLI (Ada, Bo use it)", m.Fix);
        Assert.DoesNotContain("signin:claude", probe.Asked); // not installed: sign-in is not asked

        probe.InstalledClis.Add("claude");
        m = Only(TeamDependencyCheck.Run(needs, probe));
        Assert.Equal(("signIn", "claude"), (m.Kind, m.Name));
        Assert.Equal("sign in to the claude CLI (Ada, Bo use it)", m.Fix);

        probe.SignedInClis.Add("claude");
        Assert.True(TeamDependencyCheck.Run(needs, probe).Ready);
    }

    [Fact]
    public void AModel_IsFound_OrUnknown_ByTheGivenCheck_OrElseByTheProbe()
    {
        var needs = new TeamNeeds { Agents = [new() { Member = "Ada", Cli = "claude", Model = "opus-x" }] };
        var probe = new FakeDependencyProbe();
        probe.InstalledClis.Add("claude");
        probe.SignedInClis.Add("claude");
        Assert.True(TeamDependencyCheck.Run(needs, probe).Ready);

        var m = Only(TeamDependencyCheck.Run(needs, probe, modelKnown: (_, _) => false));
        Assert.Equal(("model", "opus-x"), (m.Kind, m.Name));
        Assert.Equal("the claude CLI here does not offer the model opus-x: update the CLI, or pick another model for the members who use it", m.Fix);

        Assert.True(TeamDependencyCheck.Run(needs, probe, modelKnown: (cli, model) => cli == "claude" && model == "opus-x").Ready);

        // With no check given, the probe is asked.
        probe.UnknownModels.Add(("claude", "opus-x"));
        var fromProbe = Only(TeamDependencyCheck.Run(needs, probe));
        Assert.Equal(("model", "opus-x"), (fromProbe.Kind, fromProbe.Name));
        Assert.Contains("model:claude/opus-x", probe.Asked);
    }

    [Fact]
    public void AConnection_IsFound_Missing_OrCarriedSealed_AndCarriedSealedIsNeverAsked()
    {
        var needs = new TeamNeeds { Connections = [new() { Id = "u1", Name = "Billing" }, new() { Id = "u2", Name = "Mail", CarriedSealed = true }] };
        var probe = new FakeDependencyProbe();
        var m = Only(TeamDependencyCheck.Run(needs, probe, teamId: 7));
        Assert.Equal(("connection", "Billing"), (m.Kind, m.Name));
        Assert.Equal("add the Connection Billing on this computer, or include secrets in the export so it is carried sealed", m.Fix);
        Assert.DoesNotContain("connection:Mail", probe.Asked);

        probe.Connections.Add((7, "Billing"));
        Assert.True(TeamDependencyCheck.Run(needs, probe, teamId: 7).Ready);
    }

    [Fact]
    public void ABoundFolder_IsFound_OrCannotBeMapped()
    {
        var needs = new TeamNeeds { Folders = [new() { Binding = "work", SourcePath = @"D:\work" }] };
        var probe = new FakeDependencyProbe();
        var m = Only(TeamDependencyCheck.Run(needs, probe));
        Assert.Equal(("binding", "work"), (m.Kind, m.Name));
        Assert.Equal(@"map the folder work (it was D:\work) to a folder on this computer", m.Fix);

        probe.MappableFolders.Add("work");
        Assert.True(TeamDependencyCheck.Run(needs, probe).Ready);
    }

    [Fact]
    public void TheAnswer_IsReadyAndMissing_WithKindNameAndFix()
    {
        var needs = new TeamNeeds { Agents = [new() { Member = "Ada", Cli = "grok" }] };
        var json = TeamDependencyCheck.Run(needs, new FakeDependencyProbe()).ToJson();
        Assert.Equal(["ready", "missing"], json.Select(p => p.Key));
        Assert.False(json["ready"]!.GetValue<bool>());
        var item = Assert.Single(json["missing"]!.AsArray())!.AsObject();
        Assert.Equal(["kind", "name", "fix"], item.Select(p => p.Key));
        Assert.Equal("cli", item["kind"]!.GetValue<string>());

        var ready = TeamDependencyCheck.Run(new TeamNeeds(), new FakeDependencyProbe()).ToJson();
        Assert.True(ready["ready"]!.GetValue<bool>());
        Assert.Empty(ready["missing"]!.AsArray());
        Assert.Equal(["program", "repo", "folder", "toolchain", "cli", "signIn", "model", "connection", "binding"], TeamDependencyCheck.Kinds);
    }
}
