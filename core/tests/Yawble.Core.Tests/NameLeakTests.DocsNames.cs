using System.Text.RegularExpressions;
using Xunit;
using Yawble.Core.Tests.Gateway;

namespace Yawble.Core.Tests;

/// <summary>
/// The README and the documents in docs/ never name an agent Yawble does not offer: not the agent's name, in any letter
/// case and inside a longer word too, and not its command (the whole word "agy"), not even to say it is unsupported.
/// The app's own notice, its code, its tests and its code comments may name it; only these two places may not.
/// </summary>
public sealed partial class NameLeakTests
{
    /// <summary>The agent's name in any letter case, also inside a word ("Antigravity-cli", "myantigravity"); its command as a whole word.</summary>
    private static readonly Regex DocsAgentName = new(@"antigravity|\bagy\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsReadmeOrDocs(string file) =>
        file == "README.md" || file.StartsWith("docs/", StringComparison.Ordinal);

    private static List<string> ScanDocsForAgentName(string root, IEnumerable<string> files)
    {
        var problems = new List<string>();
        foreach (var file in files.Where(IsReadmeOrDocs))
        {
            if (DocsAgentName.IsMatch(file)) problems.Add($"{file}: the path");
            var bytes = File.ReadAllBytes(Path.Combine(root, file));
            if (Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8000)) >= 0) continue; // binary
            var lines = System.Text.Encoding.UTF8.GetString(bytes).Split('\n');
            for (var i = 0; i < lines.Length; i++)
                if (DocsAgentName.IsMatch(lines[i])) problems.Add($"{file}:{i + 1}: {Trim(lines[i])}");
        }
        return problems;
    }

    [Fact]
    public void TheReadmeAndTheDocsDoNotNameAnAgentYawbleDoesNotOffer()
    {
        var problems = ScanDocsForAgentName(Binaries.RepoRoot, RepositoryFiles(Binaries.RepoRoot));
        Assert.True(problems.Count == 0, $"{problems.Count} lines:\n" + string.Join("\n", problems.Take(200)));
    }

    /// <summary>Each word, put into a line of the README or of a document in docs/, fails the check, and so does a path with it; the same lines without it, a word that only contains "agy" and the same name outside the two places pass.</summary>
    [Theory]
    [InlineData("Antigravity")]
    [InlineData("antigravity")]
    [InlineData("ANTIGRAVITY")]
    [InlineData("AntiGravity")]
    [InlineData("the antigravity-cli program")]
    [InlineData("myAntigravityHelper")]
    [InlineData("agy")]
    [InlineData("Agy")]
    [InlineData("run `agy` here")]
    public void TheAgentNameCheck_FailsWithEachWordPutIn_AndPassesWithout(string word)
    {
        var root = Path.Combine(Path.GetTempPath(), "yawble-docs-names-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Write(string file, string text)
            {
                var path = Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
            Write("README.md", $"One line.\nTwo: {word}.\n");
            Write("docs/features.md", $"Fine.\nSee {word} for more.\n");
            Write("docs/clean.md", "Nothing of it here. A longer word that contains the letters, such as pageygrid, is not the word.\n");
            Write("docs/sub/deeper.md", $"{word}\n");
            Write("shell/src/screen.ts", $"// {word} is named in code\n");
            Write("core/src/Notice.cs", $"var notice = \"{word}\";\n");

            var problems = ScanDocsForAgentName(root, ["README.md", "docs/features.md", "docs/clean.md", "docs/sub/deeper.md", "shell/src/screen.ts", "core/src/Notice.cs"]);

            Assert.Equal(["README.md:2", "docs/features.md:2", "docs/sub/deeper.md:1"], problems.Select(p => p[..p.IndexOf(": ", StringComparison.Ordinal)]).ToList());

            var path = "docs/" + word.Replace(' ', '-').Replace("`", "") + ".md";
            Write(path, "Fine.\n");
            Assert.Contains($"{path}: the path", ScanDocsForAgentName(root, [path]));

            foreach (var file in new[] { "README.md", "docs/features.md", "docs/sub/deeper.md" })
                Write(file, "One line.\nTwo: nothing.\n");
            Assert.Empty(ScanDocsForAgentName(root, ["README.md", "docs/features.md", "docs/clean.md", "docs/sub/deeper.md"]));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}
