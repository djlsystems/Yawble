using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Ui.Routes;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// Export profiles: essentials is the default and carries no history, no member clone and no member home but the files
/// ticked; each optional part and its day limit; the manifest, the preview JSON and the diagnostics say so; an exported home
/// file imports through the real import. Fakes only: no git.
/// </summary>
public class TeamExportProfileTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Path.Combine(TestTemp.Root, "yawble-export-profile-" + Guid.NewGuid().ToString("N"));
    private readonly List<IDisposable> _owned = [];

    public TeamExportProfileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var d in _owned) d.Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    /// <summary>A fake git: a bundle is a small file, a restore makes the folder, a member clone writes its branch.</summary>
    private sealed class FakeGit : ITeamRepoBundler, IMemberCloneMaker
    {
        public List<MemberClonePlan> Clones { get; } = [];

        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle of " + Path.GetFileName(repoPath));
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, null);
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => Directory.CreateDirectory(destPath);

        public void CloneMember(MemberClonePlan plan, CancellationToken ct)
        {
            Directory.CreateDirectory(plan.ClonePath);
            File.WriteAllText(Path.Combine(plan.ClonePath, "BRANCH"), plan.Branch);
            Clones.Add(plan);
        }
    }

    private sealed record Computer(string Root, TempDb Db, BusEngine Engine, FakeGit Git)
    {
        public void Exec(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            c.Exec(sql, args);
        }

        public string? Text(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            return c.ScalarString(sql, args);
        }

        public long Long(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            return c.ScalarLong(sql, args);
        }
    }

    private async Task<Computer> NewComputer(string name)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var git = new FakeGit();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, new ScriptedRunner(),
            new BusOptions { SafetyPoll = TimeSpan.FromMilliseconds(100), IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = git };
        await engine.StartAsync(Ct);
        _owned.Add(db);
        _owned.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Computer(root, db, engine, git);
    }

    private static void Put(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string Iso(DateTimeOffset at) => at.ToString("O", System.Globalization.CultureInfo.InvariantCulture);

    private sealed record Alpha(Computer Pc, long Id, string TeamRoot, string Transcripts);

    /// <summary>
    /// Alpha with Ada: a document, the team's repository, Ada's clone and home (a small file, a big file, a temp folder),
    /// two transcript files (one 60 days old), and host-run and code-event rows today and 60 days ago.
    /// </summary>
    private async Task<Alpha> MakeAlpha()
    {
        var pc = await NewComputer("source");
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        var teamRoot = Path.Combine(pc.Root, "teams", pc.Text("SELECT folder FROM teams WHERE id = $id;", ("$id", id))!);
        Put(Path.Combine(teamRoot, "documents", "notes.md"), "# notes");
        Directory.CreateDirectory(Path.Combine(teamRoot, "repo"));
        pc.Exec("INSERT INTO team_repos (team_id, path, managed, base_branch, created_at) VALUES ($id, 'repo', 1, 'main', 't');", ("$id", id));
        var home = Path.Combine(teamRoot, "members", "Ada", "home");
        Put(Path.Combine(teamRoot, "members", "Ada", "repo", "clone.txt"), "a clone file");
        Put(Path.Combine(home, "todo.txt"), "todo");
        Put(Path.Combine(home, "data", "big.bin"), "the big file");
        Put(Path.Combine(home, "yt", "scratch.bin"), "temp");
        var transcripts = Path.Combine(pc.Root, "data", "transcripts", "Alpha");
        Put(Path.Combine(transcripts, "new.jsonl"), "{}");
        Put(Path.Combine(transcripts, "old.jsonl"), "{}");
        var now = DateTimeOffset.UtcNow;
        File.SetLastWriteTimeUtc(Path.Combine(transcripts, "old.jsonl"), now.AddDays(-60).UtcDateTime);
        foreach (var (name, at) in new[] { ("new", now.AddHours(-1)), ("old", now.AddDays(-60)) })
        {
            pc.Exec("INSERT INTO host_task_runs (team_id, task_name, repo_path, started_at, state) VALUES ($t, $n, 'repo', $at, 'done');",
                ("$t", id), ("$n", name), ("$at", Iso(at)));
            pc.Exec("INSERT INTO code_events (kind, team, team_id, branch, sha, at, recorded_at) VALUES ('commit', 'Alpha', $t, 'b', $n, $at, $at);",
                ("$t", id), ("$n", name), ("$at", Iso(at)));
        }
        return new Alpha(pc, id, teamRoot, transcripts);
    }

    private static JsonObject Manifest(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        using var s = zip.GetEntry("manifest.json")!.Open();
        return (JsonObject)JsonNode.Parse(s)!;
    }

    private static List<string> Entries(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        return [.. zip.Entries.Select(e => e.FullName)];
    }

    private static List<string> Rows(string file, string table, string column)
    {
        using var zip = ZipFile.OpenRead(file);
        if (zip.GetEntry($"db/{table}.jsonl") is not { } entry) return [];
        using var r = new StreamReader(entry.Open());
        return [.. r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)![column]!.GetValue<string>()).Order()];
    }

    [Fact]
    public async Task TheDefault_IsEssentials_WithNoHistory_NoCloneAndNoHome()
    {
        var a = await MakeAlpha();
        var file = Path.Combine(_dir, "alpha.yawble-team");

        await a.Pc.Engine.ExportTeamAsync(a.Id, file, Ct);

        var manifest = Manifest(file);
        Assert.Equal("essentials", manifest["profile"]!.GetValue<string>());
        Assert.Empty(manifest["parts"]!.AsArray());
        var entries = Entries(file);
        Assert.Contains("files/team/documents/notes.md", entries);
        Assert.Contains("git/repo.bundle", entries);
        Assert.Contains("db/members.jsonl", entries);
        Assert.DoesNotContain(entries, e => e.StartsWith("files/team/members/", StringComparison.Ordinal));
        Assert.DoesNotContain(entries, e => e.StartsWith("files/transcripts/", StringComparison.Ordinal));
        Assert.DoesNotContain("db/host_task_runs.jsonl", entries);
        Assert.DoesNotContain("db/code_events.jsonl", entries);
        Assert.DoesNotContain(manifest["files"]!.AsArray(), f => f!["path"]!.GetValue<string>().StartsWith("team/members/", StringComparison.Ordinal));
        Assert.Empty(manifest["leftOut"]!.AsArray());
    }

    [Fact]
    public async Task EachPart_CarriesItsHistory_AndADayLimitKeepsOnlyTheRecentRowsAndFiles()
    {
        var a = await MakeAlpha();
        var file = Path.Combine(_dir, "parts.yawble-team");
        var options = TeamExportProfile.Parse("essentials", new JsonArray(
            new JsonObject { ["key"] = "hostRuns", ["days"] = null },
            new JsonObject { ["key"] = "transcripts", ["days"] = 30 },
            new JsonObject { ["key"] = "logs", ["days"] = 7 }));

        await a.Pc.Engine.ExportTeamAsync(a.Id, file, Ct, options);

        Assert.Equal(["new", "old"], Rows(file, "host_task_runs", "task_name"));
        Assert.Equal(["new"], Rows(file, "code_events", "sha"));
        var entries = Entries(file);
        Assert.Contains("files/transcripts/new.jsonl", entries);
        Assert.DoesNotContain("files/transcripts/old.jsonl", entries);
        var parts = Manifest(file)["parts"]!.AsArray();
        // The manifest lists the parts in the dialog's order, each with its days and files.
        Assert.Equal(["transcripts", "hostRuns", "logs"], parts.Select(p => p!["key"]!.GetValue<string>()));
        Assert.Equal(30, parts[0]!["days"]!.GetValue<int>());
        Assert.Null(parts[1]!["days"]);
        Assert.Empty(parts[1]!["files"]!.AsArray());
    }

    [Fact]
    public async Task ATickedHomeFile_IsListedInFilesWithItsSha_AndImportsThroughTheRealImport()
    {
        var a = await MakeAlpha();
        var file = Path.Combine(_dir, "home.yawble-team");
        var options = TeamExportProfile.Parse(null, new JsonArray(
            new JsonObject { ["key"] = "homeFiles", ["files"] = new JsonArray("members/Ada/home/data/big.bin") }));

        await a.Pc.Engine.ExportTeamAsync(a.Id, file, Ct, options);

        var manifest = Manifest(file);
        var listed = manifest["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == "team/members/Ada/home/data/big.bin")!;
        var bytes = File.ReadAllBytes(Path.Combine(a.TeamRoot, "members", "Ada", "home", "data", "big.bin"));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), listed["sha256"]!.GetValue<string>());
        var part = Assert.Single(manifest["parts"]!.AsArray())!;
        Assert.Equal("homeFiles", part["key"]!.GetValue<string>());
        Assert.Equal(["members/Ada/home/data/big.bin"], part["files"]!.AsArray().Select(f => f!.GetValue<string>()));
        Assert.DoesNotContain("files/team/members/Ada/home/todo.txt", Entries(file));

        var target = await NewComputer("target");
        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);
        Assert.True(preview.CanImport, string.Join("; ", preview.Issues.Select(i => i.Message)));
        var result = await target.Engine.ImportTeamAsync(file, null, Ct);
        var targetHome = Path.Combine(result.TeamRoot, "members", "Ada", "home");
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(targetHome, "data", "big.bin")));
        Assert.False(File.Exists(Path.Combine(targetHome, "todo.txt")));
        Assert.Contains(target.Git.Clones, c => c.ClonePath.EndsWith(Path.Combine("Ada", "repo"), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("members/Ada/home/yt/scratch.bin", "never carried")]
    [InlineData("members/Ada/home/missing.bin", "not a file")]
    [InlineData("members/Ada/repo/clone.txt", "not a file in a member's home")]
    public async Task AHomeFileThatIsNotCarried_IsRefusedAtTheStart_WithBadParts(string path, string text)
    {
        var a = await MakeAlpha();
        var refused = await Assert.ThrowsAsync<BusRefusal>(() => a.Pc.Engine.StartExportToAsync(a.Id, Path.Combine(_dir, "x.yawble-team"), Ct,
            BusEngine.ExportOptionsOf(null, new JsonArray(new JsonObject { ["key"] = "homeFiles", ["files"] = new JsonArray(path) }))));
        Assert.Equal("bad_parts", refused.Code);
        Assert.Contains(text, refused.Message);
        Assert.Empty(a.Pc.Engine.BackgroundOps.List());
    }

    [Fact]
    public void TheWire_TakesProfileAndParts_AndRefusesWhatItDoesNotKnow()
    {
        Assert.Equal(ExportOptions.Essentials, BusEngine.ExportOptionsOf(null, null));
        Assert.Equal("essentials", BusEngine.ExportOptionsOf("essentials", new JsonArray()).Profile);
        void Refused(string code, JsonNode? profile, JsonNode? parts) =>
            Assert.Equal(code, Assert.Throws<BusRefusal>(() => BusEngine.ExportOptionsOf(profile, parts)).Code);
        Refused("bad_profile", "everything", null);
        Refused("bad_profile", 3, null);
        Refused("bad_parts", null, new JsonObject());
        Refused("bad_parts", null, new JsonArray(new JsonObject { ["key"] = "secrets" }));
        Refused("bad_parts", null, new JsonArray(new JsonObject { ["key"] = "logs" }, new JsonObject { ["key"] = "logs" }));
        Refused("bad_parts", null, new JsonArray(new JsonObject { ["key"] = "logs", ["days"] = 0 }));
        Refused("bad_parts", null, new JsonArray(new JsonObject { ["key"] = "logs", ["days"] = "7" }));
        Refused("bad_parts", null, new JsonArray(new JsonObject { ["key"] = "homeFiles", ["days"] = 7, ["files"] = new JsonArray("members/A/home/x") }));
        Refused("bad_parts", null, new JsonArray(new JsonObject { ["key"] = "transcripts", ["files"] = new JsonArray("members/A/home/x") }));
        Refused("bad_parts", null, new JsonArray(new JsonObject { ["key"] = "homeFiles", ["files"] = new JsonArray("members/A/home/../../x") }));
        Refused("bad_parts", null, new JsonArray(new JsonObject { ["key"] = "homeFiles", ["files"] = new JsonArray("documents/x.md") }));
        // A homeFiles part with no file chosen carries nothing and is not listed.
        Assert.Empty(BusEngine.ExportOptionsOf(null, new JsonArray(new JsonObject { ["key"] = "homeFiles", ["files"] = new JsonArray() })).Parts);
    }

    [Fact]
    public async Task ThePreviewJson_CarriesProfileAndParts_AndALegacyPackageIsEverythingWithNone()
    {
        var a = await MakeAlpha();
        var file = Path.Combine(_dir, "p.yawble-team");
        await a.Pc.Engine.ExportTeamAsync(a.Id, file, Ct, TeamExportProfile.Parse(null, new JsonArray(new JsonObject { ["key"] = "transcripts", ["days"] = 30 })));
        var target = await NewComputer("target");

        var json = TeamRoutes.PreviewJson(await target.Engine.ImportPreviewAsync(file, null, Ct));

        Assert.Equal("essentials", json["profile"]!.GetValue<string>());
        var part = Assert.Single(json["parts"]!.AsArray())!.AsObject();
        Assert.Equal(["key", "days", "files"], part.Select(p => p.Key));
        Assert.Equal(("transcripts", 30), (part["key"]!.GetValue<string>(), part["days"]!.GetValue<int>()));

        var legacy = Path.Combine(_dir, "legacy.yawble-team");
        File.Copy(file, legacy);
        using (var zip = ZipFile.Open(legacy, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("manifest.json")!;
            JsonObject m;
            using (var s = entry.Open()) m = (JsonObject)JsonNode.Parse(s)!;
            entry.Delete();
            m.Remove("profile");
            m.Remove("parts");
            using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open());
            w.Write(m.ToJsonString());
        }
        var old = TeamRoutes.PreviewJson(await target.Engine.ImportPreviewAsync(legacy, null, Ct));
        Assert.Equal("everything", old["profile"]!.GetValue<string>());
        Assert.Empty(old["parts"]!.AsArray());
    }

    [Fact]
    public async Task TheDiagnostics_ListEssentials_EachPart_AndTheLargeHomeFiles_LargestFirst()
    {
        var a = await MakeAlpha();
        var home = Path.Combine(a.TeamRoot, "members", "Ada", "home");
        void Sized(string path, long bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var f = new FileStream(path, FileMode.Create);
            f.SetLength(bytes);
        }
        const long Mb = 1024 * 1024;
        Sized(Path.Combine(home, "models", "a.bin"), 11 * Mb);
        Sized(Path.Combine(home, "b.iso"), 12 * Mb);
        Sized(Path.Combine(home, "small.bin"), 9 * Mb);
        Sized(Path.Combine(home, "yt", "temp.bin"), 20 * Mb);
        Sized(Path.Combine(home, ".nuget", "packages", "p.nupkg"), 20 * Mb);
        Sized(Path.Combine(home, "wt1", "w.bin"), 20 * Mb);
        Sized(Path.Combine(home, "AppData", "Local", "Packages", "sandbox.x", "LocalState", "s.bin"), 20 * Mb);
        Sized(Path.Combine(home, "work", "my.token"), 20 * Mb);

        var report = await a.Pc.Engine.DataDiagnosticsAsync(a.Id, Ct);

        Assert.Equal([("members/Ada/home/b.iso", 12 * Mb), ("members/Ada/home/models/a.bin", 11 * Mb)], report.HomeFiles.Select(h => (h.Path, h.Bytes)));
        Assert.All(report.HomeFiles, h => Assert.Equal("Ada", h.Member));
        var essentials = Assert.Single(report.Profiles);
        Assert.Equal(("essentials", "Essentials"), (essentials.Key, essentials.Label));
        Assert.Equal((await a.Pc.Engine.ExportEstimateAsync(a.Id, Ct)).Bytes, essentials.EstimateBytes);
        Assert.Equal(essentials.EstimateBytes, essentials.Pieces!.Sum(p => p.Bytes));
        Assert.Equal("documents", essentials.Pieces!.Single(p => p.Key == "documents").Key);
        Assert.Equal(["closedDeliverables", "transcripts", "scriptRuns", "hostRuns", "logs", "homeFiles"], report.Parts.Select(p => p.Key));
        Assert.False(report.Parts.Single(p => p.Key == "homeFiles").HasDays);
        Assert.Equal(23 * Mb, report.Parts.Single(p => p.Key == "homeFiles").EstimateBytes);
        Assert.True(report.Parts.Single(p => p.Key == "hostRuns").EstimateBytes > 0);
        Assert.True(report.Parts.Single(p => p.Key == "logs").EstimateBytes > 0);
        Assert.True(report.Parts.Single(p => p.Key == "transcripts").EstimateBytes >= 4);

        var json = TeamRoutes.DataReportJson(report);
        Assert.Equal(["member", "path", "bytes"], json["homeFiles"]![0]!.AsObject().Select(p => p.Key));
        Assert.Equal("Large files in member homes", json["parts"]![5]!["label"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheEstimate_FollowsTheParts()
    {
        var a = await MakeAlpha();
        var essentials = await a.Pc.Engine.ExportEstimateAsync(a.Id, Ct);
        var withTranscripts = await a.Pc.Engine.ExportEstimateAsync(a.Id, Ct, TeamExportProfile.Parse(null, new JsonArray(new JsonObject { ["key"] = "transcripts" })));
        var withHome = await a.Pc.Engine.ExportEstimateAsync(a.Id, Ct,
            TeamExportProfile.Parse(null, new JsonArray(new JsonObject { ["key"] = "homeFiles", ["files"] = new JsonArray("members/Ada/home/data/big.bin") })));

        Assert.Equal(essentials.Files + 2, withTranscripts.Files);
        Assert.Equal(essentials.Files + 1, withHome.Files);
        Assert.Equal(essentials.Bytes + "the big file".Length, withHome.Bytes);
    }

    /// <summary>A deliverable of Alpha with its card and trail, a run with its transcript (row and file), record and gateway event, and a skill version written in it.</summary>
    private sealed record Deliverable(long Id, long Card, long Run, string Transcript);

    /// <summary>A deliverable of Alpha: open when <paramref name="endedAt"/> is null, else closed then.</summary>
    private static Deliverable AddDeliverable(Alpha a, string name, DateTimeOffset? endedAt)
    {
        var pc = a.Pc;
        var at = Iso((endedAt ?? DateTimeOffset.UtcNow).AddHours(-2));
        var root = pc.Long("INSERT INTO messages (type, payload, source, correlation_id, depth, occurred_at) VALUES ('test.note', '{}', 'Alpha/Ada', 0, 0, $at) RETURNING seq;", ("$at", at));
        pc.Exec("UPDATE messages SET correlation_id = seq WHERE seq = $d;", ("$d", root));
        var reply = pc.Long("INSERT INTO messages (type, payload, source, correlation_id, causation_seq, depth, occurred_at) VALUES ('test.note', '{}', 'Alpha/Ada', $d, $d, 1, $at) RETURNING seq;", ("$d", root), ("$at", at));
        long? end = endedAt is { } e
            ? pc.Long("INSERT INTO messages (type, payload, source, correlation_id, causation_seq, depth, occurred_at) VALUES ('deliverable.closed', '{}', 'Alpha/Ada', $d, $c, 2, $at) RETURNING seq;", ("$d", root), ("$c", reply), ("$at", Iso(e)))
            : null;
        pc.Exec("INSERT INTO deliverable_heads (id, first_at, last_at, n, max_seq, last_end, first_member) VALUES ($d, $at, $last, $n, $max, $end, $d);",
            ("$d", root), ("$at", at), ("$last", endedAt is { } l ? Iso(l) : at), ("$n", end is null ? 2 : 3), ("$max", end ?? reply), ("$end", end));
        pc.Exec("INSERT INTO deliverable_teams (team, deliverable) VALUES ('alpha', $d);", ("$d", root));
        var card = pc.Long("INSERT INTO board_cards (team, member, title, status, lane, deliverable, created_at, updated_at) VALUES ('Alpha', 'Ada', $n, 'running', 'in-progress', $d, $at, $at) RETURNING id;",
            ("$n", name), ("$d", root), ("$at", at));
        pc.Exec("INSERT INTO board_trail (card_id, at, source, kind, text) VALUES ($c, $at, 'Alpha/Ada', 'note', $n);", ("$c", card), ("$at", at), ("$n", name));
        var ada = pc.Long("SELECT id FROM members WHERE team_id = $t AND name = 'Ada';", ("$t", a.Id));
        var run = pc.Long("INSERT INTO runs (member_id, queue_id, causation_seq, correlation_id, items, state, queued_at, started_at) VALUES ($m, 1, $d, $d, 1, 'completed', $at, $at) RETURNING id;",
            ("$m", ada), ("$d", root), ("$at", at));
        var transcript = Path.Combine(a.Transcripts, "Ada", $"run-{run}.log");
        Put(transcript, name);
        pc.Exec("INSERT INTO transcripts (run_id, member, path, started_at, bytes) VALUES ($r, 'Ada', $p, $at, 4);", ("$r", run), ("$p", transcript), ("$at", at));
        pc.Exec("INSERT INTO run_records (run_key, bus_run_id, team, member, cli, kind, backend, started_at) VALUES ($k, $r, 'Alpha', 'Ada', 'claude', 'headless', 'test', $at);",
            ("$k", "key-" + name), ("$r", run), ("$at", at));
        pc.Exec("INSERT INTO gateway_events (run_id, member, at, kind) VALUES ($r, 'Ada', $at, 'forward');", ("$r", run), ("$at", at));
        pc.Exec("INSERT INTO skill_versions (team_id, name, version, body, writer, deliverable_id, written_at) VALUES ($t, $n, 1, 'body', 'Alpha/Ada', $d, $at);",
            ("$t", a.Id), ("$n", "skill-" + name), ("$d", root), ("$at", at));
        return new Deliverable(root, card, run, transcript);
    }

    /// <summary>Alpha with an open deliverable, one closed 2 days ago and one closed 60 days ago.</summary>
    private async Task<(Alpha A, Deliverable Open, Deliverable Recent, Deliverable Old)> MakeAlphaWithDeliverables()
    {
        var a = await MakeAlpha();
        var now = DateTimeOffset.UtcNow;
        return (a, AddDeliverable(a, "open", null), AddDeliverable(a, "recent", now.AddDays(-2)), AddDeliverable(a, "old", now.AddDays(-60)));
    }

    private static List<JsonObject> Table(string file, string table)
    {
        using var zip = ZipFile.OpenRead(file);
        if (zip.GetEntry($"db/{table}.jsonl") is not { } entry) return [];
        using var r = new StreamReader(entry.Open());
        return [.. r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!)];
    }

    private static List<long> Ids(string file, string table, string column) =>
        [.. Table(file, table).Select(o => o[column]).OfType<JsonNode>().Select(n => n.GetValue<long>()).Distinct().Order()];

    /// <summary>The deliverables, cards, runs and their rows a package holds, for the deliverables given.</summary>
    private static void Holds(string file, IEnumerable<Deliverable> kept, IEnumerable<Deliverable> left)
    {
        var deliverables = Ids(file, "deliverable_heads", "id");
        var messages = Ids(file, "messages", "correlation_id");
        var cards = Ids(file, "board_cards", "id");
        var trail = Ids(file, "board_trail", "card_id");
        var runs = Ids(file, "runs", "id");
        var records = Ids(file, "run_records", "bus_run_id");
        var teams = Ids(file, "deliverable_teams", "deliverable");
        foreach (var d in kept)
        {
            Assert.Contains(d.Id, deliverables);
            Assert.Contains(d.Id, messages);
            Assert.Contains(d.Id, teams);
            Assert.Contains(d.Card, cards);
            Assert.Contains(d.Card, trail);
            Assert.Contains(d.Run, runs);
            Assert.Contains(d.Run, records);
        }
        foreach (var d in left)
        {
            Assert.DoesNotContain(d.Id, deliverables);
            Assert.DoesNotContain(d.Id, messages);
            Assert.DoesNotContain(d.Id, teams);
            Assert.DoesNotContain(d.Card, cards);
            Assert.DoesNotContain(d.Card, trail);
            Assert.DoesNotContain(d.Run, runs);
            Assert.DoesNotContain(d.Run, records);
        }
    }

    [Fact]
    public async Task Essentials_LeavesOutClosedDeliverables_WithTheirCardsTrailMessagesAndRuns_AndKeepsTheOpenOne()
    {
        var (a, open, recent, old) = await MakeAlphaWithDeliverables();
        var file = Path.Combine(_dir, "essentials.yawble-team");

        await a.Pc.Engine.ExportTeamAsync(a.Id, file, Ct);

        Holds(file, [open], [recent, old]);
        // A skill version written in a closed deliverable stays, without the deliverable it points at.
        var versions = Table(file, "skill_versions");
        Assert.Null(versions.Single(v => v["name"]!.GetValue<string>() == "skill-old")["deliverable_id"]);
        Assert.Equal(open.Id, versions.Single(v => v["name"]!.GetValue<string>() == "skill-open")["deliverable_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task TheClosedDeliverablesPart_BringsThemBack_AndADayLimitCountsOnTheirEnd()
    {
        var (a, open, recent, old) = await MakeAlphaWithDeliverables();
        var all = Path.Combine(_dir, "all.yawble-team");
        var month = Path.Combine(_dir, "month.yawble-team");

        await a.Pc.Engine.ExportTeamAsync(a.Id, all, Ct, TeamExportProfile.Parse(null, new JsonArray(new JsonObject { ["key"] = "closedDeliverables" })));
        await a.Pc.Engine.ExportTeamAsync(a.Id, month, Ct, TeamExportProfile.Parse(null, new JsonArray(new JsonObject { ["key"] = "closedDeliverables", ["days"] = 30 })));

        Holds(all, [open, recent, old], []);
        Holds(month, [open, recent], [old]);
        Assert.Equal(old.Id, Table(all, "skill_versions").Single(v => v["name"]!.GetValue<string>() == "skill-old")["deliverable_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task ARunLeftOut_TakesItsTranscriptRowFileAndEventsWithIt()
    {
        var (a, open, recent, old) = await MakeAlphaWithDeliverables();
        var file = Path.Combine(_dir, "transcripts.yawble-team");

        await a.Pc.Engine.ExportTeamAsync(a.Id, file, Ct, TeamExportProfile.Parse(null, new JsonArray(
            new JsonObject { ["key"] = "transcripts" }, new JsonObject { ["key"] = "logs" }, new JsonObject { ["key"] = "closedDeliverables", ["days"] = 30 })));

        Assert.Equal([open.Run, recent.Run], Ids(file, "transcripts", "run_id"));
        Assert.Equal([open.Run, recent.Run], Ids(file, "gateway_events", "run_id"));
        var entries = Entries(file);
        Assert.Contains($"files/transcripts/Ada/run-{open.Run}.log", entries);
        Assert.Contains($"files/transcripts/Ada/run-{recent.Run}.log", entries);
        Assert.DoesNotContain($"files/transcripts/Ada/run-{old.Run}.log", entries);
        Assert.DoesNotContain(Manifest(file)["files"]!.AsArray(), f => f!["path"]!.GetValue<string>() == $"transcripts/Ada/run-{old.Run}.log");
    }

    /// <summary>The end of a deliverable is written by the person or the app: no team. It goes with its deliverable, or stays out with it, never alone.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("closedDeliverables")]
    [InlineData("closedDeliverables:30")]
    public async Task AnEndMessageOfNoTeam_GoesWithItsDeliverable_OrStaysOutWithIt_NeverAlone(string part)
    {
        var (a, open, recent, old) = await MakeAlphaWithDeliverables();
        a.Pc.Exec("UPDATE messages SET team_id = NULL, source = 'person' WHERE type = 'deliverable.closed';");
        Assert.Equal(2, a.Pc.Long("SELECT count(*) FROM messages WHERE type = 'deliverable.closed' AND team_id IS NULL;"));
        var parts = new JsonArray();
        if (part.Length > 0)
        {
            var bits = part.Split(':');
            parts.Add(new JsonObject { ["key"] = bits[0], ["days"] = bits.Length > 1 ? int.Parse(bits[1], System.Globalization.CultureInfo.InvariantCulture) : null });
        }
        var file = Path.Combine(_dir, "ends-" + Guid.NewGuid().ToString("N") + ".yawble-team");

        await a.Pc.Engine.ExportTeamAsync(a.Id, file, Ct, TeamExportProfile.Parse(null, parts));

        var heads = Table(file, "deliverable_heads");
        var endedHeads = heads.Where(h => h["last_end"] is not null).Select(h => h["id"]!.GetValue<long>()).Order().ToList();
        var ends = Table(file, "messages").Where(m => m["type"]!.GetValue<string>() == "deliverable.closed").Select(m => m["correlation_id"]!.GetValue<long>()).Order().ToList();
        Assert.Equal(endedHeads, ends);
        var expected = part switch { "" => Array.Empty<long>(), "closedDeliverables" => [recent.Id, old.Id], _ => [recent.Id] };
        Assert.Equal(expected.Order(), ends);
        Assert.Contains(open.Id, heads.Select(h => h["id"]!.GetValue<long>()));
        // The end it names is the one it carries.
        var carried = Table(file, "messages").Select(m => m["seq"]!.GetValue<long>()).ToHashSet();
        Assert.All(heads.Where(h => h["last_end"] is not null), h => Assert.Contains(h["last_end"]!.GetValue<long>(), carried));
    }

    public static TheoryData<string> PartsAlone =>["", "closedDeliverables", "closedDeliverables:30", "transcripts", "transcripts:30", "scriptRuns", "hostRuns:30", "logs", "logs:30"];

    [Theory]
    [MemberData(nameof(PartsAlone))]
    public async Task NoExportedRow_PointsAtARowThePackageDoesNotHold(string part)
    {
        var (a, _, _, _) = await MakeAlphaWithDeliverables();
        var file = Path.Combine(_dir, "walk.yawble-team");
        var parts = new JsonArray();
        if (part.Length > 0)
        {
            var bits = part.Split(':');
            parts.Add(new JsonObject { ["key"] = bits[0], ["days"] = bits.Length > 1 ? int.Parse(bits[1], System.Globalization.CultureInfo.InvariantCulture) : null });
        }

        await a.Pc.Engine.ExportTeamAsync(a.Id, file, Ct, TeamExportProfile.Parse(null, parts));

        List<PackageTable> plan;
        using (var c = Yawble.Core.Storage.Db.OpenReadOnly(a.Pc.Db.ConnectionString)) plan = TeamPackageSchema.Plan(c).Carried;
        var held = new Dictionary<string, HashSet<long>>(StringComparer.Ordinal);
        HashSet<long> Held(string space)
        {
            if (held.TryGetValue(space, out var ids)) return ids;
            var (table, column) = TeamPackageSchema.Owner(space);
            return held[space] = [.. Ids(file, table, column)];
        }
        // A place in the log is not a link to a row.
        (string, string)[] marks = [("cursors", "position")];
        var dangling = new List<string>();
        var walked = 0;
        foreach (var t in plan)
            foreach (var row in Table(file, t.Name))
                foreach (var (column, space) in t.Spaces)
                {
                    if (marks.Contains((t.Name, column)) || row[column] is not { } value || value.GetValue<long>() <= 0) continue;
                    walked++;
                    if (!Held(space).Contains(value.GetValue<long>())) dangling.Add($"{t.Name}.{column} = {value.ToJsonString()} ({space})");
                }
        Assert.Empty(dangling);
        Assert.True(walked > 0);
    }

    [Fact]
    public async Task AnEssentialsPackage_WithClosedDeliverablesLeftOut_Imports()
    {
        var (a, open, recent, old) = await MakeAlphaWithDeliverables();
        var file = Path.Combine(_dir, "import.yawble-team");
        await a.Pc.Engine.ExportTeamAsync(a.Id, file, Ct);
        var target = await NewComputer("target");

        var preview = await target.Engine.ImportPreviewAsync(file, null, Ct);
        Assert.True(preview.CanImport, string.Join("; ", preview.Issues.Select(i => i.Message)));
        var result = await target.Engine.ImportTeamAsync(file, null, Ct);

        var team = target.Long("SELECT id FROM teams WHERE name = 'Alpha';");
        Assert.Equal(1, target.Long("SELECT count(*) FROM board_cards WHERE team_id = $t AND deliverable IS NOT NULL;", ("$t", team)));
        Assert.Equal("open", target.Text("SELECT title FROM board_cards WHERE team_id = $t AND deliverable IS NOT NULL;", ("$t", team)));
        Assert.Equal(1, target.Long("SELECT count(*) FROM board_trail WHERE card_id IN (SELECT id FROM board_cards WHERE team_id = $t);", ("$t", team)));
        Assert.Equal(1, target.Long("SELECT count(*) FROM runs WHERE team_id = $t;", ("$t", team)));
        Assert.Equal(0, target.Long("SELECT count(*) FROM runs r WHERE r.team_id = $t AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.seq = r.correlation_id);", ("$t", team)));
        Assert.Equal(0, target.Long("SELECT count(*) FROM messages WHERE type = 'deliverable.closed' AND team_id = $t;", ("$t", team)));
        Assert.NotNull(result);
    }

    [Fact]
    public async Task TheClosedDeliverablesEstimate_CountsTheEndedDeliverablesAndTheirRows_AndIsZeroWithoutOne()
    {
        var plain = await MakeAlpha();
        var none = (await plain.Pc.Engine.DataDiagnosticsAsync(plain.Id, Ct)).Parts.Single(p => p.Key == "closedDeliverables");
        Assert.Equal(0, none.EstimateBytes);

        var (a, open, _, _) = await MakeAlphaWithDeliverables();
        var twoClosed = (await a.Pc.Engine.DataDiagnosticsAsync(a.Id, Ct)).Parts.Single(p => p.Key == "closedDeliverables").EstimateBytes;
        Assert.True(twoClosed > 0);

        // Closing the open one adds its rows (its messages, card, trail and run) to the estimate.
        var end = a.Pc.Long("INSERT INTO messages (type, payload, source, correlation_id, depth, occurred_at) VALUES ('deliverable.closed', '{}', 'Alpha/Ada', $d, 2, $at) RETURNING seq;",
            ("$d", open.Id), ("$at", Iso(DateTimeOffset.UtcNow)));
        a.Pc.Exec("UPDATE deliverable_heads SET last_end = $e WHERE id = $d;", ("$e", end), ("$d", open.Id));
        var allClosed = (await a.Pc.Engine.DataDiagnosticsAsync(a.Id, Ct)).Parts.Single(p => p.Key == "closedDeliverables").EstimateBytes;
        Assert.True(allClosed > twoClosed, $"{allClosed} > {twoClosed}");
    }

    [Fact]
    public async Task TheEssentialsPackage_IsSmallerThanEverything_ForTheSameTeam()
    {
        var (a, _, _, _) = await MakeAlphaWithDeliverables();
        var essentials = Path.Combine(_dir, "size-essentials.yawble-team");
        var everything = Path.Combine(_dir, "size-everything.yawble-team");

        var small = await a.Pc.Engine.ExportTeamAsync(a.Id, essentials, Ct);
        var big = await a.Pc.Engine.ExportTeamAsync(a.Id, everything, Ct, ExportOptions.Everything);

        TestContext.Current.TestOutputHelper?.WriteLine($"package size: essentials {small.Bytes} bytes, everything {big.Bytes} bytes");
        Assert.Equal(new FileInfo(essentials).Length, small.Bytes);
        Assert.True(small.Bytes < big.Bytes, $"essentials {small.Bytes} < everything {big.Bytes}");
    }
}
