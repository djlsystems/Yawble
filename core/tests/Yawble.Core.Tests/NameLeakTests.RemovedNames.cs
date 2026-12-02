using System.Text.RegularExpressions;
using Xunit;
using Yawble.Core.Tests.Gateway;

namespace Yawble.Core.Tests;

/// <summary>
/// The app's automation is scripts, and nothing in the repository is named otherwise: one word (written here in two
/// halves, so this file passes its own check) and the names of a library of schemas are in no path and no line, in any
/// letter case, inside identifiers too. The only places they may stand: the numbered migrations up to the one that
/// drops those tables and the tests of migrations (the database's history is not rewritten), the continuous-integration
/// folder of that name, the macOS file type of that name in the list of files the app does not open, and the public
/// suffix list (kept as it comes).
/// </summary>
public sealed partial class NameLeakTests
{
    private const string Word = "work" + "flow";

    private static readonly Regex RemovedWord = new(Word, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The plain word "schema" (a JSON schema, the database's schema) is not a removed name; the names below, made from it, are.</summary>
    private const string Lower = "sche" + "ma", Upper = "Sche" + "ma";

    /// <summary>The schema library's names: its tools, its screens, its tables and its calls.</summary>
    private static readonly Regex SchemaLibrary = new(
        $@"{Lower}s?_(?:list|get|save|versions)|{Upper}s(?:Tab|Rpc|Library)|{Upper}(?:Tree|Diff|Usage)\b|{Lower}Model|BuiltIn{Upper}s|" +
        $@"\b{Lower}s\.(?:list|get|save|check|versions|export|import|usage)\b|[""'`]{Lower}s\.[""'`]",
        RegexOptions.CultureInvariant);

    /// <summary>The continuous-integration folder, wherever a path or a line names it.</summary>
    private static readonly Regex CiFolder = new(@"\.github[/\\]" + Word + "s", RegexOptions.CultureInvariant);

    /// <summary>The list of file types the app does not open, and the macOS type in it.</summary>
    private const string OpenDocument = "shell/src/main/open-document.ts";
    private static readonly Regex MacFileType = new("'" + Word + "'", RegexOptions.CultureInvariant);

    /// <summary>The README and the features page say what a script is for: "a deterministic" one of the removed word, the
    /// general idea (known steps run the same way every time), not a name of anything in the app. Only that phrase, only there.</summary>
    private static readonly string[] DocsThatDescribeScripts = ["README.md", "docs/features.md"];
    private static readonly Regex DeterministicPhrase = new(@"\bdeterministic " + Word + @"s?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>The last numbered migration that may name the dropped tables: the one that drops them.</summary>
    private const int LastMigrationWithTheOldNames = 68;

    [GeneratedRegex(@"^core/src/Yawble\.Core/Storage/Migrations/(\d{4})_[^/]+\.sql$")]
    private static partial Regex MigrationFile();

    /// <summary>A test file of migrations: it names old tables, columns and kinds to make a database of an earlier version.</summary>
    [GeneratedRegex(@"^core/tests/[^/]+/(?:[^/]+/)*[^/]*Migration[^/]*Tests\.cs$")]
    private static partial Regex MigrationTestFile();

    /// <summary>Whether a file may name what the migrations dropped: a shipped migration up to the one that drops it, or the public suffix list.</summary>
    private static bool MayNameTheOldTables(string file) =>
        ThirdParty.Contains(file)
        || (MigrationFile().Match(file) is { Success: true } m && int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) <= LastMigrationWithTheOldNames);

    private static bool HasRemovedName(string text) => RemovedWord.IsMatch(text) || SchemaLibrary.IsMatch(text);

    [Fact]
    public void NoFileNamesTheRemovedAutomationOrItsSchemaLibrary()
    {
        var problems = ScanForRemovedNames(Binaries.RepoRoot, RepositoryFiles(Binaries.RepoRoot));
        Assert.True(problems.Count == 0, $"{problems.Count} lines:\n" + string.Join("\n", problems.Take(200)));
    }

    /// <summary>The check flags the word in a path and in a line, in any case and inside an identifier, and the schema library's names; it passes over the places that may hold them, and only those.</summary>
    [Fact]
    public void RemovedNames_AreFlaggedInPathsAndLines_ExceptInMigrationsTheirTestsTheCiFolderAndTheMacFileType()
    {
        var root = Path.Combine(Path.GetTempPath(), "yawble-removed-names-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Write(string file, string text)
            {
                var path = Path.Combine(root, file.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, text);
            }
            var upper = char.ToUpperInvariant(Word[0]) + Word[1..];
            string[] flagged =
            [
                "docs/features.md", "core/src/A.cs", "core/src/B.cs", $"shell/src/{upper}Pane.vue", "core/src/C.cs", "shell/src/api.ts",
                "core/src/Yawble.Core/Storage/Migrations/0069_later.sql", "shell/src/main/other.ts", "core/tests/Yawble.Core.Tests/Storage/DbTests.cs",
                "docs/scripts.md",
            ];
            Write(flagged[0], $"A script is a deterministic {Word}.\nA {Word} runs steps.\n"); // line 1 passes, line 2 does not
            Write(flagged[1], $"class {upper}Runner {{ }}\n");
            Write(flagged[2], $"var x = is{upper.ToUpperInvariant()};\n");
            Write(flagged[3], "<template />\n");
            Write(flagged[4], $"Tool(\"{Lower}s_list\");\n");
            Write(flagged[5], $"const prefixes = ['{Lower}s.'];\n");
            Write(flagged[6], $"DROP TABLE {Word}s;\n");
            Write(flagged[7], $"const types = ['{Word}'];\n");
            Write(flagged[8], $"// the {Word}_runs table\n");
            Write(flagged[9], $"A script is a deterministic {Word}.\n"); // the phrase only in the README and the features page
            string[] passed =
            [
                "docs/clean.md", "core/src/Yawble.Core/Storage/Migrations/0060_old.sql", "core/src/Yawble.Core/Storage/Migrations/0068_drop.sql",
                "core/tests/Yawble.Core.Tests/Storage/Migration0068Tests.cs", "core/tests/Yawble.Core.Tests/Ui/StoppedRunMigrationTests.cs",
                $".github/{Word}s/build.yml", "docs/ci.md", OpenDocument, "README.md",
            ];
            Write(passed[0], "A script's settings follow a JSON schema; the database schema has a scripts table.\n");
            Write(passed[1], $"ALTER TABLE scripts RENAME TO {Word}s;\n");
            Write(passed[2], $"DROP TABLE {Word}s;\nDROP TABLE {Lower}_versions;\n");
            Write(passed[3], $"INSERT INTO {Word}_runs (id) VALUES (1);\n");
            Write(passed[4], $"INSERT INTO board_cards ({Word}) VALUES (5);\n");
            Write(passed[5], "on: push\n");
            Write(passed[6], $"The build runs from .github/{Word}s/build.yml.\n");
            Write(passed[7], $"const never = ['scpt', '{Word}', 'desktop'];\n");
            Write(passed[8], $"Scripts: a script can be a deterministic {Word}, or several Deterministic {upper}s.\n");

            var problems = ScanForRemovedNames(root, flagged.Concat(passed));
            var files = problems.Select(p => p[..p.IndexOf(':')]).Distinct().Order(StringComparer.Ordinal).ToList();

            Assert.Equal(flagged.Order(StringComparer.Ordinal), files);
            Assert.Contains($"shell/src/{upper}Pane.vue: the path", problems);
            Assert.DoesNotContain(problems, p => p.StartsWith("docs/features.md:1:", StringComparison.Ordinal));
            Assert.Contains(problems, p => p.StartsWith("docs/features.md:2:", StringComparison.Ordinal));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private static List<string> ScanForRemovedNames(string root, IEnumerable<string> files)
    {
        var problems = new List<string>();
        foreach (var file in files)
        {
            if (MayNameTheOldTables(file)) continue;
            if (HasRemovedName(CiFolder.Replace(file, ""))) problems.Add($"{file}: the path");
            if (MigrationTestFile().IsMatch(file)) continue;
            var bytes = File.ReadAllBytes(Path.Combine(root, file));
            if (Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8000)) >= 0) continue; // binary
            var lines = System.Text.Encoding.UTF8.GetString(bytes).Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = CiFolder.Replace(lines[i], "");
                if (file == OpenDocument) line = MacFileType.Replace(line, "");
                if (DocsThatDescribeScripts.Contains(file)) line = DeterministicPhrase.Replace(line, "");
                if (HasRemovedName(line)) problems.Add($"{file}:{i + 1}: {Trim(lines[i])}");
            }
        }
        return problems;
    }
}
