using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Provenance;
using Yawble.Core.Teams;
using Xunit;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// The limits on what an agent sends through its bus tools (<see cref="BusLimits"/>): text sizes, the member's write
/// rate, the audit line for a member refused again and again, and the one for a documents folder over its limits.
/// The clock is a fake one; the runs are held open by a scripted runner while the test calls the tools.
/// </summary>
public class BusLimitsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = new(2026, 11, 17, 9, 0, 0, TimeSpan.Zero);

    /// <summary>Team Alpha (Manager, Ada) with both runs started and held open until the rig is disposed.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<string, RunContext> _runs = new(StringComparer.OrdinalIgnoreCase);

        public TempDb Db { get; } = new();
        public DeliverableExpiryTests.ManualClock Clock { get; } = new(Start);
        public BusEngine Engine { get; private set; } = null!;
        public AuditLog Audit { get; private set; } = null!;
        public RunContext Manager => _runs["Alpha/Manager"];
        public RunContext Ada => _runs["Alpha/Ada"];

        public static async Task<Rig> StartAsync(bool repos = false)
        {
            var rig = new Rig();
            var runner = new ScriptedRunner
            {
                Default = async (run, ct) =>
                {
                    rig._runs[run.Member.Qualified] = run;
                    await rig._release.Task.WaitAsync(ct);
                    return RunResult.Ok;
                },
            };
            rig.Audit = new AuditLog(rig.Db.ConnectionString, rig.Clock);
            rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString, rig.Clock), runner, new BusOptions
            {
                SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, Retros = false,
                Repos = repos ? new TeamRepos(rig.Db.Dir, rig.Db.ConnectionString) : null,
            })
            {
                Audit = rig.Audit,
            };
            rig.Engine.Board = new BoardService(new BoardStore(rig.Db.ConnectionString), rig.Engine);
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
            await rig.Engine.StartAsync(Ct);
            await rig.Engine.PersonTellAsync("Alpha", "Manager", "build the form", ct: Ct);
            await Wait.UntilAsync(() => rig._runs.ContainsKey("Alpha/Manager"), "the Manager's run");
            Assert.False((await Call(rig.Manager, "tell", new { member = "Ada", instruction = "write the form" })).Error);
            await Wait.UntilAsync(() => rig._runs.ContainsKey("Alpha/Ada"), "Ada's run");
            return rig;
        }

        public int Messages()
        {
            using var store = Db.OpenStore();
            return store.AllMessages().Count;
        }

        public IReadOnlyList<AuditLog.Row> AuditRows(string method) => [.. Audit.Recent(1000).Where(r => r.Method == method)];

        public async ValueTask DisposeAsync()
        {
            _release.TrySetResult();
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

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

    private static string Chars(int n) => new('x', n);

    // ------------------------------------------------------------------ text sizes

    [Fact]
    public async Task AMessageAtItsLimitIsStored_AndOneCharacterOverIsRefusedWithTheNumbers_AndStoresNothing()
    {
        await using var rig = await Rig.StartAsync();

        var before = rig.Messages();
        Assert.False((await Call(rig.Manager, "tell", new { member = "Ada", instruction = Chars(BusLimits.InstructionChars) })).Error);
        Assert.False((await Call(rig.Ada, "progress", new { status = Chars(BusLimits.StatusChars) })).Error);
        Assert.Equal(before + 2, rig.Messages());
        using (var store = rig.Db.OpenStore())
            Assert.Contains(store.AllMessages(), m => m.Type == MessageTypes.Progress && Payload.Field(m, "status")?.Length == BusLimits.StatusChars);

        before = rig.Messages();
        var tell = await Call(rig.Manager, "tell", new { member = "Ada", instruction = Chars(BusLimits.InstructionChars + 1) });
        Assert.True(tell.Error);
        Assert.StartsWith("refused (too_long): tell's instruction is 50,001 characters; the limit is 50,000. Nothing was stored.", tell.Text);
        Assert.Contains("Shorten it, or write the long part to a file in the team's documents folder", tell.Text);

        var progress = await Call(rig.Ada, "progress", new { status = Chars(BusLimits.StatusChars + 1) });
        Assert.True(progress.Error);
        Assert.Contains("progress's status is 4,001 characters; the limit is 4,000", progress.Text);

        foreach (var (tool, args, sent, limit) in new (string, object, string, string)[]
                 {
                     ("handback", new { delivered = Chars(BusLimits.ReportChars + 1) }, "50,001", "50,000"),
                     ("blocked", new { reason = Chars(BusLimits.ReportChars + 1) }, "50,001", "50,000"),
                     ("needs_decision", new { summary = "Which one?", details = Chars(BusLimits.DecisionTextChars + 1) }, "20,001", "20,000"),
                     ("wake_me", new { minutes = 5, note = Chars(BusLimits.WakeNoteChars + 1) }, "5,001", "5,000"),
                 })
        {
            var refused = await Call(rig.Ada, tool, args);
            Assert.True(refused.Error, tool);
            Assert.Contains($"is {sent} characters; the limit is {limit}", refused.Text);
        }
        var complete = await Call(rig.Manager, "deliverable_complete", new { delivered = Chars(BusLimits.ReportChars + 1) });
        Assert.Contains("deliverable_complete's delivered is 50,001 characters; the limit is 50,000", complete.Text);
        Assert.Equal(before, rig.Messages());

        // A refused call is an ordinary tool error: the same run goes on and its next call is taken.
        Assert.False((await Call(rig.Ada, "progress", new { status = "writing the form" })).Error);
    }

    [Fact]
    public async Task BoardAndBacklogTextsAreBounded_AndARefusedOneAddsNoCardNoCommentAndNoItem()
    {
        await using var rig = await Rig.StartAsync();
        var board = new BoardStore(rig.Db.ConnectionString);
        var planned = await Call(rig.Manager, "board", new { action = "plan", title = "Login form", body = Chars(BusLimits.CardBodyChars) });
        Assert.False(planned.Error, planned.Text);
        var card = long.Parse(System.Text.RegularExpressions.Regex.Match(planned.Text, @"card (?:[A-Z0-9]+-)?(\d+)").Groups[1].Value);
        var (cards, trail, items) = (board.Cards("Alpha").Count, board.Trail(card).Count, board.Items().Count);

        var plan = await Call(rig.Manager, "board", new { action = "plan", title = "Sign-up form", body = Chars(BusLimits.CardBodyChars + 1) });
        Assert.True(plan.Error);
        Assert.Contains("board's body is 50,001 characters; the limit is 50,000", plan.Text);
        var comment = await Call(rig.Ada, "board", new { action = "comment", card, text = Chars(BusLimits.CardCommentChars + 1) });
        Assert.True(comment.Error);
        Assert.Contains("board's text is 20,001 characters; the limit is 20,000", comment.Text);
        var add = await Call(rig.Manager, "backlog", new { action = "add", title = "Follow-up", body = Chars(BusLimits.BacklogBodyChars + 1), type = "Fix" });
        Assert.True(add.Error);
        Assert.Contains("backlog's body is 100,001 characters; the limit is 100,000", add.Text);
        var title = await Call(rig.Manager, "backlog", new { action = "add", title = Chars(BusLimits.TitleChars + 1), type = "Fix" });
        Assert.Contains("backlog's title is 501 characters; the limit is 500", title.Text);

        Assert.Equal((cards, trail, items), (board.Cards("Alpha").Count, board.Trail(card).Count, board.Items().Count));
        Assert.False((await Call(rig.Ada, "board", new { action = "comment", card, text = Chars(BusLimits.CardCommentChars) })).Error);
        Assert.False((await Call(rig.Manager, "backlog", new { action = "add", title = "Follow-up", body = Chars(BusLimits.BacklogBodyChars), type = "Fix" })).Error);
    }

    [Fact]
    public void AnIntegrationToolsArgumentsAreBoundedAsAWhole_AndWritesAreToldFromReads()
    {
        var small = new JsonObject { ["args"] = new JsonArray("pr", "list") };
        Assert.Null(BusLimits.TooLong("gh", small, integration: true));
        var large = new JsonObject { ["body"] = Chars(BusLimits.IntegrationArgumentsChars) };
        var refused = BusLimits.TooLong("gh", large, integration: true);
        Assert.NotNull(refused);
        Assert.Equal("too_long", refused.Code);
        Assert.Contains($"gh's arguments are {large.ToJsonString().Length:N0} characters; the limit is 100,000. Nothing ran.", refused.Message);

        // A list and an object are measured as the JSON the agent sent.
        var options = new JsonObject { ["summary"] = "Which one?", ["options"] = new JsonArray(new JsonObject { ["label"] = "Yes", ["reply"] = Chars(BusLimits.DecisionOptionsChars) }) };
        Assert.Contains("needs_decision's options is", BusLimits.TooLong("needs_decision", options, integration: false)!.Message);

        foreach (var write in new[] { "tell", "progress", "handback", "blocked", "needs_decision", "deliverable_complete", "hire", "wake_me", "request_host", "request_tool",
                     "request_folder", "team_retros_write", "team_lessons_topic_write", "script_run", "script_propose" })
            Assert.True(BusLimits.IsWrite(write, [], integration: false), write);
        foreach (var read in new[] { "status", "hiring", "skills_get", "skills_list", "deliverable_show", "deliverable_digest", "repo", "scripts_list", "script_result", "lease", "board", "backlog" })
            Assert.False(BusLimits.IsWrite(read, [], integration: false), read);
        foreach (var action in new[] { "plan", "edit", "move", "comment" })
            Assert.True(BusLimits.IsWrite("board", new JsonObject { ["action"] = action }, integration: false), action);
        Assert.False(BusLimits.IsWrite("board", new JsonObject { ["action"] = "show" }, integration: false));
        Assert.True(BusLimits.IsWrite("backlog", new JsonObject { ["action"] = "add" }, integration: false));
        Assert.False(BusLimits.IsWrite("backlog", new JsonObject { ["action"] = "show" }, integration: false));
        Assert.True(BusLimits.IsWrite("gh", [], integration: true));
        Assert.False(BusLimits.IsWrite("cli_commands", [], integration: true));
    }

    // ------------------------------------------------------------------ write rate

    [Fact]
    public async Task AMembersWritesAreTakenUpToTheLimit_RefusedAfterIt_AndTakenAgainOnceTheWindowHasPassed()
    {
        await using var rig = await Rig.StartAsync();

        for (var i = 0; i < BusLimits.WritesPerShortWindow - 1; i++)
            Assert.False((await Call(rig.Ada, "progress", new { status = $"step {i}" })).Error, $"write {i}");
        // Reads are never counted, however many; nor is a call refused for its size.
        for (var i = 0; i < BusLimits.WritesPerShortWindow * 2; i++)
            Assert.False((await Call(rig.Ada, i % 2 == 0 ? "skills_list" : "board", new { })).Error, $"read {i}");
        Assert.True((await Call(rig.Ada, "progress", new { status = Chars(BusLimits.StatusChars + 1) })).Error);
        Assert.False((await Call(rig.Ada, "progress", new { status = "the last one in this minute" })).Error);

        var before = rig.Messages();
        var refused = await Call(rig.Ada, "progress", new { status = "one too many" });
        Assert.True(refused.Error);
        Assert.StartsWith("refused (too_fast): the bus write rate limit is reached: you made 200 bus writes in the last minute; the limit is 200 a minute and 600 in 10 minutes. Nothing was stored.", refused.Text);
        Assert.Contains("Slow down", refused.Text);
        Assert.Contains("end your turn", refused.Text);
        Assert.Contains("in about 60 seconds", refused.Text);
        Assert.True((await Call(rig.Ada, "blocked", new { reason = "still too fast" })).Error);
        Assert.Equal(before, rig.Messages());
        // A read is answered all the same, and another member is counted apart.
        Assert.False((await Call(rig.Ada, "status", new { })).Error);
        Assert.False((await Call(rig.Manager, "progress", new { status = "planning" })).Error);

        rig.Clock.Advance(BusLimits.ShortWindow - TimeSpan.FromSeconds(1));
        Assert.True((await Call(rig.Ada, "progress", new { status = "a second early" })).Error);
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False((await Call(rig.Ada, "progress", new { status = "the minute has passed" })).Error);
    }

    [Fact]
    public async Task TheLongerWindowHoldsAMemberThatStaysUnderTheShortOne()
    {
        await using var rig = await Rig.StartAsync();

        // 200 writes a minute for three minutes: each minute is within the short limit, the third fills the long one.
        for (var minute = 0; minute < 3; minute++)
        {
            for (var i = 0; i < BusLimits.WritesPerShortWindow; i++)
                Assert.False((await Call(rig.Ada, "progress", new { status = $"minute {minute} step {i}" })).Error, $"minute {minute} write {i}");
            rig.Clock.Advance(BusLimits.ShortWindow);
        }
        var refused = await Call(rig.Ada, "progress", new { status = "write 601" });
        Assert.True(refused.Error);
        Assert.Contains("you made 600 bus writes in the last 10 minutes; the limit is 200 a minute and 600 in 10 minutes", refused.Text);
        Assert.Contains("in about 420 seconds", refused.Text);

        rig.Clock.Advance(TimeSpan.FromSeconds(419));
        Assert.True((await Call(rig.Ada, "progress", new { status = "a second early" })).Error);
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.False((await Call(rig.Ada, "progress", new { status = "the first minute's writes have left the window" })).Error);
    }

    [Fact]
    public async Task AMemberRefusedThreeTimesInOneRunGetsOneAuditLine()
    {
        await using var rig = await Rig.StartAsync();
        for (var i = 0; i < BusLimits.WritesPerShortWindow; i++)
            Assert.False((await Call(rig.Ada, "progress", new { status = $"step {i}" })).Error);

        for (var i = 0; i < BusLimits.RateRefusalsBeforeAudit - 1; i++)
            Assert.True((await Call(rig.Ada, "progress", new { status = "again" })).Error);
        Assert.Empty(rig.AuditRows(BusLimits.RateAuditMethod));

        for (var i = 0; i < 10; i++)
            Assert.True((await Call(rig.Ada, "progress", new { status = "and again" })).Error);
        var row = Assert.Single(rig.AuditRows(BusLimits.RateAuditMethod));
        Assert.Equal(Actor.Agent, row.Via);
        Assert.Equal("Alpha/Ada", row.User);
        Assert.Contains("member=Alpha/Ada", row.Target);
        Assert.Equal("Alpha/Ada", AuditLog.WhoOf(row.Target, row.Method, null, null));
        Assert.Contains($"3 times in run {rig.Ada.RunId}", row.Outcome);
        Assert.Contains("200 writes a minute and 600 in 10 minutes", row.Outcome);
    }

    // ------------------------------------------------------------------ who is not limited

    [Fact]
    public async Task ThePersonAndTheConciergeAreNotLimited()
    {
        await using var rig = await Rig.StartAsync();
        var before = rig.Messages();
        var many = BusLimits.WritesPerShortWindow + 20;

        using (Actor.Use(Actor.Window))
        {
            await rig.Engine.PersonTellAsync("Alpha", "Manager", Chars(BusLimits.InstructionChars * 2), ct: Ct);
            for (var i = 0; i < many; i++) await rig.Engine.PersonTellAsync("Alpha", "Manager", $"note {i}", ct: Ct);
        }
        using (Actor.Use(new Actor(Actor.Concierge, Actor.LocalUser)))
        {
            await rig.Engine.PersonTellAsync("Alpha", "Manager", Chars(BusLimits.InstructionChars * 2), ct: Ct);
            for (var i = 0; i < many; i++) await rig.Engine.PersonTellAsync("Alpha", "Manager", $"concierge note {i}", ct: Ct);
        }

        Assert.Equal(before + 2 * (many + 1), rig.Messages());
        using var store = rig.Db.OpenStore();
        Assert.Equal(2, store.AllMessages().Count(m => Payload.Field(m, "text")?.Length == BusLimits.InstructionChars * 2));
        Assert.Empty(rig.AuditRows(BusLimits.RateAuditMethod));
    }

    // ------------------------------------------------------------------ the documents folder

    [Fact]
    public async Task ADocumentsFolderOverItsLimitsGetsOneAuditLine_AndAnotherOnlyAfterItWasUnderThemAgain()
    {
        await using var rig = await Rig.StartAsync(repos: true);
        var documents = Path.Combine(rig.Engine.Repos!.TeamRoot("Alpha"), TeamDocuments.Folder);
        Directory.CreateDirectory(documents);
        File.WriteAllText(Path.Combine(documents, "report.md"), "# Report");

        rig.Clock.Advance(BusLimits.DocumentsCheckEvery);
        Assert.False((await Call(rig.Ada, "progress", new { status = "wrote the report" })).Error);
        Assert.Empty(rig.AuditRows(BusLimits.DocumentsAuditMethod));

        // One file over the per-file limit (its length is set, nothing is written into it).
        var large = Path.Combine(documents, "dump.bin");
        using (var f = File.Create(large)) f.SetLength(BusLimits.DocumentFileBytes + 1);
        // The folder is measured at most once a minute: a write in the same minute does not look again.
        Assert.False((await Call(rig.Ada, "progress", new { status = "same minute" })).Error);
        Assert.Empty(rig.AuditRows(BusLimits.DocumentsAuditMethod));

        for (var i = 0; i < 3; i++)
        {
            rig.Clock.Advance(BusLimits.DocumentsCheckEvery);
            // The call itself is stored: the folder's size refuses nothing.
            Assert.False((await Call(rig.Ada, "progress", new { status = $"later {i}" })).Error);
        }
        var row = Assert.Single(rig.AuditRows(BusLimits.DocumentsAuditMethod));
        Assert.Contains("team=Alpha", row.Target);
        Assert.Contains("the team's documents folder holds 2 files, 25 MB, the largest 25 MB", row.Outcome);
        Assert.Contains("the limits are 10,000 files, 2 GB and 25 MB a file", row.Outcome);

        File.Delete(large);
        rig.Clock.Advance(BusLimits.DocumentsCheckEvery);
        Assert.False((await Call(rig.Ada, "progress", new { status = "deleted the dump" })).Error);
        using (var f = File.Create(large)) f.SetLength(BusLimits.DocumentFileBytes + 1);
        rig.Clock.Advance(BusLimits.DocumentsCheckEvery);
        Assert.False((await Call(rig.Ada, "progress", new { status = "and made it again" })).Error);
        Assert.Equal(2, rig.AuditRows(BusLimits.DocumentsAuditMethod).Count);
    }

    [Fact]
    public void ADocumentsFolderIsMeasuredByBytesFilesAndItsLargestFile()
    {
        var dir = Directory.CreateTempSubdirectory("yawble-docs-").FullName;
        try
        {
            Assert.Equal(new DocumentsUsage(0, 0, 0), DocumentsUsage.Measure(Path.Combine(dir, "missing")));
            Directory.CreateDirectory(Path.Combine(dir, "specs"));
            File.WriteAllBytes(Path.Combine(dir, "a.md"), new byte[10]);
            File.WriteAllBytes(Path.Combine(dir, "specs", "b.md"), new byte[300]);
            var usage = DocumentsUsage.Measure(dir);
            Assert.Equal(new DocumentsUsage(310, 2, 300), usage);
            Assert.False(usage.Over);
            Assert.True(new DocumentsUsage(BusLimits.DocumentsFolderBytes + 1, 5, 1).Over);
            Assert.True(new DocumentsUsage(1, BusLimits.DocumentsFolderFiles + 1, 1).Over);
            Assert.True(new DocumentsUsage(BusLimits.DocumentFileBytes + 1, 1, BusLimits.DocumentFileBytes + 1).Over);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
