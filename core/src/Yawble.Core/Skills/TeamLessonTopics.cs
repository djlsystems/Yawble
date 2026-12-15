using Microsoft.Data.Sqlite;
using Yawble.Core.Storage;

namespace Yawble.Core.Skills;

/// <summary>
/// A team's lessons by topic: team-scoped skills named lessons-&lt;topic&gt; (roles: any) the Manager keeps with
/// team_lessons_topic_write. team_retros, in every run's prompt, holds the lessons most runs act on and is capped at
/// <see cref="TeamRetros.MaxChars"/>; a lesson only some work needs (one tool, one part of the repository) moves to a
/// topic instead of being dropped. A topic is not in the prompt: it is listed with the other skills, by its description
/// ("Team lessons: ..."), and a run loads it with skills_get when its work touches it. Every write is a version, as
/// team_retros' are; the person reads, edits and restores them in Settings > Skills.
/// </summary>
public static class TeamLessonTopics
{
    public const string Prefix = "lessons-";

    /// <summary>The most one topic may hold.</summary>
    public const int MaxChars = 12_000;

    /// <summary>The most topics a team keeps: each is a line in every run's list of skills.</summary>
    public const int MaxTopics = 16;

    /// <summary>The most characters of a topic's name (after the prefix).</summary>
    public const int TopicChars = 30;

    /// <summary>The most characters of what a topic is about (its description's middle).</summary>
    public const int AboutChars = 150;

    public static bool IsTopic(string name) => name.StartsWith(Prefix, StringComparison.Ordinal) && name.Length > Prefix.Length;

    /// <summary>The skill name of a topic ("git" -> lessons-git; "lessons-git" stays), or a refusal.</summary>
    public static string NameOf(string topic)
    {
        var t = (topic ?? "").Trim().ToLowerInvariant();
        if (t.StartsWith(Prefix, StringComparison.Ordinal)) t = t[Prefix.Length..];
        if (t.Length is 0 or > TopicChars || !t.All(ch => ch is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-') || t.StartsWith('-') || t.EndsWith('-'))
            throw new TeamRetrosRefusal("bad_topic", $"a topic is 1-{TopicChars} lower-case letters, digits and hyphens, e.g. 'git', 'e2e-tests' or 'release'");
        return Prefix + t;
    }

    /// <summary>The description every run's list of skills shows for a topic.</summary>
    public static string DescriptionFor(string about) => $"Team lessons: {about.Trim().TrimEnd('.')}. Load it when your work touches this.";

    /// <summary>A topic's description when it has none yet (a restore of a removed topic).</summary>
    public static string DefaultDescription(string name) => DescriptionFor(name[Prefix.Length..].Replace('-', ' '));
}

public sealed partial class SkillCatalog
{
    /// <summary>The team's lesson topics, by name.</summary>
    public IReadOnlyList<Skill> LessonTopics(long teamId) =>
        Custom(teamId).Where(s => TeamLessonTopics.IsTopic(s.Name)).OrderBy(s => s.Name, StringComparer.Ordinal).ToList();

    /// <summary>A topic's current version (0: never written).</summary>
    public int LessonTopicVersion(long teamId, string name) => CurrentVersion(teamId, name);

    /// <summary>
    /// team_lessons_topic_write: the whole new text of one topic, or an empty text to remove it. Refused when the topic
    /// changed since the writer read it (<paramref name="seenVersion"/>: its last skills_get or write in the run), past
    /// <see cref="TeamLessonTopics.MaxChars"/>, past <see cref="TeamLessonTopics.MaxTopics"/> topics, and for a new topic
    /// without <paramref name="about"/>. Returns the new version, or null when the topic was removed.
    /// </summary>
    public SkillVersion? WriteLessonTopic(long teamId, string topic, string? about, string text, string writer, long? deliverable, int? seenVersion)
    {
        var name = TeamLessonTopics.NameOf(topic);
        var body = (text ?? "").ReplaceLineEndings("\n").Trim();
        var a = (about ?? "").Trim();
        if (a.Contains('\n') || a.Length > TeamLessonTopics.AboutChars)
            throw new TeamRetrosRefusal("bad_about", $"about is one line of at most {TeamLessonTopics.AboutChars} characters, e.g. 'git, branches and merging'");
        var existing = Custom(teamId).FirstOrDefault(s => s.Name == name);
        Action<SqliteConnection, SqliteTransaction> check = (c, tx) =>
        {
            var now = CurrentVersion(c, tx, teamId, name);
            if (existing is null || seenVersion == now) return;
            throw new TeamRetrosRefusal("changed", seenVersion is null
                ? $"{name} is at version {now} and you have not read it in this run: load it with skills_get {name}, merge into that text and write the whole text again."
                : $"{name} changed since you read it (version {seenVersion}, now {now}): load it again with skills_get {name}, keep that text (never drop the person's edits) and merge into it.");
        };
        if (body.Length == 0)
        {
            if (existing is null) throw new TeamRetrosRefusal("no_such_topic", $"there is no topic {name} to remove");
            using var c = Open();
            using var tx = c.BeginTransaction();
            check(c, tx);
            c.Exec(tx, "DELETE FROM skills WHERE name = $n AND team_id = $t;", ("$n", name), ("$t", teamId));
            tx.Commit();
            return null;
        }
        if (body.Length > TeamLessonTopics.MaxChars)
            throw new TeamRetrosRefusal("too_long", $"a lesson topic is at most {TeamLessonTopics.MaxChars} characters; this text is {body.Length}. " +
                "Merge or drop lessons, or split the topic in two, and write it again.");
        if (existing is null && LessonTopics(teamId).Count >= TeamLessonTopics.MaxTopics)
            throw new TeamRetrosRefusal("too_many_topics", $"your team keeps at most {TeamLessonTopics.MaxTopics} lesson topics: merge this into one of " +
                string.Join(", ", LessonTopics(teamId).Select(s => s.Name)) + ", or merge two of them first (an empty text removes a topic).");
        if (existing is null && a.Length == 0)
            throw new TeamRetrosRefusal("about_needed", $"a new topic needs about: one line on what its lessons cover (every run sees it in its list of skills), e.g. 'git, branches and merging'");
        var description = a.Length > 0 ? TeamLessonTopics.DescriptionFor(a) : existing!.Description;
        Save(name, description, existing?.Roles ?? ["any"], body, teamId, new VersionStamp(writer, deliverable, null), check);
        return Versions(teamId, name, 1)[0];
    }
}
