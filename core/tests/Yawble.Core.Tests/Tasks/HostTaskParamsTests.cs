using System.Text.Json.Nodes;
using Yawble.Core.Provenance;
using Yawble.Core.Tasks;
using Xunit;

namespace Yawble.Core.Tests.Tasks;

/// <summary>
/// Host programs with checked parameters: an argument that is exactly "{name}" is a parameter's place, each run gives a
/// value for each parameter, and a value is checked before anything is asked or run (a commit resolves in the task's own
/// repository and is passed as its full sha; an int is within its range; a choice is one of its texts). One Always allow
/// covers every value that passes; a change to the template, a parameter or a pinned file asks again. Fakes only: a temp
/// git checkout, the test program's stand-in task (its "args" step prints the arguments it got), a temp database.
/// </summary>
[Trait("Speed", "Slow")]
public class HostTaskParamsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private const string Ada = "Alpha/Ada";
    private const string ArgsScript = "scripts/args.task";

    private static Dictionary<string, string> V(params (string Name, string Value)[] values) => values.ToDictionary(v => v.Name, v => v.Value);

    /// <summary>A task "check" that runs the stand-in's args step with its parameters' places after the script.</summary>
    private static async Task<HostTask> SaveCheckAsync(TaskFixture f, params TaskParam[] ps)
    {
        if (!File.Exists(Path.Combine(f.Repo, ArgsScript)))
        {
            f.Write(ArgsScript, "args");
            f.Commit("args script");
        }
        var parameters = ps.Length == 0 ? [TaskParam.Commit("commit")] : ps;
        var def = f.Def("check", script: ArgsScript, args: l => l.AddRange(parameters.Select(p => p.Placeholder))) with { Params = parameters };
        return await f.SaveAsync(def);
    }

    private static Task<TaskRequestResult> Request(TaskFixture f, IReadOnlyDictionary<string, string>? values, string name = "check") =>
        f.Svc.RequestAsync(f.TeamId, name, "test the commit", Ada, 1, 7, Ct, values: values);

    private static async Task<TaskRequestResult> Approve(TaskFixture f, long askId, bool always)
    {
        using (Actor.Use(Actor.Window)) return await f.Svc.ApproveAsync(askId, always, Ct);
    }

    private static string[] ArgsPrinted(TaskRunRow run) =>
        [.. File.ReadAllLines(run.LogPath!).Where(l => l.StartsWith("arg ", StringComparison.Ordinal)).Select(l => l["arg ".Length..])];

    private static async Task<JsonNode> Rpc(TaskFixture f, string method, JsonObject p)
    {
        var rpc = new HostTaskRpc(f.Svc, _ => ["main"]);
        using (Actor.Use(Actor.Window)) return (await rpc.DispatchAsync(method, p, Ct))!;
    }

    /// <summary>Refused in one sentence, before anything is asked or run.</summary>
    private static void AssertRefusedBeforeAnything(TaskFixture f, TaskRequestResult r, string task = "check")
    {
        Assert.Equal(RequestKind.Refused, r.Kind);
        Assert.Equal(HostTaskService.ValuesPrecondition, r.Precondition);
        Assert.StartsWith($"refused: task {task}: ", r.Text);
        Assert.DoesNotContain('\n', r.Text);
        Assert.EndsWith(".", r.Text);
        Assert.DoesNotMatch(@"\.\s+[A-Z]", r.Text); // one sentence
        var entry = f.Svc.Store.Task(f.TeamId, task)!;
        Assert.Null(f.Svc.Store.PendingAsk(entry.Id));
        Assert.Empty(f.Svc.Store.Runs(entry.Id));
    }

    // ------------------------------------------------------------------ the definition

    [Fact]
    public void TheRules_RefuseATwiceUsedPlace_AnUndeclaredPlace_AnUnusedOrTwiceUsedParameter_AndBadParameters()
    {
        static HostTaskDef D(IEnumerable<string> args, params TaskParam[] ps) => HostTaskDef.Make("t", "prog", args) with { Params = ps };
        static string Refusal(HostTaskDef d) => Assert.Throws<ArgumentException>(() => HostTaskRules.Validate(d)).Message;
        var commit = TaskParam.Commit("commit");

        HostTaskRules.Validate(D(["test", "{commit}"], commit)); // the whole argument
        HostTaskRules.Validate(D(["{a}", "{b}", "{c}"], TaskParam.Commit("a"), TaskParam.Int("b", -5, 5), TaskParam.Choice("c", "debug", "release")));
        HostTaskRules.Validate(D(["{}", "{\"a\":1}"])); // not shaped like a place: plain arguments

        HostTaskRules.Validate(D(["--sha={commit}"], commit)); // a place inside a longer argument
        Assert.Contains("2 places", Refusal(D(["{commit}", "x{commit}"], commit)));
        Assert.Contains("2 places", Refusal(D(["a={commit}", "b={commit}"], commit)));
        Assert.Contains("2 places", Refusal(D(["{commit}{commit}"], commit)));
        Assert.Contains("no parameter x is declared", Refusal(D(["{x}"])));
        Assert.Contains("no parameter x is declared", Refusal(D(["{commit}", "{x}"], commit)));
        Assert.Contains("is not used", Refusal(D(["test"], commit)));
        Assert.Contains("2 places", Refusal(D(["{commit}", "{commit}"], commit)));
        Assert.Contains("declared twice", Refusal(D(["{commit}"], commit, commit)));
        Assert.Contains("1-20 characters", Refusal(D(["{Commit}"], TaskParam.Commit("Commit"))));
        Assert.Contains("1-20 characters", Refusal(D(["{a-b}"], TaskParam.Commit("a-b"))));
        Assert.Contains("1-20 characters", Refusal(D(["{" + new string('a', 21) + "}"], TaskParam.Commit(new string('a', 21)))));
        Assert.Contains("no free-text kind", Refusal(D(["{t}"], new TaskParam("t", "text"))));
        Assert.Contains("min and a max", Refusal(D(["{n}"], new TaskParam("n", ParamKinds.Int) { Min = 1 })));
        Assert.Contains("min is more than max", Refusal(D(["{n}"], TaskParam.Int("n", 5, 1))));
        Assert.Contains("only an int parameter", Refusal(D(["{commit}"], commit with { Max = 3 })));
        Assert.Contains("never starts with '-'", Refusal(D(["{m}"], TaskParam.Choice("m", "ok", "--output=x"))));
        Assert.Contains("1 to 20 choices", Refusal(D(["{m}"], TaskParam.Choice("m"))));
        Assert.Contains("1 to 20 choices", Refusal(D(["{m}"], TaskParam.Choice("m", [.. Enumerable.Range(0, 21).Select(i => "c" + i)]))));
        Assert.Contains("listed twice", Refusal(D(["{m}"], TaskParam.Choice("m", "a", "a"))));
        Assert.Contains("control character", Refusal(D(["{m}"], TaskParam.Choice("m", "a\u0007"))));
        Assert.Contains("only in the arguments", Refusal(D(["{commit}"], commit) with { Program = "prog{commit}" }));
        Assert.Contains("only in the arguments", Refusal(D(["{commit}"], commit) with { Workdir = "x/{commit}" }));
        Assert.Contains("needs a repository", Refusal(D(["{commit}"], commit) with { Repo = "", Folder = Path.GetFullPath("folder-x") }));
    }

    [Fact]
    public void TheParameters_AreInTheDefinitionHash_AndATaskWithoutThemKeepsItsHash()
    {
        var def = HostTaskDef.Make("t", "prog", ["{commit}"]) with { Params = [TaskParam.Commit("commit")] };
        string H(HostTaskDef d) => TaskPinning.Definition(1, d, "/bin/prog").Hash;
        var plain = HostTaskDef.Make("t", "prog", ["x"]);
        Assert.DoesNotContain("params", TaskPinning.Definition(1, plain, "/bin/prog").Json); // an old task's hash is unchanged

        var h = H(def);
        Assert.Equal(h, H(def with { Name = "renamed" }));
        Assert.NotEqual(h, H(def with { Params = [new TaskParam("commit", ParamKinds.Choice) { Choices = ["a"] }], Args = ["{commit}"] })); // kind
        Assert.NotEqual(h, H(def with { Params = [TaskParam.Commit("sha")], Args = ["{sha}"] })); // name
        Assert.NotEqual(h, H(def with { Args = ["test", "{commit}"] })); // template
        var n = def with { Params = [TaskParam.Int("commit", 1, 10)] };
        Assert.NotEqual(H(n), H(def with { Params = [TaskParam.Int("commit", 1, 11)] })); // range
        var c = def with { Params = [TaskParam.Choice("commit", "a", "b")] };
        Assert.NotEqual(H(c), H(def with { Params = [TaskParam.Choice("commit", "a", "c")] })); // choices
    }

    [Fact]
    public async Task TheParametersAreSaved_ListedAndReadBack_ThroughTheRpc()
    {
        using var f = new TaskFixture();
        f.Write(ArgsScript, "args");
        f.Commit("args script");
        var def = new JsonObject
        {
            ["name"] = "check", ["program"] = StandInTask.ProgramName,
            ["args"] = new JsonArray(StandInTask.ScriptArgument, ArgsScript, "{commit}", "{n}", "{mode}"),
            ["params"] = new JsonArray(
                new JsonObject { ["name"] = "commit", ["kind"] = "commit" },
                new JsonObject { ["name"] = "n", ["kind"] = "int", ["min"] = 1, ["max"] = 3 },
                new JsonObject { ["name"] = "mode", ["kind"] = "choice", ["choices"] = new JsonArray("debug", "release") }),
        };
        await Rpc(f, "tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = def.DeepClone() });

        var saved = f.Svc.Store.Task(f.TeamId, "check")!.Def;
        Assert.Equal(["commit", "n", "mode"], saved.Params.Select(p => p.Name));
        Assert.Equal((1L, 3L), (saved.Params[1].Min!.Value, saved.Params[1].Max!.Value));
        Assert.Equal(["debug", "release"], saved.Params[2].Choices);

        var list = await Rpc(f, "tasks.list", new JsonObject { ["teamId"] = f.TeamId });
        var entry = list["tasks"]!.AsArray().Single()!;
        var expected = """[{"name":"commit","kind":"commit"},{"name":"n","kind":"int","min":1,"max":3},{"name":"mode","kind":"choice","choices":["debug","release"]}]""";
        Assert.Equal(expected, entry["params"]!.ToJsonString());
        Assert.Equal(expected, entry["def"]!["params"]!.ToJsonString());

        // A parameter of an unknown shape is refused on save.
        def["params"] = new JsonArray(new JsonObject { ["name"] = "commit", ["kind"] = "commit", ["default"] = "x" });
        var e = await Assert.ThrowsAsync<Yawble.Core.Ipc.RpcException>(() => Rpc(f, "tasks.save", new JsonObject { ["teamId"] = f.TeamId, ["def"] = def.DeepClone() }));
        Assert.Contains("no 'default'", e.Message);
    }

    // ------------------------------------------------------------------ the values

    [Fact]
    public async Task ACommitValue_ThatIsNotACommitOfTheTasksOwnRepository_IsRefusedInOneSentence_AndNothingIsAskedOrRun()
    {
        using var f = new TaskFixture();
        await SaveCheckAsync(f);
        var head = f.G("rev-parse", "HEAD");

        // Another repository's commit.
        var other = Path.Combine(f.Db.Dir, "other");
        Directory.CreateDirectory(other);
        await f.Git.RunAsync(other, ["init"], Ct);
        File.WriteAllText(Path.Combine(other, "a.txt"), "elsewhere");
        await f.Git.RunAsync(other, ["add", "-A"], Ct);
        await f.Git.RunAsync(other, ["-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "elsewhere"], Ct);
        var foreign = (await f.Git.RunAsync(other, ["rev-parse", "HEAD"], Ct)).Trim();
        Assert.NotEqual(head, foreign);

        string[] refused =
        [
            "-x", "--output=x", "--output=/tmp/x", "-", "", " ", "zzzzzzz", "abc123", "deadbeefdeadbeef", foreign, foreign[..10],
            head + "0", "x" + head, $"{head[..7]}..HEAD", "HEAD", "HEAD~1", head[..7] + "^", "main", "master", "team/beta", "members/beta/ada", "team/alpha",
            "members/alpha/nobody", "members/alpha/", "refs/heads/main", "v1:README", "a b", "a\tb", "a\nb", "a\u0000b", "@", "@{-1}", "team/alpha.lock", "/team/alpha",
            "tag*", "tag?", "tag[1]", "a\\b", new string('a', 201),
        ];
        foreach (var value in refused)
        {
            var r = await Request(f, V(("commit", value)));
            AssertRefusedBeforeAnything(f, r);
            Assert.Contains("for commit", r.Text);
        }
        // The control characters of a value are not repeated in the refusal.
        Assert.DoesNotContain('\u0000', (await Request(f, V(("commit", "a\u0000b")))).Text);
        // No run, no ask and no request were left behind, and the refusals were logged as calls without anything else.
        Assert.Empty(f.Svc.Store.PendingAsks(f.TeamId));
        Assert.Empty(f.Wakes);
    }

    [Fact]
    public async Task APlaceInsideALongerArgument_IsFilledInThatOneArgument_AndABadValueIsRefusedBeforeAnything()
    {
        using var f = new TaskFixture();
        f.Write(ArgsScript, "args");
        f.Commit("args script");
        var commit = TaskParam.Commit("commit");
        var def = f.Def("check", script: ArgsScript, args: l => { l.Add("sha={commit}"); l.Add("force=false"); }) with { Params = [commit] };
        await f.SaveAsync(def);
        var head = f.G("rev-parse", "HEAD");

        var ask = await Request(f, V(("commit", head[..7])));
        Assert.Equal(RequestKind.Asked, ask.Kind);
        var ran = await f.Finish(await Approve(f, ask.AskId!.Value, always: true));
        Assert.Equal([$"sha={head}", "force=false"], ArgsPrinted(ran)); // the short sha passed as the full one, in the same argument
        var detail = JsonNode.Parse(f.Svc.Store.Ask(ask.AskId.Value)!.DetailJson!)!;
        Assert.Equal([2], detail["paramArgs"]!.AsArray().Select(a => a!.GetValue<int>())); // marks the argument that holds it

        // a value that looks like another place is only a value too: nothing is filled twice
        var runs = f.Svc.Store.Runs(f.Svc.Store.Task(f.TeamId, "check")!.Id).Count;
        foreach (var bad in new[] { "x y", "--force", head + " --force", "a\nb", "zzzzzzz", "HEAD~1", "{commit}" })
        {
            var r = await Request(f, V(("commit", bad)));
            Assert.Equal(RequestKind.Refused, r.Kind);
            Assert.Equal(HostTaskService.ValuesPrecondition, r.Precondition);
        }
        Assert.Equal(runs, f.Svc.Store.Runs(f.Svc.Store.Task(f.TeamId, "check")!.Id).Count);
    }

    [Fact]
    public async Task ACommit_AShortSha_TheTeamsBranch_AMemberBranch_OrATag_RunsWithTheFullSha()
    {
        using var f = new TaskFixture();
        await SaveCheckAsync(f);
        var first = f.G("rev-parse", "HEAD");
        f.Write("other.txt", "second");
        var second = f.Commit("second");
        f.G("branch", "team/alpha", first);
        f.G("branch", "members/alpha/ada", second);
        f.G("tag", "v1", first);
        f.G("-c", "user.name=t", "-c", "user.email=t@example.com", "tag", "-a", "-m", "annotated", "v2", second); // an annotated tag resolves to its commit

        var ask = await Request(f, V(("commit", first[..7])));
        Assert.Equal(RequestKind.Asked, ask.Kind);
        var ran = await f.Finish(await Approve(f, ask.AskId!.Value, always: true));
        Assert.Equal(0, ran.ExitCode);
        Assert.Equal([first], ArgsPrinted(ran)); // the short sha was passed as the full one
        Assert.Equal($$"""{"commit":"{{first}}"}""", ran.ParamValues);

        foreach (var (value, sha) in new[] { (second[..12].ToUpperInvariant(), second), ("team/alpha", first), ("members/alpha/ada", second), ("v1", first), ("v2", second), (first, first) })
        {
            var r = await Request(f, V(("commit", value)));
            Assert.Equal(RequestKind.Started, r.Kind); // Always allow covers every commit that passes
            Assert.Contains($"with commit={sha}", r.Text);
            var run = await f.Finish(r);
            Assert.Equal([sha], ArgsPrinted(run));
            Assert.Equal($$"""{"commit":"{{sha}}"}""", run.ParamValues);
        }
        Assert.Single(f.Svc.Store.Tasks(f.TeamId)); // one entry, asked once
    }

    [Fact]
    public async Task AnIntValue_IsAWholeNumberInItsRange_AndAChoice_IsOneOfItsTextsExactly()
    {
        using var f = new TaskFixture();
        await SaveCheckAsync(f, TaskParam.Int("n", -2, 10), TaskParam.Choice("mode", "debug", "release"));
        foreach (var n in new[] { "11", "-3", "1.5", "1e1", "5.0", " 3", "3 ", "", "-", "+", "0x5", "١", "3\u0000", "99999999999999999999", "-99999999999999999999", "9223372036854775808" })
            AssertRefusedBeforeAnything(f, await Request(f, V(("n", n), ("mode", "debug"))));
        foreach (var mode in new[] { "Debug", "debug ", " debug", "deb", "", "-debug", "release\n" })
            AssertRefusedBeforeAnything(f, await Request(f, V(("n", "1"), ("mode", mode))));
        Assert.Equal("refused: task check: '11' for n is not a whole number from -2 to 10.", (await Request(f, V(("n", "11"), ("mode", "debug")))).Text);
        Assert.Equal("refused: task check: 'Debug' for mode is not one of its choices (debug, release).", (await Request(f, V(("n", "1"), ("mode", "Debug")))).Text);

        var ask = await Request(f, V(("n", "+07"), ("mode", "release")));
        Assert.Equal(RequestKind.Asked, ask.Kind);
        var ran = await f.Finish(await Approve(f, ask.AskId!.Value, always: true));
        Assert.Equal(["7", "release"], ArgsPrinted(ran)); // the number as a plain integer
        foreach (var (n, mode) in new[] { ("-2", "debug"), ("10", "release"), ("0", "debug") })
            Assert.Equal([n, mode], ArgsPrinted(await f.Finish(await Request(f, V(("n", n), ("mode", mode))))));
    }

    [Fact]
    public async Task AMissingOrExtraValue_OrAValueForATaskWithoutParameters_IsRefusedInOneSentence()
    {
        using var f = new TaskFixture();
        await SaveCheckAsync(f, TaskParam.Commit("commit"), TaskParam.Int("n", 1, 3));
        await f.SaveAsync(f.Def("plain"));
        var head = f.G("rev-parse", "HEAD");

        var none = await Request(f, null);
        AssertRefusedBeforeAnything(f, none);
        Assert.Equal("refused: task check: no value was given for commit (a commit of the task's repository: a sha of 7 to 40 hex characters, or a branch or tag of the team); "
            + "n (a whole number from 1 to 3): give values {name: value} for each of its parameters.", none.Text);
        AssertRefusedBeforeAnything(f, await Request(f, V(("commit", head))));
        var extra = await Request(f, V(("commit", head), ("n", "1"), ("branch", "x")));
        AssertRefusedBeforeAnything(f, extra);
        Assert.StartsWith("refused: task check: it has no parameter 'branch'; its parameters are commit (", extra.Text);

        var plain = await Request(f, V(("commit", head)), "plain");
        AssertRefusedBeforeAnything(f, plain, "plain");
        Assert.Contains("it has no parameters, so it takes no values", plain.Text);
        Assert.Equal(RequestKind.Asked, (await Request(f, new Dictionary<string, string>(), "plain")).Kind); // no values is fine without parameters
    }

    // ------------------------------------------------------------------ the request and Always allow

    [Fact]
    public async Task TheRequest_ShowsTheFilledArguments_TheirIndexes_AndTheParameters_AndRunsWithThem()
    {
        using var f = new TaskFixture();
        await SaveCheckAsync(f, TaskParam.Commit("commit"), TaskParam.Choice("mode", "debug", "release"));
        var head = f.G("rev-parse", "HEAD");

        var ask = await Request(f, V(("mode", "debug"), ("commit", head[..8])));
        Assert.Equal(RequestKind.Asked, ask.Kind);
        Assert.Contains($"with commit={head}, mode=debug", ask.Text);
        var detail = JsonNode.Parse(f.Svc.Store.Ask(ask.AskId!.Value)!.DetailJson!)!;
        Assert.Equal([StandInTask.ScriptArgument, ArgsScript, head, "debug"], detail["args"]!.AsArray().Select(a => a!.GetValue<string>()));
        Assert.Equal([2, 3], detail["paramArgs"]!.AsArray().Select(a => a!.GetValue<int>())); // a list, in the order of params
        Assert.Equal("""[{"name":"commit","kind":"commit"},{"name":"mode","kind":"choice","choices":["debug","release"]}]""", detail["params"]!.ToJsonString());
        Assert.EndsWith($"{ArgsScript} {head} debug", HostTaskRpc.AskTitle(f.Svc.Store.Ask(ask.AskId.Value)!)); // the bell's line

        // The window's list of requests carries the same detail.
        var asks = await Rpc(f, "tasks.asks", new JsonObject { ["teamId"] = f.TeamId });
        Assert.Equal("[2,3]", asks[0]!["detail"]!["paramArgs"]!.ToJsonString());

        var ran = await f.Finish(await Approve(f, ask.AskId.Value, always: false));
        Assert.Equal([head, "debug"], ArgsPrinted(ran));
        var runs = await Rpc(f, "tasks.runs", new JsonObject { ["teamId"] = f.TeamId });
        Assert.Equal($$"""{"commit":"{{head}}","mode":"debug"}""", runs[0]!["values"]!.ToJsonString());
        var wake = Assert.Single(f.Wakes, w => w.Run?.Id == ran.Id);
        Assert.Contains($"Values: commit={head}, mode=debug", wake.Text);
    }

    [Fact]
    public async Task AlwaysAllow_CoversANewCommitWithoutAsking_ButAPinnedFileChange_OrAParameterChange_AsksAgain()
    {
        using var f = new TaskFixture();
        await SaveCheckAsync(f);
        var first = f.G("rev-parse", "HEAD");

        var ask = await Request(f, V(("commit", first)));
        await f.Finish(await Approve(f, ask.AskId!.Value, always: true));

        // A new commit on the base branch that touches no pinned file: the standing approval covers it and its new value.
        f.Write("other.txt", "unpinned change");
        var second = f.Commit("unpinned");
        var started = await Request(f, V(("commit", second)));
        Assert.Equal(RequestKind.Started, started.Kind);
        Assert.Equal([second], ArgsPrinted(await f.Finish(started)));

        // The cover says so in the person's words.
        var cover = await f.Svc.AlwaysCoverAsync(f.TeamId, "check", Ct);
        Assert.Contains(cover.Lines, l => l.StartsWith("Any value of commit that passes its check", StringComparison.Ordinal));
        Assert.Single(cover.Params);

        // The script it runs (a pinned file) changed: it asks again, with the change shown.
        f.Write(ArgsScript, "print changed\nargs");
        var third = f.Commit("pinned");
        var again = await Request(f, V(("commit", third)));
        Assert.Equal(RequestKind.Asked, again.Kind);
        await f.Finish(await Approve(f, again.AskId!.Value, always: true));
        var older = await Request(f, V(("commit", first))); // an older commit passes as well
        Assert.Equal(RequestKind.Started, older.Kind);
        await f.Finish(older);

        // A changed parameter (another kind, same place) is another definition: the old approval does not cover it.
        var task = f.Svc.Store.Task(f.TeamId, "check")!;
        var approval = f.Svc.Store.Approval(task.Id)!;
        var resolved = (await f.Svc.PreviewAsync(f.TeamId, task.Def, Ct)).ProgramResolved!;
        Assert.Equal(approval.DefinitionHash, TaskPinning.Definition(f.TeamId, task.Def, resolved).Hash);
        Assert.NotEqual(approval.DefinitionHash, TaskPinning.Definition(f.TeamId, task.Def with { Params = [TaskParam.Choice("commit", "a")] }, resolved).Hash);
        Assert.NotEqual(approval.DefinitionHash, TaskPinning.Definition(f.TeamId, task.Def with { Args = [.. task.Def.Args, "x"] }, resolved).Hash);
        await f.SaveAsync(task.Def with { Params = [TaskParam.Choice("commit", "a", "b")] });
        Assert.Equal("asks", await f.Svc.ApprovalStateAsync(f.Svc.Store.Task(f.TeamId, "check")!, Ct));
        Assert.Equal(RequestKind.Asked, (await Request(f, V(("commit", "a")))).Kind);
    }

    [Fact]
    public async Task AChoiceThatNamesAFile_PinsThatFile()
    {
        using var f = new TaskFixture();
        f.Write("scripts/a.task", "print a");
        f.Write("scripts/b.task", "print b");
        f.Commit("two scripts");
        var def = HostTaskDef.Make("pick", StandInTask.ProgramName, [StandInTask.ScriptArgument, "{script}"]) with
        {
            Params = [TaskParam.Choice("script", "scripts/a.task", "scripts/b.task")],
        };
        var preview = await f.Svc.PreviewAsync(f.TeamId, def, Ct);
        Assert.Null(preview.Refusal);
        Assert.Equal(["scripts/a.task", "scripts/b.task"], preview.Pins!.Files.Select(p => p.Path).Order(StringComparer.Ordinal));

        await f.SaveAsync(def);
        var ask = await f.Svc.RequestAsync(f.TeamId, "pick", "run b", Ada, 1, 7, Ct, values: V(("script", "scripts/b.task")));
        var ran = await f.Finish(await Approve(f, ask.AskId!.Value, always: true));
        Assert.Contains("b", File.ReadAllLines(ran.LogPath!));

        f.Write("scripts/a.task", "print a changed");
        f.Commit("a changed");
        // The other choice's file changed: Always allow no longer covers the entry, whichever value is given.
        Assert.Equal(RequestKind.Asked, (await f.Svc.RequestAsync(f.TeamId, "pick", "run b", Ada, 1, 7, Ct, values: V(("script", "scripts/b.task")))).Kind);
    }

    [Fact]
    public async Task ARequestThatWentStale_IsReplacedWithTheSameResolvedValues_AndRunsTheCommitItShowed()
    {
        using var f = new TaskFixture();
        await SaveCheckAsync(f);
        var head = f.G("rev-parse", "HEAD");
        f.G("branch", "members/alpha/ada", head);
        var ask = await Request(f, V(("commit", "members/alpha/ada")));
        Assert.Equal(RequestKind.Asked, ask.Kind);
        // The request shows the full sha it resolved to, and runs that commit even if the branch moves meanwhile.
        f.Write("other.txt", "moved");
        var moved = f.Commit("moved");
        f.G("branch", "-f", "members/alpha/ada", moved);
        // The base branch moved too, so the request is replaced by a fresh one with the same values.
        var stale = await Approve(f, ask.AskId!.Value, always: false);
        Assert.Equal(RequestKind.Asked, stale.Kind);
        var fresh = JsonNode.Parse(f.Svc.Store.Ask(stale.AskId!.Value)!.DetailJson!)!;
        Assert.Equal($$"""{"commit":"{{head}}"}""", fresh["values"]!.ToJsonString());
        var ran = await f.Finish(await Approve(f, stale.AskId.Value, always: false));
        Assert.Equal([head], ArgsPrinted(ran));
    }

    // ------------------------------------------------------------------ the agent's tools

    [Fact]
    public async Task ProgramRequest_TakesParamsAndValues_AndRefusesFailingValuesWithoutLeavingAnEntry()
    {
        using var f = new TaskFixture();
        f.Write(ArgsScript, "args");
        f.Commit("args script");
        var head = f.G("rev-parse", "HEAD");
        JsonObject Call(JsonNode? values) => new()
        {
            ["program"] = StandInTask.ProgramName, ["args"] = new JsonArray(StandInTask.ScriptArgument, ArgsScript, "{commit}"),
            ["reason"] = "Test the team's commits on this computer.", ["name"] = "test-commit",
            ["params"] = new JsonArray(new JsonObject { ["name"] = "commit", ["kind"] = "commit" }), ["values"] = values,
        };

        var bad = await f.Svc.RequestProgramAsync(f.TeamId, HostTaskRpc.ReadRequest(Call(new JsonObject { ["commit"] = "--output=x" }), "program_request"), "Alpha/Manager", "manager", 1, 7, Ct);
        Assert.Equal(RequestKind.Refused, bad.Kind);
        Assert.Equal(HostTaskService.ValuesPrecondition, bad.Precondition);
        Assert.Empty(f.Svc.Store.Tasks(f.TeamId));
        Assert.Empty(f.Svc.Store.PendingAsks(f.TeamId));

        var missing = await f.Svc.RequestProgramAsync(f.TeamId, HostTaskRpc.ReadRequest(Call(null), "program_request"), "Alpha/Manager", "manager", 1, 7, Ct);
        Assert.Equal(RequestKind.Refused, missing.Kind);
        Assert.Empty(f.Svc.Store.Tasks(f.TeamId));

        var asked = await f.Svc.RequestProgramAsync(f.TeamId, HostTaskRpc.ReadRequest(Call(new JsonObject { ["commit"] = head[..7] }), "program_request"), "Alpha/Manager", "manager", 1, 7, Ct);
        Assert.Equal(RequestKind.Asked, asked.Kind);
        var entry = Assert.Single(f.Svc.Store.Tasks(f.TeamId));
        Assert.Equal("commit", Assert.Single(entry.Def.Params).Name);
        await f.Finish(await Approve(f, asked.AskId!.Value, always: true));

        // The same request again (another commit) is the same entry: Always allow runs it at once.
        f.Write("other.txt", "next");
        var next = f.Commit("next");
        var again = await f.Svc.RequestProgramAsync(f.TeamId, HostTaskRpc.ReadRequest(Call(new JsonObject { ["commit"] = next }), "program_request"), "Alpha/Manager", "manager", 1, 7, Ct);
        Assert.Equal(RequestKind.Started, again.Kind);
        Assert.Equal([next], ArgsPrinted(await f.Finish(again)));
        Assert.Single(f.Svc.Store.Tasks(f.TeamId));
    }

    [Fact]
    public void Shown_CutsALongValueWithAnEllipsis_AndNoGarbledCharacters()
    {
        var shown = TaskParams.Shown(new string('a', TaskParams.ShownValueLength + 10));
        Assert.EndsWith("\u2026'", shown);
        Assert.DoesNotContain("\u00e2", shown);
        Assert.Equal("'abc'", TaskParams.Shown("abc"));
    }

    [Fact]
    public void TheTools_TakeValues_AndRefuseValuesOfTheWrongShape()
    {
        var request = HostTaskRpc.RequestToolDefinition("program_request", forConcierge: false);
        var props = request["inputSchema"]!["properties"]!.AsObject();
        Assert.True(props.ContainsKey("params"));
        Assert.True(props.ContainsKey("values"));
        Assert.Contains("not one program per commit", request["description"]!.GetValue<string>());
        var concierge = Yawble.Core.Concierge.ConciergeHostTasks.Tools().Single(t => t["name"]!.GetValue<string>() == Yawble.Core.Concierge.ConciergeHostTasks.RunTool);
        Assert.True(concierge["inputSchema"]!["properties"]!.AsObject().ContainsKey("values"));
        Assert.Contains("not one program per commit", Yawble.Core.Concierge.ConciergePrompt.Role);

        Assert.Equal(new Dictionary<string, string> { ["commit"] = "abc1234", ["n"] = "5", ["x"] = "5.0" },
            TaskParams.ParseValues(JsonNode.Parse("""{"commit":"abc1234","n":5,"x":5.0}""")));
        Assert.Null(TaskParams.ParseValues(null));
        Assert.Throws<ArgumentException>(() => TaskParams.ParseValues(new JsonArray("x")));
        Assert.Throws<ArgumentException>(() => TaskParams.ParseValues(new JsonObject { ["n"] = true }));
        Assert.Throws<ArgumentException>(() => TaskParams.ParseValues(new JsonObject { ["n"] = new JsonArray() }));
        Assert.Throws<ArgumentException>(() => TaskParams.ParseValues(new JsonObject { ["n"] = null }));
        Assert.Throws<ArgumentException>(() => TaskParams.Parse(new JsonObject()));
        Assert.Throws<ArgumentException>(() => TaskParams.Parse(new JsonArray(new JsonObject { ["name"] = "n", ["kind"] = "int", ["min"] = "low" })));
        Assert.Throws<ArgumentException>(() => TaskParams.Parse(new JsonArray(new JsonObject { ["name"] = "m", ["kind"] = "choice", ["choices"] = new JsonArray(1) })));
        Assert.Throws<ArgumentException>(() => HostTaskRpc.ReadRequest(new JsonObject { ["program"] = "x", ["reason"] = "y", ["values"] = "commit=abc" }, "program_request"));
    }
}
