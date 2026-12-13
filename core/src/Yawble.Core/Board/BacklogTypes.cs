namespace Yawble.Core.Board;

/// <summary>
/// A backlog item's type: what kind of work it is. Exactly one of <see cref="All"/>, kept and answered in that spelling;
/// input is read in any letter case (padding trimmed) and stored as the canonical word.
/// </summary>
public static class BacklogTypes
{
    public const string Fix = "Fix";
    public const string Feature = "Feature";
    public const string Infrastructure = "Infrastructure";
    public const string Research = "Research";
    public const string Other = "Other";

    /// <summary>Every type, in the order they are offered.</summary>
    public static readonly IReadOnlyList<string> All = [Fix, Feature, Infrastructure, Research, Other];

    /// <summary>The refusal for a missing or unknown type, word for word.</summary>
    public const string Refusal = "type must be one of: Fix, Feature, Infrastructure, Research, Other";

    /// <summary>One line on what each type means, for whoever files an item.</summary>
    public static readonly IReadOnlyList<(string Type, string Meaning)> Meanings =
    [
        (Fix, "something broken or wrong today (bugs, regressions, flaky or wrong tests, leaks)"),
        (Feature, "new or changed behaviour people use"),
        (Infrastructure, "build, release, deploy, cloud/Azure resources, CI tooling, migrations-only or internal plumbing with no user-visible change"),
        (Research, "design docs, measurements, investigations, throwaway prototypes; no product code"),
        (Other, "anything that fits none of the above"),
    ];

    /// <summary>The canonical spelling of <paramref name="given"/> (any case, padding trimmed); null when it is none of them.</summary>
    public static string? Canonical(string? given)
    {
        if (given is null) return null;
        var t = given.Trim();
        return All.FirstOrDefault(x => string.Equals(x, t, StringComparison.OrdinalIgnoreCase));
    }
}
