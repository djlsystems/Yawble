using System.Text.Json.Nodes;
using Yawble.Core.Bus;

namespace Yawble.Core.Teams;

/// <summary>What the new computer says about a name for a team that moves to it.</summary>
/// <param name="Asked">The name in its normal form, no longer than <see cref="TeamMoveName.MaxLength"/>.</param>
/// <param name="Code">Why it cannot be used (<see cref="TeamMoveName"/>); null when it is free.</param>
/// <param name="Suggestion">A free name like it, only with <see cref="TeamMoveName.Taken"/>.</param>
/// <param name="Text">The sentence for a name that is refused for its branch part; it names no other team.</param>
public sealed record MoveNameAnswer(string Asked, string? Code = null, string? Suggestion = null, string? Text = null)
{
    /// <summary>As the preview answers it: <c>{asked, free, suggestion?, code?, text?}</c>.</summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject { ["asked"] = Asked, ["free"] = Code is null };
        if (Suggestion is not null) json["suggestion"] = Suggestion;
        if (Code is not null) json["code"] = Code;
        if (Text is not null) json["text"] = Text;
        return json;
    }
}

/// <summary>
/// The name and the key of a team that moves to this computer. The name follows the rule of every team name (<see cref="TeamNames"/>, no '/', a branch
/// part of its own) and the move's own cap. A move never takes another name than the one it was given, and the team keeps its key: what is taken stops
/// it. The sentences here go to the cloud, the audit and the log, so none holds a key or the name of another team.
/// </summary>
public static class TeamMoveName
{
    public const string Empty = "name_empty";
    public const string Invalid = "name_invalid";
    public const string TooLong = "name_too_long";
    public const string Taken = "name_taken";
    public const string KeyTaken = "key_taken";

    /// <summary>The longest name that can be chosen in a move. A present name that is longer moves as it is.</summary>
    public const int MaxLength = 80;

    /// <summary>How many names are tried for a suggestion.</summary>
    public const int MaxTries = 20;

    public const string TakenText = "A team on this computer already has the name the moved team would get.";
    public const string PartTakenText = "Another team on this computer already uses the branch name the moved team would get.";
    public const string KeyTakenText = "Another team on this computer already uses the moved team's key, as its key or as an old key.";

    /// <summary>What is wrong with a normalised name whatever teams are here, or null.</summary>
    public static string? Problem(string normal) =>
        normal.Length == 0 ? Empty : normal.Contains('/') ? Invalid : normal.Length > MaxLength ? TooLong : null;

    /// <summary>The chosen name in its normal form; refused when it breaks a rule (<see cref="Problem"/>).</summary>
    public static string Chosen(string name)
    {
        var normal = TeamNames.Normalize(name);
        return Problem(normal) switch
        {
            null => normal,
            Empty => throw new MoveRefusal(Empty, "the name for the moved team is empty"),
            Invalid => throw new MoveRefusal(Invalid, "the name for the moved team has a '/'"),
            var code => throw new MoveRefusal(code, $"the name for the moved team is longer than {MaxLength} characters"),
        };
    }

    /// <summary>Whether <paramref name="name"/> can be used here. <paramref name="others"/>: the names of the teams here, without the moving team's own copy.</summary>
    public static MoveNameAnswer Check(string name, IReadOnlyList<string> others)
    {
        var asked = TeamNames.Normalize(name);
        if (Problem(asked) is { } code) return new MoveNameAnswer(Cut(asked), code);
        var same = others.Any(o => TeamNames.Same(o, asked));
        if (!same && TeamRepos.BranchPartHolder(asked, others) is null) return new MoveNameAnswer(asked);
        return new MoveNameAnswer(asked, Taken, Suggest(asked, others),
            same ? null : $"'{asked}' would use the same branch name as another team on this computer. Choose another name.");
    }

    private static string? Suggest(string name, IReadOnlyList<string> others)
    {
        for (var n = 2; n < MaxTries + 2; n++)
        {
            var candidate = TeamPackageImport.NumberedName(name, n);
            if (candidate.Length > MaxLength) return null;
            if (!others.Any(o => TeamNames.Same(o, candidate)) && TeamRepos.BranchPartHolder(candidate, others) is null) return candidate;
        }
        return null;
    }

    /// <summary>Cut to the cap, never through the middle of a character of two halves.</summary>
    private static string Cut(string text) =>
        text.Length <= MaxLength ? text : text[..(char.IsHighSurrogate(text[MaxLength - 1]) ? MaxLength - 1 : MaxLength)];
}
