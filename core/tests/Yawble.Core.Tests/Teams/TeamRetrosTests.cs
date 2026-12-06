using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Link;
using Yawble.Core.Provenance;
using Yawble.Core.Skills;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The team's lessons. The Manager alone writes its own team's team_retros with
/// team_retros_write (size cap, every write a version, a person's edit never overwritten unread); every run of that team,
/// and no other, gets the lessons in its prompt. Fakes only: scripted runs, no agent CLI.
/// </summary>
public class TeamRetrosTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(string Text, bool Error)> Call(RunContext run, string tool, object args)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = System.Text.Json.JsonSerializer.SerializeToNode(args) },
        };
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body.ToJsonString()), Ct);
        var result = JsonNode.Parse(reply.Json!)!["result"]!;
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    /// <summary>
    /// Teams Alpha (Manager, Ada) and Beta (Manager). Each run's script gets its context; the person's tells start them.
    /// Waits until every script given has run once.
    /// </summary>
    private sealed class Kit : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public readonly SkillCatalog Skills;
        public readonly ScriptedRunner Runner = new();
        public BusEngine Engine = null!;
        public readonly ConcurrentDictionary<string, string> Prompts = new(StringComparer.OrdinalIgnoreCase);

        public Kit() => Skills = new SkillCatalog(Db.ConnectionString);

        public long Team(string name)
        {
            using var store = Db.OpenStore();
            return store.Teams().Single(t => t.Name == name).Id;
        }

        public async Task StartAsync()
        {
            Engine = new BusEngine(Db.OpenStore(), Runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), Skills = Skills, IdleOffer = false });
            await Engine.CreateTeamAsync("Alpha", ct: Ct);
            await Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await Engine.CreateTeamAsync("Beta", ct: Ct);
            await Engine.StartAsync(Ct);
        }

        /// <summary>One run of <paramref name="member"/> (team/name) doing <paramref name="script"/>; returns when it ran.</summary>
        public async Task RunAsync(string team, string member, Func<RunContext, Task> script)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Runner.On($"{team}/{member}", async (run, _) =>
            {
                try
                {
                    Prompts[$"{team}/{member}"] = TeamPrompt.For(run);
                    await script(run);
                    done.TrySetResult();
                }
                catch (Exception e) { done.TrySetException(e); }
                return RunResult.Ok;
            });
            await Engine.PersonTellAsync(team, member, "work", ct: Ct);
            await done.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            // The script ran once; any later run (a member's ending notice waking the Manager) does nothing.
            Runner.On($"{team}/{member}", (_, _) => Task.FromResult(RunResult.Ok));
            await Wait.UntilAsync(() => Engine.IsQuiescentAsync(Ct), "quiescent", TimeSpan.FromSeconds(30));
        }

        public async ValueTask DisposeAsync()
        {
            if (Engine is not null) await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private const string Lessons = "## Building and testing\n- Run `npm run build` in shell before any e2e spec: specs load shell/out (2026-11-18, deliverable 12)";

    [Fact]
    public async Task OnlyTheManagerWrites_AndOnlyItsOwnTeamsTeamRetros()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        var alpha = kit.Team("Alpha");
        var beta = kit.Team("Beta");
        kit.Skills.Save(TeamRetros.Name, "Beta's lessons.", ["any"], "- Beta's own lesson", beta);
        kit.Skills.Save("release-notes", "How to write release notes.", ["any"], "Write them short.", alpha);

        (string Text, bool Error) member = default;
        await kit.RunAsync("Alpha", "Ada", async run => member = await Call(run, "team_retros_write", new { text = "- a member's lesson" }));
        Assert.True(member.Error);
        Assert.Contains("only the Manager", member.Text);
        Assert.Null(kit.Skills.TeamRetrosSkill(alpha));

        (string Text, bool Error) manager = default;
        long deliverable = 0;
        await kit.RunAsync("Alpha", "Manager", async run => { deliverable = run.Deliverable; manager = await Call(run, "team_retros_write", new { text = Lessons }); });
        Assert.False(manager.Error, manager.Text);
        Assert.Contains("team_retros version 1 saved", manager.Text);

        var written = kit.Skills.TeamRetrosSkill(alpha)!;
        Assert.Equal(Lessons, written.Body);
        Assert.Equal(["any"], written.Roles); // created on the first write, for every role
        Assert.Equal("- Beta's own lesson", kit.Skills.TeamRetrosSkill(beta)!.Body); // the other team's is untouched
        Assert.Equal("Write them short.", kit.Skills.All().Single(s => s.Name == "release-notes").Body); // nothing else in the skills table
        Assert.DoesNotContain(kit.Skills.All(), s => s.Name == TeamRetros.Name && s.TeamId is null);
        var v = Assert.Single(kit.Skills.Versions(alpha, TeamRetros.Name));
        Assert.Equal(("Manager", (long?)deliverable), (v.Writer, v.Deliverable));
        Assert.Single(kit.Skills.Versions(beta, TeamRetros.Name)); // Beta's: only the person's save
    }

    [Fact]
    public async Task AWriteAboveTheCapIsRefusedWithItsSize()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        var tooLong = "- " + new string('x', TeamRetros.MaxChars - 1); // 4001 characters
        var justFits = "- " + new string('y', TeamRetros.MaxChars - 2);
        (string Text, bool Error) refused = default, fits = default;
        await kit.RunAsync("Alpha", "Manager", async run =>
        {
            refused = await Call(run, "team_retros_write", new { text = tooLong });
            fits = await Call(run, "team_retros_write", new { text = justFits });
        });
        Assert.True(refused.Error);
        Assert.Contains("too_long", refused.Text);
        Assert.Contains($"at most {TeamRetros.MaxChars} characters; this text is {TeamRetros.MaxChars + 1}", refused.Text);
        Assert.False(fits.Error, fits.Text);
        Assert.Equal(justFits, kit.Skills.TeamRetrosSkill(kit.Team("Alpha"))!.Body);
        Assert.Single(kit.Skills.Versions(kit.Team("Alpha"), TeamRetros.Name)); // the refused write left no version
    }

    [Fact]
    public async Task EveryWriteIsKeptAsAVersion_AndThePersonRestoresOne()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        var alpha = kit.Team("Alpha");
        await kit.RunAsync("Alpha", "Manager", async run =>
        {
            Assert.False((await Call(run, "team_retros_write", new { text = "- first lesson" })).Error);
            var second = await Call(run, "team_retros_write", new { text = "- first lesson\n- second lesson" }); // its own write counts as read
            Assert.False(second.Error, second.Text);
        });
        var versions = kit.Skills.Versions(alpha, TeamRetros.Name);
        Assert.Equal([2, 1], versions.Select(v => v.Version));
        Assert.All(versions, v => Assert.Equal("Manager", v.Writer));
        Assert.Equal("- first lesson", versions[1].Body);

        var restored = kit.Skills.Restore(versions[1].Id);
        Assert.Equal("- first lesson", restored.Body);
        var now = kit.Skills.Versions(alpha, TeamRetros.Name)[0];
        Assert.Equal((3, TeamRetros.PersonWriter, (long?)1, (long?)null), (now.Version, now.Writer, now.RestoredFrom, now.Deliverable));

        var lessons = kit.Skills.Lessons(alpha);
        Assert.Equal((1, 3, TeamRetros.PersonWriter), (lessons.Count, lessons.Version, lessons.Writer));
        Assert.Equal(restored.Id, lessons.SkillId);
    }

    [Fact]
    public async Task APersonsEditIsNeverOverwrittenUnread_TheNextWriteStartsFromIt()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        var alpha = kit.Team("Alpha");
        await kit.RunAsync("Alpha", "Manager", async run => Assert.False((await Call(run, "team_retros_write", new { text = "- the Manager's lesson" })).Error));

        (string Text, bool Error) stale = default, again = default, merged = default;
        string? loaded = null;
        await kit.RunAsync("Alpha", "Manager", async run =>
        {
            // The run's prompt carried version 1; the person edits it in Settings > Skills meanwhile.
            var current = kit.Skills.TeamRetrosSkill(alpha)!;
            kit.Skills.Save(TeamRetros.Name, current.Description, current.Roles, "- the Manager's lesson\n- the person's own lesson", alpha);
            stale = await Call(run, "team_retros_write", new { text = "- the Manager's lesson\n- a new lesson" });
            again = await Call(run, "team_retros_write", new { text = "- the Manager's lesson\n- a new lesson" }); // still unread
            loaded = (await Call(run, "skills_get", new { name = TeamRetros.Name })).Text;
            merged = await Call(run, "team_retros_write", new { text = loaded + "\n- a new lesson" });
        });
        Assert.True(stale.Error);
        Assert.Contains("changed", stale.Text);
        Assert.Contains("the person (in Settings > Skills)", stale.Text);
        Assert.True(again.Error);
        Assert.Contains("the person's own lesson", loaded);
        Assert.False(merged.Error, merged.Text);

        Assert.Equal("- the Manager's lesson\n- the person's own lesson\n- a new lesson", kit.Skills.TeamRetrosSkill(alpha)!.Body);
        Assert.Equal(["Manager", TeamRetros.PersonWriter, "Manager"], kit.Skills.Versions(alpha, TeamRetros.Name).Select(v => v.Writer));
    }

    [Fact]
    public async Task ARunThatNeverReadTheLessonsCannotReplaceThem()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        var alpha = kit.Team("Alpha");
        kit.Skills.Save(TeamRetros.Name, "Our lessons.", ["member"], "- the person's lesson", alpha);
        (string Text, bool Error) unread = default;
        await kit.RunAsync("Alpha", "Manager", async run =>
        {
            run.RetrosSeenVersion = null; // as if no prompt had been rendered
            unread = await Call(run, "team_retros_write", new { text = "- something else" });
        });
        Assert.True(unread.Error);
        Assert.Contains("have not read it", unread.Text);
        var skill = kit.Skills.TeamRetrosSkill(alpha)!;
        Assert.Equal("- the person's lesson", skill.Body);
        Assert.Equal("Our lessons.", skill.Description);
        Assert.Equal(["member"], skill.Roles);
    }

    [Fact]
    public async Task TheLessonsAreInEveryRunPromptOfThatTeam_AndNoOther_AndAbsentWhenNone()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        var alpha = kit.Team("Alpha");

        await kit.RunAsync("Alpha", "Manager", _ => Task.CompletedTask);
        Assert.DoesNotContain(TeamRetros.PromptHeading, kit.Prompts["Alpha/Manager"]); // none yet

        kit.Skills.Save(TeamRetros.Name, TeamRetros.Description, ["any"], Lessons, alpha);
        await kit.RunAsync("Alpha", "Manager", _ => Task.CompletedTask);
        await kit.RunAsync("Alpha", "Ada", _ => Task.CompletedTask);
        await kit.RunAsync("Beta", "Manager", _ => Task.CompletedTask);

        foreach (var who in new[] { "Alpha/Manager", "Alpha/Ada" })
        {
            var prompt = kit.Prompts[who];
            Assert.Contains(TeamRetros.PromptHeading, prompt);
            Assert.Contains(Lessons, prompt);
            Assert.DoesNotContain($"{TeamRetros.Name} (", prompt); // in full, not offered by name
            Assert.True(prompt.IndexOf(Lessons, StringComparison.Ordinal) < prompt.IndexOf("Your instruction:", StringComparison.Ordinal));
        }
        Assert.DoesNotContain(TeamRetros.PromptHeading, kit.Prompts["Beta/Manager"]);
        Assert.DoesNotContain("npm run build", kit.Prompts["Beta/Manager"]);

        // An emptied text (the person cleared it) is no lessons.
        Assert.Empty(TeamPrompt.LessonLines("  \n "));
    }

    [Fact]
    public void TheToolIsListedForTheManager_AndTheNewCallsAreClassified()
    {
        Assert.Contains("team_retros_write", McpBusServer.ToolNames);
        var tool = McpBusServer.ToolList().Select(n => n!.AsObject()).Single(o => o["name"]!.GetValue<string>() == "team_retros_write");
        var description = tool["description"]!.GetValue<string>();
        Assert.StartsWith("The Manager:", description);
        Assert.Contains("- <lesson> (<date>, deliverable <id>)", description);
        Assert.Contains($"{TeamRetros.MaxChars} characters", description);
        Assert.Equal(["text"], tool["inputSchema"]!["required"]!.AsArray().Select(n => n!.GetValue<string>()));

        Assert.True(AuditLog.IsReadOnly("skills.versions"));
        Assert.True(AuditLog.IsReadOnly("teams.lessons"));
        Assert.False(AuditLog.IsReadOnly("skills.restore"));
        Assert.Equal(RemoteAccess.Kind.Reads, RemoteAccess.Kinds["skills.versions"]);
        Assert.Equal(RemoteAccess.Kind.Reads, RemoteAccess.Kinds["teams.lessons"]);
        Assert.Equal(RemoteAccess.Kind.Changes, RemoteAccess.Kinds["skills.restore"]);
    }

    [Fact]
    public void TheLessonsNameIsAcceptedAndLessonsAreListLines()
    {
        Assert.Equal(TeamRetros.Name, SkillCatalog.CheckName(" team_retros "));
        Assert.Throws<ArgumentException>(() => SkillCatalog.CheckName("other_name"));
        Assert.Equal(3, TeamRetros.CountLessons("## Git\n- one\n- two\n\n## Build\n* three\nnot a lesson"));
        Assert.Equal(0, TeamRetros.CountLessons(null));
    }

    // ------------------------------------------------------------------ lesson topics and the weekly review

    private int ReviewItems(Kit kit, long team)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection(kit.Db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM messages WHERE json_valid(payload) AND json_extract(payload, '$.lessonsReview') = $t;";
        cmd.Parameters.AddWithValue("$t", team);
        return (int)(long)cmd.ExecuteScalar()!;
    }

    private static void Backdate(Kit kit, long team, TimeSpan by)
    {
        using var c = new Microsoft.Data.Sqlite.SqliteConnection(kit.Db.ConnectionString);
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE skill_versions SET written_at = $at WHERE team_id = $t;";
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.Subtract(by).ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        cmd.Parameters.AddWithValue("$t", team);
        cmd.ExecuteNonQuery();
    }

    [Fact]
    public async Task TheManagerKeepsLessonTopics_OfferedToEveryRunByTheirAboutLine_NotInThePrompt()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        var alpha = kit.Team("Alpha");
        (string Text, bool Error) noAbout = default, made = default, member = default, unread = default, read = default, removed = default;
        await kit.RunAsync("Alpha", "Manager", async run =>
        {
            noAbout = await Call(run, "team_lessons_topic_write", new { topic = "git", text = "- Fetch the bundle before merging (2026-12-01, deliverable 9)" });
            made = await Call(run, "team_lessons_topic_write", new { topic = "Git", about = "git, branches and merging", text = "- Fetch the bundle before merging (2026-12-01, deliverable 9)" });
        });
        Assert.True(noAbout.Error);
        Assert.Contains("about", noAbout.Text);
        Assert.False(made.Error, made.Text);
        Assert.Contains("lessons-git version 1 saved", made.Text);
        var topic = Assert.Single(kit.Skills.LessonTopics(alpha));
        Assert.Equal(("lessons-git", "Team lessons: git, branches and merging. Load it when your work touches this."), (topic.Name, topic.Description));
        Assert.Equal(["any"], topic.Roles);
        Assert.Single(kit.Skills.Versions(alpha, "lessons-git"));

        await kit.RunAsync("Alpha", "Ada", async run =>
        {
            member = await Call(run, "team_lessons_topic_write", new { topic = "git", text = "- a member's lesson" });
            Assert.Contains("Fetch the bundle", run.Skill("lessons-git").Body);
        });
        Assert.True(member.Error);
        Assert.Contains("only the Manager", member.Text);
        var prompt = kit.Prompts["Alpha/Ada"];
        Assert.Contains("lessons-git (Team lessons: git, branches and merging.", prompt); // listed with the other skills
        Assert.DoesNotContain("Fetch the bundle", prompt); // its text is not in the prompt

        // A later run writes only after reading it (the person may have edited it); an empty text removes it.
        await kit.RunAsync("Alpha", "Manager", async run =>
        {
            unread = await Call(run, "team_lessons_topic_write", new { topic = "git", text = "- replaced unread" });
            _ = run.Skill("lessons-git");
            read = await Call(run, "team_lessons_topic_write", new { topic = "git", text = "- Fetch the bundle before merging (2026-12-01, deliverable 9)\n- Merge the team branch first (2026-12-02, deliverable 11)" });
            removed = await Call(run, "team_lessons_topic_write", new { topic = "git", text = "" });
        });
        Assert.True(unread.Error);
        Assert.Contains("not read it in this run", unread.Text);
        Assert.False(read.Error, read.Text);
        Assert.False(removed.Error, removed.Text);
        Assert.Empty(kit.Skills.LessonTopics(alpha));
        Assert.Equal(2, kit.Skills.Versions(alpha, "lessons-git").Count); // its versions stay, for a restore
        Assert.Equal("lessons-git", kit.Skills.Restore(kit.Skills.Versions(alpha, "lessons-git")[0].Id).Name);
        Assert.StartsWith("Team lessons: git.", Assert.Single(kit.Skills.LessonTopics(alpha)).Description);
    }

    [Fact]
    public void ALessonTopic_IsRefusedPastItsSize_PastEightTopics_AndWithABadName()
    {
        using var db = new TempDb();
        using (var store = db.OpenStore()) store.CreateTeam("Alpha");
        long alpha;
        using (var store = db.OpenStore()) alpha = store.Teams().Single().Id;
        var skills = new SkillCatalog(db.ConnectionString);
        var tooLong = Assert.Throws<TeamRetrosRefusal>(() => skills.WriteLessonTopic(alpha, "big", "big", "- " + new string('x', TeamLessonTopics.MaxChars - 1), "Manager", null, null));
        Assert.Equal("too_long", tooLong.Code);
        Assert.Equal("bad_topic", Assert.Throws<TeamRetrosRefusal>(() => skills.WriteLessonTopic(alpha, "Not ok!", "x", "- x", "Manager", null, null)).Code);
        for (var i = 1; i <= TeamLessonTopics.MaxTopics; i++) skills.WriteLessonTopic(alpha, $"t{i}", $"topic {i}", "- x", "Manager", null, null);
        Assert.Equal("too_many_topics", Assert.Throws<TeamRetrosRefusal>(() => skills.WriteLessonTopic(alpha, "one-more", "x", "- x", "Manager", null, null)).Code);
        Assert.Equal("lessons-t1", TeamLessonTopics.NameOf("lessons-t1"));
    }

    [Fact]
    public async Task ALessonsReview_IsQueuedAfterAWrite_WhenTheLessonsAreAWeekOld_AndNotAgainWithinTheWeek()
    {
        await using var kit = new Kit();
        await kit.StartAsync();
        var alpha = kit.Team("Alpha");
        kit.Skills.Save(TeamRetros.Name, TeamRetros.Description, ["any"], Lessons, alpha);

        // Lessons a day old: no review.
        Backdate(kit, alpha, TimeSpan.FromDays(1));
        await kit.RunAsync("Alpha", "Manager", async run => { _ = run.Skill(TeamRetros.Name); Assert.False((await Call(run, "team_retros_write", new { text = Lessons + "\n- one more" })).Error); });
        Assert.Equal(0, ReviewItems(kit, alpha));

        // The first lessons eight days old: a review, once.
        Backdate(kit, alpha, TimeSpan.FromDays(8));
        await kit.RunAsync("Alpha", "Manager", async run => { _ = run.Skill(TeamRetros.Name); Assert.False((await Call(run, "team_retros_write", new { text = Lessons + "\n- two more" })).Error); });
        Assert.Equal(1, ReviewItems(kit, alpha));
        await kit.RunAsync("Alpha", "Manager", async run => { _ = run.Skill(TeamRetros.Name); Assert.False((await Call(run, "team_retros_write", new { text = Lessons + "\n- three more" })).Error); });
        Assert.Equal(1, ReviewItems(kit, alpha));
        Assert.Equal(0, ReviewItems(kit, kit.Team("Beta")));
    }

    [Fact]
    public void AReviewItem_IsKnownByItsMarker()
    {
        var payload = BatchText.InstructionPayload(BusEngine.LessonsReviewText, new JsonObject { [BusEngine.LessonsReviewMarker] = 7 });
        Assert.Equal(7, BusStore.LessonsReviewOf(MessageTypes.InstructionPrefix + "alpha.manager", payload));
        Assert.Null(BusStore.LessonsReviewOf(MessageTypes.Progress, payload));
        Assert.Null(BusStore.RetroOf(MessageTypes.InstructionPrefix + "alpha.manager", payload));
    }
}