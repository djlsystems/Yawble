namespace Yawble.Core.Skills;

/// <summary>
/// The Concierge's lessons, the global custom skill concierge_retros (roles: concierge): what it should do differently
/// next time, across every team. The same pattern as a team's <see cref="TeamRetros"/>: the Concierge writes the whole
/// text with concierge_retros_write after a retrospective, the person reads and edits it in Settings > Skills, every turn
/// of the Concierge gets it in its prompt, and every write is a version (skill_versions) the person can restore.
/// </summary>
public static class ConciergeRetros
{
    public const string Name = "concierge_retros";

    /// <summary>The name of the built-in skill that says how to do the retrospective.</summary>
    public const string HowTo = "concierge-retrospective";

    /// <summary>
    /// The most the Concierge may write when the person picked no limit (the text goes into every turn's prompt);
    /// Settings > Concierge offers <see cref="Limits"/>.
    /// </summary>
    public const int DefaultMaxChars = 8_000;

    /// <summary>The lessons limits the person can pick in Settings > Concierge, in characters.</summary>
    public static readonly IReadOnlyList<int> Limits = [3_000, 8_000, 16_000, 32_000];

    /// <summary>The lessons the prompt's other budgets were sized with: lessons past this widen the prompt by as much.</summary>
    public const int PromptBaseChars = 3_000;

    /// <summary>The writer of the Concierge's own writes.</summary>
    public const string Writer = "concierge";

    public const string Description = "Lessons from the Concierge's earlier work across the teams, kept by its retrospectives. Already in every turn's prompt.";

    public const string PromptHeading = "Lessons from your earlier work";

    /// <summary>The skills whose every write is kept as a version, and the scope each lives in.</summary>
    public static bool IsVersioned(string name, long? teamId) => teamId is null ? name == Name : name == TeamRetros.Name || TeamLessonTopics.IsTopic(name);
}

public sealed partial class SkillCatalog
{
    /// <summary>The Concierge's own concierge_retros skill (the global one), or null.</summary>
    public Skill? ConciergeRetrosSkill() => Custom(null).FirstOrDefault(s => s.Name == ConciergeRetros.Name);

    /// <summary>The Concierge's lessons now: the text a turn's prompt carries and the version it was read at.</summary>
    public TeamRetrosState ConciergeRetrosNow()
    {
        var body = ConciergeRetrosSkill()?.Body;
        return new TeamRetrosState(string.IsNullOrWhiteSpace(body) ? null : body, CurrentVersion(null, ConciergeRetros.Name));
    }

    /// <summary>
    /// concierge_retros_write: the whole new text of the Concierge's lessons. Refused above
    /// <paramref name="maxChars"/> (Settings > Concierge; <see cref="ConciergeRetros.DefaultMaxChars"/> when not given), and when the text changed since the Concierge read it
    /// (<paramref name="seenVersion"/>: the version in its prompt), so the person's edit in Settings is never overwritten
    /// unread. Keeps the skill's description and roles when it exists, creates it (roles: concierge) on the first write.
    /// </summary>
    public SkillVersion WriteConciergeRetros(string text, int? seenVersion, int? maxChars = null)
    {
        const string tool = "concierge_retros_write";
        var body = (text ?? "").ReplaceLineEndings("\n").Trim();
        if (body.Length == 0)
            throw new TeamRetrosRefusal("empty", $"{tool} takes the whole new text of your lessons; it cannot be empty. To keep the lessons as they are, do not write.");
        var max = maxChars ?? ConciergeRetros.DefaultMaxChars;
        if (body.Length > max)
            throw new TeamRetrosRefusal("too_long", $"your lessons are at most {max:N0} characters (Settings > Concierge); this text is {body.Length:N0}. " +
                "Merge or drop lessons (keep the ones you should act on in a later turn) and write it again.");
        var existing = ConciergeRetrosSkill();
        Save(ConciergeRetros.Name, existing?.Description ?? ConciergeRetros.Description, existing?.Roles ?? [ConciergeRole], body, null,
            new VersionStamp(ConciergeRetros.Writer, null, null), (c, tx) =>
            {
                var now = CurrentVersion(c, tx, null, ConciergeRetros.Name);
                if (now == 0 || seenVersion == now) return;
                var last = Versions(c, tx, null, ConciergeRetros.Name, 1).FirstOrDefault();
                var who = last?.Writer == TeamRetros.PersonWriter ? "the person (in Settings > Skills)" : "another conversation of yours";
                throw new TeamRetrosRefusal("changed", $"your lessons changed since this turn began (now version {now}, written by {who}): " +
                    "keep that text (never drop the person's edits), merge your lessons into it and write the whole text again.");
            });
        return Versions((long?)null, ConciergeRetros.Name, 1)[0];
    }

    /// <summary>The Concierge's settings line: how many lessons, and the last write.</summary>
    public TeamLessons ConciergeLessons()
    {
        var skill = ConciergeRetrosSkill();
        var last = Versions((long?)null, ConciergeRetros.Name, 1).FirstOrDefault();
        return new TeamLessons(TeamRetros.CountLessons(skill?.Body), last?.Version ?? 0, last?.WrittenAt ?? skill?.UpdatedAt, last?.Writer, null, skill?.Id);
    }
}
