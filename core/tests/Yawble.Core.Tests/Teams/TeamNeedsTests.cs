using System.Text.Json.Nodes;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The package manifest's <c>needs</c> (field names exactly as the move reads them), the toolchain version rules, and the
/// parts of the real probe that need no installed program (paths, bindings, the seams it is given).
/// </summary>
public class TeamNeedsTests
{
    private static TeamNeeds Sample() => new()
    {
        Programs = [new TeamProgramNeed { Name = "build", Program = "dotnet", Repo = "main", Toolchains = [new TeamToolchainNeed { Name = "dotnet", MinVersion = "10" }, new TeamToolchainNeed { Name = "git" }] }],
        Agents = [new TeamAgentNeed { Member = "Ada", Cli = "claude", Model = "opus" }],
        Connections = [new TeamConnectionNeed { Id = "c1", Name = "Deploy", CarriedSealed = true }],
        Folders = [new TeamFolderNeed { Binding = "team_folder:data", SourcePath = @"D:\work" }],
    };

    private static IEnumerable<string> Keys(JsonNode? n) => n!.AsObject().Select(kv => kv.Key);

    [Fact]
    public void TheJsonFieldNamesAreExactlyTheManifests()
    {
        var json = JsonNode.Parse(Sample().ToJson())!;
        Assert.Equal(["programs", "agents", "connections", "folders"], Keys(json));
        Assert.Equal(["name", "program", "repo", "toolchains"], Keys(json["programs"]![0])); // folder is left out when null
        Assert.Equal(["name", "minVersion"], Keys(json["programs"]![0]!["toolchains"]![0]));
        Assert.Equal(["name"], Keys(json["programs"]![0]!["toolchains"]![1]));
        Assert.Equal(["member", "cli", "model"], Keys(json["agents"]![0]));
        Assert.Equal(["id", "name", "carriedSealed"], Keys(json["connections"]![0]));
        Assert.Equal(["binding", "sourcePath"], Keys(json["folders"]![0]));
        Assert.True(json["connections"]![0]!["carriedSealed"]!.GetValue<bool>());

        var folder = JsonNode.Parse(new TeamProgramNeed { Name = "x", Program = "y", Folder = @"C:\f" }.ToJson())!;
        Assert.Equal(@"C:\f", folder["folder"]!.GetValue<string>());
    }

    [Fact]
    public void ItRoundTrips_AndMissingListsReadAsEmpty()
    {
        var text = Sample().ToJson();
        Assert.Equal(text, TeamNeeds.Parse(text).ToJson());
        var empty = TeamNeeds.Parse("""{"programs":[{"name":"a","program":"b"}]}""");
        Assert.Empty(empty.Agents);
        Assert.Empty(empty.Connections);
        Assert.Empty(empty.Folders);
        Assert.Empty(empty.Programs[0].Toolchains);
        Assert.Empty(TeamProgramNeed.Parse("""{"name":"a","program":"b","toolchains":null}""").Toolchains);
    }

    [Theory]
    [InlineData("10.0.100", "10", true)]
    [InlineData("9.0.300", "10", false)]
    [InlineData("v20.11.0", "20.11", true)]
    [InlineData("v20.10.9", "20.11", false)]
    [InlineData("2.45.1.windows.1", "2.40", true)]
    [InlineData("present", "16", true)]
    [InlineData("1.0", null, true)]
    [InlineData("1.0", "", true)]
    public void AtLeastComparesTheDottedNumbers(string have, string? min, bool ok) => Assert.Equal(ok, Toolchains.AtLeast(have, min));

    [Theory]
    [InlineData("dotnet", "10.0.100\n", "10.0.100")]
    [InlineData("node", "v20.11.0", "20.11.0")]
    [InlineData("python", "Python 3.12.1", "3.12.1")]
    [InlineData("python", "Python was not found; run without arguments to install from the Microsoft Store", null)]
    [InlineData("git", "git version 2.45.1.windows.1", "2.45.1.windows.1")]
    [InlineData("git", "usage: git", null)]
    [InlineData("dotnet", "", null)]
    public void ParseVersionReadsEachToolchainsOwnOutput(string name, string output, string? version) =>
        Assert.Equal(version, Toolchains.ParseVersion(name, output));

    [Fact]
    public void TheFixIsSaidInPlainWords()
    {
        Assert.Equal("install the .NET SDK 10 or newer", Toolchains.Fix("dotnet", "10"));
        Assert.Equal("install SQL Server", Toolchains.Fix("sqlserver", null));
        Assert.Equal("install a web browser (Edge, Chrome or Firefox)", Toolchains.Fix("browser", null));
    }

    [Fact]
    public void TheRealProbe_ResolvesAFullPathAndMapsABinding_WithoutStartingAnything()
    {
        var dir = Directory.CreateDirectory(Path.Combine(TestTemp.Root, "yawble-probe-" + Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            var file = Path.Combine(dir, "tool.exe");
            File.WriteAllText(file, "x");
            var probe = new DependencyProbe(bindingPath: (t, b) => t == 1 && b == "data" ? dir : null);
            Assert.Equal(file, probe.ResolveProgram(file));
            Assert.Null(probe.ResolveProgram(Path.Combine(dir, "missing.exe")));
            Assert.Null(probe.ResolveProgram("scripts/tool.ps1")); // a path inside a repository is not looked up here
            Assert.Null(probe.ResolveProgram("  "));
            Assert.True(probe.FolderMappable(1, "data"));
            Assert.False(probe.FolderMappable(2, "data")); // another team's binding
            Assert.False(probe.FolderMappable(1, "other"));
            Assert.True(probe.ModelKnown("claude", "any")); // no model lists given: not known to be missing
            Assert.False(new DependencyProbe(modelKnown: (c, m) => m == "opus").ModelKnown("claude", "haiku"));
            Assert.False(probe.ConnectionExists(1, "Deploy")); // no Connections given: none exists
            Assert.False(probe.CliInstalled("claude"));
            Assert.False(probe.CliSignedIn("claude"));
            Assert.Null(probe.Toolchain("not-a-toolchain"));
            Assert.True(new DependencyProbe(connectionExists: (t, n) => t == 1 && n == "Deploy").ConnectionExists(1, "Deploy"));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }
}
