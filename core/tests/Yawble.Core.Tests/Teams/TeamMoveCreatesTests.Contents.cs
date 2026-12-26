using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Link;
using Yawble.Core.Storage;
using Yawble.Core.Teams;

namespace Yawble.Core.Tests.Teams;

/// <summary>What the old computer's preview says for the person who decides: the name, the size, and what comes along.</summary>
public partial class TeamMoveCreatesTests
{
    private const string Never = "never-in-an-answer";

    /// <summary>The dialog's question: no move has begun, so there is no move id.</summary>
    private static Task<JsonObject> AskSource(Move m, params (string, JsonNode?)[] more)
    {
        var message = m.Message("teams.movePreview", [("role", "source"), .. more]);
        message.Remove("moveId");
        return m.SourceLink.HandleAsync(message, Ct);
    }

    /// <summary>The question of a running move.</summary>
    private static Task<JsonObject> AskSourceRunning(Move m) => m.ToSource("teams.movePreview", ("role", "source"));

    private static string Text(JsonNode? node) => node!.GetValue<string>();

    /// <summary>A script the team uses; returns the id of its member.</summary>
    private static long AddScript(Move m, string name, string member, string settings = "{}")
    {
        var script = m.Source.Sql($"INSERT INTO scripts (key, name, description, created_at, updated_at) VALUES ($k, $n, $d, {MoveRig.At})", ("$k", member), ("$n", name), ("$d", Never));
        var id = m.Source.Sql("INSERT INTO members (team_id, name, role, kind, settings, instructions, created_at) VALUES ($t, $n, 'member', 'script', $s, $i, 't')",
            ("$t", m.TeamId), ("$n", member), ("$s", settings), ("$i", Never));
        m.Source.Sql("INSERT INTO script_uses (script_id, team_id, member_id, created_at) VALUES ($s, $t, $m, 't')", ("$s", script), ("$t", m.TeamId), ("$m", id));
        return id;
    }

    /// <summary>A trigger that never comes due in the test.</summary>
    private static void AddTrigger(Move m, long member, string kind, bool on = true, long? every = null, string? cron = null, string? at = null, string? ev = null,
        string? root = null, string? path = null, string? glob = null, string? fireOn = null) =>
        m.Source.Sql($"""
            INSERT INTO triggers (team_id, member_id, name, kind, interval_sec, cron, timezone, fire_at, instruction, enabled, event_name, watch_root, watch_path, watch_glob, fire_on, created_at, updated_at)
            VALUES ($t, $m, $never, $k, $iv, $cron, $tz, $at, $never, $on, $ev, $wr, $wp, $wg, $fo, {MoveRig.At})
            """, ("$t", m.TeamId), ("$m", member), ("$never", Never), ("$k", kind), ("$iv", every), ("$cron", cron), ("$tz", cron is null ? null : "Etc/UTC"), ("$at", at),
            ("$on", on ? 1 : 0), ("$ev", ev), ("$wr", root), ("$wp", path), ("$wg", glob), ("$fo", fireOn));

    private static string SourceRoot(Move m)
    {
        using var c = Db.Open(m.Source.Db.ConnectionString);
        return StoredPaths.TeamRoot(c, m.Source.Root, m.TeamId)!;
    }

    private static void AddRepo(Move m, string name, string branch, bool writable = true, bool there = true)
    {
        var path = Path.Combine(m.Source.Root, Never, name[..Math.Min(name.Length, 20)] + Guid.NewGuid().ToString("N")[..6]);
        if (there) Directory.CreateDirectory(path);
        m.Source.Sql("INSERT INTO team_extra_repos (team_id, name, path, writable, base_branch, source, created_at) VALUES ($t, $n, $p, $w, $b, $s, 't')",
            ("$t", m.TeamId), ("$n", name), ("$p", path), ("$w", writable ? 1 : 0), ("$b", branch), ("$s", $"https://user:{Never}@git.example/{name}"));
    }

