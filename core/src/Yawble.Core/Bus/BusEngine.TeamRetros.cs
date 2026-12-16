using Yawble.Core.Skills;

namespace Yawble.Core.Bus;

/// <summary>
/// A team's lessons (its team_retros skill). Every run of the team reads them in its prompt; the Manager alone
/// writes them, for its own team only, with team_retros_write. A write that would replace a text the run has not read
/// (the person edited it in Settings meanwhile) is refused, so the person's edit is never lost.
/// </summary>
public sealed partial class BusEngine
{
    /// <summary>The team's lessons for a run's prompt (null: none), recording the version the run saw.</summary>
    internal string? LessonsFor(RunContext run)
    {
        if (_options.Skills is not { } catalog) return null;
        var now = catalog.TeamRetrosNow(run.Member.TeamId);
        run.RetrosSeenVersion = now.Version;
        return now.Body;
    }

    /// <summary>skills_get for a run: loading team_retros counts as reading it (the version a write starts from).</summary>
    internal Skill SkillForRun(RunContext run, string name)
    {
        var skill = SkillFor(run.Member, name);
        if (skill.Name == TeamRetros.Name && skill.TeamId == run.Member.TeamId && _options.Skills is { } catalog)
            run.RetrosSeenVersion = catalog.TeamRetrosNow(run.Member.TeamId).Version;
        else if (TeamLessonTopics.IsTopic(skill.Name) && skill.TeamId == run.Member.TeamId && _options.Skills is { } topics)
            run.LessonTopicsSeen[skill.Name] = topics.LessonTopicVersion(run.Member.TeamId, skill.Name);
        return skill;
    }

    internal async Task<string> TeamRetrosWriteAsync(RunContext run, string text, CancellationToken ct)
    {
        if (run.Member.Role != MemberRole.Manager) throw new BusRefusal("not_allowed", "only the Manager writes team_retros");
        if (_options.Skills is not { } catalog) throw new BusRefusal("unavailable", "skills are not available in this core");
        // In a retro run the version names the completed deliverable the retro looks back on, not the retro item's own.
        var deliverable = run.Items.Select(BusStore.RetroOf).FirstOrDefault(r => r is not null) ?? run.Deliverable;
        SkillVersion v;
        try
        {
            v = catalog.WriteTeamRetros(run.Member.TeamId, text, run.Member.Name, deliverable, run.RetrosSeenVersion);
        }
        catch (TeamRetrosRefusal refusal)
        {
            throw new BusRefusal(refusal.Code, refusal.Message);
        }
        run.RetrosSeenVersion = v.Version;
        Log($"team {run.Member.Team}: team_retros version {v.Version} written by {run.Member.Name} in deliverable {Shown(run.Member.TeamId, Teams.IdentKind.Deliverable, run.Deliverable)}{(deliverable != run.Deliverable ? $" (retro of deliverable {Shown(run.Member.TeamId, Teams.IdentKind.Deliverable, deliverable)})" : "")}");
        await QueueLessonsReviewAsync(run.Member, ct);
        return $"ok: team_retros version {v.Version} saved ({v.Body.Length} of {TeamRetros.MaxChars} characters, {TeamRetros.CountLessons(v.Body)} lessons). " +
               $"Every later run of team {run.Member.Team} gets it in its prompt; the person can read, edit and restore it in Settings > Skills.";
    }

    internal async Task<string> TeamLessonsTopicWriteAsync(RunContext run, string topic, string? about, string text, CancellationToken ct)
    {
        if (run.Member.Role != MemberRole.Manager) throw new BusRefusal("not_allowed", "only the Manager writes the team's lesson topics");
        if (_options.Skills is not { } catalog) throw new BusRefusal("unavailable", "skills are not available in this core");
        var deliverable = run.Items.Select(BusStore.RetroOf).FirstOrDefault(r => r is not null) ?? run.Deliverable;
        string name;
        SkillVersion? v;
        try
        {
            name = TeamLessonTopics.NameOf(topic);
            v = catalog.WriteLessonTopic(run.Member.TeamId, topic, about, text, run.Member.Name, deliverable,
                run.LessonTopicsSeen.TryGetValue(name, out var seen) ? seen : null);
        }
        catch (TeamRetrosRefusal refusal)
        {
            throw new BusRefusal(refusal.Code, refusal.Message);
        }
        if (v is null)
        {
            run.LessonTopicsSeen.Remove(name);
            Log($"team {run.Member.Team}: lesson topic {name} removed by {run.Member.Name} in deliverable {Shown(run.Member.TeamId, Teams.IdentKind.Deliverable, run.Deliverable)}");
            return $"ok: lesson topic {name} removed (its versions stay: the person can restore it in Settings > Skills).";
        }
        run.LessonTopicsSeen[name] = v.Version;
        Log($"team {run.Member.Team}: lesson topic {name} version {v.Version} written by {run.Member.Name} in deliverable {Shown(run.Member.TeamId, Teams.IdentKind.Deliverable, run.Deliverable)}");
        await QueueLessonsReviewAsync(run.Member, ct);
        var count = catalog.LessonTopics(run.Member.TeamId).Count;
        return $"ok: {name} version {v.Version} saved ({v.Body.Length} of {TeamLessonTopics.MaxChars} characters, {TeamRetros.CountLessons(v.Body)} lessons; " +
               $"{count} of {TeamLessonTopics.MaxTopics} topics). It is not in the prompt: every run of team {run.Member.Team} sees it in its list of skills and loads it with skills_get {name}.";
    }
}
