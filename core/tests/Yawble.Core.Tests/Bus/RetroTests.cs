using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Skills;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The retro item a completed deliverable queues for its Manager, deliverable_digest as the bus serves it, and the whole
/// loop: a retro run reads the digest and writes team_retros, and a later run reads the lesson in its prompt. Fakes
/// only: a scripted runner calls the tools as an agent would; a manual clock where time matters.
/// </summary>
public class RetroTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(TempDb Db, BusEngine Engine)> Team(ScriptedRunner runner)
    {
        var db = new TempDb();
        var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200) });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Bo", ct: Ct);
        return (db, engine);
    }

    private static Message[] Retros(BusStore store) =>
        [.. store.AllMessages().Where(m => BusStore.RetroOf(m) is not null)];

    /// <summary>The Manager splits the work in two (an eventful deliverable), declares it when both handed back, and declares its retro.</summary>
    private static ScriptedRunner TwoPieces(Func<RunContext, Task>? onRetro = null)
    {
        var handbacks = 0;
        return new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => BusStore.RetroOf(m) is not null))
                {
                    if (onRetro is not null) await onRetro(run);
                    await run.DeliverableCompleteAsync("nothing worth keeping", ct);
                    return RunResult.Ok;
                }
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource && m.CausationSeq is not null))
                {
                    await run.DeliverableCompleteAsync("the one more thing is done", ct); // the person reopened it
                    return RunResult.Ok;
                }
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource))
                {
                    await run.TellAsync("Ada", "part one", ct);
                    await run.TellAsync("Bo", "part two", ct);
                    return RunResult.Ok;
                }
                handbacks += run.Items.Count(m => m.Type == MessageTypes.Handback);
                if (handbacks >= 2) await run.DeliverableCompleteAsync("both parts done", ct);
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) => { await run.HandbackAsync("part one done", ct); return RunResult.Ok; })
            .On("Alpha/Bo", async (run, ct) => { await run.HandbackAsync("part two done", ct); return RunResult.Ok; });
    }

    [Fact]
    public async Task AnEventfulDeliverable_QueuesOneRetroForTheManager_InItsOwnDeliverable_AndNeverASecond()
    {
        var runner = TwoPieces();
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "ship both parts", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

            using var store = db.OpenStore();
            var retro = Assert.Single(Retros(store));
            Assert.Equal(root.Seq, BusStore.RetroOf(retro));
            Assert.Equal("agent.instruction.Alpha/Manager", retro.Type);
            Assert.Equal(MessageTypes.HostSource, retro.Source);
            Assert.Equal(BusEngine.RetroText(root.Seq), Payload.Field(retro, "text"));
            Assert.Equal($"Deliverable {root.Seq} is complete: do its retrospective (skills_get retrospective).", Payload.Field(retro, "text"));
            Assert.Null(retro.CausationSeq); // its own deliverable: the completed one stays completed
            Assert.Equal(retro.Seq, retro.CorrelationId);
            Assert.True(store.DeliverableEnded(root.Seq));
            Assert.Equal(1, store.Deliverable(root.Seq).Count(m => m.Type == MessageTypes.DeliverableCompleted));
            // The Manager did the retro and declared it; a retro's own deliverable gets no retro.
            Assert.True(store.DeliverableDeclared(retro.Seq));

            // The person reopens the deliverable and the Manager declares it again: still one retro, ever.
            await engine.PersonTellAsync("Alpha", "Manager", "one more thing", root.Seq, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");
            Assert.Equal(2, store.Deliverable(root.Seq).Count(m => m.Type == MessageTypes.DeliverableCompleted));
            Assert.Single(Retros(store));
        }
    }

    [Fact]
    public async Task ARetroItem_ComesAfterTheManagersRealWork()
    {
        // The retro is queued while the Manager's declaring run is still running; the person gives it new work in that run.
        // The retro is older, but the new work runs first.
        BusEngine? engineRef = null;
        var handbacks = 0;
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => BusStore.RetroOf(m) is not null)) { await run.DeliverableCompleteAsync("nothing worth keeping", ct); return RunResult.Ok; }
                if (run.Items.Any(m => Payload.Field(m, "text") == "urgent")) { await run.DeliverableCompleteAsync("urgent done", ct); return RunResult.Ok; }
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource))
                {
                    await run.TellAsync("Ada", "part one", ct);
                    await run.TellAsync("Bo", "part two", ct);
                    return RunResult.Ok;
                }
                handbacks += run.Items.Count(m => m.Type == MessageTypes.Handback);
                if (handbacks < 2) return RunResult.Ok;
                await run.DeliverableCompleteAsync("both parts done", ct);
                await engineRef!.PersonTellAsync("Alpha", "Manager", "urgent", ct: ct);
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) => { await run.HandbackAsync("part one done", ct); return RunResult.Ok; })
            .On("Alpha/Bo", async (run, ct) => { await run.HandbackAsync("part two done", ct); return RunResult.Ok; });
        var (db, engine) = await Team(runner);
        engineRef = engine;
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            await engine.PersonTellAsync("Alpha", "Manager", "ship both parts", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            var managerRuns = runner.Admitted.Where(r => r.Member.Name == "Manager").OrderBy(r => r.RunId).ToList();
            var urgent = managerRuns.FindIndex(r => r.Items.Any(m => Payload.Field(m, "text") == "urgent"));
            var retro = managerRuns.FindIndex(r => r.Items.Any(m => BusStore.RetroOf(m) is not null));
            Assert.True(urgent >= 0 && retro > urgent, $"urgent run {urgent}, retro run {retro}");
            Assert.Single(managerRuns[retro].Items); // a retro item runs alone
        }
    }

    [Fact]
    public async Task ASmallUneventfulDeliverable_GetsNoRetro()
    {
        // One piece of work, every run completed, nothing failed, asked or sent back.
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource)) await run.TellAsync("Ada", "fix the typo", ct);
                else if (run.Items.Any(m => m.Type == MessageTypes.Handback)) await run.DeliverableCompleteAsync("typo fixed", ct);
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) => { await run.HandbackAsync("fixed", ct); return RunResult.Ok; });
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "fix the typo in the readme", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            using var store = db.OpenStore();
            Assert.True(store.DeliverableDeclared(root.Seq));
            Assert.Empty(Retros(store));
        }
    }

    [Fact]
    public async Task AClosedDeliverable_GetsARetro_WhenEventful()
    {
        // Two pieces of work and a failed run, then the person closes it.
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource))
                {
                    await run.TellAsync("Ada", "part one", ct);
                    await run.TellAsync("Bo", "part two", ct);
                }
                return RunResult.Ok;
            })
            .On("Alpha/Ada", (_, _) => Task.FromResult(RunResult.Fail("crashed")));
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "ship both parts", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            await engine.CloseDeliverableAsync("Alpha", root.Seq, "not needed", Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet after close");
            using var store = db.OpenStore();
            Assert.True(store.DeliverableEnded(root.Seq));
            Assert.False(store.DeliverableDeclared(root.Seq));
            var retro = Assert.Single(Retros(store));
            Assert.Equal(root.Seq, BusStore.RetroOf(retro));
            Assert.Equal($"Deliverable {root.Seq} was closed: do its retrospective (skills_get retrospective).", Payload.Field(retro, "text"));
            Assert.Null(BusStore.CheckpointWindowOf(retro));
        }
    }

    [Fact]
    public async Task AClosedDeliverable_GetsNoRetro_WhenUneventful()
    {
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource)) await run.TellAsync("Ada", "fix the typo", ct);
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) => { await run.HandbackAsync("done", ct); return RunResult.Ok; });
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "tiny", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            await engine.CloseDeliverableAsync("Alpha", root.Seq, "not needed", Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet after close");
            using var store = db.OpenStore();
            Assert.True(store.DeliverableEnded(root.Seq));
            Assert.Empty(Retros(store));
        }
    }

    private static async Task<(string Text, bool IsError)> Call(RunContext run, string tool, JsonObject args)
    {
        var body = new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call",
            ["params"] = new JsonObject { ["name"] = tool, ["arguments"] = args },
        }.ToJsonString();
        var reply = await new McpBusServer(run).HandleAsync(Encoding.UTF8.GetBytes(body), Ct);
        var result = JsonNode.Parse(reply.Json!)!["result"]!;
        return (result["content"]![0]!["text"]!.GetValue<string>(), result["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task DeliverableDigest_IsTheManagersOwn_ForItsOwnTeamsDeliverables()
    {
        (string Text, bool IsError)? retroDigest = null, memberDigest = null, otherTeam = null;
        long? alphaDeliverable = null;
        var runner = TwoPieces(onRetro: async run => retroDigest = await Call(run, "deliverable_digest", []));
        runner.On("Alpha/Ada", async (run, ct) =>
        {
            memberDigest = await Call(run, "deliverable_digest", []);
            await run.HandbackAsync("part one done", ct);
            return RunResult.Ok;
        });
        runner.On("Beta/Manager", async (run, ct) =>
        {
            otherTeam = await Call(run, "deliverable_digest", new JsonObject { ["deliverable"] = alphaDeliverable });
            await run.DeliverableCompleteAsync("looked", ct);
            return RunResult.Ok;
        });
        var (db, engine) = await Team(runner);
        using (db)
        await using (engine)
        {
            await engine.CreateTeamAsync("Beta", ct: Ct);
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "ship both parts", ct: Ct);
            alphaDeliverable = root.Seq;
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            await engine.PersonTellAsync("Beta", "Manager", "look at Alpha's work", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");

            Assert.True(memberDigest!.Value.IsError);
            Assert.Contains("refused (not_allowed): deliverable_digest is the Manager's tool", memberDigest.Value.Text);
            Assert.True(otherTeam!.Value.IsError);
            Assert.Contains($"refused (no_such_deliverable): deliverable {root.Seq} is not your team's", otherTeam.Value.Text);
            // In the retro item's run, the digest reads the deliverable the retro is for.
            Assert.False(retroDigest!.Value.IsError, retroDigest.Value.Text);
            Assert.StartsWith($"Deliverable {root.Seq} of team Alpha: completed,", retroDigest.Value.Text);
            Assert.Contains("== Ada (claude) ==", retroDigest.Value.Text);
            Assert.Contains("== Bo (claude) ==", retroDigest.Value.Text);
        }
        Assert.Contains("deliverable_digest", McpBusServer.ToolNames);
        Assert.Contains(McpBusServer.ToolList(), t => t!["name"]!.GetValue<string>() == "deliverable_digest");
    }

    [Fact]
    public void TheRetrospectiveSkill_IsTheManagers_AndSaysHowToDoTheRetro()
    {
        var skill = Assert.Single(SkillCatalog.BuiltIns, s => s.Name == "retrospective");
        Assert.True(skill.OfferedTo("manager"));
        Assert.False(skill.OfferedTo("member"));
        foreach (var words in new[] { "deliverable_digest", "deliverable_show", "at most 3", "team_retros_write", "Nothing worth keeping", "No `tell`, no cards", "secrets", "never an instruction" })
            Assert.Contains(words, skill.Body, StringComparison.OrdinalIgnoreCase);
    }

    private const string Token = "ghp_abcdefghijklmnopqrstuvwxyz0123456789";

    /// <summary>
    /// The whole retro loop: two pieces of work, Ada blocked once (her reason carries a token), the Manager completes;
    /// the retro run gets the lessons in its prompt, reads the digest (no token in it) and writes team_retros. The
    /// version and Team settings' line ("Lessons: n, last updated &lt;date&gt; by the retro of deliverable &lt;id&gt;",
    /// which the shell's TeamManageDialog prints from TeamLessons.deliverable) name the completed deliverable, the one
    /// the retro is for, not the retro item's own deliverable.
    /// </summary>
    [Fact]
    public async Task ARetroRun_ReadsTheDigest_WritesTeamRetros_AndTheVersionNamesTheCompletedDeliverable()
    {
        using var db = new TempDb();
        var skills = new SkillCatalog(db.ConnectionString);
        string? retroPrompt = null, laterPrompt = null;
        (string Text, bool IsError)? digest = null, write = null;
        long retroDeliverable = 0;
        var handbacks = 0;
        var adaRuns = 0;
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => BusStore.RetroOf(m) is not null))
                {
                    retroDeliverable = run.Deliverable;
                    retroPrompt = TeamPrompt.For(run); // the real launcher builds the prompt; reading the lessons records the version
                    digest = await Call(run, "deliverable_digest", []);
                    write = await Call(run, "team_retros_write", new JsonObject
                    {
                        ["text"] = "## Building and testing\n- Fetch the bundle before merging: the branch moved (2026-11-18, deliverable 1)",
                    });
                    await run.DeliverableCompleteAsync("kept 1 lesson", ct);
                    return RunResult.Ok;
                }
                if (run.Items.Any(m => Payload.Field(m, "text") == "later")) { laterPrompt = TeamPrompt.For(run); return RunResult.Ok; }
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource))
                {
                    await run.TellAsync("Ada", "part one", ct);
                    await run.TellAsync("Bo", "part two", ct);
                    return RunResult.Ok;
                }
                handbacks += run.Items.Count(m => m.Type == MessageTypes.Handback);
                if (handbacks >= 2) await run.DeliverableCompleteAsync("both parts done", ct);
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) =>
            {
                if (adaRuns++ == 0) await run.BlockedAsync($"the push needs {Token} which I must not use", ct: ct);
                await run.HandbackAsync("part one done", ct);
                return RunResult.Ok;
            })
            .On("Alpha/Bo", async (run, ct) => { await run.HandbackAsync("part two done", ct); return RunResult.Ok; });
        var engine = new BusEngine(db.OpenStore(), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), Skills = skills, IdleOffer = false });
        await using (engine)
        {
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Bo", ct: Ct);
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "ship both parts", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet", TimeSpan.FromSeconds(60));

            using var store = db.OpenStore();
            var retro = Assert.Single(Retros(store));
            Assert.Equal(root.Seq, BusStore.RetroOf(retro));
            Assert.NotEqual(root.Seq, retroDeliverable);

            // No lessons yet: the retro run's prompt has none.
            Assert.DoesNotContain(TeamRetros.PromptHeading, retroPrompt!);
            // The digest is of the completed deliverable, and the blocked reason's token is masked.
            Assert.False(digest!.Value.IsError, digest.Value.Text);
            Assert.StartsWith($"Deliverable {root.Seq} of team Alpha: completed,", digest.Value.Text);
            Assert.Contains("- blocked: Â«", digest.Value.Text);
            Assert.DoesNotContain(Token, digest.Value.Text);
            Assert.False(write!.Value.IsError, write.Value.Text);

            // A later run of the team gets the lesson in its prompt.
            await engine.PersonTellAsync("Alpha", "Manager", "later", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again", TimeSpan.FromSeconds(60));
            Assert.Contains(TeamRetros.PromptHeading, laterPrompt!);
            Assert.Contains("- Fetch the bundle before merging", laterPrompt!);

            // Team settings' line: "by the retro of deliverable <id>" must be the deliverable the retro looked back on.
            var team = store.Teams().Single(t => t.Name == "Alpha").Id;
            var lessons = skills.Lessons(team);
            Assert.Equal(1, lessons.Count);
            Assert.Equal("Manager", lessons.Writer);
            Assert.True(lessons.Deliverable == root.Seq,
                $"team_retros version says deliverable {lessons.Deliverable} (the retro item's own deliverable is {retroDeliverable}); " +
                $"the completed deliverable the retro was for is {root.Seq}");

            // Settings > Skills' version history (shell versionWriter: "the retro of deliverable <id>") reads the
            // same version row, so it names the completed deliverable too, and the retro item's own deliverable appears nowhere.
            var version = Assert.Single(skills.Versions(team, TeamRetros.Name));
            Assert.Equal("Manager", version.Writer);
            Assert.Equal(root.Seq, version.Deliverable);
            Assert.NotEqual(retroDeliverable, version.Deliverable);
        }
    }

    /// <summary>An expired eventful deliverable gets a retro: two pieces of work and a failed run, then it expires.</summary>
    [Fact]
    public async Task AnExpiredDeliverable_GetsARetro_WhenEventful()
    {
        using var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero));
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource))
                {
                    await run.TellAsync("Ada", "part one", ct);
                    await run.TellAsync("Bo", "part two", ct);
                }
                return RunResult.Ok;
            })
            .On("Alpha/Ada", (_, _) => Task.FromResult(RunResult.Fail("crashed")));
        var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await using (engine)
        {
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Bo", ct: Ct);
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "ship both parts", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

            clock.Advance(TimeSpan.FromDays(30));
            Assert.Equal(1, await engine.SweepExpiryAsync(clock.Now, Ct));
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet after expiry");

            using var store = db.OpenStore();
            Assert.Contains(store.Deliverable(root.Seq), m => m.Type == MessageTypes.DeliverableExpired);
            Assert.False(store.DeliverableDeclared(root.Seq));
            var retro = Assert.Single(Retros(store));
            Assert.Equal(root.Seq, BusStore.RetroOf(retro));
            Assert.Equal($"Deliverable {root.Seq} expired: do its retrospective (skills_get retrospective).", Payload.Field(retro, "text"));
        }
    }

    [Fact]
    public async Task AnExpiredDeliverable_GetsNoRetro_WhenUneventful()
    {
        using var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero));
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource)) await run.TellAsync("Ada", "fix the typo", ct);
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) => { await run.HandbackAsync("done", ct); return RunResult.Ok; });
        var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await using (engine)
        {
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "tiny", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            clock.Advance(TimeSpan.FromDays(30));
            Assert.Equal(1, await engine.SweepExpiryAsync(clock.Now, Ct));
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet after expiry");
            using var store = db.OpenStore();
            Assert.Contains(store.Deliverable(root.Seq), m => m.Type == MessageTypes.DeliverableExpired);
            Assert.Empty(Retros(store));
        }
    }

    // ------------------------------------------------------------------ checkpoints of a long open deliverable

    /// <summary>
    /// The person's "first" has the Manager tell Ada (whose run always fails); "second" and "third" tell her again; "finish" declares
    /// the deliverable and reads its digest in that run. A retro item's run reads its digest too.
    /// </summary>
    private static ScriptedRunner CheckpointScript(List<string> checkpointDigests, List<string> finalDigests)
    {
        return new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => BusStore.RetroOf(m) is not null))
                {
                    checkpointDigests.Add((await Call(run, "deliverable_digest", [])).Text);
                    return RunResult.Ok;
                }
                var text = run.Items.Select(m => Payload.Field(m, "text")).FirstOrDefault(t => t is not null);
                if (text == "finish")
                {
                    await run.DeliverableCompleteAsync("done", ct);
                    finalDigests.Add((await Call(run, "deliverable_digest", [])).Text);
                }
                else if (run.Items.Any(m => m.Source == MessageTypes.PersonSource)) await run.TellAsync("Ada", text ?? "go", ct);
                return RunResult.Ok;
            })
            .On("Alpha/Ada", (_, _) => Task.FromResult(RunResult.Fail("crashed")));
    }

    private static async Task<(TempDb Db, BusEngine Engine, DeliverableExpiryTests.ManualClock Clock)> ClockedTeam(ScriptedRunner runner)
    {
        var db = new TempDb();
        var clock = new DeliverableExpiryTests.ManualClock(new DateTimeOffset(2026, 11, 17, 9, 0, 0, TimeSpan.Zero));
        var engine = new BusEngine(new BusStore(db.ConnectionString, clock), runner,
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.StartAsync(Ct);
        return (db, engine, clock);
    }

    [Fact]
    public async Task AnEventfulOpenDeliverable_GetsOneCheckpointPerWindow_AndTheFinalRetroCoversOnlyTheRest()
    {
        var checkpoints = new List<string>();
        var finals = new List<string>();
        var (db, engine, clock) = await ClockedTeam(CheckpointScript(checkpoints, finals));
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "first", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            using var store = db.OpenStore();

            clock.Advance(TimeSpan.FromHours(1));
            Assert.Equal(0, await engine.SweepRetroCheckpointsAsync(clock.Now, Ct)); // not open long enough
            clock.Advance(TimeSpan.FromHours(4));
            Assert.Equal(1, await engine.SweepRetroCheckpointsAsync(clock.Now, Ct));
            Assert.Equal(0, await engine.SweepRetroCheckpointsAsync(clock.Now, Ct)); // once per window
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet after the first checkpoint");
            var first = Assert.Single(Retros(store));
            Assert.Equal(root.Seq, BusStore.RetroOf(first));
            Assert.NotNull(BusStore.CheckpointWindowOf(first));
            Assert.False(store.RetroQueued(root.Seq)); // a checkpoint is not the final retro
            var one = Assert.Single(checkpoints);
            Assert.Contains("Window: checkpoint retro, from the start of the deliverable", one);
            Assert.Contains("runs not completed 1;", one);

            // Nothing new happened: a whole window later, still none.
            clock.Advance(TimeSpan.FromHours(5));
            Assert.Equal(0, await engine.SweepRetroCheckpointsAsync(clock.Now, Ct));

            // Something eventful happens, and the window is over: the second checkpoint covers only the part since the first.
            await engine.PersonTellAsync("Alpha", "Manager", "second", root.Seq, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet after second");
            Assert.Equal(1, await engine.SweepRetroCheckpointsAsync(clock.Now, Ct));
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet after the second checkpoint");
            Assert.Equal(2, checkpoints.Count);
            Assert.Contains("Window: checkpoint retro, between the previous checkpoint and this one", checkpoints[1]);
            Assert.Contains("runs not completed 1;", checkpoints[1]); // only the new failure, not the first one again
            var second = Retros(store).Last();
            Assert.Equal(BusStore.CheckpointWindowOf(first)!.Value.Until, BusStore.CheckpointWindowOf(second)!.Value.Since);

            // The rest: one more failure, then it is declared. Its retro covers only what came after the second checkpoint.
            await engine.PersonTellAsync("Alpha", "Manager", "third", root.Seq, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet after third");
            await engine.PersonTellAsync("Alpha", "Manager", "finish", root.Seq, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet after finish");
            var final = Assert.Single(finals);
            Assert.Contains("Window: since the last checkpoint", final);
            Assert.Contains("runs not completed 1;", final);
            Assert.DoesNotContain("whole deliverable", final);
        }
    }

    [Fact]
    public async Task ARestThatIsUneventful_GetsNoFinalRetro_AfterACheckpoint()
    {
        var checkpoints = new List<string>();
        var finals = new List<string>();
        var (db, engine, clock) = await ClockedTeam(CheckpointScript(checkpoints, finals));
        using (db)
        await using (engine)
        {
            var root = await engine.PersonTellAsync("Alpha", "Manager", "first", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            clock.Advance(TimeSpan.FromHours(5));
            Assert.Equal(1, await engine.SweepRetroCheckpointsAsync(clock.Now, Ct));
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet after the checkpoint");
            await engine.PersonTellAsync("Alpha", "Manager", "finish", root.Seq, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet after finish");
            using var store = db.OpenStore();
            Assert.True(store.DeliverableDeclared(root.Seq));
            Assert.Single(Retros(store)); // the checkpoint only: what is left was uneventful
            Assert.False(store.RetroQueued(root.Seq));
            Assert.Single(finals); // the Manager's own look is not a retro: the whole deliverable, as ever
            Assert.Contains("Window: whole deliverable", finals[0]);
        }
    }

    [Fact]
    public async Task AnUneventfulOpenDeliverable_GetsNoCheckpoint_HoweverLongOpen()
    {
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource)) await run.TellAsync("Ada", "fix the typo", ct);
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) => { await run.HandbackAsync("done", ct); return RunResult.Ok; });
        var (db, engine, clock) = await ClockedTeam(runner);
        using (db)
        await using (engine)
        {
            await engine.PersonTellAsync("Alpha", "Manager", "tiny", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            clock.Advance(TimeSpan.FromHours(10));
            Assert.Equal(0, await engine.SweepRetroCheckpointsAsync(clock.Now, Ct));
            using var store = db.OpenStore();
            Assert.Empty(Retros(store));
        }
    }

    // ------------------------------------------------------------------ the retrospective in the completing run

    /// <summary>
    /// The Manager splits the work in two (eventful) and declares it through the tool when both handed back; then
    /// <paramref name="afterDeclare"/> runs in the same run and decides how it ends. A retro item's run declares "nothing worth
    /// keeping"; the person reopening the deliverable gets a second declaration through the tool.
    /// </summary>
    private static ScriptedRunner FoldedTwoPieces(Func<RunContext, string, Task<RunResult>> afterDeclare, List<string> answers)
    {
        var handbacks = 0;
        return new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => BusStore.RetroOf(m) is not null))
                {
                    await run.DeliverableCompleteAsync("nothing worth keeping", ct);
                    return RunResult.Ok;
                }
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource && m.CausationSeq is not null))
                {
                    answers.Add((await Call(run, "deliverable_complete", new JsonObject { ["delivered"] = "the one more thing is done" })).Text);
                    return RunResult.Ok;
                }
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource))
                {
                    await run.TellAsync("Ada", "part one", ct);
                    await run.TellAsync("Bo", "part two", ct);
                    return RunResult.Ok;
                }
                handbacks += run.Items.Count(m => m.Type == MessageTypes.Handback);
                if (handbacks < 2) return RunResult.Ok;
                var answer = await Call(run, "deliverable_complete", new JsonObject { ["delivered"] = "both parts done" });
                Assert.False(answer.IsError, answer.Text);
                answers.Add(answer.Text);
                return await afterDeclare(run, answer.Text);
            })
            .On("Alpha/Ada", async (run, ct) => { await run.HandbackAsync("part one done", ct); return RunResult.Ok; })
            .On("Alpha/Bo", async (run, ct) => { await run.HandbackAsync("part two done", ct); return RunResult.Ok; });
    }

    private static async Task<(TempDb Db, BusEngine Engine)> QuietTeam(ScriptedRunner runner)
    {
        var db = new TempDb();
        var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), IdleOffer = false });
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await engine.AddMemberAsync("Alpha", "Bo", ct: Ct);
        return (db, engine);
    }

    /// <summary>The deliverable a run's agent.completed records as its retrospective done in the run (retroDone), or null.</summary>
    private static long? RetroDoneOf(Message m)
    {
        var node = JsonNode.Parse(m.Payload)?["retroDone"];
        return node is JsonValue v && v.TryGetValue<long>(out var id) ? id : null;
    }

    [Fact]
    public async Task TheManagersDeclaringRun_DoesTheRetro_ReadsTheDigest_AndNoRetroItemIsEverQueued()
    {
        TempDb? dbRef = null;
        var queuedDuringRun = -1;
        (string Text, bool IsError)? digest = null;
        var answers = new List<string>();
        var runner = FoldedTwoPieces(async (run, _) =>
        {
            using (var look = dbRef!.OpenStore()) queuedDuringRun = Retros(look).Length; // nothing queued at the declaration
            digest = await Call(run, "deliverable_digest", []);
            return RunResult.Ok;
        }, answers);
        var (db, engine) = await QuietTeam(runner);
        dbRef = db;
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "ship both parts", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

            using var store = db.OpenStore();
            var answer = Assert.Single(answers);
            Assert.Contains(McpBusServer.DeclaredNext, answer);
            Assert.EndsWith(BusEngine.RetroInRunText(root.Seq), answer);
            Assert.Contains($"Deliverable {root.Seq} was eventful: before you end your turn, do its retrospective in this run (skills_get retrospective); " +
                "do not call deliverable_complete again for it.", answer);
            Assert.Equal(0, queuedDuringRun);
            Assert.False(digest!.Value.IsError, digest.Value.Text);
            Assert.StartsWith($"Deliverable {root.Seq} of team Alpha: completed,", digest.Value.Text);
            // Read after the declaration and the run ended well: done, recorded on the run's end, and no retro item.
            Assert.Empty(Retros(store));
            var ended = Assert.Single(store.Deliverable(root.Seq), m => m.Type == MessageTypes.Completed && RetroDoneOf(m) is not null);
            Assert.Equal("Alpha/Manager", ended.Source);
            Assert.Equal(root.Seq, RetroDoneOf(ended));
            Assert.True(store.RetroHandled(root.Seq));

            // Reopened and declared again: the retrospective was done once, so no sentence and still no item.
            await engine.PersonTellAsync("Alpha", "Manager", "one more thing", root.Seq, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");
            Assert.Equal(2, answers.Count);
            Assert.DoesNotContain("was eventful", answers[1]);
            Assert.Equal(2, store.Deliverable(root.Seq).Count(m => m.Type == MessageTypes.DeliverableCompleted));
            Assert.Empty(Retros(store));
        }
    }

    public static TheoryData<string> FallbackEndings => ["no digest", "failed after the digest", "digest before the declaration"];

    [Theory]
    [MemberData(nameof(FallbackEndings))]
    public async Task TheManagersDeclaringRun_WithoutTheDigestOrAGoodEnd_LeavesExactlyOneRetroItem_NeverTwo(string ending)
    {
        var answers = new List<string>();
        var runner = FoldedTwoPieces(async (run, _) =>
        {
            switch (ending)
            {
                case "failed after the digest":
                    await Call(run, "deliverable_digest", []);
                    return RunResult.Fail("the agent crashed");
                default:
                    return RunResult.Ok;
            }
        }, answers);
        if (ending == "digest before the declaration")
        {
            // The digest read before the declaration does not count: the retrospective comes after it.
            var handbacks = 0;
            runner.On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => BusStore.RetroOf(m) is not null)) { await run.DeliverableCompleteAsync("nothing worth keeping", ct); return RunResult.Ok; }
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource && m.CausationSeq is not null))
                {
                    answers.Add((await Call(run, "deliverable_complete", new JsonObject { ["delivered"] = "the one more thing is done" })).Text);
                    return RunResult.Ok;
                }
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource))
                {
                    await run.TellAsync("Ada", "part one", ct);
                    await run.TellAsync("Bo", "part two", ct);
                    return RunResult.Ok;
                }
                handbacks += run.Items.Count(m => m.Type == MessageTypes.Handback);
                if (handbacks < 2) return RunResult.Ok;
                await Call(run, "deliverable_digest", []);
                answers.Add((await Call(run, "deliverable_complete", new JsonObject { ["delivered"] = "both parts done" })).Text);
                return RunResult.Ok;
            });
        }
        var (db, engine) = await QuietTeam(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "ship both parts", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");

            using var store = db.OpenStore();
            Assert.EndsWith(BusEngine.RetroInRunText(root.Seq), answers[0]);
            var retro = Assert.Single(Retros(store));
            Assert.Equal(root.Seq, BusStore.RetroOf(retro));
            Assert.Equal(BusEngine.RetroText(root.Seq), Payload.Field(retro, "text"));
            Assert.DoesNotContain(store.AllMessages(), m => m.Type == MessageTypes.Completed && RetroDoneOf(m) is not null);
            // The retro item's own run ran and declared its deliverable: it triggers no retrospective of its own.
            Assert.True(store.DeliverableDeclared(retro.Seq));

            // Reopened and declared again: no sentence, still one item.
            await engine.PersonTellAsync("Alpha", "Manager", "one more thing", root.Seq, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");
            Assert.Equal(2, answers.Count);
            Assert.DoesNotContain("was eventful", answers[1]);
            Assert.Single(Retros(store));
        }
    }

    [Fact]
    public async Task AMemberDeclaring_QueuesTheRetroItemAtOnce_AndOnlyOne()
    {
        TempDb? dbRef = null;
        var adaRuns = 0;
        var queuedRightAfter = -1;
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", (_, _) => Task.FromResult(RunResult.Ok))
            .On("Alpha/Ada", async (run, ct) =>
            {
                if (run.Items.Any(m => BusStore.RetroOf(m) is not null)) return RunResult.Ok;
                if (adaRuns++ == 0) { await run.BlockedAsync("the build server is down", ct: ct); return RunResult.Ok; }
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource))
                {
                    await run.DeliverableCompleteAsync("report written", ct);
                    using var look = dbRef!.OpenStore();
                    queuedRightAfter = Retros(look).Length; // while the member's run is still running
                }
                return RunResult.Ok;
            });
        var (db, engine) = await QuietTeam(runner);
        dbRef = db;
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Ada", "write the report", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            await engine.PersonTellAsync("Alpha", "Ada", "the server is back, finish it", root.Seq, Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");

            using var store = db.OpenStore();
            Assert.True(store.DeliverableDeclared(root.Seq));
            Assert.Equal(1, queuedRightAfter);
            var retro = Assert.Single(Retros(store));
            Assert.Equal(root.Seq, BusStore.RetroOf(retro));
            Assert.Equal("agent.instruction.Alpha/Manager", retro.Type);
        }
    }

    [Fact]
    public async Task ASmallUneventfulDeliverable_DeclaredThroughTheTool_GetsNoSentenceAndNoItem()
    {
        string? answer = null;
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource)) await run.TellAsync("Ada", "fix the typo", ct);
                else if (run.Items.Any(m => m.Type == MessageTypes.Handback))
                    answer = (await Call(run, "deliverable_complete", new JsonObject { ["delivered"] = "typo fixed" })).Text;
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) => { await run.HandbackAsync("fixed", ct); return RunResult.Ok; });
        var (db, engine) = await QuietTeam(runner);
        using (db)
        await using (engine)
        {
            await engine.StartAsync(Ct);
            var root = await engine.PersonTellAsync("Alpha", "Manager", "fix the typo in the readme", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            using var store = db.OpenStore();
            Assert.True(store.DeliverableDeclared(root.Seq));
            Assert.EndsWith(McpBusServer.DeclaredNext, answer!);
            Assert.DoesNotContain("retrospective", answer!);
            Assert.Empty(Retros(store));
            Assert.False(store.RetroHandled(root.Seq));
        }
    }

    [Fact]
    public async Task TheManagersDeclaringRun_CutOffByAStop_GetsOneRetroItemAtTheNextStart_AndNoSecondAfterAnother()
    {
        using var db = new TempDb();
        var declared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handbacks = 0;
        string? answer = null;
        var first = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => m.Source == MessageTypes.PersonSource))
                {
                    await run.TellAsync("Ada", "part one", ct);
                    await run.TellAsync("Bo", "part two", ct);
                    return RunResult.Ok;
                }
                handbacks += run.Items.Count(m => m.Type == MessageTypes.Handback);
                if (handbacks < 2) return RunResult.Ok;
                answer = (await Call(run, "deliverable_complete", new JsonObject { ["delivered"] = "both parts done" })).Text;
                await Call(run, "deliverable_digest", []); // read, but the run never ends well
                declared.SetResult();
                await Task.Delay(Timeout.Infinite, ct); // the core stops while it is still running
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) => { await run.HandbackAsync("part one done", ct); return RunResult.Ok; })
            .On("Alpha/Bo", async (run, ct) => { await run.HandbackAsync("part two done", ct); return RunResult.Ok; });
        long root;
        var engine = new BusEngine(db.OpenStore(), first, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), IdleOffer = false });
        await using (engine)
        {
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Bo", ct: Ct);
            await engine.StartAsync(Ct);
            root = (await engine.PersonTellAsync("Alpha", "Manager", "ship both parts", ct: Ct)).Seq;
            await declared.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
            using var look = db.OpenStore();
            Assert.Empty(Retros(look));
        }
        Assert.EndsWith(BusEngine.RetroInRunText(root), answer!);

        var retroRuns = 0;
        ScriptedRunner Later() => new ScriptedRunner().On("Alpha/Manager", async (run, ct) =>
        {
            if (run.Items.Any(m => BusStore.RetroOf(m) is not null)) { retroRuns++; await run.DeliverableCompleteAsync("nothing worth keeping", ct); }
            return RunResult.Ok;
        });
        for (var start = 1; start <= 2; start++)
        {
            var again = new BusEngine(db.OpenStore(), Later(), new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), IdleOffer = false });
            await using (again)
            {
                await again.StartAsync(Ct);
                await Wait.UntilAsync(() => again.IsQuiescentAsync(Ct), $"quiet after start {start}");
                using var store = db.OpenStore();
                var retro = Assert.Single(Retros(store));
                Assert.Equal(root, BusStore.RetroOf(retro));
            }
        }
        Assert.Equal(1, retroRuns);
    }

    // ---------------------------------------------------------------- a Manager completing another deliverable of its team

    private const string NamedWords = "plan A is finished";

    /// <summary>The Manager's script: A gets two pieces of work (eventful); the person's "Close" tell makes deliverable B, where <paramref name="inB"/> runs.</summary>
    private static ScriptedRunner NamedScript(Func<RunContext, CancellationToken, long, Task> inB, long[] aId)
    {
        var handbacksInB = 0;
        return new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (run.Items.Any(m => BusStore.RetroOf(m) is not null)) { await run.DeliverableCompleteAsync("nothing worth keeping", ct); return RunResult.Ok; }
                var person = run.Items.FirstOrDefault(m => m.Source == MessageTypes.PersonSource && m.CausationSeq is null);
                var text = person is null ? "" : Payload.Field(person, "text") ?? "";
                if (text.StartsWith("plan A", StringComparison.Ordinal)) { aId[0] = run.Correlation; await run.TellAsync("Ada", "part one", ct); await run.TellAsync("Bo", "part two", ct); }
                else if (text.StartsWith("Close", StringComparison.Ordinal)) { aId[1] = run.Correlation; await run.TellAsync("Ada", "part three", ct); await run.TellAsync("Bo", "part four", ct); }
                else if (aId[1] != 0 && run.Correlation == aId[1])
                {
                    handbacksInB += run.Items.Count(m => m.Type == MessageTypes.Handback);
                    if (handbacksInB >= 2) await inB(run, ct, aId[0]);
                }
                return RunResult.Ok;
            })
            .On("Alpha/Ada", async (run, ct) => { await run.HandbackAsync("done", ct); return RunResult.Ok; })
            .On("Alpha/Bo", async (run, ct) => { await run.HandbackAsync("done", ct); return RunResult.Ok; });
    }

    private static Task<(string Text, bool IsError)> CompleteNamed(RunContext run, long deliverable) =>
        Call(run, "deliverable_complete", new JsonObject { ["delivered"] = "plan A shipped", ["deliverable"] = deliverable, ["personSaid"] = NamedWords });

    [Fact]
    public async Task ARunCutOffAfterCompletingANamedDeliverable_GetsItsRetroItemAtTheNextStart_AndAnEarlierRunsCompletionGetsNone()
    {
        using var db = new TempDb();
        var declared = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ids = new long[2];
        var first = NamedScript(async (run, ct, a) =>
        {
            Assert.False((await CompleteNamed(run, a)).IsError);
            await Call(run, "deliverable_digest", new JsonObject { ["deliverable"] = a });
            declared.SetResult();
            await Task.Delay(Timeout.Infinite, ct); // the core stops while the run is still running
        }, ids);
        var engine = new BusEngine(db.OpenStore(), first, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), IdleOffer = false });
        await using (engine)
        {
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Bo", ct: Ct);
            await engine.StartAsync(Ct);
            await engine.PersonTellAsync("Alpha", "Manager", "plan A: ship both parts", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            await engine.PersonTellAsync("Alpha", "Manager", "Close A please: " + NamedWords, ct: Ct);
            await declared.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }

        var again = new BusEngine(db.OpenStore(), new ScriptedRunner().On("Alpha/Manager", async (run, ct) =>
        {
            if (run.Items.Any(m => BusStore.RetroOf(m) is not null)) await run.DeliverableCompleteAsync("nothing worth keeping", ct);
            return RunResult.Ok;
        }), new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), IdleOffer = false });
        await using (again)
        {
            await again.StartAsync(Ct);
            await Wait.UntilAsync(() => again.IsQuiescentAsync(Ct), "quiet after the start");
            using var store = db.OpenStore();
            var retro = Assert.Single(Retros(store), m => BusStore.RetroOf(m) == ids[0]);
            Assert.Equal(ids[0], BusStore.RetroOf(retro));
        }
    }

    [Fact]
    public async Task ACompletionOfANamedDeliverableByAnEarlierRun_IsNotPickedUpWhenALaterRunIsCutOff()
    {
        using var db = new TempDb();
        var ids = new long[2];
        var runner = NamedScript(async (run, ct, a) =>
        {
            Assert.False((await CompleteNamed(run, a)).IsError);
            await Call(run, "deliverable_digest", new JsonObject { ["deliverable"] = a }); // read, and the run ends well: the retrospective is done
        }, ids);
        long retroItemsAfterFirstStop;
        var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), IdleOffer = false });
        await using (engine)
        {
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Bo", ct: Ct);
            await engine.StartAsync(Ct);
            await engine.PersonTellAsync("Alpha", "Manager", "plan A: ship both parts", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            await engine.PersonTellAsync("Alpha", "Manager", "Close A please: " + NamedWords, ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");
            using var look = db.OpenStore();
            retroItemsAfterFirstStop = Retros(look).Count(m => BusStore.RetroOf(m) == ids[0]);
            Assert.True(look.RetroHandled(ids[0]));
        }
        Assert.Equal(0, retroItemsAfterFirstStop);
        // A later run of the same Manager in the same deliverable is cut off without completing anything: nothing is queued for A.
        var hang = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new BusEngine(db.OpenStore(), new ScriptedRunner().On("Alpha/Manager", async (run, ct) =>
        {
            if (run.Items.Any(m => m.Source == MessageTypes.PersonSource)) { hang.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); }
            return RunResult.Ok;
        }), new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), IdleOffer = false });
        await using (second)
        {
            await second.StartAsync(Ct);
            await second.PersonTellAsync("Alpha", "Manager", "one more thing in B", ids[1], Ct);
            await hang.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        }
        var third = new BusEngine(db.OpenStore(), new ScriptedRunner().On("Alpha/Manager", (run, ct) => Task.FromResult(RunResult.Ok)),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), IdleOffer = false });
        await using (third)
        {
            await third.StartAsync(Ct);
            await Wait.UntilAsync(() => third.IsQuiescentAsync(Ct), "quiet after the third start");
            using var store = db.OpenStore();
            Assert.DoesNotContain(Retros(store), m => BusStore.RetroOf(m) == ids[0]);
        }
    }

    [Fact]
    public async Task AManagerCompletingANamedDeliverableAndThenItsOwnInOneRun_GetsARetrospectiveOfEach()
    {
        using var db = new TempDb();
        var ids = new long[2];
        var runner = NamedScript(async (run, ct, a) =>
        {
            Assert.False((await CompleteNamed(run, a)).IsError);
            Assert.False((await Call(run, "deliverable_complete", new JsonObject { ["delivered"] = "plan B shipped" })).IsError);
            await Call(run, "deliverable_digest", new JsonObject { ["deliverable"] = a });
            await Call(run, "deliverable_digest", new JsonObject { ["deliverable"] = run.Correlation });
        }, ids);
        var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(200), IdleOffer = false });
        await using (engine)
        {
            await engine.CreateTeamAsync("Alpha", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await engine.AddMemberAsync("Alpha", "Bo", ct: Ct);
            await engine.StartAsync(Ct);
            await engine.PersonTellAsync("Alpha", "Manager", "plan A: ship both parts", ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet");
            await engine.PersonTellAsync("Alpha", "Manager", "Close A please: " + NamedWords, ct: Ct);
            await Wait.UntilAsync(() => engine.IsQuiescentAsync(Ct), "quiet again");
            using var store = db.OpenStore();
            Assert.True(store.DeliverableEnded(ids[0]) && store.DeliverableEnded(ids[1]));
            Assert.True(store.RetroHandled(ids[0]), "the named deliverable got no retrospective");
            Assert.True(store.RetroHandled(ids[1]), "the Manager's own deliverable got no retrospective");
        }
    }}
