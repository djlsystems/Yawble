using System.Globalization;
using System.Text.RegularExpressions;

namespace Yawble.Core.Teams;

/// <summary>The kinds of numbered row a person or an agent names: the six shown kinds.</summary>
public enum IdentKind
{
    Card,
    Deliverable,
    BusRun,
    Message,
    HostTaskRun,
    ScriptRun,
}

/// <summary>
/// A row's identifier: <c>&lt;KEY&gt;-&lt;letter?&gt;&lt;number&gt;</c>. The team key is upper case; a card has no letter, a
/// deliverable has D, a bus run R, a message M, a host-task run T and a script run S: <c>ENG-1713</c>, <c>ENG-D18398</c>,
/// <c>ENG-R482</c>, <c>ENG-M18474</c>, <c>ENG-T31</c>, <c>ENG-S7</c>.
/// </summary>
public readonly record struct Ident(string Key, IdentKind Kind, long Number)
{
    /// <summary>The kind's letter in the identifier; empty for a card.</summary>
    public static string LetterOf(IdentKind kind) => kind switch
    {
        IdentKind.Card => "",
        IdentKind.Deliverable => "D",
        IdentKind.BusRun => "R",
        IdentKind.Message => "M",
        IdentKind.HostTaskRun => "T",
        IdentKind.ScriptRun => "S",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The word that names the kind in text ("card 1713", "deliverable 17712").</summary>
    public static string WordOf(IdentKind kind) => kind switch
    {
        IdentKind.Card => "card",
        IdentKind.Deliverable => "deliverable",
        IdentKind.BusRun => "run",
        IdentKind.Message => "message",
        IdentKind.HostTaskRun => "task run",
        IdentKind.ScriptRun => "script run",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>The identifier as shown: <c>ENG-D18398</c>.</summary>
    public string Format() => Format(Key, Kind, Number);

    public override string ToString() => Format();

    /// <summary>The identifier of row <paramref name="number"/> of <paramref name="kind"/> in the team keyed <paramref name="key"/>.</summary>
    public static string Format(string key, IdentKind kind, long number) =>
        key.ToUpperInvariant() + "-" + LetterOf(kind) + number.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// <see cref="Format(string, IdentKind, long)"/> with the team's first key of <paramref name="teamKeys"/>; the bare number
    /// when the team has no key (a team not yet keyed shows what it always showed).
    /// </summary>
    public static string Show(IReadOnlyCollection<string>? teamKeys, IdentKind kind, long number) =>
        teamKeys?.FirstOrDefault() is { Length: > 0 } key ? Format(key, kind, number) : number.ToString(CultureInfo.InvariantCulture);

    /// <summary>The pattern of an identifier in running text (any case), as the design states it: key, optional letter, number.</summary>
    public const string Pattern = @"\b([A-Za-z][A-Za-z0-9]{1,9})-([DRMTSdrmts]?)([0-9]+)\b";

    private static readonly Regex Whole = new("^" + Pattern.Replace(@"\b", "") + "$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Text that names a row, as <see cref="Read"/> parsed it. <see cref="Key"/> is null for a bare number (the caller's own
    /// team); <see cref="Kind"/> is null when the text does not say (a bare number, "#17712").
    /// </summary>
    public sealed record Reading(string? Key, IdentKind? Kind, long Number);

    private static readonly (string Word, IdentKind Kind)[] Words =
    [
        ("deliverable", IdentKind.Deliverable), ("card", IdentKind.Card), ("message", IdentKind.Message), ("msg", IdentKind.Message),
        ("script run", IdentKind.ScriptRun), ("task run", IdentKind.HostTaskRun), ("bus run", IdentKind.BusRun), ("run", IdentKind.BusRun),
    ];

    private static IdentKind? KindOfLetter(string letter) => letter.ToUpperInvariant() switch
    {
        "" => IdentKind.Card,
        "D" => IdentKind.Deliverable,
        "R" => IdentKind.BusRun,
        "M" => IdentKind.Message,
        "T" => IdentKind.HostTaskRun,
        "S" => IdentKind.ScriptRun,
        _ => null,
    };

    /// <summary>
    /// Reads one number as it is written today or as an identifier: <c>ENG-1713</c>, <c>eng-d18398</c>, <c>1713</c>,
    /// <c>(10853)</c>, <c>#17712</c>, <c>card 1713</c>, <c>Card ENG-1713</c>, <c>deliverable 17712</c>. A word ahead of the
    /// number gives the kind, and must agree with the identifier's letter ("card ENG-D5" is refused). A backlog label (B and a number)
    /// is no row here. Null when the text is none of these.
    /// </summary>
    public static Reading? Read(string? text)
    {
        var t = (text ?? "").Trim();
        if (t.Length >= 2 && t[0] == '(' && t[^1] == ')') t = t[1..^1].Trim();
        IdentKind? worded = null;
        foreach (var (word, kind) in Words)
            if (t.StartsWith(word, StringComparison.OrdinalIgnoreCase) && t.Length > word.Length && (char.IsWhiteSpace(t[word.Length]) || t[word.Length] is ':' or '#'))
            {
                worded = kind;
                t = t[word.Length..].TrimStart(' ', '\t', ':');
                break;
            }
        if (t.StartsWith('#')) t = t[1..].TrimStart();
        if (Whole.Match(t) is { Success: true } m)
        {
            if (KindOfLetter(m.Groups[2].Value) is not { } kind || !long.TryParse(m.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)) return null;
            if (worded is { } w && w != kind) return null;
            return new Reading(m.Groups[1].Value.ToUpperInvariant(), kind, n);
        }
        if (t.Length > 0 && t.All(char.IsAsciiDigit) && long.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var bare))
            return new Reading(null, worded, bare);
        return null;
    }

    /// <summary>
    /// The number a tool parameter or a quoted reference gives, for a row of <paramref name="expected"/> kind. The
    /// identifier's kind must be <paramref name="expected"/>, a word's too; a bare number is of the expected kind. When
    /// <paramref name="teamKeys"/> (the context team's key and its old keys) is given, an identifier of another team's key
    /// is no number of this team: null. Null also when the text is no number.
    /// </summary>
    public static long? NumberOf(string? text, IdentKind expected, IReadOnlyCollection<string>? teamKeys = null)
    {
        if (Read(text) is not { } r || (r.Kind is { } k && k != expected)) return null;
        return r.Key is null || Owns(teamKeys, r.Key) ? r.Number : null;
    }

    /// <summary>True when <paramref name="teamKeys"/> is not given (any key) or holds <paramref name="key"/> (any case).</summary>
    public static bool Owns(IReadOnlyCollection<string>? teamKeys, string key) =>
        teamKeys is null || teamKeys.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What a refusal says a parameter of <paramref name="kind"/> takes.
    /// </summary>
    public static string Expected(IdentKind kind, string key = "ENG") =>
        $"a {WordOf(kind)} number: \"{Format(key, kind, 1713)}\", \"1713\" or 1713";
}
