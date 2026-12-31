using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Yawble.Core.Board;
using Yawble.Core.Bus;
using Xunit;

namespace Yawble.Core.Tests.Teams;

/// <summary>
/// The message that ends a deliverable goes with it: what the person writes (closed) and what the app writes (expired,
/// completed by the host) name no team, yet the deliverable's head is carried with its end.
/// </summary>
public partial class TeamPackageTests
{
    private const string EndTypes = "('deliverable.completed','deliverable.closed','deliverable.expired')";

    /// <summary>The ends of every deliverable: type, time, source and reason, one line each, oldest first.</summary>
    private static string EndsOf(Computer pc) => pc.Text(
        $"SELECT coalesce(group_concat(concat_ws('|', type, occurred_at, source, payload), char(10)), '') FROM (SELECT * FROM messages WHERE type IN {EndTypes} ORDER BY seq);")!;

    private static string StallsOf(Computer pc) =>
        pc.Text($"SELECT coalesce(group_concat(seq, ','), '') FROM messages WHERE type = '{DeliverableStallRules.StalledType}';")!;

    /// <summary>The file with its messages changed by <paramref name="change"/> (one JSON object per line), the manifest's hash following.</summary>
    private static string WithMessages(string file, Func<List<JsonObject>, List<JsonObject>> change)
    {
        var changed = file + "." + Guid.NewGuid().ToString("N");
        File.Copy(file, changed);
        using var zip = ZipFile.Open(changed, ZipArchiveMode.Update);
        string text;
        using (var r = new StreamReader(zip.GetEntry("db/messages.jsonl")!.Open())) text = r.ReadToEnd();
        var rows = change([.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (JsonObject)JsonNode.Parse(l)!)]);
        var bytes = new UTF8Encoding(false).GetBytes(string.Concat(rows.Select(o => o.ToJsonString() + "\n")));
        zip.GetEntry("db/messages.jsonl")!.Delete();
        using (var s = zip.CreateEntry("db/messages.jsonl").Open()) s.Write(bytes);
        JsonNode manifest;
        using (var r = new StreamReader(zip.GetEntry("manifest.json")!.Open())) manifest = JsonNode.Parse(r.ReadToEnd())!;
        var entry = manifest["tables"]!.AsArray().Single(t => t!["name"]!.GetValue<string>() == "messages")!;
        entry["sha256"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (entry["count"] is not null) entry["count"] = rows.Count;
        zip.GetEntry("manifest.json")!.Delete();
        using var w = new StreamWriter(zip.CreateEntry("manifest.json").Open(), new UTF8Encoding(false));
        w.Write(manifest.ToJsonString());
        return changed;
    }

    private static bool IsEnd(JsonObject m) => m["type"]!.GetValue<string>() is "deliverable.completed" or "deliverable.closed" or "deliverable.expired";

    /// <summary>A file an older app made: no end message in it, the deliverable's head still naming it.</summary>
    private static string WithoutEnds(string file) => WithMessages(file, rows => [.. rows.Where(m => !IsEnd(m))]);

    [Theory]
    [InlineData("closed")]
    [InlineData("expired")]
    [InlineData("completed")]
    public async Task AnEndedDeliverable_IsEndedOnTheNewComputerToo_WithItsCardsInDone_NoAlert_AndNoOneWoken(string how)
    {
        var (source, id, _) = await SourceEndedWhileBlocked(how);
        var file = Export(source, id);
        var target = await NewComputer("end-target-" + how);

        await target.Engine.ImportTeamAsync(file, null, Ct);
        var board = BoardOf(target);
        await board.ProjectAsync(Ct);
        await board.ProjectAsync(Ct);
        var told = target.Scalar("SELECT count(*) FROM messages WHERE type LIKE 'agent.instruction.%';");
        await DismissedAlerts.ShowStalls(target.Engine, target.Db.ConnectionString, "Alpha");
        await board.ProjectAsync(Ct);

        var work = target.Scalar($"SELECT correlation_id FROM messages WHERE type IN {EndTypes};");
        Assert.NotEqual(0, work);
        Assert.Equal(EndsOf(source), EndsOf(target));
        Assert.True(new BusStore(target.Db.ConnectionString).DeliverableEnded(work));
        Assert.Equal(target.Scalar($"SELECT seq FROM messages WHERE type IN {EndTypes};"), target.Scalar("SELECT last_end FROM deliverable_heads WHERE id = $d;", ("$d", work)));
        foreach (var member in new[] { "Ada", "Bea" }) Assert.Equal(Lanes.Done, CardFor(target, "Alpha", member).Lane);
        Assert.Equal("", StallsOf(target));
        Assert.DoesNotContain(await DismissedAlerts.Shown(target.Engine, target.Db.ConnectionString), a => a.Team == "Alpha");
        Assert.Equal(told, target.Scalar("SELECT count(*) FROM messages WHERE type LIKE 'agent.instruction.%';"));
    }

    /// <summary>An imported end is history: nothing starts on the new computer because of it.</summary>
    [Theory]
    [InlineData("closed")]
    [InlineData("expired")]
    [InlineData("completed")]
    public async Task AnImportedEnd_StartsNothing_NoRunNoRetrospectiveNoCheckpointNoDelivery(string how)
    {
        var (source, id, _) = await SourceEndedWhileBlocked(how);
        var target = await NewComputer("history-target-" + how);
        await target.Engine.ImportTeamAsync(Export(source, id), null, Ct);
        var messages = target.Scalar("SELECT count(*) FROM messages;");
        var runs = target.Scalar("SELECT count(*) FROM runs;");

        await target.Engine.ResumeTeamAsync("Alpha", Ct);
        await target.Engine.PumpPassAsync(Ct);
        await target.Engine.CheckStallsAsync(DateTimeOffset.UtcNow.AddDays(30), Ct);
        // Far on, as a checkpoint retrospective of an open deliverable would be due: an ended one has none.
        var checkpoints = await target.Engine.SweepRetroCheckpointsAsync(DateTimeOffset.UtcNow.AddDays(30), Ct);
        await Task.Delay(300, Ct);

        Assert.Equal(0, checkpoints);
        Assert.Equal(messages, target.Scalar("SELECT count(*) FROM messages;"));
        Assert.Equal(runs, target.Scalar("SELECT count(*) FROM runs;"));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM pending_deliveries;"));
        Assert.Equal("", StallsOf(target));
    }