    [Fact]
    public async Task TheOldComputersPreview_SaysWhatComesAlong_AndNothingPrivate_AlsoWithoutTheConfirmedWords()
    {
        var m = await NewMove();
        m.SourceConfirmed = false;
        m.Source.Sql("UPDATE members SET hire_role = 'Developer', instructions = $i WHERE name = 'Ada'", ("$i", Never));
        AddRepo(m, "helpdesk", "develop");
        AddRepo(m, "reference", "main", writable: false);
        AddRepo(m, "gone", "main", there: false);
        AddScript(m, "Zero triggers", "zero");
        var mail = AddScript(m, "Check mail", "check-mail", $$"""{"password":"{{Never}}"}""");
        AddTrigger(m, mail, "every", every: 300);
        AddTrigger(m, mail, "cron", on: false, cron: "0 9 * * 1-5");
        AddTrigger(m, mail, "once", at: "2027-01-02T03:04:05.0000000Z");
        AddTrigger(m, mail, "event", ev: "web.pr*");
        AddTrigger(m, mail, "folder", every: 60, root: "host", path: $@"C:\{Never}\inbox", glob: $"*.{Never}", fireOn: "any");
        AddTrigger(m, mail, "folder", on: false, root: "documents", path: Never, glob: Never, fireOn: "added");
        foreach (var (state, archived) in new[] { ("pending", false), ("ready", false), ("declared", false), ("implemented", false), ("ready", true) })
            m.Source.Sql($"INSERT INTO backlog_items (team, team_id, title, state, position, archived_at, created_at, updated_at) VALUES ('Alpha', $t, $n, $s, 1, $a, {MoveRig.At})",
                ("$t", m.TeamId), ("$n", Never), ("$s", state), ("$a", archived ? "t" : null));
        m.Source.Sql($"INSERT INTO backlog_items (title, position, created_at, updated_at) VALUES ('no team''s', 1, {MoveRig.At})");
        foreach (var (lane, cleared) in new[] { ("todo", false), ("in-progress", false), ("blocked", false), ("done", false), ("done", true) })
            m.Source.Sql($"INSERT INTO board_cards (team, team_id, title, lane, cleared_at, created_at, updated_at) VALUES ('Alpha', $t, $n, $l, $c, {MoveRig.At})",
                ("$t", m.TeamId), ("$n", Never), ("$l", lane), ("$c", cleared ? "t" : null));
        // Open, ended, and ended but told something after its end.
        foreach (var (id, end, told) in new (long, long?, long)[] { (90001, null, 1), (90002, 5, 1), (90003, 5, 6) })
        {
            m.Source.Sql("INSERT INTO deliverable_heads (id, first_at, last_at, n, max_seq, last_end, last_instr) VALUES ($i, 't', 't', 1, 9, $e, $l)", ("$i", id), ("$e", end), ("$l", told));
            m.Source.Sql("INSERT INTO deliverable_teams (team, deliverable, team_id) VALUES ('alpha', $i, $t)", ("$i", id), ("$t", m.TeamId));
        }

        var answer = await AskSource(m);

        Assert.True(answer["ok"]!.GetValue<bool>());
        Assert.Equal("Alpha", Text(answer["teamName"]));
        Assert.Contains(answer["members"]!.AsArray(), a => Text(a!["name"]) == "Ada" && Text(a["role"]) == "Developer");
        Assert.Contains(answer["members"]!.AsArray(), a => Text(a!["role"]) == "manager");
        Assert.DoesNotContain(Names(answer["members"]), n => n is "zero" or "check-mail");
        Assert.Equal(answer["members"]!.AsArray().Count, answer["membersTotal"]!.GetValue<int>());
        Assert.Equal("""[{"name":"helpdesk","branch":"develop"}]""", answer["repositories"]!.ToJsonString());
        Assert.Equal((1, 1), (answer["repositoriesTotal"]!.GetValue<int>(), answer["repos"]!.GetValue<int>()));
        Assert.Equal(["Check mail", "Zero triggers"], Names(answer["scripts"]));
        Assert.Equal(2, answer["scriptsTotal"]!.GetValue<int>());
        Assert.Empty(answer["scripts"]![1]!["triggers"]!.AsArray());
        var triggers = answer["scripts"]![0]!["triggers"]!.AsArray();
        Assert.All(triggers, t => Assert.Equal("schedule", Text(t!["kind"])));
        var texts = triggers.Select(t => Text(t!["text"])).ToList();
        Assert.Equal("every 5 minutes", texts[0]);
        Assert.Equal("on the cron schedule \"0 9 * * 1-5\" (Etc/UTC) (off)", texts[1]);
        Assert.StartsWith("once, at 2027-01-", texts[2]);
        Assert.Equal(["whenever the event web.pr* is published", "when files are added, changed or removed in a folder (looked at every minute)"], texts[3..5]);
        Assert.StartsWith("when files are added in a folder (", texts[5]);
        Assert.EndsWith(" (off)", texts[5]);
        Assert.Equal("""{"backlog":3,"openDeliverables":2,"openCards":3,"running":0}""", answer["work"]!.ToJsonString());
        Assert.False(answer.ContainsKey("linkEntries"));

        foreach (var text in new[] { answer.ToJsonString(), string.Join("\n", m.LinkLog), m.Source.AllLog })
        {
            Assert.DoesNotContain(Never, text);
            AssertNoValue(text);
        }
        Assert.DoesNotContain("\"" + KeyOfAlpha(m) + "\"", answer.ToJsonString());
        Assert.DoesNotContain(m.Source.Root, answer.ToJsonString().Replace(@"\\", @"\"));
    }

    [Fact]
    public async Task TheOldComputersPreview_NamesTheTeamsOwnRepository_Main()
    {
        var m = await NewMove();
        var path = Path.Combine(SourceRoot(m), "own-" + Never);
        Directory.CreateDirectory(path);
        m.Source.Sql("INSERT OR REPLACE INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($t, $p, 1, 'trunk', 't')", ("$t", m.TeamId), ("$p", path));
        AddRepo(m, "a-tool", "main");
        var answer = await AskSource(m);
        Assert.Equal("""[{"name":"main","branch":"trunk"},{"name":"a-tool","branch":"main"}]""", answer["repositories"]!.ToJsonString());
        Assert.Equal(answer["repoNames"]!.ToJsonString(), new JsonArray([.. Names(answer["repositories"]).Select(n => (JsonNode?)n)]).ToJsonString());
    }

    [Fact]
    public async Task TheOldComputersPreview_OfATeamWithNothing_HasEmptyLists_AndZeros()
    {
        var m = await NewMove();
        m.Source.Sql("DELETE FROM members WHERE team_id = $t", ("$t", m.TeamId));
        var answer = await AskSource(m);
        foreach (var list in new[] { "members", "repositories", "scripts" })
        {
            Assert.Empty(answer[list]!.AsArray());
            Assert.Equal(0, answer[list + "Total"]!.GetValue<int>());
        }
        Assert.Equal("""{"backlog":0,"openDeliverables":0,"openCards":0,"running":0}""", answer["work"]!.ToJsonString());
        Assert.Equal(0, answer["size"]!["estimateBytes"]!.GetValue<long>());
    }

    [Fact]
    public async Task TheOldComputersPreview_CutsEachListAndText_AtItsCap_AndCountsEverything()
    {
        var m = await NewMove();
        m.Source.Sql("DELETE FROM members WHERE team_id = $t", ("$t", m.TeamId));
        const string pair = "\U0001F600";
        // At the cap, one over, and one whose cap falls inside a character of two halves.
        string[] names = [new('a', 100), new('b', 101), new string('c', 99) + pair];
        foreach (var (name, role) in names.Zip([new string('r', 40), new string('s', 41), new string('t', 39) + pair]))
            m.Source.Sql("INSERT INTO members (team_id, name, role, hire_role, created_at) VALUES ($t, $n, 'member', $r, 't')", ("$t", m.TeamId), ("$n", name), ("$r", role));
        Many(197, "INSERT INTO members (team_id, name, role, created_at) SELECT $t, 'm' || i, 'member', 't' FROM n");
        AddRepo(m, "a" + new string('a', 199), new string('x', 200));
        AddRepo(m, "b" + new string('b', 200), new string('y', 201));
        AddRepo(m, "c" + new string('c', 198) + pair, new string('z', 199) + pair);
        for (var i = 0; i < 97; i++) AddRepo(m, $"d{i:000}", "main");
        var scripts = names.Select((n, i) => AddScript(m, n, "s" + i)).ToList();
        for (var i = 0; i < 97; i++) AddScript(m, $"d{i:000}", "t" + i);
        for (var i = 0; i < 10; i++) AddTrigger(m, scripts[0], "every", every: 60 + i);
        for (var i = 0; i < 11; i++) AddTrigger(m, scripts[1], "every", every: 60 + i);
        // The words around an event's name take 32 characters.
        foreach (var length in new[] { 68, 69 }) AddTrigger(m, scripts[2], "event", ev: new string('e', length));
        foreach (var length in new[] { 62, 63 }) AddTrigger(m, scripts[2], "event", on: false, ev: new string('e', length));
        AddTrigger(m, scripts[2], "event", on: false, ev: new string('e', 74) + pair);

        var full = await AskSource(m);

        Assert.Equal((200, 200), (full["members"]!.AsArray().Count, full["membersTotal"]!.GetValue<int>()));
        Assert.Equal([names[0], new string('b', 100), new string('c', 99)], Names(full["members"])[..3]);
        Assert.Equal([new string('r', 40), new string('s', 40), new string('t', 39)], Names(full["members"], "role")[..3]);
        Assert.Equal((100, 100), (full["repositories"]!.AsArray().Count, full["repositoriesTotal"]!.GetValue<int>()));
        Assert.Equal([200, 200, 199], Names(full["repositories"])[..3].Select(n => n.Length));
        Assert.Equal([200, 200, 199], Names(full["repositories"], "branch")[..3].Select(n => n.Length));
        Assert.Equal((100, 100), (full["scripts"]!.AsArray().Count, full["scriptsTotal"]!.GetValue<int>()));
        Assert.Equal([names[0], new string('b', 100), new string('c', 99)], Names(full["scripts"])[..3]);
        Assert.Equal([10, 10, 5], full["scripts"]!.AsArray().Take(3).Select(s => s!["triggers"]!.AsArray().Count));
        var texts = Names(full["scripts"]![2]!["triggers"], "text");
        Assert.Equal([100, 100, 100, 100, 99], texts.Select(t => t.Length));
        Assert.EndsWith(" is published", texts[0]);
        Assert.EndsWith(" is publishe", texts[1]);
        Assert.EndsWith(" is published (off)", texts[2]);
        Assert.EndsWith(" is publishe (off)", texts[3]);
        Assert.EndsWith("e (off)", texts[4]);

        Many(1, "INSERT INTO members (team_id, name, role, created_at) SELECT $t, 'over', 'member', 't' FROM n");
        AddRepo(m, "over", "main");
        AddScript(m, "over", "over-script");
        var over = await AskSource(m);
        Assert.Equal((200, 201), (over["members"]!.AsArray().Count, over["membersTotal"]!.GetValue<int>()));
        Assert.Equal((100, 101), (over["repositories"]!.AsArray().Count, over["repositoriesTotal"]!.GetValue<int>()));
        Assert.Equal((100, 101), (over["scripts"]!.AsArray().Count, over["scriptsTotal"]!.GetValue<int>()));

        void Many(int count, string insert) =>
            m.Source.Sql($"WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < {count}) {insert}", ("$t", m.TeamId));
    }

    [Theory]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(99)]
    public void ACut_NeverLeavesHalfACharacter(int before)
    {
        var cut = TeamMoveContents.Cut(new string('n', before - 1) + "\U0001F600", 100);
        Assert.Equal(before == 99 ? 100 : before == 100 ? 99 : 100, cut.Length);
        Assert.False(char.IsHighSurrogate(cut[^1]));
    }

    [Fact]
    public async Task APartThatCannotBeRead_IsLeftOut_AndOnlyItsKindIsLogged()
    {
        var m = await NewMove();
        AddTrigger(m, AddScript(m, "Check mail", "check-mail"), "once", at: Never);
        m.Out.MeasureWith = (_, _, _) => throw new IOException(Never);

        var answer = await AskSource(m);

        Assert.True(answer["ok"]!.GetValue<bool>());
        foreach (var gone in new[] { "scripts", "scriptsTotal", "size" }) Assert.False(answer.ContainsKey(gone), gone);
        foreach (var kept in new[] { "teamName", "members", "membersTotal", "repositories", "repositoriesTotal", "work", "needs" }) Assert.True(answer.ContainsKey(kept), kept);
        Assert.Contains(m.Source.Log, l => l.Contains("scripts left out") && l.Contains("(FormatException)"));
        Assert.Contains(m.Source.Log, l => l.Contains("size left out") && l.Contains("(IOException)"));
        Assert.DoesNotContain(Never, m.Source.AllLog + string.Join("\n", m.LinkLog) + answer.ToJsonString());
    }

    // ------------------------------------------------------------------ the size

    [Fact]
    public async Task TheSize_IsTheOneOfTheTeamsData()
    {
        var m = await NewMove();
        var root = SourceRoot(m);
        foreach (var (file, bytes) in new[]
                 {
                     ("documents/a.md", 3), ("documents/sub/b.md", 5), ("shared.git/team.bundle", 7), ("reference/x/f", 11), ("members/Ada/repo/f.cs", 13), ("members/Ada/home/t/b", 17),
                     ("members/Ada/home/proj/bin/b.dll", 19), ("members/Gone/home/big", 23), ("loose.txt", 1000),
                 })
        {
            var path = Path.Combine([root, .. file.Split('/')]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, new string('x', bytes));
        }
        AddRepo(m, "helpdesk", "main");
        using (var c = Db.Open(m.Source.Db.ConnectionString))
            File.WriteAllText(Path.Combine(c.ScalarString("SELECT path FROM team_extra_repos;")!, "code.cs"), new string('x', 29));

        var size = (await AskSource(m))["size"]!;

        var data = await m.Source.Engine.DataDiagnosticsAsync(m.TeamId, Ct);
        Assert.Equal(data.Profiles.Single().EstimateBytes, size["estimateBytes"]!.GetValue<long>());
        Assert.Equal(3 + 5 + 29, size["estimateBytes"]!.GetValue<long>());
        Assert.Equal(data.Files.Sum(f => f.Bytes), size["fileBytes"]!.GetValue<long>());
        Assert.Equal(data.Groups.Sum(g => g.Bytes), size["dbBytes"]!.GetValue<long>());
        Assert.True(size["dbBytes"]!.GetValue<long>() > 0);
    }

    [Fact]
    public async Task TheSize_IsKeptForAMinute_ForEachTeam()
    {
        var m = await NewMove();
        var clock = new FixedClock(DateTimeOffset.UtcNow);
        int measured = 0, walked = 0;
        m.Out.Sizes.Clock = m.Out.FileSizes.Clock = clock;
        m.Out.MeasureWith = (_, _, _) => new MoveSize(++measured, 3);
        m.Out.MeasureFilesWith = (_, _) => new MoveFiles(10 + ++walked);
        async Task<string> Size() => (await AskSource(m))["size"]!.ToJsonString();
        const string first = """{"dbBytes":1,"fileBytes":11,"estimateBytes":3}""";

        Assert.Equal(first, await Size());
        clock.Now += TimeSpan.FromSeconds(59);
        Assert.Equal(first, await Size());
        clock.Now += TimeSpan.FromSeconds(1);
        Assert.Equal("""{"dbBytes":2,"fileBytes":12,"estimateBytes":3}""", await Size());

        var other = await m.Source.Engine.CreateTeamAsync("Beta", ct: Ct);
        var uid = (await m.Source.Engine.TeamKeysAsync(Ct)).Single(k => k.TeamId == other).Uid;
        Assert.Equal("""{"dbBytes":3,"fileBytes":13,"estimateBytes":3}""", (await m.Out.PreviewAsync(uid, Ct))["size"]!.ToJsonString());
    }

    [Fact]
    public async Task AFolderThatTakesTooLong_IsLeftOutOfTheSizeAlone_AndIsTriedAgainSooner()
    {
        var m = await NewMove();
        var clock = new FixedClock(DateTimeOffset.UtcNow);
        Assert.Equal(TimeSpan.FromSeconds(3), m.Out.FileSizes.Limit);
        m.Out.FileSizes.Limit = TimeSpan.FromMilliseconds(100);
        m.Out.FileSizes.Clock = m.Out.Sizes.Clock = clock;
        m.Out.MeasureWith = (_, _, _) => new MoveSize(1, 3);
        using var hang = new ManualResetEventSlim();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        m.Out.MeasureFilesWith = (_, stop) =>
        {
            Interlocked.Increment(ref started);
            stop.Register(() => stopped.TrySetResult());
            hang.Wait(CancellationToken.None);
            return new MoveFiles(2);
        };
        const string partial = """{"dbBytes":1,"estimateBytes":3}""", whole = """{"dbBytes":1,"fileBytes":2,"estimateBytes":3}""";
        try
        {
            Assert.Equal(partial, (await AskSource(m))["size"]!.ToJsonString());
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
            // While that walk hangs no second one is started, however long ago it was.
            clock.Now += TimeSpan.FromHours(1);
            Assert.Equal(partial, (await AskSource(m))["size"]!.ToJsonString());
            Assert.Equal(1, started);
        }
        finally { hang.Set(); }
        var again = partial;
        for (var i = 0; i < 100 && again == partial; i++)
        {
            clock.Now += TimeSpan.FromSeconds(15);
            again = (await AskSource(m))["size"]!.ToJsonString();
            if (again == partial) await Task.Delay(10, Ct);
        }
        Assert.Equal(whole, again);
    }

    [Fact]
    public async Task AFolderThatCannotBeMeasured_IsLeftOutOfTheSizeAlone_AndOnlyItsKindIsLogged()
    {
        var m = await NewMove();
        m.Out.MeasureFilesWith = (_, _) => throw new IOException(Never);
        var answer = await AskSource(m);
        Assert.Equal(["dbBytes", "estimateBytes"], answer["size"]!.AsObject().Select(p => p.Key));
        Assert.Contains(m.Source.Log, l => l.Contains("the size of its folder left out") && l.Contains("(IOException)"));
        Assert.DoesNotContain(Never, m.Source.AllLog + answer.ToJsonString());
    }

    [Fact]
    public async Task ASizeThatTakesTooLong_IsLeftOut_AndItsWorkIsStopped()
    {
        var m = await NewMove();
        var clock = new FixedClock(DateTimeOffset.UtcNow);
        Assert.Equal(TimeSpan.FromSeconds(3), m.Out.Sizes.Limit);
        m.Out.Sizes.Limit = TimeSpan.FromMilliseconds(100);
        m.Out.Sizes.Clock = clock;
        using var hang = new ManualResetEventSlim();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        m.Out.MeasureWith = (_, _, stop) =>
        {
            Interlocked.Increment(ref started);
            stop.Register(() => stopped.TrySetResult());
            hang.Wait(CancellationToken.None);
            return new MoveSize(1, 3);
        };
        m.Out.MeasureFilesWith = (_, _) => new MoveFiles(2);
        try
        {
            var answer = await AskSource(m);
            Assert.True(answer["ok"]!.GetValue<bool>());
            Assert.False(answer.ContainsKey("size"));
            Assert.True(answer.ContainsKey("work"));
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            // While that work hangs, nothing new is started for the team, however long ago it was.
            clock.Now += TimeSpan.FromHours(1);
            Assert.False((await AskSource(m)).ContainsKey("size"));
            Assert.Equal(1, started);
        }
        finally { hang.Set(); }

        // Once it has ended it is tried again.
        JsonObject again = [];
        for (var i = 0; i < 100 && !again.ContainsKey("size"); i++)
        {
            clock.Now += TimeSpan.FromSeconds(15);
            again = await AskSource(m);
            if (!again.ContainsKey("size")) await Task.Delay(10, Ct);
        }
        Assert.Equal("""{"dbBytes":1,"fileBytes":2,"estimateBytes":3}""", again["size"]!.ToJsonString());
    }

    // ------------------------------------------------------------------ the bytes of a running move

    [Fact]
    public async Task OnlyARunningMove_WalksTheFolders_AndItLeavesOutWhatIsForTheDialog()
    {
        var m = await NewMove();
        int walks = 0, sizes = 0, folders = 0;
        m.Out.WalkWith = _ => { walks++; return 42; };
        m.Out.MeasureWith = (_, _, _) => { sizes++; return new MoveSize(1, 3); };
        m.Out.MeasureFilesWith = (_, _) => { folders++; return new MoveFiles(2); };

        var dialog = await AskSource(m);
        Assert.False(dialog.ContainsKey("bytesEstimate"));
        Assert.True(dialog.ContainsKey("size"));
        Assert.Equal((0, 1, 1), (walks, sizes, folders));

        var running = await AskSourceRunning(m);
        Assert.Equal(42, running["bytesEstimate"]!.GetValue<long>());
        Assert.Equal((1, 1, 1), (walks, sizes, folders));
        foreach (var gone in new[] { "size", "members", "membersTotal", "repositories", "repositoriesTotal", "scripts", "scriptsTotal", "work" }) Assert.False(running.ContainsKey(gone), gone);
        foreach (var both in new[] { "app", "teamName", "runsNow", "repos", "tables", "needs", "repoNames" }) Assert.Equal(dialog[both]!.ToJsonString(), running[both]!.ToJsonString());

        // Never kept: the next ask counts again.
        await AskSourceRunning(m);
        Assert.Equal(2, walks);
    }

    [Fact]
    public async Task ARunningMovesBytes_AreThoseOfTheTeamsFolder_ItsTranscripts_AndEachRepository()
    {
        var m = await NewMove();
        var root = SourceRoot(m);
        var before = (await AskSourceRunning(m))["bytesEstimate"]!.GetValue<long>();
        var own = Path.Combine(root, "own");
        var transcripts = Path.Combine(m.Source.Root, "data", "transcripts", TeamRepos.Segment("Alpha"));
        m.Source.Sql("INSERT OR REPLACE INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($t, $p, 1, 'main', 't')", ("$t", m.TeamId), ("$p", own));
        AddRepo(m, "helpdesk", "main");
        AddRepo(m, "reference", "main", writable: false);
        AddRepo(m, "gone", "main", there: false);
        string added, reference;
        using (var c = Db.Open(m.Source.Db.ConnectionString))
        {
            added = c.ScalarString("SELECT path FROM team_extra_repos WHERE name = 'helpdesk';")!;
            reference = c.ScalarString("SELECT path FROM team_extra_repos WHERE name = 'reference';")!;
        }
        Put(Path.Combine(root, "documents", "a.md"), 3);
        Put(Path.Combine(root, "loose.txt"), 5);
        Put(Path.Combine(own, "src", "code.cs"), 7);
        Put(Path.Combine(transcripts, "run", "1.jsonl"), 11);
        Put(Path.Combine(added, "src", "tool.cs"), 13);
        Put(Path.Combine(reference, "not-counted.cs"), 1000);

        var answer = await AskSourceRunning(m);

        // The team's own repository lies in the team's folder and is counted in both, as it always was.
        Assert.Equal(before + 3 + 5 + (2 * 7) + 11 + 13, answer["bytesEstimate"]!.GetValue<long>());
        Assert.Equal(Under(root) + Under(transcripts) + Under(own) + Under(added), answer["bytesEstimate"]!.GetValue<long>());
        Assert.Equal((2, """["main","helpdesk"]"""), (answer["repos"]!.GetValue<int>(), answer["repoNames"]!.ToJsonString()));

        static long Under(string dir) => new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        static void Put(string path, int bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, new string('x', bytes));
        }
    }

