using System.Text.RegularExpressions;
using Yawble.Core.Tests.Gateway;
using Xunit;

namespace Yawble.Core.Tests.Updates;

/// <summary>
/// The shell scripts Yawble ships or runs (packaging/, scripts/) must parse in macOS's /bin/sh, which is bash 3.2.
/// Bash 3.2 takes the ")" of a case pattern inside $( ) as the end of the command substitution, so a script with
/// `$(... case "$x" in foo) ...)` fails to parse there (and nowhere else). That stopped every Mac in-app update:
/// apply-update.sh died before it changed anything. These tests read the files as text; no shell runs.
/// </summary>
public sealed class ShellScriptPortabilityTests
{
    /// <summary>A case inside $( ) on one line whose first pattern does not start with "(".</summary>
    private static readonly Regex CaseInSubstitution =
        new(@"\$\((?:[^()]|\(\([^)]*\)\))*\bcase\b[^;]*?\bin\s+(?!\()\S", RegexOptions.Compiled);

    private static IEnumerable<string> ShellScripts()
    {
        foreach (var dir in new[] { "packaging", "scripts" })
        {
            var path = Path.Combine(Binaries.RepoRoot, dir);
            if (!Directory.Exists(path)) continue;
            foreach (var f in Directory.EnumerateFiles(path, "*.sh", SearchOption.AllDirectories))
                if (!f.Contains($"{Path.DirectorySeparatorChar}node_modules{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                    yield return f;
        }
    }

    [Fact]
    public void NoShippedShellScript_PutsACasePatternInsideACommandSubstitution()
    {
        var scripts = ShellScripts().ToList();
        Assert.Contains(scripts, f => f.EndsWith(Path.Combine("mac", "apply-update.sh"), StringComparison.Ordinal));
        var problems = scripts
            .SelectMany(f => File.ReadAllLines(f).Select((line, i) => (f, line, i)))
            .Where(x => !x.line.TrimStart().StartsWith('#') && CaseInSubstitution.IsMatch(x.line))
            .Select(x => $"{Path.GetRelativePath(Binaries.RepoRoot, x.f)}:{x.i + 1}: {x.line.Trim()}")
            .ToList();
        Assert.True(problems.Count == 0,
            "bash 3.2 (macOS /bin/sh) cannot parse a case pattern inside $( ); move the loop into a function, or write the pattern as (pattern):\n"
            + string.Join("\n", problems));
    }

    [Theory]
    [InlineData("""running=$(ps -o comm= | while IFS= read -r c; do case "$c" in "$target"/*) echo "$c"; break ;; esac; done)""", true)]
    [InlineData("""x=$(case "$a" in foo) echo 1 ;; esac)""", true)]
    [InlineData("""x=$(case "$a" in (foo) echo 1 ;; esac)""", false)]
    [InlineData("""running=$(ps -o comm= | first_in_target)""", false)]
    [InlineData("""case "$target" in /*.app) ;; *) exit 1 ;; esac""", false)]
    [InlineData("""deadline=$(( $(date +%s) + 60 )); case "$p" in ''|*[!0-9]*) exit 1 ;; esac""", false)]
    public void TheCheck_FindsTheBrokenForm_AndPassesTheSafeOnes(string line, bool broken) =>
        Assert.Equal(broken, CaseInSubstitution.IsMatch(line));
}