    /// <summary>The file is not trusted: an end message of a deliverable that is not the team's own in it is not written, and ends nothing.</summary>
    [Theory]
    [InlineData("a number the file has no deliverable for")]
    [InlineData("a message of the file that is no deliverable")]
    public async Task AnEndMessageInTheFile_OfADeliverableOutsideIt_EndsNothingAndIsNotWritten(string which)
    {
        var (source, id, _) = await SourceEndedWhileBlocked("closed");
        var target = await NewComputer("forged-target");
        await target.Engine.CreateTeamAsync("Beta", ct: Ct);
        await target.Engine.AddMemberAsync("Beta", "Bob", ct: Ct);
        await target.Engine.DrainTeamAsync("Beta", Ct);
        var own = Told(target, "Beta", "Bob");
        Assert.False(new BusStore(target.Db.ConnectionString).DeliverableEnded(own));
        var file = WithMessages(Export(source, id), rows =>
        {
            // A message of the file that roots no deliverable of it (a head is a message whose number is its own deliverable).
            var outside = which.StartsWith("a number", StringComparison.Ordinal) ? 999_999L
                : rows.First(m => m["seq"]!.GetValue<long>() != m["correlation_id"]!.GetValue<long>())["seq"]!.GetValue<long>();
            var next = rows.Max(m => m["seq"]!.GetValue<long>());
            foreach (var type in new[] { "deliverable.closed", "deliverable.completed", "deliverable.expired" })
            {
                var forged = (JsonObject)rows.First(IsEnd).DeepClone();
                forged["seq"] = ++next;
                forged["type"] = type;
                forged["correlation_id"] = outside;
                forged["causation_seq"] = null;
                rows.Add(forged);
            }
            return rows;
        });

        await target.Engine.ImportTeamAsync(file, null, Ct);

        Assert.False(new BusStore(target.Db.ConnectionString).DeliverableEnded(own));
        Assert.Equal(1, target.Scalar($"SELECT count(*) FROM messages WHERE type IN {EndTypes};"));
        Assert.Equal(EndsOf(source), EndsOf(target));
        Assert.Equal(0, target.Scalar($"SELECT count(*) FROM messages WHERE type IN {EndTypes} AND correlation_id NOT IN (SELECT id FROM deliverable_heads);"));
        Assert.Equal(0, target.Scalar("SELECT count(*) FROM deliverable_heads WHERE last_end IS NOT NULL AND last_end NOT IN (SELECT seq FROM messages);"));
    }

    /// <summary>A file an older app made has no end message. Recorded here: the deliverable counts as ended, with no end to show.</summary>
    [Fact]
    public async Task AFileFromAnOlderApp_HasNoEndMessage_TheDeliverableStaysEndedWithNoEndToShow()
    {
        var (source, id, _) = await SourceEndedWhileBlocked("closed");
        var target = await NewComputer("older-target");

        await target.Engine.ImportTeamAsync(WithoutEnds(Export(source, id)), null, Ct);

        var work = target.Scalar("SELECT id FROM deliverable_heads WHERE last_end IS NOT NULL;");
        Assert.True(new BusStore(target.Db.ConnectionString).DeliverableEnded(work));
        Assert.Equal(0, target.Scalar($"SELECT count(*) FROM messages WHERE type IN {EndTypes};"));
        Assert.Equal(1, target.Scalar("SELECT count(*) FROM deliverable_heads WHERE last_end IS NOT NULL AND last_end NOT IN (SELECT seq FROM messages);"));
    }

    /// <summary>A card closed over a FAIL the person accepted, and a won't-do card: each is put back like any card an end put in Done.</summary>
    [Theory]
    [InlineData("closed over a FAIL")]
    [InlineData("won't do")]
    public async Task TheEndRepair_PutsBackACardClosedOverAFail_AndAWontDoCard(string kind)
    {
        var (source, id, _) = await SourceEndedWhileBlocked("closed");
        var target = await NewComputer("fail-target-" + kind.Length);
        await target.Engine.ImportTeamAsync(WithoutEnds(Export(source, id)), null, Ct);
        target.Exec("DELETE FROM app_meta WHERE key = 'board.importedMessages';");
        await BoardOf(target).ProjectAsync(Ct);
        var ada = CardFor(target, "Alpha", "Ada");
        Assert.NotEqual(Lanes.Done, ada.Lane);
        target.Exec("UPDATE board_trail SET kind = $k WHERE card_id = $c AND kind = 'deliverable closed';", ("$k", kind), ("$c", ada.Id));
        Assert.Contains(TrailOf(target, ada.Id), t => t.Kind == kind);

        RunMigrations(target, EndRepair);

        var now = CardFor(target, "Alpha", "Ada");
        Assert.True(now.Lane == Lanes.Done && now.Placed && now.Status == "done");
        Assert.Equal((BoardProjector.BoardSource, "done"), (TrailOf(target, ada.Id)[^1].Source, TrailOf(target, ada.Id)[^1].Kind));
        var after = Everything(target);
        RunMigrations(target, EndRepair);
        Assert.Equal(after, Everything(target));
    }
}

