using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>The input hash of a host program: what it covers and what it leaves out (no git, no real programs).</summary>
public sealed class HostTaskInputsTests
{
    private static TrackedTree Tree(string commit, params (string Path, string Blob)[] files) =>
        new(commit, files.ToDictionary(f => f.Path, f => f.Blob));

    private static readonly (string, string)[] Base =
    [
        ("shell/a.ts", "b1"), ("shell/sub/b.ts", "b2"), ("core/src/x.cs", "b3"), ("README.md", "b4"), ("docs/guide.md", "b5"),
    ];

    private static string Hash(IReadOnlyList<string> inputs, TrackedTree tree, string program = "pwsh", string command = "pwsh test.ps1",
        IReadOnlyDictionary<string, string>? values = null) => HostTaskInputs.Hash(inputs, tree, program, command, values);

    [Fact]
    public void SameTree_SameHash_AndItIsHex()
    {
        var h = Hash(["shell/**"], Tree("c1", Base));
        Assert.Equal(h, Hash(["shell/**"], Tree("c1", Base)));
        Assert.Matches("^[0-9a-f]{64}$", h);
    }

    [Fact]
    public void SameMatchedFiles_AtAnotherCommit_SameHash()
    {
        var other = Base.Append(("docs/new.md", "b9")).ToArray();
        Assert.Equal(Hash(["shell/**", "core/src/**"], Tree("c1", Base)), Hash(["shell/**", "core/src/**"], Tree("c2", other)));
    }

    [Fact]
    public void OneInputChanged_DifferentHash()
    {
        var changed = Base.Select(f => f.Item1 == "shell/sub/b.ts" ? ("shell/sub/b.ts", "b2-edited") : f).ToArray();
        Assert.NotEqual(Hash(["shell/**"], Tree("c1", Base)), Hash(["shell/**"], Tree("c2", changed)));
        // A file added or removed inside the inputs changes it too.
        Assert.NotEqual(Hash(["shell/**"], Tree("c1", Base)), Hash(["shell/**"], Tree("c2", Base.Append(("shell/c.ts", "b6")).ToArray())));
        Assert.NotEqual(Hash(["shell/**"], Tree("c1", Base)), Hash(["shell/**"], Tree("c2", Base.Where(f => f.Item1 != "shell/a.ts").ToArray())));
    }

    [Fact]
    public void AFileOutsideTheInputs_SameHash_ExcludedFilesToo()
    {
        var edited = Base.Select(f => f.Item1 == "docs/guide.md" || f.Item1 == "README.md" ? (f.Item1, f.Item2 + "x") : f).ToArray();
        Assert.Equal(Hash(["shell/**", "core/src/**"], Tree("c1", Base)), Hash(["shell/**", "core/src/**"], Tree("c2", edited)));
        // A markdown file inside an input folder is left out by "!**/*.md".
        var withDoc = Base.Append(("shell/notes.md", "n1")).ToArray();
        var withDocEdited = Base.Append(("shell/notes.md", "n2")).ToArray();
        string[] inputs = ["shell/**", "!**/*.md"];
        Assert.Equal(Hash(inputs, Tree("c1", withDoc)), Hash(inputs, Tree("c2", withDocEdited)));
        Assert.NotEqual(Hash(["shell/**"], Tree("c1", withDoc)), Hash(["shell/**"], Tree("c2", withDocEdited)));
    }

    [Fact]
    public void DifferentParameterValues_ProgramOrCommand_DifferentHash_NoInputsIsTheWholeTree()
    {
        var tree = Tree("c1", Base);
        var a = Hash(["shell/**"], tree, values: new Dictionary<string, string> { ["mode"] = "fast" });
        Assert.NotEqual(a, Hash(["shell/**"], tree, values: new Dictionary<string, string> { ["mode"] = "full" }));
        Assert.Equal(a, Hash(["shell/**"], tree, values: new Dictionary<string, string> { ["mode"] = "fast" }));
        Assert.NotEqual(Hash(["shell/**"], tree), Hash(["shell/**"], tree, program: "dotnet"));
        Assert.NotEqual(Hash(["shell/**"], tree), Hash(["shell/**"], tree, command: "pwsh other.ps1"));

        // No inputs: the whole tree, so any file counts.
        var edited = Base.Select(f => f.Item1 == "README.md" ? ("README.md", "b4x") : f).ToArray();
        Assert.NotEqual(Hash([], tree), Hash([], Tree("c2", edited)));
        Assert.Equal(Hash([], tree), Hash([], Tree("c2", Base)));
    }

    [Fact]
    public void Globs_StarsStayInAFolder_DoubleStarsCrossThem_RootFilesMatchDoubleStarSlash()
    {
        Assert.True(HostTaskInputs.Picks(["shell/*.ts"], "shell/a.ts"));
        Assert.False(HostTaskInputs.Picks(["shell/*.ts"], "shell/sub/b.ts"));
        Assert.True(HostTaskInputs.Picks(["**/*.md"], "README.md"));
        Assert.True(HostTaskInputs.Picks(["**/*.md"], "docs/a/b.md"));
        Assert.True(HostTaskInputs.Picks(["!**/*.md"], "core/x.cs"));
        Assert.False(HostTaskInputs.Picks(["!**/*.md"], "docs/a.md"));
        Assert.True(HostTaskInputs.Picks(["shell/?.ts"], "shell/a.ts"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("!")]
    [InlineData("/etc/**")]
    [InlineData("C:/x/**")]
    [InlineData("../x/**")]
    [InlineData("shell\\**")]
    public void BadInputs_AreRefused(string input) =>
        Assert.Throws<ArgumentException>(() => HostTaskRules.ValidateInputs([input]));

    [Fact]
    public void GoodInputs_PassValidation() => HostTaskRules.ValidateInputs(["shell/**", "!**/*.md", "core/src/**"]);
}
