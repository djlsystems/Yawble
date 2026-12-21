using System.Text.Json.Nodes;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// The "names" parameter kind (shown to people as "test names"): one or more names joined by '|', each of letters, digits,
/// '_' and '.' and starting with a letter, at most max names and 4000 characters. A bad value is refused with the name that
/// broke the rule, before anything is asked or run, and a good one reaches the program as exactly one argument. Fakes only.
/// </summary>
public class HostTaskNamesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HostTaskDef Def(TaskParam p) => HostTaskDef.Make("t", "prog", ["run", p.Placeholder]) with { Params = [p] };

    private static async Task<(ParamFill? Fill, string? Refusal)> Fill(string value, long? max = null)
    {
        var p = TaskParam.Names("tests", max);
        return await TaskParams.FillAsync(Def(p), new Dictionary<string, string> { ["tests"] = value }, null, "alpha", Ct);
    }

    private static async Task AssertRefused(string value, string contains, long? max = null)
    {
        var (fill, refusal) = await Fill(value, max);
        Assert.Null(fill);
        Assert.NotNull(refusal);
        Assert.Contains(contains, refusal);
    }

    [Theory]
    [InlineData("A")]
    [InlineData("a")]
    [InlineData("Foo.Bar_Baz9")]
    [InlineData("ClassA|ClassB.Test1|c_d")]
    [InlineData("Yawble.Core.Tests.Tasks.HostTaskParamsTests")]
    public async Task AllowedNames_AreAcceptedAndPassedAsTheyAre(string value)
    {
        var (fill, refusal) = await Fill(value);
        Assert.Null(refusal);
        Assert.Equal(["run", value], fill!.Args);
        Assert.Equal(value, Assert.Single(fill.Passed).Value);
    }

    [Theory]
    [InlineData("Foo Bar", " ")]
    [InlineData("Foo-Bar", "-")]
    [InlineData("Foo/Bar", "/")]
    [InlineData("Foo\\Bar", "\\")]
    [InlineData("Foo\"Bar", "\"")]
    [InlineData("Foo'Bar", "'")]
    [InlineData("Foo=Bar", "=")]
    [InlineData("Foo~Bar", "~")]
    [InlineData("Foo*Bar", "*")]
    [InlineData("Foo;Bar", ";")]
    [InlineData("Foo&Bar", "&")]
    [InlineData("Foo$Bar", "$")]
    [InlineData("Foo`Bar", "`")]
    [InlineData("Foo(Bar", "(")]
    [InlineData("Foo,Bar", ",")]
    [InlineData("Foo:Bar", ":")]
    [InlineData("Foo\tBar", "?")]
    [InlineData("Foo\nBar", "?")]
    [InlineData("Fooé", "é")]
    public async Task AForbiddenCharacter_IsRefused_NamingTheNameAndTheCharacter(string value, string character)
    {
        await AssertRefused(value, "name 1 ");
        await AssertRefused(value, $"\"{character}\" is not allowed (letters, digits, _ and . only)");
    }

    [Fact]
    public async Task TheRefusal_SaysWhichNameBrokeWhichRule()
    {
        var (_, refusal) = await Fill("Good|Fine|Foo-Bar|Last");
        Assert.Contains("name 3 \"Foo-Bar\": \"-\" is not allowed (letters, digits, _ and . only)", refusal);
        Assert.DoesNotContain('\n', refusal!);
    }

    [Theory]
    [InlineData("-Foo")]
    [InlineData("1Foo")]
    [InlineData("_Foo")]
    [InlineData(".Foo")]
    [InlineData("A|-B")]
    [InlineData("--filter")]
    public async Task ANameThatDoesNotStartWithALetter_IsRefused(string value) =>
        await AssertRefused(value, "must start with a letter");

    [Theory]
    [InlineData("", "it is empty")]
    [InlineData("A||B", "name 2 is empty")]
    [InlineData("|A", "name 1 is empty")]
    [InlineData("A|", "name 2 is empty")]
    [InlineData("|", "name 1 is empty")]
    public async Task AnEmptyValue_OrEmptyName_IsRefused(string value, string why) => await AssertRefused(value, why);

    [Fact]
    public async Task TheCount_MaxIsAccepted_MaxPlusOneIsRefused()
    {
        string Names(int n) => string.Join('|', Enumerable.Range(1, n).Select(i => "T" + i));
        Assert.Null((await Fill(Names(50))).Refusal);            // the default max is 50
        await AssertRefused(Names(51), "51 names, more than 50");
        Assert.Null((await Fill(Names(3), max: 3)).Refusal);
        await AssertRefused(Names(4), "4 names, more than 3", max: 3);
        Assert.Null((await Fill(Names(200), max: 200)).Refusal);
        await AssertRefused(Names(201), "more than 200", max: 200);
    }

    [Fact]
    public async Task TheLength_4000IsAccepted_4001IsRefused()
    {
        Assert.Null((await Fill(new string('a', 4000))).Refusal);
        await AssertRefused(new string('a', 4001), "4001 characters, more than 4000");
        // many short names over the length: refused by length before the count is looked at
        await AssertRefused(string.Join('|', Enumerable.Repeat("abcdefgh", 600)), "more than 4000", max: 200);
    }

    [Fact]
    public void TheRules_AcceptNamesWithOrWithoutMax_AndRefuseAMaxOutOfRange_AMinAndChoices()
    {
        static string Refusal(TaskParam p) => Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(Def(p))).Message;
        HostTaskRules.Validate(Def(TaskParam.Names("tests")));
        HostTaskRules.Validate(Def(TaskParam.Names("tests", 1)));
        HostTaskRules.Validate(Def(TaskParam.Names("tests", 200)));
        Assert.Contains("1 to 200", Refusal(TaskParam.Names("tests", 0)));
        Assert.Contains("1 to 200", Refusal(TaskParam.Names("tests", 201)));
        Assert.Contains("1 to 200", Refusal(TaskParam.Names("tests", -5)));
        Assert.Contains("only a max", Refusal(new TaskParam("tests", ParamKinds.Names) { Min = 1 }));
        Assert.Contains("only a max", Refusal(new TaskParam("tests", ParamKinds.Names) { Choices = ["a"] }));
    }

    [Fact]
    public void TheKind_IsListed_ParsedFromJson_AndShownWithItsLimits()
    {
        Assert.Contains(ParamKinds.Names, ParamKinds.All);
        Assert.Equal("names", ParamKinds.Names);

        var parsed = Assert.Single(TaskParams.Parse(JsonNode.Parse("""[{"name":"tests","kind":"names","max":50}]""")));
        Assert.Equal(ParamKinds.Names, parsed.Kind);
        Assert.Equal(50, parsed.Max);
        Assert.Equal("""[{"name":"tests","kind":"names","max":50}]""", TaskParams.Json([parsed]).ToJsonString());
        Assert.Null(Assert.Single(TaskParams.Parse(JsonNode.Parse("""[{"name":"tests","kind":"names"}]"""))).Max);

        const string accepts = "one or more test names joined by |: letters, digits, _ and ., each starting with a letter; at most 50 names and 4000 characters";
        Assert.Equal(accepts, TaskParam.Names("tests").Accepts);
        Assert.Equal($"tests ({accepts})", TaskParam.Names("tests").Shown);
        Assert.Contains("at most 7 names", TaskParam.Names("tests", 7).Accepts);
    }

    [Fact]
    public void TheRequestTool_ShowsTheKindItsLimitsAndThatValuesTakesAString()
    {
        var request = HostTaskRpc.RequestToolDefinition("program_request", forConcierge: false);
        var props = request["inputSchema"]!["properties"]!.AsObject();
        var kind = props["params"]!["items"]!["properties"]!["kind"]!;
        Assert.Contains("names", kind["enum"]!.AsArray().Select(k => k!.GetValue<string>()));
        var text = kind["description"]!.GetValue<string>();
        Assert.Contains("names (test names)", text);
        Assert.Contains("at most max names (default 50) and 4000 characters", text);
        Assert.Contains("1 to 200", props["params"]!["items"]!["properties"]!["max"]!["description"]!.GetValue<string>());
        Assert.Contains("takes one string", props["values"]!["description"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheValue_ArrivesAsExactlyOneArgument_NeverThroughAShell_AndABadOneRunsNothing()
    {
        using var f = new TaskFixture();
        f.Write("scripts/args.task", "args");
        f.Commit("args script");
        var tests = TaskParam.Names("tests", 5);
        var def = f.Def("check", script: "scripts/args.task", args: l => l.Add(tests.Placeholder)) with { Params = [tests] };
        await f.SaveAsync(def);

        var bad = await f.Svc.RequestAsync(f.TeamId, "check", "run the tests", "Alpha/Ada", 1, 7, Ct, values: new Dictionary<string, string> { ["tests"] = "A|B;calc" });
        Assert.Equal(RequestKind.Refused, bad.Kind);
        Assert.Equal(HostTaskService.ValuesPrecondition, bad.Precondition);
        Assert.Contains("name 2 \"B;calc\": \";\" is not allowed", bad.Text);
        var entry = f.Svc.Store.Task(f.TeamId, "check")!;
        Assert.Null(f.Svc.Store.PendingAsk(entry.Id));
        Assert.Empty(f.Svc.Store.Runs(entry.Id));

        var ask = await f.Svc.RequestAsync(f.TeamId, "check", "run the tests", "Alpha/Ada", 1, 7, Ct, values: new Dictionary<string, string> { ["tests"] = "ClassA|ClassB.Test1" });
        Assert.Equal(RequestKind.Asked, ask.Kind);
        Assert.Contains("tests=ClassA|ClassB.Test1", ask.Text);
        TaskRequestResult approved;
        using (Actor.Use(Actor.Window)) approved = await f.Svc.ApproveAsync(ask.AskId!.Value, false, Ct);
        var ran = await f.Finish(approved);
        var printed = File.ReadAllLines(ran.LogPath!).Where(l => l.StartsWith("arg ", StringComparison.Ordinal)).Select(l => l["arg ".Length..]).ToArray();
        Assert.Equal(["ClassA|ClassB.Test1"], printed); // one entry, the '|' not split
    }
}