    [Fact]
    public async Task WhileTheWalkOfARunningMoveHangs_TheEngineGoesOn_AndAskingAgainStartsNoSecondOne()
    {
        var m = await NewMove();
        using var hang = new ManualResetEventSlim();
        var walking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var walks = 0;
        m.Out.WalkWith = _ =>
        {
            Interlocked.Increment(ref walks);
            walking.TrySetResult();
            hang.Wait(CancellationToken.None);
            return 42;
        };
        Task<JsonObject> first, second;
        try
        {
            first = AskSourceRunning(m);
            await walking.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);

            // Each of these goes through the engine's gate.
            Assert.NotNull(await m.Source.Engine.FindTeamByUidAsync(Guid.Parse(m.Uid), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
            await m.Source.Engine.AddMemberAsync("Alpha", "Ben", ct: Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            Assert.True((await AskSource(m).WaitAsync(TimeSpan.FromSeconds(10), Ct)).ContainsKey("work"));

            second = AskSourceRunning(m);
            Assert.NotSame(second, await Task.WhenAny(first, second, Task.Delay(300, Ct)));
            Assert.False(first.IsCompleted);
        }
        finally { hang.Set(); }
        Assert.Equal(42, (await first)["bytesEstimate"]!.GetValue<long>());
        Assert.Equal(42, (await second)["bytesEstimate"]!.GetValue<long>());
        Assert.Equal(1, walks);
    }

    [Fact]
    public async Task TheMeasuring_StopsWhenItIsTold()
    {
        var m = await NewMove();
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();
        Assert.ThrowsAny<OperationCanceledException>(() => m.Source.Engine.MeasureMoveSize(m.TeamId, "Alpha", stop.Token));
        var folder = Path.Combine(_dir, "folder");
        Directory.CreateDirectory(Path.Combine(folder, "documents"));
        File.WriteAllText(Path.Combine(folder, "documents", "a"), "x");
        Assert.ThrowsAny<OperationCanceledException>(() => TeamDataDiagnostics.FolderBytes(folder, stop.Token));
        Directory.CreateDirectory(Path.Combine(SourceRoot(m), "documents"));
        File.WriteAllText(Path.Combine(SourceRoot(m), "documents", "a"), "x");
        Assert.ThrowsAny<OperationCanceledException>(() => m.Source.Engine.MeasureMoveFiles(m.TeamId, stop.Token));
    }

    // ------------------------------------------------------------------ the version

    [Fact]
    public async Task BothComputers_SayTheirVersion_AndThatTheyAnswerTheDialog()
    {
        var m = await NewMove();
        m.SourceConfirmed = m.TargetConfirmed = false;
        foreach (var answer in new[] { await AskSource(m), await AskFits(m, null) })
        {
            var app = answer["app"]!.AsObject();
            Assert.Equal(["dialog", "schema", "version"], app.Select(p => p.Key).Order(StringComparer.Ordinal));
            Assert.Equal(1, app["dialog"]!.GetValue<int>());
            // The number of the newest migration that this app has, which its own database holds too.
            using var c = Db.Open(m.Source.Db.ConnectionString);
            var newest = c.ScalarString("SELECT max(name) FROM schema_migrations;")!;
            Assert.Equal(newest[..4], app["schema"]!.GetValue<int>().ToString("0000", System.Globalization.CultureInfo.InvariantCulture));
            Assert.StartsWith(Text(app["version"]), CoreInfo.Version);
            Assert.InRange(Text(app["version"]).Length, 1, 40);
        }
        Assert.Equal(new string('v', 40), Text(TeamMoveContents.App(new string('v', 40))["version"]));
        Assert.Equal(new string('v', 40), Text(TeamMoveContents.App(new string('v', 41))["version"]));

        // A team that is not here: nothing but that.
        var gone = await m.SourceLink.HandleAsync(new JsonObject { ["type"] = "teams.movePreview", ["id"] = "r2", ["role"] = "source", ["teamUid"] = Guid.NewGuid().ToString("D") }, Ct);
        Assert.Equal(["found", "id", "ok", "type"], gone.Select(p => p.Key).Order(StringComparer.Ordinal));
    }

    // ------------------------------------------------------------------ Team moves off

    [Theory]
    [InlineData("source")]
    [InlineData("target")]
    public async Task WithTeamMovesOff_ThePreviewSaysNothing(string role)
    {
        var m = await NewMove();
        var off = new TeamMoveLink(m.Out, () => false, null, m.In, () => true);
        var answer = await off.HandleAsync(m.Message("teams.movePreview", ("role", role), ("name", "Alpha")), Ct);
        Assert.Equal("not_allowed", Text(answer["reason"]));
        Assert.Equal(["id", "ok", "reason", "type"], answer.Select(p => p.Key).Order(StringComparer.Ordinal));
    }
}
