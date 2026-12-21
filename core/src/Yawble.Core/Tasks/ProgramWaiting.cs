using Yawble.Core.Teams;

namespace Yawble.Core.Tasks;

/// <summary>
/// A program that keeps its approval but waits for a dependency on this computer: "waiting: &lt;what is missing&gt;".
/// It refuses to run with that reason, and is checked again each time it is asked to run, so it resolves itself once the
/// dependency is installed (no restart).
/// </summary>
public static class ProgramWaiting
{
    /// <summary>The precondition number of a refusal for a program that waits for a dependency.</summary>
    public const int Precondition = 11;

    public const string Prefix = "waiting: ";

    /// <summary>
    /// What is missing here for <paramref name="need"/>, each with its plain fix, or empty. The program is looked for only
    /// when it is a name on the PATH or a full path (a path inside a repository or folder is checked when the run is
    /// evaluated); each toolchain must be present at its minimum version.
    /// </summary>
    public static IReadOnlyList<string> Missing(TeamProgramNeed need, IDependencyProbe probe)
    {
        var missing = new List<string>();
        var program = need.Program.Trim();
        var byName = program.Length > 0 && !program.Contains('/') && !program.Contains('\\');
        if ((byName || Path.IsPathFullyQualified(program)) && probe.ResolveProgram(program) is null)
            missing.Add(byName
                ? $"the program '{program}' is not on this computer's PATH (install it, or give its full path)"
                : $"the program {program} is not on this computer");
        foreach (var t in need.Toolchains.Where(t => !string.IsNullOrWhiteSpace(t.Name)))
        {
            var version = probe.Toolchain(t.Name);
            if (version is null) missing.Add($"{t.Name} is not installed ({Toolchains.Fix(t.Name, t.MinVersion)})");
            else if (!Toolchains.AtLeast(version, t.MinVersion)) missing.Add($"{t.Name} {version} is older than {t.MinVersion} ({Toolchains.Fix(t.Name, t.MinVersion)})");
        }
        return missing;
    }

    /// <summary>"waiting: a; b", or null when nothing is missing.</summary>
    public static string? Text(IReadOnlyList<string> missing) => missing.Count == 0 ? null : Prefix + string.Join("; ", missing);
}
