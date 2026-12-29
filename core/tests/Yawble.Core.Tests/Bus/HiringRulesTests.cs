using System.Text.Json;
using Xunit;
using Yawble.Core.Bus;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The saved defaults and the rules of a hire over a bus store alone: no engine, no gate, no run. Fakes only: a temp
/// SQLite file, an agent check that accepts two names, and a seeded random.
/// </summary>
public sealed class HiringRulesTests : IDisposable
{
    private readonly TempDb _db = new();
    private readonly BusStore _store;
    private readonly HiringRules _rules;
    private readonly long _team;

    public HiringRulesTests()
    {
        _store = _db.OpenStore();
        _rules = new HiringRules(_store,
            cli => cli is "claude" or "codex" ? cli : throw new BusRefusal("bad_cli", $"'{cli}' is not an agent"),
            () => new Random(7));
        _team = _store.CreateTeam("Alpha");
        _store.AddMember(_team, "Manager", MemberRole.Manager);
        foreach (var role in _store.Roles()) _store.DeleteRole(role.Name);
        _store.SaveRole(new RoleRow("Developer", "Writes the code.", "claude", null), null);
        _store.SaveRole(new RoleRow("Tester", "Tests the work.", "codex", "fast"), null);
    }

    public void Dispose()
    {
        _store.Dispose();
        _db.Dispose();
    }

    private void Save<T>(string key, T value) => _store.SetAppDefault(key, JsonSerializer.Serialize(value, HiringRules.DefaultsJson));

    [Fact]
    public void With_nothing_saved_a_new_team_starts_with_a_Manager_on_claude_and_no_members()
    {
        var defaults = _rules.ReadTeamDefaults();

        Assert.Equal(new ManagerDefault("Manager", "claude"), defaults.Manager);
        Assert.Empty(defaults.Members);
        Assert.Empty(defaults.MemberNames);
        Assert.Empty(defaults.HireList);
        Assert.Equal(0, defaults.UsedCount);
    }

    [Fact]
    public void The_saved_defaults_are_read_back_and_a_malformed_value_reads_as_none()
    {
        Save(BusEngine.ManagerKey, new ManagerDefault("Lead", "codex"));
        Save(BusEngine.MembersKey, new[] { new MemberDefault("Developer", "claude", true), new MemberDefault("", "claude", true) });
        Save(BusEngine.MemberNamesKey, new[] { "Ada", "Grace" });
        _store.SetAppDefault(BusEngine.HireListKey, "{not json");
        _store.AddMember(_team, "DeveloperAda", MemberRole.Member, "claude", "Ada");

        var defaults = _rules.ReadTeamDefaults();

        Assert.Equal(new ManagerDefault("Lead", "codex"), defaults.Manager);
        Assert.Equal([new MemberDefault("Developer", "claude", true)], defaults.Members);
        Assert.Equal(["Ada", "Grace"], defaults.MemberNames);
        Assert.Equal(1, defaults.UsedCount);
        Assert.Empty(defaults.HireList);
        Assert.Equal("Lead", _rules.Read<ManagerDefault>(BusEngine.ManagerKey)!.Name);
        Assert.Null(_rules.Read<string>(BusEngine.DefaultAgentKey));
    }

    [Fact]
    public void A_picked_first_name_is_one_no_member_uses_and_none_is_picked_when_all_are_taken()
    {
        Save(BusEngine.MemberNamesKey, new[] { "Ada", "Grace" });
        _store.AddMember(_team, "DeveloperAda", MemberRole.Member, "claude", "Ada");

        Assert.Equal("Grace", _rules.PickGivenName());
        Assert.Null(_rules.PickGivenName(["grace"]));
    }

    [Fact]
    public void A_hire_named_for_the_job_alone_gets_a_free_first_name_and_a_used_first_name_is_refused()
    {
        Save(BusEngine.MemberNamesKey, new[] { "Ada", "Grace" });
        _store.AddMember(_team, "DeveloperAda", MemberRole.Member, "claude", "Ada");

        Assert.Equal(("Developer Grace", "Grace"), _rules.HireName("  Developer "));
        Assert.Equal(("Tester Linus", "Linus"), _rules.HireName("Tester Linus"));
        Assert.Equal("exists", Assert.Throws<BusRefusal>(() => _rules.HireName("Tester Ada")).Code);
    }

    [Fact]
    public void A_hire_list_is_saved_in_the_catalogs_spelling_once_per_role_with_agents_that_are_agents()
    {
        var saved = _rules.CheckHireList([new HireListRow(" developer ", "claude", " "), new HireListRow("Tester", "codex", " fast ")]);

        Assert.Equal([new HireListRow("Developer", "claude", null), new HireListRow("Tester", "codex", "fast")], saved);
        Assert.Equal("no_such_role", Assert.Throws<BusRefusal>(() => _rules.CheckHireList([new HireListRow("Painter", "claude", null)])).Code);
        Assert.Equal("exists", Assert.Throws<BusRefusal>(() => _rules.CheckHireList([new HireListRow("Tester", "codex", null), new HireListRow("tester", "codex", null)])).Code);
        Assert.Equal("bad_cli", Assert.Throws<BusRefusal>(() => _rules.CheckHireList([new HireListRow("Tester", "nobody", null)])).Code);
    }

