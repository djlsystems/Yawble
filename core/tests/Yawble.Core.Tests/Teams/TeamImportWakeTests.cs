using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;
using Yawble.Core.Bus;
using Yawble.Core.Storage;
using Yawble.Core.Teams;
using Yawble.Core.Tests.Bus;
using Yawble.Core.Tests.Policy;
using Yawble.Core.Triggers;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// An imported team wakes on its next instruction and its waiting work comes with it: each through the real import and a real
/// engine, with a fake runner and a fake git.
/// </summary>
public class TeamImportWakeTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _dir = Directory.CreateTempSubdirectory("yawble-wake-").FullName;
    private readonly List<IDisposable> _later = [];

    public void Dispose()
    {
        for (var i = _later.Count - 1; i >= 0; i--) _later[i].Dispose();
        try { TestFiles.DeleteTree(_dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Disposer(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    private sealed class FakeBundler : ITeamRepoBundler
    {
        public RepoBundleInfo Bundle(string repoPath, string bundleFile)
        {
            File.WriteAllText(bundleFile, "bundle");
            return new RepoBundleInfo(new Dictionary<string, string> { ["main"] = "abc123" }, null);
        }

        public void Restore(string bundleFile, string destPath, string? fromPart, string? toPart) => Directory.CreateDirectory(destPath);
    }

    private sealed record Pc(string Root, TempDb Db, BusEngine Engine, ScriptedRunner Runner)
    {
        public long Scalar(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            return c.ScalarLong(sql, args);
        }

        public void Exec(string sql, params (string, object?)[] args)
        {
            using var c = Yawble.Core.Storage.Db.Open(Db.ConnectionString);
            c.Exec(sql, args);
        }

        public Task Quiet() => Wait.UntilAsync(() => Engine.IsQuiescentAsync(Ct), "the engine to be quiet");

        public int Runs(string member) => Runner.AdmittedNames().Count(n => n == member);
    }

    private Task<Pc> NewPc(string name, TimeSpan? safetyPoll = null)
    {
        NoNetworkReach.Answer();
        return NewPcCore(name, safetyPoll ?? TimeSpan.FromMilliseconds(100));
    }

    private async Task<Pc> NewPcCore(string name, TimeSpan safetyPoll)
    {
        var root = Path.Combine(_dir, name);
        Directory.CreateDirectory(root);
        var db = new TempDb();
        var runner = new ScriptedRunner();
        var engine = new BusEngine(new BusStore(db.ConnectionString) { AppDataRoot = root }, runner,
            new BusOptions { SafetyPoll = safetyPoll, IdleOffer = false })
        { DrainPoll = TimeSpan.FromMilliseconds(10), TeamBundler = new FakeBundler() };
        await engine.StartAsync(Ct);
        _later.Add(db);
        _later.Add(new Disposer(() => engine.DisposeAsync().AsTask().GetAwaiter().GetResult()));
        return new Pc(root, db, engine, runner);
    }

    /// <summary>Alpha with its Manager and Ada, each told once and done.</summary>
    private async Task<(Pc Source, long TeamId)> SourceWithAlpha(TimeSpan? safetyPoll = null)
    {
        var pc = await NewPc("source", safetyPoll);
        var id = await pc.Engine.CreateTeamAsync("Alpha", ct: Ct);
        await pc.Engine.AddMemberAsync("Alpha", "Ada", ct: Ct);
        await pc.Engine.PersonTellAsync("Alpha", "Ada", "please start", ct: Ct);
        await pc.Quiet();
        return (pc, id);
    }

    /// <summary>Messages of another team, so that the log's end moves past the last message of Alpha.</summary>
    private static async Task OtherTeamWorks(Pc pc, string team, int times)
    {
        await pc.Engine.CreateTeamAsync(team, ct: Ct);
        await pc.Engine.AddMemberAsync(team, "Bob", ct: Ct);
        for (var i = 0; i < times; i++) await pc.Engine.PersonTellAsync(team, "Bob", "work " + i, ct: Ct);
        await pc.Quiet();
    }

    private async Task<string> Export(Pc source, long teamId, ExportOptions? options = null)
    {
        var file = Path.Combine(_dir, "alpha.yawble-team");
        await source.Engine.ExportTeamAsync(teamId, file, Ct, options ?? ExportOptions.Everything);
        return file;
    }

    /// <summary>The instruction is told while the team is paused, and given out to the member but not started.</summary>
    private static async Task<Message> TellAndWait(Pc pc, string member, string text)
    {
        var told = await pc.Engine.PersonTellAsync("Alpha", member, text, ct: Ct);
        await Wait.UntilAsync(() => pc.Scalar("SELECT count(*) FROM pending_deliveries WHERE seq = $s AND started = 0;", ("$s", told.Seq)) == 1, "the waiting delivery");
        return told;
    }

    private static List<JsonObject> Rows(string file, string table)
    {
        using var zip = ZipFile.OpenRead(file);
        if (zip.GetEntry($"db/{table}.jsonl") is not { } entry) return [];
        using var r = new StreamReader(entry.Open());
        return [.. r.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!)];
    }

    /// <summary>The file with the rows of one table replaced (or added) by these lines, the manifest following.</summary>
    private static string WithRows(string file, string table, params string[] lines)
    {
        var changed = file + "." + Guid.NewGuid().ToString("N");
        File.Copy(file, changed);
        using var zip = ZipFile.Open(changed, ZipArchiveMode.Update);
        var bytes = new UTF8Encoding(false).GetBytes(string.Concat(lines.Select(l => l + "\n")));
        zip.GetEntry($"db/{table}.jsonl")?.Delete();
        using (var s = zip.CreateEntry($"db/{table}.jsonl").Open()) s.Write(bytes);
        JsonNode manifest;
        using (var r = new StreamReader(zip.GetEntry("manifest.json")!.Open())) manifest = JsonNode.Parse(r.ReadToEnd())!;
        var tables = manifest["tables"]!.AsArray();
        var entry = tables.SingleOrDefault(t => t!["name"]!.GetValue<string>() == table);
        if (entry is null) tables.Add(entry = new JsonObject { ["name"] = table });
        entry["rows"] = lines.Length;
        entry["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        zip.GetEntry("manifest.json")!.Delete();
        using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false));
        w.Write(manifest.ToJsonString());
        return changed;
    }

    /// <summary>Resumes the imported team, sees that its history woke nobody, then tells the member and waits for its run.</summary>
    private static async Task ResumesAndWakes(Pc pc, string team, string member = "Manager")
    {
        var name = team + "/" + member;
        await pc.Engine.ResumeTeamAsync(team, Ct);
        await pc.Quiet();
        var before = pc.Runs(name);
        await pc.Engine.PersonTellAsync(team, member, "are you there", ct: Ct);
        await Wait.UntilAsync(() => pc.Runs(name) == before + 1, $"a run of {name} for its instruction", TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AShortLogHere_OtherTeamsWroteLaterThere_TheManagerStartsOnItsNextInstruction()
    {
        var (source, id) = await SourceWithAlpha();
        await OtherTeamWorks(source, "Busy", 30);
        var file = await Export(source, id);
        var target = await NewPc("target");

        await target.Engine.ImportTeamAsync(file, null, Ct);

        await ResumesAndWakes(target, "Alpha");
        Assert.Equal(1, target.Runs("Alpha/Manager"));
        Assert.Equal(0, target.Runs("Alpha/Ada"));
    }

    [Fact]
    public async Task ALongerLogHere_TheManagerStartsOnItsNextInstruction()
    {
        var (source, id) = await SourceWithAlpha();
        await OtherTeamWorks(source, "Busy", 10);
        var file = await Export(source, id);
        var target = await NewPc("target");
        await OtherTeamWorks(target, "Local", 60);

        await target.Engine.ImportTeamAsync(file, null, Ct);

        await ResumesAndWakes(target, "Alpha");
    }

    [Fact]
    public async Task ACopyOnTheSameComputer_GetsTheWaitingWork_AndWakesLikeItsOriginal()
    {
        var (pc, id) = await SourceWithAlpha();
        await OtherTeamWorks(pc, "Busy", 20);
        await pc.Engine.PauseTeamAsync("Alpha", Ct);
        await TellAndWait(pc, "Ada", "still to do");
        var file = await Export(pc, id);
        // The original's own waiting work stays out of the way: it is paused, and the engine is never quiet while a delivery waits.
        pc.Exec("DELETE FROM pending_deliveries WHERE subscriber LIKE 'Alpha/%';");

        await pc.Engine.ImportTeamAsync(file, "Alpha copy", Ct, asCopy: true);
        var originals = pc.Runs("Alpha/Ada");
        await pc.Engine.ResumeTeamAsync("Alpha copy", Ct);
        await pc.Quiet();

        Assert.Equal(1, pc.Runs("Alpha copy/Ada"));
        Assert.Equal(originals, pc.Runs("Alpha/Ada"));
        await ResumesAndWakes(pc, "Alpha copy");
    }

    [Fact]
    public async Task ATeamWithSeveralMembers_EachWakesOnItsOwnInstruction()
    {
        var (source, id) = await SourceWithAlpha();
        await source.Engine.AddMemberAsync("Alpha", "Bea", ct: Ct);
        await source.Engine.PersonTellAsync("Alpha", "Bea", "please start", ct: Ct);
        await source.Quiet();
        await OtherTeamWorks(source, "Busy", 30);
        var file = await Export(source, id);
        var target = await NewPc("target");

        await target.Engine.ImportTeamAsync(file, null, Ct);

        foreach (var member in new[] { "Ada", "Bea", "Manager" }) await ResumesAndWakes(target, "Alpha", member);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWaitingInstruction_IsDeliveredOnce_AndOneOfAnEndedDeliverableOrHistoryStartsNothing(bool everything)
    {
        var (source, id) = await SourceWithAlpha();
        await source.Engine.AddMemberAsync("Alpha", "Bea", ct: Ct);
        await source.Engine.PauseTeamAsync("Alpha", Ct);
        var open = await TellAndWait(source, "Ada", "still to do");
        var ended = await TellAndWait(source, "Bea", "dropped");
        new BusStore(source.Db.ConnectionString).Append(new NewMessage(MessageTypes.DeliverableCompleted, "{}", "Alpha/Manager", ended.Seq));
        var file = await Export(source, id, everything ? ExportOptions.Everything : ExportOptions.Essentials);
        // Essentials leaves the ended deliverable out with its waiting work; with everything the file holds it and the import drops it.
        Assert.Equal(everything ? 2 : 1, Rows(file, "pending_deliveries").Count);
        Assert.Contains(Rows(file, "pending_deliveries"), r => r["seq"]!.GetValue<long>() == open.Seq);
        var target = await NewPc("target");

        await target.Engine.ImportTeamAsync(file, null, Ct);
        await target.Engine.PumpPassAsync(Ct);
        Assert.Empty(target.Runner.AdmittedNames()); // paused: the work waits for Resume
        Assert.Equal(1, target.Scalar("SELECT count(*) FROM pending_deliveries;"));
        await target.Engine.ResumeTeamAsync("Alpha", Ct);
        await target.Quiet();

        Assert.Equal(1, target.Runs("Alpha/Ada"));
        Assert.Equal(0, target.Runs("Alpha/Bea"));
    }

    [Fact]
    public async Task AMessageNotYetGivenOutAtTheExport_IsDeliveredOnce()
    {
        // No poll: a message written past the engine stays not given out, as one written while an export reads.
        var (source, id) = await SourceWithAlpha(TimeSpan.FromHours(1));
        await source.Engine.PauseTeamAsync("Alpha", Ct);
        await source.Quiet();
        var ada = new BusStore(source.Db.ConnectionString).Member("Alpha", "Ada")!;
        var late = new BusStore(source.Db.ConnectionString).Append(new NewMessage(MessageTypes.Instruction(ada), "{\"text\":\"late\"}", MessageTypes.PersonSource));
        var file = await Export(source, id);
        Assert.Contains(Rows(file, "messages"), m => m["seq"]!.GetValue<long>() == late.Seq);
        Assert.Empty(Rows(file, "pending_deliveries"));
        var target = await NewPc("target");

        await target.Engine.ImportTeamAsync(file, null, Ct);
        await target.Engine.ResumeTeamAsync("Alpha", Ct);
        await target.Quiet();

        Assert.Equal(1, target.Runs("Alpha/Ada"));
    }

    /// <summary>The file is not trusted, and one of an app that still carried waiting work has rows of any kind: both are checked alike.</summary>
    [Fact]
    public async Task WaitingRowsTheFileShouldNotHold_AreLeftOut_AndTheImportGoesOn()
    {
        var (source, id) = await SourceWithAlpha();
        await source.Engine.PauseTeamAsync("Alpha", Ct);
        var good = await TellAndWait(source, "Ada", "still to do");
        var started = await TellAndWait(source, "Manager", "already begun");
        var file = await Export(source, id);
        var target = await NewPc("target");
        await OtherTeamWorks(target, "Local", 3);
        string Row(string subscriber, object seq, int state = 0) =>
            new JsonObject { ["subscriber"] = subscriber, ["seq"] = JsonValue.Create(seq), ["started"] = state, ["run_id"] = 7 }.ToJsonString();
        file = WithRows(file, "pending_deliveries",
            "{\"other\":1}",
            Row("Alpha/Ada", good.Seq),
            Row("Alpha/Ada", good.Seq),
            Row("Alpha/Manager", started.Seq, 1),
            Row("Local/Bob", good.Seq),
            Row("Alpha/Nobody", good.Seq),
            Row("Alpha/Ada", 999_999),
            Row("Alpha/Ada", "not a number"),
            "[1]",
            "{\"subscriber\":{\"$b64\":\"!\"},\"seq\":1}");

        await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.Equal(1, target.Scalar("SELECT count(*) FROM pending_deliveries;"));
        Assert.Equal(1, target.Scalar("SELECT count(*) FROM pending_deliveries WHERE subscriber = 'Alpha/Ada' AND started = 0 AND run_id IS NULL;"));
    }

    [Fact]
    public async Task NewestMessagesDeletedHere_TheNextInstructionStillWakesTheTeam()
    {
        var (source, id) = await SourceWithAlpha();
        await OtherTeamWorks(source, "Busy", 30);
        var file = await Export(source, id);
        var target = await NewPc("target");
        await OtherTeamWorks(target, "Local", 3);
        target.Exec("UPDATE sqlite_sequence SET seq = seq + 500 WHERE name = 'messages';");

        await target.Engine.ImportTeamAsync(file, null, Ct);

        await ResumesAndWakes(target, "Alpha");
    }

    [Theory]
    [InlineData(400L)]
    [InlineData(5_000_000_000_000L)]
    public async Task ARowNamingAMessageTheFileLacks_NeverComesToNameALaterOne(long past)
    {
        var (source, id) = await SourceWithAlpha();
        var ada = new BusStore(source.Db.ConnectionString).Member("Alpha", "Ada")!;
        await source.Engine.SaveTriggerAsync(new TriggerDraft(null, ada.Id, "nightly", new TriggerSchedule(TriggerKinds.Every, 3600, null, null, null), "Check.", false, true), Ct);
        var named = source.Scalar("SELECT max(seq) FROM messages;") + past;
        source.Exec("UPDATE triggers SET last_seq = $n;", ("$n", named));
        source.Exec("UPDATE deliverable_heads SET last_end = $n;", ("$n", named));
        var file = await Export(source, id);
        var target = await NewPc("target");

        await target.Engine.ImportTeamAsync(file, null, Ct);
        await OtherTeamWorks(target, "Local", 2);

        var newest = target.Scalar("SELECT max(seq) FROM messages;");
        var imported = target.Scalar("SELECT max(last_seq) FROM triggers;");
        if (past < 1_000_000) Assert.True(target.Scalar("SELECT min(seq) FROM messages WHERE source = 'person' AND type LIKE '%Local/Bob';") > imported);
        else Assert.True(newest < imported, "a made-up number does not use up the log's numbers");
    }
}
