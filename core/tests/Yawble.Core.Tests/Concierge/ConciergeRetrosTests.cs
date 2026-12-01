using Yawble.Core.Skills;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// The Concierge's lessons as stored: the global skill concierge_retros, written whole, every write a version, a
/// person's edit never overwritten unread, restored like a team's team_retros. A database only: no agent, no program.
/// </summary>
public class ConciergeRetrosTests
{
    [Fact]
    public void EveryWriteIsAVersion_AndThePersonsEditIsNeverOverwrittenUnread()
    {
        using var db = new TempDb();
        var skills = new SkillCatalog(db.ConnectionString);
        Assert.Equal(new TeamRetrosState(null, 0), skills.ConciergeRetrosNow());

        var first = skills.WriteConciergeRetros("## Deploys\n- Check file modes before a deploy from Windows. (2026-11-29, alpha)", seenVersion: 0);

        Assert.Equal((1, ConciergeRetros.Writer, (long?)null), (first.Version, first.Writer, first.TeamId));
        var skill = skills.ConciergeRetrosSkill()!;
        Assert.Equal([SkillCatalog.ConciergeRole], skill.Roles);
        Assert.Contains(skills.OfferedToConcierge(), s => s.Name == ConciergeRetros.Name);
        Assert.Equal(1, skills.ConciergeLessons().Count);

        // The person edits it in Settings > Skills: a version of theirs, which a write that has not seen it is refused over.
        skills.Save(ConciergeRetros.Name, skill.Description, skill.Roles, skill.Body + "\n- Ask before merging on a Friday.", null);
        Assert.Equal((2, TeamRetros.PersonWriter), (skills.Versions(null, ConciergeRetros.Name)[0].Version, skills.Versions(null, ConciergeRetros.Name)[0].Writer));
        var refused = Assert.Throws<TeamRetrosRefusal>(() => skills.WriteConciergeRetros("- only mine", seenVersion: 1));
        Assert.Equal("changed", refused.Code);
        Assert.Contains("the person (in Settings > Skills)", refused.Message);
        Assert.Contains("Ask before merging on a Friday", skills.ConciergeRetrosNow().Body);

        var merged = skills.WriteConciergeRetros(skills.ConciergeRetrosNow().Body + "\n- A third.", seenVersion: 2);
        Assert.Equal(3, merged.Version);
        Assert.Equal(3, skills.ConciergeLessons().Count);

        // Restore brings a version's text back as the person's new version.
        var restored = skills.Restore(first.Id);
        Assert.Equal(first.Body, restored.Body);
        Assert.Equal((4, TeamRetros.PersonWriter, (long?)1), (skills.Versions(null, ConciergeRetros.Name)[0].Version, skills.Versions(null, ConciergeRetros.Name)[0].Writer, skills.Versions(null, ConciergeRetros.Name)[0].RestoredFrom));
    }

    [Fact]
    public void AWriteIsRefusedWhenEmptyOrOverTheCap()
    {
        using var db = new TempDb();
        var skills = new SkillCatalog(db.ConnectionString);

        Assert.Equal("empty", Assert.Throws<TeamRetrosRefusal>(() => skills.WriteConciergeRetros("  ", 0)).Code);
        Assert.Equal("too_long", Assert.Throws<TeamRetrosRefusal>(() => skills.WriteConciergeRetros("- " + new string('x', ConciergeRetros.DefaultMaxChars), 0)).Code);
        Assert.Null(skills.ConciergeRetrosSkill());
        Assert.Empty(skills.Versions(null, ConciergeRetros.Name));
    }

    [Fact]
    public void TheHowToIsABuiltInSkillOfferedToTheConciergeOnly()
    {
        var howTo = Assert.Single(SkillCatalog.BuiltInsForConcierge(), s => s.Name == ConciergeRetros.HowTo);
        Assert.Equal([SkillCatalog.ConciergeRole], howTo.Roles);
        Assert.Contains("concierge_retros_write", howTo.Body);
        Assert.Contains("at most 3 lessons", howTo.Body);
    }
}
