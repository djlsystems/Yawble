using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Concierge;
using Yawble.Core.Launch;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui;
using Xunit;

namespace Yawble.Core.Tests.Concierge;

/// <summary>
/// The Concierge keeps tabs between turns: what it dispatched (and teams the person asked it to watch) is matched against
/// the bus by the core, with no agent running, and posted into the conversation as updates; a follow-up watch wakes it
/// for a review turn.
/// </summary>
public class ConciergeWatchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;

        /// <summary>Time a test lets pass on top of the real time: what elapsed time is measured by, whatever <see cref="Now"/> is set to.</summary>
        public TimeSpan Passed { get; set; }
        public override long GetTimestamp() => base.GetTimestamp() + (long)(Passed.TotalSeconds * TimestampFrequency);
    }

    private sealed class Rig : IAsyncDisposable
    {
        public TempDb Db { get; } = new();
        public BusEngine Bus { get; private set; } = null!;
        public BusStore Writer { get; private set; } = null!;
        public ConciergeStore Store { get; private set; } = null!;
        public ConciergeService Service { get; private set; } = null!;
        public List<JsonObject> Pushes { get; } = [];
        public List<LaunchRequest> Launched { get; } = [];
        public ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);
        private IDisposable? _subscription;

        public static async Task<Rig> StartAsync(TimeSpan? followUpAfter = null)
        {
            var rig = new Rig();
            // The Managers' runs the bus starts for a failure just sit there: a run that failed to start would post "failed"
            // updates from the background pump at any moment, racing the test's own ticks and its exact counts.
            rig.Bus = new BusEngine(rig.Db.OpenStore(), new ScriptedRunner { Default = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return RunResult.Ok; } });
            await rig.Bus.StartAsync(Ct);
            await rig.Bus.CreateTeamAsync("alpha", "Manager", "claude", null, Ct);
            await rig.Bus.CreateTeamAsync("beta", "Manager", "claude", null, Ct);
            rig.Writer = rig.Db.OpenStore();
            rig.Store = new ConciergeStore(rig.Db.ConnectionString, rig.Clock);
            var events = new AppEvents();
            rig._subscription = events.Subscribe(m => { lock (rig.Pushes) rig.Pushes.Add(m); return Task.CompletedTask; });
            rig.Service = new ConciergeService(rig.Store, rig.Bus,
                (request, _) =>
                {
                    lock (rig.Launched) rig.Launched.Add(request);
                    return Task.FromResult(new LaunchOutcome("r-x", RunEnd.StartFailed, "no agents in this test", null, []));
                },
                new RunRegistry(), events, rig.UiAsync, _ => Task.FromResult("claude"), agentResolver: null, rig.Clock, followUpAfter: followUpAfter ?? TimeSpan.Zero);
            return rig;
        }

        /// <summary>The person's own operations, as the Concierge's tools call them: tell runs the real bus tell.</summary>
        public async Task<JsonNode?> UiAsync(string method, JsonObject? p, CancellationToken ct)
        {
            if (method != "bus.tellManager") throw new InvalidOperationException(method);
            var team = (await Bus.TeamsAsync(ct)).Single(t => t.Id == p!["teamId"]!.GetValue<long>());
            var m = await Bus.PersonTellAsync(team.Name, "Manager", p!["text"]!.GetValue<string>(), null, ct);
            return new JsonObject { ["seq"] = m.Seq, ["deliverable"] = m.CorrelationId };
        }

        public ConciergeTools Tools(string conversationId) => new(Bus, Store, UiAsync, () => null, conversationId, Clock);

        public Message Post(string type, object payload, string source, long? causation = null) =>
            Writer.Append(new NewMessage(type, JsonSerializer.Serialize(payload), source, causation));

        public JsonObject[] Updates()
        {
            lock (Pushes) return Pushes.Where(p => p["event"]!.GetValue<string>() == ConciergeService.UpdateEvent).ToArray();
        }

        public async ValueTask DisposeAsync()
        {
            _subscription?.Dispose();
            Writer.Dispose();
            await Bus.DisposeAsync();
            Db.Dispose();
        }
    }

    [Fact]
    public async Task WhatTheConciergeDispatchedIsFollowedUp_EachEventPostedOnce_AndTheWatchEndsWithTheDeliverable()
    {
        await using var rig = await Rig.StartAsync();
        rig.Store.Create("c1", "README for alpha", "claude", null);
        var said = await CallAsync(rig.Tools("c1"), "tell", new JsonObject { ["team"] = "alpha", ["instruction"] = "Add a README\nwith setup steps" });
        Assert.Contains("watches this deliverable", said);
        var watch = Assert.Single(rig.Store.ActiveWatches("c1"));
        Assert.Equal(("alpha", "Add a README", false), (watch.Team, watch.What, watch.FollowUp));
        var deliverable = watch.Deliverable!.Value;

        rig.Post(MessageTypes.Progress, new { text = "writing" }, "alpha/dev", deliverable);            // not something to report
        rig.Post(MessageTypes.NeedsDecision, new { question = "MIT or Apache?" }, "alpha/dev", deliverable);
        rig.Post(MessageTypes.Failed, new { reason = "unrelated" }, "beta/dev");                     // another team, not watched
        await rig.Service.TickAsync(Ct);
        rig.Post(MessageTypes.DeliverableCompleted, new { delivered = "README.md added" }, "alpha/dev", deliverable);
        await rig.Service.TickAsync(Ct);
        Assert.Single(rig.Store.ActiveWatches("c1"));                                                 // until the declaring run ends
        rig.Post(MessageTypes.Completed, new { runId = 9 }, "alpha/dev", deliverable);                  // no pull requests: nothing more said
        await rig.Service.TickAsync(Ct);
        await rig.Service.TickAsync(Ct);                                                              // nothing new: nothing posted

        // The Managers' runs on this bus never end, so nothing from them is reported (a failed one would be, from alpha/Manager).
        var all = rig.Store.Messages("c1").Where(m => m.Role == "update").ToList();
        Assert.All(all.Where(u => u.Kind == "failed"), u => Assert.StartsWith("**alpha** · Manager", u.Text));
        var updates = all.Where(u => u.Kind != "failed").ToList();
        Assert.Equal(["decision", "done"], updates.Select(u => u.Kind));
        Assert.Contains("**alpha** · dev needs your decision", updates[0].Text);
        Assert.Contains("MIT or Apache?", updates[0].Text);
        Assert.Equal("**alpha** finished: README.md added", updates[1].Text);
        Assert.Empty(rig.Store.ActiveWatches("c1"));                                                  // the deliverable is done
        Assert.Equal(all.Count, rig.Store.Get("c1")!.Unread);
        var pushes = rig.Updates();
        Assert.Equal(all.Count, pushes.Length);
        Assert.All(pushes, p => Assert.Equal("c1", p["data"]!["conversationId"]!.GetValue<string>()));
        Assert.Equal("update", pushes[^1]["data"]!["message"]!["role"]!.GetValue<string>());
        Assert.Equal("done", pushes[^1]["data"]!["message"]!["kind"]!.GetValue<string>());
        Assert.Equal(all.Count, pushes[^1]["data"]!["unread"]!.GetValue<int>());
        Assert.Empty(rig.Launched);                                                                   // no agent ran for any of it

        await rig.Service.DispatchAsync("concierge.read", new JsonObject { ["id"] = "c1" }, Ct);
        Assert.Equal(0, rig.Store.Get("c1")!.Unread);
    }

    [Fact]
    public async Task ATeamWatchWithFollowUpWakesTheConciergeToReviewWhatArrived()
    {
        await using var rig = await Rig.StartAsync();
        rig.Store.Create("c2", "Keep an eye on beta", "claude", null);
        rig.Post(MessageTypes.Failed, new { reason = "before the watch" }, "beta/dev");               // older: not reported
        var said = await CallAsync(rig.Tools("c2"), "watch", new JsonObject { ["team"] = "beta", ["what"] = "anything that breaks", ["follow_up"] = true, ["hours"] = 4 });
        Assert.Contains("for 4 hours", said);
        Assert.Contains("team beta: anything that breaks (you review each update)", await CallAsync(rig.Tools("c2"), "watch_list", []));

        rig.Post(MessageTypes.Failed, new { reason = "tests failed", failureClass = "timeout" }, "beta/dev");
        await rig.Service.TickAsync(Ct);   // posts the update and, with no settle time in this test, starts the review turn

        // The dev's failure wakes beta's Manager too, and its run fails here (no agent launcher in this test); that update
        // can land in the same tick, so pick the dev's.
        var update = Assert.Single(rig.Store.Messages("c2"), m => m.Role == "update" && m.Text.Contains("dev's run ended"));
        Assert.Equal("**beta** · dev's run ended (timeout): tests failed", update.Text);
        await Wait.UntilAsync(() => { lock (rig.Launched) return rig.Launched.Count == 1; }, "the review turn");
        var prompt = rig.Launched[0].Prompt!;
        Assert.Contains("**Update** (", prompt);
        Assert.Contains("tests failed", prompt);
        Assert.Contains("No message from the person this time", prompt);
        Assert.DoesNotContain("## The person now says", prompt);
        await Wait.UntilAsync(() => rig.Store.Messages("c2").Any(m => m.Role == "assistant"), "the review kept");
        Assert.Single(rig.Store.ActiveWatches("c2"));                                                  // a team watch goes on

        // The person can stop it; the Concierge cannot stop another conversation's watch.
        var id = rig.Store.ActiveWatches("c2")[0].Id;
        rig.Store.Create("c3", "Other", "claude", null);
        Assert.Contains("no watch", await CallAsync(rig.Tools("c3"), "unwatch", new JsonObject { ["id"] = id }));
        Assert.True((await rig.Service.DispatchAsync("concierge.unwatch", new JsonObject { ["id"] = "c2", ["watchId"] = id }, Ct))!["stopped"]!.GetValue<bool>());
        Assert.Empty(rig.Store.ActiveWatches("c2"));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(-5)]
    public async Task ClockSet_TheReviewTurnComesOnceTheUpdatesHaveSettled(int hours)
    {
        await using var rig = await Rig.StartAsync(followUpAfter: TimeSpan.FromMinutes(10));
        rig.Store.Create("c2", "Keep an eye on beta", "claude", null);
        await CallAsync(rig.Tools("c2"), "watch", new JsonObject { ["team"] = "beta", ["what"] = "anything that breaks", ["follow_up"] = true, ["hours"] = 48 });
        rig.Post(MessageTypes.Failed, new { reason = "tests failed", failureClass = "timeout" }, "beta/dev");
        await rig.Service.TickAsync(Ct);
        Assert.Equal(0, Launches(rig));

        rig.Clock.Now += TimeSpan.FromHours(hours);
        await rig.Service.TickAsync(Ct);
        await Task.Delay(300, Ct); // a turn begun too early would have launched by now
        Assert.Equal(0, Launches(rig));
        rig.Clock.Now += TimeSpan.FromMinutes(10);
        rig.Clock.Passed += TimeSpan.FromMinutes(10);
        await rig.Service.TickAsync(Ct);
        await Wait.UntilAsync(() => Launches(rig) == 1, "the review turn", TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task AWatchThatHearsNothingExpires_AndSaysSo()
    {
        await using var rig = await Rig.StartAsync();
        rig.Store.Create("c4", "Quiet", "claude", null);
        await CallAsync(rig.Tools("c4"), "watch", new JsonObject { ["team"] = "alpha", ["what"] = "the release", ["hours"] = 1 });
        await rig.Service.TickAsync(Ct);
        Assert.Single(rig.Store.ActiveWatches("c4"));
        rig.Clock.Now += TimeSpan.FromHours(2);
        await rig.Service.TickAsync(Ct);
        Assert.Empty(rig.Store.ActiveWatches("c4"));
        var update = Assert.Single(rig.Store.Messages("c4"), m => m.Role == "update");
        Assert.Equal("expired", update.Kind);
        Assert.Contains("the release", update.Text);
    }

    [Fact]
    public async Task TheConversationShowsItsWatches_AndThePersonCanTurnTheReviewOnOrOff()
    {
        await using var rig = await Rig.StartAsync();
        rig.Store.Create("c5", "Watches", "claude", null);
        await CallAsync(rig.Tools("c5"), "tell", new JsonObject { ["team"] = "alpha", ["instruction"] = "Ship it" });
        var c = (await rig.Service.DispatchAsync("concierge.get", new JsonObject { ["id"] = "c5" }, Ct))!;
        var w = Assert.Single(c["watches"]!.AsArray())!;
        Assert.Equal("Ship it", w["what"]!.GetValue<string>());
        Assert.False(w["followUp"]!.GetValue<bool>());
        var changed = await rig.Service.DispatchAsync("concierge.setWatch", new JsonObject { ["id"] = "c5", ["watchId"] = w["id"]!.GetValue<long>(), ["followUp"] = true }, Ct);
        Assert.True(changed!["followUp"]!.GetValue<bool>());
        var summary = Assert.Single((await rig.Service.DispatchAsync("concierge.list", null, Ct))!.AsArray())!;
        Assert.Equal(1, summary["watching"]!.GetValue<int>());
    }

    // ------------------------------------------------------------------ carrying on after a program's result

    private static Yawble.Core.Tasks.TaskWake Result(string conversation, string text, bool declined = false) =>
        new(1, $"{ConciergeService.Team}/{conversation}", 0, 0, text) { Declined = declined };

    /// <summary>The person writes in the chat at this computer (or over the Cloud Link), and that turn comes to its end.</summary>
    private static async Task<string> PersonSays(Rig rig, string text, bool atThisComputer = true)
    {
        JsonNode? sent;
        using (Yawble.Core.Provenance.Actor.Use(atThisComputer ? Yawble.Core.Provenance.Actor.Window : Yawble.Core.Provenance.Actor.CloudViewer("pat")))
            sent = await rig.Service.DispatchAsync("concierge.send", new JsonObject { ["text"] = text }, Ct);
        var id = sent!["id"]!.GetValue<string>();
        await TurnsOver(rig, id, 1);
        return id;
    }

    private static Task TurnsOver(Rig rig, string id, int turns) =>
        Wait.UntilAsync(() => rig.Store.Messages(id).Count(m => m.Role == "assistant") >= turns && TurnIsOver(rig, id), $"turn {turns} over");

    private static bool TurnIsOver(Rig rig, string id)
    {
        try
        {
            var state = rig.Service.DispatchAsync("concierge.get", new JsonObject { ["id"] = id }, Ct).GetAwaiter().GetResult();
            return state?["turn"] is null || state["turn"]!["state"]?.GetValue<string>() != "running";
        }
        catch (Yawble.Core.Ipc.RpcException) { return false; }
    }

    private static int Launches(Rig rig)
    {
        lock (rig.Launched) return rig.Launched.Count;
    }

    private static async Task<(string Text, bool IsError)> InTurn(LaunchRequest turn, string tool, JsonObject args) =>
        await ((ConciergeTools)turn.Tools!).CallToolAsync(tool, args, Ct);

    [Fact]
    public async Task AProgramsResult_GivesTheConciergeATurnThatMayAskForTheNextProgram()
    {
        await using var rig = await Rig.StartAsync();
        var id = await PersonSays(rig, "dry run, then deploy alpha");

        Assert.True(rig.Service.TryPostTaskUpdate(Result(id, "task dry-run: exit 0 after 12s"), "alpha"));
        await rig.Service.TickAsync(Ct);

        await Wait.UntilAsync(() => Launches(rig) == 2, "the turn after the result");
        var turn = rig.Launched[1];
        Assert.Contains("task dry-run: exit 0", turn.Prompt!);
        Assert.Contains("a program you asked for in this chat came to its end", turn.Prompt!);
        Assert.DoesNotContain("In this turn you cannot act", turn.Prompt!);
        var (run, _) = await InTurn(turn, ConciergeHostTasks.RunTool, new JsonObject { ["team"] = "alpha", ["task"] = "deploy", ["reason"] = "the next step" });
        Assert.DoesNotContain("this turn was not started by a message from the person", run);
        var (tell, tellError) = await InTurn(turn, "tell", new JsonObject { ["team"] = "alpha", ["instruction"] = "x" });
        Assert.True(tellError);
        Assert.Contains("this turn was not started by a message from the person", tell);
    }

    /// <summary>Ticks until the chat's turn number <paramref name="count"/> has started (a follow-up is due an instant after its Update is posted).</summary>
    private static Task TurnStarts(Rig rig, int count, string what) =>
        Wait.UntilAsync(() => { rig.Service.TickAsync(Ct).GetAwaiter().GetResult(); return Launches(rig) >= count; }, what);

    private static async Task Decided(Rig rig, ConciergeApprovals approvals, string id, string answer, bool isError, int updates)
    {
        approvals.Run = (_, _, _) => Task.FromResult((answer, isError));
        var request = approvals.Request(id, "git_pr_merge", new JsonObject { ["team"] = "alpha", ["pr"] = updates }, $"Merge pull request #{updates}", $"key{updates}", null, "alpha");
        approvals.Decide(request, approve: true, "pat");
        await Wait.UntilAsync(() => rig.Store.Messages(id).Count(m => m.Role == "update") == updates, $"outcome {updates} in the chat");
    }

    [Fact]
    public async Task WhenAPlanEndsWellAfterSomethingCostTime_TheConciergeGetsARetrospectiveTurn_Once()
    {
        await using var rig = await Rig.StartAsync();
        var id = await PersonSays(rig, "merge the two PRs of alpha");
        using var approvals = Requests(rig, "");

        // A failure: the turn after it carries on, and is no end to look back on.
        await Decided(rig, approvals, id, "failed: the merge was refused by a branch rule", isError: true, updates: 1);
        await TurnStarts(rig, 2, "the turn after the failure");
        await TurnsOver(rig, id, 2);
        await rig.Service.TickAsync(Ct);
        Assert.Equal(2, Launches(rig));

        // A success after it, and a turn that asks for nothing more: the plan ended, so the next turn is its retrospective.
        await Decided(rig, approvals, id, "ok: merged", isError: false, updates: 2);
        await TurnStarts(rig, 3, "the turn after the success");
        Assert.Contains("the person answered a request for approval you made", rig.Launched[2].Prompt!);
        await TurnsOver(rig, id, 3);
        await TurnStarts(rig, 4, "the retrospective");
        var retro = rig.Launched[3];
        Assert.Contains("Do its retrospective now", retro.Prompt!);
        Assert.Contains("skills_get concierge-retrospective", retro.Prompt!);

        // It keeps a lesson, and acts on nothing.
        var (kept, keptError) = await InTurn(retro, ConciergeTools.LessonsWriteTool, new JsonObject { ["text"] = "## Git and pull requests\n- Read the branch rules before asking to merge. (2026-11-29, alpha)" });
        Assert.False(keptError, kept);
        Assert.StartsWith("ok: lessons saved (version 1, 1 lessons)", kept);
        var (tell, tellError) = await InTurn(retro, "tell", new JsonObject { ["team"] = "alpha", ["instruction"] = "x" });
        Assert.True(tellError, tell);
        var (how, _) = await InTurn(retro, "skills_get", new JsonObject { ["name"] = "concierge-retrospective" });
        Assert.Contains("# The Concierge's retrospective", how);

        await TurnsOver(rig, id, 4);
        await rig.Service.TickAsync(Ct);
        await rig.Service.TickAsync(Ct);
        Assert.Equal(4, Launches(rig));

        // The lesson is in the next turn's prompt.
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window))
            await rig.Service.DispatchAsync("concierge.send", new JsonObject { ["id"] = id, ["text"] = "thanks" }, Ct);
        await TurnsOver(rig, id, 5);
        Assert.Contains("## Lessons from your earlier work", rig.Launched[4].Prompt!);
        Assert.Contains("Read the branch rules before asking to merge", rig.Launched[4].Prompt!);
    }

    [Fact]
    public async Task NotesPastTheirRoom_GetACompactionTurn_OncePerVersion_AndNotTwiceWithinSixHours()
    {
        await using var rig = await Rig.StartAsync();
        rig.Store.SetNotesLimit(32_000);
        var big = string.Join("\n", Enumerable.Range(1, 260).Select(i => $"- done {i}: {new string('x', 50)}")); // ~16,000
        rig.Store.SaveNotes(big, ConciergeStore.NotesWriterPerson);

        // The person's turn finds the notes too long for its prompt: the next turn, the app's own, compacts them.
        var id = await PersonSays(rig, "hello");
        Assert.Contains("only part of your notes", rig.Launched[0].Prompt!);
        await TurnStarts(rig, 2, "the compaction");
        var compaction = rig.Launched[1];
        Assert.Contains("compact them", compaction.Prompt!);
        Assert.Contains("skills_get concierge-compaction", compaction.Prompt!);
        var (how, _) = await InTurn(compaction, "skills_get", new JsonObject { ["name"] = "concierge-compaction" });
        Assert.Contains("# The Concierge's compaction", how);

        // It reads them whole, writes them shorter, and acts on nothing.
        var (read, _) = await InTurn(compaction, "notes_read", new JsonObject());
        Assert.Contains("- done 260:", read);
        var (written, writeError) = await InTurn(compaction, "notes_write", new JsonObject { ["text"] = "## Done recently\n- 260 items done (see the backlog).", ["compact"] = true });
        Assert.False(writeError, written);
        var (tell, tellError) = await InTurn(compaction, "tell", new JsonObject { ["team"] = "alpha", ["instruction"] = "x" });
        Assert.True(tellError, tell);
        await TurnsOver(rig, id, 2);
        await rig.Service.TickAsync(Ct);
        await rig.Service.TickAsync(Ct);
        Assert.Equal(2, Launches(rig));

        // Long again within six hours: no second compaction yet; after them, one.
        rig.Store.SaveNotes(big + "\n- one more", ConciergeStore.NotesWriterPerson);
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window))
            await rig.Service.DispatchAsync("concierge.send", new JsonObject { ["id"] = id, ["text"] = "and now?" }, Ct);
        await TurnsOver(rig, id, 3);
        await rig.Service.TickAsync(Ct);
        await rig.Service.TickAsync(Ct);
        Assert.Equal(3, Launches(rig));

        rig.Clock.Now += ConciergeService.CompactEvery + TimeSpan.FromMinutes(1);
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window))
            await rig.Service.DispatchAsync("concierge.send", new JsonObject { ["id"] = id, ["text"] = "later" }, Ct);
        await TurnsOver(rig, id, 4);
        await TurnStarts(rig, 5, "the second compaction");
        Assert.Contains("skills_get concierge-compaction", rig.Launched[4].Prompt!);
    }

    [Fact]
    public async Task ShortNotes_GetNoCompactionTurn()
    {
        await using var rig = await Rig.StartAsync();
        rig.Store.SaveNotes("- the person likes short answers", ConciergeStore.NotesWriterPerson);
        var id = await PersonSays(rig, "hello");
        await rig.Service.TickAsync(Ct);
        await rig.Service.TickAsync(Ct);
        Assert.Equal(1, Launches(rig));
        Assert.DoesNotContain("concierge-compaction and follow it", rig.Launched[0].Prompt!);
    }

    [Fact]
    public async Task APlanWhereNothingCostTime_HasNoRetrospective()
    {
        await using var rig = await Rig.StartAsync();
        var id = await PersonSays(rig, "merge PR 1 of alpha");
        using var approvals = Requests(rig, "");

        await Decided(rig, approvals, id, "ok: merged", isError: false, updates: 1);
        await TurnStarts(rig, 2, "the turn after the success");
        await TurnsOver(rig, id, 2);
        await rig.Service.TickAsync(Ct);
        await rig.Service.TickAsync(Ct);

        Assert.Equal(2, Launches(rig));
        Assert.DoesNotContain("## Lessons from your earlier work", rig.Launched[1].Prompt!);
    }

    [Fact]
    public async Task TheLessonsAreWrittenWhole_NeverOverAnEditNotSeen_AndATeamsOwnLessonsCanBeRead()
    {
        await using var rig = await Rig.StartAsync();
        await PersonSays(rig, "keep this lesson: check file modes before a deploy from Windows");
        var turn = rig.Launched[0];
        var skills = new Yawble.Core.Skills.SkillCatalog(rig.Db.ConnectionString);

        var (first, firstError) = await InTurn(turn, ConciergeTools.LessonsWriteTool, new JsonObject { ["text"] = "- Check file modes before a deploy from Windows." });
        Assert.False(firstError, first);

        var own = skills.ConciergeRetrosSkill()!;
        skills.Save(own.Name, own.Description, own.Roles, own.Body + "\n- The person's own line.", null);
        var (refused, refusedError) = await InTurn(turn, ConciergeTools.LessonsWriteTool, new JsonObject { ["text"] = "- Only mine." });
        Assert.True(refusedError);
        Assert.Contains("The text now:", refused);
        Assert.Contains("The person's own line.", refused);
        // The refusal showed the text as it is: a write that merges into it goes through.
        var (merged, mergedError) = await InTurn(turn, ConciergeTools.LessonsWriteTool, new JsonObject { ["text"] = own.Body + "\n- The person's own line.\n- Mine too." });
        Assert.False(mergedError, merged);
        Assert.Equal(3, skills.ConciergeLessons().Count);

        var (none, _) = await InTurn(turn, ConciergeTools.TeamLessonsTool, new JsonObject { ["team"] = "alpha" });
        Assert.Equal("alpha has kept no lessons yet.", none);
        var alpha = (await rig.Bus.TeamsAsync(Ct)).Single(t => t.Name == "alpha");
        skills.WriteTeamRetros(alpha.Id, "- Build before the e2e specs. (2026-11-29, deliverable 7)", "Manager", 7, null);
        var (theirs, _) = await InTurn(turn, ConciergeTools.TeamLessonsTool, new JsonObject { ["team"] = "alpha" });
        Assert.Contains("Build before the e2e specs", theirs);
    }

    /// <summary>The service's requests, with the approved call itself a stand-in that answers <paramref name="answer"/>.</summary>
    private static ConciergeApprovals Requests(Rig rig, string answer, bool isError = false)
    {
        var approvals = new ConciergeApprovals(new ConfirmationBook());
        rig.Service.Attach(approvals);
        approvals.Run = (_, _, _) => Task.FromResult((answer, isError));
        return approvals;
    }

    [Fact]
    public async Task AnApprovedAction_IsPostedInItsChat_AndTheConciergeGetsATurnToCarryOn()
    {
        await using var rig = await Rig.StartAsync();
        var id = await PersonSays(rig, "merge PR 3 of alpha, then pull and deploy");
        using var approvals = Requests(rig, "ok: merged pull request #3 into main");
        var request = approvals.Request(id, "git_pr_merge", new JsonObject { ["team"] = "alpha", ["pr"] = 3 }, "Merge pull request #3", "key", null, "alpha");

        approvals.Decide(request, approve: true, "pat");

        await Wait.UntilAsync(() => rig.Store.Messages(id).Any(m => m.Role == "update"), "the outcome in the chat");
        var update = rig.Store.Messages(id).Single(m => m.Role == "update");
        Assert.Contains("**alpha** · git_pr_merge: approved by the person in the app, and done", update.Text);
        Assert.Contains("merged pull request #3", update.Text);
        await TurnStarts(rig, 2, "the turn after the approval");
        var turn = rig.Launched[1];
        Assert.Contains("the person answered a request for approval you made", turn.Prompt!);
        var (run, _) = await InTurn(turn, ConciergeHostTasks.RunTool, new JsonObject { ["team"] = "alpha", ["task"] = "pull", ["reason"] = "the next step" });
        Assert.DoesNotContain("this turn was not started by a message from the person", run);
    }

    [Fact]
    public async Task DontApprove_IsOnlyPosted_AndARequestThatWaitsIsToldInThePrompt()
    {
        await using var rig = await Rig.StartAsync();
        var id = await PersonSays(rig, "merge PR 3 of alpha");
        using var approvals = Requests(rig, "ok: never run");
        var request = approvals.Request(id, "git_pr_merge", new JsonObject { ["team"] = "alpha", ["pr"] = 3 }, "Merge pull request #3", "key", null, "alpha");

        // While it waits, the person's next message tells the Concierge of it.
        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window))
            await rig.Service.DispatchAsync("concierge.send", new JsonObject { ["id"] = id, ["text"] = "what is waiting?" }, Ct);
        await TurnsOver(rig, id, 2);
        Assert.Contains("## Waiting for the person's click", rig.Launched[1].Prompt!);
        Assert.Contains($"git_pr_merge (request {request})", rig.Launched[1].Prompt!);

        approvals.Decide(request, approve: false, "pat");

        var update = rig.Store.Messages(id).Single(m => m.Role == "update");
        Assert.Contains("the person chose Don't approve; nothing was done", update.Text);
        await rig.Service.TickAsync(Ct);
        await rig.Service.TickAsync(Ct);
        Assert.Equal(2, Launches(rig));
    }

    [Fact]
    public async Task AnAnswerOfDontAllow_IsOnlyPosted()
    {
        await using var rig = await Rig.StartAsync();
        var id = await PersonSays(rig, "deploy alpha");

        Assert.True(rig.Service.TryPostTaskUpdate(Result(id, "The person declined your request to run task deploy (request 4).", declined: true), "alpha"));
        await rig.Service.TickAsync(Ct);
        await rig.Service.TickAsync(Ct);

        Assert.Single(rig.Store.Messages(id), m => m.Role == "update");
        Assert.Equal(1, Launches(rig));
    }

    [Fact]
    public async Task WhenThePersonWroteOverTheCloudLink_TheTurnAfterAResultOnlyReviews()
    {
        await using var rig = await Rig.StartAsync();
        var id = await PersonSays(rig, "how did the deploy go?", atThisComputer: false);

        Assert.True(rig.Service.TryPostTaskUpdate(Result(id, "task deploy: exit 0 after 40s"), "alpha"));
        await rig.Service.TickAsync(Ct);

        await Wait.UntilAsync(() => Launches(rig) == 2, "the review turn");
        var turn = rig.Launched[1];
        Assert.Contains("In this turn you cannot act", turn.Prompt!);
        var (run, runError) = await InTurn(turn, ConciergeHostTasks.RunTool, new JsonObject { ["team"] = "alpha", ["task"] = "deploy", ["reason"] = "again" });
        Assert.True(runError);
        Assert.Contains("this turn was not started by a message from the person", run);
    }

    [Fact]
    public async Task AfterManyTurnsInARowWithoutThePerson_AResultIsReviewedOnly_UntilTheyWriteAgain()
    {
        await using var rig = await Rig.StartAsync();
        var id = await PersonSays(rig, "run the whole release of alpha");

        for (var n = 1; n <= ConciergeService.MaxCarryOnTurns + 1; n++)
        {
            Assert.True(rig.Service.TryPostTaskUpdate(Result(id, $"task step-{n}: exit 0 after 1s"), "alpha"));
            await rig.Service.TickAsync(Ct);
            await Wait.UntilAsync(() => Launches(rig) == n + 1, $"turn after result {n}");
            await TurnsOver(rig, id, n + 1);
        }

        Assert.Contains("a program you asked for in this chat came to its end", rig.Launched[ConciergeService.MaxCarryOnTurns].Prompt!);
        Assert.Contains("In this turn you cannot act", rig.Launched[ConciergeService.MaxCarryOnTurns + 1].Prompt!);

        using (Yawble.Core.Provenance.Actor.Use(Yawble.Core.Provenance.Actor.Window))
            await rig.Service.DispatchAsync("concierge.send", new JsonObject { ["id"] = id, ["text"] = "carry on" }, Ct);
        var turns = ConciergeService.MaxCarryOnTurns + 3;
        await TurnsOver(rig, id, turns);
        Assert.True(rig.Service.TryPostTaskUpdate(Result(id, "task step-last: exit 0 after 1s"), "alpha"));
        await rig.Service.TickAsync(Ct);
        await Wait.UntilAsync(() => Launches(rig) == turns + 1, "the turn after the person wrote again");
        Assert.Contains("a program you asked for in this chat came to its end", rig.Launched[turns].Prompt!);
    }

    // ------------------------------------------------------------------ the pull requests after a deliverable's push

    /// <summary>A run's end as the bus records it, with the pull requests the app left after its push (Teams.TeamRepoRunner).</summary>
    private static object RunEndWith(params object[] pullRequests) => new
    {
        runId = 9,
        run = new Dictionary<string, object?>
        {
            [Yawble.Core.Teams.TeamRepoRunner.PushDetail] = new { result = "Pushed" },
            [Yawble.Core.Teams.TeamRepoRunner.PullRequestsDetail] = pullRequests,
        },
    };

    private static object Pr(string repo, string state, string? url = null, string? reason = null, string? push = null) =>
        new { repo, head = "team/alpha", @base = "main", state, url, reason, push };

    private static Message Ended(string type, object payload, long correlation = 40) =>
        new(41, type, JsonSerializer.Serialize(payload), "alpha/Manager", correlation, 40, 1, DateTimeOffset.UtcNow);

    [Fact]
    public void ARepositorySetToNever_SaysNoPr_AndWhereTheWorkLanded_NamingAnyButMain()
    {
        var direct = Yawble.Core.Teams.DeliverablePullRequest.Direct;
        Assert.Equal(("done", "**djl**'s deliverable #40: no PR (set to never): only on team/djl, master not updated"), ConciergeWatcher.Describe(
            Ended(MessageTypes.Completed, RunEndWith(Pr("main", direct, reason: "only on team/djl, master not updated"))), "djl", declaringEnd: true));

        var mixed = ConciergeWatcher.Describe(Ended(MessageTypes.Completed, RunEndWith(
            Pr("main", direct, reason: "merged into master at 1a2b3c4, origin/master has it"),
            Pr("site", direct, reason: "merged into main at 5d6e7f8, but origin/main does not have it (not pushed)"),
            Pr("docs", Yawble.Core.Teams.DeliverablePullRequest.Opened, url: "https://github.com/o/docs/pull/4"))), "djl", declaringEnd: true);
        Assert.Equal(("done", "**djl**'s deliverable #40: no PR (set to never): merged into master at 1a2b3c4, origin/master has it; " +
                              "site: no PR (set to never): merged into main at 5d6e7f8, but origin/main does not have it (not pushed); " +
                              "docs: PR opened: https://github.com/o/docs/pull/4"), mixed);
    }

    [Fact]
    public void TheDeclaringRunsEnd_SaysThePullRequestPerRepository_NamingAnyButMain()
    {
        var opened = ConciergeWatcher.Describe(Ended(MessageTypes.Completed, RunEndWith(
            Pr("main", Yawble.Core.Teams.DeliverablePullRequest.Opened, url: "https://github.com/o/app/pull/7"),
            Pr("site", Yawble.Core.Teams.DeliverablePullRequest.Existing, url: "https://github.com/o/site/pull/3"),
            Pr("docs", Yawble.Core.Teams.DeliverablePullRequest.None, reason: "team/alpha is not on docs's origin (the push did not go: timeout), so no pull request was opened",
                push: Yawble.Core.Teams.DeliverablePullRequest.PushFailed))), "alpha", declaringEnd: true);
        Assert.Equal(("done", "**alpha**'s deliverable #40: PR opened: https://github.com/o/app/pull/7; site: PR already open: https://github.com/o/site/pull/3; " +
                              "docs: push failed, no PR: team/alpha is not on docs's origin (the push did not go: timeout), so no pull request was opened"), opened);

        Assert.Equal(("done", "**alpha**'s deliverable #40: PR already open: https://github.com/o/app/pull/2"), ConciergeWatcher.Describe(Ended(MessageTypes.Completed,
            RunEndWith(Pr("main", Yawble.Core.Teams.DeliverablePullRequest.Existing, url: "https://github.com/o/app/pull/2"))), "alpha", declaringEnd: true));
        Assert.Equal(("done", "**alpha**'s deliverable #40: branch pushed, no PR yet: the pull request could not be opened: gh: not logged in"), ConciergeWatcher.Describe(
            Ended(MessageTypes.Completed, RunEndWith(Pr("main", Yawble.Core.Teams.DeliverablePullRequest.None, reason: "the pull request could not be opened: gh: not logged in",
                push: Yawble.Core.Teams.DeliverablePullRequest.Pushed))),
            "alpha", declaringEnd: true));

        // No rows (no team repository): nothing is said about a pull request; nor for any other run's end.
        Assert.Null(ConciergeWatcher.Describe(Ended(MessageTypes.Completed, RunEndWith()), "alpha", declaringEnd: true));
        Assert.Null(ConciergeWatcher.Describe(Ended(MessageTypes.Completed, new { runId = 9 }), "alpha", declaringEnd: true));
        Assert.Null(ConciergeWatcher.Describe(Ended(MessageTypes.Completed, RunEndWith(Pr("main", "opened", url: "https://x/pull/1"))), "alpha"));

        // A declaring run that failed after its push says both.
        var failed = ConciergeWatcher.Describe(Ended(MessageTypes.Failed, new
        {
            reason = "wall-clock timeout.", failureClass = FailureClasses.Timeout,
            run = new Dictionary<string, object?> { [Yawble.Core.Teams.TeamRepoRunner.PullRequestsDetail] = new[] { Pr("main", "opened", url: "https://x/pull/1") } },
        }), "alpha", declaringEnd: true);
        Assert.Equal(("failed", "**alpha** · Manager's run ended (timeout): wall-clock timeout. PR opened: https://x/pull/1"), failed);
    }

    [Fact]
    public async Task ADeliverablesWatch_StaysOpenUntilTheRunThatDeclaredItEnds_ThenPostsItsPullRequestAndEnds()
    {
        await using var rig = await Rig.StartAsync();
        rig.Store.Create("c6", "Ship alpha", "claude", null);
        await CallAsync(rig.Tools("c6"), "tell", new JsonObject { ["team"] = "alpha", ["instruction"] = "Ship the login page" });
        var deliverable = rig.Store.ActiveWatches("c6")[0].Deliverable!.Value;
        await rig.Service.TickAsync(Ct);   // the first poll since the start (no run here is going: a declaration before it with no end would be a lost end)

        rig.Post(MessageTypes.Completed, RunEndWith(Pr("main", "opened", url: "https://x/pull/0")), "alpha/dev", deliverable);   // before any declaration: not the one
        rig.Post(MessageTypes.DeliverableCompleted, new { delivered = "login page shipped" }, "alpha/dev", deliverable);
        await rig.Service.TickAsync(Ct);
        Assert.Single(rig.Store.ActiveWatches("c6"));

        // Another member's run ending in the deliverable is not the declaring run; the declaring run's end is, read in a later poll.
        rig.Post(MessageTypes.Completed, RunEndWith(Pr("main", "opened", url: "https://x/pull/5")), "alpha/tester", deliverable);
        await rig.Service.TickAsync(Ct);
        Assert.Single(rig.Store.ActiveWatches("c6"));
        rig.Post(MessageTypes.Completed, RunEndWith(
            Pr("main", Yawble.Core.Teams.DeliverablePullRequest.Opened, url: "https://github.com/o/app/pull/8"),
            Pr("site", Yawble.Core.Teams.DeliverablePullRequest.None, reason: "team/alpha adds nothing to main on site's origin, so no pull request was opened",
                push: Yawble.Core.Teams.DeliverablePullRequest.NotPushed)), "alpha/dev", deliverable);
        rig.Post(MessageTypes.Completed, RunEndWith(Pr("main", "opened", url: "https://x/pull/9")), "alpha/dev", deliverable);   // after the watch ended
        await rig.Service.TickAsync(Ct);
        await rig.Service.TickAsync(Ct);

        Assert.Empty(rig.Store.ActiveWatches("c6"));
        var updates = rig.Store.Messages("c6").Where(m => m.Role == "update" && m.Kind == "done").Select(m => m.Text).ToList();
        Assert.Equal(["**alpha** finished: login page shipped",
            $"**alpha**'s deliverable #{deliverable}: PR opened: https://github.com/o/app/pull/8; " +
            "site: branch not pushed, no PR: team/alpha adds nothing to main on site's origin, so no pull request was opened"], updates);
    }

    [Fact]
    public void NoPullRequest_SaysWhatBecameOfThePush_AsTheAppRecordedIt_NeverPushedUnlessItWas()
    {
        string Said(string? push) => ConciergeWatcher.Describe(Ended(MessageTypes.Completed, RunEndWith(
            Pr("main", Yawble.Core.Teams.DeliverablePullRequest.None, reason: "why", push: push))), "alpha", declaringEnd: true)!.Value.Text;
        Assert.Equal("**alpha**'s deliverable #40: branch pushed, no PR yet: why", Said(Yawble.Core.Teams.DeliverablePullRequest.Pushed));
        Assert.Equal("**alpha**'s deliverable #40: not pushed (no origin), no PR: why", Said(Yawble.Core.Teams.DeliverablePullRequest.NoOrigin));
        Assert.Equal("**alpha**'s deliverable #40: not pushed (pushing is off), no PR: why", Said(Yawble.Core.Teams.DeliverablePullRequest.PushOff));
        Assert.Equal("**alpha**'s deliverable #40: push failed, no PR: why", Said(Yawble.Core.Teams.DeliverablePullRequest.PushFailed));
        Assert.Equal("**alpha**'s deliverable #40: branch not pushed, no PR: why", Said(Yawble.Core.Teams.DeliverablePullRequest.NotPushed));
        // A run end from before the push was recorded (or one git could not read) never claims a push.
        Assert.Equal("**alpha**'s deliverable #40: no PR: why", Said(null));
        Assert.Equal("**alpha**'s deliverable #40: no PR: why", Said("something new"));
        // The push outcome changes nothing for an opened, existing or never row.
        Assert.Equal("**alpha**'s deliverable #40: PR opened: https://x/pull/1", ConciergeWatcher.Describe(Ended(MessageTypes.Completed, RunEndWith(
            Pr("main", Yawble.Core.Teams.DeliverablePullRequest.Opened, url: "https://x/pull/1", push: Yawble.Core.Teams.DeliverablePullRequest.PushFailed))),
            "alpha", declaringEnd: true)!.Value.Text);
    }

    [Fact]
    public async Task ADeclaringRunWhoseEndNeverCame_EndsItsWatchAtTheNextStart_WithOneUpdate()
    {
        await using var rig = await Rig.StartAsync();
        rig.Store.Create("c8", "Ship alpha", "claude", null);
        await CallAsync(rig.Tools("c8"), "tell", new JsonObject { ["team"] = "alpha", ["instruction"] = "Ship the docs" });
        var deliverable = rig.Store.ActiveWatches("c8")[0].Deliverable!.Value;
        var before = new ConciergeWatcher(rig.Store, rig.Bus, rig.Clock, (_, _) => Task.FromResult(true));
        await before.PollAsync(Ct);                                                                   // the process that started the run
        rig.Post(MessageTypes.DeliverableCompleted, new { delivered = "docs shipped" }, "alpha/dev", deliverable);
        await before.PollAsync(Ct);
        Assert.Single(rig.Store.ActiveWatches("c8"));                                                // its run end has not come yet
        // The app closed during the declaring run: no end was ever posted. The next start finds no run of alpha/dev going.
        var asked = new List<string>();
        var next = new ConciergeWatcher(rig.Store, rig.Bus, rig.Clock, (who, _) => { asked.Add(who); return Task.FromResult(false); });
        var hits = await next.PollAsync(Ct);
        Assert.Equal(["alpha/dev"], asked);
        var hit = Assert.Single(hits, h => h.Message.Kind != "failed");                              // the Manager's run fails to start here: not this
        Assert.Equal(("c8", "done"), (hit.ConversationId, hit.Message.Kind));
        Assert.Equal($"**alpha**'s deliverable #{deliverable} is finished, but the run that declared it never reported its end " +
                     "(the app closed during it?), so its pull request is not known.", hit.Message.Text);
        Assert.Empty(rig.Store.ActiveWatches("c8"));
        Assert.Empty(await next.PollAsync(Ct));                                                       // posted once
        Assert.Empty(await new ConciergeWatcher(rig.Store, rig.Bus, rig.Clock, (_, _) => Task.FromResult(false)).PollAsync(Ct)); // and once across starts
        rig.Post(MessageTypes.Completed, RunEndWith(Pr("main", "opened", url: "https://x/pull/1")), "alpha/dev", deliverable);   // a late end: the watch is over
        Assert.Empty(await next.PollAsync(Ct));
        Assert.Equal(2, rig.Store.Messages("c8").Count(m => m.Role == "update" && m.Kind == "done"));
    }

    [Fact]
    public async Task ADeclaringRunStillGoingAtTheStart_KeepsItsWatch_UntilItsEnd()
    {
        await using var rig = await Rig.StartAsync();
        rig.Store.Create("c9", "Ship alpha", "claude", null);
        await CallAsync(rig.Tools("c9"), "tell", new JsonObject { ["team"] = "alpha", ["instruction"] = "Ship the site" });
        var deliverable = rig.Store.ActiveWatches("c9")[0].Deliverable!.Value;
        rig.Post(MessageTypes.DeliverableCompleted, new { delivered = "site shipped" }, "alpha/dev", deliverable);
        var watcher = new ConciergeWatcher(rig.Store, rig.Bus, rig.Clock, (who, _) => Task.FromResult(who == "alpha/dev"));
        await watcher.PollAsync(Ct);
        Assert.Single(rig.Store.ActiveWatches("c9"));                                                // its end will come
        Assert.Single(rig.Store.Messages("c9"), m => m.Role == "update" && m.Kind == "done");          // only the declaration
        rig.Post(MessageTypes.Completed, RunEndWith(Pr("main", "opened", url: "https://x/pull/2")), "alpha/dev", deliverable);
        await watcher.PollAsync(Ct);
        Assert.Empty(rig.Store.ActiveWatches("c9"));
        Assert.Equal(["**alpha** finished: site shipped", $"**alpha**'s deliverable #{deliverable}: PR opened: https://x/pull/2"],
            rig.Store.Messages("c9").Where(m => m.Role == "update" && m.Kind == "done").Select(m => m.Text));
    }

    [Fact]
    public async Task ADeliverableTheAppDeclaredItself_EndsItsWatchAtOnce()
    {
        await using var rig = await Rig.StartAsync();
        rig.Store.Create("c7", "Nightly", "claude", null);
        await CallAsync(rig.Tools("c7"), "tell", new JsonObject { ["team"] = "alpha", ["instruction"] = "Nightly check" });
        var deliverable = rig.Store.ActiveWatches("c7")[0].Deliverable!.Value;
        rig.Post(MessageTypes.DeliverableCompleted, new { delivered = "quiet run", declaredByPlatform = true }, MessageTypes.HostSource, deliverable);
        await rig.Service.TickAsync(Ct);
        Assert.Empty(rig.Store.ActiveWatches("c7"));
        Assert.Single(rig.Store.Messages("c7"), m => m.Role == "update" && m.Kind == "done");
    }

    private static async Task<string> CallAsync(ConciergeTools tools, string name, JsonObject args)
    {
        var reply = await tools.HandleAsync(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = name, ["arguments"] = args },
        }.ToJsonString()), Ct);
        return JsonNode.Parse(reply.Json!)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
    }
}
