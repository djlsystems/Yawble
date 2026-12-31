using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Ipc;
using Yawble.Core.Policy;
using Yawble.Core.Ui;

namespace Yawble.Core.Tests.Bus;

/// <summary>
/// blocked's <c>sentence</c> and <c>closes</c> through the tool: the checks and their refusals, what is stored, the live Needs you
/// rule (an ask whose deliverables all ended is gone), and the entry's JSON on app.needsYou and app.overview. Fakes only.
/// </summary>
public class BlockedSentenceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset T0 = new(2031, 3, 4, 21, 45, 0, TimeSpan.Zero);

    private sealed class Rig : IAsyncDisposable
    {
        public readonly TempDb Db = new();
        public readonly DeliverableExpiryTests.ManualClock Clock = new(T0);
        public BusEngine Engine = null!;
        public long A, B, C, Z;
        /// <summary>What the Manager's next run does, and what Dev's does.</summary>
        public Func<RunContext, Task> Manager = _ => Task.CompletedTask;
        public Func<RunContext, Task> Dev = _ => Task.CompletedTask;
        public readonly List<(string Text, bool IsError)> Answers = [];

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            var runner = new ScriptedRunner();
            runner.On("Alpha/Manager", async (run, ct) => { await rig.Manager(run); return RunResult.Ok; });
            runner.On("Alpha/Dev", async (run, ct) => { await rig.Dev(run); return RunResult.Ok; });
            runner.On("Beta/Manager", (run, ct) => Task.FromResult(RunResult.Ok));
            rig.Engine = new BusEngine(new BusStore(rig.Db.ConnectionString, rig.Clock), runner,
                new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false, StallWatch = false, Retros = false, MaxConcurrentAgents = () => 4 });
            await rig.Engine.CreateTeamAsync("Alpha", ct: Ct);
            await rig.Engine.AddMemberAsync("Alpha", "Dev", ct: Ct);
            await rig.Engine.CreateTeamAsync("Beta", ct: Ct);
            await rig.Engine.StartAsync(Ct);
            rig.A = (await rig.Engine.PersonTellAsync("Alpha", "Manager", "plan A: the parser", ct: Ct)).Seq;
            await rig.QuietAsync();
            rig.B = (await rig.Engine.PersonTellAsync("Alpha", "Manager", "plan B: the printer", ct: Ct)).Seq;
            await rig.QuietAsync();
            rig.C = (await rig.Engine.PersonTellAsync("Alpha", "Manager", "plan C: the scanner", ct: Ct)).Seq;
            await rig.QuietAsync();
            rig.Z = (await rig.Engine.PersonTellAsync("Beta", "Manager", "plan Z: the zebra", ct: Ct)).Seq;
            await rig.QuietAsync();
            return rig;
        }

        public Task QuietAsync() => Wait.UntilAsync(() => Engine.IsQuiescentAsync(Ct), "quiet");

        /// <summary>The Manager runs in deliverable A and makes these calls, one after another; each answer is recorded.</summary>
        public async Task ManagerCallsAsync(params JsonObject[] calls)
        {
            Answers.Clear();
            Manager = async run => { foreach (var c in calls) Answers.Add(await Tool(run, "blocked", c)); };
            await Engine.PersonTellAsync("Alpha", "Manager", "go on", A, Ct);
            await QuietAsync();
        }

        /// <summary>Dev (a member) runs in deliverable A and makes one call.</summary>
        public async Task DevCallsAsync(JsonObject call)
        {
            Answers.Clear();
            Dev = async run => Answers.Add(await Tool(run, "blocked", call));
            await Engine.PersonTellAsync("Alpha", "Dev", "build it", A, Ct);
            await QuietAsync();
        }

        public Message[] BlockedMessages()
        {
            using var s = Db.OpenStore();
            return [.. s.AllMessages().Where(m => m.Type == MessageTypes.Blocked)];
        }

        public async Task<JsonObject> RpcAsync(string method, JsonObject? args = null)
        {
            var terminals = new TerminalHub(new AppEvents());
            var home = OperatingSystem.IsWindows() ? @"C:\Users\pat" : "/home/pat";
            var dataDir = OperatingSystem.IsWindows() ? @"C:\Users\pat\AppData\Local\Yawble\data" : "/home/pat/.local/share/yawble/data";
            var install = OperatingSystem.IsWindows() ? @"C:\Program Files\Yawble" : "/opt/yawble";
            var ui = new UiRpc(Engine, new PolicyStore(Db.ConnectionString), new MemberLayouts(dataDir, install, home), new FakeModelCredentials(),
                new FakeHostTerminals(terminals, TimeSpan.FromMilliseconds(5)), new FakeInteractiveSessions(terminals, Engine), terminals, 16_384);
            var rpc = new RpcDispatcher(new Yawble.Core.Sandboxing.SandboxPlatformInfo(), () => [], ui: ui);
            return (await rpc.DispatchAsync(method, args, Ct))!.AsObject();
        }

        public async ValueTask DisposeAsync()
        {
            await Engine.DisposeAsync();
            Db.Dispose();
        }
    }

    private static async Task<(string Text, bool IsError)> Tool(RunContext run, string tool, JsonObject args)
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

    private static JsonObject Blocked(string? sentence = "Tell me whether plan B is finished.", JsonNode? closes = null, JsonNode? requests = null)
    {
        var o = new JsonObject { ["reason"] = "I need an answer before I can finish plan A; details in the report." };
        if (sentence is not null) o["sentence"] = sentence;
        if (closes is not null) o["closes"] = closes;
        if (requests is not null) o["requests"] = requests;
        return o;
    }

    private static JsonArray Ids(params long[] ids) => new([.. ids.Select(i => (JsonNode)JsonValue.Create(i)!)]);

    private static JsonNode PayloadOf(Message m) => JsonNode.Parse(m.Payload)!;

    // ------------------------------------------------------------------ the sentence

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task AManagersBlock_WithoutASentence_IsRefusedWithWhatToDo_AndNothingIsStored(string? sentence)
    {
        await using var rig = await Rig.StartAsync();
        await rig.ManagerCallsAsync(Blocked(sentence));

        var (text, error) = Assert.Single(rig.Answers);
        Assert.True(error);
        Assert.StartsWith("refused (sentence_required):", text);
        Assert.Contains("one plain line of at most 160 characters", text);
        Assert.Contains("Call blocked again with sentence", text);
        Assert.Empty(rig.BlockedMessages());
    }

    [Fact]
    public async Task TheSentenceIsRequiredOfAManagerWithAnItemOrRequestsToo()
    {
        await using var rig = await Rig.StartAsync();
        await rig.ManagerCallsAsync(Blocked(null, requests: new JsonArray("host:1")), new JsonObject { ["reason"] = "x", ["item"] = 1 });

        Assert.All(rig.Answers, a => Assert.StartsWith("refused (sentence_required):", a.Text));
        Assert.Empty(rig.BlockedMessages());
    }

    [Fact]
    public async Task ASentenceOf160Characters_IsStoredTrimmed_And161IsRefusedNeverCut()
    {
        await using var rig = await Rig.StartAsync();
        var s160 = new string('a', 160);
        await rig.ManagerCallsAsync(Blocked("  " + s160 + " \n"), Blocked(s160 + "b"), Blocked(new string('x', 3000)));

        Assert.False(rig.Answers[0].IsError, rig.Answers[0].Text);
        var stored = Assert.Single(rig.BlockedMessages());
        Assert.Equal(s160, (string?)PayloadOf(stored)["sentence"]);
        Assert.StartsWith("refused (sentence_too_long): sentence is 161 characters; the limit is 160.", rig.Answers[1].Text);
        Assert.Contains("Shorten it", rig.Answers[1].Text);
        // The size limit of the tool's text arguments does not answer first with a vaguer text.
        Assert.StartsWith("refused (sentence_too_long): sentence is 3000 characters; the limit is 160.", rig.Answers[2].Text);
    }

    [Theory]
    [InlineData("Tell me the answer.\nThen go on.")]
    [InlineData("Tell me the answer.\r\nThen go on.")]
    public async Task ASentenceWithALineBreak_IsRefused(string sentence)
    {
        await using var rig = await Rig.StartAsync();
        await rig.ManagerCallsAsync(Blocked(sentence));

        Assert.StartsWith("refused (sentence_not_one_line):", Assert.Single(rig.Answers).Text);
        Assert.Contains("put the detail in reason", rig.Answers[0].Text);
        Assert.Empty(rig.BlockedMessages());
    }

    [Fact]
    public async Task AMemberMayLeaveTheSentenceOut_AndOneItGivesFollowsTheSameRules()
    {
        await using var rig = await Rig.StartAsync();
        await rig.DevCallsAsync(Blocked(null));
        Assert.False(rig.Answers[0].IsError, rig.Answers[0].Text);
        Assert.Null(PayloadOf(Assert.Single(rig.BlockedMessages()))["sentence"]);

        await rig.DevCallsAsync(Blocked(new string('a', 161)));
        Assert.StartsWith("refused (sentence_too_long):", Assert.Single(rig.Answers).Text);
        await rig.DevCallsAsync(Blocked("two\nlines"));
        Assert.StartsWith("refused (sentence_not_one_line):", Assert.Single(rig.Answers).Text);
        await rig.DevCallsAsync(Blocked("Please check the signing password."));
        Assert.False(rig.Answers[0].IsError);
        Assert.Equal("Please check the signing password.", (string?)PayloadOf(rig.BlockedMessages()[^1])["sentence"]);
    }

    // ------------------------------------------------------------------ closes

    [Fact]
    public async Task Closes_AnotherTeamsDeliverable_AnEndedOne_AndAMember_AreRefused_NamingTheNumber()
    {
        await using var rig = await Rig.StartAsync();
        await rig.Engine.CloseDeliverableAsync("Alpha", rig.C, "not needed", Ct);
        await rig.ManagerCallsAsync(Blocked(closes: Ids(rig.Z)), Blocked(closes: Ids(rig.B, rig.C)), Blocked(closes: Ids(999_999)));

        Assert.StartsWith($"refused (no_such_deliverable): closes names deliverable {rig.Z}, which is not this team's", rig.Answers[0].Text);
        Assert.StartsWith($"refused (not_open): closes names deliverable {rig.C}, which has already ended", rig.Answers[1].Text);
        Assert.StartsWith("refused (no_such_deliverable): closes names deliverable 999999", rig.Answers[2].Text);
        Assert.Empty(rig.BlockedMessages());

        await rig.DevCallsAsync(Blocked(null, closes: Ids(rig.B)));
        Assert.StartsWith("refused (not_manager):", Assert.Single(rig.Answers).Text);
        Assert.Empty(rig.BlockedMessages());
    }

    [Fact]
    public async Task Closes_DropsRepeats_AllowsTheRunsOwnDeliverable_AndHoldsAtMostTen()
    {
        await using var rig = await Rig.StartAsync();
        var elevenTimes = Ids(Enumerable.Repeat(rig.B, 11).ToArray());
        await rig.ManagerCallsAsync(Blocked(closes: elevenTimes), Blocked(closes: Ids(rig.A, rig.B)),
            Blocked(closes: Ids([.. Enumerable.Range(1001, 11).Select(i => (long)i)])));

        Assert.False(rig.Answers[0].IsError, rig.Answers[0].Text);
        Assert.False(rig.Answers[1].IsError, rig.Answers[1].Text);
        Assert.StartsWith("refused (too_many_closes): closes names 11 deliverables; the limit is 10.", rig.Answers[2].Text);
        var stored = rig.BlockedMessages();
        Assert.Equal(2, stored.Length);
        Assert.Equal([rig.B], PayloadOf(stored[0])["closes"]!.AsArray().Select(n => n!.GetValue<long>()));
        Assert.Equal([rig.A, rig.B], PayloadOf(stored[1])["closes"]!.AsArray().Select(n => n!.GetValue<long>()));
        Assert.Equal("Tell me whether plan B is finished.", (string?)PayloadOf(stored[0])["sentence"]);
    }

    // ------------------------------------------------------------------ the live rule and the entry's JSON

    [Fact]
    public async Task TheEntryCarriesSentenceAndOpenCloses_AndTheAskEndsWhenEveryDeliverableInClosesHasEnded()
    {
        await using var rig = await Rig.StartAsync();
        await rig.ManagerCallsAsync(Blocked(closes: Ids(rig.B, rig.C)));
        Assert.False(rig.Answers[0].IsError, rig.Answers[0].Text);
        rig.Clock.Advance(NeedsYouRules.ManagerAnswerGrace);
        await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct);

        var listed = (await rig.RpcAsync("app.needsYou"))["entries"]!.AsArray();
        var entry = Assert.Single(listed)!.AsObject();
        var teamUid = entry["teamId"]!.GetValue<string>();
        var shownA = entry["deliverable"]!.GetValue<string>();
        string Shown(long d) => shownA[..^rig.A.ToString().Length] + d;
        var expected = $$"""
            {"kind":"blocked","team":"Alpha","teamId":"{{teamUid}}","deliverable":"{{shownA}}","deliverableTitle":"plan A: the parser","member":"Manager",
            "ask":"I need an answer before I can finish plan A; details in the report.","sentence":"Tell me whether plan B is finished.",
            "closes":[{"deliverable":"{{Shown(rig.B)}}","title":"plan B: the printer"},{"deliverable":"{{Shown(rig.C)}}","title":"plan C: the scanner"}],
            "links":[],"path":null,"at":"{{entry["at"]!.GetValue<string>()}}","requests":[],"hint":"Reply to tell the Manager, or open what it names.","actions":["reply","open"]}
            """.ReplaceLineEndings("");
        Assert.Equal(expected.Replace("\n", ""), entry.ToJsonString());
        // app.overview carries the same entry.
        Assert.Equal(entry.ToJsonString(), (await rig.RpcAsync("app.overview"))["blocked"]!.AsArray().Single()!.ToJsonString());

        // system_status says the sentence and what the person is asked to close, before the full ask.
        var tools = new Yawble.Core.Concierge.ConciergeReadTools(rig.Engine, (_, _, _) => throw new RpcException("unknown_method", "none"), rig.Db.ConnectionString, remote: true);
        var status = await tools.CallAsync("system_status", [], Ct);
        Assert.Contains("the person must: Tell me whether plan B is finished.; asks them to close deliverable " + rig.B + " \"plan B: the printer\", " + rig.C, status);
        Assert.Contains("asks: I need an answer before I can finish plan A", status);

        // One ended: only the open one is listed, and the ask stands.
        await rig.Engine.CloseDeliverableAsync("Alpha", rig.B, "done", Ct);
        await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct);
        var some = (await rig.RpcAsync("app.needsYou"))["entries"]!.AsArray().Single()!["closes"]!.AsArray();
        Assert.Equal(["plan C: the scanner"], some.Select(c => c!["title"]!.GetValue<string>()));
        Assert.Equal(Shown(rig.C), some[0]!["deliverable"]!.GetValue<string>());
        Assert.Single(rig.Engine.BlockedOnPersonNow());

        // Every one ended: the ask is gone from the bell and the lane's entries, and Reply is refused.
        await rig.Engine.CloseDeliverableAsync("Alpha", rig.C, "done", Ct);
        await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct);
        Assert.Empty(rig.Engine.BlockedOnPersonNow());
        Assert.Empty((await rig.RpcAsync("app.needsYou"))["entries"]!.AsArray());
        Assert.Empty((await rig.RpcAsync("app.overview"))["blocked"]!.AsArray());
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => rig.Engine.ReplyToBlockedAsync("Alpha", rig.A, "yes", Ct));
        Assert.Equal("not_blocked", refused.Code);
    }

    [Fact]
    public async Task ADeliverableEndingBeforeTheAskIsListed_KeepsItOutAltogether()
    {
        await using var rig = await Rig.StartAsync();
        await rig.ManagerCallsAsync(Blocked(closes: Ids(rig.B)));
        await rig.Engine.CloseDeliverableAsync("Alpha", rig.B, "done", Ct);
        rig.Clock.Advance(NeedsYouRules.ManagerAnswerGrace);
        await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct);
        Assert.Empty(rig.Engine.BlockedOnPersonNow());
    }

    [Fact]
    public async Task TheBellReadsTheSentenceWhole_UpTo160_InAlertsAndNewest()
    {
        await using var rig = await Rig.StartAsync();
        var s160 = new string('s', 159) + ".";
        await rig.ManagerCallsAsync(Blocked(s160));
        rig.Clock.Advance(NeedsYouRules.ManagerAnswerGrace);
        await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct);

        var overview = await rig.RpcAsync("app.overview");
        var alert = Assert.Single(overview["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "blocked")!;
        Assert.Equal(s160, alert["title"]!.GetValue<string>());
        Assert.Equal(s160, overview["newest"]!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheBellWithoutASentence_NamesTheDeliverableAndTheFirstLineOfTheAsk_CutAt120()
    {
        await using var rig = await Rig.StartAsync();
        var longLine = new string('w', 200);
        rig.Manager = run => run.BlockedAsync(longLine + "\nsecond line of the ask", ct: Ct);
        await rig.Engine.PersonTellAsync("Alpha", "Manager", "go on", rig.A, Ct);
        await rig.QuietAsync();
        rig.Clock.Advance(NeedsYouRules.ManagerAnswerGrace);
        await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct);

        var overview = await rig.RpcAsync("app.overview");
        var title = Assert.Single(overview["alerts"]!.AsArray(), a => a!["kind"]!.GetValue<string>() == "blocked")!["title"]!.GetValue<string>();
        Assert.Equal(121, title.Length);
        Assert.StartsWith("plan A: the parser: www", title);
        Assert.EndsWith("…", title);
        Assert.DoesNotContain("second line", title);
        Assert.Equal(title, overview["newest"]!["title"]!.GetValue<string>());

    }

    [Fact]
    public async Task AnOlderReportWithNeitherField_ReadsAsBefore_SentenceNullAndClosesEmpty()
    {
        await using var rig = await Rig.StartAsync();
        rig.Manager = run => run.BlockedAsync("the old way: please review", ct: Ct);
        await rig.Engine.PersonTellAsync("Alpha", "Manager", "go on", rig.A, Ct);
        await rig.QuietAsync();
        rig.Clock.Advance(NeedsYouRules.ManagerAnswerGrace);
        await rig.Engine.CheckStallsAsync(rig.Clock.Now, Ct);

        var entry = (await rig.RpcAsync("app.needsYou"))["entries"]!.AsArray().Single()!.AsObject();
        Assert.True(entry.ContainsKey("sentence"));
        Assert.Null(entry["sentence"]);
        Assert.Equal("[]", entry["closes"]!.ToJsonString());
        Assert.Equal("the old way: please review", entry["ask"]!.GetValue<string>());

        // A payload with no such fields at all (stored before this change) reads the same.
        var old = new Message(2, MessageTypes.Blocked, """{"reason":"older","item":null}""", "Alpha/Manager", 1, 1, 0, T0);
        var root = new Message(1, "agent.instruction.Alpha/Manager", """{"text":"plan"}""", MessageTypes.PersonSource, 1, null, 0, T0);
        var b = NeedsYouRules.BlockedEntry(7, "Alpha", 1, [root, old])!;
        Assert.Null(b.Sentence);
        Assert.Empty(b.Closes!);
    }

    [Fact]
    public async Task TheToolListsSentenceAndCloses_AndTheDescriptionSaysWhatToWrite()
    {
        var tool = McpBusServer.ToolList().Select(n => n!.AsObject()).Single(o => o["name"]!.GetValue<string>() == "blocked");
        var props = tool["inputSchema"]!["properties"]!;
        Assert.Equal("string", props["sentence"]!["type"]!.GetValue<string>());
        Assert.Equal("array", props["closes"]!["type"]!.GetValue<string>());
        Assert.Equal(["reason"], tool["inputSchema"]!["required"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Contains("160", tool["description"]!.GetValue<string>());
        Assert.Contains("deliverable_complete", tool["description"]!.GetValue<string>());
        await Task.CompletedTask;
    }
}