    [Fact]
    public void Without_a_hire_list_a_hire_is_as_asked_and_a_role_gives_its_job()
    {
        Assert.Equal(("Helper Bo", "codex", "Help out.", "", (string?)null), _rules.HireTerms(_team, "Helper  Bo", "codex", "Help out.", null));
        Assert.Equal(("Tester", null, "Tests the work.", "", "Tester"), _rules.HireTerms(_team, null, null, null, "tester"));
        Assert.Equal("no_such_role", Assert.Throws<BusRefusal>(() => _rules.HireTerms(_team, "X", null, null, "Painter")).Code);
        Assert.Throws<ArgumentException>(() => _rules.HireTerms(_team, " ", null, null, null));
    }

    [Fact]
    public void With_a_hire_list_the_role_is_required_and_gives_the_agent_the_model_and_the_job()
    {
        _store.SetHireList(_team, [new HireListRow("Tester", "codex", "fast")]);

        Assert.Equal(("Tester Kim", "codex", "Tests the work.", "fast", "Tester"), _rules.HireTerms(_team, "tester Kim", null, null, "Tester"));
        Assert.Equal("role_required", Assert.Throws<BusRefusal>(() => _rules.HireTerms(_team, "Tester", null, null, null)).Code);
        Assert.Equal("not_on_list", Assert.Throws<BusRefusal>(() => _rules.HireTerms(_team, null, null, null, "Developer")).Code);
        Assert.Equal("bad_cli", Assert.Throws<BusRefusal>(() => _rules.HireTerms(_team, null, "claude", null, "Tester")).Code);
        Assert.Equal("bad_job", Assert.Throws<BusRefusal>(() => _rules.HireTerms(_team, null, null, "Paint.", "Tester")).Code);
        Assert.Equal("bad_name", Assert.Throws<BusRefusal>(() => _rules.HireTerms(_team, "Checker Kim", null, null, "Tester")).Code);
    }

    [Fact]
    public void A_row_whose_role_is_not_in_the_catalog_takes_the_job_given_and_is_refused_without_one()
    {
        _store.SetHireList(_team, [new HireListRow("Painter", "codex", "fast")]);

        Assert.Equal(("Painter Kim", "codex", "Paint.", "fast", "Painter"), _rules.HireTerms(_team, "painter Kim", null, " Paint. ", "painter"));
        foreach (var job in new[] { null, "", "  " })
        {
            var refused = Assert.Throws<BusRefusal>(() => _rules.HireTerms(_team, null, null, job, "Painter"));
            Assert.Equal(("role_missing", HiringRules.RoleMissingText("Painter")), (refused.Code, refused.Message));
        }
        Assert.Equal("bad_cli", Assert.Throws<BusRefusal>(() => _rules.HireTerms(_team, null, "claude", "Paint.", "Painter")).Code);

        // once the person has added the role, the row is as any other
        _store.SaveRole(new RoleRow("painter", "Paints.", "claude", null), null);
        Assert.Equal(("Painter", "codex", "Paints.", "fast", "Painter"), _rules.HireTerms(_team, null, null, null, "Painter"));
        Assert.Equal("bad_job", Assert.Throws<BusRefusal>(() => _rules.HireTerms(_team, null, null, "Paint.", "Painter")).Code);
    }

    [Fact]
    public void A_renamed_role_is_renamed_in_the_default_hire_list()
    {
        Save(BusEngine.HireListKey, new[] { new HireListRow("Developer", "claude", null), new HireListRow("Tester", "codex", "fast") });

        _rules.RenameInDefaultHireList("tester", "Checker");
        _rules.RenameInDefaultHireList("Painter", "Artist");
        _rules.RenameInDefaultHireList(null, "Anything");

        Assert.Equal([new HireListRow("Developer", "claude", null), new HireListRow("Checker", "codex", "fast")], _rules.DefaultHireList());
    }

    [Fact]
    public void The_static_checks_refuse_names_that_cannot_be_a_role_or_a_default_member()
    {
        Assert.Equal("Reviewer", HiringRules.CheckRoleName(" Reviewer "));
        Assert.Equal("bad_name", Assert.Throws<BusRefusal>(() => HiringRules.CheckRoleName("Code Reviewer")).Code);
        Assert.Equal("bad_name", Assert.Throws<BusRefusal>(() => HiringRules.CheckRoleName("9lives")).Code);
        Assert.Equal("Developer Ada", HiringRules.CheckDefaultName("  Developer   Ada ", "a member"));
        Assert.StartsWith("a member: ", Assert.Throws<BusRefusal>(() => HiringRules.CheckDefaultName("  ", "a member")).Message);
    }
}
