using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Yawble.Core.Gateway;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Ident: the form <c>&lt;KEY&gt;-&lt;letter?&gt;&lt;number&gt;</c>, read from every form a number is written (the cases are
/// the shared file the shell's ident.ts is tested on), the verdict reader taking both forms, and the bus tools taking
/// "ENG-1713", "1713" or 1713.
/// </summary>
public class IdentTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, IdentKind> Kinds = new()
    {
        ["card"] = IdentKind.Card, ["deliverable"] = IdentKind.Deliverable, ["busRun"] = IdentKind.BusRun,
        ["message"] = IdentKind.Message, ["hostTaskRun"] = IdentKind.HostTaskRun, ["scriptRun"] = IdentKind.ScriptRun,
    };

    private static JsonObject Cases() =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Teams", "ident-cases.json")))!.AsObject();

    private static IEnumerable<JsonObject> Of(string section) => Cases()[section]!.AsArray().Select(n => n!.AsObject());

    [Fact]
    public void Format_FollowsTheSharedCases()
    {
        var cases = Of("format").ToList();
        Assert.NotEmpty(cases);
        foreach (var c in cases)
            Assert.Equal(c["text"]!.GetValue<string>(), Ident.Format(c["key"]!.GetValue<string>(), Kinds[c["kind"]!.GetValue<string>()], c["number"]!.GetValue<long>()));
        Assert.Equal("ENG-D18398", new Ident("eng", IdentKind.Deliverable, 18398).Format());
    }

    [Fact]
    public void Read_FollowsTheSharedCases()
    {
        var cases = Of("read").ToList();
        Assert.True(cases.Count > 30);
        foreach (var c in cases)
        {
            var text = c["text"]!.GetValue<string>();
            var got = Ident.Read(text);
            if (c["result"] is not JsonObject want) { Assert.True(got is null, $"\"{text}\" names no row but read as {got}"); continue; }
            Assert.True(got is not null, $"\"{text}\" should read");
            Assert.Equal(want["key"]?.GetValue<string>(), got.Key);
            Assert.Equal(want["kind"] is { } k ? Kinds[k.GetValue<string>()] : (IdentKind?)null, got.Kind);
            Assert.Equal(want["number"]!.GetValue<long>(), got.Number);
        }
    }

    [Fact]
    public void NumberOf_FollowsTheSharedCases()
    {
        var cases = Of("numberOf").ToList();
        Assert.NotEmpty(cases);
        foreach (var c in cases)
        {
            var keys = c["teamKeys"] is JsonArray a ? a.Select(x => x!.GetValue<string>()).ToList() : null;
            var text = c["text"]!.GetValue<string>();
            Assert.True(c["number"]?.GetValue<long>() == Ident.NumberOf(text, Kinds[c["expected"]!.GetValue<string>()], keys), $"\"{text}\" as {c["expected"]}");
        }
    }

    [Fact]
    public void FormatThenRead_IsTheIdentityForEveryKind()
    {
        foreach (var kind in Enum.GetValues<IdentKind>())
        {
            var text = Ident.Format("ENG", kind, 1599);
            Assert.Equal(new Ident.Reading("ENG", kind, 1599), Ident.Read(text));
        }
    }

    // ---- TesterVerdicts: the old text keeps resolving, the identifier form resolves the same

    [Fact]
    public void Named_ReadsOldAndIdentifierForms_ToTheSameCard()
    {
        foreach (var line in new[] { "FAIL: card 1713 the list is empty", "FAIL: card ENG-1713 the list is empty", "FAIL: Card eng-1713 the list is empty", "**FAIL** card #1713 the list is empty" })
        {
            var named = Assert.Single(TesterVerdicts.Named(line));
            Assert.Equal(1713, named.Card);
            Assert.Equal(TesterVerdicts.Fail, named.Verdict);
        }
    }

    [Fact]
    public void Named_AnotherTeamsIdentifierIsNotThisTeamsCard_WhenTheKeysAreGiven()
    {
        string[] mine = ["ENG", "OLD"];
        Assert.Equal(1713, Assert.Single(TesterVerdicts.Named("PASS: card OLD-1713 fine", mine)).Card);
        Assert.Empty(TesterVerdicts.Named("PASS: card OPS-1713 fine", mine));
        // The first card this team owns on the line is the one named.
        Assert.Equal(9, Assert.Single(TesterVerdicts.Named("FAIL: card OPS-1 (needs card ENG-9)", mine)).Card);
        // Without keys any key counts.
        Assert.Equal(1713, Assert.Single(TesterVerdicts.Named("PASS: card OPS-1713 fine")).Card);
    }

    [Fact]
    public void OfHandback_ReadsTheLeadNumbers_InBothForms()
    {
        var told = new HashSet<long> { 10, 11 };
        var cards = new HashSet<long> { 10, 11 };
        foreach (var text in new[] { "PASS 10, 11: both fine", "PASS ENG-10, ENG-11: both fine", "PASS ENG-10, 11: both fine", "PASS #10, #11: both fine" })
            Assert.Equal([10L, 11L], TesterVerdicts.OfHandback(text, 10, told, cards).Select(v => v.Card).Order().ToArray());
        // Another team's identifier is not a card of this one.
        var other = TesterVerdicts.OfHandback("PASS OPS-11: fine", 10, told, cards, ["ENG"]);
        Assert.Equal(10, Assert.Single(other).Card);
        // A count is still no card.
        Assert.Equal(10, Assert.Single(TesterVerdicts.OfHandback("Failed: 0, Passed: 42", 10, told, cards)).Card);
    }

    // ---- bus tool parameters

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

    [Fact]
    public async Task BusTools_TakeAnIdentifierABareTextNumberOrANumber_AndRefuseAnotherTeamsOrAKindThatDoesNotFit()
    {
        using var db = new TempDb();
        var boardStore = new BoardStore(db.ConnectionString);
        var answers = new List<(string Text, bool Error)>();
        string key = "";
        var runs = 0;
        var runner = new ScriptedRunner()
            .On("Alpha/Manager", async (run, ct) =>
            {
                if (Interlocked.Increment(ref runs) > 1) return RunResult.Ok;
                var planned = (await Call(run, "board", new { action = "plan", title = "Login form", body = "the form" })).Text;
                var id = long.Parse(System.Text.RegularExpressions.Regex.Match(planned, @"card (\d+)").Groups[1].Value);
                key = run.Engine.KeysOfTeam(run.Member.TeamId)[0];
                answers.Add(await Call(run, "board", new { action = "show", card = id }));
                answers.Add(await Call(run, "board", new { action = "show", card = id.ToString() }));
                answers.Add(await Call(run, "board", new { action = "show", card = $"{key}-{id}" }));
                answers.Add(await Call(run, "board", new { action = "show", card = $"card {id}" }));
                answers.Add(await Call(run, "board", new { action = "show", card = $"{key.ToLowerInvariant()}-{id}" }));
                answers.Add(await Call(run, "board", new { action = "show", card = $"OPS-{id}" }));
                answers.Add(await Call(run, "board", new { action = "show", card = $"{key}-D{id}" }));
                answers.Add(await Call(run, "progress", new { status = "checking", card = $"{key}-{id}" }));
                answers.Add(await Call(run, "progress", new { status = "checking", card = "not a number" }));
                answers.Add(await Call(run, "deliverable_show", new { deliverable = $"{key}-D{run.Correlation}" }));
                answers.Add(await Call(run, "deliverable_show", new { deliverable = $"{key}-{run.Correlation}" }));
                return RunResult.Ok;
            });
        await using var engine = new BusEngine(db.OpenStore(), runner, new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false });
        engine.Board = new BoardService(boardStore, engine);
        await engine.CreateTeamAsync("Alpha", ct: Ct);
        await engine.StartAsync(Ct);
        await engine.PersonTellAsync("Alpha", "Manager", "plan the login", ct: Ct);
        await Wait.UntilAsync(() => answers.Count == 11, "the Manager's calls");

        for (var i = 0; i < 5; i++) Assert.False(answers[i].Error, answers[i].Text);
        Assert.All(answers.Take(5), a => Assert.Contains("Login form", a.Text));
        Assert.True(answers[5].Error || answers[5].Text.StartsWith("refused"), answers[5].Text); // OPS: another team's key
        Assert.Contains("which card?", answers[5].Text);
        Assert.Contains("which card?", answers[6].Text); // a deliverable's letter is no card
        Assert.False(answers[7].Error, answers[7].Text);
        Assert.StartsWith("refused (bad_param)", answers[8].Text);
        Assert.True(answers[8].Error);
        Assert.False(answers[9].Error, answers[9].Text);
        Assert.StartsWith("refused (bad_param)", answers[10].Text);
        Assert.NotEmpty(key);
    }
}
